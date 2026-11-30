using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Services;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AutoActivator.Gui.Views
{
    /// <summary>
    /// Classe partielle de mapping temps réel, d'Upsert UI sans doublon, de barres de progression
    /// et de lecture des paramètres d'entrée pour ActivationView.
    /// </summary>
    public partial class ActivationView
    {
        private static readonly SolidColorBrush BadgeBankBgBrush = CreateFrozenBrush("#EFF6FF");
        private static readonly SolidColorBrush BadgeBankBorderBrush = CreateFrozenBrush("#BFDBFE");
        private static readonly SolidColorBrush BadgeBankTextBrush = CreateFrozenBrush("#1E40AF");

        private static readonly SolidColorBrush BadgeBrokerBgBrush = CreateFrozenBrush("#FEF3C7");
        private static readonly SolidColorBrush BadgeBrokerBorderBrush = CreateFrozenBrush("#F59E0B");
        private static readonly SolidColorBrush BadgeBrokerTextBrush = CreateFrozenBrush("#B45309");

        private static readonly SolidColorBrush BadgeNeutralBgBrush = CreateFrozenBrush("#F1F5F9");
        private static readonly SolidColorBrush BadgeNeutralBorderBrush = CreateFrozenBrush("#CBD5E1");
        private static readonly SolidColorBrush BadgeNeutralTextBrush = CreateFrozenBrush("#334155");

        private static readonly SolidColorBrush BadgeIndigoBgBrush = CreateFrozenBrush("#EEF2FF");
        private static readonly SolidColorBrush BadgeIndigoBorderBrush = CreateFrozenBrush("#C7D2FE");
        private static readonly SolidColorBrush BadgeIndigoTextBrush = CreateFrozenBrush("#4338CA");

        private static readonly SolidColorBrush BadgeCyanBgBrush = CreateFrozenBrush("#ECFEFF");
        private static readonly SolidColorBrush BadgeCyanBorderBrush = CreateFrozenBrush("#A5F3FC");
        private static readonly SolidColorBrush BadgeCyanTextBrush = CreateFrozenBrush("#0E7490");

        private static readonly SolidColorBrush BadgeVioletBgBrush = CreateFrozenBrush("#F5F3FF");
        private static readonly SolidColorBrush BadgeVioletBorderBrush = CreateFrozenBrush("#DDD6FE");
        private static readonly SolidColorBrush BadgeVioletTextBrush = CreateFrozenBrush("#6D28D9");

        private static readonly SolidColorBrush BannerReadyBgBrush = CreateFrozenBrush("#F8FAFC");
        private static readonly SolidColorBrush BannerReadyBorderBrush = CreateFrozenBrush("#CBD5E1");
        private static readonly SolidColorBrush BannerBrokerBgBrush = CreateFrozenBrush("#FFFBEB");
        private static readonly SolidColorBrush BannerBrokerBorderBrush = CreateFrozenBrush("#FCD34D");
        private static readonly SolidColorBrush BannerErrorBgBrush = CreateFrozenBrush("#FEF2F2");
        private static readonly SolidColorBrush BannerErrorBorderBrush = CreateFrozenBrush("#FECACA");
        private static readonly SolidColorBrush BannerActiveBgBrush = CreateFrozenBrush("#F0FDF4");
        private static readonly SolidColorBrush BannerActiveBorderBrush = CreateFrozenBrush("#BBF7D0");

        private static SolidColorBrush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            if (brush.CanFreeze)
            {
                brush.Freeze();
            }
            return brush;
        }

        private static ActivationHistoryItem CreateHistoryItem(
            ContractActivationTrace trace,
            bool isUiIdle = true)
        {
            string normalizedFinal = (trace.FinalStatus ?? string.Empty).Trim().ToUpperInvariant();

            string statusDisplay;
            if (trace.IsPausedForBrokerWeb || normalizedFinal == "WAITING_BROKER_WEB")
            {
                statusDisplay = "WAITING BROKER WEB";
            }
            else if (trace.IsMissingInScnttAfterD2 || normalizedFinal == "MISSING_IN_SCNTT0_AFTER_D2")
            {
                statusDisplay = "MISSING IN SCNTT0 AFTER D2";
            }
            else
            {
                statusDisplay = normalizedFinal switch
                {
                    "READY" => "READY",
                    "PENDING" or "RUNNING" => "RUNNING",
                    "SUCCESS" => "SUCCESS",
                    "ALREADY_ACTIVE" => "ALREADY ACTIVE",
                    "CANCELLED" => "CANCELLED",
                    "PENDING_ASYNC_LISA_CREATION" => "PENDING ASYNC LISA CREATION",
                    _ => trace.LifecycleState switch
                    {
                        ContractExecutionLifecycleState.Ready => "READY",
                        ContractExecutionLifecycleState.PreAnalyzing or
                        ContractExecutionLifecycleState.RunningPreD0 or
                        ContractExecutionLifecycleState.RunningImsActivation or
                        ContractExecutionLifecycleState.RunningFundsAndVni => "RUNNING",
                        _ => "FAILED"
                    }
                };
            }

            string diagnosticSummary = BuildHumanDiagnosticMessage(trace, statusDisplay);

            string shortEnv = NormalizeShortEnvironment(trace.Environment);
            string fullEnv = shortEnv + "000";

            string productCode = string.IsNullOrWhiteSpace(trace.ProductCode)
                ? "-"
                : trace.ProductCode.Trim();
            string processCode = !string.IsNullOrWhiteSpace(trace.ProcessCode)
                ? trace.ProcessCode.Trim()
                : !string.IsNullOrWhiteSpace(trace.Channel)
                    ? trace.Channel.Trim()
                    : "-";
            string contractId = !IsMissingValue(trace.ResolvedContract)
                ? ContractNumberHelper.FormatDisplay372(trace.ResolvedContract)
                : Display(trace.RawInput);
            string jclContract = IsMissingValue(trace.JclContract) ? "-" : trace.JclContract.Trim();
            string demandId = !IsMissingValue(trace.DemandId)
                ? trace.DemandId.Trim()
                : (trace.IsDemandId ? Display(trace.RawInput) : "-");

            string logicalKey = BuildLogicalHistoryKey(
                fullEnv,
                jclContract,
                contractId,
                demandId,
                trace.RawInput);

            long durationMs = trace.TotalDurationMs;
            if (durationMs <= 0 && statusDisplay == "RUNNING" && trace.StartTime != default)
            {
                durationMs = Math.Max(0, (long)(DateTime.Now - trace.StartTime).TotalMilliseconds);
            }

            string durationDisplay = FormatDurationReadable(durationMs, statusDisplay);
            int rowOrder = trace.RowNum > 0 ? trace.RowNum : 999999;

            return new ActivationHistoryItem
            {
                LogicalContractKey = logicalKey,
                RowSortOrder = rowOrder,
                RowNum = trace.RowNum > 0
                    ? trace.RowNum.ToString(CultureInfo.InvariantCulture)
                    : "Unit",
                Time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Env = fullEnv,
                InputId = trace.RawInput ?? string.Empty,
                DemandId = demandId,
                DemandStatus = Display(trace.DemandStatus),
                UconId = Display(trace.EliaUconId),
                LisaId = Display(trace.LisaInternalId),
                ContractId = contractId,
                JclContract = jclContract,
                ProductCode = productCode,
                ProcessCode = processCode,
                ChannelCode = Display(trace.EliaChannelCode),
                BusinessChannel = ResolveBusinessChannelDisplay(trace),
                DistributionChannel = trace.DistributionChannel,
                ProductCategory = trace.ProductCategory,
                Bucp = Display(trace.Bucp),
                Cmdpmt = Display(trace.Cmdpmt),
                RunDate = Display(trace.RunDate),
                RoutingRule = Display(trace.RoutingRule),
                Premium = NormalizePremiumDisplay(trace.RawPremium),
                FundsSummary = FormatFundsSummary(trace),
                IsBranch23 = trace.IsBranch23,
                LastExecutedJcl = Display(trace.LastExecutedJcl),
                NextPlannedJcl = Display(trace.NextPlannedJcl),
                PlannedJclSummary = trace.PlannedJclSummary ?? string.Empty,
                StepsInfo = string.IsNullOrWhiteSpace(trace.StepsSummary) ? "-" : trace.StepsSummary,
                DurationMs = durationMs,
                Duration = durationDisplay,
                Status = statusDisplay,
                DiagnosticSummary = diagnosticSummary,
                RecommendedAction = trace.RecommendedAction ?? string.Empty,
                FullTrace = trace,
                IsUiIdle = isUiIdle
            };
        }

        private static string BuildHumanDiagnosticMessage(
            ContractActivationTrace trace,
            string statusDisplay)
        {
            return statusDisplay switch
            {
                "READY" => trace.IsBrokerChannel
                    ? $"Prêt (Broker) — ⏸ Pause Web prévue avant LI1J04D0 · {trace.PlannedJclSummary}"
                    : $"Prêt (Banque) — Séquence : {trace.PlannedJclSummary}",
                "RUNNING" => trace.LifecycleState switch
                {
                    ContractExecutionLifecycleState.PreAnalyzing =>
                        "Pré-analyse SQL ELIA / LISA en cours...",
                    ContractExecutionLifecycleState.RunningPreD0 =>
                        $"Exécution pré-D0 en cours ({Display(trace.LastExecutedJcl)})...",
                    ContractExecutionLifecycleState.RunningImsActivation =>
                        $"Activation IMS D0/D2 en cours ({Display(trace.LastExecutedJcl)})...",
                    ContractExecutionLifecycleState.RunningFundsAndVni =>
                        "Vérification VNI et consolidation des fonds (LVDQ) en cours...",
                    _ => trace.Steps != null && trace.Steps.Count > 0
                        ? trace.StepsSummary
                        : "Exécution en cours..."
                },
                "WAITING BROKER WEB" =>
                    $"⏸ En attente d'activation manuelle Web avant LI1J04D0 ({trace.StepsSummary})",
                "MISSING IN SCNTT0 AFTER D2" =>
                    "Absent de SCNTT0 après D2 — vérifier l'activation Web puis cliquer sur « Relancer D0 »",
                "SUCCESS" =>
                    $"Activé avec succès ({trace.StepsSummary})",
                "ALREADY ACTIVE" =>
                    !string.IsNullOrWhiteSpace(trace.FailureReason)
                        ? trace.FailureReason
                        : "Contrat déjà actif en LISA (LV.SCNTT0 État 4 — aucun JCL requis)",
                "PENDING ASYNC LISA CREATION" =>
                    "LI1J04D2 terminé — synchronisation asynchrone LISA en cours (ne pas rejouer D0/D2)",
                "CANCELLED" =>
                    !string.IsNullOrWhiteSpace(trace.FailureReason)
                        ? trace.FailureReason
                        : "Exécution annulée par l'opérateur",
                _ => !string.IsNullOrWhiteSpace(trace.FailureReason)
                    ? (!string.IsNullOrWhiteSpace(trace.FailureStage) && trace.FailureStage != "NONE"
                        ? $"{trace.FailureStage}: {trace.FailureReason}"
                        : trace.FailureReason)
                    : trace.StepsSummary
            };
        }

        private static string BuildLogicalHistoryKey(
            string fullEnvironment,
            string? jclContract,
            string? contractFormatted,
            string? demandId,
            string? rawInput)
        {
            try
            {
                string contractCandidate = !IsMissingValue(jclContract) && jclContract != "-"
                    ? jclContract!
                    : (!IsMissingValue(contractFormatted) && contractFormatted != "-" ? contractFormatted! : string.Empty);

                return BrokerPendingQueueService.BuildUniqueKey(
                    fullEnvironment,
                    contractCandidate,
                    IsMissingValue(demandId) || demandId == "-" ? null : demandId,
                    rawInput);
            }
            catch
            {
                return $"{fullEnvironment}::RAW::{(rawInput ?? Guid.NewGuid().ToString("N")).Trim().ToUpperInvariant()}";
            }
        }

        private static string FormatDurationReadable(long durationMs, string statusDisplay)
        {
            if (durationMs <= 0)
            {
                return statusDisplay == "READY" ? "-" : "0.0s";
            }

            double totalSeconds = durationMs / 1000.0;
            if (totalSeconds < 60.0)
            {
                return $"{totalSeconds:F1}s";
            }

            long minutes = durationMs / 60000;
            double remSeconds = (durationMs % 60000) / 1000.0;
            return $"{minutes}m {remSeconds:00}s";
        }

        private static string FormatFundsSummary(ContractActivationTrace trace)
        {
            string funds = trace.Branch23Funds != null && trace.Branch23Funds.Count > 0
                ? string.Join(", ", trace.Branch23Funds)
                : trace.FundFeatureCount > 0
                    ? $"{trace.FundFeatureCount} fonds actif(s)"
                    : string.Empty;

            string mvtState = !IsMissingValue(trace.Branch23MovementState)
                ? $"[Mvt:{trace.Branch23MovementState}]"
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(funds) && !string.IsNullOrWhiteSpace(mvtState))
            {
                return $"{funds} {mvtState}";
            }

            if (!string.IsNullOrWhiteSpace(funds))
            {
                return funds;
            }

            if (!string.IsNullOrWhiteSpace(mvtState))
            {
                return mvtState;
            }

            return trace.IsBranch23 ? "Avec fonds" : "-";
        }

        private static string EscapeCsv(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            string clean = value.Replace("\r", " ").Replace("\n", " ").Trim();
            if (clean.Contains(';') || clean.Contains('"'))
            {
                return $"\"{clean.Replace("\"", "\"\"")}\"";
            }

            return clean;
        }

        private static IReadOnlyDictionary<string, string> BuildUiOverrides(
            SingleActivationInput input)
        {
            var overrides = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            if (!input.InputMode.AllowsManualOverrides())
            {
                return overrides;
            }

            AddOverride(overrides, "BUCP", input.Bucp);
            AddOverride(overrides, "CMDPMT", input.Cmdpmt);
            AddOverride(overrides, "PROCESS", input.Process);
            AddOverride(overrides, "CHANNEL", input.ChannelCodeOverride);
            AddOverride(overrides, "DRUN", input.RunDateOverride);
            AddOverride(overrides, "AMOUNT", input.AmountOverride);
            return overrides;
        }

        private static IReadOnlyDictionary<string, string> BuildBatchUiOverrides(
            BatchActivationInput input)
        {
            var overrides = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            if (!input.InputMode.AllowsManualOverrides())
            {
                return overrides;
            }

            AddOverride(overrides, "BUCP", input.Bucp);
            AddOverride(overrides, "CMDPMT", input.Cmdpmt);
            AddOverride(overrides, "PROCESS", input.Process);
            AddOverride(overrides, "CHANNEL", input.ChannelCodeOverride);
            AddOverride(overrides, "DRUN", input.RunDateOverride);
            AddOverride(overrides, "AMOUNT", input.AmountOverride);
            return overrides;
        }

        private static string ComputeBatchPreAnalysisFingerprint(
            string filePath,
            string environment,
            string cus,
            ActivationInputMode inputMode,
            IReadOnlyDictionary<string, string> overrides,
            ActivationJobSelection jobSelection)
        {
            string fullPath = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFullPath(filePath);
            DateTime writeUtc = File.Exists(fullPath) ? File.GetLastWriteTimeUtc(fullPath) : DateTime.MinValue;
            string ovPart = string.Join(
                ",",
                overrides.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                         .Select(k => $"{k.Key}={k.Value}"));
            string selPart = jobSelection.ToShortSummary(includeBranch23: true);

            return $"{fullPath}|{writeUtc.Ticks}|{Settings.NormalizeEnvironmentSuffix(environment)}|{cus}|{inputMode}|{ovPart}|{selPart}";
        }

        private static void AddOverride(
            IDictionary<string, string> overrides,
            string key,
            string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                overrides[key] = value.Trim();
            }
        }

        private ActivationRoutingResult ResolveInputRouting(
            SingleActivationInput input,
            string? sqlChannelCode)
        {
            return _activationRoutingService.Resolve(
                input.InputMode == ActivationInputMode.Manual
                    ? input.ChannelCodeOverride
                    : sqlChannelCode,
                input.Bucp,
                input.Cmdpmt,
                input.InputMode);
        }

        private static void SelectComboBoxItemByContent(
            ComboBox comboBox,
            string content)
        {
            foreach (object entry in comboBox.Items)
            {
                if (entry is not ComboBoxItem item)
                {
                    continue;
                }

                if (!string.Equals(
                        item.Content?.ToString(),
                        content,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                comboBox.SelectedItem = item;
                break;
            }
        }

        // =============================================================
        // ROUTING ET TRACE
        // =============================================================

        private static void PopulateTraceFromPlan(
            ContractActivationTrace trace,
            AutomaticActivationPlan plan)
        {
            trace.RawInput = plan.InputValue;
            trace.IsDemandId = plan.InputIsDemandId;
            trace.Environment = NormalizeShortEnvironment(plan.Environment);
            trace.ResolvedContract = plan.ContractNumber;
            trace.JclContract = plan.MainframeContractNumber;
            trace.EliaUconId = plan.EliaId;
            trace.DemandId = plan.DemandId;
            if (!string.IsNullOrWhiteSpace(plan.LisaInternalId))
            {
                trace.LisaInternalId = plan.LisaInternalId;
            }
            trace.ProductCode = plan.ProductCode;
            trace.ProcessCode = plan.ProcessCode;
            trace.Channel = plan.ProcessCode;
            trace.EliaChannelCode = plan.ChannelCode;
            trace.ApplicationChannelCode = plan.ApplicationChannel;
            trace.DemandStatus = plan.DemandStatus;
            trace.RawPremium = plan.GrossPremium.ToString(
                "0.00",
                CultureInfo.InvariantCulture);
            trace.NetPremium = plan.NetPremium?.ToString(
                "0.00",
                CultureInfo.InvariantCulture) ?? string.Empty;
            trace.PaymentMethodCode = plan.EliaPaymentCode;
            trace.PaymentChannel = plan.PaymentChannel;
            trace.BusinessChannel = plan.ResolvedChannel;
            trace.Bucp = plan.Bucp;
            trace.Cmdpmt = plan.PaymentCommand;
            trace.RoutingRule = plan.RoutingRule;
            trace.RoutingStatus = PreActivationRoutingStatus.Ready;
            trace.RoutingDiagnostic = plan.Diagnostic;
            trace.RunDate = plan.Drun;
            trace.RunDateSource = plan.RunDateSource;
            trace.FundFeatureCount = plan.FundFeatureCount;
            if (plan.ResolvedFunds != null && plan.ResolvedFunds.Count > 0)
            {
                trace.Branch23Funds = new List<string>(plan.ResolvedFunds);
                trace.Branch23FundsSource = plan.FundsSource;
            }
            trace.ProductCategory = plan.ProductCategory;
            trace.PlannedJclSummary = plan.PlannedJclSummary;
            trace.IsBranch23 = plan.IsBranch23;
            trace.BranchClassification = plan.BranchClassification != ContractBranchClassification.Unknown
                ? plan.BranchClassification
                : (plan.IsBranch23
                    ? ContractBranchClassification.Branch23
                    : ContractBranchClassification.Standard);
            trace.Branch23Source = plan.ForceBranch23
                ? "Manual UI override"
                : plan.BranchDetectionSource != BranchDetectionSource.Unknown
                    ? $"{plan.BranchDetectionSource}: {plan.BranchDetectionReason}"
                    : "Automatic SQL activation plan";
        }

        private static ActivationLookupResult CreateLookupFromPlan(
            AutomaticActivationPlan plan)
        {
            return new ActivationLookupResult
            {
                ContractNumber = plan.ContractNumber,
                JclContract = plan.MainframeContractNumber,
                EliaUconId = plan.EliaId,
                DemandId = plan.DemandId,
                LisaInternalId = plan.LisaInternalId,
                ResolvedEnvironment = plan.Environment,
                ProductCode = plan.ProductCode,
                ProcessCode = plan.ProcessCode,
                ChannelCode = plan.ChannelCode,
                ApplicationChannelCode = plan.ApplicationChannel,
                DemandStatus = plan.DemandStatus,
                RawPremium = plan.GrossPremium.ToString(
                    "0.00",
                    CultureInfo.InvariantCulture),
                NetPremium = plan.NetPremium?.ToString(
                    "0.00",
                    CultureInfo.InvariantCulture) ?? string.Empty,
                PaymentMethodCode = plan.EliaPaymentCode,
                PaymentChannel = plan.PaymentChannel,
                BusinessChannel = plan.ResolvedChannel,
                Bucp = plan.Bucp,
                Cmdpmt = plan.PaymentCommand,
                RoutingRule = plan.RoutingRule,
                RunDate = plan.Drun,
                RunDateSource = plan.RunDateSource,
                FundFeatureCount = plan.FundFeatureCount,
                ProductCategory = plan.ProductCategory,
                ResolvedFunds = plan.ResolvedFunds != null ? plan.ResolvedFunds.ToList() : new List<string>(),
                FundsSource = plan.FundsSource,
                BranchClassification = plan.BranchClassification != ContractBranchClassification.Unknown
                    ? plan.BranchClassification
                    : (plan.IsBranch23
                        ? ContractBranchClassification.Branch23
                        : ContractBranchClassification.Standard),
                BranchDetectionSource = plan.BranchDetectionSource,
                BranchDetectionReason = plan.BranchDetectionReason,
                RoutingStatus = PreActivationRoutingStatus.Ready,
                RoutingDiagnostic = plan.Diagnostic
            };
        }

        private static string ResolveBusinessChannelDisplay(
            ContractActivationTrace trace)
        {
            if (!string.IsNullOrWhiteSpace(trace.BusinessChannel))
            {
                return trace.BusinessChannel.Trim().ToUpperInvariant();
            }

            return PreActivationRoutingInfo.ResolveBusinessChannel(
                trace.EliaChannelCode) switch
            {
                PreActivationBusinessChannel.Bank => "BANK",
                PreActivationBusinessChannel.BrokerNewGeneration =>
                    "BROKER_NEW_GEN",
                _ => "UNKNOWN"
            };
        }

        private static void PopulateInitialTrace(
            ContractActivationTrace trace,
            SingleActivationInput input,
            bool skipPrime)
        {
            trace.RawInput = input.RawInput;
            trace.IsDemandId = input.IsDemandId;
            trace.Environment = input.Environment;
            trace.EnvIms = input.Environment == "D" ? "T" : "C";
            trace.Q2Region = input.Environment == "D" ? "Q2T" : "Q2C";
            trace.FastCtrlDsn = input.Environment == "D"
                ? "I0T.DB.CA.FIB.FASTCTRL"
                : "I10.DB.CA.FIB.FASTCTRL";
            trace.Channel = input.InputMode == ActivationInputMode.SqlAutocomplete
                ? string.Empty
                : input.Process;
            trace.ProcessCode = input.InputMode == ActivationInputMode.SqlAutocomplete
                ? string.Empty
                : input.Process;
            trace.Cus = input.Cus;
            trace.Bucp = string.IsNullOrWhiteSpace(input.Bucp)
                ? string.Empty
                : input.Bucp.Trim().PadLeft(5, '0');
            trace.Cmdpmt = input.Cmdpmt;
            trace.SkipPrime = skipPrime;
            trace.Username = input.Username;
            trace.IsBranch23 = input.ForceBranch23;
            trace.Branch23Source = input.ForceBranch23
                ? "Manual UI override"
                : "Pending ELIA routing";
        }

        private static string BuildRoutingStatusMessage(
            ActivationLookupResult lookup,
            string process,
            ContractProductCategory category)
        {
            return
                $"ELIA routing resolved. " +
                $"Contract={Display(lookup.ContractNumber)}, " +
                $"Product={Display(lookup.ProductCode)}, " +
                $"Process={process}, " +
                $"Channel={Display(lookup.ChannelCode)}, " +
                $"Catégorie={category.ToDisplayBadge(process)}.";
        }

        private void ApplySinglePreAnalysisVisuals(SingleInputPreAnalysisResult? analysis, string? loadingOrErrorText = null, bool isError = false)
        {
            if (BorderSinglePreAnalysis == null)
            {
                return;
            }

            if (analysis == null)
            {
                if (string.IsNullOrWhiteSpace(loadingOrErrorText))
                {
                    BorderSinglePreAnalysis.Visibility = Visibility.Collapsed;
                    return;
                }

                BorderSinglePreAnalysis.Background = isError ? BannerErrorBgBrush : BannerReadyBgBrush;
                BorderSinglePreAnalysis.BorderBrush = isError ? BannerErrorBorderBrush : BannerReadyBorderBrush;
                TxtSinglePreHeadline.Text = loadingOrErrorText;
                TxtSinglePreHeadline.Foreground = isError ? MainWindow.StatusErrorBrush : MainWindow.StatusDefaultBrush;
                BdSingleChannelBadge.Visibility = Visibility.Collapsed;
                BdSingleCategoryBadge.Visibility = Visibility.Collapsed;
                BdSingleBrokerPauseTag.Visibility = Visibility.Collapsed;
                TxtSinglePreMeta.Text = string.Empty;
                TxtSinglePreJclSequence.Visibility = Visibility.Collapsed;
                BorderSinglePreAnalysis.Visibility = Visibility.Visible;
                return;
            }

            AutomaticActivationPlan plan = analysis.Plan;
            bool found = analysis.Lookup.FoundInElia && !IsMissingValue(plan.ContractNumber);

            if (!found)
            {
                BorderSinglePreAnalysis.Background = BannerErrorBgBrush;
                BorderSinglePreAnalysis.BorderBrush = BannerErrorBorderBrush;
                TxtSinglePreHeadline.Text = $"Introuvable sur {analysis.Environment} : {plan.Diagnostic}";
                TxtSinglePreHeadline.Foreground = MainWindow.StatusErrorBrush;
                BdSingleChannelBadge.Visibility = Visibility.Collapsed;
                BdSingleCategoryBadge.Visibility = Visibility.Collapsed;
                BdSingleBrokerPauseTag.Visibility = Visibility.Collapsed;
                TxtSinglePreMeta.Text = string.Empty;
                TxtSinglePreJclSequence.Visibility = Visibility.Collapsed;
                BorderSinglePreAnalysis.Visibility = Visibility.Visible;
                return;
            }

            string formatted372 = ContractNumberHelper.FormatDisplay372(plan.ContractNumber);
            string demandPart = !IsMissingValue(plan.DemandId) ? $" · Demande {plan.DemandId}" : string.Empty;
            TxtSinglePreHeadline.Text = $"Contrat {formatted372} (NO_CNT: {Display(plan.MainframeContractNumber)}){demandPart}";
            TxtSinglePreHeadline.Foreground = MainWindow.StatusDefaultBrush;

            // Badge Canal
            if (analysis.DistributionChannel == DistributionChannel.Broker)
            {
                BdSingleChannelBadge.Background = BadgeBrokerBgBrush;
                BdSingleChannelBadge.BorderBrush = BadgeBrokerBorderBrush;
                TxtSingleChannelBadge.Foreground = BadgeBrokerTextBrush;
                TxtSingleChannelBadge.Text = $"BROKER ({Display(plan.ChannelCode)} · {Display(plan.Bucp)}/{Display(plan.PaymentCommand)})";
                BdSingleChannelBadge.Visibility = Visibility.Visible;
            }
            else if (analysis.DistributionChannel == DistributionChannel.Bank)
            {
                BdSingleChannelBadge.Background = BadgeBankBgBrush;
                BdSingleChannelBadge.BorderBrush = BadgeBankBorderBrush;
                TxtSingleChannelBadge.Foreground = BadgeBankTextBrush;
                TxtSingleChannelBadge.Text = $"BANQUE ({Display(plan.ChannelCode)} · {Display(plan.Bucp)}/{Display(plan.PaymentCommand)})";
                BdSingleChannelBadge.Visibility = Visibility.Visible;
            }
            else
            {
                BdSingleChannelBadge.Background = BadgeNeutralBgBrush;
                BdSingleChannelBadge.BorderBrush = BadgeNeutralBorderBrush;
                TxtSingleChannelBadge.Foreground = BadgeNeutralTextBrush;
                TxtSingleChannelBadge.Text = "CANAL INCONNU";
                BdSingleChannelBadge.Visibility = Visibility.Visible;
            }

            // Badge Catégorie Produit
            ApplyCategoryBadgeColors(
                analysis.ProductCategory,
                BdSingleCategoryBadge,
                TxtSingleCategoryBadge,
                $"{analysis.ProductCategory.ToDisplayBadge(plan.ProcessCode)}" +
                (!IsMissingValue(plan.ProductCode) ? $" · {plan.ProductCode}" : string.Empty));
            BdSingleCategoryBadge.Visibility = Visibility.Visible;

            BdSingleBrokerPauseTag.Visibility =
                analysis.WillPauseBeforeD0ForBrokerWeb && !analysis.IsAlreadyActive
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            string fundsText = plan.ResolvedFunds != null && plan.ResolvedFunds.Count > 0
                ? $" · Fonds: {string.Join(", ", plan.ResolvedFunds)}"
                : string.Empty;

            TxtSinglePreMeta.Text =
                $"Prime {plan.GrossPremium:0.00} € · Date N {Display(plan.Drun)}{fundsText}";

            if (analysis.IsAlreadyActive)
            {
                BorderSinglePreAnalysis.Background = BannerActiveBgBrush;
                BorderSinglePreAnalysis.BorderBrush = BannerActiveBorderBrush;
                TxtSinglePreJclSequence.Text =
                    "✓ Contrat déjà actif en LISA (LV.SCNTT0 État 4) — utilisez Skip Prime uniquement en cas de rejeu explicite.";
            }
            else if (analysis.HasBlockingIssues)
            {
                BorderSinglePreAnalysis.Background = BannerErrorBgBrush;
                BorderSinglePreAnalysis.BorderBrush = BannerErrorBorderBrush;
                string reasons = string.Join(" | ", analysis.ValidationIssues.Where(i => i.IsBlocking).Select(i => i.Message));
                TxtSinglePreJclSequence.Text = $"⚠ Validation bloquante : {reasons}";
            }
            else if (analysis.WillPauseBeforeD0ForBrokerWeb)
            {
                BorderSinglePreAnalysis.Background = BannerBrokerBgBrush;
                BorderSinglePreAnalysis.BorderBrush = BannerBrokerBorderBrush;
                TxtSinglePreJclSequence.Text = $"Séquence prévue : {analysis.JclDecision.PlannedSequenceSummary}";
            }
            else
            {
                BorderSinglePreAnalysis.Background = BannerReadyBgBrush;
                BorderSinglePreAnalysis.BorderBrush = BannerReadyBorderBrush;
                TxtSinglePreJclSequence.Text = $"Séquence prévue : {analysis.JclDecision.PlannedSequenceSummary}";
            }

            TxtSinglePreJclSequence.Visibility = Visibility.Visible;
            BorderSinglePreAnalysis.Visibility = Visibility.Visible;
        }

        private static void ApplyCategoryBadgeColors(
            ContractProductCategory category,
            Border border,
            TextBlock textBlock,
            string text)
        {
            textBlock.Text = text;
            switch (category)
            {
                case ContractProductCategory.C01_Branch23:
                    border.Background = BadgeIndigoBgBrush;
                    border.BorderBrush = BadgeIndigoBorderBrush;
                    textBlock.Foreground = BadgeIndigoTextBrush;
                    break;
                case ContractProductCategory.C05_WithoutFunds:
                    border.Background = BadgeCyanBgBrush;
                    border.BorderBrush = BadgeCyanBorderBrush;
                    textBlock.Foreground = BadgeCyanTextBrush;
                    break;
                case ContractProductCategory.C05_WithFunds:
                    border.Background = BadgeVioletBgBrush;
                    border.BorderBrush = BadgeVioletBorderBrush;
                    textBlock.Foreground = BadgeVioletTextBrush;
                    break;
                default:
                    border.Background = BadgeNeutralBgBrush;
                    border.BorderBrush = BadgeNeutralBorderBrush;
                    textBlock.Foreground = BadgeNeutralTextBrush;
                    break;
            }
        }

        // =============================================================
        // RAPPORT UNITAIRE
        // =============================================================

        private string SaveSingleActivationReport(
            ContractActivationTrace trace,
            bool skipPrime)
        {
            Directory.CreateDirectory(Settings.OutputDir);

            string skipSuffix = skipPrime ? "_SKIP_PRIME" : string.Empty;
            string safeContract = SanitizeFileNamePart(
                IsMissingValue(trace.JclContract)
                    ? "Unknown"
                    : trace.JclContract);

            string path = Path.Combine(
                Settings.OutputDir,
                $"Single_Activation_{safeContract}{skipSuffix}_" +
                $"{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            string detailedReport =
                _activationDataService.FormatSingleActivationReport(trace);

            File.WriteAllText(
                path,
                detailedReport,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            return path;
        }

        // =============================================================
        // PROGRESSION UNIFIÉE (UNITAIRE & BATCH) VIA OperationProgressController
        // =============================================================

        private void UpdateBatchProgressDisplay(
            int processed,
            int total,
            string? currentContract,
            string? status = null,
            string? modeLabel = null,
            double? elapsedSecondsOverride = null)
        {
            _ = elapsedSecondsOverride;
            _batchProcessedCount = Math.Max(0, processed);
            _batchPlannedCount = Math.Max(0, total);
            if (_batchPlannedCount > 0 && _batchProcessedCount > _batchPlannedCount)
            {
                _batchProcessedCount = _batchPlannedCount;
            }

            string normalizedStatus = string.IsNullOrWhiteSpace(status)
                ? "RUNNING"
                : status.Trim().ToUpperInvariant();
            bool isBatch = modeLabel == null ||
                           modeLabel.Contains("BATCH", StringComparison.OrdinalIgnoreCase);

            switch (normalizedStatus)
            {
                case "READY":
                    _progressController.Reset(currentContract ?? "Prêt");
                    break;
                case "STARTING":
                    _progressController.Start(
                        currentContract ?? "Initialisation...",
                        _batchPlannedCount,
                        showEta: isBatch);
                    break;
                case "COMPLETED":
                    _progressController.Complete(
                        currentContract ?? "Opération terminée avec succès.",
                        warning: false,
                        finalProcessed: _batchProcessedCount,
                        finalTotal: _batchPlannedCount);
                    break;
                case "ALREADY_ACTIVE":
                    _progressController.Complete(
                        currentContract ?? "Contrat déjà actif dans LISA.",
                        warning: true,
                        finalProcessed: _batchPlannedCount > 0 ? _batchPlannedCount : _batchProcessedCount,
                        finalTotal: _batchPlannedCount > 0 ? _batchPlannedCount : 1);
                    break;
                case "CANCELLED":
                    _progressController.Cancel(
                        currentContract ?? "Opération annulée par l'utilisateur.",
                        finalProcessed: _batchProcessedCount,
                        finalTotal: _batchPlannedCount);
                    break;
                case "FAILED":
                    _progressController.Fail(
                        currentContract ?? "Échec de l'opération.",
                        finalProcessed: _batchProcessedCount,
                        finalTotal: _batchPlannedCount);
                    break;
                default:
                    _progressController.Report(
                        _batchProcessedCount,
                        Math.Max(1, _batchPlannedCount),
                        currentContract ?? "Traitement en cours...",
                        showEta: isBatch);
                    break;
            }
        }

        private void UpdateSingleActivationStepProgress(
            ContractActivationTrace trace,
            Stopwatch stopwatch,
            string liveMessage,
            string status = "RUNNING")
        {
            _ = stopwatch;
            int totalSteps = trace.Steps != null && trace.Steps.Count > 0
                ? trace.Steps.Count + 2
                : (trace.IsBranch23 ? 10 : 7);

            int completedJobs = 0;
            bool hasRunningJob = false;
            if (trace.Steps != null && trace.Steps.Count > 0)
            {
                foreach (var s in trace.Steps)
                {
                    if (s.IsSuccess || s.IsSkipped || s.Status == "CompleteRc8")
                    {
                        completedJobs++;
                    }
                    else if (string.Equals(s.Status, "RUNNING", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(s.Status, "SUBMITTED", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRunningJob = true;
                    }
                }
            }

            string contractLabel = !IsMissingValue(trace.ResolvedContract)
                ? trace.ResolvedContract
                : !IsMissingValue(trace.RawInput)
                    ? trace.RawInput
                    : "-";

            string detail = $"{contractLabel} ({trace.CategoryDisplay}) — {liveMessage}";
            string normalizedStatus = string.IsNullOrWhiteSpace(status)
                ? "RUNNING"
                : status.Trim().ToUpperInvariant();

            if (normalizedStatus is "COMPLETED" or "ALREADY_ACTIVE" or "CANCELLED" or "FAILED")
            {
                int doneCount = normalizedStatus is "COMPLETED" or "ALREADY_ACTIVE"
                    ? totalSteps
                    : Math.Min(totalSteps, 1 + completedJobs);
                UpdateBatchProgressDisplay(
                    doneCount,
                    totalSteps,
                    detail,
                    normalizedStatus,
                    "ACTIVATION UNITAIRE (ÉTAPES JCL/SQL)");
                return;
            }

            int stageInteger = Math.Min(totalSteps - 1, 1 + completedJobs);
            double smoothUnits = Math.Min(
                totalSteps - 0.15,
                1.0 + completedJobs + (hasRunningJob ? 0.5 : 0.2));

            _batchProcessedCount = stageInteger;
            _batchPlannedCount = totalSteps;

            _progressController.Report(
                smoothUnits,
                totalSteps,
                detail,
                showEta: false,
                processedDisplay: stageInteger.ToString(CultureInfo.InvariantCulture),
                plannedDisplay: totalSteps.ToString(CultureInfo.InvariantCulture));
        }

        private void HandleBatchProgress(
            MainWindow mainWindow,
            BatchProgressInfo progress)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(
                    () => HandleBatchProgress(mainWindow, progress));
                return;
            }

            if (string.Equals(progress.Status, "STARTING", StringComparison.OrdinalIgnoreCase))
            {
                _batchPlannedCount = Math.Max(0, progress.TotalItems);
                _batchProcessedCount = 0;
                _progressController.Report(
                    0,
                    Math.Max(1, _batchPlannedCount),
                    $"Lot prêt : {_batchPlannedCount} contrat(s) — exécution prioritaire Broker puis Banque...",
                    showEta: true,
                    processedDisplay: "0",
                    plannedDisplay: _batchPlannedCount.ToString(CultureInfo.InvariantCulture));
                return;
            }

            _batchProcessedCount = Math.Max(0, progress.CurrentItem);
            _batchPlannedCount = Math.Max(_batchPlannedCount, progress.TotalItems);

            string currentIdentifier = !IsMissingValue(progress.ContractId)
                ? progress.ContractId
                : !IsMissingValue(progress.DemandId)
                    ? progress.DemandId
                    : "-";

            int remaining = Math.Max(
                0,
                _batchPlannedCount - _batchProcessedCount);

            string product = string.IsNullOrWhiteSpace(progress.Product)
                ? "-"
                : progress.Product;
            string process = string.IsNullOrWhiteSpace(progress.ProcessCode)
                ? "-"
                : progress.ProcessCode;

            string liveDetail =
                $"Row #{progress.RowNum} : {currentIdentifier} ({progress.BranchDisplay} | {product}/{process}) — {progress.Status}";

            _progressController.Report(
                progress.EffectiveCompletedItems,
                Math.Max(1, _batchPlannedCount),
                liveDetail,
                showEta: true,
                processedDisplay: _batchProcessedCount.ToString(CultureInfo.InvariantCulture),
                plannedDisplay: _batchPlannedCount.ToString(CultureInfo.InvariantCulture));

            mainWindow.TxtStatus.Text =
                $"Progression : {_batchProcessedCount}/" +
                $"{_batchPlannedCount} traités ({remaining} restant(s)). " +
                $"Ligne={progress.RowNum}, Contrat={currentIdentifier}, Profil={progress.BranchDisplay}.";
            mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
        }

        // =============================================================
        // LECTURE DE L'INTERFACE & HELPERS
        // =============================================================

        private Task<SingleActivationInput> ReadSingleActivationInputAsync()
        {
            return Dispatcher.InvokeAsync(() =>
            {
                string rawInput = TxtActContract.Text.Trim();
                return new SingleActivationInput
                {
                    RawInput = rawInput,
                    IsDemandId = ExcelHelper.IsDemandIdInput(rawInput),
                    ForceBranch23 = false,
                    Branch23Funds = TxtActBranch23Funds?.Text ?? string.Empty,
                    Environment = GetSelectedEnvironment(),
                    Cus = TxtActCus.Text.Trim(),
                    InputMode = SelectedActivationInputMode,
                    Bucp = SelectedActivationInputMode.AllowsManualOverrides()
                        ? GetSelectedComboBoxContent(CmbActBucp, string.Empty)
                        : string.Empty,
                    Cmdpmt = SelectedActivationInputMode.AllowsManualOverrides()
                        ? GetSelectedComboBoxContent(CmbActCmdpmt, string.Empty)
                        : string.Empty,
                    RunDateOverride = SelectedActivationInputMode.AllowsManualOverrides()
                        ? (TxtActOverrideRunDate?.Text?.Trim() ?? string.Empty)
                        : string.Empty,
                    AmountOverride = SelectedActivationInputMode.AllowsManualOverrides()
                        ? (TxtActOverrideAmount?.Text?.Trim() ?? string.Empty)
                        : string.Empty,
                    ChannelCodeOverride = string.Empty,
                    Process = SelectedActivationInputMode == ActivationInputMode.Manual
                        ? GetSelectedProcess()
                        : GetSelectedProcessOverride(),
                    JobSelection = ReadJobSelectionFromUi(),
                    Username = Settings.DbConfig.Uid,
                    Password = Settings.DbConfig.Pwd
                };
            }).Task;
        }

        private Task<BatchActivationInput> ReadBatchActivationInputAsync()
        {
            return Dispatcher.InvokeAsync(() => new BatchActivationInput
            {
                FilePath = TxtBatchActCsv.Text.Trim(),
                IsDemandId = true,
                MarkAllAsBranch23 = false,
                DefaultBranch23Funds =
                    TxtActBranch23Funds?.Text ?? string.Empty,
                Environment = GetSelectedEnvironment(),
                Cus = TxtActCus.Text.Trim(),
                InputMode = SelectedActivationInputMode,
                Bucp = SelectedActivationInputMode.AllowsManualOverrides()
                    ? GetSelectedComboBoxContent(CmbActBucp, string.Empty)
                    : string.Empty,
                Cmdpmt = SelectedActivationInputMode.AllowsManualOverrides()
                    ? GetSelectedComboBoxContent(CmbActCmdpmt, string.Empty)
                    : string.Empty,
                RunDateOverride = SelectedActivationInputMode.AllowsManualOverrides()
                    ? (TxtActOverrideRunDate?.Text?.Trim() ?? string.Empty)
                    : string.Empty,
                AmountOverride = SelectedActivationInputMode.AllowsManualOverrides()
                    ? (TxtActOverrideAmount?.Text?.Trim() ?? string.Empty)
                    : string.Empty,
                ChannelCodeOverride = string.Empty,
                Process = SelectedActivationInputMode == ActivationInputMode.Manual
                    ? GetSelectedProcess()
                    : GetSelectedProcessOverride(),
                JobSelection = ReadJobSelectionFromUi(),
                Username = Settings.DbConfig.Uid,
                Password = Settings.DbConfig.Pwd
            }).Task;
        }

        private ActivationJobSelection ReadJobSelectionFromUi()
        {
            return new ActivationJobSelection
            {
                RunAddPrct = ChkJobAddPrct?.IsChecked != false,
                UseSqlPrctInsert = ChkJobSqlPrct?.IsChecked == true,
                RunLvpp06u = ChkJobLvpp06u?.IsChecked != false,
                RunLvpg22u = ChkJobLvpg22u?.IsChecked != false,
                RunLi1j04d0 = ChkJobLi1j04d0?.IsChecked != false,
                RunLi1j04d2 = ChkJobLi1j04d2?.IsChecked != false,
                RunLvdqFg03 = ChkJobLvdqFg03?.IsChecked != false,
                RunBranch23SqlVni = ChkJobSqlVni?.IsChecked != false,
                RunLvdqFg01 = ChkJobLvdqFg01?.IsChecked != false,
                RunLvd1Pe01 = ChkJobLvd1Pe01?.IsChecked == true
            };
        }

        private void ApplyJobSelectionToUi(ActivationJobSelection selection)
        {
            if (ChkJobAddPrct != null) ChkJobAddPrct.IsChecked = selection.RunAddPrct;
            if (ChkJobSqlPrct != null) ChkJobSqlPrct.IsChecked = selection.UseSqlPrctInsert;
            if (ChkJobLvpp06u != null) ChkJobLvpp06u.IsChecked = selection.RunLvpp06u;
            if (ChkJobLvpg22u != null) ChkJobLvpg22u.IsChecked = selection.RunLvpg22u;
            if (ChkJobLi1j04d0 != null) ChkJobLi1j04d0.IsChecked = selection.RunLi1j04d0;
            if (ChkJobLi1j04d2 != null) ChkJobLi1j04d2.IsChecked = selection.RunLi1j04d2;
            if (ChkJobLvdqFg03 != null) ChkJobLvdqFg03.IsChecked = selection.RunLvdqFg03;
            if (ChkJobSqlVni != null) ChkJobSqlVni.IsChecked = selection.RunBranch23SqlVni;
            if (ChkJobLvdqFg01 != null) ChkJobLvdqFg01.IsChecked = selection.RunLvdqFg01;
            if (ChkJobLvd1Pe01 != null) ChkJobLvd1Pe01.IsChecked = selection.RunLvd1Pe01;
        }

        private string GetSelectedEnvironment()
        {
            if (CmbActEnv?.SelectedItem is ComboBoxItem item)
            {
                return NormalizeShortEnvironment(item.Tag?.ToString());
            }

            return "Q";
        }

        private string GetSelectedEnvironmentSuffix() =>
            GetSelectedEnvironment() + "000";

        private string GetSelectedProcessOverride()
        {
            if (CmbActChannel?.SelectedItem is ComboBoxItem item)
            {
                string? value = item.Tag?.ToString();
                return string.IsNullOrWhiteSpace(value)
                    ? string.Empty
                    : value.Trim().ToUpperInvariant();
            }

            return string.Empty;
        }

        private string GetSelectedProcess()
        {
            string overrideValue = GetSelectedProcessOverride();
            return string.IsNullOrWhiteSpace(overrideValue)
                ? "C01"
                : overrideValue;
        }

        private static string GetSelectedComboBoxContent(
            ComboBox comboBox,
            string defaultValue)
        {
            if (comboBox.SelectedItem is ComboBoxItem item)
            {
                string? value = item.Content?.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            if (comboBox.IsEditable && !string.IsNullOrWhiteSpace(comboBox.Text))
            {
                return comboBox.Text.Trim();
            }

            return defaultValue;
        }

        private static void ValidateCredentials(
            string username,
            string password)
        {
            if (string.IsNullOrWhiteSpace(username) ||
                string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException(
                    "Credentials are not configured. Please log in again.");
            }
        }

        private static void ValidateSingleInput(string rawInput)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                throw new InvalidOperationException(
                    "Please enter a contract number or Demand ID.");
            }
        }

        private static IBranch23FundSource? BuildBranch23FundSource(
            bool isBranch23,
            string? rawFunds)
        {
            if (!isBranch23)
            {
                return null;
            }

            IReadOnlyList<string> funds =
                ConfiguredBranch23FundSource.Parse(rawFunds);

            return new ConfiguredBranch23FundSource(funds);
        }

        private static void CompleteTrace(
            ContractActivationTrace trace,
            Stopwatch stopwatch,
            string finalStatus)
        {
            if (stopwatch.IsRunning)
            {
                stopwatch.Stop();
            }

            trace.EndTime = DateTime.Now;
            trace.TotalDurationMs = stopwatch.ElapsedMilliseconds;
            trace.FinalStatus = finalStatus;
        }

        private static string NormalizePremium(string? value)
        {
            string normalized = (value ?? "0")
                .Replace(",", ".")
                .Trim();

            if (!decimal.TryParse(
                    normalized,
                    NumberStyles.Any,
                    CultureInfo.InvariantCulture,
                    out decimal amount))
            {
                return "0.00";
            }

            return amount.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static string NormalizePremiumDisplay(string? value)
        {
            return NormalizePremium(value) + " €";
        }

        private static string NormalizeShortEnvironment(string? environment)
        {
            string value = (environment ?? string.Empty)
                .Trim()
                .ToUpperInvariant();

            if (value.StartsWith("D", StringComparison.Ordinal))
            {
                return "D";
            }

            if (value.StartsWith("Q", StringComparison.Ordinal))
            {
                return "Q";
            }

            return "Q";
        }

        private static bool IsMissingValue(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ||
                   string.Equals(
                       value.Trim(),
                       "N/A",
                       StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(
                       value.Trim(),
                       "Not found",
                       StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(
                       value.Trim(),
                       "Not resolved",
                       StringComparison.OrdinalIgnoreCase);
        }

        private static string Display(string? value)
        {
            return IsMissingValue(value) ? "-" : value!.Trim();
        }

        private static string SanitizeFileNamePart(string value)
        {
            string result = value;

            foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
            {
                result = result.Replace(invalidCharacter, '_');
            }

            return string.IsNullOrWhiteSpace(result) ? "Unknown" : result;
        }

        private static Task SetStatusAsync(
            MainWindow mainWindow,
            string message)
        {
            return Application.Current.Dispatcher.InvokeAsync(() =>
            {
                mainWindow.TxtStatus.Text = message;
            }).Task;
        }

        private static void SetStatusWithoutAwait(
            MainWindow mainWindow,
            string message)
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                mainWindow.TxtStatus.Text = message;
            });
        }

        private void SetSingleActivationButtons(bool running) => SetAllActivationButtons(running);

        private void SetBatchActivationButtons(bool running) => SetAllActivationButtons(running);

        private void SetAllActivationButtons(bool running)
        {
            _isOperationRunning = running;
            bool idle = !running;

            if (BtnCancelSingleAct != null) BtnCancelSingleAct.IsEnabled = running;
            if (BtnRunSingleAct != null) BtnRunSingleAct.IsEnabled = idle;
            if (BtnSkipPrimeSingleAct != null) BtnSkipPrimeSingleAct.IsEnabled = idle;
            if (BtnPreviewBatchAct != null) BtnPreviewBatchAct.IsEnabled = idle;
            if (BtnBrowseActCsv != null) BtnBrowseActCsv.IsEnabled = idle;
            if (BtnRunBatchAct != null) BtnRunBatchAct.IsEnabled = idle;
            if (BtnSkipPrimeBatchAct != null) BtnSkipPrimeBatchAct.IsEnabled = idle;
            if (CmbActEnv != null) CmbActEnv.IsEnabled = idle;
            if (CmbActivationInputMode != null) CmbActivationInputMode.IsEnabled = idle;
            if (BtnSwitchToOtherBrokerEnv != null) BtnSwitchToOtherBrokerEnv.IsEnabled = idle;

            foreach (ActivationHistoryItem row in ActivationHistory)
            {
                row.IsUiIdle = idle;
            }

            foreach (BrokerQueueItemViewModel qItem in BrokerQueueItems)
            {
                qItem.IsUiIdle = idle;
            }

            UpdateBrokerQueueActionButtonsState();
        }

        private sealed class SingleActivationInput
        {
            public string RawInput { get; init; } = string.Empty;
            public bool IsDemandId { get; init; }
            public bool ForceBranch23 { get; init; }
            public string Branch23Funds { get; init; } = string.Empty;
            public ActivationInputMode InputMode { get; init; } = ActivationInputMode.SqlAutocomplete;
            public string ChannelCodeOverride { get; init; } = string.Empty;
            public string Environment { get; init; } = "Q";
            public string Cus { get; init; } = "MDEEM";
            public string Bucp { get; init; } = string.Empty;
            public string Cmdpmt { get; init; } = string.Empty;
            public string RunDateOverride { get; init; } = string.Empty;
            public string AmountOverride { get; init; } = string.Empty;
            public string Process { get; init; } = "C01";
            public ActivationJobSelection JobSelection { get; init; } = ActivationJobSelection.FullChain();
            public string Username { get; init; } = string.Empty;
            public string Password { get; init; } = string.Empty;
        }

        private sealed class BatchActivationInput
        {
            public string FilePath { get; init; } = string.Empty;
            public bool IsDemandId { get; init; }
            public bool MarkAllAsBranch23 { get; init; }
            public string DefaultBranch23Funds { get; init; } = string.Empty;
            public ActivationInputMode InputMode { get; init; } = ActivationInputMode.SqlAutocomplete;
            public string ChannelCodeOverride { get; init; } = string.Empty;
            public string Environment { get; init; } = "Q";
            public string Cus { get; init; } = "MDEEM";
            public string Bucp { get; init; } = string.Empty;
            public string Cmdpmt { get; init; } = string.Empty;
            public string RunDateOverride { get; init; } = string.Empty;
            public string AmountOverride { get; init; } = string.Empty;
            public string Process { get; init; } = "C01";
            public ActivationJobSelection JobSelection { get; init; } = ActivationJobSelection.FullChain();
            public string Username { get; init; } = string.Empty;
            public string Password { get; init; } = string.Empty;
        }
    }
}
