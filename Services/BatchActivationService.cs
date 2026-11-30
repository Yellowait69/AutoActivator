using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Services.Branch23Activation;
using AutoActivator.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    /// <summary>
    /// Orchestrateur d'activations en masse (Batch mixte Banque / Broker en 2 passes) :
    /// - Sous-phase A (PreAnalyzeBatchAsync) : résolution SQL parallèle bornée (4 connexions max),
    ///   classification stricte C01 B21/B23 & C05 Sans/Avec Fonds, et protection contre les overrides globaux ;
    /// - Sous-phase B (RunBatchAsync) :
    ///   1. Mise en file immédiate des C05 Broker (0 JCL pré-D0, zéro attente Mainframe) ;
    ///   2. Exécution prioritaire sur Mainframe des C01 Broker (ADDPRCT -> LVPP06U -> LVPG22U) puis mise en file Broker ;
    ///   3. Exécution continue de bout en bout de tous les contrats Banque ;
    /// - Passe 2 (ResumePendingBrokersAsync) : reprise groupée à partir de LI1J04D0 -> LI1J04D2 -> garde-fou SCNTT0
    ///   (+ VNI/LVDQ si applicable) avec isolation stricte D000/Q000 et rétention intelligente en cas d'oubli Web ou d'erreur.
    /// </summary>
    public sealed partial class BatchActivationService
    {
        private const int MaximumConcurrentDatabaseLookups =
            Settings.ActivationAutomation.BatchSqlConcurrency;
        private const int MaximumConcurrentMainframeExecutions = 1;

        private readonly ActivationDataService _dataService;
        private readonly BrokerPendingQueueService _brokerQueueService;
        private readonly IBrokerWebActivationPreChecker _brokerPreChecker;

        public string LastGeneratedReportPath { get; private set; } = string.Empty;

        public BrokerPendingQueueService BrokerQueueService => _brokerQueueService;

        public BatchActivationService(
            ActivationDataService dataService,
            BrokerPendingQueueService? brokerQueueService = null,
            IBrokerWebActivationPreChecker? brokerPreChecker = null)
        {
            _dataService = dataService ?? throw new ArgumentNullException(nameof(dataService));
            _brokerQueueService = brokerQueueService ?? dataService.BrokerQueueService;
            _brokerPreChecker = brokerPreChecker ?? new UnavailableBrokerWebActivationPreChecker();
        }

        /// <summary>
        /// Sous-phase A : Pré-analyse SQL parallèle bornée (4 connexions SQL max) de toutes les lignes d'un fichier Excel/CSV.
        /// Réutilisable seule depuis l'UI (bouton « Pré-analyser Lot » du Lot 4) ou en entrée de RunBatchAsync.
        /// </summary>
        public async Task<BatchPreAnalysisSummary> PreAnalyzeBatchAsync(
            string filePath,
            string envValue,
            string cus = "MDEEM",
            string bucp = "",
            string cmdpmt = "",
            string defaultProcess = "",
            bool skipPrime = false,
            string username = "",
            bool markAllAsBranch23 = false,
            ActivationInputMode inputMode = ActivationInputMode.SqlAutocomplete,
            ActivationJobSelection? jobSelection = null,
            IReadOnlyDictionary<string, string>? uiOverrides = null,
            Action<string>? onProgress = null,
            Action<ContractActivationTrace>? onContractStatusUpdated = null,
            Action<BatchPreAnalysisSummary>? onBatchPreAnalyzed = null,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("The input file path is required.", nameof(filePath));
            }
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("The batch input file does not exist.", filePath);
            }
            if (string.IsNullOrWhiteSpace(envValue))
            {
                throw new ArgumentException("The environment is required.", nameof(envValue));
            }

            inputMode.EnsureDefined();

            var stopwatch = Stopwatch.StartNew();
            string shortEnvironment = NormalizeShortEnvironment(envValue);
            string environmentSuffix = Settings.NormalizeEnvironmentSuffix(shortEnvironment);
            string effectiveCus = string.IsNullOrWhiteSpace(cus) ? "MDEEM" : cus.Trim().ToUpperInvariant();

            IReadOnlyList<BatchInputItem> items =
                await ReadInputFileAsync(filePath, token).ConfigureAwait(false);

            if (items.Count == 0)
            {
                throw new InvalidOperationException(
                    "The input file does not contain any usable contract or Demand ID.");
            }

            onProgress?.Invoke(
                $"[SOUS-PHASE A] Pré-analyse SQL parallèle ({MaximumConcurrentDatabaseLookups} connexions max) de {items.Count} ligne(s) sur {environmentSuffix}...");

            using var databaseSemaphore = new SemaphoreSlim(
                MaximumConcurrentDatabaseLookups,
                MaximumConcurrentDatabaseLookups);

            Task<BatchPreAnalyzedRow>[] rowTasks = items
                .Select(item => PreAnalyzeSingleRowInternalAsync(
                    item,
                    shortEnvironment,
                    environmentSuffix,
                    effectiveCus,
                    bucp,
                    cmdpmt,
                    defaultProcess,
                    skipPrime,
                    username,
                    markAllAsBranch23,
                    inputMode,
                    jobSelection,
                    uiOverrides,
                    databaseSemaphore,
                    onProgress,
                    onContractStatusUpdated,
                    token))
                .ToArray();

            BatchPreAnalyzedRow[] resolvedRows = await Task.WhenAll(rowTasks).ConfigureAwait(false);
            stopwatch.Stop();

            List<BatchPreAnalyzedRow> orderedRows = resolvedRows
                .OrderBy(r => r.RowNumber)
                .ToList();

            var summary = new BatchPreAnalysisSummary
            {
                FilePath = filePath,
                Environment = environmentSuffix,
                AnalyzedAt = DateTime.Now,
                DurationMs = stopwatch.ElapsedMilliseconds,
                Rows = orderedRows
            };

            onProgress?.Invoke(
                $"[SOUS-PHASE A TERMINÉE en {summary.DurationMs / 1000.0:F2}s] " +
                $"Total={summary.TotalCount} | Prêts={summary.ReadyCount} " +
                $"(C05 Broker immédiats={summary.ImmediateC05BrokerCount}, C01 Broker prioritaires={summary.PriorityC01BrokerCount}, Banque={summary.BankCount}) | " +
                $"Déjà actifs={summary.AlreadyActiveCount} | Bloqués={summary.BlockedCount}.");

            onBatchPreAnalyzed?.Invoke(summary);
            return summary;
        }

        /// <summary>
        /// Exécute un lot complet en 2 sous-phases (Sous-phase A : Pré-analyse SQL ; Sous-phase B : Ordonnancement prioritaire Broker puis Banque).
        /// Les contrats Broker mis en pause avant LI1J04D0 sont comptabilisés dans <c>pausedBrokerCount</c> et jamais dans <c>errorCount</c>.
        /// </summary>
        public async Task<(
            int successCount,
            int alreadyActiveCount,
            int pausedBrokerCount,
            int errorCount,
            string reportPath)> RunBatchAsync(
                string filePath,
                bool isDemandId,
                string envValue,
                string cus,
                string bucp,
                string cmdpmt,
                string channel,
                bool skipPrime,
                string username,
                string password,
                string outputDir,
                Action<string>? onProgress,
                CancellationToken token,
                Action<ContractActivationTrace>? onContractCompleted = null,
                bool markAllAsBranch23 = false,
                string? defaultBranch23Funds = null,
                Action<BatchProgressInfo>? onBatchProgress = null,
                ActivationInputMode inputMode = ActivationInputMode.SqlAutocomplete,
                ActivationJobSelection? jobSelection = null,
                bool manualPaymentOverride = false,
                IReadOnlyDictionary<string, string>? uiOverrides = null,
                Action<string>? onReportSaved = null,
                Action<BatchPreAnalysisSummary>? onBatchPreAnalyzed = null,
                Action<ContractActivationTrace>? onContractStatusUpdated = null,
                Action<IReadOnlyList<PendingBrokerActivationItem>>? onBrokerQueueUpdated = null,
                BatchPreAnalysisSummary? preAnalyzedBatch = null)
        {
            _ = isDemandId; // L'auto-détection par ligne Excel + bidirectionnelle SQL fait désormais foi.
            ValidateBatchStartArguments(filePath, envValue, outputDir, preAnalyzedBatch);

            ServicePointManager.DefaultConnectionLimit = 500;
            ServicePointManager.Expect100Continue = false;

            var batchStopwatch = Stopwatch.StartNew();
            DateTime batchStartTime = DateTime.Now;

            string normalizedEnvironment = NormalizeShortEnvironment(envValue);
            string environmentSuffix = Settings.NormalizeEnvironmentSuffix(normalizedEnvironment);
            string effectiveCus = string.IsNullOrWhiteSpace(cus) ? "MDEEM" : cus.Trim().ToUpperInvariant();

            int successCount = 0;
            int alreadyActiveCount = 0;
            int pausedBrokerCount = 0;
            int errorCount = 0;
            int processedItems = 0;

            var traces = new ConcurrentBag<ContractActivationTrace>();
            bool batchCancelled = false;

            try
            {
                // =========================================================================
                // SOUS-PHASE A : Pré-analyse SQL parallèle bornée (ou réutilisation validée)
                // =========================================================================
                BatchPreAnalysisSummary preAnalysis;
                if (preAnalyzedBatch != null &&
                    string.Equals(
                        Settings.NormalizeEnvironmentSuffix(preAnalyzedBatch.Environment),
                        environmentSuffix,
                        StringComparison.OrdinalIgnoreCase) &&
                    preAnalyzedBatch.Rows.Count > 0)
                {
                    preAnalysis = preAnalyzedBatch;
                    onBatchPreAnalyzed?.Invoke(preAnalysis);
                }
                else
                {
                    preAnalysis = await PreAnalyzeBatchAsync(
                            filePath,
                            normalizedEnvironment,
                            effectiveCus,
                            bucp,
                            cmdpmt,
                            channel,
                            skipPrime,
                            username,
                            markAllAsBranch23,
                            inputMode,
                            jobSelection,
                            uiOverrides,
                            onProgress,
                            onContractStatusUpdated,
                            onBatchPreAnalyzed,
                            token)
                        .ConfigureAwait(false);
                }

                int totalItems = preAnalysis.TotalCount;
                onBatchProgress?.Invoke(
                    new BatchProgressInfo
                    {
                        CurrentItem = 0,
                        TotalItems = totalItems,
                        Status = "STARTING"
                    });

                var alreadyActiveRows = preAnalysis.Rows
                    .Where(r => r.ExecutionGroup == BatchExecutionGroup.AlreadyActive)
                    .ToList();
                var blockedRows = preAnalysis.Rows
                    .Where(r => r.ExecutionGroup == BatchExecutionGroup.BlockedOrInvalid)
                    .ToList();
                var immediateC05BrokerRows = preAnalysis.Rows
                    .Where(r => r.ExecutionGroup == BatchExecutionGroup.BrokerZeroPreD0ImmediateQueue)
                    .ToList();
                var priorityC01BrokerRows = preAnalysis.Rows
                    .Where(r => r.ExecutionGroup == BatchExecutionGroup.BrokerWithPreD0Priority)
                    .ToList();
                var bankContinuousRows = preAnalysis.Rows
                    .Where(r => r.ExecutionGroup == BatchExecutionGroup.BankContinuousExecution)
                    .ToList();

                // Comptabilisation immédiate des lignes déjà actives ou bloquées dès la Sous-phase A
                foreach (BatchPreAnalyzedRow activeRow in alreadyActiveRows)
                {
                    token.ThrowIfCancellationRequested();
                    ContractActivationTrace trace = activeRow.Trace;
                    trace.EndTime = DateTime.Now;
                    trace.FinalStatus = "ALREADY_ACTIVE";
                    trace.LifecycleState = ContractExecutionLifecycleState.AlreadyActive;
                    traces.Add(trace);

                    Interlocked.Increment(ref alreadyActiveCount);
                    int done = Interlocked.Increment(ref processedItems);
                    onContractStatusUpdated?.Invoke(trace);
                    onContractCompleted?.Invoke(trace);
                    ReportBatchProgress(onBatchProgress, trace, done, totalItems);
                    onProgress?.Invoke(
                        $"[{done}/{totalItems}] Excel Row #{trace.RowNum} Déjà actif en LISA : {trace.ResolvedContract}.");
                }

                foreach (BatchPreAnalyzedRow blockedRow in blockedRows)
                {
                    token.ThrowIfCancellationRequested();
                    ContractActivationTrace trace = blockedRow.Trace;
                    trace.EndTime = DateTime.Now;
                    trace.FinalStatus = "FAILED";
                    trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                    traces.Add(trace);

                    Interlocked.Increment(ref errorCount);
                    int done = Interlocked.Increment(ref processedItems);
                    onContractStatusUpdated?.Invoke(trace);
                    onContractCompleted?.Invoke(trace);
                    ReportBatchProgress(onBatchProgress, trace, done, totalItems);
                    onProgress?.Invoke(
                        $"[{done}/{totalItems}] Excel Row #{trace.RowNum} Bloqué au pré-contrôle SQL ({trace.RawInput}) : {trace.FailureReason}");
                }

                // =========================================================================
                // SOUS-PHASE B — ÉTAPE 1 : Contrats C05 Broker (0 JCL pré-D0, zéro attente Mainframe)
                // =========================================================================
                if (immediateC05BrokerRows.Count > 0)
                {
                    onProgress?.Invoke(
                        $"[SOUS-PHASE B.1] Mise en file Broker immédiate de {immediateC05BrokerRows.Count} contrat(s) C05 Broker (0 JCL pré-D0)...");

                    foreach (BatchPreAnalyzedRow c05BrokerRow in immediateC05BrokerRows)
                    {
                        token.ThrowIfCancellationRequested();
                        await ExecutePreAnalyzedRowAsync(
                                c05BrokerRow,
                                normalizedEnvironment,
                                environmentSuffix,
                                effectiveCus,
                                skipPrime,
                                username,
                                password,
                                defaultBranch23Funds,
                                jobSelection,
                                manualPaymentOverride && inputMode.AllowsManualOverrides(),
                                totalItems,
                                mainframeSemaphore: null, // Zéro attente sémaphore Mainframe
                                traces,
                                () => Interlocked.Increment(ref processedItems),
                                () => Volatile.Read(ref processedItems),
                                () => Interlocked.Increment(ref successCount),
                                () => Interlocked.Increment(ref alreadyActiveCount),
                                () => Interlocked.Increment(ref pausedBrokerCount),
                                () => Interlocked.Increment(ref errorCount),
                                onProgress,
                                onContractCompleted,
                                onBatchProgress,
                                onContractStatusUpdated,
                                onBrokerQueueUpdated,
                                token)
                            .ConfigureAwait(false);
                    }
                }

                // =========================================================================
                // AUTHENTIFICATION ESCWA UNIQUE (uniquement si au moins 1 contrat requiert des JCL Mainframe)
                // =========================================================================
                bool needsMainframeSession =
                    priorityC01BrokerRows.Count > 0 ||
                    bankContinuousRows.Any(r => r.JclDecision.EffectiveSelection.HasAnyStep);

                if (needsMainframeSession)
                {
                    if (string.IsNullOrWhiteSpace(username))
                    {
                        throw new ArgumentException("The Mainframe username is required to submit JCL jobs.", nameof(username));
                    }

                    bool shouldPreloadFundsJcl =
                        markAllAsBranch23 || preAnalysis.AnyRequiresFundsTemplatesInPass1;

                    onProgress?.Invoke("Authenticating with Mainframe ESCWA and preloading JCL templates...");

                    await AuthenticateAndPreloadAsync(
                            normalizedEnvironment,
                            username,
                            password,
                            shouldPreloadFundsJcl,
                            onProgress,
                            token)
                        .ConfigureAwait(false);
                }

                using var mainframeSemaphore = new SemaphoreSlim(
                    MaximumConcurrentMainframeExecutions,
                    MaximumConcurrentMainframeExecutions);

                // =========================================================================
                // SOUS-PHASE B — ÉTAPE 2 : Priorité Mainframe aux C01 Broker (ADDPRCT -> LVPP06U -> LVPG22U)
                // =========================================================================
                if (priorityC01BrokerRows.Count > 0)
                {
                    onProgress?.Invoke(
                        $"[SOUS-PHASE B.2] Exécution prioritaire pré-D0 de {priorityC01BrokerRows.Count} contrat(s) C01 Broker (ADDPRCT -> LVPP06U -> LVPG22U)...");

                    foreach (BatchPreAnalyzedRow c01BrokerRow in priorityC01BrokerRows)
                    {
                        token.ThrowIfCancellationRequested();
                        await ExecutePreAnalyzedRowAsync(
                                c01BrokerRow,
                                normalizedEnvironment,
                                environmentSuffix,
                                effectiveCus,
                                skipPrime,
                                username,
                                password,
                                defaultBranch23Funds,
                                jobSelection,
                                manualPaymentOverride && inputMode.AllowsManualOverrides(),
                                totalItems,
                                mainframeSemaphore,
                                traces,
                                () => Interlocked.Increment(ref processedItems),
                                () => Volatile.Read(ref processedItems),
                                () => Interlocked.Increment(ref successCount),
                                () => Interlocked.Increment(ref alreadyActiveCount),
                                () => Interlocked.Increment(ref pausedBrokerCount),
                                () => Interlocked.Increment(ref errorCount),
                                onProgress,
                                onContractCompleted,
                                onBatchProgress,
                                onContractStatusUpdated,
                                onBrokerQueueUpdated,
                                token)
                            .ConfigureAwait(false);
                    }

                    if (pausedBrokerCount > 0)
                    {
                        onProgress?.Invoke(
                            $"[FILE BROKER PRÊTE] {pausedBrokerCount} contrat(s) Broker en attente d'activation manuelle Web sont disponibles à la copie ({environmentSuffix}).");
                    }
                }

                // =========================================================================
                // SOUS-PHASE B — ÉTAPE 3 : Exécution continue sans interruption des contrats Banque
                // =========================================================================
                if (bankContinuousRows.Count > 0)
                {
                    onProgress?.Invoke(
                        $"[SOUS-PHASE B.3] Exécution complète de bout en bout de {bankContinuousRows.Count} contrat(s) Banque...");

                    foreach (BatchPreAnalyzedRow bankRow in bankContinuousRows)
                    {
                        token.ThrowIfCancellationRequested();
                        await ExecutePreAnalyzedRowAsync(
                                bankRow,
                                normalizedEnvironment,
                                environmentSuffix,
                                effectiveCus,
                                skipPrime,
                                username,
                                password,
                                defaultBranch23Funds,
                                jobSelection,
                                manualPaymentOverride && inputMode.AllowsManualOverrides(),
                                totalItems,
                                mainframeSemaphore,
                                traces,
                                () => Interlocked.Increment(ref processedItems),
                                () => Volatile.Read(ref processedItems),
                                () => Interlocked.Increment(ref successCount),
                                () => Interlocked.Increment(ref alreadyActiveCount),
                                () => Interlocked.Increment(ref pausedBrokerCount),
                                () => Interlocked.Increment(ref errorCount),
                                onProgress,
                                onContractCompleted,
                                onBatchProgress,
                                onContractStatusUpdated,
                                onBrokerQueueUpdated,
                                token)
                            .ConfigureAwait(false);
                    }
                }

                onProgress?.Invoke("All batch items were processed. Generating the diagnostic report.");
            }
            catch (OperationCanceledException)
            {
                batchCancelled = true;
                onProgress?.Invoke("Batch cancelled. Generating a partial diagnostic report.");
            }

            batchStopwatch.Stop();

            List<ContractActivationTrace> orderedTraces =
                traces.OrderBy(trace => trace.RowNum).ToList();

            string effectiveDefaultProcessDisplay = inputMode == ActivationInputMode.SqlAutocomplete
                ? "Auto SQL (strict per-row)"
                : DisplayValue(channel);

            string reportPath = BuildReportPath(
                outputDir,
                skipPrime,
                batchCancelled || token.IsCancellationRequested);

            Directory.CreateDirectory(outputDir);

            try
            {
                await WriteBatchReportAsync(
                        reportPath,
                        batchStartTime,
                        batchStopwatch.ElapsedMilliseconds,
                        skipPrime,
                        normalizedEnvironment,
                        effectiveDefaultProcessDisplay,
                        effectiveCus,
                        bucp,
                        cmdpmt,
                        orderedTraces,
                        batchCancelled || token.IsCancellationRequested,
                        successCount,
                        alreadyActiveCount,
                        pausedBrokerCount,
                        errorCount,
                        inputMode)
                    .ConfigureAwait(false);
            }
            catch (IOException)
            {
                reportPath = BuildReportPath(
                    outputDir,
                    skipPrime,
                    batchCancelled || token.IsCancellationRequested,
                    includeUniqueSuffix: true);

                await WriteBatchReportAsync(
                        reportPath,
                        batchStartTime,
                        batchStopwatch.ElapsedMilliseconds,
                        skipPrime,
                        normalizedEnvironment,
                        effectiveDefaultProcessDisplay,
                        effectiveCus,
                        bucp,
                        cmdpmt,
                        orderedTraces,
                        batchCancelled || token.IsCancellationRequested,
                        successCount,
                        alreadyActiveCount,
                        pausedBrokerCount,
                        errorCount,
                        inputMode)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                onProgress?.Invoke($"CRITICAL ERROR: Unable to save the batch report. {exception.Message}");
                throw;
            }

            LastGeneratedReportPath = reportPath;
            onReportSaved?.Invoke(reportPath);
            onProgress?.Invoke($"Batch report generated: {reportPath}");

            if (batchCancelled || token.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"Batch execution was cancelled. A partial report was generated at '{reportPath}'.",
                    token);
            }

            return (successCount, alreadyActiveCount, pausedBrokerCount, errorCount, reportPath);
        }

        /// <summary>
        /// Passe 2 : Relance groupée des contrats Broker après leur activation manuelle sur la page Web externe.
        /// - Bloque immédiatement toute tentative d'exécution croisée D000 / Q000.
        /// - Ouvre une seule session ESCWA pour le lot de reprise.
        /// - Exécute chaque contrat en phase BrokerResumeFromD0 (LI1J04D0 -> LI1J04D2 -> garde-fou SCNTT0 -> et VNI/LVDQ si Avec Fonds)
        ///   en fusionnant les étapes Passe 2 à la suite des étapes pré-D0 de Passe 1.
        /// - RÈGLE DE RÉTENTION CRITIQUE : ne retire de pending_broker_queue.json QUE les contrats confirmés ACTIVÉ (SUCCESS)
        ///   ou DÉJÀ ACTIF (ALREADY_ACTIVE). Conserve tout contrat en MISSING_IN_SCNTT0_AFTER_D2 ou en erreur JCL/SQL/réseau.
        /// </summary>
        public async Task<(
            int successCount,
            int alreadyActiveCount,
            int missingInScnttCount,
            int errorCount,
            int retainedInQueueCount,
            string reportPath)> ResumePendingBrokersAsync(
                IReadOnlyList<PendingBrokerActivationItem> itemsToResume,
                string targetEnvironment,
                string username,
                string password,
                string outputDir,
                Action<string>? onProgress,
                CancellationToken token,
                string? cusOverride = null,
                ActivationJobSelection? jobSelectionOverride = null,
                Action<ContractActivationTrace>? onContractCompleted = null,
                Action<BatchProgressInfo>? onBatchProgress = null,
                Action<ContractActivationTrace>? onContractStatusUpdated = null,
                Action<IReadOnlyList<PendingBrokerActivationItem>>? onBrokerQueueUpdated = null,
                Action<string>? onReportSaved = null)
        {
            ArgumentNullException.ThrowIfNull(itemsToResume);
            if (string.IsNullOrWhiteSpace(targetEnvironment))
            {
                throw new ArgumentException("Target environment is required.", nameof(targetEnvironment));
            }
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new ArgumentException("Mainframe username is required.", nameof(username));
            }
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                throw new ArgumentException("Output directory is required.", nameof(outputDir));
            }

            string normalizedTargetEnv = Settings.NormalizeEnvironmentSuffix(targetEnvironment);
            string shortEnv = Settings.NormalizeShortEnvironment(normalizedTargetEnv);

            // Règle 2 : Isolation stricte D000 vs Q000 avant toute ouverture de session ESCWA
            BrokerPendingQueueService.EnsureEnvironmentIsolation(itemsToResume, normalizedTargetEnv);

            List<PendingBrokerActivationItem> distinctItems = itemsToResume
                .GroupBy(i => i.QueueKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            if (distinctItems.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Aucun contrat Broker en attente sélectionné pour la reprise sur {normalizedTargetEnv}.");
            }

            ServicePointManager.DefaultConnectionLimit = 500;
            ServicePointManager.Expect100Continue = false;

            var resumeStopwatch = Stopwatch.StartNew();
            DateTime resumeStartTime = DateTime.Now;

            int successCount = 0;
            int alreadyActiveCount = 0;
            int missingInScnttCount = 0;
            int errorCount = 0;
            int retainedInQueueCount = 0;
            int processedItems = 0;
            bool resumeCancelled = false;

            var traces = new List<ContractActivationTrace>(distinctItems.Count);
            int totalItems = distinctItems.Count;

            onBatchProgress?.Invoke(
                new BatchProgressInfo
                {
                    CurrentItem = 0,
                    TotalItems = totalItems,
                    Status = "STARTING"
                });

            try
            {
                // Règle 3 : Pré-contrôle SQL non destructif optionnel avant soumission de LI1J04D0
                foreach (PendingBrokerActivationItem item in distinctItems)
                {
                    token.ThrowIfCancellationRequested();
                    BrokerWebPreCheckResult preCheck = await _brokerPreChecker
                        .CheckBeforeResumeAsync(
                            item.DemandId,
                            item.UconId,
                            item.ContractFormatted372,
                            token)
                        .ConfigureAwait(false);

                    if (preCheck.Status == BrokerWebPreCheckStatus.WarningNotConfirmed)
                    {
                        onProgress?.Invoke(
                            $"[PRÉ-CHECK BROKER {item.ContractFormatted372}] Avertissement : {preCheck.Detail}");
                    }
                }

                bool anyRequiresFunds = distinctItems.Any(i => i.ProductCategory.RequiresFundsAndVniJobs());
                onProgress?.Invoke(
                    $"[PASSE 2 BROKER {normalizedTargetEnv}] Connexion ESCWA unique pour relancer {totalItems} contrat(s) à partir de LI1J04D0...");

                await AuthenticateAndPreloadAsync(
                        shortEnv,
                        username,
                        password,
                        preloadBranch23: anyRequiresFunds,
                        onProgress,
                        token)
                    .ConfigureAwait(false);

                using var mainframeSemaphore = new SemaphoreSlim(
                    MaximumConcurrentMainframeExecutions,
                    MaximumConcurrentMainframeExecutions);

                for (int idx = 0; idx < distinctItems.Count; idx++)
                {
                    token.ThrowIfCancellationRequested();
                    PendingBrokerActivationItem item = distinctItems[idx];
                    var itemStopwatch = Stopwatch.StartNew();

                    string effectiveCus = !string.IsNullOrWhiteSpace(cusOverride)
                        ? cusOverride.Trim().ToUpperInvariant()
                        : (string.IsNullOrWhiteSpace(item.Cus) ? "MDEEM" : item.Cus.Trim().ToUpperInvariant());

                    ContractActivationTrace trace = CreatePass2TraceFromQueueItem(
                        item,
                        idx + 1,
                        shortEnv,
                        effectiveCus,
                        username);

                    onContractStatusUpdated?.Invoke(trace);

                    bool requiresFunds = item.ProductCategory.RequiresFundsAndVniJobs();
                    ActivationJobSelection effectiveResumeSelection = jobSelectionOverride != null
                        ? jobSelectionOverride.Clone()
                        : ActivationJobSelection.ForBrokerResumeFromD0(
                            includeFundsAndVni: requiresFunds,
                            includeOptionalPe01: requiresFunds && item.RequestedLvd1Pe01);

                    IBranch23FundSource? fundSource = requiresFunds && item.ResolvedFunds.Count > 0
                        ? new ConfiguredBranch23FundSource(item.ResolvedFunds)
                        : null;

                    try
                    {
                        await mainframeSemaphore.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            ReportBatchProgress(
                                onBatchProgress,
                                trace,
                                processedItems,
                                totalItems,
                                statusOverride: "RUNNING (PASSE 2 D0->D2)");

                            onProgress?.Invoke(
                                $"[PASSE 2 {idx + 1}/{totalItems}] Reprise Broker {trace.ResolvedContract} ({trace.JclContract}) — " +
                                $"{trace.CategoryDisplay} (Tentative #{item.ResumeAttemptCount + 1}).");

                            await _dataService
                                .ExecuteActivationSequenceAsync(
                                    trace.JclContract,
                                    trace.RawPremium,
                                    shortEnv,
                                    effectiveCus,
                                    trace.Bucp,
                                    trace.Cmdpmt,
                                    trace.ProcessCode,
                                    skipPrime: false,
                                    skipLogon: true,
                                    username,
                                    password,
                                    message =>
                                    {
                                        onProgress?.Invoke($"{trace.ResolvedContract}: {message}");
                                        onContractStatusUpdated?.Invoke(trace);
                                        int expectedSteps = trace.Steps.Count + (requiresFunds ? 4 : 2);
                                        int doneSteps = trace.Steps.Count(s => s.IsSuccess || s.IsSkipped || s.Status == "CompleteRc8");
                                        double fraction = Math.Clamp((doneSteps + 0.35) / Math.Max(2.0, expectedSteps + 1.0), 0.05, 0.95);
                                        ReportBatchProgress(
                                            onBatchProgress,
                                            trace,
                                            processedItems,
                                            totalItems,
                                            statusOverride: message,
                                            intraItemFraction: fraction);
                                    },
                                    token,
                                    trace,
                                    isBranch23: requiresFunds,
                                    branch23FundSource: fundSource,
                                    branch23ActivationOnly: Settings.Branch23Activation.Branch23ActivationOnly,
                                    jobSelection: effectiveResumeSelection,
                                    manualPaymentOverride: false,
                                    executionPhase: ActivationExecutionPhase.BrokerResumeFromD0)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            mainframeSemaphore.Release();
                        }

                        itemStopwatch.Stop();
                        trace.EndTime = DateTime.Now;
                        trace.TotalDurationMs = itemStopwatch.ElapsedMilliseconds;

                        if (!string.Equals(trace.FinalStatus, "PENDING_ASYNC_LISA_CREATION", StringComparison.OrdinalIgnoreCase))
                        {
                            trace.FinalStatus = "SUCCESS";
                            trace.LifecycleState = ContractExecutionLifecycleState.CompletedSuccess;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        itemStopwatch.Stop();
                        trace.EndTime = DateTime.Now;
                        trace.TotalDurationMs = itemStopwatch.ElapsedMilliseconds;
                        trace.FinalStatus = "CANCELLED";
                        trace.LifecycleState = ContractExecutionLifecycleState.Cancelled;
                        trace.FailureStage = "USER_CANCELLED";
                        trace.FailureReason = "Broker Pass 2 resume was cancelled by the user.";

                        BrokerQueueRetentionResult cancelRetention = await _brokerQueueService
                            .ApplyPass2OutcomeAsync(item.QueueKey, trace, CancellationToken.None)
                            .ConfigureAwait(false);
                        if (!cancelRetention.RemovedFromQueue)
                        {
                            retainedInQueueCount++;
                        }

                        traces.Add(trace);
                        onContractStatusUpdated?.Invoke(trace);
                        onContractCompleted?.Invoke(trace);
                        await NotifyBrokerQueueSnapshotAsync(normalizedTargetEnv, onBrokerQueueUpdated, CancellationToken.None)
                            .ConfigureAwait(false);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        itemStopwatch.Stop();
                        trace.EndTime = DateTime.Now;
                        trace.TotalDurationMs = itemStopwatch.ElapsedMilliseconds;

                        if (string.Equals(ex.Message, "ALREADY_ACTIVE", StringComparison.Ordinal))
                        {
                            trace.FinalStatus = "ALREADY_ACTIVE";
                            trace.LifecycleState = ContractExecutionLifecycleState.AlreadyActive;
                        }
                        else if (trace.IsMissingInScnttAfterD2 ||
                                 ex.Message.Contains("Absent de SCNTT0 après D2", StringComparison.OrdinalIgnoreCase))
                        {
                            trace.FinalStatus = "MISSING_IN_SCNTT0_AFTER_D2";
                            trace.LifecycleState = ContractExecutionLifecycleState.MissingInScnttAfterD2;
                            trace.FailureStage = "MISSING_IN_SCNTT0_AFTER_D2";
                            trace.FailureReason = "Absent de SCNTT0 après D2 — vérifier l'activation Web";
                        }
                        else
                        {
                            trace.FinalStatus = "FAILED";
                            trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                            if (string.IsNullOrWhiteSpace(trace.FailureStage) || trace.FailureStage == "NONE")
                            {
                                trace.FailureStage = "BROKER_RESUME_PASS2";
                            }
                            if (string.IsNullOrWhiteSpace(trace.FailureReason))
                            {
                                trace.FailureReason = ex.Message;
                            }
                        }
                    }

                    // Application stricte de la règle de rétention intelligente
                    BrokerQueueRetentionResult retention = await _brokerQueueService
                        .ApplyPass2OutcomeAsync(item.QueueKey, trace, CancellationToken.None)
                        .ConfigureAwait(false);

                    if (!retention.RemovedFromQueue)
                    {
                        retainedInQueueCount++;
                    }

                    if (string.Equals(trace.FinalStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                    {
                        successCount++;
                    }
                    else if (string.Equals(trace.FinalStatus, "ALREADY_ACTIVE", StringComparison.OrdinalIgnoreCase))
                    {
                        alreadyActiveCount++;
                    }
                    else if (trace.IsMissingInScnttAfterD2)
                    {
                        missingInScnttCount++;
                        errorCount++;
                    }
                    else
                    {
                        errorCount++;
                    }

                    processedItems++;
                    traces.Add(trace);
                    onContractStatusUpdated?.Invoke(trace);
                    onContractCompleted?.Invoke(trace);
                    ReportBatchProgress(onBatchProgress, trace, processedItems, totalItems);

                    await NotifyBrokerQueueSnapshotAsync(normalizedTargetEnv, onBrokerQueueUpdated, CancellationToken.None)
                        .ConfigureAwait(false);

                    onProgress?.Invoke(
                        $"[PASSE 2 {processedItems}/{totalItems}] {trace.ResolvedContract} -> {trace.FinalStatus} " +
                        $"({(retention.RemovedFromQueue ? "retiré de la file Broker" : "CONSERVÉ dans la file Broker : " + retention.Diagnostic)}).");
                }
            }
            catch (OperationCanceledException)
            {
                resumeCancelled = true;
                onProgress?.Invoke("Reprise Broker annulée. Génération du rapport partiel...");
            }

            resumeStopwatch.Stop();
            Directory.CreateDirectory(outputDir);

            string resumeReportPath = BuildBrokerResumeReportPath(
                outputDir,
                resumeCancelled || token.IsCancellationRequested);

            try
            {
                await WriteBrokerResumeReportAsync(
                        resumeReportPath,
                        resumeStartTime,
                        resumeStopwatch.ElapsedMilliseconds,
                        shortEnv,
                        cusOverride ?? "Par contrat",
                        traces,
                        resumeCancelled || token.IsCancellationRequested,
                        successCount,
                        alreadyActiveCount,
                        missingInScnttCount,
                        errorCount,
                        retainedInQueueCount)
                    .ConfigureAwait(false);
            }
            catch (IOException)
            {
                resumeReportPath = BuildBrokerResumeReportPath(
                    outputDir,
                    resumeCancelled || token.IsCancellationRequested,
                    includeUniqueSuffix: true);

                await WriteBrokerResumeReportAsync(
                        resumeReportPath,
                        resumeStartTime,
                        resumeStopwatch.ElapsedMilliseconds,
                        shortEnv,
                        cusOverride ?? "Par contrat",
                        traces,
                        resumeCancelled || token.IsCancellationRequested,
                        successCount,
                        alreadyActiveCount,
                        missingInScnttCount,
                        errorCount,
                        retainedInQueueCount)
                    .ConfigureAwait(false);
            }

            LastGeneratedReportPath = resumeReportPath;
            onReportSaved?.Invoke(resumeReportPath);
            onProgress?.Invoke($"Broker Pass 2 report generated: {resumeReportPath}");

            if (resumeCancelled || token.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"Broker resume was cancelled. Partial report saved at '{resumeReportPath}'.",
                    token);
            }

            return (
                successCount,
                alreadyActiveCount,
                missingInScnttCount,
                errorCount,
                retainedInQueueCount,
                resumeReportPath);
        }

        private async Task<BatchPreAnalyzedRow> PreAnalyzeSingleRowInternalAsync(
            BatchInputItem item,
            string shortEnvironment,
            string environmentSuffix,
            string cus,
            string bucp,
            string cmdpmt,
            string defaultProcess,
            bool skipPrime,
            string username,
            bool markAllAsBranch23,
            ActivationInputMode inputMode,
            ActivationJobSelection? jobSelection,
            IReadOnlyDictionary<string, string>? uiOverrides,
            SemaphoreSlim databaseSemaphore,
            Action<string>? onProgress,
            Action<ContractActivationTrace>? onContractStatusUpdated,
            CancellationToken token)
        {
            var rowStopwatch = Stopwatch.StartNew();
            bool itemIsDemandId = ExcelHelper.IsDemandIdInput(item.RawInput);

            IReadOnlyDictionary<string, string> effectiveOverrides = BuildEffectiveItemOverrides(
                inputMode,
                bucp,
                cmdpmt,
                defaultProcess,
                uiOverrides,
                item.Overrides);

            ContractActivationTrace trace = CreateInitialTrace(
                item,
                itemIsDemandId,
                shortEnvironment,
                cus,
                effectiveOverrides.TryGetValue("BUCP", out string? ovBucp) ? ovBucp : string.Empty,
                effectiveOverrides.TryGetValue("CMDPMT", out string? ovCmd) ? ovCmd : string.Empty,
                effectiveOverrides.TryGetValue("PROCESS", out string? ovProc) ? ovProc : string.Empty,
                skipPrime,
                username);

            trace.LifecycleState = ContractExecutionLifecycleState.PreAnalyzing;
            onContractStatusUpdated?.Invoke(trace);

            ActivationLookupResult lookup = new() { RawInput = item.RawInput, IsDemandId = itemIsDemandId };
            PreActivationRoutingInfo? routing = null;
            AutomaticActivationPlan? automaticPlan = null;

            await databaseSemaphore.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lookup = await _dataService
                    .ResolveContractForActivationAsync(
                        item.RawInput,
                        itemIsDemandId,
                        environmentSuffix,
                        token)
                    .ConfigureAwait(false);

                bool lookupAlreadyComplete =
                    lookup.FoundInElia &&
                    !string.IsNullOrWhiteSpace(lookup.ContractNumber) &&
                    !string.IsNullOrWhiteSpace(lookup.ProcessCode) &&
                    !string.IsNullOrWhiteSpace(lookup.ChannelCode) &&
                    (lookup.PaymentDate.HasValue ||
                     lookup.FirstPaymentDate.HasValue ||
                     lookup.ContractStartDate.HasValue ||
                     lookup.DemandCreationDate.HasValue);

                string demandCandidate = lookup.IsDemandId ? item.RawInput : lookup.DemandId;
                if (!lookupAlreadyComplete &&
                    !string.IsNullOrWhiteSpace(demandCandidate) &&
                    !string.Equals(demandCandidate, "N/A", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(demandCandidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    routing = await TryResolveRoutingAsync(
                            demandCandidate,
                            environmentSuffix,
                            onProgress,
                            token)
                        .ConfigureAwait(false);
                }

                bool forceBr23ForPlan = item.Branch23Override ?? markAllAsBranch23;

                automaticPlan = await _dataService
                    .ResolveAutomaticActivationPlanAsync(
                        item.RawInput,
                        lookup.IsDemandId,
                        environmentSuffix,
                        cus,
                        forceBr23ForPlan,
                        inputMode,
                        effectiveOverrides,
                        token,
                        lookup,
                        routing)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                rowStopwatch.Stop();
                trace.TotalDurationMs = rowStopwatch.ElapsedMilliseconds;
                trace.FinalStatus = "FAILED";
                trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                trace.FailureStage = "PRE_ANALYSIS_SQL_EXCEPTION";
                trace.FailureReason = ex.Message;

                return new BatchPreAnalyzedRow
                {
                    RowNumber = item.RowNumber,
                    RawInput = item.RawInput,
                    TestId = item.TestId,
                    IsDemandId = itemIsDemandId,
                    Environment = environmentSuffix,
                    Lookup = lookup,
                    Routing = routing,
                    Plan = null,
                    ExecutionGroup = BatchExecutionGroup.BlockedOrInvalid,
                    Trace = trace,
                    Branch23Override = item.Branch23Override,
                    CategoryOverride = item.CategoryOverride,
                    RowFunds = item.Funds,
                    EffectiveOverrides = effectiveOverrides,
                    BlockingReason = ex.Message
                };
            }
            finally
            {
                databaseSemaphore.Release();
            }

            PopulateTraceFromLookup(trace, lookup);
            if (routing != null)
            {
                AppendRoutingInformation(trace, routing);
            }

            if (automaticPlan != null)
            {
                ApplyAutomaticPlanToTrace(trace, automaticPlan);
            }

            // Surcharge de catégorie issue d'une colonne Excel optionnelle uniquement si autorisée ou si catégorie SQL inconnue
            if (item.CategoryOverride.HasValue &&
                (inputMode.AllowsManualOverrides() || trace.ProductCategory == ContractProductCategory.Unknown))
            {
                trace.ProductCategory = item.CategoryOverride.Value;
                trace.IsBranch23 = item.CategoryOverride.Value.RequiresFundsAndVniJobs();
                if (item.CategoryOverride.Value.IsC05() && string.IsNullOrWhiteSpace(trace.ProcessCode))
                {
                    trace.ProcessCode = "C05";
                    trace.Channel = "C05";
                }
            }

            string effectiveProcess = !string.IsNullOrWhiteSpace(trace.ProcessCode)
                ? trace.ProcessCode
                : trace.Channel;

            DistributionChannel distributionChannel = trace.DistributionChannel;
            bool alreadyActive = automaticPlan?.IsAlreadyActive == true || lookup.IsActiveInLisa;

            JclRoutingDecision jclDecision = JclRoutingPolicyService.Default.Resolve(
                productCategory: trace.ProductCategory,
                distributionChannel: distributionChannel,
                executionPhase: skipPrime
                    ? ActivationExecutionPhase.SkipPrimeReplay
                    : ActivationExecutionPhase.StandardOrMixedPass,
                processCode: effectiveProcess,
                productCode: trace.ProductCode,
                activeFundFeatureCount: trace.FundFeatureCount,
                resolvedFunds: trace.Branch23Funds,
                requestedSelection: jobSelection,
                skipPrime: skipPrime,
                branch23ActivationOnly: Settings.Branch23Activation.Branch23ActivationOnly,
                forceWithFunds: (item.Branch23Override ?? markAllAsBranch23) && !ContractProfileClassifier.IsC05Process(effectiveProcess),
                isAlreadyActiveInLisa: alreadyActive);

            trace.ProductCategory = jclDecision.ProductCategory;
            trace.IsBranch23 = jclDecision.ProductCategory.RequiresFundsAndVniJobs();
            trace.PlannedJclSummary = jclDecision.PlannedSequenceSummary;
            trace.NextPlannedJcl = jclDecision.NextPlannedJcl;
            trace.DeferredBrokerPostWebSteps = jclDecision.DeferredBrokerPostWebSteps;

            bool onlyRunningPostActivationBranch23Steps =
                trace.IsBranch23 &&
                jobSelection != null &&
                !jobSelection.RequiresPremelia &&
                jobSelection.HasAnyBranch23Step;

            bool bypassPrimeAndActiveChecks =
                skipPrime ||
                onlyRunningPostActivationBranch23Steps ||
                (jobSelection != null && !jobSelection.RunAddPrct && !jobSelection.UseSqlPrctInsert);

            // 1. Contrat déjà actif en LISA
            if (alreadyActive && !bypassPrimeAndActiveChecks)
            {
                rowStopwatch.Stop();
                trace.TotalDurationMs = rowStopwatch.ElapsedMilliseconds;
                trace.LifecycleState = ContractExecutionLifecycleState.AlreadyActive;
                trace.FinalStatus = "ALREADY_ACTIVE";
                trace.NextPlannedJcl = "-";

                return new BatchPreAnalyzedRow
                {
                    RowNumber = item.RowNumber,
                    RawInput = item.RawInput,
                    TestId = item.TestId,
                    IsDemandId = lookup.IsDemandId,
                    Environment = environmentSuffix,
                    Lookup = lookup,
                    Routing = routing,
                    Plan = automaticPlan,
                    JclDecision = jclDecision,
                    ExecutionGroup = BatchExecutionGroup.AlreadyActive,
                    Trace = trace,
                    Branch23Override = item.Branch23Override,
                    CategoryOverride = item.CategoryOverride,
                    RowFunds = item.Funds,
                    EffectiveOverrides = effectiveOverrides
                };
            }

            // 2. Validation complète ELIA / NO_CNT / Plan / Prime
            if (!ValidateLookupForActivation(item, lookup.IsDemandId, shortEnvironment, lookup, routing, trace))
            {
                rowStopwatch.Stop();
                trace.TotalDurationMs = rowStopwatch.ElapsedMilliseconds;
                trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                return CreateBlockedRow(item, lookup, routing, automaticPlan, jclDecision, trace, environmentSuffix, effectiveOverrides);
            }

            if (automaticPlan != null)
            {
                IReadOnlyList<ActivationPlanIssue> blockingIssues = automaticPlan
                    .Validate()
                    .Where(issue => issue.IsBlocking &&
                                    !(bypassPrimeAndActiveChecks &&
                                      (issue.Code == "ALREADY_ACTIVE" ||
                                       issue.Code == "PREMIUM_NOT_POSITIVE" ||
                                       issue.Code == "PREMIUM_CANDIDATE_COUNT_INVALID" ||
                                       issue.Code == "MULTIPLE_EXISTING_RECEIPTS" ||
                                       issue.Code == "PAYMENT_CANDIDATE_MISSING" ||
                                       issue.Code == "BUCP_MISSING" ||
                                       issue.Code == "CMDPMT_MISSING" ||
                                       issue.Code == "CHANNEL_NOT_SUPPORTED" ||
                                       issue.Code == "INVALID_PAYMENT_PAIR")))
                    .ToList();

                if (blockingIssues.Count > 0)
                {
                    rowStopwatch.Stop();
                    trace.TotalDurationMs = rowStopwatch.ElapsedMilliseconds;
                    trace.FinalStatus = "FAILED";
                    trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                    trace.FailureStage = "AUTOMATIC_PLAN_VALIDATION";
                    trace.FailureReason = string.Join(
                        " | ",
                        blockingIssues.Select(issue => $"{issue.Code}: {issue.Message}"));
                    return CreateBlockedRow(item, lookup, routing, automaticPlan, jclDecision, trace, environmentSuffix, effectiveOverrides);
                }

                if (!ContractNumberHelper.TryDeriveNoCnt(
                        automaticPlan.MainframeContractNumber,
                        allowTechnicalShortContract: true,
                        out long verifiedBatchNoCnt,
                        out _) ||
                    verifiedBatchNoCnt <= 0)
                {
                    rowStopwatch.Stop();
                    trace.TotalDurationMs = rowStopwatch.ElapsedMilliseconds;
                    trace.FinalStatus = "FAILED";
                    trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                    trace.FailureStage = "CONTRACT_NO_CNT_INVALID";
                    trace.FailureReason =
                        $"Sécurité minimale : NO_CNT LISA invalide ou non identifiable pour '{item.RawInput}'.";
                    return CreateBlockedRow(item, lookup, routing, automaticPlan, jclDecision, trace, environmentSuffix, effectiveOverrides);
                }
            }

            if (!HasPositivePremium(trace.RawPremium) &&
                !skipPrime &&
                !ContractProfileClassifier.IsC05Process(effectiveProcess))
            {
                rowStopwatch.Stop();
                trace.TotalDurationMs = rowStopwatch.ElapsedMilliseconds;
                ConfigurePremiumFailure(trace, lookup, shortEnvironment);
                trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                return CreateBlockedRow(item, lookup, routing, automaticPlan, jclDecision, trace, environmentSuffix, effectiveOverrides);
            }

            // 3. Classification dans le groupe d'exécution prioritaire de Sous-phase B
            BatchExecutionGroup group;
            if (jclDecision.PauseBeforeD0ForBrokerWeb)
            {
                group = jclDecision.EffectiveSelection.HasAnyStep
                    ? BatchExecutionGroup.BrokerWithPreD0Priority
                    : BatchExecutionGroup.BrokerZeroPreD0ImmediateQueue;
            }
            else
            {
                group = BatchExecutionGroup.BankContinuousExecution;
            }

            rowStopwatch.Stop();
            trace.DbLookupDurationMs = Math.Max(trace.DbLookupDurationMs, rowStopwatch.ElapsedMilliseconds);
            trace.LifecycleState = ContractExecutionLifecycleState.Ready;
            trace.FinalStatus = "READY";

            onProgress?.Invoke(
                $"Excel Row #{trace.RowNum} | Pré-analysé | Contrat={trace.ResolvedContract} | " +
                $"Catégorie={trace.CategoryDisplay} | Canal={trace.DistributionChannel.ToChannelBadge()} | " +
                $"Groupe={group} | Séquence={trace.PlannedJclSummary}");

            return new BatchPreAnalyzedRow
            {
                RowNumber = item.RowNumber,
                RawInput = item.RawInput,
                TestId = item.TestId,
                IsDemandId = lookup.IsDemandId,
                Environment = environmentSuffix,
                Lookup = lookup,
                Routing = routing,
                Plan = automaticPlan,
                JclDecision = jclDecision,
                ExecutionGroup = group,
                Trace = trace,
                Branch23Override = item.Branch23Override,
                CategoryOverride = item.CategoryOverride,
                RowFunds = item.Funds,
                EffectiveOverrides = effectiveOverrides
            };
        }

        private async Task ExecutePreAnalyzedRowAsync(
            BatchPreAnalyzedRow row,
            string shortEnvironment,
            string environmentSuffix,
            string cus,
            bool skipPrime,
            string username,
            string password,
            string? defaultBranch23Funds,
            ActivationJobSelection? jobSelection,
            bool manualPaymentOverride,
            int totalItems,
            SemaphoreSlim? mainframeSemaphore,
            ConcurrentBag<ContractActivationTrace> traces,
            Func<int> incrementProcessed,
            Func<int> getProcessed,
            Func<int> incrementSuccess,
            Func<int> incrementAlreadyActive,
            Func<int> incrementPausedBroker,
            Func<int> incrementError,
            Action<string>? onProgress,
            Action<ContractActivationTrace>? onContractCompleted,
            Action<BatchProgressInfo>? onBatchProgress,
            Action<ContractActivationTrace>? onContractStatusUpdated,
            Action<IReadOnlyList<PendingBrokerActivationItem>>? onBrokerQueueUpdated,
            CancellationToken token)
        {
            ContractActivationTrace trace = row.Trace;
            var contractStopwatch = Stopwatch.StartNew();
            bool traceAdded = false;

            string effectiveProcess = !string.IsNullOrWhiteSpace(trace.ProcessCode)
                ? trace.ProcessCode
                : trace.Channel;
            bool effectiveBranch23 = trace.ProductCategory.RequiresFundsAndVniJobs();
            IBranch23FundSource? branch23FundSource =
                BuildBranch23FundSource(effectiveBranch23, row.RowFunds, defaultBranch23Funds);

            bool hasRowPaymentOverride =
                row.EffectiveOverrides.ContainsKey("BUCP") ||
                row.EffectiveOverrides.ContainsKey("CMDPMT");

            try
            {
                token.ThrowIfCancellationRequested();

                if (mainframeSemaphore != null)
                {
                    await mainframeSemaphore.WaitAsync(token).ConfigureAwait(false);
                }

                try
                {
                    token.ThrowIfCancellationRequested();
                    trace.StartTime = DateTime.Now;
                    trace.FinalStatus = "RUNNING";
                    onContractStatusUpdated?.Invoke(trace);

                    ReportBatchProgress(
                        onBatchProgress,
                        trace,
                        getProcessed(),
                        totalItems,
                        statusOverride: "RUNNING");

                    onProgress?.Invoke(
                        $"Excel Row #{trace.RowNum}: Exécution {trace.ResolvedContract} ({trace.JclContract}) — " +
                        $"{trace.CategoryDisplay} | {trace.DistributionChannel.ToChannelBadge()}.");

                    await _dataService
                        .ExecuteActivationSequenceAsync(
                            trace.JclContract,
                            trace.RawPremium,
                            shortEnvironment,
                            cus,
                            trace.Bucp,
                            trace.Cmdpmt,
                            effectiveProcess,
                            skipPrime,
                            skipLogon: true,
                            username,
                            password,
                            message =>
                            {
                                onProgress?.Invoke($"{trace.ResolvedContract}: {message}");
                                onContractStatusUpdated?.Invoke(trace);
                                int totalSteps = effectiveBranch23 ? 8 : 5;
                                int doneSteps = trace.Steps?.Count(s => s.IsSuccess || s.IsSkipped || s.Status == "CompleteRc8") ?? 0;
                                double fraction = Math.Clamp((doneSteps + 0.35) / (totalSteps + 1.0), 0.05, 0.95);
                                ReportBatchProgress(
                                    onBatchProgress,
                                    trace,
                                    getProcessed(),
                                    totalItems,
                                    statusOverride: message,
                                    intraItemFraction: fraction);
                            },
                            token,
                            trace,
                            effectiveBranch23,
                            branch23FundSource,
                            branch23ActivationOnly: Settings.Branch23Activation.Branch23ActivationOnly,
                            jobSelection: jobSelection,
                            manualPaymentOverride: manualPaymentOverride || hasRowPaymentOverride,
                            executionPhase: skipPrime
                                ? ActivationExecutionPhase.SkipPrimeReplay
                                : ActivationExecutionPhase.StandardOrMixedPass)
                        .ConfigureAwait(false);
                }
                finally
                {
                    mainframeSemaphore?.Release();
                }

                contractStopwatch.Stop();
                trace.EndTime = DateTime.Now;
                trace.TotalDurationMs += contractStopwatch.ElapsedMilliseconds;

                // Cas Broker mis en pause avant LI1J04D0 (jamais compté comme erreur !)
                if (trace.IsPausedForBrokerWeb)
                {
                    trace.FinalStatus = "WAITING_BROKER_WEB";
                    trace.LifecycleState = ContractExecutionLifecycleState.WaitingBrokerManualWeb;

                    AddTraceOnce(traces, trace, ref traceAdded);
                    incrementPausedBroker();
                    int doneBroker = incrementProcessed();
                    onContractStatusUpdated?.Invoke(trace);
                    onContractCompleted?.Invoke(trace);
                    ReportBatchProgress(onBatchProgress, trace, doneBroker, totalItems, statusOverride: "WAITING_BROKER_WEB");

                    await NotifyBrokerQueueSnapshotAsync(environmentSuffix, onBrokerQueueUpdated, token)
                        .ConfigureAwait(false);

                    onProgress?.Invoke(
                        $"[{doneBroker}/{totalItems}] Excel Row #{trace.RowNum} Mis en pause avant LI1J04D0 (File Web Broker) : " +
                        $"{trace.ResolvedContract} ({trace.CategoryDisplay}, {trace.TotalDurationMs / 1000.0:F1}s).");
                    return;
                }

                trace.FinalStatus = string.Equals(
                        trace.LisaInternalId,
                        "PENDING_ASYNC_LISA_CREATION",
                        StringComparison.OrdinalIgnoreCase)
                    ? "PENDING_ASYNC_LISA_CREATION"
                    : "SUCCESS";

                AddTraceOnce(traces, trace, ref traceAdded);
                incrementSuccess();
                int currentSuccess = incrementProcessed();
                onContractStatusUpdated?.Invoke(trace);
                onContractCompleted?.Invoke(trace);
                ReportBatchProgress(onBatchProgress, trace, currentSuccess, totalItems);

                onProgress?.Invoke(
                    $"[{currentSuccess}/{totalItems}] Excel Row #{trace.RowNum} Activé : {trace.ResolvedContract} " +
                    $"({trace.CategoryDisplay}, {trace.TotalDurationMs / 1000.0:F1}s).");
            }
            catch (OperationCanceledException)
            {
                contractStopwatch.Stop();
                trace.EndTime = DateTime.Now;
                trace.TotalDurationMs += contractStopwatch.ElapsedMilliseconds;
                trace.FinalStatus = "CANCELLED";
                trace.LifecycleState = ContractExecutionLifecycleState.Cancelled;

                if (string.IsNullOrWhiteSpace(trace.FailureStage) || trace.FailureStage == "NONE")
                {
                    trace.FailureStage = "USER_CANCELLED";
                }
                if (string.IsNullOrWhiteSpace(trace.FailureReason))
                {
                    trace.FailureReason = "Batch execution was cancelled by the user.";
                }

                AddTraceOnce(traces, trace, ref traceAdded);
                onContractStatusUpdated?.Invoke(trace);
                onContractCompleted?.Invoke(trace);
                throw;
            }
            catch (Exception exception)
            {
                contractStopwatch.Stop();
                trace.EndTime = DateTime.Now;
                trace.TotalDurationMs += contractStopwatch.ElapsedMilliseconds;

                int processed = incrementProcessed();

                if (string.Equals(exception.Message, "ALREADY_ACTIVE", StringComparison.Ordinal))
                {
                    trace.FinalStatus = "ALREADY_ACTIVE";
                    trace.LifecycleState = ContractExecutionLifecycleState.AlreadyActive;
                    AddTraceOnce(traces, trace, ref traceAdded);
                    incrementAlreadyActive();
                    onContractStatusUpdated?.Invoke(trace);
                    onContractCompleted?.Invoke(trace);
                    ReportBatchProgress(onBatchProgress, trace, processed, totalItems);
                    onProgress?.Invoke(
                        $"[{processed}/{totalItems}] Excel Row #{trace.RowNum} Déjà actif en LISA : {trace.ResolvedContract}.");
                    return;
                }

                if (!trace.IsMissingInScnttAfterD2)
                {
                    trace.FinalStatus = "FAILED";
                    trace.LifecycleState = ContractExecutionLifecycleState.Failed;
                }

                if (string.IsNullOrWhiteSpace(trace.FailureReason))
                {
                    trace.FailureReason = exception.Message;
                }
                if (string.IsNullOrWhiteSpace(trace.FailureStage) || trace.FailureStage == "NONE")
                {
                    trace.FailureStage = "BATCH_ITEM_EXECUTION";
                }

                AddTraceOnce(traces, trace, ref traceAdded);
                incrementError();
                onContractStatusUpdated?.Invoke(trace);
                onContractCompleted?.Invoke(trace);
                ReportBatchProgress(onBatchProgress, trace, processed, totalItems);
                onProgress?.Invoke(
                    $"[{processed}/{totalItems}] Excel Row #{row.RowNumber} Échec : {row.RawInput}. Stage={trace.FailureStage}. {trace.FailureReason}");
            }
        }

        private async Task NotifyBrokerQueueSnapshotAsync(
            string environmentSuffix,
            Action<IReadOnlyList<PendingBrokerActivationItem>>? onBrokerQueueUpdated,
            CancellationToken token)
        {
            if (onBrokerQueueUpdated == null)
            {
                return;
            }

            try
            {
                IReadOnlyList<PendingBrokerActivationItem> currentQueue =
                    await _brokerQueueService
                        .GetItemsByEnvironmentAsync(environmentSuffix, includeCompleted: false, token)
                        .ConfigureAwait(false);
                onBrokerQueueUpdated(currentQueue);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"[BatchActivationService] Broker queue callback warning: {ex.Message}");
            }
        }

        private async Task<PreActivationRoutingInfo?> TryResolveRoutingAsync(
            string demandId,
            string environmentSuffix,
            Action<string>? onProgress,
            CancellationToken token)
        {
            try
            {
                PreActivationRoutingInfo routing =
                    await _dataService
                        .ResolvePreActivationRoutingInEnvironmentAsync(demandId, environmentSuffix, token)
                        .ConfigureAwait(false);

                return routing.RoutingStatus == PreActivationRoutingStatus.DemandNotFound
                    ? null
                    : routing;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                onProgress?.Invoke(
                    $"Routing warning for Demand {demandId}: {exception.Message}.");
                return null;
            }
        }
    }
}
