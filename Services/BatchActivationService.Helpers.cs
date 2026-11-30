using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    public sealed partial class BatchActivationService
    {
        /// <summary>
        /// Lit directement un fichier Excel (.xls, .xlsx) ou CSV en mémoire sans fichier intermédiaire,
        /// en conservant le numéro de ligne exact (1-based) du fichier Excel/CSV d'origine et les éventuelles colonnes de profil.
        /// </summary>
        private static async Task<IReadOnlyList<BatchInputItem>> ReadInputFileAsync(
            string filePath,
            CancellationToken token)
        {
            IReadOnlyList<BatchFileRow> batchRows =
                await ExcelHelper.ReadBatchRowsAsync(filePath, token).ConfigureAwait(false);

            var items = new List<BatchInputItem>(batchRows.Count);
            foreach (BatchFileRow row in batchRows)
            {
                items.Add(new BatchInputItem
                {
                    RawInput = row.RawInput,
                    TestId = row.TestId,
                    RowNumber = row.RowNumber,
                    Branch23Override = row.Branch23Override,
                    CategoryOverride = row.CategoryOverride,
                    Funds = row.Funds,
                    Overrides = row.Overrides
                });
            }

            return items;
        }

        /// <summary>
        /// Construit le dictionnaire d'overrides effectif d'une ligne Batch en protégeant strictement le mode SQL :
        /// - En mode SqlAutocomplete (par défaut) : retourne un dictionnaire vide afin qu'aucun canal/processus/BUCP global
        ///   sélectionné dans l'UI ou passé par le CLI n'écrase le ProcessCode (C01/C05) et le ChannelCode SQL propres à chaque ligne.
        /// - En mode SqlAutocompleteWithOverrides : n'applique que les surcharges explicitement renseignées dans uiOverrides
        ///   (ou à défaut les surcharges explicites passées hors uiOverrides) ainsi que les colonnes d'override propres à la ligne Excel.
        /// - En mode Manual : applique les valeurs manuelles globales puis les colonnes propres à la ligne Excel.
        /// </summary>
        public static IReadOnlyDictionary<string, string> BuildEffectiveItemOverrides(
            ActivationInputMode inputMode,
            string? globalBucp,
            string? globalCmdpmt,
            string? globalProcess,
            IReadOnlyDictionary<string, string>? uiOverrides,
            IReadOnlyDictionary<string, string>? rowOverrides)
        {
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (!inputMode.AllowsManualOverrides())
            {
                return merged;
            }

            if (inputMode == ActivationInputMode.Manual)
            {
                AddIfNonEmpty(merged, "BUCP", globalBucp);
                AddIfNonEmpty(merged, "CMDPMT", globalCmdpmt);
                AddIfNonEmpty(merged, "PROCESS", globalProcess);
            }
            else if (uiOverrides == null)
            {
                // Cas appel API direct en SqlAutocompleteWithOverrides sans dictionnaire uiOverrides dédié
                AddIfNonEmpty(merged, "BUCP", globalBucp);
                AddIfNonEmpty(merged, "CMDPMT", globalCmdpmt);
                AddIfNonEmpty(merged, "PROCESS", globalProcess);
            }

            if (uiOverrides != null)
            {
                foreach (KeyValuePair<string, string> kvp in uiOverrides)
                {
                    AddIfNonEmpty(merged, kvp.Key, kvp.Value);
                }
            }

            if (rowOverrides != null)
            {
                foreach (KeyValuePair<string, string> kvp in rowOverrides)
                {
                    AddIfNonEmpty(merged, kvp.Key, kvp.Value);
                }
            }

            return merged;
        }

        private static void AddIfNonEmpty(
            IDictionary<string, string> target,
            string key,
            string? value)
        {
            if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value))
            {
                target[key.Trim().ToUpperInvariant()] = value.Trim();
            }
        }

        private static async Task AuthenticateAndPreloadAsync(
            string environment,
            string username,
            string password,
            bool preloadBranch23,
            Action<string>? onProgress,
            CancellationToken token)
        {
            var apiService = new MicroFocusApiService();
            var jclProcessor = new JclProcessorService(Settings.JclNetworkFolder);

            Task<bool> logonTask = apiService.LogonAsync(
                username,
                password,
                environment,
                message => onProgress?.Invoke(message),
                token);

            Task preloadTask = preloadBranch23
                ? jclProcessor.PreloadTemplatesAsync(
                    JclProcessorService.StandardActivationJobs
                        .Concat(ActivationOrchestrator.Branch23JclNames)
                        .Distinct(StringComparer.OrdinalIgnoreCase))
                : jclProcessor.PreloadTemplatesAsync();

            await Task.WhenAll(logonTask, preloadTask).ConfigureAwait(false);

            bool authenticated = await logonTask.ConfigureAwait(false);
            if (!authenticated)
            {
                throw new InvalidOperationException(
                    "Initial Mainframe authentication failed. Verify VPN connectivity, credentials and the selected environment.");
            }
        }

        private static ContractActivationTrace CreateInitialTrace(
            BatchInputItem item,
            bool isDemandId,
            string environment,
            string cus,
            string bucp,
            string cmdpmt,
            string process,
            bool skipPrime,
            string username)
        {
            return new ContractActivationTrace
            {
                RowNum = item.RowNumber,
                RawInput = item.RawInput,
                IsDemandId = isDemandId,
                Environment = environment,
                EnvIms = environment == "D" ? "T" : "C",
                Q2Region = environment == "D" ? "Q2T" : "Q2C",
                FastCtrlDsn = environment == "D"
                    ? "I0T.DB.CA.FIB.FASTCTRL"
                    : "I10.DB.CA.FIB.FASTCTRL",
                ServerNode = MicroFocusApiService.ActiveServer ?? "N/A",
                Channel = string.IsNullOrWhiteSpace(process) ? string.Empty : process.Trim().ToUpperInvariant(),
                ProcessCode = string.IsNullOrWhiteSpace(process) ? string.Empty : process.Trim().ToUpperInvariant(),
                Cus = cus,
                Bucp = string.IsNullOrWhiteSpace(bucp) ? string.Empty : bucp.Trim().PadLeft(5, '0'),
                Cmdpmt = string.IsNullOrWhiteSpace(cmdpmt) ? string.Empty : cmdpmt.Trim().ToUpperInvariant(),
                SkipPrime = skipPrime,
                Username = username ?? string.Empty,
                StartTime = DateTime.Now,
                FinalStatus = "PENDING"
            };
        }

        private static ContractActivationTrace CreatePass2TraceFromQueueItem(
            PendingBrokerActivationItem item,
            int fallbackOrder,
            string shortEnv,
            string effectiveCus,
            string username)
        {
            var restoredSteps = (item.PreD0Steps ?? new List<PendingBrokerStepSnapshot>())
                .OrderBy(s => s.StepOrder)
                .Select(s => s.ToExecutionStep())
                .ToList();

            string processCode = !string.IsNullOrWhiteSpace(item.ProcessCode)
                ? item.ProcessCode.Trim().ToUpperInvariant()
                : (item.ProductCategory.IsC05() ? "C05" : "C01");

            var trace = new ContractActivationTrace
            {
                RowNum = item.RowNum > 0 ? item.RowNum : fallbackOrder,
                RawInput = !string.IsNullOrWhiteSpace(item.RawInput)
                    ? item.RawInput
                    : (!string.IsNullOrWhiteSpace(item.ContractFormatted372) ? item.ContractFormatted372 : item.ContractNoCnt9),
                IsDemandId = item.IsDemandId,
                Environment = shortEnv,
                EnvIms = shortEnv == "D" ? "T" : "C",
                Q2Region = shortEnv == "D" ? "Q2T" : "Q2C",
                FastCtrlDsn = shortEnv == "D"
                    ? "I0T.DB.CA.FIB.FASTCTRL"
                    : "I10.DB.CA.FIB.FASTCTRL",
                ServerNode = MicroFocusApiService.ActiveServer ?? "N/A",
                DemandId = string.IsNullOrWhiteSpace(item.DemandId) ? "N/A" : item.DemandId,
                EliaUconId = string.IsNullOrWhiteSpace(item.UconId) ? "N/A" : item.UconId,
                ResolvedContract = !string.IsNullOrWhiteSpace(item.ContractFormatted372)
                    ? item.ContractFormatted372
                    : item.ContractNoCnt9,
                JclContract = !string.IsNullOrWhiteSpace(item.ContractNoCnt9)
                    ? item.ContractNoCnt9
                    : ContractNumberHelper.FormatForJcl(item.ContractFormatted372),
                ProductCode = item.ProductCode ?? string.Empty,
                ProcessCode = processCode,
                Channel = processCode,
                EliaChannelCode = item.ChannelCode ?? string.Empty,
                ApplicationChannelCode = item.ApplicationChannelCode ?? string.Empty,
                BusinessChannel = string.IsNullOrWhiteSpace(item.BusinessChannel)
                    ? "BROKER_NEW_GEN"
                    : item.BusinessChannel,
                PaymentChannel = ActivationPaymentChannel.BrokerNewGeneration,
                DistributionChannel = DistributionChannel.Broker,
                ProductCategory = item.ProductCategory,
                IsBranch23 = item.ProductCategory.RequiresFundsAndVniJobs(),
                BranchClassification = item.ProductCategory.RequiresFundsAndVniJobs()
                    ? ContractBranchClassification.Branch23
                    : ContractBranchClassification.Standard,
                Branch23Source = $"BrokerQueue Pass 1 ({item.CategoryDisplay})",
                Bucp = string.IsNullOrWhiteSpace(item.Bucp) ? "80819" : item.Bucp.PadLeft(5, '0'),
                Cmdpmt = string.IsNullOrWhiteSpace(item.Cmdpmt) ? "H" : item.Cmdpmt.Trim().ToUpperInvariant(),
                RoutingRule = item.RoutingRule ?? string.Empty,
                RoutingStatus = PreActivationRoutingStatus.Ready,
                RunDate = item.RunDate ?? string.Empty,
                RunDateSource = string.IsNullOrWhiteSpace(item.RunDateSource)
                    ? "Persisted Broker Pass 1"
                    : item.RunDateSource,
                RawPremium = string.IsNullOrWhiteSpace(item.RawPremium) ? "0.00" : item.RawPremium,
                NetPremium = string.IsNullOrWhiteSpace(item.NetPremium) ? "0.00" : item.NetPremium,
                FundFeatureCount = Math.Max(item.FundFeatureCount, item.ResolvedFunds?.Count ?? 0),
                Branch23Funds = item.ResolvedFunds != null
                    ? new List<string>(item.ResolvedFunds)
                    : new List<string>(),
                Branch23FundsSource = item.FundsSource ?? string.Empty,
                Cus = effectiveCus,
                Username = username ?? string.Empty,
                ExecutionPhase = ActivationExecutionPhase.BrokerResumeFromD0,
                LifecycleState = ContractExecutionLifecycleState.RunningImsActivation,
                PausedAt = item.PausedAt,
                NextPlannedJcl = "LI1J04D0",
                PlannedJclSummary = item.ResumeStepsPreview,
                Steps = restoredSteps,
                StartTime = DateTime.Now,
                FinalStatus = "RUNNING"
            };

            if (restoredSteps.Count > 0)
            {
                JobStepExecutionInfo lastPass1 = restoredSteps[^1];
                trace.LastExecutedJcl = lastPass1.JobName;
            }

            return trace;
        }

        private static void ApplyAutomaticPlanToTrace(
            ContractActivationTrace trace,
            AutomaticActivationPlan automaticPlan)
        {
            if (!string.IsNullOrWhiteSpace(automaticPlan.ContractNumber))
            {
                trace.ResolvedContract = automaticPlan.ContractNumber;
            }
            if (!string.IsNullOrWhiteSpace(automaticPlan.MainframeContractNumber))
            {
                trace.JclContract = automaticPlan.MainframeContractNumber;
            }
            if (!string.IsNullOrWhiteSpace(automaticPlan.EliaId))
            {
                trace.EliaUconId = automaticPlan.EliaId;
            }
            if (!string.IsNullOrWhiteSpace(automaticPlan.DemandId))
            {
                trace.DemandId = automaticPlan.DemandId;
            }
            if (!string.IsNullOrWhiteSpace(automaticPlan.LisaInternalId))
            {
                trace.LisaInternalId = automaticPlan.LisaInternalId;
            }

            trace.Bucp = automaticPlan.Bucp;
            trace.Cmdpmt = automaticPlan.PaymentCommand;
            trace.PaymentChannel = automaticPlan.PaymentChannel;
            trace.EliaChannelCode = automaticPlan.ChannelCode;
            trace.BusinessChannel = !string.IsNullOrWhiteSpace(automaticPlan.ResolvedChannel) &&
                                    automaticPlan.ResolvedChannel != "UNKNOWN"
                ? automaticPlan.ResolvedChannel
                : ResolveBusinessChannelName(automaticPlan.ChannelCode);
            trace.DistributionChannel = ContractProfileClassifier.ResolveDistributionChannel(
                automaticPlan.PaymentChannel,
                trace.BusinessChannel,
                automaticPlan.ChannelCode,
                automaticPlan.Bucp,
                automaticPlan.PaymentCommand);

            trace.ProductCode = automaticPlan.ProductCode;
            trace.ProcessCode = automaticPlan.ProcessCode;
            trace.Channel = automaticPlan.ProcessCode;
            trace.ProductCategory = automaticPlan.ProductCategory;
            trace.IsBranch23 = automaticPlan.ProductCategory.RequiresFundsAndVniJobs();
            trace.PlannedJclSummary = automaticPlan.PlannedJclSummary;
            trace.RoutingRule = automaticPlan.RoutingRule;
            trace.RunDate = automaticPlan.Drun;
            trace.RunDateSource = automaticPlan.RunDateSource;
            trace.RawPremium = automaticPlan.GrossPremium.ToString("0.00", CultureInfo.InvariantCulture);
            if (automaticPlan.NetPremium.HasValue)
            {
                trace.NetPremium = automaticPlan.NetPremium.Value.ToString("0.00", CultureInfo.InvariantCulture);
            }

            trace.FundFeatureCount = Math.Max(trace.FundFeatureCount, automaticPlan.FundFeatureCount);
            trace.HistoricalFundFeatureCount = Math.Max(trace.HistoricalFundFeatureCount, automaticPlan.HistoricalFundFeatureCount);
            trace.FormulaFeatureCount = Math.Max(trace.FormulaFeatureCount, automaticPlan.FormulaFeatureCount);

            if (automaticPlan.ResolvedFunds != null && automaticPlan.ResolvedFunds.Count > 0)
            {
                trace.Branch23Funds = automaticPlan.ResolvedFunds.ToList();
                trace.Branch23FundsSource = automaticPlan.FundsSource;
            }

            trace.RoutingDiagnostic =
                automaticPlan.RoutingRule +
                " | BusinessChannel=" + trace.BusinessChannel +
                " | Category=" + trace.CategoryDisplay +
                " | BUCP/CMDPMT=" + trace.Bucp + "/" + trace.Cmdpmt +
                " | AutomaticRoutingStatus=" + automaticPlan.RoutingStatus +
                " | RunDate=" + automaticPlan.Drun +
                " | RunDateSource=" + automaticPlan.RunDateSource;
        }

        private static BatchPreAnalyzedRow CreateBlockedRow(
            BatchInputItem item,
            ActivationLookupResult lookup,
            PreActivationRoutingInfo? routing,
            AutomaticActivationPlan? plan,
            JclRoutingDecision jclDecision,
            ContractActivationTrace trace,
            string environmentSuffix,
            IReadOnlyDictionary<string, string> effectiveOverrides)
        {
            return new BatchPreAnalyzedRow
            {
                RowNumber = item.RowNumber,
                RawInput = item.RawInput,
                TestId = item.TestId,
                IsDemandId = lookup.IsDemandId,
                Environment = environmentSuffix,
                Lookup = lookup,
                Routing = routing,
                Plan = plan,
                JclDecision = jclDecision,
                ExecutionGroup = BatchExecutionGroup.BlockedOrInvalid,
                Trace = trace,
                Branch23Override = item.Branch23Override,
                CategoryOverride = item.CategoryOverride,
                RowFunds = item.Funds,
                EffectiveOverrides = effectiveOverrides,
                BlockingReason = trace.FailureReason
            };
        }

        private static void PopulateTraceFromLookup(
            ContractActivationTrace trace,
            ActivationLookupResult lookup)
        {
            ArgumentNullException.ThrowIfNull(trace);
            ArgumentNullException.ThrowIfNull(lookup);

            trace.DbLookupDurationMs = lookup.LookupDurationMs;
            trace.DbDiagnosticStatus = lookup.DbDiagnosticStatus;
            trace.DbError = lookup.DbError;
            trace.EliaUconId = lookup.EliaUconId;
            trace.DemandId = lookup.DemandId;
            trace.LisaInternalId = lookup.LisaInternalId;
            trace.LisaContractNumber = lookup.LisaContractNumber;
            trace.ResolvedContract = lookup.ContractNumber;
            trace.JclContract = lookup.JclContract;

            if (!string.IsNullOrWhiteSpace(lookup.ResolvedEnvironment))
            {
                trace.Environment = NormalizeShortEnvironment(lookup.ResolvedEnvironment);
                trace.EnvIms = string.Equals(trace.Environment, "D", StringComparison.OrdinalIgnoreCase) ? "T" : "C";
                trace.Q2Region = string.Equals(trace.Environment, "D", StringComparison.OrdinalIgnoreCase) ? "Q2T" : "Q2C";
                trace.FastCtrlDsn = string.Equals(trace.Environment, "D", StringComparison.OrdinalIgnoreCase)
                    ? "I0T.DB.CA.FIB.FASTCTRL"
                    : "I10.DB.CA.FIB.FASTCTRL";
            }

            trace.ProductCode = lookup.ProductCode;
            trace.ProcessCode = lookup.ProcessCode;
            trace.EliaChannelCode = lookup.ChannelCode;
            trace.BusinessChannel = lookup.ResolvedBusinessChannel;
            trace.ApplicationChannelCode = lookup.ApplicationChannelCode;
            trace.DemandStatus = lookup.DemandStatus;
            trace.ProductCategory = lookup.ProductCategory;
            trace.DistributionChannel = lookup.DistributionChannel;

            if (!string.IsNullOrWhiteSpace(lookup.Bucp) && string.IsNullOrWhiteSpace(trace.Bucp))
            {
                trace.Bucp = lookup.Bucp;
            }
            if (!string.IsNullOrWhiteSpace(lookup.Cmdpmt) && string.IsNullOrWhiteSpace(trace.Cmdpmt))
            {
                trace.Cmdpmt = lookup.Cmdpmt;
            }

            if (PreActivationRoutingService.IsSupportedActivationProcess(lookup.ProcessCode))
            {
                trace.Channel = lookup.ProcessCode.Trim().ToUpperInvariant();
            }

            trace.PremiumSequence = lookup.PremiumSequence;
            trace.RawPremium = lookup.RawPremium;
            trace.NetPremium = lookup.NetPremium;
            trace.PaymentMethodCode = lookup.PaymentMethodCode;
            trace.PremiumGroupType = lookup.PremiumGroupType;
            trace.FundFeatureCount = lookup.FundFeatureCount;
            trace.HistoricalFundFeatureCount = lookup.HistoricalFundFeatureCount;
            trace.FormulaFeatureCount = lookup.FormulaFeatureCount;
            trace.BranchClassification = lookup.BranchClassification;
            trace.BranchDetectionSource = lookup.BranchDetectionSource;
            trace.BranchDetectionReason = lookup.BranchDetectionReason;

            if (lookup.ResolvedFunds != null && lookup.ResolvedFunds.Count > 0)
            {
                trace.Branch23Funds = lookup.ResolvedFunds.ToList();
                trace.Branch23FundsSource = lookup.FundsSource;
            }

            if (lookup.IsBranch23 == true)
            {
                trace.IsBranch23 = true;
                trace.Branch23Source = $"{lookup.BranchDetectionSource}: {lookup.BranchDetectionReason}";
            }
            else if (lookup.IsBranch23 == false)
            {
                trace.IsBranch23 = false;
                trace.Branch23Source = $"{lookup.BranchDetectionSource}: {lookup.BranchDetectionReason}";
            }

            trace.RoutingStatus = lookup.RoutingStatus;
            trace.RoutingDiagnostic = lookup.RoutingDiagnostic;
        }

        private static void AppendRoutingInformation(
            ContractActivationTrace trace,
            PreActivationRoutingInfo routing)
        {
            ArgumentNullException.ThrowIfNull(trace);
            ArgumentNullException.ThrowIfNull(routing);

            string routingSummary = routing.ToDiagnosticSummary();

            trace.DbDiagnosticStatus =
                string.IsNullOrWhiteSpace(trace.DbDiagnosticStatus) ||
                string.Equals(trace.DbDiagnosticStatus, "N/A", StringComparison.OrdinalIgnoreCase)
                    ? routingSummary
                    : trace.DbDiagnosticStatus + " | " + routingSummary;

            if (!string.IsNullOrWhiteSpace(routing.Environment))
            {
                string resolvedEnvironment = NormalizeShortEnvironment(routing.Environment);
                trace.Environment = resolvedEnvironment;
                trace.EnvIms = resolvedEnvironment == "D" ? "T" : "C";
                trace.Q2Region = resolvedEnvironment == "D" ? "Q2T" : "Q2C";
                trace.FastCtrlDsn = resolvedEnvironment == "D"
                    ? "I0T.DB.CA.FIB.FASTCTRL"
                    : "I10.DB.CA.FIB.FASTCTRL";
            }

            trace.DemandId = routing.DemandId.ToString(CultureInfo.InvariantCulture);

            if (routing.EliaContractId.HasValue)
            {
                trace.EliaUconId = routing.EliaContractId.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(routing.ContractNumber))
            {
                trace.ResolvedContract = routing.ContractNumber.Trim();
            }

            if (!string.IsNullOrWhiteSpace(routing.ProductCode))
            {
                trace.ProductCode = routing.ProductCode;
            }
            if (!string.IsNullOrWhiteSpace(routing.ProcessCode))
            {
                trace.ProcessCode = routing.ProcessCode;
                if (PreActivationRoutingService.IsSupportedActivationProcess(routing.ProcessCode))
                {
                    trace.Channel = routing.ProcessCode.Trim().ToUpperInvariant();
                }
            }
            if (!string.IsNullOrWhiteSpace(routing.ChannelCode))
            {
                trace.EliaChannelCode = routing.ChannelCode;
                trace.BusinessChannel = routing.BusinessChannelName;
            }
            if (!string.IsNullOrWhiteSpace(routing.ApplicationChannelCode))
            {
                trace.ApplicationChannelCode = routing.ApplicationChannelCode;
            }
            if (!string.IsNullOrWhiteSpace(routing.DemandStatus))
            {
                trace.DemandStatus = routing.DemandStatus;
            }

            if (routing.PremiumSequence.HasValue)
            {
                trace.PremiumSequence = routing.PremiumSequence.Value.ToString(CultureInfo.InvariantCulture);
            }
            if (routing.GrossPremium.HasValue)
            {
                trace.RawPremium = routing.GrossPremium.Value.ToString("0.00", CultureInfo.InvariantCulture);
            }
            if (routing.NetPremium.HasValue)
            {
                trace.NetPremium = routing.NetPremium.Value.ToString("0.00", CultureInfo.InvariantCulture);
            }

            trace.PaymentMethodCode = routing.PaymentMethodCode ?? trace.PaymentMethodCode;
            trace.PremiumGroupType = routing.PremiumGroupType ?? trace.PremiumGroupType;
            trace.FundFeatureCount = Math.Max(trace.FundFeatureCount, routing.ActiveFundFeatureCount);
            trace.HistoricalFundFeatureCount = Math.Max(trace.HistoricalFundFeatureCount, routing.HistoricalFundFeatureCount);
            trace.FormulaFeatureCount = Math.Max(trace.FormulaFeatureCount, routing.FormulaFeatureCount);
            trace.BranchClassification = routing.BranchClassification;
            trace.BranchDetectionSource = routing.BranchDetectionSource;
            trace.BranchDetectionReason = routing.BranchDetectionReason;
            trace.RoutingStatus = routing.RoutingStatus;

            if (routing.DistinctFundCodes.Count > 0 && trace.Branch23Funds.Count == 0)
            {
                trace.Branch23Funds = routing.DistinctFundCodes.ToList();
                trace.Branch23FundsSource = "ELIA TB5UGFF/TB5UPRF";
            }

            if (string.IsNullOrWhiteSpace(trace.Bucp))
            {
                trace.Bucp = routing.ProposedBucp;
            }
            if (string.IsNullOrWhiteSpace(trace.Cmdpmt))
            {
                trace.Cmdpmt = routing.ProposedPaymentCommand;
            }
        }

        private static bool ValidateLookupForActivation(
            BatchInputItem item,
            bool isDemandId,
            string environment,
            ActivationLookupResult lookup,
            PreActivationRoutingInfo? routing,
            ContractActivationTrace trace)
        {
            if (isDemandId && string.IsNullOrWhiteSpace(lookup.ContractNumber))
            {
                trace.FinalStatus = "FAILED";
                trace.FailureStage = routing?.RoutingStatus == PreActivationRoutingStatus.EliaContractNotLinked
                    ? "ELIA_CONTRACT_NOT_LINKED"
                    : "DB_DEMAND_LOOKUP";
                trace.FailureReason =
                    $"No contract number is currently associated with Demand ID '{item.RawInput}' in {environment}000.";
                trace.RootCauseAnalysis =
                    "The Demand exists without a linked UCON contract, or TB5UCON does not yet contain an external contract reference.";
                trace.RecommendedAction =
                    "Verify the Demand status in TB5HDMD and the links in TB5HELT/TB5UCON.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(lookup.ContractNumber))
            {
                trace.FinalStatus = "FAILED";
                trace.FailureStage = "DB_CONTRACT_NOT_FOUND";
                trace.FailureReason = $"Contract '{item.RawInput}' was not found in {environment}000.";
                trace.RootCauseAnalysis = "No matching contract reference was found in TB5UCON.";
                trace.RecommendedAction = "Verify the contract format and environment.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(lookup.JclContract))
            {
                trace.FinalStatus = "FAILED";
                trace.FailureStage = "JCL_CONTRACT_NOT_RESOLVED";
                trace.FailureReason =
                    $"The JCL contract identifier could not be generated from '{lookup.ContractNumber}'.";
                trace.RootCauseAnalysis =
                    "The resolved contract reference does not match the expected extended contract format.";
                trace.RecommendedAction = "Verify the contract format before submitting jobs.";
                return false;
            }

            return true;
        }

        private static void ConfigurePremiumFailure(
            ContractActivationTrace trace,
            ActivationLookupResult lookup,
            string environment)
        {
            trace.FinalStatus = "FAILED";
            trace.FailureStage = lookup.FoundInElia ? "DB_PREMIUM_ZERO" : "DB_CONTRACT_NOT_FOUND";
            trace.FailureReason = lookup.FoundInElia
                ? $"Contract '{trace.ResolvedContract}' has no positive gross premium in TB5UPRP."
                : $"Contract '{trace.RawInput}' does not exist in ELIA environment {environment}000.";
            trace.RootCauseAnalysis = lookup.FoundInElia
                ? "ADDPRCT requires IT5UPRPUBRU to be greater than zero when Skip Prime is disabled on C01/C02/C03."
                : "No ELIA contract was found for the supplied identifier.";
            trace.RecommendedAction = lookup.FoundInElia
                ? "Verify TB5UPRP, or enable Skip Prime if the contract requires activation without premium."
                : "Verify the input identifier and environment.";
        }

        private static void ReportBatchProgress(
            Action<BatchProgressInfo>? onBatchProgress,
            ContractActivationTrace trace,
            int currentItem,
            int totalItems,
            string? statusOverride = null,
            double intraItemFraction = 0.0)
        {
            onBatchProgress?.Invoke(
                new BatchProgressInfo
                {
                    RowNum = trace.RowNum,
                    Environment = trace.Environment,
                    ContractId = trace.ResolvedContract,
                    JclContract = trace.JclContract,
                    InternalId = trace.LisaInternalId,
                    Product = trace.ProductCode,
                    ProductCode = trace.ProductCode,
                    Premium = trace.RawPremium,
                    UconId = trace.EliaUconId,
                    DemandId = trace.DemandId,
                    ProcessCode = !string.IsNullOrWhiteSpace(trace.ProcessCode)
                        ? trace.ProcessCode
                        : trace.Channel,
                    ChannelCode = trace.EliaChannelCode,
                    BusinessChannel = trace.BusinessChannel,
                    Bucp = trace.Bucp,
                    Cmdpmt = trace.Cmdpmt,
                    FundsSummary = trace.Branch23Funds.Count > 0
                        ? string.Join(", ", trace.Branch23Funds)
                        : "-",
                    IsBranch23 = trace.IsBranch23,
                    BranchDisplay = trace.CategoryDisplay,
                    Status = string.IsNullOrWhiteSpace(statusOverride)
                        ? trace.FinalStatus
                        : statusOverride,
                    CurrentItem = currentItem,
                    TotalItems = totalItems,
                    IntraItemFraction = intraItemFraction
                });
        }

        private static bool HasPositivePremium(string? value)
        {
            string cleaned = (value ?? "0").Replace(",", ".").Trim();
            return decimal.TryParse(
                       cleaned,
                       NumberStyles.Any,
                       CultureInfo.InvariantCulture,
                       out decimal amount) &&
                   amount > 0m;
        }

        private static IBranch23FundSource? BuildBranch23FundSource(
            bool isBranch23,
            string? rowFunds,
            string? defaultFunds)
        {
            if (!isBranch23)
            {
                return null;
            }

            string? configuredFunds = !string.IsNullOrWhiteSpace(rowFunds)
                ? rowFunds
                : defaultFunds;

            IReadOnlyList<string> parsedFunds = ConfiguredBranch23FundSource.Parse(configuredFunds);
            return new ConfiguredBranch23FundSource(parsedFunds);
        }

        private static void AddTraceOnce(
            ConcurrentBag<ContractActivationTrace> traces,
            ContractActivationTrace trace,
            ref bool traceAdded)
        {
            if (traceAdded)
            {
                return;
            }

            traces.Add(trace);
            traceAdded = true;
        }

        private static void ValidateBatchStartArguments(
            string filePath,
            string environment,
            string outputDirectory,
            BatchPreAnalysisSummary? preAnalyzedBatch)
        {
            if (preAnalyzedBatch == null)
            {
                if (string.IsNullOrWhiteSpace(filePath))
                    throw new ArgumentException("The input file path is required.", nameof(filePath));
                if (!File.Exists(filePath))
                    throw new FileNotFoundException("The batch input file does not exist.", filePath);
            }

            if (string.IsNullOrWhiteSpace(environment))
                throw new ArgumentException("The environment is required.", nameof(environment));
            if (string.IsNullOrWhiteSpace(outputDirectory))
                throw new ArgumentException("The output directory is required.", nameof(outputDirectory));
        }

        private static string NormalizeShortEnvironment(string environment)
        {
            string normalized = (environment ?? string.Empty).Trim().ToUpperInvariant();
            if (normalized.StartsWith("D", StringComparison.Ordinal)) return "D";
            if (normalized.StartsWith("Q", StringComparison.Ordinal)) return "Q";

            throw new ArgumentException(
                $"Unsupported batch environment: '{environment}'. Only D and Q are currently supported.",
                nameof(environment));
        }

        private static string ResolveBusinessChannelName(string? channelCode)
        {
            return PreActivationRoutingInfo.ResolveBusinessChannel(channelCode) switch
            {
                PreActivationBusinessChannel.Bank => "BANK",
                PreActivationBusinessChannel.BrokerNewGeneration => "BROKER_NEW_GEN",
                _ => "UNKNOWN"
            };
        }

        private static string DisplayValue(string? value) =>
            string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

        private sealed class BatchInputItem
        {
            public string RawInput { get; init; } = string.Empty;
            public string TestId { get; init; } = string.Empty;
            public int RowNumber { get; init; }
            public bool? Branch23Override { get; init; }
            public ContractProductCategory? CategoryOverride { get; init; }
            public string? Funds { get; init; }
            public IReadOnlyDictionary<string, string> Overrides { get; init; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
