using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Sql;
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
    /// <summary>
    /// Résout le contexte nécessaire à l'activation d'un contrat directement depuis les données ELIA.
    /// Découpé en classes partielles :
    /// - PreActivationRoutingService.cs : API publique et résolution principale du contexte ELIA ;
    /// - PreActivationRoutingService.Helpers.cs : Résolution des fonds actifs (TB5UGFF/TB5UPRF/TB5UFML),
    ///   classification C01 B21/B23 & C05 Sans/Avec Fonds et helpers SQL.
    /// </summary>
    public sealed partial class PreActivationRoutingService
    {
        public async Task<PreActivationRoutingInfo> ResolveFromDemandAsync(
            string rawDemandId,
            CancellationToken cancellationToken = default)
        {
            decimal demandId = ParseDemandId(rawDemandId);
            return await ResolveFromDemandAsync(demandId, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<PreActivationRoutingInfo> ResolveFromDemandAsync(
            decimal demandId,
            CancellationToken cancellationToken = default)
        {
            ValidateDemandId(demandId);
            cancellationToken.ThrowIfCancellationRequested();

            EnvironmentSearchResult environmentSearch =
                await FindEnvironmentCandidatesAsync(demandId, cancellationToken)
                    .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (environmentSearch.Candidates.Count == 0)
            {
                return BuildNotFoundResult(demandId, environmentSearch.LookupErrors);
            }

            if (environmentSearch.Candidates.Count > 1)
            {
                return BuildAmbiguousEnvironmentResult(demandId, environmentSearch.Candidates);
            }

            EnvironmentRoutingCandidate candidate = environmentSearch.Candidates[0];
            return await BuildRoutingInfoAsync(candidate, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<PreActivationRoutingInfo> ResolveFromDemandInEnvironmentAsync(
            string rawDemandId,
            string environment,
            CancellationToken cancellationToken = default)
        {
            decimal demandId = ParseDemandId(rawDemandId);
            return await ResolveFromDemandInEnvironmentAsync(demandId, environment, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<PreActivationRoutingInfo> ResolveFromDemandInEnvironmentAsync(
            decimal demandId,
            string environment,
            CancellationToken cancellationToken = default)
        {
            ValidateDemandId(demandId);
            string normalizedEnvironment = Settings.DbConfig.NormalizeEnvironment(environment);
            cancellationToken.ThrowIfCancellationRequested();

            EnvironmentRoutingCandidate? candidate =
                await TryLoadRoutingCandidateAsync(demandId, normalizedEnvironment, cancellationToken)
                    .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (candidate == null)
            {
                return BuildNotFoundInEnvironmentResult(demandId, normalizedEnvironment);
            }

            return await BuildRoutingInfoAsync(candidate, cancellationToken)
                .ConfigureAwait(false);
        }

        public static bool IsSupportedActivationProcess(string? processCode)
        {
            return Settings.PreActivationRouting.IsSupportedActivationProcess(processCode);
        }

        public static bool IsKnownBranch23Product(string? productCode)
        {
            return Settings.PreActivationRouting.IsKnownBranch23Product(productCode);
        }

        private static async Task<PreActivationRoutingInfo> BuildRoutingInfoAsync(
            EnvironmentRoutingCandidate candidate,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            cancellationToken.ThrowIfCancellationRequested();

            bool isC05 = ContractProfileClassifier.IsC05Process(candidate.ProcessCode);

            bool shouldLoadFunds =
                (candidate.FundFeatureCount.HasValue && candidate.FundFeatureCount.Value > 0) ||
                (candidate.FormulaFeatureCount.HasValue && candidate.FormulaFeatureCount.Value > 0) ||
                !candidate.FundFeatureCount.HasValue ||
                (!isC05 && IsKnownBranch23Product(candidate.ProductCode));

            FundFeatureLoadResult fundFeatureLoadResult = shouldLoadFunds
                ? await TryGetFundFeaturesAsync(
                        candidate.DemandId,
                        candidate.EliaContractId,
                        candidate.Environment,
                        candidate.AddendumSequence,
                        candidate.FormulaFeatureCount ?? 0,
                        cancellationToken)
                    .ConfigureAwait(false)
                : new FundFeatureLoadResult
                {
                    Features = Array.Empty<EliaFundFeature>()
                };

            cancellationToken.ThrowIfCancellationRequested();

            BranchResolution branchResolution =
                ResolveBranchClassification(
                    candidate.ProcessCode,
                    candidate.ProductCode,
                    fundFeatureLoadResult.Features,
                    candidate.FundFeatureCount ?? 0,
                    candidate.HistoricalFundFeatureCount ?? 0);

            PreActivationRoutingStatus routingStatus =
                ResolveRoutingStatus(candidate, branchResolution);

            string routingDiagnostic =
                BuildRoutingDiagnostic(candidate, branchResolution, routingStatus, fundFeatureLoadResult);

            PreActivationRoutingInfo result = MapToRoutingInfo(
                candidate,
                fundFeatureLoadResult.Features,
                branchResolution,
                routingStatus,
                routingDiagnostic);

            Debug.WriteLine("[PreActivationRouting] Final routing result | " + result.ToDiagnosticSummary());
            return result;
        }

        private static PreActivationRoutingInfo MapToRoutingInfo(
            EnvironmentRoutingCandidate candidate,
            IReadOnlyList<EliaFundFeature> fundFeatures,
            BranchResolution branchResolution,
            PreActivationRoutingStatus routingStatus,
            string routingDiagnostic)
        {
            IReadOnlyList<EliaFundFeature> safeFeatures = fundFeatures ?? Array.Empty<EliaFundFeature>();
            int activeFunds = Math.Max(
                candidate.FundFeatureCount ?? 0,
                safeFeatures.Count(f => f.IsActiveFeature));
            int historicalFunds = Math.Max(
                candidate.HistoricalFundFeatureCount ?? 0,
                Math.Max(activeFunds, safeFeatures.Count));

            PreActivationBusinessChannel resolvedBusinessChannel =
                PreActivationRoutingInfo.ResolveBusinessChannel(candidate.ChannelCode);
            DistributionChannel distributionChannel = resolvedBusinessChannel switch
            {
                PreActivationBusinessChannel.Bank => DistributionChannel.Bank,
                PreActivationBusinessChannel.BrokerNewGeneration => DistributionChannel.Broker,
                _ => DistributionChannel.Unknown
            };

            string plannedJclSummary = JclRoutingPolicyService.Default.BuildPlannedPreview(
                branchResolution.Category,
                distributionChannel,
                candidate.ProcessCode,
                isAlreadyActiveInLisa: false);

            return new PreActivationRoutingInfo
            {
                Environment = Settings.NormalizeShortEnvironment(candidate.Environment),
                DemandId = candidate.DemandId,
                DemandCreationDate = candidate.DemandCreationDate,
                ProductCode = NormalizeCode(candidate.ProductCode),
                ProcessCode = NormalizeCode(candidate.ProcessCode),
                ChannelCode = NormalizeCode(candidate.ChannelCode),
                ApplicationChannelCode = NormalizeCode(candidate.ApplicationChannelCode),
                DemandStatus = NormalizeCode(candidate.DemandStatus),
                ReferenceDemandId = candidate.ReferenceDemandId,
                LinkedDemandId = candidate.LinkedDemandId,
                AddendumSequence = candidate.AddendumSequence,
                LastEliaUpdate = candidate.LastEliaUpdate,
                EliaContractId = candidate.EliaContractId,
                ContractNumber = NullIfWhiteSpace(candidate.ContractNumber),
                PremiumSequence = candidate.PremiumSequence,
                GrossPremium = candidate.GrossPremium,
                NetPremium = candidate.NetPremium,
                FirstPaymentDate = candidate.FirstPaymentDate,
                PaymentDate = candidate.PaymentDate,
                ContractStartDate = candidate.ContractStartDate,
                PaymentMethodCode = NullIfWhiteSpace(candidate.PaymentMethodCode),
                PremiumGroupType = NullIfWhiteSpace(candidate.PremiumGroupType),
                FundFeatures = safeFeatures,
                ActiveFundFeatureCount = activeFunds,
                HistoricalFundFeatureCount = historicalFunds,
                FormulaFeatureCount = candidate.FormulaFeatureCount ?? 0,
                ProductCategory = branchResolution.Category,
                BranchClassification = branchResolution.Classification,
                BranchDetectionSource = branchResolution.Source,
                BranchDetectionReason = branchResolution.Reason,
                BusinessChannel = resolvedBusinessChannel,
                PlannedJclSummary = plannedJclSummary,
                RoutingStatus = routingStatus,
                RoutingDiagnostic = routingDiagnostic
            };
        }

        private async Task<EnvironmentSearchResult> FindEnvironmentCandidatesAsync(
            decimal demandId,
            CancellationToken cancellationToken)
        {
            Task<EnvironmentLookupResult>[] lookupTasks =
                Settings.PreActivationRouting.SupportedEnvironments
                    .Select(environment => TryLoadEnvironmentAsync(demandId, environment, cancellationToken))
                    .ToArray();

            EnvironmentLookupResult[] results = await Task.WhenAll(lookupTasks).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            List<EnvironmentRoutingCandidate> candidates = results
                .Where(result => result.Candidate != null)
                .Select(result => result.Candidate!)
                .ToList();

            List<string> errors = results
                .Where(result => !string.IsNullOrWhiteSpace(result.Error))
                .Select(result => $"{result.Environment}: {result.Error}")
                .ToList();

            foreach (string error in errors)
            {
                Debug.WriteLine("[PreActivationRouting] Environment lookup error | " + error);
            }

            return new EnvironmentSearchResult
            {
                Candidates = candidates,
                LookupErrors = errors
            };
        }

        private async Task<EnvironmentLookupResult> TryLoadEnvironmentAsync(
            decimal demandId,
            string environment,
            CancellationToken cancellationToken)
        {
            try
            {
                EnvironmentRoutingCandidate? candidate =
                    await TryLoadRoutingCandidateAsync(demandId, environment, cancellationToken)
                        .ConfigureAwait(false);

                return new EnvironmentLookupResult
                {
                    Environment = environment,
                    Candidate = candidate
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Debug.WriteLine(
                    "[PreActivationRouting] Environment lookup failed | " +
                    $"Demand={demandId} | Environment={environment} | Error={exception}");

                return new EnvironmentLookupResult
                {
                    Environment = environment,
                    Error = $"{exception.GetType().Name}: {exception.Message}"
                };
            }
        }

        private static async Task<EnvironmentRoutingCandidate?> TryLoadRoutingCandidateAsync(
            decimal demandId,
            string environment,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string normalizedEnvironment = Settings.DbConfig.NormalizeEnvironment(environment);
            var database = new DatabaseManager(normalizedEnvironment);
            var parameters = new Dictionary<string, object>
            {
                ["@DemandId"] = demandId
            };

            try
            {
                string query = SqlQueries.GetQuery("GET_PRE_ACTIVATION_ROUTING", normalizedEnvironment);

                using DataTable table = await database
                    .GetDataAsync(query, parameters, cancellationToken)
                    .ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                Debug.WriteLine(
                    "[PreActivationRouting] Main SQL completed | " +
                    $"Demand={demandId} | Environment={normalizedEnvironment} | " +
                    $"Rows={table.Rows.Count} | Columns={GetColumnNames(table)}");

                if (table.Rows.Count == 0)
                {
                    return null;
                }

                DataRow row = SelectBestRoutingRow(table);

                var candidate = new EnvironmentRoutingCandidate
                {
                    Environment = normalizedEnvironment,
                    DemandId = GetDecimal(row, "DemandId") ?? demandId,
                    DemandCreationDate = GetDateTime(row, "DemandCreationDate"),
                    ProductCode = GetString(row, "ProductCode"),
                    ProcessCode = GetString(row, "ProcessCode"),
                    ChannelCode = GetString(row, "ChannelCode"),
                    ApplicationChannelCode = GetString(row, "ApplicationChannelCode"),
                    DemandStatus = GetString(row, "DemandStatus"),
                    EliaContractId = GetDecimal(row, "EliaContractId"),
                    ContractNumber = GetString(row, "ContractNumber"),
                    PremiumSequence = GetInt32(row, "PremiumSequence"),
                    GrossPremium = GetDecimal(row, "GrossPremium"),
                    NetPremium = GetDecimal(row, "NetPremium"),
                    FirstPaymentDate = GetDateTime(row, "FirstPaymentDate"),
                    PaymentDate = GetDateTime(row, "PaymentDate"),
                    ContractStartDate = GetDateTime(row, "ContractStartDate"),
                    PaymentMethodCode = GetString(row, "PaymentMethodCode"),
                    PremiumGroupType = GetString(row, "PremiumGroupType"),
                    FundFeatureCount = GetInt32(row, "ActiveFundFeatureCount") ?? GetInt32(row, "FundFeatureCount"),
                    HistoricalFundFeatureCount = GetInt32(row, "HistoricalFundFeatureCount"),
                    FormulaFeatureCount = GetInt32(row, "FormulaFeatureCount"),
                    ReferenceDemandId = GetDecimal(row, "ReferenceDemandId"),
                    LinkedDemandId = GetDecimal(row, "LinkedDemandId"),
                    AddendumSequence = GetInt32(row, "AddendumSequence"),
                    LastEliaUpdate = GetDateTime(row, "LastEliaUpdate"),
                    RawRoutingStatus = GetString(row, "RoutingStatus"),
                    MainQuerySucceeded = true,
                    DemandRoutingFallbackUsed = false
                };

                EnvironmentRoutingCandidate completedCandidate =
                    await CompleteMissingDemandRoutingAsync(candidate, cancellationToken)
                        .ConfigureAwait(false);

                await TryEnrichContractDatesSafeAsync(database, completedCandidate, normalizedEnvironment, cancellationToken)
                    .ConfigureAwait(false);

                return completedCandidate;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception mainEx)
            {
                Debug.WriteLine(
                    "[PreActivationRouting] GET_PRE_ACTIVATION_ROUTING failed, falling back to individual queries | " +
                    $"Demand={demandId} | Environment={normalizedEnvironment} | Error={mainEx.Message}");

                return await TryLoadFallbackRoutingCandidateAsync(
                        database,
                        demandId,
                        normalizedEnvironment,
                        parameters,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private static async Task<EnvironmentRoutingCandidate?> TryLoadFallbackRoutingCandidateAsync(
            DatabaseManager database,
            decimal demandId,
            string normalizedEnvironment,
            Dictionary<string, object> parameters,
            CancellationToken cancellationToken)
        {
            string demandQuery = SqlQueries.GetQuery("GET_ELIA_DEMAND_ROUTING", normalizedEnvironment);
            using DataTable demandTable = await database
                .GetDataAsync(demandQuery, parameters, cancellationToken)
                .ConfigureAwait(false);

            if (demandTable.Rows.Count == 0)
            {
                return null;
            }

            DataRow dRow = SelectBestDemandRoutingRow(demandTable);

            decimal? eliaContractId = null;
            string contractNumber = string.Empty;
            int? contextAddendum = null;
            try
            {
                string contractContextQuery = SqlQueries.GetQuery("GET_ELIA_DEMAND_CONTRACT_CONTEXT", normalizedEnvironment);
                using DataTable ctxTable = await database
                    .GetDataAsync(contractContextQuery, parameters, cancellationToken)
                    .ConfigureAwait(false);
                if (ctxTable.Rows.Count > 0)
                {
                    for (int i = ctxTable.Rows.Count - 1; i >= 0; i--)
                    {
                        DataRow cRow = ctxTable.Rows[i];
                        eliaContractId ??= GetDecimal(cRow, "EliaContractId");
                        contextAddendum ??= GetInt32(cRow, "NewAddendumSequence");
                        if (string.IsNullOrWhiteSpace(contractNumber))
                        {
                            string candidateContract = GetString(cRow, "ContractNumber");
                            if (!string.IsNullOrWhiteSpace(candidateContract))
                            {
                                contractNumber = candidateContract;
                                eliaContractId = GetDecimal(cRow, "EliaContractId") ?? eliaContractId;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"[PreActivationRouting] Fallback contract context warning: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(contractNumber))
            {
                try
                {
                    string contractByDemandQuery = SqlQueries.GetQuery("GET_CONTRACT_BY_DEMAND", normalizedEnvironment);
                    using DataTable cbdTable = await database
                        .GetDataAsync(contractByDemandQuery, parameters, cancellationToken)
                        .ConfigureAwait(false);
                    if (cbdTable.Rows.Count > 0)
                    {
                        contractNumber = GetString(cbdTable.Rows[0], "IT5UCONLREFEXN");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[PreActivationRouting] Fallback GET_CONTRACT_BY_DEMAND warning: {ex.Message}");
                }
            }

            int? premiumSequence = null;
            decimal? grossPremium = null;
            decimal? netPremium = null;
            try
            {
                string premiumQuery = SqlQueries.GetQuery("GET_ELIA_PREMIUM_BY_DEMAND", normalizedEnvironment);
                using DataTable pTable = await database
                    .GetDataAsync(premiumQuery, parameters, cancellationToken)
                    .ConfigureAwait(false);
                if (pTable.Rows.Count > 0)
                {
                    DataRow pRow = pTable.Rows[0];
                    eliaContractId ??= GetDecimal(pRow, "EliaContractId");
                    premiumSequence = GetInt32(pRow, "PremiumSequence");
                    grossPremium = GetDecimal(pRow, "GrossPremium");
                    netPremium = GetDecimal(pRow, "NetPremium");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"[PreActivationRouting] Fallback GET_ELIA_PREMIUM_BY_DEMAND warning: {ex.Message}");
            }

            int? activeFundCount = null;
            int? historicalFundCount = null;
            int? formulaCount = null;
            try
            {
                string countQuery = SqlQueries.GetQuery("GET_ELIA_FUND_FEATURE_COUNT_BY_DEMAND", normalizedEnvironment);
                using DataTable cntTable = await database
                    .GetDataAsync(countQuery, parameters, cancellationToken)
                    .ConfigureAwait(false);
                if (cntTable.Rows.Count > 0)
                {
                    DataRow cntRow = cntTable.Rows[0];
                    activeFundCount = GetInt32(cntRow, "ActiveFundFeatureCount") ?? GetInt32(cntRow, "FundFeatureCount");
                    historicalFundCount = GetInt32(cntRow, "HistoricalFundFeatureCount");
                    formulaCount = GetInt32(cntRow, "FormulaFeatureCount");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"[PreActivationRouting] Fallback GET_ELIA_FUND_FEATURE_COUNT_BY_DEMAND warning: {ex.Message}");
            }

            var fallbackCandidate = new EnvironmentRoutingCandidate
            {
                Environment = normalizedEnvironment,
                DemandId = GetDecimal(dRow, "DemandId") ?? demandId,
                DemandCreationDate = GetDateTime(dRow, "DemandCreationDate"),
                ProductCode = GetString(dRow, "ProductCode"),
                ProcessCode = GetString(dRow, "ProcessCode"),
                ChannelCode = GetString(dRow, "ChannelCode"),
                ApplicationChannelCode = GetString(dRow, "ApplicationChannelCode"),
                DemandStatus = GetString(dRow, "DemandStatus"),
                ReferenceDemandId = GetDecimal(dRow, "ReferenceDemandId"),
                LinkedDemandId = GetDecimal(dRow, "LinkedDemandId"),
                AddendumSequence = contextAddendum ?? GetInt32(dRow, "AddendumSequence"),
                LastEliaUpdate = GetDateTime(dRow, "LastEliaUpdate"),
                EliaContractId = eliaContractId,
                ContractNumber = contractNumber,
                PremiumSequence = premiumSequence,
                GrossPremium = grossPremium,
                NetPremium = netPremium,
                FundFeatureCount = activeFundCount,
                HistoricalFundFeatureCount = historicalFundCount,
                FormulaFeatureCount = formulaCount,
                RawRoutingStatus = "FALLBACK_OK",
                MainQuerySucceeded = false,
                DemandRoutingFallbackUsed = true
            };

            await TryEnrichContractDatesSafeAsync(
                    database,
                    fallbackCandidate,
                    normalizedEnvironment,
                    cancellationToken)
                .ConfigureAwait(false);

            return fallbackCandidate;
        }

        private static async Task<EnvironmentRoutingCandidate> CompleteMissingDemandRoutingAsync(
            EnvironmentRoutingCandidate candidate,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(candidate);

            bool hasProduct = !string.IsNullOrWhiteSpace(candidate.ProductCode);
            bool hasProcess = !string.IsNullOrWhiteSpace(candidate.ProcessCode);
            bool hasChannel = !string.IsNullOrWhiteSpace(candidate.ChannelCode);
            bool hasApplicationChannel = !string.IsNullOrWhiteSpace(candidate.ApplicationChannelCode);
            bool hasDemandStatus = !string.IsNullOrWhiteSpace(candidate.DemandStatus);

            if (hasProduct && hasProcess && hasChannel && hasApplicationChannel && hasDemandStatus)
            {
                return candidate;
            }

            cancellationToken.ThrowIfCancellationRequested();

            string normalizedEnvironment = Settings.DbConfig.NormalizeEnvironment(candidate.Environment);
            var database = new DatabaseManager(normalizedEnvironment);
            string query = SqlQueries.GetQuery("GET_ELIA_DEMAND_ROUTING", normalizedEnvironment);

            using DataTable table = await database
                .GetDataAsync(
                    query,
                    new Dictionary<string, object> { ["@DemandId"] = candidate.DemandId },
                    cancellationToken)
                .ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            if (table.Rows.Count == 0)
            {
                return candidate;
            }

            DataRow bestRow = SelectBestDemandRoutingRow(table);

            string fallbackProductCode = GetString(bestRow, "ProductCode");
            string fallbackProcessCode = GetString(bestRow, "ProcessCode");
            string fallbackChannelCode = GetString(bestRow, "ChannelCode");
            string fallbackApplicationChannelCode = GetString(bestRow, "ApplicationChannelCode");
            string fallbackDemandStatus = GetString(bestRow, "DemandStatus");

            return new EnvironmentRoutingCandidate
            {
                Environment = candidate.Environment,
                DemandId = candidate.DemandId,
                DemandCreationDate = candidate.DemandCreationDate,
                ProductCode = FirstNotEmpty(candidate.ProductCode, fallbackProductCode),
                ProcessCode = FirstNotEmpty(candidate.ProcessCode, fallbackProcessCode),
                ChannelCode = FirstNotEmpty(candidate.ChannelCode, fallbackChannelCode),
                ApplicationChannelCode = FirstNotEmpty(candidate.ApplicationChannelCode, fallbackApplicationChannelCode),
                DemandStatus = FirstNotEmpty(candidate.DemandStatus, fallbackDemandStatus),
                ReferenceDemandId = candidate.ReferenceDemandId,
                LinkedDemandId = candidate.LinkedDemandId,
                AddendumSequence = candidate.AddendumSequence,
                LastEliaUpdate = candidate.LastEliaUpdate,
                EliaContractId = candidate.EliaContractId,
                ContractNumber = candidate.ContractNumber,
                PremiumSequence = candidate.PremiumSequence,
                GrossPremium = candidate.GrossPremium,
                NetPremium = candidate.NetPremium,
                FirstPaymentDate = candidate.FirstPaymentDate,
                PaymentDate = candidate.PaymentDate,
                ContractStartDate = candidate.ContractStartDate,
                PaymentMethodCode = candidate.PaymentMethodCode,
                PremiumGroupType = candidate.PremiumGroupType,
                FundFeatureCount = candidate.FundFeatureCount,
                HistoricalFundFeatureCount = candidate.HistoricalFundFeatureCount,
                FormulaFeatureCount = candidate.FormulaFeatureCount,
                RawRoutingStatus = candidate.RawRoutingStatus,
                MainQuerySucceeded = candidate.MainQuerySucceeded,
                DemandRoutingFallbackUsed = true
            };
        }

        private static async Task TryEnrichContractDatesSafeAsync(
            DatabaseManager database,
            EnvironmentRoutingCandidate candidate,
            string normalizedEnvironment,
            CancellationToken cancellationToken)
        {
            if (!candidate.EliaContractId.HasValue || string.IsNullOrWhiteSpace(candidate.ContractNumber))
            {
                decimal?[] relatedDemands = new[] { candidate.ReferenceDemandId, candidate.LinkedDemandId };
                foreach (decimal? relatedDemandId in relatedDemands)
                {
                    if (!relatedDemandId.HasValue || relatedDemandId.Value <= 0)
                        continue;

                    try
                    {
                        string contractContextQuery = SqlQueries.GetQuery("GET_ELIA_DEMAND_CONTRACT_CONTEXT", normalizedEnvironment);
                        using DataTable ctxTable = await database
                            .GetDataAsync(
                                contractContextQuery,
                                new Dictionary<string, object> { ["@DemandId"] = relatedDemandId.Value },
                                cancellationToken)
                            .ConfigureAwait(false);
                        for (int i = ctxTable.Rows.Count - 1; i >= 0; i--)
                        {
                            DataRow cRow = ctxTable.Rows[i];
                            candidate.EliaContractId ??= GetDecimal(cRow, "EliaContractId");
                            if (string.IsNullOrWhiteSpace(candidate.ContractNumber))
                            {
                                string cNum = GetString(cRow, "ContractNumber");
                                if (!string.IsNullOrWhiteSpace(cNum))
                                    candidate.ContractNumber = cNum;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Debug.WriteLine($"[PreActivationRouting] Related demand contract lookup note: {ex.Message}");
                    }
                }

                if (string.IsNullOrWhiteSpace(candidate.ContractNumber) &&
                    candidate.DemandId > 0 &&
                    SqlQueries.ContainsQuery("GET_CONTRACT_BY_RELATED_DEMAND", normalizedEnvironment))
                {
                    try
                    {
                        using DataTable relTable = await database
                            .GetDataAsync(
                                SqlQueries.GetQuery("GET_CONTRACT_BY_RELATED_DEMAND", normalizedEnvironment),
                                new Dictionary<string, object> { ["@DemandId"] = candidate.DemandId },
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (relTable.Rows.Count > 0)
                        {
                            DataRow relRow = relTable.Rows[0];
                            string relContract = GetString(relRow, "ContractNumber");
                            if (!string.IsNullOrWhiteSpace(relContract))
                            {
                                candidate.ContractNumber = relContract;
                                candidate.EliaContractId ??= GetDecimal(relRow, "EliaContractId");
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Debug.WriteLine($"[PreActivationRouting] Related demand SQL lookup note: {ex.Message}");
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(candidate.ContractNumber) &&
                candidate.EliaContractId.HasValue &&
                SqlQueries.ContainsQuery("GET_CONTRACT_BY_POLICYHOLDER_UCON", normalizedEnvironment))
            {
                try
                {
                    using DataTable phTable = await database
                        .GetDataAsync(
                            SqlQueries.GetQuery("GET_CONTRACT_BY_POLICYHOLDER_UCON", normalizedEnvironment),
                            new Dictionary<string, object> { ["@EliaId"] = candidate.EliaContractId.Value },
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (phTable.Rows.Count > 0)
                    {
                        string phContract = GetString(phTable.Rows[0], "ContractNumber");
                        if (!string.IsNullOrWhiteSpace(phContract))
                        {
                            candidate.ContractNumber = phContract;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[PreActivationRouting] Policyholder UCON contract lookup note: {ex.Message}");
                }
            }

            if (string.IsNullOrWhiteSpace(candidate.ContractNumber) &&
                candidate.DemandId > 0 &&
                SqlQueries.ContainsQuery("FJ1.TB5HDMD", normalizedEnvironment))
            {
                try
                {
                    using DataTable hdmdTable = await database
                        .GetDataAsync(
                            SqlQueries.GetQuery("FJ1.TB5HDMD", normalizedEnvironment),
                            new Dictionary<string, object> { ["@DemandIds"] = candidate.DemandId.ToString(CultureInfo.InvariantCulture) },
                            cancellationToken)
                        .ConfigureAwait(false);
                    foreach (DataRow hRow in hdmdTable.Rows)
                    {
                        string refExnDos = GetString(hRow, "IT5HDMDNREFEXNDOS");
                        if (IsValidExternalOrJclContractCandidate(refExnDos))
                        {
                            candidate.ContractNumber = refExnDos.Trim();
                            break;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[PreActivationRouting] TB5HDMD external ref lookup note: {ex.Message}");
                }
            }

            if (!candidate.EliaContractId.HasValue)
            {
                return;
            }

            // Enrichir le ChannelCode / ProductCode depuis une autre demande du même UCON si toujours absent (cas C05)
            if (string.IsNullOrWhiteSpace(candidate.ChannelCode) || string.IsNullOrWhiteSpace(candidate.ProductCode))
            {
                try
                {
                    using DataTable demandIdsTable = await database
                        .GetDataAsync(
                            SqlQueries.GetQuery("GET_ELIA_DEMAND_IDS", normalizedEnvironment),
                            new Dictionary<string, object> { ["@EliaId"] = candidate.EliaContractId.Value },
                            cancellationToken)
                        .ConfigureAwait(false);

                    for (int i = demandIdsTable.Rows.Count - 1; i >= 0; i--)
                    {
                        decimal? otherDemandId = GetDecimal(demandIdsTable.Rows[i], "IT5HDMDAIDN");
                        if (!otherDemandId.HasValue || otherDemandId.Value == candidate.DemandId)
                            continue;

                        using DataTable otherRouting = await database
                            .GetDataAsync(
                                SqlQueries.GetQuery("GET_ELIA_DEMAND_ROUTING", normalizedEnvironment),
                                new Dictionary<string, object> { ["@DemandId"] = otherDemandId.Value },
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (otherRouting.Rows.Count > 0)
                        {
                            DataRow otherRow = SelectBestDemandRoutingRow(otherRouting);
                            if (string.IsNullOrWhiteSpace(candidate.ChannelCode))
                                candidate.ChannelCode = GetString(otherRow, "ChannelCode");
                            if (string.IsNullOrWhiteSpace(candidate.ProductCode))
                                candidate.ProductCode = GetString(otherRow, "ProductCode");
                            if (string.IsNullOrWhiteSpace(candidate.ApplicationChannelCode))
                                candidate.ApplicationChannelCode = GetString(otherRow, "ApplicationChannelCode");
                        }

                        if (!string.IsNullOrWhiteSpace(candidate.ChannelCode) && !string.IsNullOrWhiteSpace(candidate.ProductCode))
                            break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[PreActivationRouting] UCON sibling demand channel enrichment note: {ex.Message}");
                }
            }

            bool needsPremiumOrDates =
                !candidate.GrossPremium.HasValue ||
                (!candidate.FirstPaymentDate.HasValue && !candidate.PaymentDate.HasValue);
            bool needsUconStartOrContract =
                !candidate.ContractStartDate.HasValue ||
                string.IsNullOrWhiteSpace(candidate.ContractNumber);

            if (!needsPremiumOrDates && !needsUconStartOrContract)
            {
                return;
            }

            try
            {
                var eliaParams = new Dictionary<string, object>
                {
                    ["@EliaId"] = candidate.EliaContractId.Value
                };

                if (needsPremiumOrDates && SqlQueries.ContainsQuery("FJ1.TB5UPRP", normalizedEnvironment))
                {
                    using DataTable prpTable = await database
                        .GetDataAsync(SqlQueries.GetQuery("FJ1.TB5UPRP", normalizedEnvironment), eliaParams, cancellationToken)
                        .ConfigureAwait(false);
                    if (prpTable.Rows.Count > 0)
                    {
                        DataRow prpRow = prpTable.Rows[0];
                        candidate.FirstPaymentDate ??= GetDateTime(prpRow, "IT5UPRPDPMRPAI");
                        candidate.PaymentDate ??= GetDateTime(prpRow, "IT5UPRPDVRS");
                        candidate.PremiumSequence ??= GetInt32(prpRow, "IT5UAVENSEQ");
                        candidate.GrossPremium ??= GetDecimal(prpRow, "IT5UPRPUBRU");
                        candidate.NetPremium ??= GetDecimal(prpRow, "IT5UPRPUNET");
                    }
                }

                if (needsUconStartOrContract && SqlQueries.ContainsQuery("FJ1.TB5UCON", normalizedEnvironment))
                {
                    using DataTable uconTable = await database
                        .GetDataAsync(SqlQueries.GetQuery("FJ1.TB5UCON", normalizedEnvironment), eliaParams, cancellationToken)
                        .ConfigureAwait(false);
                    if (uconTable.Rows.Count > 0)
                    {
                        DataRow uconRow = uconTable.Rows[0];
                        candidate.ContractStartDate ??= GetDateTime(uconRow, "IT5UCONDDEB");
                        if (string.IsNullOrWhiteSpace(candidate.ContractNumber))
                        {
                            foreach (DataRow row in uconTable.Rows)
                            {
                                string refExn = GetString(row, "IT5UCONLREFEXN");
                                if (!string.IsNullOrWhiteSpace(refExn))
                                {
                                    candidate.ContractNumber = refExn;
                                    break;
                                }

                                foreach (DataColumn col in uconTable.Columns)
                                {
                                    if (row[col] == DBNull.Value)
                                        continue;
                                    string? cellVal = row[col]?.ToString()?.Trim();
                                    if (IsFormatted372ContractCandidate(cellVal))
                                    {
                                        candidate.ContractNumber = cellVal!;
                                        break;
                                    }
                                }

                                if (!string.IsNullOrWhiteSpace(candidate.ContractNumber))
                                    break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Debug.WriteLine($"[PreActivationRouting] Optional date enrichment note: {ex.Message}");
            }
        }

        private static bool IsFormatted372ContractCandidate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string trimmed = value.Trim();
            return trimmed.Length == 14 &&
                   trimmed[3] == '-' &&
                   trimmed[11] == '-' &&
                   trimmed.Where(c => c != '-').All(char.IsAsciiDigit);
        }

        private static bool IsValidExternalOrJclContractCandidate(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string trimmed = value.Trim();
            if (IsFormatted372ContractCandidate(trimmed))
                return true;

            string digits = new string(trimmed.Where(char.IsAsciiDigit).ToArray());
            return digits.Length == 12 && trimmed.All(c => char.IsAsciiDigit(c) || c == '-' || c == ' ');
        }

        private static DataRow SelectBestRoutingRow(DataTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (table.Rows.Count == 0)
            {
                throw new InvalidOperationException("No routing row is available.");
            }

            return table
                .AsEnumerable()
                .OrderByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ProcessCode")))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ChannelCode")))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ProductCode")))
                .ThenByDescending(row => GetDecimal(row, "EliaContractId").HasValue)
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ContractNumber")))
                .ThenByDescending(row => GetInt32(row, "PremiumSequence") ?? int.MinValue)
                .ThenByDescending(row => GetDateTime(row, "LastEliaUpdate") ?? DateTime.MinValue)
                .First();
        }

        private static DataRow SelectBestDemandRoutingRow(DataTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (table.Rows.Count == 0)
            {
                throw new InvalidOperationException("No Demand routing row is available.");
            }

            return table
                .AsEnumerable()
                .OrderByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ProcessCode")))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ChannelCode")))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ProductCode")))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "ApplicationChannelCode")))
                .ThenByDescending(row => !string.IsNullOrWhiteSpace(GetString(row, "DemandStatus")))
                .First();
        }
    }
}
