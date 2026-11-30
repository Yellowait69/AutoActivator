using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Services;
using AutoActivator.Utils;
using Microsoft.Win32;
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
using System.Windows.Media;
using System.Windows.Threading;

namespace AutoActivator.Gui.Views
{
    public partial class ExtractionView : UserControl
    {
        private readonly ExtractionService _extractionService;
        private readonly OperationProgressController _progressController;
        private readonly ICollectionView? _historyCollectionView;

        private bool _isViewInitialized;
        private bool _isCustomBatchFileSelected;
        private bool _isExtractionRunning;
        private string _activeQuickFilterTag = "ALL";

        public ObservableCollection<ExtractionItem> ExtractionHistory { get; } = new();

        private int _batchPlannedCount;
        private int _batchProcessedCount;

        public ExtractionView()
        {
            InitializeComponent();

            _extractionService = new ExtractionService();
            _progressController = new OperationProgressController(
                Dispatcher,
                ProgressBatchExtraction,
                TxtExtBatchCurrentContract,
                TxtExtBatchProcessedCount,
                TxtExtBatchPlannedCount,
                TxtExtElapsedTime,
                TxtExtBatchProgressPercentage);

            _historyCollectionView = CollectionViewSource.GetDefaultView(ExtractionHistory);
            if (_historyCollectionView != null)
            {
                // Regroupement par Produit LISA strictement désactivé par défaut (aucun groupe forcé "PRODUIT LISA INCONNU")
                _historyCollectionView.GroupDescriptions.Clear();

                // Tri par défaut : ordre numérique croissant strict des lignes Excel (#1, #2, #3...)
                _historyCollectionView.SortDescriptions.Clear();
                _historyCollectionView.SortDescriptions.Add(
                    new SortDescription(nameof(ExtractionItem.RowSortOrder), ListSortDirection.Ascending));

                _historyCollectionView.Filter = FilterExtractionPredicate;
            }

            GridExtractionHistory.ItemsSource =
                _historyCollectionView ?? (System.Collections.IEnumerable)ExtractionHistory;

            if (GridExtractionHistory.Columns.Count > 0)
            {
                GridExtractionHistory.Columns[0].SortDirection = ListSortDirection.Ascending;
            }

            _isViewInitialized = true;

            UpdateBatchExtCsvPath();
            UpdateHistoryCountersAndBridge();
            _progressController.Reset("Prêt");
        }

        /// <summary>
        /// Pre-fills the Single Contract Extraction input from an external module (such as ActivationView).
        /// </summary>
        public void LoadContractFromExternal(string contractOrDemand, bool isDemandId, string env)
        {
            _ = isDemandId;

            if (TxtExtContract != null)
            {
                TxtExtContract.Text = (contractOrDemand ?? string.Empty).Trim();
            }

            string envLetter = (env ?? string.Empty).Trim().ToUpperInvariant().StartsWith("Q", StringComparison.Ordinal)
                ? "Q"
                : "D";

            if (CmbExtEnv != null)
            {
                foreach (object entry in CmbExtEnv.Items)
                {
                    if (entry is ComboBoxItem item &&
                        string.Equals(item.Tag?.ToString(), envLetter, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbExtEnv.SelectedItem = item;
                        break;
                    }
                }
            }
        }

        private string SelectedEnvironmentCode =>
            ((CmbExtEnv?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "D")
                .StartsWith("Q", StringComparison.OrdinalIgnoreCase)
                ? "Q000"
                : "D000";

        private void BtnHelp_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                mainWindow.OpenHelpTargetingTab(1);
            }
        }

        private void BtnCancelExtraction_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                mainWindow.CancelCurrentProcess();
            }
        }

        // =============================================================
        // PASTILLES DE FILTRAGE RAPIDE, REGROUPEMENT OPTIONNEL & RECHERCHE
        // =============================================================

        private void QuickExtFilterPill_Checked(object sender, RoutedEventArgs e)
        {
            if (!_isViewInitialized || sender is not RadioButton rb)
            {
                return;
            }

            _activeQuickFilterTag = rb.Tag?.ToString() ?? "ALL";
            RefreshHistoryFilterViewSafe();
        }

        private void FilterExtHistory_Changed(object sender, EventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            RefreshHistoryFilterViewSafe();
        }

        private void ChkGroupByLisaProduct_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isViewInitialized || _historyCollectionView == null)
            {
                return;
            }

            try
            {
                if (_historyCollectionView is IEditableCollectionView editable &&
                    (editable.IsAddingNew || editable.IsEditingItem))
                {
                    return;
                }

                bool enableGrouping = ChkGroupByLisaProduct?.IsChecked == true;
                using (_historyCollectionView.DeferRefresh())
                {
                    _historyCollectionView.GroupDescriptions.Clear();
                    if (enableGrouping)
                    {
                        _historyCollectionView.GroupDescriptions.Add(
                            new PropertyGroupDescription(nameof(ExtractionItem.ProductGroupKey)));
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ExtractionView] Group toggle note: {ex.Message}");
            }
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
                Debug.WriteLine($"[ExtractionView] CollectionView refresh note: {ex.Message}");
            }
        }

        private bool FilterExtractionPredicate(object obj)
        {
            if (obj is not ExtractionItem item)
            {
                return false;
            }

            bool matchesPill = _activeQuickFilterTag switch
            {
                "ACTIVE_LISA" => item.MatchesActiveLisaFilter,
                "ELIA_ONLY" => item.MatchesEliaOnlyFilter,
                "BROKER_PRE_D0" => item.MatchesBrokerPreD0Filter,
                "ERRORS" => item.MatchesErrorFilter,
                _ => true
            };

            if (!matchesPill)
            {
                return false;
            }

            string query = TxtFilterExtHistory?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            return (item.RowDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.RowNum?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.Test?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.DemandDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.Hdmd?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.Ucon?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ContractId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.JclContract?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.InternalId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ChannelBadgeText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ChannelCode?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.BusinessChannel?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.Bucp?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.Cmdpmt?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.CategoryDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.ProductCode?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.LisaProductCode?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.CProp?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.LisaStateBadgeText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.PremiumDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.RunDate?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.FundsOrRatesHeadline?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.InterestRatesDisplay?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                   (item.DiagnosticHeadline?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        // =============================================================
        // EXPORT CSV RÉTRO-COMPATIBLE ENRICHI (25 + 4 COLONNES)
        // =============================================================

        private void BtnExportExtHistoryCsv_Click(object sender, RoutedEventArgs e)
        {
            if (ExtractionHistory.Count == 0)
            {
                MessageBox.Show(
                    "Aucune ligne d'extraction n'est présente dans la grille pour l'export CSV.",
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
                    $"ExtractionHistory_Export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

                var sb = new StringBuilder();
                sb.AppendLine(
                    "ExcelRow;Time;Env;DemandId;ContractId;JclId;LisaId_NO_CNT;UconId;Branche;Product;LisaProduct;" +
                    "InterestRates;Process;ChannelCode;BusinessChannel;BUCP;CMDPMT;RoutingRule;GrossPremium;RunDate;" +
                    "ConsolidationDate;FundsAndMovement;TestId;Status;FilePath;" +
                    "Canal;CategorieProduit;EtatLisaElia;FondsOuTaux");

                foreach (ExtractionItem row in ExtractionHistory.OrderBy(r => r.RowSortOrder))
                {
                    sb.AppendLine(string.Join(";",
                        EscapeCsv(row.RowNum),
                        EscapeCsv(row.Time),
                        EscapeCsv(row.Env),
                        EscapeCsv(row.Hdmd),
                        EscapeCsv(row.ContractId),
                        EscapeCsv(row.JclContract),
                        EscapeCsv(row.InternalId),
                        EscapeCsv(row.Ucon),
                        EscapeCsv(row.BranchDisplay),
                        EscapeCsv(row.ProductCode),
                        EscapeCsv(row.EffectiveLisaProduct != "-" ? row.EffectiveLisaProduct : row.LisaProductCode),
                        EscapeCsv(row.InterestRatesDisplay),
                        EscapeCsv(row.ProcessCode),
                        EscapeCsv(row.ChannelCode),
                        EscapeCsv(row.BusinessChannel),
                        EscapeCsv(row.Bucp),
                        EscapeCsv(row.Cmdpmt),
                        EscapeCsv(row.RoutingRule),
                        EscapeCsv(row.Premium),
                        EscapeCsv(row.RunDate),
                        EscapeCsv(row.ConsolidationDate),
                        EscapeCsv(row.FundsSummary),
                        EscapeCsv(row.Test),
                        EscapeCsv(row.Status),
                        EscapeCsv(row.FilePath),
                        EscapeCsv(row.ChannelBadgeText),
                        EscapeCsv(row.CategoryDisplay),
                        EscapeCsv(row.LisaStateBadgeText),
                        EscapeCsv(row.FundsOrRatesHeadline)));
                }

                File.WriteAllText(exportPath, sb.ToString(), new UTF8Encoding(true));

                if (Window.GetWindow(this) is MainWindow mainWindow)
                {
                    mainWindow.LastGeneratedPath = exportPath;
                    mainWindow.TxtStatus.Text = $"Historique d'extraction exporté en CSV : {Path.GetFileName(exportPath)}";
                    mainWindow.TxtStatus.Foreground = MainWindow.StatusDefaultBrush;
                }

                MessageBox.Show(
                    $"Historique d'extraction exporté avec succès ({ExtractionHistory.Count} ligne(s)) :\n\n{exportPath}",
                    "Export CSV terminé",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Échec de l'export CSV d'extraction : {ex.Message}",
                    "Erreur d'export",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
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

        // =============================================================
        // UPSERT TEMPS RÉEL SANS DOUBLON & COMPTEURS PASTILLES / PONT
        // =============================================================

        private void UpsertExtractionItemToHistory(ExtractionItem item)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => UpsertExtractionItemToHistory(item), DispatcherPriority.Normal);
                return;
            }

            ExtractionItem? existing = FindMatchingExtractionItem(item);
            if (existing != null)
            {
                string previousVisualKind = existing.LisaStateVisualKind;
                existing.ApplyFrom(item);
                UpdateHistoryCountersAndBridge();

                if (previousVisualKind != existing.LisaStateVisualKind || _activeQuickFilterTag != "ALL")
                {
                    RefreshHistoryFilterViewSafe();
                }

                if (GridExtractionHistory != null && (existing.IsFailed || GridExtractionHistory.SelectedItem == null))
                {
                    GridExtractionHistory.SelectedItem = existing;
                }
                return;
            }

            int insertIndex = 0;
            while (insertIndex < ExtractionHistory.Count)
            {
                if (ExtractionHistory[insertIndex].RowSortOrder > item.RowSortOrder)
                {
                    break;
                }
                insertIndex++;
            }

            ExtractionHistory.Insert(insertIndex, item);
            UpdateHistoryCountersAndBridge();

            if (GridExtractionHistory != null && (!item.IsActivated || GridExtractionHistory.SelectedItem == null))
            {
                GridExtractionHistory.SelectedItem = item;
            }
        }

        private ExtractionItem? FindMatchingExtractionItem(ExtractionItem incoming)
        {
            if (incoming.RowSortOrder is > 0 and < 999999)
            {
                return ExtractionHistory.FirstOrDefault(row =>
                    string.Equals(row.Env, incoming.Env, StringComparison.OrdinalIgnoreCase) &&
                    row.RowSortOrder == incoming.RowSortOrder &&
                    IsSameContractOrDemand(row, incoming));
            }

            return ExtractionHistory.FirstOrDefault(row =>
                row.RowSortOrder >= 999999 &&
                string.Equals(row.Env, incoming.Env, StringComparison.OrdinalIgnoreCase) &&
                IsSameContractOrDemand(row, incoming));
        }

        private static bool IsSameContractOrDemand(ExtractionItem a, ExtractionItem b)
        {
            if (IsUsableKey(a.JclContract) && IsUsableKey(b.JclContract) &&
                string.Equals(a.JclContract, b.JclContract, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (a.HasCopyableContract && b.HasCopyableContract &&
                string.Equals(a.ContractId, b.ContractId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IsUsableKey(a.Hdmd) && IsUsableKey(b.Hdmd) &&
                string.Equals(a.Hdmd, b.Hdmd, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(a.ContractId, b.ContractId, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUsableKey(string? value) =>
            !string.IsNullOrWhiteSpace(value) &&
            value != "-" &&
            !value.Equals("N/A", StringComparison.OrdinalIgnoreCase) &&
            !value.Equals("Not found", StringComparison.OrdinalIgnoreCase) &&
            !value.Equals("Error", StringComparison.OrdinalIgnoreCase);

        private void UpdateHistoryCountersAndBridge()
        {
            int total = ExtractionHistory.Count;
            int activeLisa = 0;
            int eliaOnly = 0;
            int brokerPreD0 = 0;
            int errors = 0;

            foreach (ExtractionItem item in ExtractionHistory)
            {
                switch (item.EffectiveLisaState)
                {
                    case ExtractionLisaState.ActiveInLisa:
                        activeLisa++;
                        break;
                    case ExtractionLisaState.ReadyEliaOnly:
                        eliaOnly++;
                        break;
                    case ExtractionLisaState.BrokerPreD0Paused:
                        brokerPreD0++;
                        break;
                    default:
                        errors++;
                        break;
                }
            }

            if (TxtExtFilterAllCount != null)
            {
                TxtExtFilterAllCount.Text = $"Tous ({total})";
            }
            if (TxtExtFilterActiveCount != null)
            {
                TxtExtFilterActiveCount.Text = $"Actifs LISA ({activeLisa})";
            }
            if (TxtExtFilterEliaOnlyCount != null)
            {
                TxtExtFilterEliaOnlyCount.Text = $"ELIA seul (Non actifs) ({eliaOnly})";
            }
            if (TxtExtFilterBrokerPreD0Count != null)
            {
                TxtExtFilterBrokerPreD0Count.Text = $"Broker Pré-D0 ({brokerPreD0})";
            }
            if (TxtExtFilterErrorsCount != null)
            {
                TxtExtFilterErrorsCount.Text = $"Erreurs / Introuvables ({errors})";
            }

            (string bridgeEnv, List<ExtractionItem> envEliaOnly, List<ExtractionItem> envBrokerPreD0) =
                ResolveActionableNonActiveItemsForBridge();
            int actionableCount = envEliaOnly.Count + envBrokerPreD0.Count;

            if (TxtSendNonActiveBtnLabel != null)
            {
                TxtSendNonActiveBtnLabel.Text = actionableCount > 0
                    ? $"Envoyer les Non-Actifs vers Activation ({actionableCount} · {bridgeEnv})"
                    : "Envoyer les Non-Actifs vers Activation (0)";
            }

            if (BtnSendNonActiveToAct != null)
            {
                BtnSendNonActiveToAct.IsEnabled = !_isExtractionRunning && actionableCount > 0;
            }
        }

        private (string TargetEnv, List<ExtractionItem> EliaOnlyItems, List<ExtractionItem> BrokerPreD0Items)
            ResolveActionableNonActiveItemsForBridge()
        {
            string selectedEnv = SelectedEnvironmentCode;

            List<ExtractionItem> selectedElia = ExtractionHistory
                .Where(i => string.Equals(i.Env, selectedEnv, StringComparison.OrdinalIgnoreCase) &&
                            i.EffectiveLisaState == ExtractionLisaState.ReadyEliaOnly)
                .OrderBy(i => i.RowSortOrder)
                .ToList();

            List<ExtractionItem> selectedBrokerPreD0 = ExtractionHistory
                .Where(i => string.Equals(i.Env, selectedEnv, StringComparison.OrdinalIgnoreCase) &&
                            i.EffectiveLisaState == ExtractionLisaState.BrokerPreD0Paused)
                .OrderBy(i => i.RowSortOrder)
                .ToList();

            if (selectedElia.Count > 0 || selectedBrokerPreD0.Count > 0)
            {
                return (selectedEnv, selectedElia, selectedBrokerPreD0);
            }

            string alternateEnv = selectedEnv == "D000" ? "Q000" : "D000";
            List<ExtractionItem> altElia = ExtractionHistory
                .Where(i => string.Equals(i.Env, alternateEnv, StringComparison.OrdinalIgnoreCase) &&
                            i.EffectiveLisaState == ExtractionLisaState.ReadyEliaOnly)
                .OrderBy(i => i.RowSortOrder)
                .ToList();

            List<ExtractionItem> altBrokerPreD0 = ExtractionHistory
                .Where(i => string.Equals(i.Env, alternateEnv, StringComparison.OrdinalIgnoreCase) &&
                            i.EffectiveLisaState == ExtractionLisaState.BrokerPreD0Paused)
                .OrderBy(i => i.RowSortOrder)
                .ToList();

            if (altElia.Count > 0 || altBrokerPreD0.Count > 0)
            {
                return (alternateEnv, altElia, altBrokerPreD0);
            }

            return (selectedEnv, selectedElia, selectedBrokerPreD0);
        }

        // =============================================================
        // PASSERELLE SÉCURISÉE « ENVOYER LES NON-ACTIFS VERS ACTIVATION »
        // =============================================================

        private async void BtnSendNonActiveToAct_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            (string targetEnv, List<ExtractionItem> eliaOnlyItems, List<ExtractionItem> brokerPreD0Items) =
                ResolveActionableNonActiveItemsForBridge();

            if (eliaOnlyItems.Count == 0 && brokerPreD0Items.Count == 0)
            {
                MessageBox.Show(
                    "Aucun contrat non-actif actionnable (PRÊT ELIA SEUL ou BROKER PRÉ-D0) n'est présent dans l'historique d'extraction.",
                    "Envoyer vers Activation",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            await mainWindow.NavigateToActivationWithExtractedNonActiveAsync(
                eliaOnlyItems,
                brokerPreD0Items,
                targetEnv);
        }

        private void UpdateBatchProgressDisplay(
            int processed,
            int total,
            string? currentContract,
            string? status = null,
            string? modeLabel = null)
        {
            _batchProcessedCount = Math.Max(0, processed);
            _batchPlannedCount = Math.Max(0, total);
            string normalizedStatus = string.IsNullOrWhiteSpace(status) ? "RUNNING" : status.Trim().ToUpperInvariant();
            bool isBatch = modeLabel == null || modeLabel.Contains("BATCH", StringComparison.OrdinalIgnoreCase);

            switch (normalizedStatus)
            {
                case "READY":
                    _progressController.Reset(currentContract ?? "Prêt");
                    break;
                case "STARTING":
                    _progressController.Start(currentContract ?? "Initialisation...", _batchPlannedCount, showEta: isBatch);
                    break;
                case "COMPLETED":
                    _progressController.Complete(currentContract ?? "Extraction terminée avec succès.");
                    break;
                case "ELIA_ONLY":
                    _progressController.Complete(currentContract ?? "Extraction terminée (non actif dans LISA).", warning: true);
                    break;
                case "CANCELLED":
                    _progressController.Cancel(currentContract ?? "Extraction annulée par l'utilisateur.");
                    break;
                case "FAILED":
                    _progressController.Fail(currentContract ?? "Échec de l'extraction.");
                    break;
                default:
                    _progressController.Report(_batchProcessedCount, _batchPlannedCount, currentContract ?? "Extraction en cours...");
                    break;
            }
        }

        private static string FormatContractForDisplay(string contract)
        {
            if (string.IsNullOrWhiteSpace(contract))
            {
                return "-";
            }

            string clean = contract.Replace("-", string.Empty).Replace(" ", string.Empty);

            return clean.Length == 12
                ? $"{clean.Substring(0, 3)}-{clean.Substring(3, 7)}-{clean.Substring(10, 2)}"
                : contract;
        }

        // =============================================================
        // DOUBLE-CLIC, COPIE RAPIDE 1 CLIC & MENU CONTEXTUEL
        // =============================================================

        private async void BtnExtRowCopyContract_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not ExtractionItem item || !item.HasCopyableContract)
            {
                return;
            }

            try
            {
                Clipboard.SetDataObject(item.ContractId, true);
                object originalContent = btn.Content;
                btn.Content = "Copié";
                await Task.Delay(1100);
                btn.Content = originalContent;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ExtractionView] Clipboard note: {ex.Message}");
            }
        }

        private void GridExtractionHistory_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source && FindVisualParent<Button>(source) != null)
            {
                return;
            }

            InspectSelectedExtractionItem();
        }

        private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
        {
            while (child != null)
            {
                if (child is T typed)
                {
                    return typed;
                }
                child = VisualTreeHelper.GetParent(child);
            }
            return null;
        }

        private void MenuExtInspect_Click(object sender, RoutedEventArgs e)
        {
            InspectSelectedExtractionItem();
        }

        private void MenuExtLoadSingle_Click(object sender, RoutedEventArgs e)
        {
            if (GridExtractionHistory.SelectedItem is not ExtractionItem selected)
            {
                return;
            }

            string target = selected.HasCopyableContract ? selected.ContractId : selected.Hdmd;
            LoadContractFromExternal(target, !selected.HasCopyableContract, selected.Env);
            TxtExtContract?.Focus();
        }

        private void BtnInspectSelectedExt_Click(object sender, RoutedEventArgs e)
        {
            if (GridExtractionHistory.SelectedItem == null && ExtractionHistory.Count > 0)
            {
                GridExtractionHistory.SelectedIndex = 0;
            }
            InspectSelectedExtractionItem();
        }

        private void BtnCompareLatestExt_Click(object sender, RoutedEventArgs e)
        {
            string? latestFile = null;
            if (Directory.Exists(Settings.OutputDir))
            {
                latestFile = Directory.GetFiles(Settings.OutputDir, "*.csv")
                    .Where(f => !Path.GetFileName(f).StartsWith("Converted_", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(f).StartsWith("ExtractionHistory_", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(f).StartsWith("ActivationHistory_", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(f).StartsWith("ComparisonGrid_", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTime)
                    .FirstOrDefault();
            }

            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                mainWindow.NavigateToComparisonWithLatest(latestFile);
            }
        }

        private void InspectSelectedExtractionItem()
        {
            if (GridExtractionHistory.SelectedItem is not ExtractionItem selected)
            {
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("====================================================================================");
            sb.AppendLine("                    SQL DATA EXTRACTION DIAGNOSTIC REPORT");
            sb.AppendLine("====================================================================================");
            sb.AppendLine("[0. SYNTHÈSE CLASSIFICATION C01 / C05, CANAL & ÉTAT LISA / ELIA]");
            sb.AppendLine($"  • État LISA / ELIA     : {selected.LisaStateBadgeText}  (SCNTT0 ID : {selected.InternalId})");
            if (selected.EffectiveLisaState == ExtractionLisaState.BrokerPreD0Paused)
            {
                sb.AppendLine($"  • Alerte Anti-Doublon  : Preuve pré-D0 = {(string.IsNullOrWhiteSpace(selected.PreD0Evidence) ? "File Broker" : selected.PreD0Evidence)} -> NE JAMAIS RELANCER ADDPRCT (reprendre depuis LI1J04D0).");
            }
            sb.AppendLine($"  • Contrat (3-7-2)      : {selected.ContractId}  |  JCL (9 chiffres / NO_CNT) : {selected.JclContract}");
            sb.AppendLine($"  • Demand ID / ELIA ID  : {selected.DemandDisplay}  /  UCON {selected.Ucon} (Statut ELIA : {selected.DemandStatus})");
            sb.AppendLine($"  • Catégorie Produit    : {selected.CategoryDisplay}  |  Produit ELIA : {selected.ProductCode}  |  Process : {selected.ProcessCode}");
            sb.AppendLine($"  • Produit LISA / C_PROP: {selected.EffectiveLisaProduct}  (TB5LGDR : {selected.LisaProductCode} | C_PROP : {selected.CProp})");
            sb.AppendLine($"  • Canal Distribution   : {selected.ChannelBadgeText} ({selected.BusinessChannel} | Code Canal ELIA : {selected.ChannelCode})");
            sb.AppendLine($"  • Routage Paiement     : BUCP = {selected.Bucp} | CMDPMT = {selected.Cmdpmt} ({selected.RoutingRule})");
            sb.AppendLine($"  • Prime Brute / JCL    : {selected.PremiumDisplay}  ->  AMOUNT = {selected.AmountJcl}");
            sb.AppendLine($"  • Date N (Run Date)    : {selected.RunDate} ({selected.RunDateSource})");
            sb.AppendLine($"  • Date N+2 (Consolid.) : {selected.ConsolidationDate} (LVDQFG01 / VNI LV000GD0.LV.GFCRT0)");
            sb.AppendLine($"  • Fonds / Taux         : {selected.FundsOrRatesHeadline}");
            sb.AppendLine($"  • Détail Taux Garantis : {selected.InterestRatesDisplay}");
            sb.AppendLine($"  • Raison Détection     : {selected.BranchDetectionReason}");
            sb.AppendLine("------------------------------------------------------------------------------------");
            sb.AppendLine("[1. DÉTAILS D'EXTRACTION]");
            sb.AppendLine($"  Excel Row #          : {selected.RowDisplay} ({selected.RowNum})");
            sb.AppendLine($"  Heure Extraction     : {selected.Time}");
            sb.AppendLine($"  Test ID              : {selected.Test}");
            sb.AppendLine($"  Statut Brut          : {selected.Status}");
            sb.AppendLine($"  Environnement        : {selected.Env}");
            sb.AppendLine($"  Tables Extraites     : {selected.TablesExtractedCount}");
            sb.AppendLine($"  Fichier Dump CSV     : {(string.IsNullOrWhiteSpace(selected.FilePath) ? "(Fusionné dans le CSV Batch Output)" : selected.FilePath)}");
            sb.AppendLine("====================================================================================");

            if (!string.IsNullOrWhiteSpace(selected.FilePath) && File.Exists(selected.FilePath))
            {
                sb.AppendLine();
                sb.AppendLine("EXTRACTED SQL TABLES PREVIEW:");
                sb.AppendLine("------------------------------------------------------------------------------------");
                try
                {
                    (List<string> lines, bool truncated) = ExtractContractSectionLines(selected, maxLines: 160);
                    foreach (string line in lines)
                    {
                        sb.AppendLine(line);
                    }

                    if (truncated)
                    {
                        sb.AppendLine("... (Aperçu tronqué à 160 lignes. Ouvrez le fichier CSV pour inspecter l'intégralité des tables.)");
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"[Impossible de lire l'aperçu du fichier CSV : {ex.Message}]");
                }
            }

            string dialogStatus = selected.EffectiveLisaState switch
            {
                ExtractionLisaState.ActiveInLisa => "SUCCESS",
                ExtractionLisaState.NotFoundOrError => "FAILED",
                _ => "WARNING"
            };

            var reportWindow = new DiagnosticReportWindow(
                title: $"Extraction Inspector — {selected.ContractId} ({selected.CategoryDisplay} · {selected.LisaStateBadgeText})",
                subtitle: $"Ligne: {selected.RowDisplay} | Demande: {selected.DemandDisplay} | LISA ID: {selected.InternalId} | Canal: {selected.ChannelBadgeText} | C_PROP: {selected.EffectiveLisaProduct}",
                status: dialogStatus,
                reportContent: sb.ToString(),
                contractReference: selected.ContractId)
            {
                Owner = Window.GetWindow(this)
            };
            reportWindow.ShowDialog();
        }

        private static (List<string> Lines, bool Truncated) ExtractContractSectionLines(
            ExtractionItem selected,
            int maxLines)
        {
            var collected = new List<string>();
            bool truncated = false;
            string cleanSelectedDigits = new string((selected.ContractId ?? string.Empty).Where(char.IsDigit).ToArray());
            string rowMarker = !string.IsNullOrWhiteSpace(selected.RowNum) && selected.RowNum != "-" && selected.RowNum != "Unit" && selected.RowNum != "1"
                ? $"EXCEL ROW: #{selected.RowNum.TrimStart('#')}"
                : string.Empty;

            bool hasGlobalHeaders = false;
            bool insideMatchingSection = false;

            foreach (string line in File.ReadLines(selected.FilePath))
            {
                if (line.StartsWith("### GLOBAL CONTRACT REPORT:", StringComparison.OrdinalIgnoreCase))
                {
                    hasGlobalHeaders = true;
                    if (insideMatchingSection)
                    {
                        break;
                    }

                    string lineDigits = new string(line.Take(95).Where(char.IsDigit).ToArray());
                    bool matchesContract = !string.IsNullOrWhiteSpace(selected.ContractId) &&
                                           line.Contains(selected.ContractId, StringComparison.OrdinalIgnoreCase);
                    bool matchesDigits = cleanSelectedDigits.Length >= 9 &&
                                         lineDigits.Contains(cleanSelectedDigits, StringComparison.Ordinal);
                    bool matchesRow = !string.IsNullOrEmpty(rowMarker) &&
                                      line.Contains(rowMarker, StringComparison.OrdinalIgnoreCase);

                    if (matchesContract || matchesDigits || matchesRow)
                    {
                        insideMatchingSection = true;
                        collected.Add(new string('=', 80));
                        collected.Add(line);
                    }
                    continue;
                }

                if (insideMatchingSection)
                {
                    if (collected.Count >= maxLines)
                    {
                        truncated = true;
                        break;
                    }
                    collected.Add(line);
                }
            }

            if (!hasGlobalHeaders || collected.Count == 0)
            {
                collected.Clear();
                foreach (string line in File.ReadLines(selected.FilePath))
                {
                    if (collected.Count >= maxLines)
                    {
                        truncated = true;
                        break;
                    }
                    collected.Add(line);
                }
            }

            return (collected, truncated);
        }

        private async void MenuExtSendToActivation_Click(object sender, RoutedEventArgs e)
        {
            if (GridExtractionHistory.SelectedItem is not ExtractionItem selected ||
                Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            // Sécurité anti-doublon de prime : un contrat BROKER PRÉ-D0 est routé vers la file de reprise D0 (jamais en Passe 1 !)
            if (selected.EffectiveLisaState == ExtractionLisaState.BrokerPreD0Paused)
            {
                await mainWindow.NavigateToActivationWithExtractedNonActiveAsync(
                    Array.Empty<ExtractionItem>(),
                    new[] { selected },
                    selected.Env);
                return;
            }

            if (selected.EffectiveLisaState == ExtractionLisaState.ReadyEliaOnly)
            {
                await mainWindow.NavigateToActivationWithExtractedNonActiveAsync(
                    new[] { selected },
                    Array.Empty<ExtractionItem>(),
                    selected.Env);
                return;
            }

            string target = selected.HasCopyableContract ? selected.ContractId : selected.Hdmd;
            mainWindow.NavigateToActivationWithContract(target, !selected.HasCopyableContract, selected.Env);
        }

        private void MenuExtCopyContract_Click(object sender, RoutedEventArgs e)
        {
            if (GridExtractionHistory.SelectedItem is ExtractionItem selected &&
                !string.IsNullOrWhiteSpace(selected.ContractId))
            {
                try
                {
                    Clipboard.SetDataObject(selected.ContractId, true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ExtractionView] Copy contract note: {ex.Message}");
                }
            }
        }

        private void MenuExtCopyDemand_Click(object sender, RoutedEventArgs e)
        {
            if (GridExtractionHistory.SelectedItem is ExtractionItem selected &&
                !string.IsNullOrWhiteSpace(selected.Hdmd) &&
                selected.Hdmd != "-")
            {
                try
                {
                    Clipboard.SetDataObject(selected.Hdmd, true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ExtractionView] Copy demand note: {ex.Message}");
                }
            }
        }

        private void MenuExtOpenCsv_Click(object sender, RoutedEventArgs e)
        {
            if (GridExtractionHistory.SelectedItem is ExtractionItem selected &&
                !string.IsNullOrWhiteSpace(selected.FilePath) &&
                File.Exists(selected.FilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Path.GetFullPath(selected.FilePath)}\"")
                {
                    UseShellExecute = true
                });
            }
            else if (Directory.Exists(Settings.OutputDir))
            {
                Process.Start(new ProcessStartInfo(Path.GetFullPath(Settings.OutputDir))
                {
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
        }

        // =============================================================
        // CONTRÔLES DE FICHIERS & BASELINES
        // =============================================================

        private void TxtExtContract_TextChanged(object sender, TextChangedEventArgs e)
        {
            // Saisie unitaire et fichier Batch ont des boutons dédiés indépendants.
        }

        private void TxtExtContract_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && BtnRunSingle?.IsEnabled == true)
            {
                e.Handled = true;
                BtnRunSingle_Click(sender, new RoutedEventArgs());
            }
        }

        private void UpdateBatchExtCsvPath()
        {
            if (_isCustomBatchFileSelected || TxtBatchExtCsv == null)
            {
                return;
            }

            string envLetter = (CmbExtEnv?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "D";
            string channel = (CmbExtChannel?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "C01";
            TxtBatchExtCsv.Text = Settings.GetDefaultTestingExcelPath(channel, envLetter);
        }

        private void BtnUseDefaultQcExtFile_Click(object sender, RoutedEventArgs e)
        {
            _isCustomBatchFileSelected = false;
            if (BtnDefaultQcExt != null)
            {
                BtnDefaultQcExt.Visibility = Visibility.Collapsed;
            }
            UpdateBatchExtCsvPath();
        }

        private void BtnOpenBatchExtFile_Click(object sender, RoutedEventArgs e)
        {
            MainWindow.TryOpenFileDirect(TxtBatchExtCsv?.Text, "Fichier Batch Extraction (Excel / CSV)");
        }

        private void CmbExtEnv_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            UpdateBatchExtCsvPath();
            UpdateHistoryCountersAndBridge();
        }

        private void CmbExtChannel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isViewInitialized)
            {
                return;
            }

            UpdateBatchExtCsvPath();
        }

        private async void BtnPreviewExtFile_Click(object sender, RoutedEventArgs e)
        {
            string filePath = TxtBatchExtCsv?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                MessageBox.Show(
                    "Veuillez sélectionner un fichier Excel ou CSV Batch valide.",
                    "Aperçu du fichier Batch",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                var rows = await ExcelHelper.InspectBatchFileRowsAsync(filePath);
                var sb = new StringBuilder();
                sb.AppendLine("====================================================================================");
                sb.AppendLine("                      EXCEL / CSV BATCH FILE PREVIEW");
                sb.AppendLine("====================================================================================");
                sb.AppendLine($"  File Name        : {Path.GetFileName(filePath)}");
                sb.AppendLine($"  Full Path        : {filePath}");
                sb.AppendLine($"  Valid Contracts  : {rows.Count}");
                sb.AppendLine("------------------------------------------------------------------------------------");
                sb.AppendLine("  Excel Row #   | Identifier (Contract / Demand ID)   | Auto-Type      | Extra Info / Test Label");
                sb.AppendLine("------------------------------------------------------------------------------------");

                foreach (var r in rows)
                {
                    string autoType = ExcelHelper.IsDemandIdInput(r.Identifier) ? "Demand ID" : "Contrat";
                    sb.AppendLine($"  Row {r.RowNumber,-9} | {r.Identifier,-35} | {autoType,-14} | {r.SecondaryInfo}");
                }

                if (rows.Count == 0)
                {
                    sb.AppendLine("  [WARNING] Aucune ligne de contrat ou de Demand ID valide détectée dans ce fichier.");
                }

                sb.AppendLine("====================================================================================");

                var previewWindow = new DiagnosticReportWindow(
                    title: $"Batch File Inspector — {Path.GetFileName(filePath)}",
                    subtitle: $"{rows.Count} ligne(s) valide(s) détectée(s) avec numérotation 1-based exacte d'Excel",
                    status: rows.Count > 0 ? "SUCCESS" : "FAILED",
                    reportContent: sb.ToString(),
                    contractReference: Path.GetFileNameWithoutExtension(filePath))
                {
                    Owner = Window.GetWindow(this)
                };
                previewWindow.ShowDialog();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Impossible d'inspecter le fichier Batch : {ex.Message}",
                    "Erreur d'aperçu",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void BtnAddBaseline_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!Directory.Exists(Settings.OutputDir))
                {
                    MessageBox.Show(
                        "Le dossier Output n'existe pas encore. Lancez d'abord une extraction.",
                        "Information",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                string? latestExtractionFile = Directory.GetFiles(Settings.OutputDir, "*.csv")
                    .Where(f => !Path.GetFileName(f).StartsWith("Converted_", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(f).StartsWith("ExtractionHistory_", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(f).StartsWith("ActivationHistory_", StringComparison.OrdinalIgnoreCase) &&
                                !Path.GetFileName(f).StartsWith("ComparisonGrid_", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTime)
                    .FirstOrDefault();

                if (latestExtractionFile != null)
                {
                    Directory.CreateDirectory(Settings.BaselineDir);

                    string fileName = Path.GetFileName(latestExtractionFile);
                    string destPath = Path.Combine(Settings.BaselineDir, fileName);

                    File.Copy(latestExtractionFile, destPath, overwrite: true);

                    MessageBox.Show(
                        $"La dernière extraction ({fileName}) a été ajoutée aux Baselines avec succès.",
                        "Baseline ajoutée",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show(
                        "Aucun fichier CSV d'extraction n'a été trouvé dans le dossier Output.",
                        "Aucun fichier",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Erreur lors de la copie dans les Baselines : {ex.Message}",
                    "Erreur",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void BtnBrowseExtCsv_Click(object sender, RoutedEventArgs e)
        {
            var openFileDialog = new OpenFileDialog
            {
                Filter = "Data Files (*.csv;*.xls;*.xlsx)|*.csv;*.xls;*.xlsx",
                Title = "Sélectionner un fichier Excel ou CSV contenant les contrats / Demand IDs",
                InitialDirectory = Directory.Exists(Settings.InputDir)
                    ? Path.GetFullPath(Settings.InputDir)
                    : Environment.CurrentDirectory
            };

            if (openFileDialog.ShowDialog() == true)
            {
                _isCustomBatchFileSelected = true;
                TxtBatchExtCsv.Text = openFileDialog.FileName;
                if (BtnDefaultQcExt != null)
                {
                    BtnDefaultQcExt.Visibility = Visibility.Visible;
                }
            }
        }

        public string PrepareCsvFromExcel(string excelFilePath)
        {
            return ExcelHelper.ConvertExcelToCsv(excelFilePath, Settings.OutputDir, "Converted_Ext");
        }

        // =============================================================
        // EXÉCUTION UNITAIRE & BATCH TEMPS RÉEL
        // =============================================================

        private void BtnRunSingle_Click(object sender, RoutedEventArgs e)
        {
            string singleInput = TxtExtContract?.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(singleInput))
            {
                MessageBox.Show(
                    "Veuillez saisir un N° de Contrat ou un Demand ID dans le champ unitaire (ou cliquez sur Extraire Batch pour lancer le fichier Excel).",
                    "Extraction Unitaire",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                TxtExtContract?.Focus();
                return;
            }

            RunSingleExtractionInternal();
        }

        private async void RunSingleExtractionInternal()
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            string? rawInput = TxtExtContract?.Text.Trim();
            bool isDemandId = ExcelHelper.IsDemandIdInput(rawInput);
            string envValue = (CmbExtEnv?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "D";

            if (string.IsNullOrEmpty(rawInput))
            {
                UpdateMainWindowStatus(mainWindow, "Veuillez saisir un N° de Contrat ou Demand ID.", MainWindow.StatusDefaultBrush);
                return;
            }

            IProgress<ExtractionItem> progress = new Progress<ExtractionItem>(UpsertExtractionItemToHistory);

            SetExtractionButtons(running: true);
            UpdateBatchProgressDisplay(
                0,
                58,
                $"{rawInput} — Initialisation de l'extraction SQL ({envValue}000)...",
                "STARTING",
                "EXTRACTION UNITAIRE (ÉTAPES SQL)");

            await mainWindow.RunProcessAsync(async token =>
            {
                try
                {
                    UpdateMainWindowStatus(mainWindow, $"Extraction SQL en cours ({envValue}000) pour {rawInput}...");
                    (ExtractionLisaState outcomeState, string? errorDetail) =
                        await PerformSingleExtractionAsync(rawInput, $"{envValue}000", progress, isDemandId, mainWindow, token);

                    if (token.IsCancellationRequested)
                    {
                        UpdateBatchProgressDisplay(
                            _batchProcessedCount,
                            _batchPlannedCount,
                            $"{rawInput} — Annulé par l'utilisateur.",
                            "CANCELLED",
                            "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                        UpdateMainWindowStatus(mainWindow, "Extraction unitaire arrêtée par l'utilisateur.", MainWindow.StatusDefaultBrush);
                    }
                    else if (outcomeState == ExtractionLisaState.ActiveInLisa)
                    {
                        UpdateBatchProgressDisplay(
                            _batchPlannedCount,
                            _batchPlannedCount,
                            $"{rawInput} — Extraction complète LISA + ELIA terminée (ACTIF LISA).",
                            "COMPLETED",
                            "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                        UpdateMainWindowStatus(mainWindow, $"Extraction unitaire terminée avec succès pour {rawInput} (ACTIF LISA).", MainWindow.StatusDefaultBrush);
                    }
                    else if (outcomeState == ExtractionLisaState.BrokerPreD0Paused)
                    {
                        UpdateBatchProgressDisplay(
                            _batchPlannedCount,
                            _batchPlannedCount,
                            $"{rawInput} — Contrat détecté en BROKER PRÉ-D0 (prime déjà en LISA — relancer depuis D0 uniquement).",
                            "ELIA_ONLY",
                            "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                        UpdateMainWindowStatus(
                            mainWindow,
                            $"Extraction terminée ({rawInput}) : BROKER PRÉ-D0 détecté — ne pas relancer ADDPRCT.",
                            MainWindow.StatusDefaultBrush);
                    }
                    else if (outcomeState == ExtractionLisaState.ReadyEliaOnly)
                    {
                        UpdateBatchProgressDisplay(
                            _batchPlannedCount,
                            _batchPlannedCount,
                            $"{rawInput} — Extraction terminée : PRÊT (ELIA SEUL, absent de LISA).",
                            "ELIA_ONLY",
                            "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                        UpdateMainWindowStatus(
                            mainWindow,
                            $"Extraction terminée ({rawInput}) : PRÊT (ELIA SEUL — contrat non actif dans LISA).",
                            MainWindow.StatusDefaultBrush);
                    }
                    else
                    {
                        string reason = string.IsNullOrWhiteSpace(errorDetail)
                            ? "Contrat / Demand ID introuvable dans LISA et ELIA."
                            : errorDetail;
                        UpdateBatchProgressDisplay(
                            _batchProcessedCount,
                            _batchPlannedCount,
                            $"{rawInput} — Échec : {reason}",
                            "FAILED",
                            "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                        UpdateMainWindowStatus(mainWindow, $"Extraction échouée : {reason}", MainWindow.StatusErrorBrush);
                    }
                }
                catch (OperationCanceledException)
                {
                    UpdateBatchProgressDisplay(
                        _batchProcessedCount,
                        _batchPlannedCount,
                        $"{rawInput} — Annulé par l'utilisateur.",
                        "CANCELLED",
                        "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                    UpdateMainWindowStatus(mainWindow, "Extraction unitaire arrêtée par l'utilisateur.", MainWindow.StatusDefaultBrush);
                    throw;
                }
                catch (Exception ex)
                {
                    UpdateBatchProgressDisplay(
                        _batchProcessedCount,
                        _batchPlannedCount,
                        $"{rawInput} — Échec : {ex.Message}",
                        "FAILED",
                        "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                    throw;
                }
                finally
                {
                    await Dispatcher.InvokeAsync(() => SetExtractionButtons(running: false));
                }
            });
        }

        private async Task<(ExtractionLisaState State, string? ErrorMessage)> PerformSingleExtractionAsync(
            string targetValue,
            string env,
            IProgress<ExtractionItem> progress,
            bool isDemandId,
            MainWindow mainWindow,
            CancellationToken token)
        {
            try
            {
                ExtractionResult result = await _extractionService.PerformExtractionAsync(
                    targetValue,
                    env,
                    true,
                    isDemandId,
                    token,
                    (step, totalSteps, stepMsg) =>
                    {
                        UpdateBatchProgressDisplay(step, totalSteps, stepMsg, "RUNNING", "EXTRACTION UNITAIRE (ÉTAPES SQL)");
                        UpdateMainWindowStatus(mainWindow, stepMsg, MainWindow.StatusDefaultBrush);
                    }).ConfigureAwait(false);

                string resolvedPath = !string.IsNullOrEmpty(result.FilePath) ? result.FilePath : Settings.OutputDir;
                await Dispatcher.InvokeAsync(() => mainWindow.LastGeneratedPath = resolvedPath);

                string resolvedRef = !string.IsNullOrWhiteSpace(result.ContractReference) && result.ContractReference != "Not found"
                    ? result.ContractReference
                    : targetValue;
                string displayContract = FormatContractForDisplay(resolvedRef);

                string finalStatus = result.LisaState switch
                {
                    ExtractionLisaState.ActiveInLisa => "OK",
                    ExtractionLisaState.BrokerPreD0Paused => "BROKER PRE-D0",
                    ExtractionLisaState.ReadyEliaOnly => "ELIA ONLY",
                    _ => "KO"
                };

                progress.Report(new ExtractionItem
                {
                    RowNum = "Unit",
                    RowSortOrder = 999999,
                    Env = env,
                    ContractId = displayContract,
                    JclContract = string.IsNullOrWhiteSpace(result.JclContract) ? "-" : result.JclContract,
                    InternalId = result.InternalId,
                    LisaScnttStateCode = result.LisaScnttStateCode,
                    Product = string.IsNullOrWhiteSpace(result.ProductCode) ? env : result.ProductCode,
                    ProductCode = string.IsNullOrWhiteSpace(result.ProductCode) ? "-" : result.ProductCode,
                    LisaProductCode = string.IsNullOrWhiteSpace(result.LisaProductCode) ? "-" : result.LisaProductCode,
                    CProp = string.IsNullOrWhiteSpace(result.CProp) ? "-" : result.CProp,
                    InterestRates = result.InterestRates ?? new List<InterestRatePeriod>(),
                    InterestRatesSummary = string.IsNullOrWhiteSpace(result.InterestRatesSummary) ? "-" : result.InterestRatesSummary,
                    ProcessCode = string.IsNullOrWhiteSpace(result.ProcessCode) ? "-" : result.ProcessCode,
                    ChannelCode = string.IsNullOrWhiteSpace(result.ChannelCode) ? "-" : result.ChannelCode,
                    BusinessChannel = string.IsNullOrWhiteSpace(result.BusinessChannel) ? "-" : result.BusinessChannel,
                    DistributionChannel = result.DistributionChannel,
                    ProductCategory = result.ProductCategory,
                    LisaState = result.LisaState,
                    HasPreD0LisaBillingRows = result.HasPreD0LisaBillingRows,
                    IsInBrokerPendingQueue = result.IsInBrokerPendingQueue,
                    PreD0Evidence = result.PreD0Evidence,
                    Bucp = string.IsNullOrWhiteSpace(result.Bucp) ? "-" : result.Bucp,
                    Cmdpmt = string.IsNullOrWhiteSpace(result.Cmdpmt) ? "-" : result.Cmdpmt,
                    RoutingRule = string.IsNullOrWhiteSpace(result.RoutingRule) ? "-" : result.RoutingRule,
                    RunDate = string.IsNullOrWhiteSpace(result.RunDate) ? "-" : result.RunDate,
                    RunDateSource = string.IsNullOrWhiteSpace(result.RunDateSource) ? "-" : result.RunDateSource,
                    ConsolidationDate = string.IsNullOrWhiteSpace(result.ConsolidationDate) ? "-" : result.ConsolidationDate,
                    AmountJcl = string.IsNullOrWhiteSpace(result.AmountJcl) ? "-" : result.AmountJcl,
                    BranchDetectionReason = string.IsNullOrWhiteSpace(result.BranchDetectionReason) ? "-" : result.BranchDetectionReason,
                    DemandStatus = string.IsNullOrWhiteSpace(result.DemandStatus) ? "-" : result.DemandStatus,
                    ResolvedFunds = result.ResolvedFunds ?? new List<string>(),
                    LisaMovementState = result.LisaMovementState,
                    LatestVniSummary = result.LatestVniSummary,
                    FundsSummary = string.IsNullOrWhiteSpace(result.FundsSummary) ? "-" : result.FundsSummary,
                    IsBranch23 = result.IsBranch23,
                    Premium = string.IsNullOrWhiteSpace(result.Premium) ? "0" : result.Premium,
                    Ucon = result.UconId,
                    Hdmd = result.DemandId,
                    Time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Test = "UNIT",
                    Status = finalStatus,
                    TablesExtractedCount = result.TablesExtractedCount,
                    FilePath = result.FilePath
                });

                return (result.LisaState, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                progress.Report(new ExtractionItem
                {
                    RowNum = "Unit",
                    RowSortOrder = 999999,
                    Env = env,
                    ContractId = targetValue,
                    JclContract = "-",
                    InternalId = "Error",
                    Product = env,
                    ProductCode = "-",
                    LisaProductCode = "-",
                    CProp = "-",
                    InterestRatesSummary = "-",
                    ProcessCode = "-",
                    ChannelCode = "-",
                    BusinessChannel = "-",
                    LisaState = ExtractionLisaState.NotFoundOrError,
                    Bucp = "-",
                    Cmdpmt = "-",
                    FundsSummary = "-",
                    IsBranch23 = false,
                    Premium = "0",
                    Ucon = "N/A",
                    Hdmd = "N/A",
                    Time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Test = "UNIT",
                    Status = "KO",
                    ErrorMessage = ex.Message,
                    FilePath = string.Empty
                });
                return (ExtractionLisaState.NotFoundOrError, ex.Message);
            }
        }

        private async void BtnRunBatch_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is not MainWindow mainWindow)
            {
                return;
            }

            string? filePath = TxtBatchExtCsv?.Text.Trim();
            const bool isDemandId = true;
            string envValue = (CmbExtEnv?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "D";

            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                MessageBox.Show(
                    $"Le fichier Batch Excel/CSV sélectionné est introuvable ou inaccessible :\n\n{filePath}\n\nVérifiez le chemin ou la connexion VPN, ou cliquez sur Parcourir.",
                    "Fichier Batch introuvable",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var batchService = new BatchExtractionService(_extractionService);
            var batchItemsCreated = new List<ExtractionItem>();

            SetExtractionButtons(running: true);
            UpdateBatchProgressDisplay(0, 0, $"Lecture directe du fichier {Path.GetFileName(filePath)}...", "STARTING", "BATCH");

            IProgress<BatchProgressInfo> progress = new Progress<BatchProgressInfo>(info =>
            {
                if (string.Equals(info.Status, "STARTING", StringComparison.OrdinalIgnoreCase))
                {
                    _batchPlannedCount = info.TotalItems;
                    _batchProcessedCount = 0;
                    _progressController.Report(
                        0,
                        Math.Max(1, info.TotalItems),
                        $"Extraction parallèle lancée ({info.TotalItems} contrat(s) dans {Path.GetFileName(filePath)})...",
                        showEta: true,
                        processedDisplay: "0",
                        plannedDisplay: info.TotalItems.ToString(CultureInfo.InvariantCulture));
                    return;
                }

                if (string.Equals(info.Status, "SUBSTEP", StringComparison.OrdinalIgnoreCase))
                {
                    _batchPlannedCount = Math.Max(_batchPlannedCount, info.TotalItems);
                    _batchProcessedCount = Math.Max(_batchProcessedCount, info.CurrentItem);
                    _progressController.Report(
                        info.EffectiveCompletedItems,
                        Math.Max(1, _batchPlannedCount),
                        string.IsNullOrWhiteSpace(info.StatusMessage)
                            ? $"Ligne #{info.RowNum} : {info.ContractId}..."
                            : $"Ligne #{info.RowNum} : {info.StatusMessage}",
                        showEta: true,
                        processedDisplay: _batchProcessedCount.ToString(CultureInfo.InvariantCulture),
                        plannedDisplay: _batchPlannedCount.ToString(CultureInfo.InvariantCulture));
                    return;
                }

                _batchProcessedCount = info.CurrentItem;
                _batchPlannedCount = info.TotalItems;
                _progressController.Report(
                    info.CurrentItem,
                    Math.Max(1, info.TotalItems),
                    $"Ligne #{info.RowNum} : {info.ContractId} ({info.BranchDisplay})",
                    showEta: true,
                    processedDisplay: info.CurrentItem.ToString(CultureInfo.InvariantCulture),
                    plannedDisplay: info.TotalItems.ToString(CultureInfo.InvariantCulture));

                mainWindow.TxtStatus.Text =
                    $"Extraction Batch : {info.CurrentItem}/{info.TotalItems} | Ligne #{info.RowNum} | {info.ContractId} ({info.BranchDisplay})";

                string status = info.LisaState switch
                {
                    ExtractionLisaState.ActiveInLisa => "OK",
                    ExtractionLisaState.BrokerPreD0Paused => "BROKER PRE-D0",
                    ExtractionLisaState.ReadyEliaOnly => "ELIA ONLY",
                    _ => "KO"
                };

                var item = new ExtractionItem
                {
                    RowNum = info.RowNum.ToString(CultureInfo.InvariantCulture),
                    RowSortOrder = info.RowNum > 0 ? info.RowNum : 999999,
                    Env = string.IsNullOrWhiteSpace(info.Environment) ? $"{envValue}000" : info.Environment,
                    ContractId = FormatContractForDisplay(info.ContractId),
                    JclContract = string.IsNullOrWhiteSpace(info.JclContract) ? "-" : info.JclContract,
                    InternalId = info.InternalId,
                    LisaScnttStateCode = info.LisaScnttStateCode,
                    Product = string.IsNullOrWhiteSpace(info.ProductCode) ? info.Product : info.ProductCode,
                    ProductCode = string.IsNullOrWhiteSpace(info.ProductCode) ? "-" : info.ProductCode,
                    LisaProductCode = string.IsNullOrWhiteSpace(info.LisaProductCode) ? "-" : info.LisaProductCode,
                    CProp = string.IsNullOrWhiteSpace(info.CProp) ? "-" : info.CProp,
                    InterestRates = info.InterestRates ?? new List<InterestRatePeriod>(),
                    InterestRatesSummary = string.IsNullOrWhiteSpace(info.InterestRatesSummary) ? "-" : info.InterestRatesSummary,
                    ProcessCode = string.IsNullOrWhiteSpace(info.ProcessCode) ? "-" : info.ProcessCode,
                    ChannelCode = string.IsNullOrWhiteSpace(info.ChannelCode) ? "-" : info.ChannelCode,
                    BusinessChannel = string.IsNullOrWhiteSpace(info.BusinessChannel) ? "-" : info.BusinessChannel,
                    DistributionChannel = info.DistributionChannel,
                    ProductCategory = info.ProductCategory,
                    LisaState = info.LisaState,
                    HasPreD0LisaBillingRows = info.HasPreD0LisaBillingRows,
                    IsInBrokerPendingQueue = info.IsInBrokerPendingQueue,
                    PreD0Evidence = info.PreD0Evidence,
                    Bucp = string.IsNullOrWhiteSpace(info.Bucp) ? "-" : info.Bucp,
                    Cmdpmt = string.IsNullOrWhiteSpace(info.Cmdpmt) ? "-" : info.Cmdpmt,
                    RoutingRule = string.IsNullOrWhiteSpace(info.RoutingRule) ? "-" : info.RoutingRule,
                    RunDate = string.IsNullOrWhiteSpace(info.RunDate) ? "-" : info.RunDate,
                    RunDateSource = string.IsNullOrWhiteSpace(info.RunDateSource) ? "-" : info.RunDateSource,
                    ConsolidationDate = string.IsNullOrWhiteSpace(info.ConsolidationDate) ? "-" : info.ConsolidationDate,
                    AmountJcl = string.IsNullOrWhiteSpace(info.AmountJcl) ? "-" : info.AmountJcl,
                    BranchDetectionReason = string.IsNullOrWhiteSpace(info.BranchDetectionReason) ? "-" : info.BranchDetectionReason,
                    DemandStatus = string.IsNullOrWhiteSpace(info.DemandStatus) ? "-" : info.DemandStatus,
                    ResolvedFunds = info.ResolvedFunds ?? new List<string>(),
                    LisaMovementState = info.LisaMovementState,
                    LatestVniSummary = info.LatestVniSummary,
                    FundsSummary = string.IsNullOrWhiteSpace(info.FundsSummary) ? "-" : info.FundsSummary,
                    IsBranch23 = info.IsBranch23,
                    Premium = info.Premium,
                    Ucon = info.UconId,
                    Hdmd = info.DemandId,
                    Time = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Test = string.IsNullOrWhiteSpace(info.TestId) ? $"Test{info.CurrentItem}" : info.TestId,
                    Status = status,
                    ErrorMessage = string.Equals(info.Status, "KO", StringComparison.OrdinalIgnoreCase) ? info.StatusMessage : string.Empty,
                    TablesExtractedCount = info.TablesExtractedCount,
                    FilePath = info.FilePath
                };

                batchItemsCreated.Add(item);
                UpsertExtractionItemToHistory(item);
            });

            await mainWindow.RunProcessAsync(async token =>
            {
                try
                {
                    UpdateMainWindowStatus(mainWindow, $"Extraction Batch directe depuis {Path.GetFileName(filePath)} ({envValue}000)...");

                    string mergedFilePath = await batchService
                        .PerformBatchExtractionAsync(filePath, $"{envValue}000", progress.Report, isDemandId, token)
                        .ConfigureAwait(false);

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(mergedFilePath) && File.Exists(mergedFilePath))
                        {
                            foreach (ExtractionItem created in batchItemsCreated)
                            {
                                ExtractionItem? match = FindMatchingExtractionItem(created) ?? created;
                                match.FilePath = mergedFilePath;
                            }
                            mainWindow.LastGeneratedPath = mergedFilePath;
                        }
                        else
                        {
                            mainWindow.LastGeneratedPath = Settings.OutputDir;
                        }
                    });

                    if (token.IsCancellationRequested)
                    {
                        UpdateBatchProgressDisplay(
                            _batchProcessedCount,
                            _batchPlannedCount,
                            $"Batch arrêté ({_batchProcessedCount}/{_batchPlannedCount}) — Snapshot partiel sauvegardé : {Path.GetFileName(mergedFilePath)}",
                            "CANCELLED",
                            "BATCH");
                        UpdateMainWindowStatus(
                            mainWindow,
                            $"Extraction Batch arrêtée. Snapshot partiel généré : {Path.GetFileName(mergedFilePath)}",
                            MainWindow.StatusDefaultBrush);
                    }
                    else
                    {
                        UpdateBatchProgressDisplay(
                            _batchPlannedCount,
                            _batchPlannedCount,
                            $"Batch terminé ({_batchPlannedCount}/{_batchPlannedCount}) — Fichier : {Path.GetFileName(mergedFilePath)}",
                            "COMPLETED",
                            "BATCH");
                        UpdateMainWindowStatus(
                            mainWindow,
                            $"Extraction Batch terminée. Snapshot généré : {Path.GetFileName(mergedFilePath)}",
                            MainWindow.StatusDefaultBrush);
                    }
                }
                catch (OperationCanceledException)
                {
                    UpdateBatchProgressDisplay(
                        _batchProcessedCount,
                        _batchPlannedCount,
                        "Extraction Batch annulée par l'utilisateur.",
                        "CANCELLED",
                        "BATCH");
                    UpdateMainWindowStatus(mainWindow, "Extraction Batch arrêtée par l'utilisateur.", MainWindow.StatusDefaultBrush);
                    throw;
                }
                catch (Exception ex)
                {
                    UpdateBatchProgressDisplay(
                        _batchProcessedCount,
                        _batchPlannedCount,
                        $"Erreur Batch : {ex.Message}",
                        "FAILED",
                        "BATCH");
                    UpdateMainWindowStatus(mainWindow, $"Erreur Batch : {ex.Message}", MainWindow.StatusErrorBrush);
                    throw;
                }
                finally
                {
                    await Dispatcher.InvokeAsync(() => SetExtractionButtons(running: false));
                }
            });
        }

        private void SetExtractionButtons(bool running)
        {
            _isExtractionRunning = running;

            if (BtnCancelSingleExt != null) BtnCancelSingleExt.IsEnabled = running;
            if (BtnRunSingle != null) BtnRunSingle.IsEnabled = !running;
            if (BtnRunBatchExt != null) BtnRunBatchExt.IsEnabled = !running;
            if (BtnBrowseExtCsv != null) BtnBrowseExtCsv.IsEnabled = !running;
            if (BtnPreviewBatchExt != null) BtnPreviewBatchExt.IsEnabled = !running;
            if (BtnDefaultQcExt != null) BtnDefaultQcExt.IsEnabled = !running;
            if (BtnClearHistory != null) BtnClearHistory.IsEnabled = !running;
            if (CmbExtEnv != null) CmbExtEnv.IsEnabled = !running;
            if (CmbExtChannel != null) CmbExtChannel.IsEnabled = !running;

            UpdateHistoryCountersAndBridge();
        }

        private void BtnClearHistory_Click(object sender, RoutedEventArgs e)
        {
            ExtractionHistory.Clear();
            _batchPlannedCount = 0;
            _batchProcessedCount = 0;
            UpdateHistoryCountersAndBridge();
            UpdateBatchProgressDisplay(0, 0, null, "READY");
        }

        private void UpdateMainWindowStatus(MainWindow mainWindow, string text, Brush? color = null)
        {
            if (Dispatcher.CheckAccess())
            {
                mainWindow.TxtStatus.Text = text;
                mainWindow.TxtStatus.Foreground = color ?? Brushes.Black;
                return;
            }

            Dispatcher.InvokeAsync(() =>
            {
                mainWindow.TxtStatus.Text = text;
                mainWindow.TxtStatus.Foreground = color ?? Brushes.Black;
            }, DispatcherPriority.Background);
        }
    }
}
