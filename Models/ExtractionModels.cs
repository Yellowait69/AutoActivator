using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

namespace AutoActivator.Models
{
    /// <summary>
    /// État métier précis d'un contrat lors d'une Extraction SQL LISA / ELIA.
    /// </summary>
    public enum ExtractionLisaState
    {
        /// <summary>
        /// Contrat absent d'ELIA et de LISA, ou erreur SQL lors de l'extraction.
        /// </summary>
        NotFoundOrError = 0,

        /// <summary>
        /// Trouvé dans ELIA, absent de LV.SCNTT0 et sans trace pré-D0 : prêt pour activation Passe 1.
        /// </summary>
        ReadyEliaOnly = 1,

        /// <summary>
        /// Absent de LV.SCNTT0, canal Broker, et déjà passé en pré-D0 (présent dans LV.PRCTT0/PECHT0/PRIST0
        /// ou enregistré dans BrokerPendingQueueService pour cet environnement) : ne jamais relancer ADDPRCT.
        /// </summary>
        BrokerPreD0Paused = 2,

        /// <summary>
        /// Présent dans LV.SCNTT0 (actif État 4, ou autre état explicite précisé dans LisaScnttStateCode).
        /// </summary>
        ActiveInLisa = 3
    }

    /// <summary>
    /// Une période de taux issue de FJ1.TB5LGDR.
    /// Les taux sont conservés sous leur forme SQL décimale
    /// (ex. 0.03250 = 3,25 %).
    /// </summary>
    public sealed class InterestRatePeriod
    {
        public string LisaProductCode { get; set; } = "-";
        public string CProp { get; set; } = "-";

        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }

        public decimal? TariffRate { get; set; }
        public decimal? ClientRate { get; set; }

        public string PeriodDisplay =>
            $"{(StartDate.HasValue ? StartDate.Value.ToString("dd/MM/yyyy") : "-")} -> " +
            $"{(EndDate.HasValue ? EndDate.Value.ToString("dd/MM/yyyy") : "-")}";

        public string TariffRateDisplay => FormatRate(TariffRate);

        public string ClientRateDisplay => FormatRate(ClientRate);

        public string CompactRatePairDisplay =>
            $"Client {ClientRateDisplay} · Tarif. {TariffRateDisplay}";

        public string Display =>
            $"{PeriodDisplay} · " +
            $"Tarifaire {TariffRateDisplay} · " +
            $"Client {ClientRateDisplay}";

        private static string FormatRate(decimal? value)
        {
            if (!value.HasValue)
            {
                return "-";
            }

            return (value.Value * 100m)
                       .ToString(
                           "0.00",
                           CultureInfo.GetCultureInfo("fr-BE"))
                   + " %";
        }
    }

    /// <summary>
    /// Résultat complet de l'extraction SQL (LISA + ELIA + VNI Fonds + diagnostic pré-D0) d'un contrat.
    /// </summary>
    public sealed class ExtractionResult
    {
        private string _branchDisplay = string.Empty;

        public string FilePath { get; set; } = string.Empty;
        public string StatusMessage { get; set; } = string.Empty;

        public string InternalId { get; set; } = "Not found";
        public string LisaScnttStateCode { get; set; } = string.Empty;
        public string UconId { get; set; } = "Not found";
        public string DemandId { get; set; } = "Not found";

        public string LisaContent { get; set; } = string.Empty;
        public string EliaContent { get; set; } = string.Empty;

        public string Premium { get; set; } = "0";

        public string ContractReference { get; set; } = string.Empty;
        public string JclContract { get; set; } = "-";

        public string ProductCode { get; set; } = string.Empty;

        /// <summary>
        /// Produit LISA issu notamment de TB5LGDR.IT5LGDRLPRD (ex: AP66G51).
        /// </summary>
        public string LisaProductCode { get; set; } = "-";

        /// <summary>
        /// C_PROP du contrat issu de LV.PCONT0 / LV.SWBGT0 (ex: AP66G51).
        /// </summary>
        public string CProp { get; set; } = "-";

        public List<InterestRatePeriod> InterestRates { get; set; } = new();

        public string InterestRatesSummary { get; set; } = "-";

        public string ProcessCode { get; set; } = string.Empty;
        public string ChannelCode { get; set; } = string.Empty;
        public string BusinessChannel { get; set; } = string.Empty;

        public DistributionChannel DistributionChannel { get; set; } = DistributionChannel.Unknown;
        public ContractProductCategory ProductCategory { get; set; } = ContractProductCategory.Unknown;
        public ExtractionLisaState LisaState { get; set; } = ExtractionLisaState.NotFoundOrError;

        public bool HasPreD0LisaBillingRows { get; set; }
        public bool IsInBrokerPendingQueue { get; set; }
        public string PreD0Evidence { get; set; } = string.Empty;

        public string Bucp { get; set; } = "-";
        public string Cmdpmt { get; set; } = "-";
        public string RoutingRule { get; set; } = "-";

        public string RunDate { get; set; } = "-";
        public string RunDateSource { get; set; } = "-";
        public string ConsolidationDate { get; set; } = "-";

        public string AmountJcl { get; set; } = "-";

        public string BranchDetectionReason { get; set; } = "-";
        public string DemandStatus { get; set; } = string.Empty;

        public int FundFeatureCount { get; set; }
        public List<string> ResolvedFunds { get; set; } = new();
        public string LisaMovementState { get; set; } = string.Empty;
        public string LatestVniSummary { get; set; } = string.Empty;

        public string FundsSummary { get; set; } = "-";

        public bool IsBranch23 { get; set; }

        public bool IsActivated { get; set; }

        public string BranchDisplay
        {
            get =>
                !string.IsNullOrWhiteSpace(_branchDisplay)
                    ? _branchDisplay
                    : ProductCategory != ContractProductCategory.Unknown
                        ? ProductCategory.ToDisplayBadge(ProcessCode)
                        : (IsBranch23 ? "Branche 23" : "Branche 21");

            set => _branchDisplay = value ?? string.Empty;
        }

        public int TablesExtractedCount { get; set; }
    }

    /// <summary>
    /// Événement de progression émis lors d'un batch d'extraction ou d'activation.
    /// </summary>
    public sealed class BatchProgressInfo
    {
        private string _branchDisplay = string.Empty;

        public int RowNum { get; set; }

        public string Environment { get; set; } = string.Empty;
        public string TestId { get; set; } = string.Empty;

        public string ContractId { get; set; } = string.Empty;
        public string JclContract { get; set; } = "-";

        public string InternalId { get; set; } = string.Empty;
        public string LisaScnttStateCode { get; set; } = string.Empty;

        public string Product { get; set; } = string.Empty;
        public string ProductCode { get; set; } = string.Empty;

        public string LisaProductCode { get; set; } = "-";

        public string CProp { get; set; } = "-";

        public List<InterestRatePeriod> InterestRates { get; set; } = new();

        public string InterestRatesSummary { get; set; } = "-";

        public string Premium { get; set; } = "0";

        public string UconId { get; set; } = string.Empty;
        public string DemandId { get; set; } = string.Empty;

        public string ProcessCode { get; set; } = string.Empty;
        public string ChannelCode { get; set; } = string.Empty;

        public string BusinessChannel { get; set; } = string.Empty;

        public DistributionChannel DistributionChannel { get; set; } = DistributionChannel.Unknown;
        public ContractProductCategory ProductCategory { get; set; } = ContractProductCategory.Unknown;
        public ExtractionLisaState LisaState { get; set; } = ExtractionLisaState.NotFoundOrError;

        public bool HasPreD0LisaBillingRows { get; set; }
        public bool IsInBrokerPendingQueue { get; set; }
        public string PreD0Evidence { get; set; } = string.Empty;

        public string DemandStatus { get; set; } = string.Empty;

        public string Bucp { get; set; } = string.Empty;
        public string Cmdpmt { get; set; } = string.Empty;

        public string RoutingRule { get; set; } = "-";

        public string RunDate { get; set; } = string.Empty;
        public string RunDateSource { get; set; } = "-";
        public string ConsolidationDate { get; set; } = "-";

        public string AmountJcl { get; set; } = "-";

        public string BranchDetectionReason { get; set; } = "-";

        public int FundFeatureCount { get; set; }
        public List<string> ResolvedFunds { get; set; } = new();
        public string LisaMovementState { get; set; } = string.Empty;
        public string LatestVniSummary { get; set; } = string.Empty;

        public string FundsSummary { get; set; } = "-";

        public bool IsBranch23 { get; set; }

        public bool IsActivated { get; set; }

        public string BranchDisplay
        {
            get =>
                !string.IsNullOrWhiteSpace(_branchDisplay)
                    ? _branchDisplay
                    : ProductCategory != ContractProductCategory.Unknown
                        ? ProductCategory.ToDisplayBadge(ProcessCode)
                        : (IsBranch23 ? "Branche 23" : "Branche 21");

            set => _branchDisplay = value ?? string.Empty;
        }

        public string FilePath { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public string StatusMessage { get; set; } = string.Empty;

        public int CurrentItem { get; set; }

        public int TotalItems { get; set; }

        public double IntraItemFraction { get; set; }

        public int TablesExtractedCount { get; set; }

        public double EffectiveCompletedItems =>
            Math.Min(
                TotalItems,
                CurrentItem +
                Math.Clamp(
                    IntraItemFraction,
                    0.0,
                    0.99));

        public double ProgressPercentage =>
            TotalItems <= 0
                ? 0.0
                : Math.Round(
                    EffectiveCompletedItems /
                    TotalItems *
                    100.0,
                    1);
    }

    /// <summary>
    /// Modèle réactif d'une ligne du DataGrid 9 colonnes denses d'Extraction (ExtractionView).
    /// Supporte le tri numérique strict par ligne Excel (#1..#N), le groupement optionnel par Produit LISA,
    /// la colonne adaptative Fonds / Taux et le diagnostic d'état ACTIF LISA / BROKER PRÉ-D0 / PRÊT (ELIA SEUL) / INTROUVABLE.
    /// </summary>
    public sealed class ExtractionItem : INotifyPropertyChanged
    {
        private int _rowSortOrder = 999999;
        private string _rowNum = "-";
        private string _env = string.Empty;
        private string _contractId = string.Empty;
        private string _jclContract = "-";
        private string _internalId = string.Empty;
        private string _lisaScnttStateCode = string.Empty;
        private string _product = string.Empty;
        private string _productCode = "-";
        private string _lisaProductCode = "-";
        private string _cProp = "-";
        private List<InterestRatePeriod> _interestRates = new();
        private string _interestRatesSummary = "-";
        private string _processCode = "-";
        private string _channelCode = "-";
        private string _businessChannel = "-";
        private DistributionChannel _distributionChannel = DistributionChannel.Unknown;
        private ContractProductCategory _productCategory = ContractProductCategory.Unknown;
        private ExtractionLisaState _lisaState = ExtractionLisaState.NotFoundOrError;
        private bool _hasPreD0LisaBillingRows;
        private bool _isInBrokerPendingQueue;
        private string _preD0Evidence = string.Empty;
        private string _bucp = "-";
        private string _cmdpmt = "-";
        private string _routingRule = "-";
        private string _runDate = "-";
        private string _runDateSource = "-";
        private string _consolidationDate = "-";
        private string _amountJcl = "-";
        private string _branchDetectionReason = "-";
        private string _demandStatus = "-";
        private List<string> _resolvedFunds = new();
        private string _lisaMovementState = string.Empty;
        private string _latestVniSummary = string.Empty;
        private string _fundsSummary = "-";
        private bool _isBranch23;
        private string _branchDisplay = string.Empty;
        private string _premium = "0";
        private string _ucon = string.Empty;
        private string _hdmd = string.Empty;
        private string _time = string.Empty;
        private string _test = string.Empty;
        private string _status = "OK";
        private string _errorMessage = string.Empty;
        private int _tablesExtractedCount;
        private string _filePath = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public int RowSortOrder
        {
            get => _rowSortOrder;
            set
            {
                if (SetField(ref _rowSortOrder, value))
                {
                    OnPropertyChanged(nameof(RowDisplay));
                }
            }
        }

        public string RowNum
        {
            get => _rowNum;
            set
            {
                string safe = value ?? "-";
                if (SetField(ref _rowNum, safe))
                {
                    int parsed = ParseRowOrder(safe);
                    if (_rowSortOrder != parsed)
                    {
                        _rowSortOrder = parsed;
                        OnPropertyChanged(nameof(RowSortOrder));
                    }
                    OnPropertyChanged(nameof(RowDisplay));
                }
            }
        }

        public string RowDisplay =>
            _rowSortOrder is > 0 and < 999999
                ? "#" + _rowSortOrder.ToString(CultureInfo.InvariantCulture)
                : (string.IsNullOrWhiteSpace(_rowNum) || _rowNum == "0" ? "Unit" : _rowNum);

        public string Env
        {
            get => _env;
            set
            {
                if (SetField(ref _env, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(ContractTooltip));
                    OnPropertyChanged(nameof(SynthesisTooltip));
                }
            }
        }

        public string ContractId
        {
            get => _contractId;
            set
            {
                if (SetField(ref _contractId, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasCopyableContract));
                    OnPropertyChanged(nameof(ContractTooltip));
                }
            }
        }

        public string JclContract
        {
            get => _jclContract;
            set
            {
                if (SetField(ref _jclContract, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ContractTooltip));
                }
            }
        }

        public string InternalId
        {
            get => _internalId;
            set
            {
                if (SetField(ref _internalId, value ?? string.Empty))
                {
                    RaiseStateProperties();
                    OnPropertyChanged(nameof(ContractTooltip));
                }
            }
        }

        public string LisaScnttStateCode
        {
            get => _lisaScnttStateCode;
            set
            {
                if (SetField(ref _lisaScnttStateCode, value ?? string.Empty))
                {
                    RaiseStateProperties();
                }
            }
        }

        public string Product
        {
            get => _product;
            set => SetField(ref _product, value ?? string.Empty);
        }

        public string ProductCode
        {
            get => _productCode;
            set
            {
                if (SetField(ref _productCode, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ProductCodeAndLisaInline));
                    OnPropertyChanged(nameof(CategoryTooltip));
                }
            }
        }

        public string LisaProductCode
        {
            get => _lisaProductCode;
            set
            {
                if (SetField(ref _lisaProductCode, value ?? "-"))
                {
                    OnPropertyChanged(nameof(EffectiveLisaProduct));
                    OnPropertyChanged(nameof(ProductCodeAndLisaInline));
                    OnPropertyChanged(nameof(ProductGroupKey));
                    OnPropertyChanged(nameof(CategoryTooltip));
                    OnPropertyChanged(nameof(DiagnosticHeadline));
                }
            }
        }

        public string CProp
        {
            get => _cProp;
            set
            {
                if (SetField(ref _cProp, value ?? "-"))
                {
                    OnPropertyChanged(nameof(EffectiveLisaProduct));
                    OnPropertyChanged(nameof(ProductCodeAndLisaInline));
                    OnPropertyChanged(nameof(ProductGroupKey));
                    OnPropertyChanged(nameof(CategoryTooltip));
                    OnPropertyChanged(nameof(DiagnosticHeadline));
                }
            }
        }

        public List<InterestRatePeriod> InterestRates
        {
            get => _interestRates;
            set
            {
                _interestRates = value ?? new List<InterestRatePeriod>();
                OnPropertyChanged();
                OnPropertyChanged(nameof(InterestRatesDisplay));
                OnPropertyChanged(nameof(InterestRatesMultilineDisplay));
                OnPropertyChanged(nameof(FundsOrRatesHeadline));
                OnPropertyChanged(nameof(FundsOrRatesTooltip));
            }
        }

        public string InterestRatesSummary
        {
            get => _interestRatesSummary;
            set
            {
                if (SetField(ref _interestRatesSummary, value ?? "-"))
                {
                    OnPropertyChanged(nameof(InterestRatesDisplay));
                    OnPropertyChanged(nameof(FundsOrRatesHeadline));
                    OnPropertyChanged(nameof(FundsOrRatesTooltip));
                }
            }
        }

        public string ProcessCode
        {
            get => _processCode;
            set
            {
                if (SetField(ref _processCode, value ?? "-"))
                {
                    OnPropertyChanged(nameof(CategoryDisplay));
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(PremiumCompactDisplay));
                    OnPropertyChanged(nameof(PrimeAndRunDateDisplay));
                    OnPropertyChanged(nameof(CategoryTooltip));
                }
            }
        }

        public string ChannelCode
        {
            get => _channelCode;
            set
            {
                if (SetField(ref _channelCode, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ChannelTooltip));
                }
            }
        }

        public string BusinessChannel
        {
            get => _businessChannel;
            set
            {
                if (SetField(ref _businessChannel, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ChannelBadgeText));
                    OnPropertyChanged(nameof(ChannelVisualKind));
                    OnPropertyChanged(nameof(ChannelTooltip));
                }
            }
        }

        public DistributionChannel DistributionChannel
        {
            get => _distributionChannel;
            set
            {
                if (SetField(ref _distributionChannel, value))
                {
                    OnPropertyChanged(nameof(ChannelBadgeText));
                    OnPropertyChanged(nameof(ChannelVisualKind));
                    OnPropertyChanged(nameof(ChannelTooltip));
                }
            }
        }

        public ContractProductCategory ProductCategory
        {
            get => _productCategory;
            set
            {
                if (SetField(ref _productCategory, value))
                {
                    OnPropertyChanged(nameof(CategoryDisplay));
                    OnPropertyChanged(nameof(CategoryVisualKind));
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(ShortBranchDisplay));
                    OnPropertyChanged(nameof(PremiumCompactDisplay));
                    OnPropertyChanged(nameof(PrimeAndRunDateDisplay));
                    OnPropertyChanged(nameof(FundsOrRatesHeadline));
                    OnPropertyChanged(nameof(FundsOrRatesTooltip));
                    OnPropertyChanged(nameof(CategoryTooltip));
                }
            }
        }

        public ExtractionLisaState LisaState
        {
            get => _lisaState;
            set
            {
                if (SetField(ref _lisaState, value))
                {
                    RaiseStateProperties();
                }
            }
        }

        public bool HasPreD0LisaBillingRows
        {
            get => _hasPreD0LisaBillingRows;
            set
            {
                if (SetField(ref _hasPreD0LisaBillingRows, value))
                {
                    RaiseStateProperties();
                }
            }
        }

        public bool IsInBrokerPendingQueue
        {
            get => _isInBrokerPendingQueue;
            set
            {
                if (SetField(ref _isInBrokerPendingQueue, value))
                {
                    RaiseStateProperties();
                }
            }
        }

        public string PreD0Evidence
        {
            get => _preD0Evidence;
            set
            {
                if (SetField(ref _preD0Evidence, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DiagnosticHeadline));
                    OnPropertyChanged(nameof(SynthesisTooltip));
                }
            }
        }

        public string Bucp
        {
            get => _bucp;
            set
            {
                if (SetField(ref _bucp, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ChannelTooltip));
                }
            }
        }

        public string Cmdpmt
        {
            get => _cmdpmt;
            set
            {
                if (SetField(ref _cmdpmt, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ChannelTooltip));
                }
            }
        }

        public string RoutingRule
        {
            get => _routingRule;
            set
            {
                if (SetField(ref _routingRule, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ChannelTooltip));
                }
            }
        }

        public string RunDate
        {
            get => _runDate;
            set
            {
                if (SetField(ref _runDate, value ?? "-"))
                {
                    OnPropertyChanged(nameof(RunDateInlineDisplay));
                    OnPropertyChanged(nameof(PrimeAndRunDateDisplay));
                    OnPropertyChanged(nameof(PrimeAndDateTooltip));
                }
            }
        }

        public string RunDateSource
        {
            get => _runDateSource;
            set
            {
                if (SetField(ref _runDateSource, value ?? "-"))
                {
                    OnPropertyChanged(nameof(PrimeAndDateTooltip));
                }
            }
        }

        public string ConsolidationDate
        {
            get => _consolidationDate;
            set
            {
                if (SetField(ref _consolidationDate, value ?? "-"))
                {
                    OnPropertyChanged(nameof(PrimeAndDateTooltip));
                }
            }
        }

        public string AmountJcl
        {
            get => _amountJcl;
            set
            {
                if (SetField(ref _amountJcl, value ?? "-"))
                {
                    OnPropertyChanged(nameof(PrimeAndDateTooltip));
                }
            }
        }

        public string BranchDetectionReason
        {
            get => _branchDetectionReason;
            set
            {
                if (SetField(ref _branchDetectionReason, value ?? "-"))
                {
                    OnPropertyChanged(nameof(CategoryTooltip));
                }
            }
        }

        public string DemandStatus
        {
            get => _demandStatus;
            set
            {
                if (SetField(ref _demandStatus, value ?? "-"))
                {
                    OnPropertyChanged(nameof(DemandTooltip));
                }
            }
        }

        public List<string> ResolvedFunds
        {
            get => _resolvedFunds;
            set
            {
                _resolvedFunds = value ?? new List<string>();
                OnPropertyChanged();
                OnPropertyChanged(nameof(FundsOrRatesHeadline));
                OnPropertyChanged(nameof(FundsOrRatesTooltip));
            }
        }

        public string LisaMovementState
        {
            get => _lisaMovementState;
            set
            {
                if (SetField(ref _lisaMovementState, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(FundsOrRatesHeadline));
                    OnPropertyChanged(nameof(FundsOrRatesTooltip));
                }
            }
        }

        public string LatestVniSummary
        {
            get => _latestVniSummary;
            set
            {
                if (SetField(ref _latestVniSummary, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(FundsOrRatesHeadline));
                    OnPropertyChanged(nameof(FundsOrRatesTooltip));
                }
            }
        }

        public string FundsSummary
        {
            get => _fundsSummary;
            set
            {
                if (SetField(ref _fundsSummary, value ?? "-"))
                {
                    OnPropertyChanged(nameof(FundsOrRatesHeadline));
                    OnPropertyChanged(nameof(FundsOrRatesTooltip));
                }
            }
        }

        public bool IsBranch23
        {
            get => _isBranch23;
            set
            {
                if (SetField(ref _isBranch23, value))
                {
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(ShortBranchDisplay));
                    OnPropertyChanged(nameof(CategoryDisplay));
                    OnPropertyChanged(nameof(CategoryVisualKind));
                    OnPropertyChanged(nameof(FundsOrRatesHeadline));
                }
            }
        }

        public string BranchDisplay
        {
            get =>
                !string.IsNullOrWhiteSpace(_branchDisplay)
                    ? _branchDisplay
                    : _productCategory != ContractProductCategory.Unknown
                        ? _productCategory.ToDisplayBadge(_processCode)
                        : (_isBranch23 ? "Branche 23" : "Branche 21");
            set => SetField(ref _branchDisplay, value ?? string.Empty);
        }

        public string Premium
        {
            get => _premium;
            set
            {
                if (SetField(ref _premium, value ?? "0"))
                {
                    OnPropertyChanged(nameof(PremiumSortValue));
                    OnPropertyChanged(nameof(PremiumDisplay));
                    OnPropertyChanged(nameof(PremiumCompactDisplay));
                    OnPropertyChanged(nameof(PrimeAndRunDateDisplay));
                    OnPropertyChanged(nameof(PrimeAndDateTooltip));
                }
            }
        }

        public decimal PremiumSortValue
        {
            get
            {
                string normalized = (_premium ?? "0").Trim().Replace(',', '.');
                return decimal.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal amount)
                    ? amount
                    : 0m;
            }
        }

        public string PremiumDisplay
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_premium) || _premium == "-")
                {
                    return "-";
                }

                decimal amount = PremiumSortValue;
                if (amount <= 0m && (_productCategory.IsC05() || ContractProfileClassifier.IsC05Process(_processCode)))
                {
                    return "— (C05)";
                }

                return amount.ToString("N2", CultureInfo.GetCultureInfo("fr-BE")) + " €";
            }
        }

        public string PremiumCompactDisplay
        {
            get
            {
                decimal amount = PremiumSortValue;
                if (amount <= 0m && (_productCategory.IsC05() || ContractProfileClassifier.IsC05Process(_processCode)))
                {
                    return "—";
                }

                if (string.IsNullOrWhiteSpace(_premium) || _premium == "-")
                {
                    return "-";
                }

                return amount.ToString("N2", CultureInfo.GetCultureInfo("fr-BE")) + " €";
            }
        }

        public string RunDateInlineDisplay =>
            HasUsableId(_runDate) ? $"N: {_runDate}" : string.Empty;

        public string PrimeAndRunDateDisplay =>
            HasUsableId(_runDate)
                ? $"{PremiumCompactDisplay} · {_runDate}"
                : PremiumCompactDisplay;

        public string Ucon
        {
            get => _ucon;
            set
            {
                if (SetField(ref _ucon, value ?? string.Empty))
                {
                    RaiseStateProperties();
                    OnPropertyChanged(nameof(DemandTooltip));
                }
            }
        }

        public string Hdmd
        {
            get => _hdmd;
            set
            {
                if (SetField(ref _hdmd, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DemandDisplay));
                    OnPropertyChanged(nameof(DemandTooltip));
                }
            }
        }

        public string DemandDisplay =>
            HasUsableId(_hdmd) ? _hdmd : "-";

        public string Time
        {
            get => _time;
            set
            {
                if (SetField(ref _time, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DiagnosticHeadline));
                    OnPropertyChanged(nameof(SynthesisTooltip));
                }
            }
        }

        public string Test
        {
            get => _test;
            set
            {
                if (SetField(ref _test, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DemandTooltip));
                }
            }
        }

        public string Status
        {
            get => _status;
            set
            {
                if (SetField(ref _status, value ?? "OK"))
                {
                    RaiseStateProperties();
                }
            }
        }

        public string ErrorMessage
        {
            get => _errorMessage;
            set
            {
                if (SetField(ref _errorMessage, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DiagnosticHeadline));
                    OnPropertyChanged(nameof(SynthesisTooltip));
                }
            }
        }

        public int TablesExtractedCount
        {
            get => _tablesExtractedCount;
            set
            {
                if (SetField(ref _tablesExtractedCount, value))
                {
                    OnPropertyChanged(nameof(DiagnosticHeadline));
                    OnPropertyChanged(nameof(SynthesisTooltip));
                }
            }
        }

        public string FilePath
        {
            get => _filePath;
            set
            {
                if (SetField(ref _filePath, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(SynthesisTooltip));
                }
            }
        }

        // ============================================================
        // ÉTATS CALCULÉS, BADGES, COLONNE ADAPTATIVE & FILTRES
        // ============================================================

        public ExtractionLisaState EffectiveLisaState
        {
            get
            {
                if (_lisaState != ExtractionLisaState.NotFoundOrError)
                {
                    return _lisaState;
                }

                if (string.Equals(_status, "OK", StringComparison.OrdinalIgnoreCase) && HasUsableId(_internalId))
                {
                    return ExtractionLisaState.ActiveInLisa;
                }

                if (_distributionChannel == DistributionChannel.Broker &&
                    (_hasPreD0LisaBillingRows || _isInBrokerPendingQueue))
                {
                    return ExtractionLisaState.BrokerPreD0Paused;
                }

                if (string.Equals(_status, "ELIA ONLY", StringComparison.OrdinalIgnoreCase) ||
                    (HasUsableId(_ucon) && !string.Equals(_status, "KO", StringComparison.OrdinalIgnoreCase)))
                {
                    return ExtractionLisaState.ReadyEliaOnly;
                }

                return ExtractionLisaState.NotFoundOrError;
            }
        }

        public string LisaStateVisualKind => EffectiveLisaState switch
        {
            ExtractionLisaState.ActiveInLisa =>
                string.IsNullOrWhiteSpace(_lisaScnttStateCode) || _lisaScnttStateCode == "4"
                    ? "ActiveLisa"
                    : "LisaNonFour",
            ExtractionLisaState.BrokerPreD0Paused => "BrokerPreD0",
            ExtractionLisaState.ReadyEliaOnly => "EliaOnly",
            _ => "Error"
        };

        public string LisaStateBadgeText => EffectiveLisaState switch
        {
            ExtractionLisaState.ActiveInLisa =>
                string.IsNullOrWhiteSpace(_lisaScnttStateCode) || _lisaScnttStateCode == "4"
                    ? "ACTIF LISA"
                    : $"LISA (ÉTAT {_lisaScnttStateCode})",
            ExtractionLisaState.BrokerPreD0Paused => "BROKER PRÉ-D0",
            ExtractionLisaState.ReadyEliaOnly => "PRÊT (ELIA SEUL)",
            _ => "INTROUVABLE"
        };

        public string StatusBadgeText => LisaStateBadgeText;

        public bool IsGreen => EffectiveLisaState == ExtractionLisaState.ActiveInLisa;

        public bool IsActivated => EffectiveLisaState == ExtractionLisaState.ActiveInLisa;

        public bool IsNotActivated => !IsActivated;

        public bool IsFailed => EffectiveLisaState == ExtractionLisaState.NotFoundOrError;

        public bool MatchesActiveLisaFilter => EffectiveLisaState == ExtractionLisaState.ActiveInLisa;

        public bool MatchesEliaOnlyFilter => EffectiveLisaState == ExtractionLisaState.ReadyEliaOnly;

        public bool MatchesBrokerPreD0Filter => EffectiveLisaState == ExtractionLisaState.BrokerPreD0Paused;

        public bool MatchesErrorFilter => EffectiveLisaState == ExtractionLisaState.NotFoundOrError;

        public bool HasCopyableContract =>
            HasUsableId(_contractId) &&
            !_contractId.Contains("FAILED", StringComparison.OrdinalIgnoreCase);

        public string ChannelBadgeText => _distributionChannel switch
        {
            DistributionChannel.Bank => "BANQUE",
            DistributionChannel.Broker => "BROKER",
            _ => _businessChannel switch
            {
                "BANK" or "BANK_P48LV" => "BANQUE",
                "BROKER_NEW_GEN" or "BROKER_LEGACY" => "BROKER",
                _ => "-"
            }
        };

        public string ChannelVisualKind => ChannelBadgeText switch
        {
            "BANQUE" => "Bank",
            "BROKER" => "Broker",
            _ => "Unknown"
        };

        public string CategoryDisplay =>
            _productCategory != ContractProductCategory.Unknown
                ? _productCategory.ToDisplayBadge(_processCode)
                : (_isBranch23 ? "C01 B23" : "C01 B21");

        public string CategoryVisualKind => _productCategory switch
        {
            ContractProductCategory.C01_Branch21 => "C01B21",
            ContractProductCategory.C01_Branch23 => "C01B23",
            ContractProductCategory.C05_WithoutFunds => "C05NoFunds",
            ContractProductCategory.C05_WithFunds => "C05WithFunds",
            _ => _isBranch23 ? "C01B23" : "C01B21"
        };

        public string EffectiveLisaProduct =>
            HasUsableId(_cProp)
                ? _cProp.Trim().ToUpperInvariant()
                : (HasUsableId(_lisaProductCode) ? _lisaProductCode.Trim().ToUpperInvariant() : "-");

        public string ProductCodeAndLisaInline
        {
            get
            {
                bool hasEliaProd = HasUsableId(_productCode);
                bool hasLisaProd = EffectiveLisaProduct != "-";
                if (hasEliaProd && hasLisaProd) return $"{_productCode} · {EffectiveLisaProduct}";
                if (hasEliaProd) return _productCode;
                if (hasLisaProd) return EffectiveLisaProduct;
                return string.Empty;
            }
        }

        public string ProductGroupKey =>
            EffectiveLisaProduct != "-"
                ? EffectiveLisaProduct
                : (HasUsableId(_productCode) ? $"ELIA {_productCode}" : "SANS C_PROP LISA");

        public string ShortBranchDisplay => CategoryDisplay;

        /// <summary>
        /// Colonne 8 adaptative (Fonds / Taux) :
        /// - C01 B23 / C05 Avec Fonds : affiche les codes fonds actifs + Mvt / VNI.
        /// - C01 B21 / C05 Sans Fonds : affiche le taux garanti principal (Client / Tarifaire) + nb périodes.
        /// </summary>
        public string FundsOrRatesHeadline
        {
            get
            {
                bool isFundsProfile = _productCategory.RequiresFundsAndVniJobs() || _isBranch23 || _resolvedFunds.Count > 0;
                if (isFundsProfile)
                {
                    if (HasUsableId(_fundsSummary))
                    {
                        return _fundsSummary;
                    }

                    if (_resolvedFunds.Count > 0)
                    {
                        return string.Join(", ", _resolvedFunds);
                    }

                    return "Fonds non résolus";
                }

                if (_interestRates != null && _interestRates.Count > 0)
                {
                    InterestRatePeriod primary = _interestRates[^1];
                    string extra = _interestRates.Count > 1 ? $" (+{_interestRates.Count - 1} pér.)" : string.Empty;
                    return $"{primary.CompactRatePairDisplay}{extra}";
                }

                if (_productCategory == ContractProductCategory.C05_WithoutFunds)
                {
                    return "Sans fonds (D0+D2)";
                }

                return EffectiveLisaState == ExtractionLisaState.ReadyEliaOnly
                    ? "Taux LISA après D0/D2"
                    : "Aucun taux TB5LGDR";
            }
        }

        public string FundsOrRatesTooltip
        {
            get
            {
                bool isFundsProfile = _productCategory.RequiresFundsAndVniJobs() || _isBranch23 || _resolvedFunds.Count > 0;
                if (isFundsProfile)
                {
                    return
                        $"Profil Avec Fonds ({CategoryDisplay})\n" +
                        $"Supports actifs : {(_resolvedFunds.Count > 0 ? string.Join(", ", _resolvedFunds) : SafeValue(_fundsSummary))}\n" +
                        $"État Mouvement LISA : {SafeValue(_lisaMovementState)}\n" +
                        $"Dernière VNI GFCRT0 : {SafeValue(_latestVniSummary)}\n" +
                        $"Synthèse : {SafeValue(_fundsSummary)}";
                }

                if (_interestRates != null && _interestRates.Count > 0)
                {
                    return
                        $"Périodes de taux garantis FJ1.TB5LGDR ({_interestRates.Count}) :\n" +
                        string.Join("\n", _interestRates.Select(r => "• " + r.Display));
                }

                return
                    $"Profil Sans Fonds ({CategoryDisplay})\n" +
                    "Aucune période de taux présente dans FJ1.TB5LGDR.";
            }
        }

        /// <summary>
        /// Colonne 9 (*) : Synthèse & Diagnostic (Heure HH:mm:ss, nb tables extraites, C_PROP et message d'état).
        /// </summary>
        public string DiagnosticHeadline
        {
            get
            {
                string timePart = HasUsableId(_time) ? $"[{_time}] " : string.Empty;
                string cpropPart = EffectiveLisaProduct != "-" ? $"C_PROP {EffectiveLisaProduct} · " : string.Empty;
                string tablesPart = $"{_tablesExtractedCount} tables";

                return EffectiveLisaState switch
                {
                    ExtractionLisaState.ActiveInLisa =>
                        string.IsNullOrWhiteSpace(_lisaScnttStateCode) || _lisaScnttStateCode == "4"
                            ? $"{timePart}{cpropPart}{tablesPart} · Actif confirmé dans LV.SCNTT0"
                            : $"{timePart}{cpropPart}{tablesPart} · Présent dans LV.SCNTT0 (C_ETAT_CNT={_lisaScnttStateCode})",
                    ExtractionLisaState.BrokerPreD0Paused =>
                        $"{timePart}⏸ Pré-D0 déjà exécuté ({(string.IsNullOrWhiteSpace(_preD0Evidence) ? "File Broker" : _preD0Evidence)}) — relancer depuis D0 uniquement",
                    ExtractionLisaState.ReadyEliaOnly =>
                        $"{timePart}{tablesPart} ELIA · Absent de LISA — prêt pour activation ({CategoryDisplay})",
                    _ => !string.IsNullOrWhiteSpace(_errorMessage)
                        ? $"{timePart}Erreur : {_errorMessage}"
                        : $"{timePart}Introuvable dans LISA et ELIA ({SafeValue(_env)})"
                };
            }
        }

        public string DemandTooltip =>
            $"Demande ELIA : {DemandDisplay}\n" +
            $"UCON ID : {SafeValue(_ucon)}\n" +
            $"Statut ELIA : {SafeValue(_demandStatus)}\n" +
            $"Test ID : {SafeValue(_test)}";

        public string ContractTooltip =>
            $"Contrat formaté 3-7-2 : {SafeValue(_contractId)}\n" +
            $"NO_CNT (9 chiffres JCL) : {SafeValue(_jclContract)}\n" +
            $"LISA ID (SCNTT0) : {SafeValue(_internalId)}\n" +
            $"Environnement : {SafeValue(_env)}";

        public string ChannelTooltip =>
            $"Canal de distribution : {ChannelBadgeText} ({SafeValue(_businessChannel)})\n" +
            $"Code Canal ELIA : {SafeValue(_channelCode)}\n" +
            $"BUCP / CMDPMT : {SafeValue(_bucp)} / {SafeValue(_cmdpmt)}\n" +
            $"Règle de routage : {SafeValue(_routingRule)}";

        public string CategoryTooltip =>
            $"Catégorie Produit : {CategoryDisplay}\n" +
            $"Produit ELIA : {SafeValue(_productCode)} | Processus : {SafeValue(_processCode)}\n" +
            $"Produit LISA / C_PROP : {EffectiveLisaProduct}\n" +
            $"Détection : {SafeValue(_branchDetectionReason)}";

        public string PrimeAndDateTooltip =>
            $"Prime brute : {PremiumDisplay}\n" +
            $"Montant JCL : {SafeValue(_amountJcl)}\n" +
            $"Date N (RunDate) : {SafeValue(_runDate)} ({SafeValue(_runDateSource)})\n" +
            $"Date N+2 (Consolidation) : {SafeValue(_consolidationDate)}";

        public string SynthesisTooltip =>
            $"{DiagnosticHeadline}\n" +
            $"Environnement : {SafeValue(_env)} | Tables extraites : {_tablesExtractedCount}\n" +
            $"Fichier dump : {(string.IsNullOrWhiteSpace(_filePath) ? "-" : _filePath)}";

        public string InterestRatesDisplay
        {
            get
            {
                if (_interestRates != null && _interestRates.Count > 0)
                {
                    return string.Join(" ; ", _interestRates.Select(rate => rate.Display));
                }

                if (HasUsableId(_interestRatesSummary) &&
                    !_interestRatesSummary.StartsWith("- (", StringComparison.Ordinal))
                {
                    return _interestRatesSummary;
                }

                return "-";
            }
        }

        public string InterestRatesMultilineDisplay =>
            _interestRates != null && _interestRates.Count > 0
                ? string.Join(Environment.NewLine, _interestRates.Select(rate => rate.Display))
                : "-";

        public string SummaryDisplay => DiagnosticHeadline;

        public void ApplyFrom(ExtractionItem source)
        {
            ArgumentNullException.ThrowIfNull(source);

            RowNum = source.RowNum;
            RowSortOrder = source.RowSortOrder;
            Env = source.Env;
            ContractId = source.ContractId;
            JclContract = source.JclContract;
            InternalId = source.InternalId;
            LisaScnttStateCode = source.LisaScnttStateCode;
            Product = source.Product;
            ProductCode = source.ProductCode;
            LisaProductCode = source.LisaProductCode;
            CProp = source.CProp;
            InterestRates = source.InterestRates;
            InterestRatesSummary = source.InterestRatesSummary;
            ProcessCode = source.ProcessCode;
            ChannelCode = source.ChannelCode;
            BusinessChannel = source.BusinessChannel;
            DistributionChannel = source.DistributionChannel;
            ProductCategory = source.ProductCategory;
            LisaState = source.LisaState;
            HasPreD0LisaBillingRows = source.HasPreD0LisaBillingRows;
            IsInBrokerPendingQueue = source.IsInBrokerPendingQueue;
            PreD0Evidence = source.PreD0Evidence;
            Bucp = source.Bucp;
            Cmdpmt = source.Cmdpmt;
            RoutingRule = source.RoutingRule;
            RunDate = source.RunDate;
            RunDateSource = source.RunDateSource;
            ConsolidationDate = source.ConsolidationDate;
            AmountJcl = source.AmountJcl;
            BranchDetectionReason = source.BranchDetectionReason;
            DemandStatus = source.DemandStatus;
            ResolvedFunds = source.ResolvedFunds;
            LisaMovementState = source.LisaMovementState;
            LatestVniSummary = source.LatestVniSummary;
            FundsSummary = source.FundsSummary;
            IsBranch23 = source.IsBranch23;
            BranchDisplay = source._branchDisplay;
            Premium = source.Premium;
            Ucon = source.Ucon;
            Hdmd = source.Hdmd;
            Time = source.Time;
            Test = source.Test;
            Status = source.Status;
            ErrorMessage = source.ErrorMessage;
            TablesExtractedCount = source.TablesExtractedCount;
            if (!string.IsNullOrWhiteSpace(source.FilePath))
            {
                FilePath = source.FilePath;
            }
        }

        public static int ParseRowOrder(string? rowNum)
        {
            if (string.IsNullOrWhiteSpace(rowNum))
            {
                return 999999;
            }

            string trimmed = rowNum.Trim().TrimStart('#');
            return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) && val > 0
                ? val
                : 999999;
        }

        private void RaiseStateProperties()
        {
            OnPropertyChanged(nameof(EffectiveLisaState));
            OnPropertyChanged(nameof(LisaStateVisualKind));
            OnPropertyChanged(nameof(LisaStateBadgeText));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(IsGreen));
            OnPropertyChanged(nameof(IsActivated));
            OnPropertyChanged(nameof(IsNotActivated));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(MatchesActiveLisaFilter));
            OnPropertyChanged(nameof(MatchesEliaOnlyFilter));
            OnPropertyChanged(nameof(MatchesBrokerPreD0Filter));
            OnPropertyChanged(nameof(MatchesErrorFilter));
            OnPropertyChanged(nameof(FundsOrRatesHeadline));
            OnPropertyChanged(nameof(DiagnosticHeadline));
            OnPropertyChanged(nameof(SynthesisTooltip));
        }

        private static bool HasUsableId(string? value)
        {
            return
                !string.IsNullOrWhiteSpace(value) &&
                value != "-" &&
                !value.Equals("Not found", StringComparison.OrdinalIgnoreCase) &&
                !value.Equals("N/A", StringComparison.OrdinalIgnoreCase) &&
                !value.Equals("Error", StringComparison.OrdinalIgnoreCase);
        }

        private static string SafeValue(string? value) =>
            HasUsableId(value) ? value!.Trim() : "-";

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
            {
                return false;
            }

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
