using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Services.Branch23Activation;
using AutoActivator.Sql;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    public sealed partial class ActivationDataService
    {
        private sealed class NoOpPausedBrokerJobRunner : IBranch23JobRunner
        {
            public Task<Branch23JobOutcome> RunAsync(
                string jobName,
                string subJobName,
                IReadOnlyDictionary<string, string> variables,
                CancellationToken token)
            {
                throw new InvalidOperationException(
                    $"Sécurité routage Broker : aucun JCL ('{jobName}') ne doit être soumis lors d'une pause pré-D0 sans facturation.");
            }
        }

        private async Task<string?> ResolveBranch23LisaInternalIdAsync(
            ContractActivationTrace? trace,
            string jclContract,
            string envSuffix,
            CancellationToken token)
        {
            var candidates = new List<(string Value, bool IsDemand)>();

            if (trace != null)
            {
                if (!IsMissingValue(trace.ResolvedContract))
                {
                    candidates.Add((trace.ResolvedContract, false));
                }

                if (!IsMissingValue(trace.RawInput))
                {
                    candidates.Add((trace.RawInput, trace.IsDemandId));
                }
            }

            if (!string.IsNullOrWhiteSpace(jclContract))
            {
                candidates.Add((jclContract, false));
            }

            foreach (var candidate in candidates.Distinct())
            {
                ActivationLookupResult lookup =
                    await ResolveContractForActivationAsync(
                            candidate.Value,
                            candidate.IsDemand,
                            envSuffix,
                            token)
                        .ConfigureAwait(false);

                if (!IsMissingValue(lookup.LisaInternalId))
                {
                    if (trace != null)
                    {
                        trace.LisaInternalId = lookup.LisaInternalId;
                    }

                    return lookup.LisaInternalId;
                }
            }

            return null;
        }

        private async Task<string?> WaitForFinalLisaCreationAsync(
            ContractActivationTrace? trace,
            string jclContract,
            string envSuffix,
            Action<string>? onProgress,
            CancellationToken token)
        {
            const int maxAttempts = 60;
            const int delayMilliseconds = 5000;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                string? lisaInternalId =
                    await ResolveBranch23LisaInternalIdAsync(
                            trace,
                            jclContract,
                            envSuffix,
                            token)
                        .ConfigureAwait(false);

                if (!IsMissingValue(lisaInternalId))
                {
                    if (trace != null)
                    {
                        trace.LisaInternalId = lisaInternalId!;
                        if (!IsMissingValue(trace.ResolvedContract))
                        {
                            trace.LisaContractNumber = trace.ResolvedContract;
                        }
                    }

                    onProgress?.Invoke($"Final LISA validation succeeded. NO_CNT={lisaInternalId}.");
                    return lisaInternalId;
                }

                onProgress?.Invoke(
                    $"Waiting for final LISA creation in LV.SCNTT0 ({attempt}/{maxAttempts}).");

                if (attempt < maxAttempts)
                {
                    await Task.Delay(delayMilliseconds, token).ConfigureAwait(false);
                }
            }

            return null;
        }

        private static async Task<(IReadOnlyList<string> Funds, string Source)>
            ResolveBranch23PreActivationFundsAsync(
                ContractActivationTrace? trace,
                string jclContract,
                string envSuffix,
                IBranch23FundSource? fallbackSource,
                CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string environment = Settings.NormalizeEnvironmentSuffix(envSuffix);
            var database = new DatabaseManager(environment);
            string? demandId = !IsMissingValue(trace?.DemandId)
                ? trace!.DemandId.Trim()
                : trace != null && trace.IsDemandId && !IsMissingValue(trace.RawInput)
                    ? trace.RawInput.Trim() : null;
            string? external = !IsMissingValue(trace?.ResolvedContract)
                ? trace!.ResolvedContract.Trim() : null;
            decimal? selectedSequence = null;
            decimal? resolvedUconId = !IsMissingValue(trace?.EliaUconId) &&
                                      decimal.TryParse(trace!.EliaUconId, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal parsedUcon)
                ? parsedUcon
                : null;
            string stage = "initialization";

            try
            {
                if (!string.IsNullOrWhiteSpace(demandId))
                {
                    if (!decimal.TryParse(demandId, NumberStyles.None,
                            CultureInfo.InvariantCulture, out decimal numericDemand) || numericDemand <= 0)
                        throw new InvalidOperationException("Invalid ELIA Demand ID.");

                    stage = "TB5HELT fund attachment context";
                    var attachment = await ResolveBranch23FundAttachmentAsync(
                        database, environment, numericDemand, jclContract, token)
                        .ConfigureAwait(false);
                    selectedSequence = attachment.Sequence;
                    resolvedUconId = attachment.EliaContractId;
                    string attachmentDiagnostic =
                        "TB5HELT: ELIA=" + attachment.EliaContractId.ToString(CultureInfo.InvariantCulture) +
                        "; target sequence=" +
                        attachment.Sequence.ToString(CultureInfo.InvariantCulture);
                    Debug.WriteLine("[BR23 FUND CONTEXT] " + attachmentDiagnostic);

                    stage = "GET_CONTRACT_BY_DEMAND";
                    using DataTable contracts = await database.GetDataAsync(
                        SqlQueries.GetQuery(stage, environment),
                        new Dictionary<string, object> { ["@DemandId"] = numericDemand }, token)
                        .ConfigureAwait(false);
                    if (contracts.Rows.Count > 0)
                    {
                        string? linked = GetString(contracts.Rows[0], "ContractNumber")
                            ?? GetString(contracts.Rows[0], "IT5UCONLREFEXN");
                        if (!IsMissingValue(linked))
                        {
                            if (!string.Equals(FormatContractStatic(linked),
                                    FormatContractStatic(jclContract), StringComparison.Ordinal))
                                throw new InvalidOperationException(
                                    "Demand ID and activation contract do not match.");
                            external = linked;
                        }
                    }

                    stage = "GET_ELIA_FUND_FEATURES_BY_DEMAND";
                    using DataTable table = await database.GetDataAsync(
                        SqlQueries.GetQuery(stage, environment),
                        new Dictionary<string, object> { ["@DemandId"] = numericDemand }, token)
                        .ConfigureAwait(false);
                    ValidateBranch23FundAttachment(table, attachment.EliaContractId);
                    var automatic = SelectAutomaticBranch23Funds(table, selectedSequence);
                    if (automatic.Count > 0)
                        return (automatic, "ELIA TB5UGFF by Demand ID " + demandId + "; " + attachmentDiagnostic);

                    stage = "GET_ELIA_PREMIUM_FUNDS_BY_DEMAND";
                    using DataTable premiumFunds = await database.GetDataAsync(
                        SqlQueries.GetQuery(stage, environment),
                        new Dictionary<string, object> { ["@DemandId"] = numericDemand }, token)
                        .ConfigureAwait(false);
                    ValidateBranch23FundAttachment(premiumFunds, attachment.EliaContractId);
                    var premiumAutomatic = SelectAutomaticBranch23PremiumFunds(
                        premiumFunds, selectedSequence);
                    if (premiumAutomatic.Count > 0)
                        return (premiumAutomatic, "ELIA TB5UPRF by Demand ID " + demandId + "; " + attachmentDiagnostic);
                }

                string compact = CompactBranch23External(external);
                if (compact.Length != 12)
                {
                    string supplied = CompactBranch23External(jclContract);
                    if (supplied.Length == 12)
                        external = jclContract;
                    else
                    {
                        string technical = FormatContractStatic(jclContract);
                        if (technical.Length != 9 || technical.Any(c => c < '0' || c > '9'))
                            throw new InvalidOperationException("Invalid technical contract number.");
                        string life = Settings.DbConfig.GetLifeDatabase(environment);
                        string qualifiedLife = "[" + life.Replace("]", "]]") + "]";
                        stage = "Resolve exact external ELIA contract";
                        string query = $@"
SELECT DISTINCT LTRIM(RTRIM(u.IT5UCONLREFEXN)) AS ContractNumber, u.IT5UCONAIDN AS EliaContractId
FROM {qualifiedLife}.[FJ1].[TB5UCON] AS u WITH (NOLOCK)
CROSS APPLY
(
    SELECT REPLACE(REPLACE(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '-', ''), ' ', '') AS Compact
) AS normalized
WHERE LEN(normalized.Compact) = 12
  AND SUBSTRING(normalized.Compact, 2, 9) = @TechnicalContract;";
                        using DataTable matches = await database.GetDataAsync(query,
                            new Dictionary<string, object> { ["@TechnicalContract"] = technical }, token)
                            .ConfigureAwait(false);
                        if (matches.Rows.Count > 1)
                            throw new InvalidOperationException(
                                "Multiple external ELIA contracts match the technical number; provide the full contract.");
                        if (matches.Rows.Count == 1)
                        {
                            external = GetString(matches.Rows[0], "ContractNumber");
                            if (!resolvedUconId.HasValue &&
                                decimal.TryParse(GetString(matches.Rows[0], "EliaContractId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal uconVal))
                            {
                                resolvedUconId = uconVal;
                            }
                        }
                    }
                }

                if (!IsMissingValue(external))
                {
                    if (!string.Equals(FormatContractStatic(external),
                            FormatContractStatic(jclContract), StringComparison.Ordinal))
                        throw new InvalidOperationException("Resolved external contract does not match activation target.");
                    stage = "GET_ELIA_FUND_FEATURES_BY_CONTRACT";
                    using DataTable table = await database.GetDataAsync(
                        SqlQueries.GetQuery(stage, environment),
                        new Dictionary<string, object> { ["@ContractNumber"] = external! }, token)
                        .ConfigureAwait(false);
                    var automatic = SelectAutomaticBranch23Funds(table, selectedSequence);
                    if (automatic.Count > 0)
                        return (automatic, "ELIA TB5UGFF by contract " + external);

                    stage = "GET_ELIA_PREMIUM_FUNDS_BY_CONTRACT";
                    using DataTable premiumFunds = await database.GetDataAsync(
                        SqlQueries.GetQuery(stage, environment),
                        new Dictionary<string, object> { ["@ContractNumber"] = external! }, token)
                        .ConfigureAwait(false);
                    var premiumAutomatic = SelectAutomaticBranch23PremiumFunds(
                        premiumFunds, selectedSequence);
                    if (premiumAutomatic.Count > 0)
                        return (premiumAutomatic, "ELIA TB5UPRF by contract " + external);
                }

                // Dynamic inspection of FJ1.TB5UFML when TB5UGFF/TB5UPRF had 0 active rows
                if (resolvedUconId.HasValue && SqlQueries.ContainsQuery("FJ1.TB5UFML", environment))
                {
                    stage = "FJ1.TB5UFML";
                    using DataTable fmlTable = await database.GetDataAsync(
                        SqlQueries.GetQuery(stage, environment),
                        new Dictionary<string, object> { ["@EliaId"] = resolvedUconId.Value },
                        token).ConfigureAwait(false);

                    int? targetAve = selectedSequence.HasValue && selectedSequence.Value <= int.MaxValue
                        ? (int)selectedSequence.Value
                        : null;
                    IReadOnlyList<EliaFundFeature> fmlFeatures =
                        PreActivationRoutingService.ExtractActiveFormulaFundFeatures(fmlTable, targetAve);
                    var fmlCodes = fmlFeatures
                        .Select(f => f.NormalizedFundCode)
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (fmlCodes.Count > 0)
                    {
                        return (fmlCodes, $"ELIA TB5UFML by UCON {resolvedUconId.Value}");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                Debug.WriteLine($"[BR23 FUND RESOLUTION] Stage={stage}; Environment={environment}; Error={exception}");
            }

            try
            {
                var fundService = new Branch23FundService(environment);
                IReadOnlyList<string> lisaFunds = await fundService
                    .DiscoverContractFundsFromLisaAsync(jclContract, token)
                    .ConfigureAwait(false);
                if (lisaFunds.Count > 0)
                {
                    return (lisaFunds, "LISA LV000FD0.LV.FMVDT0");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BR23 LISA FUND FALLBACK] {ex.Message}");
            }

            if (fallbackSource != null)
            {
                IReadOnlyList<string> configured = await fallbackSource.GetContractFundsAsync(
                    jclContract, environment, token).ConfigureAwait(false);
                var fallback = new List<string>();
                foreach (string code in configured) AddBranch23Fund(fallback, code);
                if (fallback.Count > 0)
                    return (fallback.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        "Configured fallback: no automatic ELIA fund resolved");
            }
            return (Array.Empty<string>(), "No fund resolved from ELIA, LISA or configured fallback");
        }

        private static async Task<(decimal EliaContractId, decimal Sequence)>
            ResolveBranch23FundAttachmentAsync(
                DatabaseManager database,
                string environment,
                decimal demandId,
                string targetContract,
                CancellationToken token)
        {
            string life = Settings.DbConfig.GetLifeDatabase(environment);
            if (string.IsNullOrWhiteSpace(life))
                throw new InvalidOperationException("LIFE database is not configured.");
            string qualifiedLife = "[" + life.Replace("]", "]]") + "]";
            string query = $@"
SELECT DISTINCT
    h.IT5UCONAIDN AS EliaContractId,
    h.IT5HELTNSEQCON AS ContractSequence,
    h.IT5HELTNSEQAVEREF AS ReferenceAddendumSequence,
    h.IT5HELTNSEQAVENOU AS NewAddendumSequence,
    u.IT5UCONLREFEXN AS ContractNumber
FROM {qualifiedLife}.[FJ1].[TB5HDMD] AS d WITH (NOLOCK)
INNER JOIN {qualifiedLife}.[FJ1].[TB5HELT] AS h WITH (NOLOCK)
    ON (
           h.IT5HDMDAIDN = d.IT5HDMDAIDN
        OR (d.IT5HDMDAIDNDMDREF IS NOT NULL AND d.IT5HDMDAIDNDMDREF > 0 AND h.IT5HDMDAIDN = d.IT5HDMDAIDNDMDREF)
        OR (d.IT5HDMDAIDNDMDLIE IS NOT NULL AND d.IT5HDMDAIDNDMDLIE > 0 AND h.IT5HDMDAIDN = d.IT5HDMDAIDNDMDLIE)
       )
LEFT JOIN {qualifiedLife}.[FJ1].[TB5UCON] AS u WITH (NOLOCK)
    ON u.IT5UCONAIDN = h.IT5UCONAIDN
WHERE d.IT5HDMDAIDN = @DemandId;";
            using DataTable context = await database.GetDataAsync(
                query,
                new Dictionary<string, object> { ["@DemandId"] = demandId },
                token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (context.Rows.Count == 0)
                throw new InvalidOperationException(
                    "BR23_ATTACHMENT_NOT_FOUND: no contract attachment found in TB5HELT for this demand.");

            string target = FormatContractStatic(targetContract);
            if (target.Length != 9 || target.Any(c => c < '0' || c > '9'))
                throw new InvalidOperationException(
                    "BR23_ATTACHMENT_CONTRACT_MISMATCH: invalid 9-digit target contract.");

            List<DataRow> matchingRows = context.AsEnumerable()
                .Where(r =>
                {
                    string? linked = GetString(r, "ContractNumber");
                    return IsMissingValue(linked) ||
                           string.Equals(FormatContractStatic(linked), target, StringComparison.Ordinal);
                })
                .ToList();

            if (matchingRows.Count == 0)
                throw new InvalidOperationException(
                    "BR23_ATTACHMENT_CONTRACT_MISMATCH: the demand attachment does not confirm the activation target.");

            DataRow row = matchingRows
                .OrderByDescending(r => TryReadAttachmentInteger(r, "NewAddendumSequence"))
                .ThenByDescending(r => TryReadAttachmentInteger(r, "ReferenceAddendumSequence"))
                .First();

            decimal id = ReadBranch23AttachmentInteger(row, "EliaContractId");
            decimal contractSequence = TryReadAttachmentInteger(row, "ContractSequence");
            decimal referenceSequence = TryReadAttachmentInteger(row, "ReferenceAddendumSequence");
            decimal newSequence = TryReadAttachmentInteger(row, "NewAddendumSequence");
            if (id <= 0)
                throw new InvalidOperationException("Invalid ELIA attachment contract identifier.");

            // Sur C05 / avenant, NewAddendumSequence (IT5HELTNSEQAVENOU) porte la séquence cible de l'avenant
            decimal effectiveSequence = newSequence > 0
                ? newSequence
                : referenceSequence > 0
                    ? referenceSequence
                    : contractSequence;

            Debug.WriteLine("[BR23 ATTACHMENT] " + FormatDataRow(row));
            return (id, effectiveSequence);
        }

        private static decimal TryReadAttachmentInteger(DataRow row, string column)
        {
            string? text = GetString(row, column);
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value) &&
                   value >= 0 &&
                   decimal.Truncate(value) == value
                ? value
                : 0m;
        }

        private static decimal ReadBranch23AttachmentInteger(DataRow row, string column)
        {
            string? text = GetString(row, column);
            if (!decimal.TryParse(text, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out decimal value) ||
                value < 0 || decimal.Truncate(value) != value)
                throw new InvalidOperationException("Invalid or missing attachment integer: " + column);
            return value;
        }

        private static void ValidateBranch23FundAttachment(DataTable table, decimal expectedId)
        {
            foreach (DataRow row in table.Rows)
            {
                if (ReadBranch23AttachmentInteger(row, "EliaContractId") != expectedId)
                    throw new InvalidOperationException(
                        "BR23_FUND_CONTRACT_MISMATCH: fund rows belong to a different " +
                        "ELIA contract than the verified demand attachment.");
            }
        }

        private static string CompactBranch23External(string? value) =>
            CleanInput(value).Replace("-", string.Empty).Replace(" ", string.Empty);

        private static IReadOnlyList<string> SelectAutomaticBranch23Funds(
            DataTable table, decimal? requestedSequence)
        {
            if (table.Rows.Count == 0) return Array.Empty<string>();
            foreach (string column in new[] { "EliaContractId", "AddendumSequence", "FundCode", "SecondaryFundCode" })
                if (!table.Columns.Contains(column))
                    throw new InvalidOperationException("Missing ELIA fund result column: " + column);

            var rows = table.AsEnumerable().ToList();
            var identities = rows.Select(row => GetString(row, "EliaContractId"))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (identities.Count != 1 || IsMissingValue(identities[0]))
                throw new InvalidOperationException("Ambiguous or missing ELIA contract identity in fund results.");

            var sequences = new Dictionary<decimal, List<DataRow>>();
            foreach (DataRow row in rows)
            {
                if (!decimal.TryParse(GetString(row, "AddendumSequence"), NumberStyles.Number,
                        CultureInfo.InvariantCulture, out decimal sequence))
                    throw new InvalidOperationException("Missing or invalid fund addendum sequence.");
                if (!sequences.TryGetValue(sequence, out List<DataRow>? group))
                {
                    group = new List<DataRow>();
                    sequences.Add(sequence, group);
                }
                group.Add(row);
            }
            decimal selected;
            if (requestedSequence.HasValue && requestedSequence.Value > 0 && sequences.ContainsKey(requestedSequence.Value))
            {
                selected = requestedSequence.Value;
            }
            else if (requestedSequence.HasValue && requestedSequence.Value > 0 && sequences.Keys.Any(k => k <= requestedSequence.Value))
            {
                selected = sequences.Keys.Where(k => k <= requestedSequence.Value).Max();
            }
            else
            {
                selected = sequences.Keys.Max();
            }
            var funds = new List<string>();
            foreach (DataRow row in sequences[selected])
            {
                string? primary = GetString(row, "FundCode");
                string? secondary = GetString(row, "SecondaryFundCode");
                if (!string.IsNullOrWhiteSpace(primary))
                {
                    AddBranch23Fund(funds, primary);
                }
                if (!string.IsNullOrWhiteSpace(secondary))
                {
                    AddBranch23Fund(funds, secondary);
                }
                Debug.WriteLine("[BR23 FUND] " + FormatDataRow(row));
            }
            return funds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IReadOnlyList<string> SelectAutomaticBranch23PremiumFunds(
            DataTable table,
            decimal? requestedSequence)
        {
            if (table.Rows.Count == 0)
                return Array.Empty<string>();

            foreach (string column in new[]
            {
                "EliaContractId", "AddendumSequence", "GuaranteeCode",
                "PremiumGroupType", "FundCode", "SecondaryFundCode"
            })
            {
                if (!table.Columns.Contains(column))
                    throw new InvalidOperationException("Missing TB5UPRF result column: " + column);
            }

            return SelectAutomaticBranch23Funds(table, requestedSequence);
        }

        private static void AddBranch23Fund(ICollection<string> funds, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                funds.Add(value.Trim().ToUpperInvariant());
            }
        }

        private async Task<PreActivationRoutingInfo?> TryResolveExecutionRoutingAsync(
            ContractActivationTrace? trace,
            string environment,
            CancellationToken token)
        {
            if (trace == null)
            {
                return null;
            }

            string? demandId = null;

            if (!IsMissingValue(trace.DemandId))
            {
                demandId = trace.DemandId.Trim();
            }
            else if (trace.IsDemandId && !IsMissingValue(trace.RawInput))
            {
                demandId = trace.RawInput.Trim();
            }

            if (string.IsNullOrWhiteSpace(demandId))
            {
                return null;
            }

            try
            {
                PreActivationRoutingInfo routing =
                    await _preActivationRoutingService
                        .ResolveFromDemandInEnvironmentAsync(demandId, environment, token)
                        .ConfigureAwait(false);

                if (routing.RoutingStatus == PreActivationRoutingStatus.DemandNotFound)
                {
                    return null;
                }

                return routing;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Debug.WriteLine(
                    $"[PreActivationRouting] Unable to resolve Demand ID '{demandId}' in '{environment}': {exception.Message}");
                return null;
            }
        }

        private static void ApplyRoutingToTrace(
            ContractActivationTrace trace,
            PreActivationRoutingInfo routing)
        {
            ArgumentNullException.ThrowIfNull(trace);
            ArgumentNullException.ThrowIfNull(routing);

            if (!string.IsNullOrWhiteSpace(routing.ProductCode))
                trace.ProductCode = routing.ProductCode.Trim();
            if (!string.IsNullOrWhiteSpace(routing.ProcessCode))
                trace.ProcessCode = routing.ProcessCode.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(routing.ChannelCode))
                trace.EliaChannelCode = routing.ChannelCode.Trim();
            if (!string.IsNullOrWhiteSpace(routing.ApplicationChannelCode))
                trace.ApplicationChannelCode = routing.ApplicationChannelCode.Trim();
            if (!string.IsNullOrWhiteSpace(routing.DemandStatus))
                trace.DemandStatus = routing.DemandStatus.Trim();
            if (routing.DemandId > 0)
                trace.DemandId = routing.DemandId.ToString(CultureInfo.InvariantCulture);
            if (routing.EliaContractId.HasValue)
                trace.EliaUconId = routing.EliaContractId.Value.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(routing.ContractNumber))
                trace.ResolvedContract = routing.ContractNumber.Trim();
            if (routing.PremiumSequence.HasValue)
                trace.PremiumSequence = routing.PremiumSequence.Value.ToString(CultureInfo.InvariantCulture);
            if (routing.GrossPremium.HasValue)
                trace.RawPremium = routing.GrossPremium.Value.ToString("0.00", CultureInfo.InvariantCulture);
            if (routing.NetPremium.HasValue)
                trace.NetPremium = routing.NetPremium.Value.ToString("0.00", CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(routing.PaymentMethodCode))
                trace.PaymentMethodCode = routing.PaymentMethodCode.Trim();
            if (!string.IsNullOrWhiteSpace(routing.PremiumGroupType))
                trace.PremiumGroupType = routing.PremiumGroupType.Trim();

            trace.FundFeatureCount = routing.ActiveFundFeatureCount;
            trace.HistoricalFundFeatureCount = routing.HistoricalFundFeatureCount;
            trace.FormulaFeatureCount = routing.FormulaFeatureCount;
            trace.ProductCategory = routing.ProductCategory;
            trace.DistributionChannel = routing.DistributionChannel;
            trace.PlannedJclSummary = routing.PlannedJclSummary;
            trace.BranchClassification = routing.BranchClassification;
            trace.BranchDetectionSource = routing.BranchDetectionSource;
            trace.BranchDetectionReason = routing.BranchDetectionReason;
            trace.RoutingStatus = routing.RoutingStatus;

            if (routing.DistinctFundCodes != null && routing.DistinctFundCodes.Count > 0 && trace.Branch23Funds.Count == 0)
            {
                trace.Branch23Funds = routing.DistinctFundCodes.ToList();
                trace.Branch23FundsSource = "ELIA TB5UGFF/TB5UPRF";
            }

            if (!string.IsNullOrWhiteSpace(routing.RoutingDiagnostic))
            {
                trace.RoutingDiagnostic = routing.RoutingDiagnostic;
            }

            if (routing.ProductCategory.RequiresFundsAndVniJobs())
            {
                trace.IsBranch23 = true;
                trace.Branch23Source = $"{routing.BranchDetectionSource}: {routing.BranchDetectionReason}";
            }
            else if (routing.BranchClassification == ContractBranchClassification.Standard ||
                     routing.ProductCategory == ContractProductCategory.C05_WithoutFunds)
            {
                trace.IsBranch23 = false;
                trace.Branch23Source = $"{routing.BranchDetectionSource}: {routing.BranchDetectionReason}";
            }
        }

        private async Task ExecuteUnifiedActivationWorkflowAsync(
            string contract,
            string normalizedEnvironment,
            string shortEnvironment,
            string q2,
            string envIms,
            string fastCtrl,
            string cus,
            string bucp,
            string cmdpmt,
            string channel,
            bool skipPrime,
            bool skipLogon,
            string username,
            string password,
            bool isBranch23,
            Action<string>? onProgress,
            ContractActivationTrace trace,
            CancellationToken token,
            IBranch23FundSource? branch23FundSource = null,
            ActivationJobSelection? jobSelection = null,
            bool branch23ActivationOnly = false,
            bool manualPaymentOverride = false,
            string? amountOverride = null,
            PreActivationRoutingInfo? preResolvedRouting = null,
            ActivationExecutionPhase executionPhase = ActivationExecutionPhase.StandardOrMixedPass)
        {
            ArgumentNullException.ThrowIfNull(trace);
            token.ThrowIfCancellationRequested();

            string effectiveProcess = !string.IsNullOrWhiteSpace(channel)
                ? channel.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(trace.ProcessCode)
                    ? trace.ProcessCode.Trim().ToUpperInvariant()
                    : (string.IsNullOrWhiteSpace(trace.Channel) ? "C01" : trace.Channel.Trim().ToUpperInvariant()));

            bool isC05 = ContractProfileClassifier.IsC05Process(effectiveProcess);

            Branch23PaymentParameters directPayment = !string.IsNullOrWhiteSpace(bucp) && !string.IsNullOrWhiteSpace(cmdpmt)
                ? Branch23PaymentParameters.ResolveFromPaymentPair(bucp, cmdpmt, trace.EliaChannelCode, manualPaymentOverride)
                : Branch23PaymentParameters.ResolveFromChannelCode(trace.EliaChannelCode);

            DistributionChannel distributionChannel = directPayment.Channel switch
            {
                Branch23PaymentChannel.Bank => DistributionChannel.Bank,
                Branch23PaymentChannel.BrokerNewGeneration => DistributionChannel.Broker,
                _ => ContractProfileClassifier.ResolveDistributionChannel(
                    trace.PaymentChannel,
                    trace.BusinessChannel,
                    trace.EliaChannelCode,
                    bucp,
                    cmdpmt)
            };

            ContractProductCategory productCategory =
                executionPhase == ActivationExecutionPhase.BrokerResumeFromD0 &&
                trace.ProductCategory != ContractProductCategory.Unknown
                    ? trace.ProductCategory
                    : ContractProfileClassifier.ResolveCategory(
                        effectiveProcess,
                        trace.ProductCode,
                        trace.FundFeatureCount,
                        trace.Branch23Funds,
                        forceWithFunds: !isC05 && isBranch23);

            isBranch23 = productCategory.RequiresFundsAndVniJobs();

            JclRoutingDecision routingDecision = JclRoutingPolicyService.Default.Resolve(
                productCategory: productCategory,
                distributionChannel: distributionChannel,
                executionPhase: executionPhase,
                processCode: effectiveProcess,
                productCode: trace.ProductCode,
                activeFundFeatureCount: trace.FundFeatureCount,
                resolvedFunds: trace.Branch23Funds,
                requestedSelection: jobSelection,
                skipPrime: skipPrime,
                branch23ActivationOnly: branch23ActivationOnly,
                forceWithFunds: !isC05 && isBranch23);

            ActivationJobSelection effectiveSelection = routingDecision.EffectiveSelection;

            bool allowZeroPremium =
                isC05 ||
                skipPrime ||
                executionPhase == ActivationExecutionPhase.BrokerResumeFromD0 ||
                !effectiveSelection.HasAnyBillingJob;

            trace.ProductCategory = routingDecision.ProductCategory;
            trace.DistributionChannel = distributionChannel;
            trace.ExecutionPhase = routingDecision.ExecutionPhase;
            trace.PlannedJclSummary = routingDecision.PlannedSequenceSummary;
            trace.NextPlannedJcl = routingDecision.NextPlannedJcl;
            trace.DeferredBrokerPostWebSteps = routingDecision.DeferredBrokerPostWebSteps;
            trace.IsBranch23 = isBranch23;
            trace.SkipPrime = skipPrime;
            trace.ProcessCode = effectiveProcess;
            trace.Channel = effectiveProcess;
            trace.LifecycleState = routingDecision.PauseBeforeD0ForBrokerWeb
                ? ContractExecutionLifecycleState.RunningPreD0
                : (routingDecision.ExecutionPhase == ActivationExecutionPhase.BrokerResumeFromD0
                    ? ContractExecutionLifecycleState.RunningImsActivation
                    : ContractExecutionLifecycleState.RunningPreD0);

            if (isBranch23)
            {
                trace.Branch23FundsSource = effectiveSelection.HasAnyBranch23Step
                    ? (string.IsNullOrWhiteSpace(trace.Branch23FundsSource) || trace.Branch23FundsSource == "N/A"
                        ? "ELIA TB5UGFF/TB5UPRF + LISA LV000FD0.LV.FMVDT0"
                        : trace.Branch23FundsSource)
                    : (routingDecision.PauseBeforeD0ForBrokerWeb
                        ? "Différé après activation Web Broker (Passe 2)"
                        : "Not used (PREMELIA / D0-D2 only)");
                trace.Branch23MovementState =
                    $"{routingDecision.ProductCategory.ToDisplayBadge(effectiveProcess)} ({routingDecision.PlannedSequenceSummary})";
            }
            else
            {
                trace.Branch23FundsSource = isC05
                    ? "Not applicable (C05 Sans Fonds)"
                    : "Not applicable (Branche 21)";
                trace.Branch23MovementState = "N/A";
            }

            onProgress?.Invoke(
                $"ExecutionMode=UnifiedWorkflow ({trace.CategoryDisplay} | Canal={distributionChannel.ToChannelBadge()} | " +
                $"Phase={routingDecision.ExecutionPhase} | CLASS={Settings.ActivationAutomation.DefaultJclJobClass} | " +
                $"Routing={routingDecision.DiagnosticSummary}).");

            var verifier = new Branch23ActivationVerifier(
                new Branch23SqlReader(normalizedEnvironment));

            string lookupContract = !IsMissingValue(trace.ResolvedContract)
                ? trace.ResolvedContract
                : contract;

            string[] dateFormats = { "yyyyMMdd", "yyyy-MM-dd", "dd/MM/yyyy", "dd-MM-yyyy" };
            DateTime preResolvedRunDate = default;
            bool hasResolvedRunDate =
                !IsMissingValue(trace.RunDate) &&
                DateTime.TryParseExact(
                    trace.RunDate.Trim(),
                    dateFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out preResolvedRunDate);

            bool hasResolvedAmount =
                TryParsePositiveAmount(amountOverride ?? string.Empty, out decimal preResolvedAmount) ||
                TryParsePositiveAmount(trace.RawPremium, out preResolvedAmount);

            Branch23ActivationPlan plan;

            bool canBuildDirectlyWithoutExtraSql =
                ContractNumberHelper.TryDeriveNoCnt(lookupContract, out _, out _) &&
                hasResolvedRunDate &&
                (hasResolvedAmount || allowZeroPremium) &&
                (directPayment.IsResolved || !effectiveSelection.RunAddPrct);

            if (canBuildDirectlyWithoutExtraSql)
            {
                Branch23StartEnd startEnd = Branch23ActivationResolver.ResolveStartEnd(lookupContract);
                decimal effectiveGross = hasResolvedAmount ? preResolvedAmount : 0m;
                string formattedAmount = Branch23ActivationResolver.FormatAmount(effectiveGross);
                Branch23PaymentParameters effectivePayment = directPayment.IsResolved
                    ? directPayment
                    : new Branch23PaymentParameters
                    {
                        Channel = distributionChannel == DistributionChannel.Broker
                            ? Branch23PaymentChannel.BrokerNewGeneration
                            : Branch23PaymentChannel.Bank,
                        ChannelCode = trace.EliaChannelCode ?? string.Empty,
                        Bucp = string.IsNullOrWhiteSpace(bucp)
                            ? (distributionChannel == DistributionChannel.Broker ? "80819" : "00382")
                            : bucp.PadLeft(5, '0'),
                        Cmdpmt = string.IsNullOrWhiteSpace(cmdpmt)
                            ? (distributionChannel == DistributionChannel.Broker ? "H" : "8")
                            : cmdpmt.Trim().ToUpperInvariant(),
                        RoutingRule = "BYPASS_BILLING_FALLBACK",
                        Source = "SkipPrime/C05/BrokerResume"
                    };

                plan = new Branch23ActivationPlan
                {
                    IsBranch23 = isBranch23,
                    ProductCategory = routingDecision.ProductCategory,
                    DistributionChannel = distributionChannel,
                    ExecutionPhase = routingDecision.ExecutionPhase,
                    DemandId = IsMissingValue(trace.DemandId) ? "-" : trace.DemandId,
                    EliaId = IsMissingValue(trace.EliaUconId) ? "-" : trace.EliaUconId,
                    ProductCode = trace.ProductCode ?? string.Empty,
                    ProcessCode = effectiveProcess,
                    ChannelCode = trace.EliaChannelCode ?? string.Empty,
                    ApplicationChannel = trace.ApplicationChannelCode ?? string.Empty,
                    StartEnd = startEnd,
                    RunDate = new Branch23RunDate
                    {
                        RunDate = preResolvedRunDate.Date,
                        Source = string.IsNullOrWhiteSpace(trace.RunDateSource) ? "Resolved SQL plan" : trace.RunDateSource,
                        Reason = "Pre-resolved single-pass SQL plan",
                        PaymentDate = preResolvedRouting?.PaymentDate,
                        FirstPremiumDate = preResolvedRouting?.FirstPaymentDate,
                        ContractStartDate = preResolvedRouting?.ContractStartDate
                    },
                    Premium = new Branch23PremiumSelection
                    {
                        Selected = new Branch23PremiumRow
                        {
                            EliaId = trace.EliaUconId ?? string.Empty,
                            ContractNumber = startEnd.FullContractNumber,
                            AmendmentSequence = trace.PremiumSequence ?? "0",
                            PremiumGroup = trace.PremiumGroupType ?? string.Empty,
                            GrossPremium = effectiveGross,
                            NetPremium = ParseNullableDecimal(trace.NetPremium),
                            PaymentDate = preResolvedRouting?.PaymentDate ?? preResolvedRunDate.Date,
                            FirstPremiumDate = preResolvedRouting?.FirstPaymentDate,
                            ContractStartDate = preResolvedRouting?.ContractStartDate
                        },
                        TotalRows = hasResolvedAmount ? 1 : 0,
                        Amount = formattedAmount,
                        Reason = allowZeroPremium && !hasResolvedAmount
                            ? $"Zero/absent premium allowed ({effectiveProcess} / {routingDecision.ExecutionPhase})"
                            : "Pre-resolved SQL plan",
                        AllowZeroPremium = allowZeroPremium
                    },
                    Payment = effectivePayment,
                    Diagnostic = trace.RoutingDiagnostic ?? string.Empty
                };
            }
            else
            {
                try
                {
                    string? demandId = IsMissingValue(trace.DemandId) ? null : trace.DemandId;
                    DateTime? parsedOverrideDate =
                        string.Equals(trace.RunDateSource, "Manual override", StringComparison.OrdinalIgnoreCase) && hasResolvedRunDate
                            ? preResolvedRunDate.Date
                            : null;
                    decimal? parsedOverrideAmount = hasResolvedAmount ? preResolvedAmount : null;

                    Branch23ActivationPlan sqlBuilt = await verifier.BuildPlanAsync(
                            demandId,
                            lookupContract,
                            bucp,
                            cmdpmt,
                            manualPaymentOverride || allowZeroPremium,
                            parsedOverrideDate,
                            parsedOverrideAmount,
                            token,
                            allowZeroPremium: allowZeroPremium)
                        .ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(sqlBuilt.ProcessCode) &&
                        PreActivationRoutingService.IsSupportedActivationProcess(sqlBuilt.ProcessCode))
                    {
                        effectiveProcess = sqlBuilt.ProcessCode.Trim().ToUpperInvariant();
                        isC05 = ContractProfileClassifier.IsC05Process(effectiveProcess);
                        trace.ProcessCode = effectiveProcess;
                        trace.Channel = effectiveProcess;
                    }

                    if (!string.IsNullOrWhiteSpace(sqlBuilt.ChannelCode) && IsMissingValue(trace.EliaChannelCode))
                    {
                        trace.EliaChannelCode = sqlBuilt.ChannelCode;
                    }

                    distributionChannel = sqlBuilt.Payment.Channel == Branch23PaymentChannel.BrokerNewGeneration
                        ? DistributionChannel.Broker
                        : DistributionChannel.Bank;

                    productCategory = ContractProfileClassifier.ResolveCategory(
                        effectiveProcess,
                        !string.IsNullOrWhiteSpace(sqlBuilt.ProductCode) ? sqlBuilt.ProductCode : trace.ProductCode,
                        trace.FundFeatureCount,
                        trace.Branch23Funds,
                        forceWithFunds: !isC05 && isBranch23);

                    isBranch23 = productCategory.RequiresFundsAndVniJobs();

                    routingDecision = JclRoutingPolicyService.Default.Resolve(
                        productCategory: productCategory,
                        distributionChannel: distributionChannel,
                        executionPhase: executionPhase,
                        processCode: effectiveProcess,
                        productCode: sqlBuilt.ProductCode,
                        activeFundFeatureCount: trace.FundFeatureCount,
                        resolvedFunds: trace.Branch23Funds,
                        requestedSelection: jobSelection,
                        skipPrime: skipPrime,
                        branch23ActivationOnly: branch23ActivationOnly,
                        forceWithFunds: !isC05 && isBranch23);

                    effectiveSelection = routingDecision.EffectiveSelection;
                    trace.ProductCategory = routingDecision.ProductCategory;
                    trace.DistributionChannel = distributionChannel;
                    trace.PlannedJclSummary = routingDecision.PlannedSequenceSummary;
                    trace.NextPlannedJcl = routingDecision.NextPlannedJcl;
                    trace.DeferredBrokerPostWebSteps = routingDecision.DeferredBrokerPostWebSteps;
                    trace.IsBranch23 = isBranch23;

                    plan = new Branch23ActivationPlan
                    {
                        IsBranch23 = isBranch23,
                        ProductCategory = routingDecision.ProductCategory,
                        DistributionChannel = distributionChannel,
                        ExecutionPhase = routingDecision.ExecutionPhase,
                        DemandId = sqlBuilt.DemandId,
                        EliaId = sqlBuilt.EliaId,
                        ProductCode = sqlBuilt.ProductCode,
                        ProcessCode = effectiveProcess,
                        ChannelCode = sqlBuilt.ChannelCode,
                        ApplicationChannel = sqlBuilt.ApplicationChannel,
                        StartEnd = sqlBuilt.StartEnd,
                        RunDate = sqlBuilt.RunDate,
                        Premium = sqlBuilt.Premium,
                        Payment = sqlBuilt.Payment,
                        Diagnostic = sqlBuilt.Diagnostic
                    };
                }
                catch (Branch23ActivationException exception)
                {
                    PublishUnifiedActivationReport(trace, new Branch23ActivationReport
                    {
                        IsBranch23 = isBranch23,
                        ProductCategoryLabel = trace.CategoryDisplay,
                        DemandId = trace.DemandId ?? "-",
                        ContractNumber372 = lookupContract,
                        Channel = directPayment.BusinessChannelName,
                        FinalDiagnostic = Branch23FinalDiagnostic.BLOCKED,
                        FailureCode = exception.Code,
                        FinalReason = exception.Message + " Aucun job soumis; aucune connexion ESCWA ouverte."
                    }, lookupContract, string.Empty, onProgress, token);
                    return;
                }
            }

            var baseVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ENV"] = shortEnvironment,
                ["ENVIMS"] = envIms,
                ["CUS"] = cus ?? string.Empty,
                ["Q2"] = q2,
                ["CLASS"] = Settings.ActivationAutomation.DefaultJclJobClass,
                ["CM"] = string.Empty,
                ["NREMB"] = "20",
                ["CONTR-EX"] = "Y",
                ["CONTR-RE"] = "Y",
                ["CONTR-UN"] = "Y",
                ["NJJART72"] = "5",
                ["JOBNAMI"] = "LVPP06U$",
                ["FASTCTRL"] = fastCtrl,
                ["USERNAME"] = username ?? string.Empty
            };

            trace.Environment = shortEnvironment;
            trace.EnvIms = envIms;
            trace.Q2Region = q2;
            trace.FastCtrlDsn = fastCtrl;
            trace.Cus = cus ?? string.Empty;
            trace.Bucp = plan.Payment.Bucp;
            trace.Cmdpmt = plan.Payment.Cmdpmt;
            trace.BusinessChannel = plan.Payment.BusinessChannelName;
            trace.JclContract = plan.StartEnd.Start;
            trace.FormattedAmount = plan.Premium.Amount.PadLeft(10, '0');
            trace.Username = username ?? string.Empty;
            trace.RunDate = plan.RunDate.RunDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(trace.RunDateSource))
            {
                trace.RunDateSource = plan.RunDate.Source;
            }
            trace.Branch23ConsolidationDate = Branch23ParameterBuilder.GetConsolidationDate(plan.RunDate.RunDate);

            // Pré-résolution des fonds pour tout profil Avec Fonds (C01_Branch23 et C05_WithFunds),
            // y compris lors de la Passe 1 Broker afin d'enregistrer les codes fonds dans la file Broker.
            bool preActivationFundsProbed = trace.Branch23Funds.Count > 0;
            if (isBranch23 && (effectiveSelection.HasAnyBranch23Step || routingDecision.PauseBeforeD0ForBrokerWeb) && !preActivationFundsProbed)
            {
                preActivationFundsProbed = true;
                try
                {
                    var initialFunds = await ResolveBranch23PreActivationFundsAsync(
                        trace, plan.StartEnd.Start, normalizedEnvironment, branch23FundSource, token)
                        .ConfigureAwait(false);
                    if (initialFunds.Funds.Count > 0)
                    {
                        trace.Branch23Funds = initialFunds.Funds.ToList();
                        trace.Branch23FundsSource = initialFunds.Source;
                        onProgress?.Invoke(
                            $"[FONDS ACTIFS] Supports détectés pour le contrat {plan.StartEnd.FullContractNumber} : " +
                            $"{string.Join(", ", initialFunds.Funds)} ({initialFunds.Source}).");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[INITIAL FUND LOOKUP] {ex.Message}");
                }
            }

            if (!ContractNumberHelper.TryDeriveNoCnt(plan.StartEnd.Start, allowTechnicalShortContract: true, out long verifiedNoCnt, out _) ||
                verifiedNoCnt <= 0)
            {
                throw new InvalidOperationException(
                    $"Sécurité minimale : impossible d'identifier un NO_CNT LISA valide pour '{lookupContract}' (Start='{plan.StartEnd.Start}').");
            }

            // Cas Broker C05 en Passe 1 (0 JCL pré-D0) : aucun besoin d'ouvrir une session ESCWA Mainframe
            if (routingDecision.PauseBeforeD0ForBrokerWeb && !effectiveSelection.HasAnyStep)
            {
                var pausedWorkflow = new Branch23ActivationWorkflow(
                    verifier,
                    new NoOpPausedBrokerJobRunner());

                Branch23ActivationReport pausedReport = await pausedWorkflow.RunAsync(
                        plan,
                        baseVariables,
                        onProgress,
                        token,
                        effectiveSelection,
                        prepareFundsAndVniAsync: (Func<DateTime, DateTime, bool, CancellationToken, Task<(IReadOnlyList<string> Funds, string Source, IReadOnlyList<string> NavSummary)>>?)null,
                        allowReplayWhenAlreadyActive: false,
                        pauseBeforeD0ForBrokerWeb: true,
                        requireImmediateScnttGuardAfterD2: true)
                    .ConfigureAwait(false);

                PublishUnifiedActivationReport(
                    trace,
                    pausedReport,
                    plan.StartEnd.FullContractNumber,
                    plan.StartEnd.Start,
                    onProgress,
                    token);

                if (trace.IsPausedForBrokerWeb)
                {
                    bool requestedPe01 = jobSelection?.RunLvd1Pe01 == true;
                    PendingBrokerActivationItem queued = await _brokerQueueService
                        .UpsertFromTraceAsync(trace, requestedPe01, token)
                        .ConfigureAwait(false);
                    onProgress?.Invoke(
                        $"[FILE BROKER {queued.Environment}] Contrat {DisplayValue(queued.ContractFormatted372)} " +
                        $"({queued.CategoryDisplay}) ajouté dans la file d'attente Web Broker.");
                }
                return;
            }

            var orchestrator = new ActivationOrchestrator(Settings.JclNetworkFolder);
            bool preserveExistingSteps =
                routingDecision.ExecutionPhase == ActivationExecutionPhase.BrokerResumeFromD0 &&
                trace.Steps.Count > 0;

            await orchestrator.PrepareUnifiedActivationSessionAsync(
                    username ?? string.Empty,
                    password ?? string.Empty,
                    shortEnvironment,
                    skipLogon,
                    isBranch23 && effectiveSelection.HasAnyBranch23Step,
                    onProgress,
                    trace,
                    token,
                    preserveExistingSteps: preserveExistingSteps)
                .ConfigureAwait(false);

            trace.ServerNode = MicroFocusApiService.ActiveServer ?? trace.ServerNode;

            Func<DateTime, DateTime, bool, CancellationToken, Task<(IReadOnlyList<string> Funds, string Source, IReadOnlyList<string> NavSummary)>>? prepareFundsAndVniAsync = null;

            if (isBranch23 && effectiveSelection.HasAnyBranch23Step)
            {
                prepareFundsAndVniAsync = async (runDateArg, consolidationDateArg, runSqlVni, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    trace.LifecycleState = ContractExecutionLifecycleState.RunningFundsAndVni;
                    var fundService = new Branch23FundService(normalizedEnvironment);
                    var resolvedFunds = new List<string>();
                    string fundSourceDescription = trace.Branch23FundsSource ?? string.Empty;

                    foreach (string existingFund in trace.Branch23Funds)
                    {
                        AddBranch23Fund(resolvedFunds, existingFund);
                    }

                    if (resolvedFunds.Count == 0 && !preActivationFundsProbed)
                    {
                        preActivationFundsProbed = true;
                        var preResolved = await ResolveBranch23PreActivationFundsAsync(
                            trace, plan.StartEnd.Start, normalizedEnvironment, branch23FundSource, ct)
                            .ConfigureAwait(false);
                        foreach (string f in preResolved.Funds)
                            AddBranch23Fund(resolvedFunds, f);
                        fundSourceDescription = preResolved.Source;
                    }

                    var lisaFunds = await fundService.DiscoverContractFundsFromLisaAsync(
                        plan.StartEnd.Start, ct).ConfigureAwait(false);
                    foreach (string lf in lisaFunds)
                        AddBranch23Fund(resolvedFunds, lf);
                    if (lisaFunds.Count > 0 && !fundSourceDescription.Contains("FMVDT0", StringComparison.OrdinalIgnoreCase))
                    {
                        fundSourceDescription = string.IsNullOrWhiteSpace(fundSourceDescription)
                            ? $"LISA LV000FD0.LV.FMVDT0 ({string.Join(", ", lisaFunds)})"
                            : $"{fundSourceDescription} + LISA FMVDT0 ({string.Join(", ", lisaFunds)})";
                    }

                    var distinctFunds = resolvedFunds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (distinctFunds.Count == 0)
                    {
                        onProgress?.Invoke("[FONDS / VNI BLOQUÉ] Aucun code fonds actif résolu dans ELIA ni dans LISA — blocage sécurité avant VNI / LVDQ.");
                        return (Array.Empty<string>(), fundSourceDescription, Array.Empty<string>());
                    }

                    trace.Branch23Funds = distinctFunds;
                    trace.Branch23FundsSource = fundSourceDescription;
                    trace.Branch23ConsolidationDate = consolidationDateArg.Date;

                    if (!runSqlVni)
                    {
                        return (distinctFunds, fundSourceDescription, Array.Empty<string>());
                    }

                    DateTime runDate = runDateArg.Date;
                    DateTime consolidationDate = consolidationDateArg.Date;
                    onProgress?.Invoke(
                        $"[SQL VNI] Vérification/insertion des VNI dans {Settings.DbConfig.GetFundValuationDatabase(normalizedEnvironment)} " +
                        $"(LV.GFCRT0 / LV.GFEVT0) pour [{string.Join(", ", distinctFunds)}] " +
                        $"du {runDate:yyyy-MM-dd} au {consolidationDate.AddDays(2):yyyy-MM-dd}...");

                    var navResults = await fundService.EnsureNavWindowWithBufferAsync(
                        distinctFunds, runDate, consolidationDate, extraCalendarDaysAfterConsolidation: 2, ct)
                        .ConfigureAwait(false);

                    var navSummaryList = navResults
                        .GroupBy(r => r.FundCode, StringComparer.OrdinalIgnoreCase)
                        .Select(g =>
                        {
                            var last = g.OrderBy(x => x.NavDate).Last();
                            string kind = last.Kind.HasValue ? last.Kind.Value.ToString() : "Open";
                            return $"{g.Key} ({kind}, {last.KindSource}): {g.Count(x => x.IsReady)}/{g.Count()} dates VNI prêtes jusqu'au {last.NavDate:yyyy-MM-dd}";
                        })
                        .ToList();

                    trace.Branch23NavSummary = navResults.Select(r => r.ToString()).ToList();

                    return (distinctFunds, fundSourceDescription, navSummaryList);
                };
            }

            var workflow = new Branch23ActivationWorkflow(
                verifier,
                orchestrator.CreateUnifiedJobRunner(trace, onProgress));

            bool allowReplayWhenAlreadyActive =
                skipPrime ||
                (jobSelection != null &&
                 !effectiveSelection.RunAddPrct &&
                 !effectiveSelection.UseSqlPrctInsert &&
                 routingDecision.ExecutionPhase != ActivationExecutionPhase.BrokerResumeFromD0 &&
                 routingDecision.ExecutionPhase != ActivationExecutionPhase.StandardOrMixedPass) ||
                (jobSelection != null && effectiveSelection.IsBranch23OnlySelection);

            Branch23ActivationReport report = await workflow.RunAsync(
                    plan,
                    baseVariables,
                    onProgress,
                    token,
                    effectiveSelection,
                    prepareFundsAndVniAsync,
                    allowReplayWhenAlreadyActive: allowReplayWhenAlreadyActive,
                    pauseBeforeD0ForBrokerWeb: routingDecision.PauseBeforeD0ForBrokerWeb,
                    requireImmediateScnttGuardAfterD2: routingDecision.RequireImmediateScnttGuardAfterD2)
                .ConfigureAwait(false);

            PublishUnifiedActivationReport(
                trace,
                report,
                plan.StartEnd.FullContractNumber,
                plan.StartEnd.Start,
                onProgress,
                token);

            if (trace.IsPausedForBrokerWeb)
            {
                bool requestedPe01 = jobSelection?.RunLvd1Pe01 == true;
                PendingBrokerActivationItem queued = await _brokerQueueService
                    .UpsertFromTraceAsync(trace, requestedPe01, token)
                    .ConfigureAwait(false);
                onProgress?.Invoke(
                    $"[FILE BROKER {queued.Environment}] Contrat {DisplayValue(queued.ContractFormatted372)} " +
                    $"({queued.CategoryDisplay}) ajouté dans la file d'attente Web Broker.");
            }
        }

        private static void PublishUnifiedActivationReport(
            ContractActivationTrace trace,
            Branch23ActivationReport report,
            string fullContractNumber,
            string lisaNoCnt,
            Action<string>? onProgress,
            CancellationToken token)
        {
            trace.Branch23ActivationReport = report.Render();
            if (trace.IsBranch23)
            {
                string mvtAfterFg01 = !string.IsNullOrWhiteSpace(report.MovementStateAfterFg01) && report.MovementStateAfterFg01 != "-"
                    ? report.MovementStateAfterFg01
                    : report.MovementStateAfterFg03;
                string mvtSuffix = !string.IsNullOrWhiteSpace(mvtAfterFg01) && mvtAfterFg01 != "-"
                    ? $" | {mvtAfterFg01}"
                    : string.Empty;
                trace.Branch23MovementState = $"{report.FinalDiagnostic}{mvtSuffix}";
                if (trace.Branch23NavSummary.Count == 0)
                {
                    trace.Branch23NavSummary = report.Lines.ToList();
                }
            }

            JobStepExecutionInfo? lastExecutedStep = trace.Steps
                .Where(s => !s.IsPending && !s.IsSkipped)
                .OrderByDescending(s => s.StepOrder)
                .FirstOrDefault();

            if (lastExecutedStep != null)
            {
                trace.LastExecutedJcl = lastExecutedStep.SubJobName != "-" && !string.IsNullOrWhiteSpace(lastExecutedStep.SubJobName)
                    ? $"{lastExecutedStep.JobName}->{lastExecutedStep.SubJobName}"
                    : lastExecutedStep.JobName;
            }

            trace.EndTime = DateTime.Now;

            onProgress?.Invoke(trace.Branch23ActivationReport);
            foreach (string warning in report.Warnings)
                onProgress?.Invoke("AVERTISSEMENT: " + warning);

            if (report.FinalDiagnostic == Branch23FinalDiagnostic.PAUSED_BEFORE_D0_FOR_BROKER)
            {
                trace.FinalStatus = "WAITING_BROKER_WEB";
                trace.LifecycleState = ContractExecutionLifecycleState.WaitingBrokerManualWeb;
                trace.IsPausedBeforeD0 = true;
                trace.PausedAt = DateTime.Now;
                if (string.IsNullOrWhiteSpace(trace.LastExecutedJcl) || trace.LastExecutedJcl == "-")
                {
                    trace.LastExecutedJcl = "SQL Pré-analyse (0 JCL)";
                }
                trace.NextPlannedJcl = "LI1J04D0";
                trace.FailureStage = "NONE";
                trace.FailureReason = string.Empty;
                trace.RecommendedAction =
                    "Activer manuellement le contrat sous statut « Actif » sur la page Web externe, puis relancer depuis la file Broker (D0 -> D2).";
                return;
            }

            if (report.FinalDiagnostic == Branch23FinalDiagnostic.ACTIVATED)
            {
                trace.IsPausedBeforeD0 = false;
                trace.NextPlannedJcl = "-";

                if (report.ScnttFinalStatus == ContractActivationStatus.PENDING_ASYNC_LISA_CREATION)
                {
                    if (IsMissingValue(trace.LisaInternalId))
                    {
                        trace.LisaInternalId = "PENDING_ASYNC_LISA_CREATION";
                    }
                    trace.LifecycleState = ContractExecutionLifecycleState.PendingAsyncLisa;
                    trace.FinalStatus = "PENDING_ASYNC_LISA_CREATION";
                    return;
                }

                if (IsMissingValue(trace.LisaInternalId) && !string.IsNullOrWhiteSpace(lisaNoCnt))
                {
                    trace.LisaInternalId = lisaNoCnt;
                    if (!string.IsNullOrWhiteSpace(fullContractNumber))
                    {
                        trace.LisaContractNumber = fullContractNumber;
                    }
                }
                trace.LifecycleState = ContractExecutionLifecycleState.CompletedSuccess;
                trace.FinalStatus = "SUCCESS";
                return;
            }

            if (report.FinalDiagnostic == Branch23FinalDiagnostic.ALREADY_ACTIVE)
            {
                trace.IsPausedBeforeD0 = false;
                trace.NextPlannedJcl = "-";
                trace.LifecycleState = ContractExecutionLifecycleState.AlreadyActive;
                if (IsMissingValue(trace.LisaInternalId) && !string.IsNullOrWhiteSpace(lisaNoCnt))
                {
                    trace.LisaInternalId = lisaNoCnt;
                    if (!string.IsNullOrWhiteSpace(fullContractNumber))
                    {
                        trace.LisaContractNumber = fullContractNumber;
                    }
                }
                trace.FinalStatus = "ALREADY_ACTIVE";
                trace.FailureStage = string.IsNullOrWhiteSpace(report.FailureCode)
                    ? "ALREADY_ACTIVE_IN_SCNTT0"
                    : report.FailureCode;
                trace.FailureReason = report.FinalReason;
                throw new InvalidOperationException("ALREADY_ACTIVE");
            }

            if (report.FinalDiagnostic == Branch23FinalDiagnostic.MISSING_IN_SCNTT0_AFTER_D2)
            {
                trace.LifecycleState = ContractExecutionLifecycleState.MissingInScnttAfterD2;
                trace.FinalStatus = "MISSING_IN_SCNTT0_AFTER_D2";
                trace.IsPausedBeforeD0 = trace.IsBrokerChannel;
                trace.NextPlannedJcl = "LI1J04D0";
                trace.FailureStage = "MISSING_IN_SCNTT0_AFTER_D2";
                trace.FailureReason = "Absent de SCNTT0 après D2 — vérifier l'activation Web";
                trace.RootCauseAnalysis = report.ScnttFinalDetail;
                trace.RecommendedAction =
                    "Vérifier sur le portail Web externe que le contrat est bien passé au statut « Actif », puis relancer depuis la file d'attente Broker (D0 -> D2).";
                throw new InvalidOperationException(trace.FailureReason);
            }

            if (report.FinalDiagnostic == Branch23FinalDiagnostic.CANCELLED)
            {
                trace.LifecycleState = ContractExecutionLifecycleState.Cancelled;
                trace.FinalStatus = "CANCELLED";
                throw new OperationCanceledException(report.FinalReason, token);
            }

            trace.LifecycleState = ContractExecutionLifecycleState.Failed;
            trace.FinalStatus = "FAILED";
            trace.FailureStage = string.IsNullOrWhiteSpace(report.FailureCode)
                ? "ACTIVATION_" + report.FinalDiagnostic
                : report.FailureCode;
            trace.FailureReason = $"{report.FinalDiagnostic}: {report.FinalReason}";
            throw new InvalidOperationException(trace.FailureReason);
        }
    }
}
