using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Services;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace AutoActivator.Gui.Views
{
    public partial class ActivationView : UserControl
    {
        private readonly ActivationDataService _activationDataService;
        private readonly IActivationRoutingService _activationRoutingService;
        private readonly OperationProgressController _progressController;
        private readonly ICollectionView? _historyCollectionView;

        private bool _isViewInitialized;
        private bool _isCustomBatchFileSelected;
        private bool _isOperationRunning;
        private bool _isQueueEventSubscribed;
        private string _activeQuickFilterTag = "ALL";
        private string _otherEnvPendingTarget = string.Empty;

        private CancellationTokenSource? _singlePreAnalysisCts;
        private CancellationTokenSource? _brokerCopyFeedbackCts;

        private BatchPreAnalysisSummary? _cachedBatchPreAnalysis;
        private string _cachedBatchFingerprint = string.Empty;

        public ObservableCollection<ActivationHistoryItem> ActivationHistory { get; } = new();

        public ObservableCollection<BrokerQueueItemViewModel> BrokerQueueItems { get; } = new();

        private int _batchPlannedCount;
        private int _batchProcessedCount;

        public ActivationView()
        {
            InitializeComponent();

            _activationDataService = new ActivationDataService();
            _activationRoutingService = new ActivationRoutingService();
            _progressController = new OperationProgressController(
                Dispatcher,
                ProgressBatchActivation,
                TxtBatchCurrentContract,
                TxtBatchProcessedCount,
                TxtBatchPlannedCount,
                TxtBatchElapsedTime,
                TxtBatchProgressPercentage);

            _historyCollectionView = CollectionViewSource.GetDefaultView(ActivationHistory);
            if (_historyCollectionView != null)
            {
                _historyCollectionView.Filter = FilterHistoryPredicate;
            }

            GridActivationHistory.ItemsSource = _historyCollectionView ?? (System.Collections.IEnumerable)ActivationHistory;
            ItemsBrokerQueue.ItemsSource = BrokerQueueItems;

            _isViewInitialized = true;

            ApplyActivationInputModeState();
            UpdateBatchActCsvPath();
            UpdateSingleActivationControls();
            UpdateHistoryCountersAndPills();
            _progressController.Reset("Prêt");
        }

        private async void ActivationView_Loaded(object sender, RoutedEventArgs e)
        {
            if (!_isQueueEventSubscribed)
            {
                _activationDataService.BrokerQueueService.QueueChanged += OnBrokerQueueServiceChanged;
                _isQueueEventSubscribed = true;
            }

            await RefreshBrokerQueueAsync();
        }

        private void ActivationView_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_isQueueEventSubscribed)
            {
                _activationDataService.BrokerQueueService.QueueChanged -= OnBrokerQueueServiceChanged;
                _isQueueEventSubscribed = false;
            }

            CancelSinglePreAnalysisDebounce();
        }

        private void OnBrokerQueueServiceChanged(string affectedEnvironment)
        {
            _ = affectedEnvironment;
            Dispatcher.InvokeAsync(async () => await RefreshBrokerQueueAsync(), DispatcherPriority.Background);
        }

        public void RefreshBrokerQueueForCurrentEnvironment()
        {
            if (!_isViewInitialized)
            {
                return;
            }

            Dispatcher.InvokeAsync(async () => await RefreshBrokerQueueAsync(), DispatcherPriority.Background);
        }

        /// <summary>
        /// Pre-fills the Single Contract Activation input from an external module (such as ExtractionView).
        /// </summary>
        public void LoadContractFromExternal(string contractOrDemand, bool isDemandId, string env)
        {
            _ = isDemandId;
            string normalizedEnv = NormalizeShortEnvironment(env);
            if (CmbActEnv != null)
            {
                foreach (object entry in CmbActEnv.Items)
                {
                    if (entry is ComboBoxItem item &&
                        string.Equals(item.Tag?.ToString(), normalizedEnv, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbActEnv.SelectedItem = item;
                        break;
                    }
                }
            }

            if (TxtActContract != null)
            {
                TxtActContract.Text = (contractOrDemand ?? string.Empty).Trim();
            }
        }

        /// <summary>
        /// Passerelle sécurisée depuis l'onglet Extraction :
        /// 1. Bascule sur le même environnement (D000 ou Q000) en mode Auto-complétion SQL ;
        /// 2. Synchronise tout contrat BROKER PRÉ-D0 dans BrokerPendingQueueService pour reprise à partir de LI1J04D0
        ///    (SÉCURITÉ ANTI-DOUBLON DE PRIME : ces contrats n'entrent JAMAIS dans le fichier de Passe 1 pour ne pas relancer ADDPRCT) ;
        /// 3. Génère et pré-charge un fichier CSV de lot Passe 1 contenant exclusivement les contrats PRÊT (ELIA SEUL).
        /// </summary>
        public async Task LoadExtractedNonActiveBatchAsync(
            IReadOnlyList<ExtractionItem>? eliaOnlyItems,
            IReadOnlyList<ExtractionItem>? brokerPreD0Items,
            string env)
        {
            eliaOnlyItems ??= Array.Empty<ExtractionItem>();
            brokerPreD0Items ??= Array.Empty<ExtractionItem>();

            string shortEnv = NormalizeShortEnvironment(env);
            string fullEnv = shortEnv + "000";
            string cus = "MDEEM";

            await RunOnUiAsync(() =>
            {
                if (CmbActEnv != null)
                {
                    foreach (object entry in CmbActEnv.Items)
                    {
                        if (entry is ComboBoxItem item &&
                            string.Equals(item.Tag?.ToString(), shortEnv, StringComparison.OrdinalIgnoreCase))
                        {
                            CmbActEnv.SelectedItem = item;
                            break;
                        }
                    }
                }

                if (CmbActivationInputMode != null && CmbActivationInputMode.SelectedIndex != 0)
                {
                    CmbActivationInputMode.SelectedIndex = 0;
                }

                string rawCus = TxtActCus?.Text?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(rawCus))
                {
                    cus = rawCus;
                }
            });

            var tracesToUpsert = new List<ContractActivationTrace>();
            string? batchCsvPath = null;

            // 1. Synchronisation sécurisée des contrats BROKER PRÉ-D0 dans la file de reprise D0 (jamais en Passe 1 !)
            if (brokerPreD0Items.Count > 0)
            {
                IReadOnlyList<PendingBrokerActivationItem> existingQueue =
                    await _activationDataService.BrokerQueueService
                        .GetItemsByEnvironmentAsync(fullEnv)
                        .ConfigureAwait(false);

                foreach (ExtractionItem brokerItem in brokerPreD0Items)
                {
                    string cleanNoCnt = IsMissingValue(brokerItem.JclContract) || brokerItem.JclContract == "-"
                        ? string.Empty
                        : brokerItem.JclContract.Trim();
                    string cleanContract372 = brokerItem.HasCopyableContract
                        ? brokerItem.ContractId.Trim()
                        : string.Empty;
                    string cleanDemand = IsMissingValue(brokerItem.Hdmd) || brokerItem.Hdmd == "-"
                        ? string.Empty
                        : brokerItem.Hdmd.Trim();

                    bool alreadyQueued = existingQueue.Any(q =>
                        (!string.IsNullOrEmpty(cleanNoCnt) &&
                         string.Equals(q.ContractNoCnt9, cleanNoCnt, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(cleanDemand) &&
                         string.Equals(q.DemandId, cleanDemand, StringComparison.OrdinalIgnoreCase)));

                    if (!alreadyQueued && (!string.IsNullOrEmpty(cleanNoCnt) || !string.IsNullOrEmpty(cleanDemand) || !string.IsNullOrEmpty(cleanContract372)))
                    {
                        string normalizedRunDate = NormalizeRunDateToYyyyMmDd(brokerItem.RunDate);
                        string evidence = string.IsNullOrWhiteSpace(brokerItem.PreD0Evidence)
                            ? "Tables prime LISA pré-D0"
                            : brokerItem.PreD0Evidence;

                        var pendingItem = new PendingBrokerActivationItem
                        {
                            Environment = fullEnv,
                            RowNum = brokerItem.RowSortOrder is > 0 and < 999999 ? brokerItem.RowSortOrder : 0,
                            RawInput = !string.IsNullOrEmpty(cleanContract372) ? cleanContract372 : cleanDemand,
                            IsDemandId = string.IsNullOrEmpty(cleanContract372) && !string.IsNullOrEmpty(cleanDemand),
                            DemandId = cleanDemand,
                            ContractFormatted372 = cleanContract372,
                            ContractNoCnt9 = cleanNoCnt,
                            UconId = IsMissingValue(brokerItem.Ucon) ? string.Empty : brokerItem.Ucon.Trim(),
                            ProductCode = brokerItem.ProductCode == "-" ? string.Empty : brokerItem.ProductCode,
                            ProcessCode = brokerItem.ProcessCode == "-" ? string.Empty : brokerItem.ProcessCode,
                            ChannelCode = brokerItem.ChannelCode == "-" ? string.Empty : brokerItem.ChannelCode,
                            BusinessChannel = brokerItem.BusinessChannel == "-" ? "BROKER_NEW_GEN" : brokerItem.BusinessChannel,
                            Bucp = brokerItem.Bucp == "-" ? string.Empty : brokerItem.Bucp,
                            Cmdpmt = brokerItem.Cmdpmt == "-" ? string.Empty : brokerItem.Cmdpmt,
                            RoutingRule = brokerItem.RoutingRule == "-" ? string.Empty : brokerItem.RoutingRule,
                            ProductCategory = brokerItem.ProductCategory,
                            ResolvedFunds = brokerItem.ResolvedFunds != null
                                ? new List<string>(brokerItem.ResolvedFunds)
                                : new List<string>(),
                            FundFeatureCount = brokerItem.ResolvedFunds?.Count ?? 0,
                            RunDate = normalizedRunDate,
                            RunDateSource = brokerItem.RunDateSource == "-" ? "ELIA Extraction" : brokerItem.RunDateSource,
                            RawPremium = brokerItem.Premium,
                            NetPremium = brokerItem.Premium,
                            Cus = cus,
                            RequestedLvd1Pe01 = false,
                            QueueState = PendingBrokerQueueState.WaitingBrokerWeb,
                            LastStatus = "WAITING_BROKER_WEB",
                            PreD0StepsSummary = $"Détecté via Extraction ({evidence}) — Prime déjà en LISA (ne pas relancer ADDPRCT)",
                            LastDiagnosticMessage = "Activer manuellement sur la page Web externe puis cliquer sur « Relancer » (reprise directe LI1J04D0)."
                        };

                        await _activationDataService.BrokerQueueService
                            .UpsertItemAsync(pendingItem)
                            .ConfigureAwait(false);
                    }

                    tracesToUpsert.Add(new ContractActivationTrace
                    {
                        RowNum = brokerItem.RowSortOrder is > 0 and < 999999 ? brokerItem.RowSortOrder : 0,
                        Environment = fullEnv,
                        RawInput = !string.IsNullOrEmpty(cleanContract372) ? cleanContract372 : cleanDemand,
                        IsDemandId = string.IsNullOrEmpty(cleanContract372) && !string.IsNullOrEmpty(cleanDemand),
                        DemandId = cleanDemand,
                        ResolvedContract = cleanContract372,
                        JclContract = cleanNoCnt,
                        EliaUconId = brokerItem.Ucon,
                        ProductCode = brokerItem.ProductCode == "-" ? string.Empty : brokerItem.ProductCode,
                        ProcessCode = brokerItem.ProcessCode == "-" ? string.Empty : brokerItem.ProcessCode,
                        Channel = brokerItem.ProcessCode == "-" ? string.Empty : brokerItem.ProcessCode,
                        EliaChannelCode = brokerItem.ChannelCode == "-" ? string.Empty : brokerItem.ChannelCode,
                        BusinessChannel = brokerItem.BusinessChannel == "-" ? "BROKER_NEW_GEN" : brokerItem.BusinessChannel,
                        DistributionChannel = DistributionChannel.Broker,
                        ProductCategory = brokerItem.ProductCategory,
                        Bucp = brokerItem.Bucp == "-" ? string.Empty : brokerItem.Bucp,
                        Cmdpmt = brokerItem.Cmdpmt == "-" ? string.Empty : brokerItem.Cmdpmt,
                        RoutingRule = brokerItem.RoutingRule == "-" ? string.Empty : brokerItem.RoutingRule,
                        RawPremium = brokerItem.Premium,
                        RunDate = brokerItem.RunDate == "-" ? string.Empty : brokerItem.RunDate,
                        Branch23Funds = brokerItem.ResolvedFunds != null
                            ? new List<string>(brokerItem.ResolvedFunds)
                            : new List<string>(),
                        FundFeatureCount = brokerItem.ResolvedFunds?.Count ?? 0,
                        ExecutionPhase = ActivationExecutionPhase.StandardOrMixedPass,
                        LifecycleState = ContractExecutionLifecycleState.WaitingBrokerManualWeb,
                        IsPausedBeforeD0 = true,
                        PausedAt = DateTime.Now,
                        FinalStatus = "WAITING_BROKER_WEB",
                        LastExecutedJcl = brokerItem.ProductCategory.IsC05() ? "0 JCL (C05)" : "LVPG22U",
                        NextPlannedJcl = "LI1J04D0",
                        PlannedJclSummary = brokerItem.ProductCategory.RequiresFundsAndVniJobs()
                            ? "LI1J04D0 -> LI1J04D2 -> [SCNTT0=4] -> SQL:VNI -> LVDQFG03 -> LVDQFG01"
                            : "LI1J04D0 -> LI1J04D2 -> [SCNTT0=4]",
                        RecommendedAction = "Broker Pré-D0 détecté à l'extraction (prime déjà en LISA) — activer sur le Web puis cliquer sur « Relancer D0 »."
                    });
                }
            }

            // 2. Préparation du lot Passe 1 exclusivement pour les contrats PRÊT (ELIA SEUL)
            if (eliaOnlyItems.Count > 0)
            {
                Directory.CreateDirectory(Settings.InputDir);
                batchCsvPath = Path.Combine(
                    Settings.InputDir,
                    $"contrats_non_actifs_elia_{fullEnv}.csv");

                var csvBuilder = new StringBuilder();
                csvBuilder.AppendLine("Contract;TestId");

                for (int i = 0; i < eliaOnlyItems.Count; i++)
                {
                    ExtractionItem item = eliaOnlyItems[i];
                    string identifier = item.HasCopyableContract
                        ? item.ContractId.Trim()
                        : (!IsMissingValue(item.Hdmd) && item.Hdmd != "-" ? item.Hdmd.Trim() : item.ContractId.Trim());
                    string testLabel = !string.IsNullOrWhiteSpace(item.Test) && item.Test != "-"
                        ? item.Test.Trim()
                        : $"EXT_{item.RowDisplay}";

                    csvBuilder.AppendLine($"{EscapeCsv(identifier)};{EscapeCsv(testLabel)}");

                    int csvRowNumber = i + 2; // Ligne 1 = en-tête CSV -> données à partir de la ligne 2
                    string firstStep = ResolvePreviewFirstPlannedStep(item);
                    string plannedSummary = BuildPreviewPlannedSummary(item);

                    tracesToUpsert.Add(new ContractActivationTrace
                    {
                        RowNum = csvRowNumber,
                        Environment = fullEnv,
                        RawInput = identifier,
                        IsDemandId = !item.HasCopyableContract,
                        DemandId = item.Hdmd == "-" ? string.Empty : item.Hdmd,
                        ResolvedContract = item.HasCopyableContract ? item.ContractId : string.Empty,
                        JclContract = item.JclContract == "-" ? string.Empty : item.JclContract,
                        EliaUconId = item.Ucon,
                        ProductCode = item.ProductCode == "-" ? string.Empty : item.ProductCode,
                        ProcessCode = item.ProcessCode == "-" ? string.Empty : item.ProcessCode,
                        Channel = item.ProcessCode == "-" ? string.Empty : item.ProcessCode,
                        EliaChannelCode = item.ChannelCode == "-" ? string.Empty : item.ChannelCode,
                        BusinessChannel = item.BusinessChannel == "-" ? string.Empty : item.BusinessChannel,
                        DistributionChannel = item.DistributionChannel,
                        ProductCategory = item.ProductCategory,
                        Bucp = item.Bucp == "-" ? string.Empty : item.Bucp,
                        Cmdpmt = item.Cmdpmt == "-" ? string.Empty : item.Cmdpmt,
                        RoutingRule = item.RoutingRule == "-" ? string.Empty : item.RoutingRule,
                        RawPremium = item.Premium,
                        RunDate = item.RunDate == "-" ? string.Empty : item.RunDate,
                        Branch23Funds = item.ResolvedFunds != null
                            ? new List<string>(item.ResolvedFunds)
                            : new List<string>(),
                        FundFeatureCount = item.ResolvedFunds?.Count ?? 0,
                        ExecutionPhase = ActivationExecutionPhase.StandardOrMixedPass,
                        LifecycleState = ContractExecutionLifecycleState.Ready,
                        FinalStatus = "READY",
                        NextPlannedJcl = firstStep,
                        PlannedJclSummary = plannedSummary,
                        RecommendedAction = $"Prêt pour activation Passe 1 ({item.CategoryDisplay} · {item.ChannelBadgeText})"
                    });
                }

                await File.WriteAllTextAsync(batchCsvPath, csvBuilder.ToString(), new UTF8Encoding(true))
                    .ConfigureAwait(false);
            }

            string summaryMessage = eliaOnlyItems.Count > 0 && brokerPreD0Items.Count > 0
                ? $"Import Extraction ({fullEnv}) : {eliaOnlyItems.Count} contrat(s) ELIA seul prêts en Batch Passe 1 + {brokerPreD0Items.Count} Broker Pré-D0 synchronisé(s) en reprise D0 (sans relance ADDPRCT)."
                : eliaOnlyItems.Count > 0
                    ? $"Import Extraction ({fullEnv}) : {eliaOnlyItems.Count} contrat(s) ELIA seul chargés et prêts à lancer."
                    : $"Import Extraction ({fullEnv}) : {brokerPreD0Items.Count} contrat(s) Broker Pré-D0 synchronisé(s) dans la file de reprise D0 (prime déjà en LISA — ne pas relancer ADDPRCT).";

            await RunOnUiAsync(() =>
            {
                foreach (ContractActivationTrace trace in tracesToUpsert)
                {
                    UpsertTraceIntoHistory(trace);
                }

                if (brokerPreD0Items.Count > 0 && ExpanderBrokerQueue != null)
                {
                    ExpanderBrokerQueue.IsExpanded = true;
                }

                if (batchCsvPath != null)
                {
                    _cachedBatchPreAnalysis = null;
                    _cachedBatchFingerprint = string.Empty;
                    _isCustomBatchFileSelected = true;

                    if (TxtBatchActCsv != null)
                    {
                        TxtBatchActCsv.Text = batchCsvPath;
                    }
                    if (BtnDefaultQcAct != null)
                    {
                        BtnDefaultQcAct.Visibility = Visibility.Visible;
                    }

                    if (eliaOnlyItems.Count == 1 && brokerPreD0Items.Count == 0 && TxtActContract != null)
                    {
                        ExtractionItem single = eliaOnlyItems[0];
                        TxtActContract.Text = single.HasCopyableContract ? single.ContractId : single.Hdmd;
                    }
                    else if (TxtActContract != null && brokerPreD0Items.Count > 0)
                    {
                        TxtActContract.Text = string.Empty;
                    }
                }
                else if (TxtActContract != null && brokerPreD0Items.Count > 0)
                {
                    // Sécurité anti-doublon : ne jamais pré-remplir la saisie Passe 1 avec un contrat Broker Pré-D0
                    TxtActContract.Text = string.Empty;
                }

                _progressController.Reset(summaryMessage);

                if (Window.GetWindow(this) is MainWindow mw)
                {
                    mw.TxtStatus.Text = summaryMessage;
                    mw.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                }
            }).ConfigureAwait(false);

            await Dispatcher.InvokeAsync(async () => await RefreshBrokerQueueAsync()).Task.Unwrap().ConfigureAwait(false);
        }

        private Task RunOnUiAsync(Action uiAction)
        {
            if (Dispatcher.CheckAccess())
            {
                uiAction();
                return Task.CompletedTask;
            }

            return Dispatcher.InvokeAsync(uiAction, DispatcherPriority.Normal).Task;
        }

        private static string NormalizeRunDateToYyyyMmDd(string? rawRunDate)
        {
            if (string.IsNullOrWhiteSpace(rawRunDate) || rawRunDate == "-")
            {
                return DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            }

            string trimmed = rawRunDate.Trim();
            if (trimmed.Length == 8 && trimmed.All(char.IsDigit))
            {
                return trimmed;
            }

            if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed) ||
                DateTime.TryParse(trimmed, CultureInfo.GetCultureInfo("fr-BE"), DateTimeStyles.None, out parsed))
            {
                return parsed.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            }

            string digits = new string(trimmed.Where(char.IsDigit).ToArray());
            return digits.Length == 8
                ? digits
                : DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        private static string ResolvePreviewFirstPlannedStep(ExtractionItem item)
        {
            if (item.ProductCategory.IsC05() || ContractProfileClassifier.IsC05Process(item.ProcessCode))
            {
                return item.DistributionChannel == DistributionChannel.Broker
                    ? "Pause Web avant D0 (C05)"
                    : "LI1J04D0";
            }

            return "ADDPRCT";
        }

        private static string BuildPreviewPlannedSummary(ExtractionItem item)
        {
            bool isC05 = item.ProductCategory.IsC05() || ContractProfileClassifier.IsC05Process(item.ProcessCode);
            bool withFunds = item.ProductCategory.RequiresFundsAndVniJobs() || item.IsBranch23;
            bool isBroker = item.DistributionChannel == DistributionChannel.Broker;

            if (isC05)
            {
                if (isBroker)
                {
                    return "0 JCL pré-D0 -> [Pause Web] -> LI1J04D0 -> LI1J04D2" +
                           (withFunds ? " -> SQL:VNI -> LVDQFG03 -> LVDQFG01" : string.Empty);
                }

                return "LI1J04D0 -> LI1J04D2" +
                       (withFunds ? " -> SQL:VNI -> LVDQFG03 -> LVDQFG01" : string.Empty);
            }

            if (isBroker)
            {
                return "ADDPRCT -> LVPP06U -> LVPG22U -> [Pause Web]";
            }

            return "ADDPRCT -> LVPP06U -> LVPG22U -> LI1J04D0 -> LI1J04D2" +
                   (withFunds ? " -> SQL:VNI -> LVDQFG03 -> LVDQFG01" : string.Empty);
        }

        // =============================================================
        // AIDE
        // =============================================================

        private void BtnHelp_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                mainWindow.OpenHelpTargetingTab(0);
            }
        }

        // =============================================================
        // GRILLE DATAGRID TEMPS RÉEL, PASTILLES FILTRES & UPSERT SANS DOUBLON
        // =============================================================

        private void QuickFilterPill_Checked(object sender, RoutedEventArgs e)
        {
            if (!_isViewInitialized || sender is not RadioButton rb)
            {
                return;
            }

            _activeQuickFilterTag = rb.Tag?.ToString() ?? "ALL";
            RefreshHistoryFilterViewSafe();
        }

        private void FilterActHistory_Changed(object sender, EventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            RefreshHistoryFilterViewSafe();
        }

        private void RefreshHistoryFilterViewSafe()
        {
            try
            {
                if (_historyCollectionView is IEditableCollectionView editable &&
                    (editable.IsAddingNew || editable.IsEditingItem))
                {
                    return;
                }

                _historyCollectionView?.Refresh();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ActivationView] CollectionView refresh note: {ex.Message}");
            }
        }

        private bool FilterHistoryPredicate(object obj)
        {
            if (obj is not ActivationHistoryItem item)
            {
                return false;
            }

            bool matchesPill = _activeQuickFilterTag switch
            {
                "ACTIVE_OR_READY" => item.MatchesActiveOrReadyFilter,
                "BROKER_WEB" => item.MatchesBrokerWebFilter,
                "COMPLETED_ACTIVE" => item.MatchesCompletedActiveFilter,
                "ERRORS" => item.MatchesErrorFilter,
                _ => true
            };

            if (!matchesPill)
            {
                return false;
            }

            string query = TxtFilterActHistory?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            return (item.RowDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.InputId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.DemandId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.UconId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ContractId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.JclContract?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.LisaId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ChannelBadgeText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.CategoryDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ProductCode?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ProcessCode?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.StatusBadgeText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.JclProgressDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.DiagnosticSummary?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        /// <summary>
        /// Upsert UI temps réel sans doublon :
        /// - Si la ligne existe déjà (ex: Pré-analyse Lot -> Lancer Batch, ou Passe 1 -> Relancer Broker Passe 2),
        ///   met à jour ses propriétés sur place via INotifyPropertyChanged sans dupliquer la ligne.
        /// - Si absente (ex: contrat Broker persisté sur disque relancé après redémarrage), l'insère automatiquement.
        /// </summary>
        private void UpsertTraceIntoHistory(ContractActivationTrace? trace)
        {
            if (trace == null)
            {
                return;
            }

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => UpsertTraceIntoHistory(trace), DispatcherPriority.Normal);
                return;
            }

            ActivationHistoryItem incoming = CreateHistoryItem(trace, isUiIdle: !_isOperationRunning);
            ActivationHistoryItem? existing = FindMatchingHistoryItemForUpsert(trace, incoming);

            if (existing != null)
            {
                string previousVisualStatus = existing.StatusVisualKind;
                existing.ApplyFrom(incoming);
                existing.IsUiIdle = !_isOperationRunning;

                UpdateHistoryCountersAndPills();
                if (previousVisualStatus != existing.StatusVisualKind || _activeQuickFilterTag != "ALL")
                {
                    RefreshHistoryFilterViewSafe();
                }

                if (GridActivationHistory != null && existing.IsFailed)
                {
                    GridActivationHistory.SelectedItem = existing;
                }
                return;
            }

            int insertIndex = 0;
            while (insertIndex < ActivationHistory.Count)
            {
                if (ActivationHistory[insertIndex].RowSortOrder > incoming.RowSortOrder)
                {
                    break;
                }
                insertIndex++;
            }

            ActivationHistory.Insert(insertIndex, incoming);
            UpdateHistoryCountersAndPills();

            if (GridActivationHistory != null && (incoming.IsFailed || GridActivationHistory.SelectedItem == null))
            {
                GridActivationHistory.SelectedItem = incoming;
            }
        }

        private ActivationHistoryItem? FindMatchingHistoryItemForUpsert(
            ContractActivationTrace trace,
            ActivationHistoryItem incoming)
        {
            // 1. En Passe 2 (BrokerResumeFromD0) : recherche par (Environnement, Clé contrat/demande) pour mettre à jour sur place
            if (trace.ExecutionPhase == ActivationExecutionPhase.BrokerResumeFromD0)
            {
                ActivationHistoryItem? pausedMatch = ActivationHistory.FirstOrDefault(row =>
                    string.Equals(row.Env, incoming.Env, StringComparison.OrdinalIgnoreCase) &&
                    IsSameHistoryLogicalTarget(row, incoming) &&
                    (row.IsPausedBroker || row.IsMissingInScnttAfterD2));

                if (pausedMatch != null)
                {
                    return pausedMatch;
                }

                return ActivationHistory.FirstOrDefault(row =>
                    string.Equals(row.Env, incoming.Env, StringComparison.OrdinalIgnoreCase) &&
                    IsSameHistoryLogicalTarget(row, incoming));
            }

            // 2. Ligne Batch numérotée (#1..#N) : correspondance exacte (Env + Numéro de ligne Excel)
            if (trace.RowNum > 0)
            {
                ActivationHistoryItem? byRowAndInput = ActivationHistory.FirstOrDefault(row =>
                    string.Equals(row.Env, incoming.Env, StringComparison.OrdinalIgnoreCase) &&
                    row.RowSortOrder == trace.RowNum &&
                    (string.Equals(row.InputId, incoming.InputId, StringComparison.OrdinalIgnoreCase) ||
                     IsSameHistoryLogicalTarget(row, incoming)));

                if (byRowAndInput != null)
                {
                    return byRowAndInput;
                }
            }

            // 3. Activation Unitaire : mise à jour sur place si le même contrat unitaire existe déjà dans l'environnement
            if (trace.RowNum <= 0)
            {
                return ActivationHistory.FirstOrDefault(row =>
                    row.RowSortOrder >= 999999 &&
                    string.Equals(row.Env, incoming.Env, StringComparison.OrdinalIgnoreCase) &&
                    (IsSameHistoryLogicalTarget(row, incoming) ||
                     string.Equals(row.InputId, incoming.InputId, StringComparison.OrdinalIgnoreCase)));
            }

            return null;
        }

        private static bool IsSameHistoryLogicalTarget(
            ActivationHistoryItem a,
            ActivationHistoryItem b)
        {
            if (!string.IsNullOrWhiteSpace(a.LogicalContractKey) &&
                !string.IsNullOrWhiteSpace(b.LogicalContractKey) &&
                string.Equals(a.LogicalContractKey, b.LogicalContractKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (a.HasCopyableContract && b.HasCopyableContract &&
                string.Equals(a.ContractId, b.ContractId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!IsMissingValue(a.DemandId) && a.DemandId != "-" &&
                !IsMissingValue(b.DemandId) && b.DemandId != "-" &&
                string.Equals(a.DemandId, b.DemandId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private void UpdateHistoryCountersAndPills()
        {
            int total = ActivationHistory.Count;
            int activeOrReady = 0;
            int brokerWeb = 0;
            int completedActive = 0;
            int errors = 0;

            foreach (ActivationHistoryItem item in ActivationHistory)
            {
                if (item.MatchesActiveOrReadyFilter) activeOrReady++;
                if (item.MatchesBrokerWebFilter) brokerWeb++;
                if (item.MatchesCompletedActiveFilter) completedActive++;
                if (item.MatchesErrorFilter) errors++;
            }

            if (TxtFilterAllCount != null)
            {
                TxtFilterAllCount.Text = $"Tous ({total})";
            }
            if (TxtFilterRunningCount != null)
            {
                TxtFilterRunningCount.Text = $"En cours / Prêts ({activeOrReady})";
            }
            if (TxtFilterBrokerCount != null)
            {
                TxtFilterBrokerCount.Text = $"À activer Web — Broker ({brokerWeb})";
            }
            if (TxtFilterCompletedCount != null)
            {
                TxtFilterCompletedCount.Text = $"Terminés / Actifs ({completedActive})";
            }
            if (TxtFilterErrorsCount != null)
            {
                TxtFilterErrorsCount.Text = $"En erreur ({errors})";
            }
        }

        private void BtnExportActHistoryCsv_Click(object sender, RoutedEventArgs e)
        {
            if (ActivationHistory.Count == 0)
            {
                MessageBox.Show(
                    "Aucune ligne n'est présente dans la grille d'activation pour l'export CSV.",
                    "Export CSV",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                Directory.CreateDirectory(Settings.OutputDir);
                string exportPath = Path.Combine(
                    Settings.OutputDir,
                    $"ActivationHistory_Export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

                var sb = new StringBuilder();
                sb.AppendLine(
                    "ExcelRow;Time;Env;DemandId;ContractId;JclId;LisaId;UconId;Branche;Product;Process;" +
                    "ChannelCode;BusinessChannel;BUCP;CMDPMT;Premium;FundsAndMovement;RunDate;Steps;Duration;" +
                    "Status;RoutingRule;Diagnostic;Canal;CategorieProduit;StatutDetaille;DernierJcl;ProchainJcl;ProgressionJcl");

                foreach (ActivationHistoryItem row in ActivationHistory)
                {
                    sb.AppendLine(string.Join(";",
                        EscapeCsv(row.RowNum),
                        EscapeCsv(row.Time),
                        EscapeCsv(row.Env),
                        EscapeCsv(row.DemandId),
                        EscapeCsv(row.ContractId),
                        EscapeCsv(row.JclContract),
                        EscapeCsv(row.LisaId),
                        EscapeCsv(row.UconId),
                        EscapeCsv(row.BranchDisplay),
                        EscapeCsv(row.ProductCode),
                        EscapeCsv(row.ProcessCode),
                        EscapeCsv(row.ChannelCode),
                        EscapeCsv(row.BusinessChannel),
                        EscapeCsv(row.Bucp),
                        EscapeCsv(row.Cmdpmt),
                        EscapeCsv(row.Premium),
                        EscapeCsv(row.FundsSummary),
                        EscapeCsv(row.RunDate),
                        EscapeCsv(row.StepsInfo),
                        EscapeCsv(row.Duration),
                        EscapeCsv(row.Status),
                        EscapeCsv(row.RoutingRule),
                        EscapeCsv(row.DiagnosticSummary),
                        EscapeCsv(row.ChannelBadgeText),
                        EscapeCsv(row.CategoryDisplay),
                        EscapeCsv(row.StatusBadgeText),
                        EscapeCsv(row.LastExecutedJcl),
                        EscapeCsv(row.NextPlannedJcl),
                        EscapeCsv(row.JclProgressDisplay)));
                }

                File.WriteAllText(exportPath, sb.ToString(), new UTF8Encoding(true));

                if (Window.GetWindow(this) is MainWindow mainWindow)
                {
                    mainWindow.LastGeneratedPath = exportPath;
                    mainWindow.TxtStatus.Text = $"Export CSV généré ({ActivationHistory.Count} lignes) : {Path.GetFileName(exportPath)}";
                    mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                }

                MessageBox.Show(
                    $"Historique d'activation exporté avec succès ({ActivationHistory.Count} ligne(s)) :\n\n{exportPath}",
                    "Export CSV terminé",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Échec de l'export CSV : {ex.Message}",
                    "Erreur Export CSV",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void BtnClearActHistory_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning)
            {
                return;
            }

            ActivationHistory.Clear();
            _cachedBatchPreAnalysis = null;
            _cachedBatchFingerprint = string.Empty;
            _batchPlannedCount = 0;
            _batchProcessedCount = 0;

            UpdateHistoryCountersAndPills();
            UpdateBatchProgressDisplay(0, 0, null, "READY");
        }

        private void GridActivationHistory_MouseDoubleClick(
            object sender,
            MouseButtonEventArgs e)
        {
            // Ignorer le double-clic sur un bouton intégré (Copier / Relancer D0)
            if (e.OriginalSource is DependencyObject dep && FindVisualAncestor<Button>(dep) != null)
            {
                return;
            }

            OpenSelectedHistoryReport();
        }

        private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T match)
                {
                    return match;
                }
                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void MenuActOpenReport_Click(object sender, RoutedEventArgs e)
        {
            OpenSelectedHistoryReport();
        }

        private void BtnRetrySelectedAct_Click(object sender, RoutedEventArgs e)
        {
            if (GridActivationHistory.SelectedItem is not ActivationHistoryItem && ActivationHistory.Count > 0)
            {
                GridActivationHistory.SelectedIndex = 0;
            }

            if (GridActivationHistory.SelectedItem is not ActivationHistoryItem item)
            {
                MessageBox.Show(
                    "Veuillez d'abord sélectionner une ligne dans la grille d'activation.",
                    "Charger Contrat",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            bool hasContract = item.HasCopyableContract;
            string target = hasContract ? item.ContractId : item.InputId;
            LoadContractFromExternal(target, !hasContract, item.Env);
        }

        private void OpenSelectedHistoryReport()
        {
            if (GridActivationHistory.SelectedItem is not ActivationHistoryItem selected ||
                selected.FullTrace == null)
            {
                return;
            }

            string fullDetails =
                _activationDataService.FormatSingleActivationReport(selected.FullTrace);

            var reportWindow = new DiagnosticReportWindow(
                title: $"Activation Diagnostic — {selected.ContractId} ({selected.CategoryDisplay})",
                subtitle: $"Ligne: {selected.RowDisplay} | Demande: {selected.DemandId} | Canal: {selected.ChannelBadgeText} | Catégorie: {selected.CategoryDisplay} | Produit: {selected.ProductCode} | Statut: {selected.StatusBadgeText}",
                status: selected.IsFailed ? "FAILED" : "SUCCESS",
                reportContent: fullDetails,
                contractReference: selected.ContractId)
            {
                Owner = Window.GetWindow(this)
            };
            reportWindow.ShowDialog();
        }

        private void BtnRowCopyContract_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ActivationHistoryItem row } && row.HasCopyableContract)
            {
                CopyTextSafely(row.ContractId, $"Contrat {row.ContractId} copié dans le presse-papiers.");
            }
        }

        private void MenuActCopyContract_Click(object sender, RoutedEventArgs e)
        {
            if (GridActivationHistory.SelectedItem is ActivationHistoryItem selected &&
                selected.HasCopyableContract)
            {
                CopyTextSafely(selected.ContractId, $"Contrat {selected.ContractId} copié dans le presse-papiers.");
            }
        }

        private void MenuActCopyDemand_Click(object sender, RoutedEventArgs e)
        {
            if (GridActivationHistory.SelectedItem is ActivationHistoryItem selected)
            {
                string valueToCopy = !IsMissingValue(selected.DemandId) && selected.DemandId != "-"
                    ? selected.DemandId
                    : selected.InputId;
                if (!IsMissingValue(valueToCopy))
                {
                    CopyTextSafely(valueToCopy, $"Identifiant {valueToCopy} copié dans le presse-papiers.");
                }
            }
        }

        private void MenuActSendToExtraction_Click(object sender, RoutedEventArgs e)
        {
            if (GridActivationHistory.SelectedItem is not ActivationHistoryItem selected)
            {
                return;
            }

            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                bool useContract = selected.HasCopyableContract;
                string target = useContract ? selected.ContractId : selected.InputId;
                mainWindow.NavigateToExtractionWithContract(target, !useContract, selected.Env);
            }
        }

        private void CopyTextSafely(string text, string statusMessage)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            try
            {
                Clipboard.SetText(text);
                if (Window.GetWindow(this) is MainWindow mainWindow)
                {
                    mainWindow.TxtStatus.Text = statusMessage;
                    mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ActivationView] Clipboard warning: {ex.Message}");
            }
        }

        // =============================================================
        // PANNEAU DÉDIÉ : FILE D'ATTENTE DE REPRISE BROKER (PAUSE AVANT D0)
        // =============================================================

        private async Task RefreshBrokerQueueAsync()
        {
            if (!_isViewInitialized)
            {
                return;
            }

            try
            {
                string activeEnv = GetSelectedEnvironmentSuffix();
                string otherEnv = string.Equals(activeEnv, "Q000", StringComparison.OrdinalIgnoreCase)
                    ? "D000"
                    : "Q000";

                IReadOnlyList<PendingBrokerActivationItem> allPending =
                    await _activationDataService.BrokerQueueService
                        .GetAllItemsAsync()
                        .ConfigureAwait(true);

                List<PendingBrokerActivationItem> currentItems = allPending
                    .Where(x => string.Equals(x.Environment, activeEnv, StringComparison.OrdinalIgnoreCase) &&
                                x.QueueState != PendingBrokerQueueState.Completed)
                    .OrderBy(x => x.PausedAt)
                    .ThenBy(x => x.RowNum)
                    .ToList();

                int otherEnvCount = allPending.Count(x =>
                    string.Equals(x.Environment, otherEnv, StringComparison.OrdinalIgnoreCase) &&
                    x.QueueState != PendingBrokerQueueState.Completed);

                ApplyBrokerQueueSnapshotToUi(currentItems, activeEnv, otherEnv, otherEnvCount);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ActivationView] RefreshBrokerQueueAsync warning: {ex.Message}");
            }
        }

        private void ApplyBrokerQueueSnapshotToUi(
            IReadOnlyList<PendingBrokerActivationItem> currentEnvItems,
            string activeEnv,
            string otherEnv,
            int otherEnvCount)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => ApplyBrokerQueueSnapshotToUi(currentEnvItems, activeEnv, otherEnv, otherEnvCount));
                return;
            }

            // Conserver le choix manuel des cases déjà affichées sur cet environnement
            var previousSelectionByKey = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (BrokerQueueItemViewModel existingVm in BrokerQueueItems)
            {
                if (string.Equals(existingVm.Environment, activeEnv, StringComparison.OrdinalIgnoreCase))
                {
                    previousSelectionByKey[existingVm.QueueKey] = existingVm.IsSelected;
                }
            }

            BrokerQueueItems.Clear();
            foreach (PendingBrokerActivationItem item in currentEnvItems)
            {
                bool? explicitChoice = previousSelectionByKey.TryGetValue(item.QueueKey, out bool prev)
                    ? prev
                    : null;

                var vm = new BrokerQueueItemViewModel(
                    item,
                    explicitSelection: explicitChoice,
                    onSelectionChanged: UpdateBrokerQueueActionButtonsState)
                {
                    IsUiIdle = !_isOperationRunning
                };
                BrokerQueueItems.Add(vm);
            }

            if (BrokerQueueItems.Count > 0)
            {
                BorderBrokerQueuePanel.Visibility = Visibility.Visible;
                BorderOtherEnvBrokerBanner.Visibility = Visibility.Collapsed;

                if (otherEnvCount > 0)
                {
                    _otherEnvPendingTarget = otherEnv;
                    TxtBrokerOtherEnvInlineNote.Text =
                        $"· Info : {otherEnvCount} contrat(s) également en attente sur {otherEnv}";
                    TxtBrokerOtherEnvInlineNote.Visibility = Visibility.Visible;
                }
                else
                {
                    _otherEnvPendingTarget = string.Empty;
                    TxtBrokerOtherEnvInlineNote.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                BorderBrokerQueuePanel.Visibility = Visibility.Collapsed;
                if (otherEnvCount > 0)
                {
                    _otherEnvPendingTarget = otherEnv;
                    TxtOtherEnvBrokerBanner.Text =
                        $"File Broker : aucun contrat en attente sur {activeEnv}, mais {otherEnvCount} contrat(s) sont en attente d'activation Web sur {otherEnv}.";
                    BtnSwitchToOtherBrokerEnv.Content = $"Basculer sur {otherEnv}";
                    BorderOtherEnvBrokerBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    _otherEnvPendingTarget = string.Empty;
                    BorderOtherEnvBrokerBanner.Visibility = Visibility.Collapsed;
                }
            }

            UpdateBrokerQueueActionButtonsState();
        }

        private void UpdateBrokerQueueActionButtonsState()
        {
            int total = BrokerQueueItems.Count;
            int selected = BrokerQueueItems.Count(x => x.IsSelected);
            string activeEnv = GetSelectedEnvironmentSuffix();

            if (TxtBrokerQueueEnvSummary != null)
            {
                TxtBrokerQueueEnvSummary.Text =
                    $"{activeEnv} · {total} contrat(s) — {selected} coché(s)";
            }

            bool idle = !_isOperationRunning;
            if (BtnBrokerCopyLines != null) BtnBrokerCopyLines.IsEnabled = selected > 0;
            if (BtnBrokerCopySemicolon != null) BtnBrokerCopySemicolon.IsEnabled = selected > 0;
            if (BtnBrokerToggleSelectAll != null) BtnBrokerToggleSelectAll.IsEnabled = idle && total > 0;
            if (BtnBrokerRemoveSelected != null) BtnBrokerRemoveSelected.IsEnabled = idle && selected > 0;
            if (BtnBrokerResumeSelected != null)
            {
                BtnBrokerResumeSelected.IsEnabled = idle && selected > 0;
                BtnBrokerResumeSelected.Content = selected > 0
                    ? $"Relancer les contrats Broker cochés ({selected}) depuis D0"
                    : "Relancer les contrats Broker cochés (depuis D0)";
            }
        }

        private void BtnSwitchToOtherBrokerEnv_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning || string.IsNullOrWhiteSpace(_otherEnvPendingTarget) || CmbActEnv == null)
            {
                return;
            }

            string targetShort = NormalizeShortEnvironment(_otherEnvPendingTarget);
            foreach (object entry in CmbActEnv.Items)
            {
                if (entry is ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), targetShort, StringComparison.OrdinalIgnoreCase))
                {
                    CmbActEnv.SelectedItem = item;
                    break;
                }
            }
        }

        private void BtnBrokerToggleSelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning || BrokerQueueItems.Count == 0)
            {
                return;
            }

            // Si au moins un élément sûr (hors Async LISA) est décoché, cocher tous les éléments sûrs ; sinon tout décocher
            bool shouldSelectSafeItems = BrokerQueueItems.Any(x => !x.IsPendingAsyncLisa && !x.IsSelected);

            foreach (BrokerQueueItemViewModel vm in BrokerQueueItems)
            {
                vm.IsSelected = shouldSelectSafeItems && !vm.IsPendingAsyncLisa;
            }

            UpdateBrokerQueueActionButtonsState();
        }

        private void BtnBrokerCopyLines_Click(object sender, RoutedEventArgs e)
        {
            CopySelectedBrokerContracts(semicolonSeparated: false);
        }

        private void BtnBrokerCopySemicolon_Click(object sender, RoutedEventArgs e)
        {
            CopySelectedBrokerContracts(semicolonSeparated: true);
        }

        private void CopySelectedBrokerContracts(bool semicolonSeparated)
        {
            List<PendingBrokerActivationItem> selectedItems = BrokerQueueItems
                .Where(x => x.IsSelected)
                .Select(x => x.Item)
                .ToList();

            if (selectedItems.Count == 0)
            {
                return;
            }

            string formattedText = BrokerPendingQueueService.FormatContractListStatic(
                selectedItems,
                semicolonSeparated);

            if (string.IsNullOrWhiteSpace(formattedText))
            {
                return;
            }

            CopyTextSafely(
                formattedText,
                $"{selectedItems.Count} N° de contrat Broker ({GetSelectedEnvironmentSuffix()}) copié(s) dans le presse-papiers.");

            ShowFleetingBrokerCopyFeedback($"✓ Copié ({selectedItems.Count}) !");
        }

        private async void ShowFleetingBrokerCopyFeedback(string label)
        {
            _brokerCopyFeedbackCts?.Cancel();
            _brokerCopyFeedbackCts?.Dispose();
            _brokerCopyFeedbackCts = new CancellationTokenSource();
            CancellationToken ct = _brokerCopyFeedbackCts.Token;

            if (TxtBrokerCopyFeedback != null) TxtBrokerCopyFeedback.Text = label;
            if (BorderBrokerCopyFeedback != null) BorderBrokerCopyFeedback.Visibility = Visibility.Visible;

            try
            {
                await Task.Delay(2200, ct);
                if (!ct.IsCancellationRequested && BorderBrokerCopyFeedback != null)
                {
                    BorderBrokerCopyFeedback.Visibility = Visibility.Collapsed;
                }
            }
            catch (OperationCanceledException)
            {
                // Ignoré
            }
        }

        private async void BtnBrokerRemoveSingle_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning || sender is not Button { Tag: BrokerQueueItemViewModel vm })
            {
                return;
            }

            MessageBoxResult confirm = MessageBox.Show(
                $"Confirmez-vous le retrait manuel du contrat Broker {vm.ContractFormatted372} ({vm.Environment}) de la file d'attente ?\n\n" +
                "Attention : ne retirez un contrat que s'il ne doit plus être relancé à partir de D0.",
                "Retirer de la file Broker",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            await _activationDataService.BrokerQueueService.RemoveItemAsync(vm.QueueKey, vm.Environment);
            await RefreshBrokerQueueAsync();
        }

        private async void BtnBrokerRemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning)
            {
                return;
            }

            List<BrokerQueueItemViewModel> selected = BrokerQueueItems.Where(x => x.IsSelected).ToList();
            if (selected.Count == 0)
            {
                return;
            }

            string activeEnv = GetSelectedEnvironmentSuffix();
            MessageBoxResult confirm = MessageBox.Show(
                $"Confirmez-vous le retrait manuel de {selected.Count} contrat(s) Broker ({activeEnv}) de la file d'attente ?\n\n" +
                $"Contrats : {string.Join(", ", selected.Take(6).Select(s => s.ContractFormatted372))}{(selected.Count > 6 ? "..." : string.Empty)}",
                "Retirer la sélection de la file Broker",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            foreach (BrokerQueueItemViewModel vm in selected)
            {
                await _activationDataService.BrokerQueueService.RemoveItemAsync(vm.QueueKey, activeEnv);
            }

            await RefreshBrokerQueueAsync();
        }

        private void BtnBrokerResumeSelected_Click(object sender, RoutedEventArgs e)
        {
            List<PendingBrokerActivationItem> selectedItems = BrokerQueueItems
                .Where(x => x.IsSelected)
                .Select(x => x.Item)
                .ToList();

            if (selectedItems.Count == 0)
            {
                MessageBox.Show(
                    "Veuillez cocher au moins un contrat Broker à relancer.",
                    "Reprise Broker (Passe 2)",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            RunBrokerResumeFlow(selectedItems);
        }

        private async void BtnRowQuickResumeBroker_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning || sender is not Button { Tag: ActivationHistoryItem row })
            {
                return;
            }

            await TriggerQuickResumeForHistoryRowAsync(row);
        }

        private async void MenuActResumeSelectedBroker_Click(object sender, RoutedEventArgs e)
        {
            if (_isOperationRunning || GridActivationHistory.SelectedItem is not ActivationHistoryItem row)
            {
                return;
            }

            if (!row.ShowQuickResumeBroker)
            {
                MessageBox.Show(
                    "Seul un contrat Broker en pause avant D0 (ou absent de SCNTT0 après D2) peut être relancé via Passe 2.",
                    "Reprise Broker",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            await TriggerQuickResumeForHistoryRowAsync(row);
        }

        private async Task TriggerQuickResumeForHistoryRowAsync(ActivationHistoryItem row)
        {
            string activeEnv = GetSelectedEnvironmentSuffix();
            if (!string.Equals(row.Env, activeEnv, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(
                    $"Ce contrat appartient à l'environnement {row.Env}, alors que l'environnement sélectionné est {activeEnv}.\n\n" +
                    $"Basculez d'abord l'environnement sur {row.Env} avant de lancer la reprise.",
                    "Isolation d'environnement",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            IReadOnlyList<PendingBrokerActivationItem> envQueue =
                await _activationDataService.BrokerQueueService.GetItemsByEnvironmentAsync(activeEnv);

            PendingBrokerActivationItem? match = envQueue.FirstOrDefault(item =>
                string.Equals(item.QueueKey, row.LogicalContractKey, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(item.ContractFormatted372) &&
                 string.Equals(item.ContractFormatted372, row.ContractId, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(item.ContractNoCnt9) &&
                 string.Equals(item.ContractNoCnt9, row.JclContract, StringComparison.OrdinalIgnoreCase)));

            if (match == null)
            {
                MessageBox.Show(
                    $"Le contrat {row.ContractId} ne figure plus dans la file d'attente Broker {activeEnv}.",
                    "File Broker",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                await RefreshBrokerQueueAsync();
                return;
            }

            RunBrokerResumeFlow(new[] { match });
        }

        private async void RunBrokerResumeFlow(IReadOnlyList<PendingBrokerActivationItem> itemsToResume)
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow || itemsToResume.Count == 0)
            {
                return;
            }

            SetAllActivationButtons(running: true);
            _batchPlannedCount = itemsToResume.Count;
            _batchProcessedCount = 0;
            _progressController.Start(
                $"Reprise Passe 2 Broker ({GetSelectedEnvironmentSuffix()}) : démarrage à partir de LI1J04D0 pour {itemsToResume.Count} contrat(s)...",
                totalUnits: itemsToResume.Count,
                showEta: itemsToResume.Count > 1);

            await mainWindow.RunProcessAsync(async token =>
            {
                var batchService = new BatchActivationService(_activationDataService);
                try
                {
                    string targetEnv = GetSelectedEnvironmentSuffix();
                    string cus = TxtActCus?.Text?.Trim() ?? "MDEEM";
                    string username = Settings.DbConfig.Uid;
                    string password = Settings.DbConfig.Pwd;

                    ValidateCredentials(username, password);
                    BrokerPendingQueueService.EnsureEnvironmentIsolation(itemsToResume, targetEnv);

                    var result = await batchService.ResumePendingBrokersAsync(
                            itemsToResume,
                            targetEnvironment: targetEnv,
                            username: username,
                            password: password,
                            outputDir: Settings.OutputDir,
                            onProgress: msg => SetStatusWithoutAwait(mainWindow, msg),
                            token: token,
                            cusOverride: string.IsNullOrWhiteSpace(cus) ? null : cus,
                            jobSelectionOverride: null,
                            onContractCompleted: UpsertTraceIntoHistory,
                            onBatchProgress: progress => HandleBatchProgress(mainWindow, progress),
                            onContractStatusUpdated: UpsertTraceIntoHistory,
                            onBrokerQueueUpdated: _ =>
                                Dispatcher.InvokeAsync(async () => await RefreshBrokerQueueAsync()),
                            onReportSaved: savedPath =>
                                Dispatcher.InvokeAsync(() => mainWindow.LastGeneratedPath = savedPath))
                        .ConfigureAwait(false);

                    await Dispatcher.InvokeAsync(async () =>
                    {
                        mainWindow.LastGeneratedPath = result.reportPath;
                        await RefreshBrokerQueueAsync();

                        int finalProcessed = result.successCount + result.alreadyActiveCount + result.errorCount;
                        bool hasAlert = result.errorCount > 0 || result.missingInScnttCount > 0;

                        _progressController.Complete(
                            $"Reprise Broker terminée — Activés : {result.successCount} | Déjà actifs : {result.alreadyActiveCount} | Absents SCNTT0 : {result.missingInScnttCount} | Conservés en file : {result.retainedInQueueCount}",
                            warning: hasAlert,
                            finalProcessed: finalProcessed,
                            finalTotal: Math.Max(finalProcessed, itemsToResume.Count));

                        mainWindow.TxtStatus.Text =
                            $"Passe 2 Broker ({targetEnv}) terminée : Activés={result.successCount} | Déjà actifs={result.alreadyActiveCount} | " +
                            $"Absents SCNTT0 post-D2={result.missingInScnttCount} | Conservés en file={result.retainedInQueueCount}.";
                        mainWindow.TxtStatus.Foreground = hasAlert
                            ? MainWindow.StatusErrorBrush
                            : MainWindow.StatusDefaultBrush;

                        string alertDetail = result.missingInScnttCount > 0
                            ? $"\n⚠ ATTENTION : {result.missingInScnttCount} contrat(s) sont absents de LV.SCNTT0 après LI1J04D2 (l'activation manuelle Web a probablement été oubliée). Ils ont été CONSERVÉS dans la file Broker pour relance en 1 clic.\n"
                            : string.Empty;

                        MessageBox.Show(
                            $"Reprise Broker (Passe 2 depuis D0) terminée sur {targetEnv}.\n\n" +
                            $"Activés en LISA : {result.successCount}\n" +
                            $"Déjà actifs : {result.alreadyActiveCount}\n" +
                            $"Absents SCNTT0 après D2 : {result.missingInScnttCount}\n" +
                            $"Autres erreurs : {Math.Max(0, result.errorCount - result.missingInScnttCount)}\n" +
                            $"Conservés dans la file Broker : {result.retainedInQueueCount}\n" +
                            alertDetail +
                            $"\nRapport :\n{result.reportPath}",
                            "Synthèse Reprise Broker (Passe 2)",
                            MessageBoxButton.OK,
                            hasAlert ? MessageBoxImage.Warning : MessageBoxImage.Information);
                    });
                }
                catch (OperationCanceledException)
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(batchService.LastGeneratedReportPath))
                        {
                            mainWindow.LastGeneratedPath = batchService.LastGeneratedReportPath;
                        }
                        await RefreshBrokerQueueAsync();

                        _progressController.Cancel(
                            "Reprise Broker annulée par l'opérateur. Les contrats non activés restent conservés en file.",
                            finalProcessed: _batchProcessedCount,
                            finalTotal: _batchPlannedCount);
                    });
                    throw;
                }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(batchService.LastGeneratedReportPath))
                        {
                            mainWindow.LastGeneratedPath = batchService.LastGeneratedReportPath;
                        }
                        await RefreshBrokerQueueAsync();

                        _progressController.Fail(
                            $"Échec reprise Broker : {ex.Message}",
                            finalProcessed: _batchProcessedCount,
                            finalTotal: _batchPlannedCount);

                        mainWindow.TxtStatus.Text = $"Échec reprise Broker : {ex.Message}";
                        mainWindow.TxtStatus.Foreground = MainWindow.StatusErrorBrush;
                    });
                    throw;
                }
                finally
                {
                    await Dispatcher.InvokeAsync(() => SetAllActivationButtons(running: false));
                }
            });
        }

        // =============================================================
        // AUTO-COMPLÉTION SQL TEMPS RÉEL (UNITAIRE — ANTI-REBOND 350 MS)
        // =============================================================

        private void TxtActContract_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            TriggerDebouncedSinglePreAnalysis();
        }

        private void CancelSinglePreAnalysisDebounce()
        {
            if (_singlePreAnalysisCts != null)
            {
                try
                {
                    _singlePreAnalysisCts.Cancel();
                    _singlePreAnalysisCts.Dispose();
                }
                catch
                {
                    // Ignoré
                }
                _singlePreAnalysisCts = null;
            }
        }

        private async void TriggerDebouncedSinglePreAnalysis()
        {
            CancelSinglePreAnalysisDebounce();

            string rawText = TxtActContract?.Text?.Trim() ?? string.Empty;
            ActivationInputMode mode = SelectedActivationInputMode;

            // Ne jamais interroger SQL en mode manuel pur ou sous 7 chiffres significatifs
            string significantDigits = ContractNumberHelper.ExtractDigits(rawText);
            if (mode == ActivationInputMode.Manual || significantDigits.Length < 7)
            {
                ApplySinglePreAnalysisVisuals(null);
                return;
            }

            var cts = new CancellationTokenSource();
            _singlePreAnalysisCts = cts;
            CancellationToken ct = cts.Token;

            try
            {
                await Task.Delay(350, ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                string envSuffix = GetSelectedEnvironmentSuffix();
                string cus = TxtActCus?.Text?.Trim() ?? "MDEEM";
                SingleActivationInput snapshotInput = await ReadSingleActivationInputAsync();
                IReadOnlyDictionary<string, string> overrides = BuildUiOverrides(snapshotInput);
                ActivationJobSelection jobSel = snapshotInput.JobSelection;

                ApplySinglePreAnalysisVisuals(
                    null,
                    $"Pré-analyse SQL en cours sur {envSuffix} pour « {rawText} »...");

                SingleInputPreAnalysisResult result = await Task.Run(
                    () => _activationDataService.PreAnalyzeSingleInputAsync(
                        rawText,
                        envSuffix,
                        string.IsNullOrWhiteSpace(cus) ? "MDEEM" : cus,
                        forceBranch23: false,
                        inputMode: mode,
                        overrides: overrides,
                        requestedSelection: jobSel,
                        skipPrime: false,
                        token: ct),
                    ct);

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                // Vérifier que la saisie n'a pas changé entre-temps (sans toucher au focus ni au curseur)
                string currentText = TxtActContract?.Text?.Trim() ?? string.Empty;
                if (!string.Equals(currentText, rawText, StringComparison.Ordinal))
                {
                    return;
                }

                ApplySinglePreAnalysisVisuals(result);
            }
            catch (OperationCanceledException)
            {
                // Normal lors de la frappe rapide (anti-rebond)
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    ApplySinglePreAnalysisVisuals(
                        null,
                        $"Pré-analyse SQL indisponible : {ex.Message}",
                        isError: true);
                }
            }
        }

        // =============================================================
        // FICHIER BATCH & BOUTON « PRÉ-ANALYSER LOT (SQL) »
        // =============================================================

        private void TxtBatchActCsv_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            _cachedBatchPreAnalysis = null;
            _cachedBatchFingerprint = string.Empty;
        }

        private void BtnBrowseActCsv_Click(object sender, RoutedEventArgs e)
        {
            var openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter =
                    "Data Files (*.csv;*.xls;*.xlsx)|*.csv;*.xls;*.xlsx|" +
                    "CSV Files (*.csv)|*.csv|" +
                    "Excel Files (*.xls;*.xlsx)|*.xls;*.xlsx",
                Title = "Sélectionner un fichier Excel ou CSV d'activation Batch",
                InitialDirectory = Directory.Exists(Settings.InputDir)
                    ? Path.GetFullPath(Settings.InputDir)
                    : Environment.CurrentDirectory
            };

            if (openFileDialog.ShowDialog() == true)
            {
                _isCustomBatchFileSelected = true;
                TxtBatchActCsv.Text = openFileDialog.FileName;
                if (BtnDefaultQcAct != null)
                {
                    BtnDefaultQcAct.Visibility = Visibility.Visible;
                }

                if (Window.GetWindow(this) is MainWindow mw)
                {
                    mw.TxtStatus.Text =
                        $"Fichier chargé : {Path.GetFileName(openFileDialog.FileName)} — Cliquez sur « Pré-analyser Lot (SQL) » pour inspecter tous les profils avant lancement.";
                    mw.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                }
            }
        }

        private void BtnOpenBatchActFile_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.TryOpenFileDirect(TxtBatchActCsv?.Text, "Fichier Batch Activation (Excel / CSV)");
        }

        private void BtnPreviewBatchFile_Click(object sender, RoutedEventArgs e)
        {
            RunBatchPreAnalysisFromUi();
        }

        private async void RunBatchPreAnalysisFromUi()
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            string rawPath = TxtBatchActCsv?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
            {
                MessageBox.Show(
                    "Veuillez sélectionner un fichier Excel (.xls/.xlsx) ou CSV valide avant de lancer la pré-analyse SQL.",
                    "Pré-analyser Lot (SQL)",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            SetAllActivationButtons(running: true);
            _batchPlannedCount = 0;
            _batchProcessedCount = 0;
            _progressController.Start(
                $"Pré-analyse SQL parallèle du lot ({Path.GetFileName(rawPath)}) sur {GetSelectedEnvironmentSuffix()}...",
                totalUnits: 0,
                showEta: false);

            await mainWindow.RunProcessAsync(async token =>
            {
                var batchService = new BatchActivationService(_activationDataService);
                try
                {
                    BatchActivationInput input = await ReadBatchActivationInputAsync().ConfigureAwait(false);
                    IReadOnlyDictionary<string, string> overrides = BuildBatchUiOverrides(input);

                    BatchPreAnalysisSummary summary = await batchService.PreAnalyzeBatchAsync(
                            filePath: input.FilePath,
                            envValue: input.Environment,
                            cus: string.IsNullOrWhiteSpace(input.Cus) ? "MDEEM" : input.Cus,
                            bucp: input.Bucp,
                            cmdpmt: input.Cmdpmt,
                            defaultProcess: input.Process,
                            skipPrime: false,
                            username: input.Username,
                            markAllAsBranch23: input.MarkAllAsBranch23,
                            inputMode: input.InputMode,
                            jobSelection: input.JobSelection,
                            uiOverrides: overrides,
                            onProgress: msg => SetStatusWithoutAwait(mainWindow, msg),
                            onContractStatusUpdated: UpsertTraceIntoHistory,
                            onBatchPreAnalyzed: null,
                            token: token)
                        .ConfigureAwait(false);

                    string fingerprint = ComputeBatchPreAnalysisFingerprint(
                        input.FilePath,
                        input.Environment,
                        input.Cus,
                        input.InputMode,
                        overrides,
                        input.JobSelection);

                    await Dispatcher.InvokeAsync(() =>
                    {
                        _cachedBatchPreAnalysis = summary;
                        _cachedBatchFingerprint = fingerprint;

                        foreach (BatchPreAnalyzedRow row in summary.Rows)
                        {
                            UpsertTraceIntoHistory(row.Trace);
                        }

                        _batchProcessedCount = summary.TotalCount;
                        _batchPlannedCount = summary.TotalCount;

                        _progressController.Complete(
                            $"Pré-analyse SQL terminée ({summary.DurationMs / 1000.0:F1}s) — Prêts : {summary.ReadyCount} (Banque: {summary.BankCount}, Broker: {summary.BrokerCount}) | Déjà actifs : {summary.AlreadyActiveCount} | Erreurs : {summary.BlockedCount}",
                            warning: summary.BlockedCount > 0,
                            finalProcessed: summary.TotalCount,
                            finalTotal: summary.TotalCount);

                        mainWindow.TxtStatus.Text =
                            $"Pré-analyse Lot ({summary.Environment}) : {summary.TotalCount} ligne(s) — " +
                            $"C01 B21={summary.C01Branch21Count}, C01 B23={summary.C01Branch23Count}, " +
                            $"C05 Sans Fonds={summary.C05WithoutFundsCount}, C05 Avec Fonds={summary.C05WithFundsCount} | " +
                            $"Banque={summary.BankCount}, Broker={summary.BrokerCount} | Bloqués={summary.BlockedCount}.";
                        mainWindow.TxtStatus.Foreground = summary.BlockedCount > 0
                            ? MainWindow.StatusErrorBrush
                            : MainWindow.StatusDefaultBrush;
                    });
                }
                catch (OperationCanceledException)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _progressController.Cancel(
                            "Pré-analyse SQL du lot annulée par l'opérateur.",
                            finalProcessed: _batchProcessedCount,
                            finalTotal: _batchPlannedCount);
                    });
                    throw;
                }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _progressController.Fail(
                            $"Échec pré-analyse Lot : {ex.Message}",
                            finalProcessed: _batchProcessedCount,
                            finalTotal: _batchPlannedCount);
                    });
                    throw;
                }
                finally
                {
                    await Dispatcher.InvokeAsync(() => SetAllActivationButtons(running: false));
                }
            });
        }

        private void UpdateBatchActCsvPath()
        {
            if (!_isViewInitialized || _isCustomBatchFileSelected || TxtBatchActCsv == null)
            {
                return;
            }

            string envLetter = GetSelectedEnvironment();
            string process = GetSelectedProcess();
            TxtBatchActCsv.Text = Settings.GetDefaultTestingExcelPath(process, envLetter);
        }

        private void BtnUseDefaultQcActFile_Click(object sender, RoutedEventArgs e)
        {
            _isCustomBatchFileSelected = false;
            if (BtnDefaultQcAct != null)
            {
                BtnDefaultQcAct.Visibility = Visibility.Collapsed;
            }
            UpdateBatchActCsvPath();
        }

        // =============================================================
        // CONTRÔLES D'ENTRÉE & PRESETS
        // =============================================================

        private async void CmbActEnv_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            _cachedBatchPreAnalysis = null;
            _cachedBatchFingerprint = string.Empty;
            UpdateBatchActCsvPath();
            TriggerDebouncedSinglePreAnalysis();
            await RefreshBrokerQueueAsync();
        }

        private void CmbActChannel_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            _cachedBatchPreAnalysis = null;
            _cachedBatchFingerprint = string.Empty;
            UpdateBatchActCsvPath();
            UpdateSingleActivationControls();
            TriggerDebouncedSinglePreAnalysis();
        }

        private void UpdateSingleActivationControls()
        {
            if (!_isViewInitialized)
            {
                return;
            }

            string processOverride = GetSelectedProcessOverride();
            bool allowSkipPrime =
                SelectedActivationInputMode == ActivationInputMode.SqlAutocomplete ||
                string.IsNullOrWhiteSpace(processOverride) ||
                !string.Equals(processOverride, "C05", StringComparison.OrdinalIgnoreCase);

            Visibility visibility = allowSkipPrime
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (BtnSkipPrimeSingleAct != null)
            {
                BtnSkipPrimeSingleAct.Visibility = visibility;
            }

            if (BtnSkipPrimeBatchAct != null)
            {
                BtnSkipPrimeBatchAct.Visibility = visibility;
            }
        }

        private ActivationInputMode SelectedActivationInputMode
        {
            get
            {
                if (CmbActivationInputMode?.SelectedItem is ComboBoxItem item &&
                    ActivationInputModeExtensions.TryParse(item.Tag?.ToString(), out ActivationInputMode mode))
                {
                    return mode;
                }

                return ActivationInputMode.SqlAutocomplete;
            }
        }

        private void ActivationInputMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            _cachedBatchPreAnalysis = null;
            _cachedBatchFingerprint = string.Empty;
            ApplyActivationInputModeState();
            UpdateSingleActivationControls();
            TriggerDebouncedSinglePreAnalysis();
        }

        private void ApplyActivationInputModeState()
        {
            if (ManualConfigurationPanel == null)
            {
                return;
            }

            ActivationInputMode mode = SelectedActivationInputMode;
            ManualConfigurationPanel.Visibility = mode.AllowsManualOverrides()
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void BtnCancelActivation_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                mainWindow.CancelCurrentProcess();
            }
        }

        private void Preset_Checked(object sender, RoutedEventArgs e)
        {
            if (!_isViewInitialized || CmbActBucp == null || CmbActCmdpmt == null)
            {
                return;
            }

            if (sender == RbPresetBank)
            {
                SelectComboBoxItemByContent(CmbActBucp, "00382");
                SelectComboBoxItemByContent(CmbActCmdpmt, "8");
            }
            else if (sender == RbPresetBankLegacy)
            {
                SelectComboBoxItemByContent(CmbActBucp, "00182");
                SelectComboBoxItemByContent(CmbActCmdpmt, "8");
            }
            else if (sender == RbPresetBrokerNew)
            {
                SelectComboBoxItemByContent(CmbActBucp, "80819");
                SelectComboBoxItemByContent(CmbActCmdpmt, "H");
            }
            else if (sender == RbPresetBrokerOld)
            {
                SelectComboBoxItemByContent(CmbActBucp, "49797");
                SelectComboBoxItemByContent(CmbActCmdpmt, "X");
            }
            else if (sender == RbPresetBrokerInvest)
            {
                SelectComboBoxItemByContent(CmbActBucp, "49797");
                SelectComboBoxItemByContent(CmbActCmdpmt, "H");
            }

            TriggerDebouncedSinglePreAnalysis();
        }

        private void BtnClearPreset_Click(object sender, RoutedEventArgs e)
        {
            if (RbPresetBank != null) RbPresetBank.IsChecked = false;
            if (RbPresetBankLegacy != null) RbPresetBankLegacy.IsChecked = false;
            if (RbPresetBrokerOld != null) RbPresetBrokerOld.IsChecked = false;
            if (RbPresetBrokerInvest != null) RbPresetBrokerInvest.IsChecked = false;
            if (RbPresetBrokerNew != null) RbPresetBrokerNew.IsChecked = false;

            if (CmbActBucp != null)
            {
                CmbActBucp.SelectedIndex = -1;
                CmbActBucp.Text = string.Empty;
            }

            if (CmbActCmdpmt != null)
            {
                CmbActCmdpmt.SelectedIndex = -1;
                CmbActCmdpmt.Text = string.Empty;
            }

            if (CmbActChannel != null)
            {
                CmbActChannel.SelectedIndex = 0;
            }

            if (TxtActOverrideRunDate != null)
            {
                TxtActOverrideRunDate.Text = string.Empty;
            }

            if (TxtActOverrideAmount != null)
            {
                TxtActOverrideAmount.Text = string.Empty;
            }

            TriggerDebouncedSinglePreAnalysis();
        }

        private void BtnJobPresetFull_Click(object sender, RoutedEventArgs e) =>
            ApplyJobSelectionToUi(ActivationJobSelection.FullChain());

        private void BtnJobUncheckAll_Click(object sender, RoutedEventArgs e) =>
            ApplyJobSelectionToUi(new ActivationJobSelection
            {
                RunAddPrct = false,
                UseSqlPrctInsert = false,
                RunLvpp06u = false,
                RunLvpg22u = false,
                RunLi1j04d0 = false,
                RunLi1j04d2 = false,
                RunLvdqFg03 = false,
                RunBranch23SqlVni = false,
                RunLvdqFg01 = false,
                RunLvd1Pe01 = false
            });

        // =============================================================
        // ACTIVATION UNITAIRE
        // =============================================================

        private void BtnRunSingleActivation_Click(object sender, RoutedEventArgs e)
        {
            TriggerSingleActivationFromUi(skipPrime: false);
        }

        private void TxtActContract_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && BtnRunSingleAct?.IsEnabled == true)
            {
                e.Handled = true;
                TriggerSingleActivationFromUi(skipPrime: false);
            }
        }

        private void BtnSkipPrimeSingleAct_Click(object sender, RoutedEventArgs e)
        {
            TriggerSingleActivationFromUi(skipPrime: true);
        }

        private void TriggerSingleActivationFromUi(bool skipPrime)
        {
            string singleInput = TxtActContract?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(singleInput))
            {
                _progressController.Reset(
                    "Veuillez saisir un N° de Contrat ou Demand ID pour une activation unitaire (ou cliquez sur Lancer Batch).");
                if (Window.GetWindow(this) is MainWindow mw)
                {
                    mw.TxtStatus.Text = "Saisissez un Contrat / Demand ID unitaire, ou cliquez sur Lancer Batch pour traiter le fichier Excel.";
                    mw.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                }
                TxtActContract?.Focus();
                return;
            }

            RunSingleActivation(skipPrime);
        }

        private async void RunSingleActivation(bool skipPrime)
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            CancelSinglePreAnalysisDebounce();
            SetSingleActivationButtons(running: true);

            await mainWindow.RunProcessAsync(async token =>
            {
                var stopwatch = Stopwatch.StartNew();
                var trace = new ContractActivationTrace
                {
                    RowNum = 0,
                    StartTime = DateTime.Now,
                    ServerNode = MicroFocusApiService.ActiveServer ?? "N/A",
                    FinalStatus = "RUNNING",
                    LifecycleState = ContractExecutionLifecycleState.PreAnalyzing
                };

                try
                {
                    SingleActivationInput input =
                        await ReadSingleActivationInputAsync().ConfigureAwait(false);

                    ValidateCredentials(input.Username, input.Password);
                    ValidateSingleInput(input.RawInput);

                    PopulateInitialTrace(trace, input, skipPrime);
                    UpsertTraceIntoHistory(trace);

                    UpdateBatchProgressDisplay(
                        0,
                        8,
                        $"{input.RawInput} — Résolution SQL ELIA / LISA ({input.Environment}000)...",
                        "STARTING",
                        "ACTIVATION UNITAIRE (ÉTAPES JCL/SQL)");

                    await SetStatusAsync(
                            mainWindow,
                            $"Résolution du plan d'activation SQL pour {input.RawInput} dans {input.Environment}000...")
                        .ConfigureAwait(false);

                    IReadOnlyDictionary<string, string> overrides =
                        BuildUiOverrides(input);
                    AutomaticActivationPlan plan =
                        await _activationDataService
                            .ResolveAutomaticActivationPlanAsync(
                                input.RawInput,
                                input.IsDemandId,
                                input.Environment + "000",
                                input.Cus,
                                input.ForceBranch23,
                                input.InputMode,
                                overrides,
                                token)
                            .ConfigureAwait(false);

                    PopulateTraceFromPlan(trace, plan);
                    UpsertTraceIntoHistory(trace);

                    string effectiveProcess = !string.IsNullOrWhiteSpace(plan.ProcessCode)
                        ? plan.ProcessCode
                        : input.Process;
                    string effectiveEnvironment = NormalizeShortEnvironment(
                        plan.Environment);

                    bool effectiveBranch23 = plan.ProductCategory.RequiresFundsAndVniJobs();
                    bool onlyRunningPostActivationBranch23Steps =
                        effectiveBranch23 &&
                        input.JobSelection != null &&
                        !input.JobSelection.RequiresPremelia &&
                        input.JobSelection.HasAnyBranch23Step;

                    bool bypassPrimeAndActiveChecks =
                        skipPrime ||
                        onlyRunningPostActivationBranch23Steps ||
                        (input.JobSelection != null && !input.JobSelection.RunAddPrct && !input.JobSelection.UseSqlPrctInsert);

                    if ((plan.ResumeStrategy == ActivationResumeStrategy.AlreadyActive ||
                         plan.IsAlreadyActive) &&
                        !bypassPrimeAndActiveChecks)
                    {
                        throw new InvalidOperationException("ALREADY_ACTIVE");
                    }

                    IReadOnlyList<ActivationPlanIssue> blockingIssues = plan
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
                        trace.FailureStage = "AUTOMATIC_PLAN_VALIDATION";
                        trace.FailureReason = string.Join(
                            " | ",
                            blockingIssues.Select(issue => $"{issue.Code}: {issue.Message}"));
                        throw new InvalidOperationException(trace.FailureReason);
                    }

                    ActivationLookupResult lookup = CreateLookupFromPlan(plan);
                    ActivationRoutingResult paymentRouting = ResolveInputRouting(
                        input,
                        plan.ChannelCode);

                    bool requiresAddPrctPaymentRouting =
                        !skipPrime &&
                        !string.Equals(effectiveProcess, "C05", StringComparison.OrdinalIgnoreCase) &&
                        (input.JobSelection == null ||
                         (input.JobSelection.RunAddPrct && !input.JobSelection.UseSqlPrctInsert));

                    if (!paymentRouting.IsResolved && requiresAddPrctPaymentRouting)
                    {
                        trace.FailureStage = "PAYMENT_ROUTING";
                        trace.FailureReason = paymentRouting.DiagnosticMessage;
                        throw new InvalidOperationException(
                            string.IsNullOrWhiteSpace(paymentRouting.DiagnosticMessage)
                                ? "BUCP/CMDPMT routing could not be resolved."
                                : paymentRouting.DiagnosticMessage);
                    }

                    trace.PaymentChannel = plan.PaymentChannel;
                    trace.BusinessChannel = plan.ResolvedChannel;
                    trace.Bucp = plan.Bucp;
                    trace.Cmdpmt = plan.PaymentCommand;
                    trace.RoutingRule = plan.RoutingRule;
                    trace.RunDate = plan.Drun;
                    trace.RunDateSource = plan.RunDateSource;
                    trace.RoutingStatus = PreActivationRoutingStatus.Ready;
                    trace.Environment = effectiveEnvironment;
                    trace.Channel = effectiveProcess;
                    trace.ProcessCode = effectiveProcess;
                    trace.ProductCategory = plan.ProductCategory;
                    trace.IsBranch23 = effectiveBranch23;

                    string resolvedContract = plan.ContractNumber;
                    string formattedContract = plan.MainframeContractNumber;
                    string amount = plan.GrossPremium.ToString(
                        "0.00",
                        CultureInfo.InvariantCulture);

                    IBranch23FundSource? branch23FundSource =
                        BuildBranch23FundSource(effectiveBranch23, input.Branch23Funds);

                    await SetStatusAsync(
                            mainWindow,
                            BuildRoutingStatusMessage(
                                lookup,
                                effectiveProcess,
                                plan.ProductCategory))
                        .ConfigureAwait(false);

                    UpdateSingleActivationStepProgress(
                        trace,
                        stopwatch,
                        $"Routage SQL prêt ({plan.ProductCategory.ToDisplayBadge(effectiveProcess)} | {plan.ResolvedChannel} | Date N={plan.Drun})...");

                    string effectiveBucp = !string.IsNullOrWhiteSpace(plan.Bucp)
                        ? plan.Bucp
                        : paymentRouting.Bucp;
                    string effectiveCmdpmt = !string.IsNullOrWhiteSpace(plan.PaymentCommand)
                        ? plan.PaymentCommand
                        : paymentRouting.PaymentCommand;

                    await _activationDataService.ExecuteActivationSequenceAsync(
                            formattedContract,
                            amount,
                            effectiveEnvironment,
                            input.Cus,
                            effectiveBucp,
                            effectiveCmdpmt,
                            effectiveProcess,
                            skipPrime,
                            skipLogon: false,
                            input.Username,
                            input.Password,
                            message =>
                            {
                                SetStatusWithoutAwait(mainWindow, message);
                                UpdateSingleActivationStepProgress(trace, stopwatch, message, "RUNNING");
                                UpsertTraceIntoHistory(trace);
                            },
                            token,
                            trace,
                            effectiveBranch23,
                            branch23FundSource,
                            branch23ActivationOnly:
                                Settings.Branch23Activation.Branch23ActivationOnly,
                            jobSelection: input.JobSelection,
                            manualPaymentOverride: input.InputMode.AllowsManualOverrides(),
                            executionPhase: skipPrime
                                ? ActivationExecutionPhase.SkipPrimeReplay
                                : ActivationExecutionPhase.StandardOrMixedPass)
                        .ConfigureAwait(false);

                    if (trace.IsPausedForBrokerWeb)
                    {
                        CompleteTrace(trace, stopwatch, "WAITING_BROKER_WEB");
                        UpsertTraceIntoHistory(trace);

                        UpdateSingleActivationStepProgress(
                            trace,
                            stopwatch,
                            $"Pause Web Broker avant LI1J04D0 ({trace.StepsSummary})",
                            "COMPLETED");

                        await Dispatcher.InvokeAsync(async () =>
                        {
                            await RefreshBrokerQueueAsync();

                            mainWindow.TxtStatus.Text =
                                $"[PAUSE WEB BROKER] Contrat {resolvedContract} ({trace.CategoryDisplay}) ajouté à la file Broker ({effectiveEnvironment}000). Passez-le en Actif sur le Web avant D0/D2.";
                            mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;

                            MessageBox.Show(
                                $"Contrat Broker {resolvedContract} (JCL: {formattedContract}) mis en pause avant LI1J04D0.\n\n" +
                                $"Catégorie : {trace.CategoryDisplay}\n" +
                                $"Environnement : {effectiveEnvironment}000\n" +
                                $"Étapes Passe 1 : {trace.StepsSummary}\n\n" +
                                "Le contrat apparaît désormais dans le bandeau « File d'attente de reprise Broker ».\n" +
                                "Passez-le sous statut « Actif » sur l'outil Web externe, puis cliquez sur « Relancer ».",
                                "En attente d'activation manuelle Web (Broker)",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
                        });
                    }
                    else
                    {
                        string successfulStatus = string.Equals(
                                trace.LisaInternalId,
                                "PENDING_ASYNC_LISA_CREATION",
                                StringComparison.OrdinalIgnoreCase)
                            ? "PENDING_ASYNC_LISA_CREATION"
                            : "SUCCESS";
                        CompleteTrace(trace, stopwatch, successfulStatus);
                        UpsertTraceIntoHistory(trace);

                        UpdateSingleActivationStepProgress(
                            trace,
                            stopwatch,
                            $"Terminé avec succès ({trace.StepsSummary})",
                            "COMPLETED");

                        await Dispatcher.InvokeAsync(() =>
                        {
                            mainWindow.TxtStatus.Text =
                                $"Activation terminée en {trace.TotalDurationMs / 1000.0:F1}s pour " +
                                $"{resolvedContract} ({trace.CategoryDisplay}). {trace.StepsSummary}";
                            mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;

                            MessageBox.Show(
                                $"Contrat {resolvedContract} (JCL: {formattedContract}) activé avec succès.\n\n" +
                                $"Produit : {Display(lookup.ProductCode)}\n" +
                                $"Processus : {effectiveProcess}\n" +
                                $"Catégorie : {trace.CategoryDisplay}\n" +
                                $"Durée : {trace.TotalDurationMs / 1000.0:F2}s\n" +
                                $"Étapes : {trace.StepsSummary}",
                                "Activation réussie",
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    CompleteTrace(trace, stopwatch, "CANCELLED");
                    trace.LifecycleState = ContractExecutionLifecycleState.Cancelled;
                    trace.FailureStage = "USER_CANCELLED";
                    trace.FailureReason = "Activation was cancelled by the user.";
                    UpsertTraceIntoHistory(trace);
                    UpdateSingleActivationStepProgress(trace, stopwatch, "Activation annulée par l'utilisateur.", "CANCELLED");

                    await Dispatcher.InvokeAsync(() =>
                    {
                        mainWindow.TxtStatus.Text = "Activation annulée.";
                        mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                    });
                    throw;
                }
                catch (Exception exception)
                    when (string.Equals(
                        exception.Message,
                        "ALREADY_ACTIVE",
                        StringComparison.Ordinal))
                {
                    CompleteTrace(trace, stopwatch, "ALREADY_ACTIVE");
                    trace.LifecycleState = ContractExecutionLifecycleState.AlreadyActive;
                    UpsertTraceIntoHistory(trace);
                    UpdateSingleActivationStepProgress(trace, stopwatch, "Contrat déjà actif dans LISA (LV.SCNTT0).", "ALREADY_ACTIVE");

                    await Dispatcher.InvokeAsync(() =>
                    {
                        mainWindow.TxtStatus.Text =
                            $"Le contrat {trace.ResolvedContract} est déjà actif en LISA.";
                        mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;

                        MessageBox.Show(
                            $"Le contrat {trace.ResolvedContract} est déjà actif en LISA.\n\n" +
                            "Utilisez Skip Prime uniquement si un rejeu explicite des jobs IMS / Fonds est requis.",
                            "Contrat déjà actif",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    });
                }
                catch (Exception exception)
                {
                    string finalStatus = trace.IsMissingInScnttAfterD2
                        ? "MISSING_IN_SCNTT0_AFTER_D2"
                        : "FAILED";
                    CompleteTrace(trace, stopwatch, finalStatus);

                    if (string.IsNullOrWhiteSpace(trace.FailureReason))
                    {
                        trace.FailureReason = exception.Message;
                    }

                    if (string.IsNullOrWhiteSpace(trace.FailureStage) ||
                        string.Equals(trace.FailureStage, "NONE", StringComparison.OrdinalIgnoreCase))
                    {
                        trace.FailureStage = "SINGLE_ACTIVATION";
                    }

                    UpsertTraceIntoHistory(trace);
                    UpdateSingleActivationStepProgress(trace, stopwatch, $"Échec : {trace.FailureReason}", "FAILED");

                    await Dispatcher.InvokeAsync(() =>
                    {
                        mainWindow.TxtStatus.Text =
                            $"Échec d'activation : {trace.FailureReason}";
                        mainWindow.TxtStatus.Foreground = MainWindow.StatusErrorBrush;
                    });
                }
                finally
                {
                    if (trace.TotalDurationMs == 0)
                    {
                        stopwatch.Stop();
                        trace.EndTime = DateTime.Now;
                        trace.TotalDurationMs = stopwatch.ElapsedMilliseconds;
                    }

                    UpsertTraceIntoHistory(trace);
                    string reportPath = SaveSingleActivationReport(trace, skipPrime);

                    await Dispatcher.InvokeAsync(async () =>
                    {
                        mainWindow.LastGeneratedPath = reportPath;
                        await RefreshBrokerQueueAsync();
                        SetSingleActivationButtons(running: false);
                    });
                }
            });
        }

        // =============================================================
        // ACTIVATION BATCH (SOUS-PHASE A + SOUS-PHASE B PRIORITÉ BROKER)
        // =============================================================

        private void BtnRunBatchActivation_Click(object sender, RoutedEventArgs e)
        {
            RunBatchActivation(skipPrime: false);
        }

        private void BtnSkipPrimeBatchAct_Click(object sender, RoutedEventArgs e)
        {
            RunBatchActivation(skipPrime: true);
        }

        private async void RunBatchActivation(bool skipPrime)
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            SetBatchActivationButtons(running: true);
            _batchPlannedCount = 0;
            _batchProcessedCount = 0;
            _progressController.Start(
                "Initialisation du lot et pré-analyse SQL parallèle (Banque / Broker, C01 / C05)...",
                totalUnits: 0,
                showEta: true);

            await mainWindow.RunProcessAsync(async token =>
            {
                var batchService = new BatchActivationService(_activationDataService);
                try
                {
                    BatchActivationInput input =
                        await ReadBatchActivationInputAsync().ConfigureAwait(false);

                    ValidateCredentials(input.Username, input.Password);

                    if (string.IsNullOrWhiteSpace(input.FilePath) ||
                        !File.Exists(input.FilePath))
                    {
                        throw new FileNotFoundException(
                            "Veuillez sélectionner un fichier Excel ou CSV valide.",
                            input.FilePath);
                    }

                    token.ThrowIfCancellationRequested();

                    IReadOnlyDictionary<string, string> uiOverrides = BuildBatchUiOverrides(input);
                    string currentFingerprint = ComputeBatchPreAnalysisFingerprint(
                        input.FilePath,
                        input.Environment,
                        input.Cus,
                        input.InputMode,
                        uiOverrides,
                        input.JobSelection);

                    BatchPreAnalysisSummary? reusablePreAnalysis = null;
                    if (!skipPrime &&
                        _cachedBatchPreAnalysis != null &&
                        string.Equals(_cachedBatchFingerprint, currentFingerprint, StringComparison.Ordinal))
                    {
                        reusablePreAnalysis = _cachedBatchPreAnalysis;
                    }

                    // Consommer le cache pour éviter de réutiliser un état obsolète lors d'un second lancement
                    _cachedBatchPreAnalysis = null;
                    _cachedBatchFingerprint = string.Empty;

                    var result = await batchService.RunBatchAsync(
                            input.FilePath,
                            input.IsDemandId,
                            input.Environment,
                            input.Cus,
                            input.Bucp,
                            input.Cmdpmt,
                            input.Process,
                            skipPrime,
                            input.Username,
                            input.Password,
                            Settings.OutputDir,
                            message => SetStatusWithoutAwait(mainWindow, message),
                            token,
                            onContractCompleted: UpsertTraceIntoHistory,
                            markAllAsBranch23: input.MarkAllAsBranch23,
                            defaultBranch23Funds: input.DefaultBranch23Funds,
                            onBatchProgress: progress => HandleBatchProgress(mainWindow, progress),
                            inputMode: input.InputMode,
                            jobSelection: input.JobSelection,
                            manualPaymentOverride: input.InputMode.AllowsManualOverrides(),
                            uiOverrides: uiOverrides,
                            onReportSaved: savedPath =>
                                Dispatcher.InvokeAsync(() => mainWindow.LastGeneratedPath = savedPath),
                            onBatchPreAnalyzed: summary =>
                            {
                                Dispatcher.InvokeAsync(() =>
                                {
                                    foreach (BatchPreAnalyzedRow row in summary.Rows)
                                    {
                                        UpsertTraceIntoHistory(row.Trace);
                                    }
                                });
                            },
                            onContractStatusUpdated: UpsertTraceIntoHistory,
                            onBrokerQueueUpdated: _ =>
                                Dispatcher.InvokeAsync(async () => await RefreshBrokerQueueAsync()),
                            preAnalyzedBatch: reusablePreAnalysis)
                        .ConfigureAwait(false);

                    await Dispatcher.InvokeAsync(async () =>
                    {
                        mainWindow.LastGeneratedPath = result.reportPath;
                        await RefreshBrokerQueueAsync();

                        int finalProcessed =
                            result.successCount +
                            result.alreadyActiveCount +
                            result.pausedBrokerCount +
                            result.errorCount;

                        int finalTotal = Math.Max(
                            finalProcessed,
                            _batchPlannedCount);

                        _batchProcessedCount = finalProcessed;
                        _batchPlannedCount = finalTotal;

                        _progressController.Complete(
                            $"Batch terminé — Activés : {result.successCount} | Pause Web Broker : {result.pausedBrokerCount} | Déjà actifs : {result.alreadyActiveCount} | Échecs : {result.errorCount}",
                            warning: result.errorCount > 0,
                            finalProcessed: finalProcessed,
                            finalTotal: finalTotal);

                        mainWindow.TxtStatus.Text =
                            $"Batch terminé ({finalProcessed}/{finalTotal}). " +
                            $"Activés : {result.successCount} | " +
                            $"Pause Web Broker : {result.pausedBrokerCount} | " +
                            $"Déjà actifs : {result.alreadyActiveCount} | " +
                            $"Échecs : {result.errorCount}";
                        mainWindow.TxtStatus.Foreground = result.errorCount > 0
                            ? MainWindow.StatusErrorBrush
                            : MainWindow.StatusDefaultBrush;

                        string brokerNotice = result.pausedBrokerCount > 0
                            ? $"\n⏸ {result.pausedBrokerCount} contrat(s) Broker sont prêts dans le panneau « File d'attente de reprise Broker » : copiez leurs numéros 3-7-2 pour les activer sur le Web, puis cliquez sur « Relancer ».\n"
                            : string.Empty;

                        MessageBox.Show(
                            $"Exécution Batch terminée.\n\n" +
                            $"Total traité : {finalProcessed}\n" +
                            $"Activés (Banque / complet) : {result.successCount}\n" +
                            $"En pause Web Broker (avant D0) : {result.pausedBrokerCount}\n" +
                            $"Déjà actifs : {result.alreadyActiveCount}\n" +
                            $"Échecs : {result.errorCount}\n" +
                            brokerNotice +
                            $"\nRapport :\n{result.reportPath}",
                            "Synthèse Activation Batch",
                            MessageBoxButton.OK,
                            result.errorCount > 0
                                ? MessageBoxImage.Warning
                                : MessageBoxImage.Information);
                    });
                }
                catch (OperationCanceledException)
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(batchService.LastGeneratedReportPath))
                        {
                            mainWindow.LastGeneratedPath = batchService.LastGeneratedReportPath;
                        }
                        await RefreshBrokerQueueAsync();

                        int remaining = Math.Max(
                            0,
                            _batchPlannedCount - _batchProcessedCount);

                        _progressController.Cancel(
                            $"Batch annulé — {_batchProcessedCount}/{_batchPlannedCount} traités ({remaining} restant(s)). Rapport partiel sauvegardé.",
                            finalProcessed: _batchProcessedCount,
                            finalTotal: _batchPlannedCount);

                        mainWindow.TxtStatus.Text =
                            $"Batch annulé ({_batchProcessedCount}/{_batchPlannedCount} traités). Rapport partiel sauvegardé.";
                        mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                    });
                    throw;
                }
                catch (Exception exception)
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(batchService.LastGeneratedReportPath))
                        {
                            mainWindow.LastGeneratedPath = batchService.LastGeneratedReportPath;
                        }
                        await RefreshBrokerQueueAsync();

                        _progressController.Fail(
                            $"Échec Batch : {exception.Message}",
                            finalProcessed: _batchProcessedCount,
                            finalTotal: _batchPlannedCount);

                        mainWindow.TxtStatus.Text =
                            $"Échec Batch : {exception.Message}";
                        mainWindow.TxtStatus.Foreground = MainWindow.StatusErrorBrush;
                    });
                }
                finally
                {
                    await Dispatcher.InvokeAsync(
                        () => SetBatchActivationButtons(running: false));
                }
            });
        }
    }
}
