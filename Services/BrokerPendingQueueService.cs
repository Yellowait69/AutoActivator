using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    /// <summary>
    /// Résultat d'une mise à jour post-Passe 2 sur un contrat de la file Broker.
    /// </summary>
    public sealed record BrokerQueueRetentionResult(
        bool RemovedFromQueue,
        PendingBrokerQueueState NewState,
        PendingBrokerActivationItem? RetainedItem,
        string Diagnostic);

    /// <summary>
    /// Service thread-safe de gestion et de persistance atomique de la file d'attente des contrats Broker
    /// mis en pause avant LI1J04D0 (data/state/pending_broker_queue.json).
    /// Garantit :
    /// - Écriture atomique via fichier temporaire (.tmp) + File.Move(..., overwrite: true).
    /// - Protection complète contre les accès concurrents via SemaphoreSlim(1, 1).
    /// - Unicité stricte par clé (Environment, ContractNoCnt9) avec repli (Environment, DemandId).
    /// - Isolation stricte entre environnements D000 et Q000.
    /// - Rétention intelligente en Passe 2 : retrait uniquement sur confirmation ACTIVÉ (SUCCESS) ou DÉJÀ ACTIF (ALREADY_ACTIVE).
    /// </summary>
    public sealed class BrokerPendingQueueService
    {
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static BrokerPendingQueueService Default { get; } =
            new(Settings.BrokerPendingQueueFile);

        private readonly string _queueFilePath;
        private readonly SemaphoreSlim _mutex = new(1, 1);
        private List<PendingBrokerActivationItem>? _cachedItems;
        private DateTime _lastKnownFileWriteUtc = DateTime.MinValue;

        /// <summary>
        /// Événement déclenché après toute modification de la file (argument : environnement impacté "D000", "Q000" ou "*").
        /// </summary>
        public event Action<string>? QueueChanged;

        public string QueueFilePath => _queueFilePath;

        public BrokerPendingQueueService(string? queueFilePath = null)
        {
            _queueFilePath = string.IsNullOrWhiteSpace(queueFilePath)
                ? Settings.BrokerPendingQueueFile
                : Path.GetFullPath(queueFilePath);
        }

        /// <summary>
        /// Construit la clé métier unique d'upsert : (Environment, ContractNoCnt9),
        /// avec fallback sur (Environment, DemandId) si NO_CNT est absent.
        /// </summary>
        public static string BuildUniqueKey(
            string environment,
            string? contractReferenceOrNoCnt,
            string? demandId,
            string? fallbackRawInput = null)
        {
            string normalizedEnv = Settings.NormalizeEnvironmentSuffix(environment);

            if (TryExtractCanonicalNoCntKey(contractReferenceOrNoCnt, out string canonicalNoCnt9))
            {
                return $"{normalizedEnv}::CNT::{canonicalNoCnt9}";
            }

            string cleanDemand = CleanIdentifierOrEmpty(demandId);
            if (!string.IsNullOrEmpty(cleanDemand))
            {
                return $"{normalizedEnv}::DMD::{cleanDemand.ToUpperInvariant()}";
            }

            string cleanRaw = CleanIdentifierOrEmpty(fallbackRawInput);
            if (!string.IsNullOrEmpty(cleanRaw))
            {
                if (TryExtractCanonicalNoCntKey(cleanRaw, out string rawNoCnt9))
                {
                    return $"{normalizedEnv}::CNT::{rawNoCnt9}";
                }

                return $"{normalizedEnv}::RAW::{cleanRaw.ToUpperInvariant()}";
            }

            throw new ArgumentException(
                "Impossible de construire une clé unique Broker sans NO_CNT ni DemandId.",
                nameof(contractReferenceOrNoCnt));
        }

        /// <summary>
        /// Enregistre ou met à jour (sans aucun doublon) un contrat Broker mis en pause avant LI1J04D0 (Passe 1),
        /// qu'il provienne d'un Batch ou d'une Activation Unitaire.
        /// </summary>
        public async Task<PendingBrokerActivationItem> UpsertFromTraceAsync(
            ContractActivationTrace trace,
            bool requestedLvd1Pe01 = false,
            CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(trace);

            PendingBrokerActivationItem candidate = CreateItemFromTrace(trace, requestedLvd1Pe01);
            return await UpsertItemAsync(candidate, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Enregistre ou met à jour atomiquement un élément dans pending_broker_queue.json.
        /// Si le même contrat existe déjà sur le même environnement, son entrée est mise à jour sans duplication.
        /// </summary>
        public async Task<PendingBrokerActivationItem> UpsertItemAsync(
            PendingBrokerActivationItem item,
            CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(item);

            string normalizedEnv = Settings.NormalizeEnvironmentSuffix(item.Environment);
            item.Environment = normalizedEnv;

            string contractCandidate = !IsMissing(item.ContractNoCnt9)
                ? item.ContractNoCnt9
                : item.ContractFormatted372;

            if (ContractNumberHelper.TryDeriveNoCnt(contractCandidate, allowTechnicalShortContract: true, out _, out string jcl9))
            {
                item.ContractNoCnt9 = jcl9;
            }

            if (!IsMissing(item.ContractFormatted372))
            {
                item.ContractFormatted372 = ContractNumberHelper.FormatDisplay372(item.ContractFormatted372);
            }
            else if (!IsMissing(item.RawInput) &&
                     ContractNumberHelper.TryGetCanonicalExternalVariants(item.RawInput, out string formatted372, out _, out _))
            {
                item.ContractFormatted372 = formatted372;
            }

            item.QueueKey = BuildUniqueKey(
                normalizedEnv,
                !IsMissing(item.ContractNoCnt9) ? item.ContractNoCnt9 : item.ContractFormatted372,
                item.DemandId,
                item.RawInput);

            item.LastUpdatedAt = DateTime.Now;
            if (item.PausedAt == default)
            {
                item.PausedAt = item.LastUpdatedAt;
            }

            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);

                int existingIndex = FindMatchingItemIndexUnsafe(items, item);
                PendingBrokerActivationItem stored;

                if (existingIndex >= 0)
                {
                    PendingBrokerActivationItem previous = items[existingIndex];
                    MergeIntoExisting(previous, item);
                    stored = CloneItem(previous);

                    // Déduplication défensive si d'anciennes entrées fallback DemandId coexistaient
                    for (int i = items.Count - 1; i >= 0; i--)
                    {
                        if (i != existingIndex && IsSameLogicalContract(items[i], previous))
                        {
                            items.RemoveAt(i);
                        }
                    }
                }
                else
                {
                    var copy = CloneItem(item);
                    items.Add(copy);
                    stored = CloneItem(copy);
                }

                await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                NotifyQueueChanged(normalizedEnv);
                return stored;
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Applique la règle de rétention intelligente à l'issue de la Passe 2 (ResumePendingBrokersAsync) :
        /// - Retire automatiquement l'élément UNIQUEMENT si l'activation LISA est confirmée (SUCCESS / ACTIVÉ ou ALREADY_ACTIVE / DÉJÀ ACTIF).
        /// - Conserve impérativement l'élément dans pending_broker_queue.json en cas de MISSING_IN_SCNTT0_AFTER_D2 ou d'erreur JCL/SQL/réseau,
        ///   en mettant à jour son statut d'alerte, son message diagnostic et son compteur de tentatives.
        /// </summary>
        public async Task<BrokerQueueRetentionResult> ApplyPass2OutcomeAsync(
            string queueKey,
            ContractActivationTrace pass2Trace,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(queueKey))
            {
                throw new ArgumentException("QueueKey is required.", nameof(queueKey));
            }
            ArgumentNullException.ThrowIfNull(pass2Trace);

            bool isConfirmedActiveInLisa =
                string.Equals(pass2Trace.FinalStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pass2Trace.FinalStatus, "ALREADY_ACTIVE", StringComparison.OrdinalIgnoreCase);

            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);
                int index = items.FindIndex(x => string.Equals(x.QueueKey, queueKey, StringComparison.OrdinalIgnoreCase));

                if (index < 0)
                {
                    // Recherche de secours par (Environnement, NO_CNT)
                    string traceEnv = Settings.NormalizeEnvironmentSuffix(pass2Trace.Environment);
                    string fallbackKey = BuildUniqueKey(
                        traceEnv,
                        !IsMissing(pass2Trace.JclContract) ? pass2Trace.JclContract : pass2Trace.ResolvedContract,
                        pass2Trace.DemandId,
                        pass2Trace.RawInput);

                    index = items.FindIndex(x => string.Equals(x.QueueKey, fallbackKey, StringComparison.OrdinalIgnoreCase));
                }

                if (index < 0)
                {
                    return new BrokerQueueRetentionResult(
                        RemovedFromQueue: isConfirmedActiveInLisa,
                        NewState: isConfirmedActiveInLisa
                            ? PendingBrokerQueueState.Completed
                            : PendingBrokerQueueState.ResumeFailed,
                        RetainedItem: null,
                        Diagnostic: "Élément absent de la file Broker au moment de la mise à jour.");
                }

                PendingBrokerActivationItem existing = items[index];
                string affectedEnv = existing.Environment;

                if (isConfirmedActiveInLisa)
                {
                    items.RemoveAt(index);
                    await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                    NotifyQueueChanged(affectedEnv);

                    return new BrokerQueueRetentionResult(
                        RemovedFromQueue: true,
                        NewState: PendingBrokerQueueState.Completed,
                        RetainedItem: null,
                        Diagnostic: $"Activation LISA confirmée ({pass2Trace.FinalStatus}) — contrat retiré de la file Broker.");
                }

                DateTime now = DateTime.Now;
                existing.LastUpdatedAt = now;

                if (string.Equals(pass2Trace.FinalStatus, "CANCELLED", StringComparison.OrdinalIgnoreCase))
                {
                    existing.LastDiagnosticMessage =
                        "Reprise annulée par l'opérateur — contrat conservé en file Broker pour relance.";
                    await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                    NotifyQueueChanged(affectedEnv);

                    return new BrokerQueueRetentionResult(
                        RemovedFromQueue: false,
                        NewState: existing.QueueState,
                        RetainedItem: CloneItem(existing),
                        Diagnostic: existing.LastDiagnosticMessage);
                }

                existing.ResumeAttemptCount++;
                existing.LastResumeAttemptAt = now;

                // Conserver les fonds éventuellement enrichis en Passe 2 sans jamais écraser PreD0Steps de Passe 1
                if (pass2Trace.Branch23Funds != null && pass2Trace.Branch23Funds.Count > 0)
                {
                    foreach (string fund in pass2Trace.Branch23Funds)
                    {
                        if (!string.IsNullOrWhiteSpace(fund) &&
                            !existing.ResolvedFunds.Contains(fund.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase))
                        {
                            existing.ResolvedFunds.Add(fund.Trim().ToUpperInvariant());
                        }
                    }
                }

                if (pass2Trace.IsMissingInScnttAfterD2)
                {
                    existing.QueueState = PendingBrokerQueueState.MissingInScnttAfterD2;
                    existing.LastStatus = "MISSING_IN_SCNTT0_AFTER_D2";
                    existing.LastDiagnosticMessage =
                        "Absent de SCNTT0 après D2 — vérifier l'activation Web";
                }
                else
                {
                    existing.QueueState = PendingBrokerQueueState.ResumeFailed;
                    existing.LastStatus = string.Equals(pass2Trace.FinalStatus, "PENDING_ASYNC_LISA_CREATION", StringComparison.OrdinalIgnoreCase)
                        ? "PENDING_ASYNC_LISA_CREATION"
                        : "RESUME_FAILED";
                    existing.LastDiagnosticMessage = !string.IsNullOrWhiteSpace(pass2Trace.FailureReason)
                        ? pass2Trace.FailureReason
                        : (string.Equals(pass2Trace.FinalStatus, "PENDING_ASYNC_LISA_CREATION", StringComparison.OrdinalIgnoreCase)
                            ? "Création LISA asynchrone non encore confirmée dans SCNTT0 — conservé en file par sécurité."
                            : $"Échec lors de la reprise Passe 2 ({pass2Trace.FinalStatus}).");
                }

                await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                NotifyQueueChanged(affectedEnv);

                return new BrokerQueueRetentionResult(
                    RemovedFromQueue: false,
                    NewState: existing.QueueState,
                    RetainedItem: CloneItem(existing),
                    Diagnostic: existing.LastDiagnosticMessage);
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Liste strictement les contrats Broker en attente appartenant à l'environnement demandé ("D000"/"D" ou "Q000"/"Q").
        /// </summary>
        public async Task<IReadOnlyList<PendingBrokerActivationItem>> GetItemsByEnvironmentAsync(
            string environment,
            bool includeCompleted = false,
            CancellationToken token = default)
        {
            string normalizedEnv = Settings.NormalizeEnvironmentSuffix(environment);

            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);
                return items
                    .Where(x => string.Equals(x.Environment, normalizedEnv, StringComparison.OrdinalIgnoreCase) &&
                                (includeCompleted || x.QueueState != PendingBrokerQueueState.Completed))
                    .OrderBy(x => x.PausedAt)
                    .ThenBy(x => x.RowNum)
                    .Select(CloneItem)
                    .ToList();
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Retourne tous les éléments tous environnements confondus (pour diagnostic ou compteurs globaux).
        /// </summary>
        public async Task<IReadOnlyList<PendingBrokerActivationItem>> GetAllItemsAsync(
            CancellationToken token = default)
        {
            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);
                return items
                    .OrderBy(x => x.Environment, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.PausedAt)
                    .Select(CloneItem)
                    .ToList();
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Formate les numéros de contrat externes 3-7-2 d'un environnement donné pour copie rapide dans le presse-papiers
        /// (1 par ligne par défaut, ou séparés par ';' lorsque <paramref name="semicolonSeparated"/> vaut true).
        /// </summary>
        public async Task<string> FormatContractsForCopyAsync(
            string environment,
            bool semicolonSeparated = false,
            IEnumerable<string>? selectedQueueKeys = null,
            CancellationToken token = default)
        {
            IReadOnlyList<PendingBrokerActivationItem> envItems =
                await GetItemsByEnvironmentAsync(environment, includeCompleted: false, token)
                    .ConfigureAwait(false);

            HashSet<string>? keyFilter = selectedQueueKeys != null
                ? new HashSet<string>(selectedQueueKeys, StringComparer.OrdinalIgnoreCase)
                : null;

            if (keyFilter is { Count: > 0 })
            {
                envItems = envItems
                    .Where(item => keyFilter.Contains(item.QueueKey))
                    .ToList();
            }

            return FormatContractListStatic(envItems, semicolonSeparated);
        }

        public static string FormatContractListStatic(
            IEnumerable<PendingBrokerActivationItem> items,
            bool semicolonSeparated = false)
        {
            ArgumentNullException.ThrowIfNull(items);

            var formattedNumbers = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (PendingBrokerActivationItem item in items)
            {
                string candidate = !IsMissing(item.ContractFormatted372)
                    ? ContractNumberHelper.FormatDisplay372(item.ContractFormatted372)
                    : (!IsMissing(item.ContractNoCnt9) ? item.ContractNoCnt9.Trim() : string.Empty);

                if (!string.IsNullOrWhiteSpace(candidate) && candidate != "-" && seen.Add(candidate))
                {
                    formattedNumbers.Add(candidate);
                }
            }

            string separator = semicolonSeparated ? ";" : Environment.NewLine;
            return string.Join(separator, formattedNumbers);
        }

        /// <summary>
        /// Supprime manuellement un élément de la file Broker par sa clé unique (avec validation optionnelle d'environnement).
        /// </summary>
        public async Task<bool> RemoveItemAsync(
            string queueKey,
            string? expectedEnvironment = null,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(queueKey))
            {
                return false;
            }

            string? normalizedExpectedEnv = string.IsNullOrWhiteSpace(expectedEnvironment)
                ? null
                : Settings.NormalizeEnvironmentSuffix(expectedEnvironment);

            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);
                int index = items.FindIndex(x => string.Equals(x.QueueKey, queueKey, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    return false;
                }

                if (normalizedExpectedEnv != null &&
                    !string.Equals(items[index].Environment, normalizedExpectedEnv, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Suppression refusée : le contrat appartient à l'environnement {items[index].Environment} et non à {normalizedExpectedEnv}.");
                }

                string removedEnv = items[index].Environment;
                items.RemoveAt(index);
                await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                NotifyQueueChanged(removedEnv);
                return true;
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Purge les éléments marqués comme terminés (Completed), globalement ou pour un environnement précis.
        /// </summary>
        public async Task<int> PurgeCompletedAsync(
            string? environment = null,
            CancellationToken token = default)
        {
            string? normalizedEnv = string.IsNullOrWhiteSpace(environment)
                ? null
                : Settings.NormalizeEnvironmentSuffix(environment);

            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);
                int removed = items.RemoveAll(x =>
                    x.QueueState == PendingBrokerQueueState.Completed &&
                    (normalizedEnv == null || string.Equals(x.Environment, normalizedEnv, StringComparison.OrdinalIgnoreCase)));

                if (removed > 0)
                {
                    await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                    NotifyQueueChanged(normalizedEnv ?? "*");
                }

                return removed;
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Vide manuellement tous les éléments d'un environnement donné (ex: action explicite de purge opérateur).
        /// </summary>
        public async Task<int> ClearEnvironmentAsync(
            string environment,
            CancellationToken token = default)
        {
            string normalizedEnv = Settings.NormalizeEnvironmentSuffix(environment);

            await _mutex.WaitAsync(token).ConfigureAwait(false);
            try
            {
                List<PendingBrokerActivationItem> items = await EnsureLoadedUnsafeAsync(token).ConfigureAwait(false);
                int removed = items.RemoveAll(x =>
                    string.Equals(x.Environment, normalizedEnv, StringComparison.OrdinalIgnoreCase));

                if (removed > 0)
                {
                    await PersistAtomicallyUnsafeAsync(items, token).ConfigureAwait(false);
                    NotifyQueueChanged(normalizedEnv);
                }

                return removed;
            }
            finally
            {
                _mutex.Release();
            }
        }

        /// <summary>
        /// Valide strictement que tous les éléments fournis appartiennent bien à l'environnement cible avant une reprise Passe 2.
        /// Lève une InvalidOperationException bloquante si un contrat d'un autre environnement (D000 vs Q000) est détecté.
        /// </summary>
        public static void EnsureEnvironmentIsolation(
            IEnumerable<PendingBrokerActivationItem> items,
            string targetEnvironment)
        {
            ArgumentNullException.ThrowIfNull(items);
            string normalizedTarget = Settings.NormalizeEnvironmentSuffix(targetEnvironment);

            var mismatched = items
                .Where(item => !string.Equals(
                    Settings.NormalizeEnvironmentSuffix(item.Environment),
                    normalizedTarget,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (mismatched.Count > 0)
            {
                string sample = string.Join(
                    ", ",
                    mismatched.Take(5).Select(i => $"{Display(i.ContractFormatted372)} ({i.Environment})"));

                throw new InvalidOperationException(
                    $"Sécurité d'isolation environnement bloquée : tentative de relance sur {normalizedTarget} " +
                    $"contenant {mismatched.Count} contrat(s) d'un autre environnement [{sample}]. " +
                    $"Basculez sur le bon environnement avant de relancer.");
            }
        }

        private static PendingBrokerActivationItem CreateItemFromTrace(
            ContractActivationTrace trace,
            bool requestedLvd1Pe01)
        {
            string normalizedEnv = Settings.NormalizeEnvironmentSuffix(trace.Environment);

            string formatted372 = !IsMissing(trace.ResolvedContract)
                ? ContractNumberHelper.FormatDisplay372(trace.ResolvedContract)
                : (!IsMissing(trace.LisaContractNumber)
                    ? ContractNumberHelper.FormatDisplay372(trace.LisaContractNumber)
                    : string.Empty);

            string noCnt9 = string.Empty;
            if (!IsMissing(trace.JclContract) &&
                ContractNumberHelper.TryDeriveNoCnt(trace.JclContract, allowTechnicalShortContract: true, out _, out string derivedFromJcl))
            {
                noCnt9 = derivedFromJcl;
            }
            else if (!string.IsNullOrWhiteSpace(formatted372) &&
                     ContractNumberHelper.TryDeriveNoCnt(formatted372, allowTechnicalShortContract: true, out _, out string derivedFrom372))
            {
                noCnt9 = derivedFrom372;
            }

            string processCode = !string.IsNullOrWhiteSpace(trace.ProcessCode)
                ? trace.ProcessCode.Trim().ToUpperInvariant()
                : (trace.Channel ?? string.Empty).Trim().ToUpperInvariant();

            var funds = (trace.Branch23Funds ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            ContractProductCategory category = trace.ProductCategory != ContractProductCategory.Unknown
                ? trace.ProductCategory
                : ContractProfileClassifier.ResolveCategory(
                    processCode,
                    trace.ProductCode,
                    Math.Max(trace.FundFeatureCount, funds.Count),
                    funds,
                    forceWithFunds: !ContractProfileClassifier.IsC05Process(processCode) && trace.IsBranch23);

            var preD0Steps = (trace.Steps ?? new List<JobStepExecutionInfo>())
                .Where(s => !s.IsSkipped && !s.IsPending)
                .OrderBy(s => s.StepOrder)
                .Select(PendingBrokerStepSnapshot.FromExecutionStep)
                .ToList();

            string preD0Summary = preD0Steps.Count > 0
                ? string.Join(
                    " -> ",
                    preD0Steps.Select(s => $"{s.JobName}({s.JobNum}:RC={s.ReturnCode})"))
                : (category.IsC05()
                    ? "Passe 1 C05 : 0 JCL pré-D0 requis (prêt pour activation Web)"
                    : "Passe 1 : mis en pause avant LI1J04D0");

            var deferredSteps = trace.DeferredBrokerPostWebSteps != null && trace.DeferredBrokerPostWebSteps.Count > 0
                ? trace.DeferredBrokerPostWebSteps.ToList()
                : ActivationJobSelection
                    .ForBrokerResumeFromD0(
                        includeFundsAndVni: category.RequiresFundsAndVniJobs(),
                        includeOptionalPe01: category.RequiresFundsAndVniJobs() && requestedLvd1Pe01)
                    .ToOrderedStepNames(includeBranch23: category.RequiresFundsAndVniJobs())
                    .ToList();

            DateTime pausedAt = trace.PausedAt ?? DateTime.Now;
            string demandId = IsMissing(trace.DemandId) ? string.Empty : trace.DemandId.Trim();
            string uconId = IsMissing(trace.EliaUconId) ? string.Empty : trace.EliaUconId.Trim();

            string queueKey = BuildUniqueKey(
                normalizedEnv,
                !string.IsNullOrWhiteSpace(noCnt9) ? noCnt9 : formatted372,
                demandId,
                trace.RawInput);

            return new PendingBrokerActivationItem
            {
                QueueKey = queueKey,
                Environment = normalizedEnv,
                RowNum = trace.RowNum,
                RawInput = trace.RawInput ?? string.Empty,
                IsDemandId = trace.IsDemandId,
                DemandId = demandId,
                ContractFormatted372 = formatted372,
                ContractNoCnt9 = noCnt9,
                UconId = uconId,
                ProductCode = trace.ProductCode ?? string.Empty,
                ProcessCode = processCode,
                ChannelCode = trace.EliaChannelCode ?? string.Empty,
                ApplicationChannelCode = trace.ApplicationChannelCode ?? string.Empty,
                BusinessChannel = string.IsNullOrWhiteSpace(trace.BusinessChannel)
                    ? "BROKER_NEW_GEN"
                    : trace.BusinessChannel,
                Bucp = trace.Bucp ?? string.Empty,
                Cmdpmt = trace.Cmdpmt ?? string.Empty,
                RoutingRule = trace.RoutingRule ?? string.Empty,
                ProductCategory = category,
                ResolvedFunds = funds,
                FundsSource = IsMissing(trace.Branch23FundsSource) ? string.Empty : trace.Branch23FundsSource,
                FundFeatureCount = Math.Max(trace.FundFeatureCount, funds.Count),
                RunDate = trace.RunDate ?? string.Empty,
                RunDateSource = trace.RunDateSource ?? string.Empty,
                RawPremium = string.IsNullOrWhiteSpace(trace.RawPremium) ? "0.00" : trace.RawPremium,
                NetPremium = string.IsNullOrWhiteSpace(trace.NetPremium) ? "0.00" : trace.NetPremium,
                Cus = string.IsNullOrWhiteSpace(trace.Cus) ? "MDEEM" : trace.Cus.Trim().ToUpperInvariant(),
                RequestedLvd1Pe01 = category.RequiresFundsAndVniJobs() && requestedLvd1Pe01,
                PausedAt = pausedAt,
                LastUpdatedAt = DateTime.Now,
                QueueState = PendingBrokerQueueState.WaitingBrokerWeb,
                LastStatus = "WAITING_BROKER_WEB",
                LastDiagnosticMessage =
                    "En attente de passage manuel sous statut « Actif » sur la page Web externe avant LI1J04D0.",
                PreD0StepsSummary = preD0Summary,
                DeferredPostWebSteps = deferredSteps,
                PreD0Steps = preD0Steps
            };
        }

        private async Task<List<PendingBrokerActivationItem>> EnsureLoadedUnsafeAsync(CancellationToken token)
        {
            if (File.Exists(_queueFilePath))
            {
                DateTime writeUtc = File.GetLastWriteTimeUtc(_queueFilePath);
                if (_cachedItems != null && writeUtc == _lastKnownFileWriteUtc)
                {
                    return _cachedItems;
                }

                try
                {
                    string json = await File.ReadAllTextAsync(_queueFilePath, Encoding.UTF8, token)
                        .ConfigureAwait(false);

                    _cachedItems = DeserializeItems(json);
                    _lastKnownFileWriteUtc = writeUtc;
                    return _cachedItems;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[BrokerPendingQueueService] Lecture JSON dégradée sur '{_queueFilePath}': {ex.Message}");
                    if (_cachedItems != null)
                    {
                        return _cachedItems;
                    }

                    // Sauvegarder une copie du fichier corrompu avant réinitialisation propre
                    TryBackupCorruptedFile(_queueFilePath);
                    _cachedItems = new List<PendingBrokerActivationItem>();
                    return _cachedItems;
                }
            }

            _cachedItems ??= new List<PendingBrokerActivationItem>();
            return _cachedItems;
        }

        private static List<PendingBrokerActivationItem> DeserializeItems(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<PendingBrokerActivationItem>();
            }

            string trimmed = json.TrimStart();
            List<PendingBrokerActivationItem>? rawList;

            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                rawList = JsonSerializer.Deserialize<List<PendingBrokerActivationItem>>(json, SerializerOptions);
            }
            else
            {
                PendingBrokerQueueDocument? doc =
                    JsonSerializer.Deserialize<PendingBrokerQueueDocument>(json, SerializerOptions);
                rawList = doc?.Items;
            }

            if (rawList == null || rawList.Count == 0)
            {
                return new List<PendingBrokerActivationItem>();
            }

            // Normalisation et déduplication stricte au chargement
            var deduplicated = new List<PendingBrokerActivationItem>(rawList.Count);
            foreach (PendingBrokerActivationItem entry in rawList)
            {
                if (entry == null)
                {
                    continue;
                }

                entry.Environment = Settings.NormalizeEnvironmentSuffix(entry.Environment);
                entry.ResolvedFunds ??= new List<string>();
                entry.DeferredPostWebSteps ??= new List<string>();
                entry.PreD0Steps ??= new List<PendingBrokerStepSnapshot>();

                if (string.IsNullOrWhiteSpace(entry.QueueKey))
                {
                    entry.QueueKey = BuildUniqueKey(
                        entry.Environment,
                        !IsMissing(entry.ContractNoCnt9) ? entry.ContractNoCnt9 : entry.ContractFormatted372,
                        entry.DemandId,
                        entry.RawInput);
                }

                int existingIdx = FindMatchingItemIndexUnsafe(deduplicated, entry);
                if (existingIdx >= 0)
                {
                    MergeIntoExisting(deduplicated[existingIdx], entry);
                }
                else
                {
                    deduplicated.Add(entry);
                }
            }

            return deduplicated;
        }

        private async Task PersistAtomicallyUnsafeAsync(
            List<PendingBrokerActivationItem> items,
            CancellationToken token)
        {
            string? directory = Path.GetDirectoryName(_queueFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var document = new PendingBrokerQueueDocument
            {
                SchemaVersion = 1,
                UpdatedAtUtc = DateTime.UtcNow,
                Items = items
            };

            string json = JsonSerializer.Serialize(document, SerializerOptions);
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(json);

            string tempPath = $"{_queueFilePath}.{Guid.NewGuid():N}.tmp";

            try
            {
                await using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 16384,
                    FileOptions.WriteThrough))
                {
                    await fs.WriteAsync(utf8Bytes, token).ConfigureAwait(false);
                    await fs.FlushAsync(token).ConfigureAwait(false);
                }

                File.Move(tempPath, _queueFilePath, overwrite: true);
                _cachedItems = items;
                _lastKnownFileWriteUtc = File.GetLastWriteTimeUtc(_queueFilePath);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }

        private static int FindMatchingItemIndexUnsafe(
            List<PendingBrokerActivationItem> items,
            PendingBrokerActivationItem candidate)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (IsSameLogicalContract(items[i], candidate))
                {
                    return i;
                }
            }

            return -1;
        }

        private static bool IsSameLogicalContract(
            PendingBrokerActivationItem a,
            PendingBrokerActivationItem b)
        {
            if (!string.Equals(a.Environment, b.Environment, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.Equals(a.QueueKey, b.QueueKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            bool aHasNoCnt = TryExtractCanonicalNoCntKey(
                !IsMissing(a.ContractNoCnt9) ? a.ContractNoCnt9 : a.ContractFormatted372,
                out string aNoCnt);
            bool bHasNoCnt = TryExtractCanonicalNoCntKey(
                !IsMissing(b.ContractNoCnt9) ? b.ContractNoCnt9 : b.ContractFormatted372,
                out string bNoCnt);

            if (aHasNoCnt && bHasNoCnt)
            {
                return string.Equals(aNoCnt, bNoCnt, StringComparison.Ordinal);
            }

            // Si l'un avait uniquement DemandId (fallback) et l'autre a résolu le même DemandId + NO_CNT
            string aDemand = CleanIdentifierOrEmpty(a.DemandId);
            string bDemand = CleanIdentifierOrEmpty(b.DemandId);
            if (!string.IsNullOrEmpty(aDemand) &&
                !string.IsNullOrEmpty(bDemand) &&
                string.Equals(aDemand, bDemand, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static void MergeIntoExisting(
            PendingBrokerActivationItem target,
            PendingBrokerActivationItem incoming)
        {
            target.QueueKey = incoming.QueueKey;
            target.Environment = incoming.Environment;
            if (incoming.RowNum > 0) target.RowNum = incoming.RowNum;
            if (!IsMissing(incoming.RawInput)) target.RawInput = incoming.RawInput;
            target.IsDemandId = incoming.IsDemandId;
            if (!IsMissing(incoming.DemandId)) target.DemandId = incoming.DemandId;
            if (!IsMissing(incoming.ContractFormatted372)) target.ContractFormatted372 = incoming.ContractFormatted372;
            if (!IsMissing(incoming.ContractNoCnt9)) target.ContractNoCnt9 = incoming.ContractNoCnt9;
            if (!IsMissing(incoming.UconId)) target.UconId = incoming.UconId;
            if (!IsMissing(incoming.ProductCode)) target.ProductCode = incoming.ProductCode;
            if (!IsMissing(incoming.ProcessCode)) target.ProcessCode = incoming.ProcessCode;
            if (!IsMissing(incoming.ChannelCode)) target.ChannelCode = incoming.ChannelCode;
            if (!IsMissing(incoming.ApplicationChannelCode)) target.ApplicationChannelCode = incoming.ApplicationChannelCode;
            if (!IsMissing(incoming.BusinessChannel)) target.BusinessChannel = incoming.BusinessChannel;
            if (!IsMissing(incoming.Bucp)) target.Bucp = incoming.Bucp;
            if (!IsMissing(incoming.Cmdpmt)) target.Cmdpmt = incoming.Cmdpmt;
            if (!IsMissing(incoming.RoutingRule)) target.RoutingRule = incoming.RoutingRule;
            if (incoming.ProductCategory != ContractProductCategory.Unknown)
            {
                target.ProductCategory = incoming.ProductCategory;
            }

            if (incoming.ResolvedFunds != null && incoming.ResolvedFunds.Count > 0)
            {
                target.ResolvedFunds = incoming.ResolvedFunds
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(f => f.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (!IsMissing(incoming.FundsSource)) target.FundsSource = incoming.FundsSource;
            if (incoming.FundFeatureCount > 0) target.FundFeatureCount = incoming.FundFeatureCount;
            if (!IsMissing(incoming.RunDate)) target.RunDate = incoming.RunDate;
            if (!IsMissing(incoming.RunDateSource)) target.RunDateSource = incoming.RunDateSource;
            if (!IsMissing(incoming.RawPremium) && incoming.RawPremium != "0.00") target.RawPremium = incoming.RawPremium;
            if (!IsMissing(incoming.NetPremium) && incoming.NetPremium != "0.00") target.NetPremium = incoming.NetPremium;
            if (!IsMissing(incoming.Cus)) target.Cus = incoming.Cus;
            target.RequestedLvd1Pe01 = incoming.RequestedLvd1Pe01;

            target.PausedAt = incoming.PausedAt != default ? incoming.PausedAt : DateTime.Now;
            target.LastUpdatedAt = DateTime.Now;
            target.QueueState = incoming.QueueState;
            target.LastStatus = incoming.LastStatus;
            target.LastDiagnosticMessage = incoming.LastDiagnosticMessage;

            if (!string.IsNullOrWhiteSpace(incoming.PreD0StepsSummary))
            {
                target.PreD0StepsSummary = incoming.PreD0StepsSummary;
            }

            if (incoming.DeferredPostWebSteps != null && incoming.DeferredPostWebSteps.Count > 0)
            {
                target.DeferredPostWebSteps = new List<string>(incoming.DeferredPostWebSteps);
            }

            if (incoming.PreD0Steps != null && incoming.PreD0Steps.Count > 0)
            {
                target.PreD0Steps = incoming.PreD0Steps
                    .Select(CloneStepSnapshot)
                    .ToList();
            }
        }

        private static PendingBrokerActivationItem CloneItem(PendingBrokerActivationItem src)
        {
            return new PendingBrokerActivationItem
            {
                QueueKey = src.QueueKey,
                Environment = src.Environment,
                RowNum = src.RowNum,
                RawInput = src.RawInput,
                IsDemandId = src.IsDemandId,
                DemandId = src.DemandId,
                ContractFormatted372 = src.ContractFormatted372,
                ContractNoCnt9 = src.ContractNoCnt9,
                UconId = src.UconId,
                ProductCode = src.ProductCode,
                ProcessCode = src.ProcessCode,
                ChannelCode = src.ChannelCode,
                ApplicationChannelCode = src.ApplicationChannelCode,
                BusinessChannel = src.BusinessChannel,
                Bucp = src.Bucp,
                Cmdpmt = src.Cmdpmt,
                RoutingRule = src.RoutingRule,
                ProductCategory = src.ProductCategory,
                ResolvedFunds = src.ResolvedFunds != null ? new List<string>(src.ResolvedFunds) : new List<string>(),
                FundsSource = src.FundsSource,
                FundFeatureCount = src.FundFeatureCount,
                RunDate = src.RunDate,
                RunDateSource = src.RunDateSource,
                RawPremium = src.RawPremium,
                NetPremium = src.NetPremium,
                Cus = src.Cus,
                RequestedLvd1Pe01 = src.RequestedLvd1Pe01,
                PausedAt = src.PausedAt,
                LastUpdatedAt = src.LastUpdatedAt,
                LastResumeAttemptAt = src.LastResumeAttemptAt,
                ResumeAttemptCount = src.ResumeAttemptCount,
                QueueState = src.QueueState,
                LastStatus = src.LastStatus,
                LastDiagnosticMessage = src.LastDiagnosticMessage,
                PreD0StepsSummary = src.PreD0StepsSummary,
                DeferredPostWebSteps = src.DeferredPostWebSteps != null ? new List<string>(src.DeferredPostWebSteps) : new List<string>(),
                PreD0Steps = src.PreD0Steps != null ? src.PreD0Steps.Select(CloneStepSnapshot).ToList() : new List<PendingBrokerStepSnapshot>()
            };
        }

        private static PendingBrokerStepSnapshot CloneStepSnapshot(PendingBrokerStepSnapshot s)
        {
            return new PendingBrokerStepSnapshot
            {
                StepOrder = s.StepOrder,
                JobName = s.JobName,
                SubJobName = s.SubJobName,
                JclName = s.JclName,
                PhaseDescription = s.PhaseDescription,
                JobNum = s.JobNum,
                SubJobNum = s.SubJobNum,
                Status = s.Status,
                ReturnCode = s.ReturnCode,
                SubJobReturnCode = s.SubJobReturnCode,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                DurationMs = s.DurationMs,
                PollCount = s.PollCount,
                ServerNode = s.ServerNode,
                ServerRegion = s.ServerRegion,
                BusinessChannel = s.BusinessChannel,
                Bucp = s.Bucp,
                Cmdpmt = s.Cmdpmt,
                ChannelCode = s.ChannelCode,
                RoutingRule = s.RoutingRule,
                IsBranch23Step = s.IsBranch23Step,
                DiagnosticHint = s.DiagnosticHint,
                ErrorMessage = s.ErrorMessage
            };
        }

        private static bool TryExtractCanonicalNoCntKey(string? rawContract, out string canonical9)
        {
            canonical9 = string.Empty;
            if (IsMissing(rawContract))
            {
                return false;
            }

            if (ContractNumberHelper.TryDeriveNoCnt(rawContract, allowTechnicalShortContract: true, out long noCnt, out _) &&
                noCnt > 0)
            {
                canonical9 = noCnt.ToString("000000000", CultureInfo.InvariantCulture);
                return true;
            }

            return false;
        }

        private static string CleanIdentifierOrEmpty(string? value)
        {
            if (IsMissing(value))
            {
                return string.Empty;
            }

            return value!.Trim();
        }

        private static bool IsMissing(string? value) =>
            string.IsNullOrWhiteSpace(value) ||
            string.Equals(value.Trim(), "-", StringComparison.Ordinal) ||
            string.Equals(value.Trim(), "N/A", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value.Trim(), "Not found", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value.Trim(), "Not resolved", StringComparison.OrdinalIgnoreCase);

        private static string Display(string? value) =>
            IsMissing(value) ? "-" : value!.Trim();

        private void NotifyQueueChanged(string environment)
        {
            try
            {
                QueueChanged?.Invoke(environment);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BrokerPendingQueueService] QueueChanged handler error: {ex.Message}");
            }
        }

        private static void TryDeleteTempFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignoré
            }
        }

        private static void TryBackupCorruptedFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    string backupPath = $"{path}.corrupt_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
                    File.Copy(path, backupPath, overwrite: true);
                }
            }
            catch
            {
                // Ignoré
            }
        }
    }
}
