using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace AutoActivator.Models
{
    /// <summary>
    /// Modèle réactif d'une ligne du DataGrid 9 colonnes temps réel (ActivationView).
    /// Supporte la mise à jour sur place (Upsert UI sans doublon) depuis la pré-analyse SQL,
    /// l'exécution Passe 1 (Banque / Pause Broker) et la reprise Passe 2 (BrokerResumeFromD0).
    /// </summary>
    public sealed class ActivationHistoryItem : INotifyPropertyChanged
    {
        private string _logicalContractKey = string.Empty;
        private int _rowSortOrder = 999999;
        private string _rowNum = "-";
        private string _time = string.Empty;
        private string _env = string.Empty;
        private string _inputId = string.Empty;
        private string _demandId = "-";
        private string _demandStatus = "-";
        private string _uconId = "-";
        private string _lisaId = "-";
        private string _contractId = string.Empty;
        private string _jclContract = "-";
        private string _productCode = "-";
        private string _processCode = "-";
        private string _channelCode = "-";
        private string _businessChannel = string.Empty;
        private DistributionChannel _distributionChannel = DistributionChannel.Unknown;
        private ContractProductCategory _productCategory = ContractProductCategory.Unknown;
        private string _branchDisplay = string.Empty;
        private string _categoryDisplay = string.Empty;
        private string _bucp = "-";
        private string _cmdpmt = "-";
        private string _runDate = "-";
        private string _routingRule = "-";
        private string _premium = "0.00 €";
        private string _fundsSummary = "-";
        private bool _isBranch23;
        private string _lastExecutedJcl = "-";
        private string _nextPlannedJcl = "-";
        private string _plannedJclSummary = string.Empty;
        private string _stepsInfo = "-";
        private long _durationMs;
        private string _duration = "-";
        private string _status = string.Empty;
        private string _diagnosticSummary = string.Empty;
        private string _recommendedAction = string.Empty;
        private ContractActivationTrace? _fullTrace;
        private bool _isUiIdle = true;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// Clé logique d'upsert UI permettant de mettre à jour une ligne existante sans doublon.
        /// </summary>
        public string LogicalContractKey
        {
            get => _logicalContractKey;
            set => SetField(ref _logicalContractKey, value ?? string.Empty);
        }

        /// <summary>
        /// Ordre entier strict utilisé par SortMemberPath de la colonne '#' (1..N pour Excel, 999999 pour Unit).
        /// </summary>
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

        public string Time
        {
            get => _time;
            set
            {
                if (SetField(ref _time, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DurationTooltip));
                }
            }
        }

        public string Env
        {
            get => _env;
            set
            {
                if (SetField(ref _env, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(ContractTooltip));
                    OnPropertyChanged(nameof(DurationTooltip));
                }
            }
        }

        public string InputId
        {
            get => _inputId;
            set
            {
                if (SetField(ref _inputId, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(DemandTooltip));
                }
            }
        }

        public string DemandId
        {
            get => _demandId;
            set
            {
                if (SetField(ref _demandId, value ?? "-"))
                {
                    OnPropertyChanged(nameof(LisaAndDemandDisplay));
                    OnPropertyChanged(nameof(DemandTooltip));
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

        public string UconId
        {
            get => _uconId;
            set
            {
                if (SetField(ref _uconId, value ?? "-"))
                {
                    OnPropertyChanged(nameof(DemandTooltip));
                }
            }
        }

        public string LisaId
        {
            get => _lisaId;
            set
            {
                if (SetField(ref _lisaId, value ?? "-"))
                {
                    OnPropertyChanged(nameof(LisaAndDemandDisplay));
                    OnPropertyChanged(nameof(ContractTooltip));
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

        public string ProductCode
        {
            get => _productCode;
            set
            {
                if (SetField(ref _productCode, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ProductCodeInlineDisplay));
                    OnPropertyChanged(nameof(ProductProcessDisplay));
                    OnPropertyChanged(nameof(CompactProductChannelDisplay));
                    OnPropertyChanged(nameof(CategoryTooltip));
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
                    OnPropertyChanged(nameof(ShortBranchDisplay));
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(ProductProcessDisplay));
                    OnPropertyChanged(nameof(CompactProductChannelDisplay));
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
                if (SetField(ref _businessChannel, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(ChannelBadgeText));
                    OnPropertyChanged(nameof(ChannelVisualKind));
                    OnPropertyChanged(nameof(ChannelPaymentDisplay));
                    OnPropertyChanged(nameof(CompactProductChannelDisplay));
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
                    OnPropertyChanged(nameof(ShortBranchDisplay));
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(CategoryTooltip));
                }
            }
        }

        public string CategoryDisplay
        {
            get => !string.IsNullOrWhiteSpace(_categoryDisplay)
                ? _categoryDisplay
                : _productCategory != ContractProductCategory.Unknown
                    ? _productCategory.ToDisplayBadge(_processCode)
                    : ShortBranchDisplay;
            set
            {
                if (SetField(ref _categoryDisplay, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(CategoryTooltip));
                }
            }
        }

        public string CategoryVisualKind => _productCategory switch
        {
            ContractProductCategory.C01_Branch21 => "C01B21",
            ContractProductCategory.C01_Branch23 => "C01B23",
            ContractProductCategory.C05_WithoutFunds => "C05NoFunds",
            ContractProductCategory.C05_WithFunds => "C05WithFunds",
            _ => _isBranch23 ? "C01B23" : "Unknown"
        };

        public string ProductCodeInlineDisplay =>
            !string.IsNullOrWhiteSpace(_productCode) && _productCode != "-" && _productCode != "N/A"
                ? _productCode
                : string.Empty;

        public string Bucp
        {
            get => _bucp;
            set
            {
                if (SetField(ref _bucp, value ?? "-"))
                {
                    OnPropertyChanged(nameof(ChannelPaymentDisplay));
                    OnPropertyChanged(nameof(CompactProductChannelDisplay));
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
                    OnPropertyChanged(nameof(ChannelPaymentDisplay));
                    OnPropertyChanged(nameof(CompactProductChannelDisplay));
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
                    OnPropertyChanged(nameof(CategoryTooltip));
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

        public string Premium
        {
            get => _premium;
            set
            {
                if (SetField(ref _premium, value ?? "0.00 €"))
                {
                    OnPropertyChanged(nameof(CategoryTooltip));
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
                    OnPropertyChanged(nameof(CategoryTooltip));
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
                    OnPropertyChanged(nameof(ShortBranchDisplay));
                    OnPropertyChanged(nameof(BranchDisplay));
                    OnPropertyChanged(nameof(CategoryDisplay));
                    OnPropertyChanged(nameof(CategoryVisualKind));
                }
            }
        }

        public string BranchDisplay
        {
            get => !string.IsNullOrWhiteSpace(_branchDisplay)
                ? _branchDisplay
                : _productCategory.IsC05()
                    ? CategoryDisplay
                    : (_isBranch23 ? "Branche 23" : "Branche 21");
            set => SetField(ref _branchDisplay, value ?? string.Empty);
        }

        public string LastExecutedJcl
        {
            get => _lastExecutedJcl;
            set
            {
                if (SetField(ref _lastExecutedJcl, value ?? "-"))
                {
                    OnPropertyChanged(nameof(JclProgressDisplay));
                    OnPropertyChanged(nameof(JclProgressTooltip));
                }
            }
        }

        public string NextPlannedJcl
        {
            get => _nextPlannedJcl;
            set
            {
                if (SetField(ref _nextPlannedJcl, value ?? "-"))
                {
                    OnPropertyChanged(nameof(JclProgressDisplay));
                    OnPropertyChanged(nameof(JclProgressTooltip));
                }
            }
        }

        public string PlannedJclSummary
        {
            get => _plannedJclSummary;
            set
            {
                if (SetField(ref _plannedJclSummary, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(JclProgressDisplay));
                    OnPropertyChanged(nameof(JclProgressTooltip));
                }
            }
        }

        public string StepsInfo
        {
            get => _stepsInfo;
            set
            {
                if (SetField(ref _stepsInfo, value ?? "-"))
                {
                    OnPropertyChanged(nameof(JclProgressTooltip));
                }
            }
        }

        public long DurationMs
        {
            get => _durationMs;
            set => SetField(ref _durationMs, value);
        }

        public string Duration
        {
            get => _duration;
            set
            {
                if (SetField(ref _duration, value ?? "-"))
                {
                    OnPropertyChanged(nameof(DurationTooltip));
                }
            }
        }

        public string Status
        {
            get => _status;
            set
            {
                if (SetField(ref _status, value ?? string.Empty))
                {
                    RaiseStatusDependentProperties();
                }
            }
        }

        public string DiagnosticSummary
        {
            get => _diagnosticSummary;
            set
            {
                if (SetField(ref _diagnosticSummary, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(FullMessageTooltip));
                }
            }
        }

        public string RecommendedAction
        {
            get => _recommendedAction;
            set
            {
                if (SetField(ref _recommendedAction, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(FullMessageTooltip));
                }
            }
        }

        public ContractActivationTrace? FullTrace
        {
            get => _fullTrace;
            set => SetField(ref _fullTrace, value);
        }

        public bool IsUiIdle
        {
            get => _isUiIdle;
            set
            {
                if (SetField(ref _isUiIdle, value))
                {
                    OnPropertyChanged(nameof(CanQuickResumeBroker));
                }
            }
        }

        public bool HasCopyableContract =>
            !string.IsNullOrWhiteSpace(_contractId) &&
            _contractId != "-" &&
            !string.Equals(_contractId, "Not resolved", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_contractId, "Not found", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_contractId, "N/A", StringComparison.OrdinalIgnoreCase);

        public bool IsPausedBroker =>
            StatusVisualKind == "BrokerPause";

        public bool IsMissingInScnttAfterD2 =>
            StatusVisualKind == "MissingScntt";

        public bool ShowQuickResumeBroker =>
            IsPausedBroker || IsMissingInScnttAfterD2;

        public bool CanQuickResumeBroker =>
            ShowQuickResumeBroker && _isUiIdle;

        public bool IsFailed =>
            StatusVisualKind is "Failed" or "MissingScntt" or "Cancelled";

        public bool IsGreen =>
            StatusVisualKind is "Success" or "AlreadyActive" or "AsyncLisa";

        public bool MatchesActiveOrReadyFilter =>
            StatusVisualKind is "Ready" or "Running";

        public bool MatchesBrokerWebFilter =>
            StatusVisualKind is "BrokerPause" or "MissingScntt";

        public bool MatchesCompletedActiveFilter =>
            StatusVisualKind is "Success" or "AlreadyActive" or "AsyncLisa";

        public bool MatchesErrorFilter =>
            StatusVisualKind is "Failed" or "MissingScntt" or "Cancelled";

        public string ShortBranchDisplay =>
            _productCategory != ContractProductCategory.Unknown
                ? _productCategory.ToDisplayBadge(_processCode)
                : (_isBranch23 ? "B23" : "B21");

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

        public string StatusVisualKind
        {
            get
            {
                string norm = (_status ?? string.Empty).Trim().ToUpperInvariant().Replace('_', ' ');
                return norm switch
                {
                    "READY" or "PRÊT" => "Ready",
                    "PRE ANALYZING" or "ANALYSE SQL" or "RUNNING" or "EN COURS" => "Running",
                    "WAITING BROKER WEB" or "PAUSE WEB BROKER" => "BrokerPause",
                    "MISSING IN SCNTT0 AFTER D2" or "ABSENT SCNTT0 APRÈS D2" => "MissingScntt",
                    "SUCCESS" or "ACTIVÉ" => "Success",
                    "ALREADY ACTIVE" or "DÉJÀ ACTIF" => "AlreadyActive",
                    "PENDING ASYNC LISA CREATION" or "EN COURS LISA" => "AsyncLisa",
                    "CANCELLED" or "ANNULÉ" => "Cancelled",
                    _ => "Failed"
                };
            }
        }

        public string StatusBadgeText => StatusVisualKind switch
        {
            "Ready" => "PRÊT",
            "Running" => "EN COURS",
            "BrokerPause" => "PAUSE WEB BROKER",
            "MissingScntt" => "ABSENT SCNTT0 APRÈS D2",
            "Success" => "ACTIVÉ",
            "AlreadyActive" => "DÉJÀ ACTIF",
            "AsyncLisa" => "EN COURS LISA",
            "Cancelled" => "ANNULÉ",
            _ => "ÉCHEC"
        };

        public string JclProgressDisplay
        {
            get
            {
                bool hasLast = !string.IsNullOrWhiteSpace(_lastExecutedJcl) && _lastExecutedJcl != "-";
                bool hasNext = !string.IsNullOrWhiteSpace(_nextPlannedJcl) && _nextPlannedJcl != "-";

                return StatusVisualKind switch
                {
                    "AlreadyActive" => "Déjà actif (0 JCL)",
                    "Ready" => IsBrokerZeroPreD0
                        ? "Prêt ⏸ Pause Web (D0)"
                        : (hasNext ? $"Prêt → {_nextPlannedJcl}" : "Prêt"),
                    "Running" => hasLast && hasNext
                        ? $"{_lastExecutedJcl} → {_nextPlannedJcl}"
                        : (hasLast ? $"{_lastExecutedJcl} (en cours)" : (hasNext ? $"→ {_nextPlannedJcl}" : "Analyse SQL...")),
                    "BrokerPause" => hasLast
                        ? $"{_lastExecutedJcl} ⏸ {_nextPlannedJcl}"
                        : $"0 JCL pré-D0 ⏸ {_nextPlannedJcl}",
                    "MissingScntt" => "LI1J04D2 ⚠ SCNTT0 absent",
                    "Success" => hasLast ? $"{_lastExecutedJcl} ✓" : "Terminé ✓",
                    "AsyncLisa" => hasLast ? $"{_lastExecutedJcl} (Async LISA)" : "D2 exécuté (Async LISA)",
                    _ => hasLast && hasNext
                        ? $"{_lastExecutedJcl} → {_nextPlannedJcl}"
                        : (hasLast ? _lastExecutedJcl : (hasNext ? $"Prévu : {_nextPlannedJcl}" : "-"))
                };
            }
        }

        private bool IsBrokerZeroPreD0 =>
            _distributionChannel == DistributionChannel.Broker &&
            _productCategory.IsC05();

        public string DemandTooltip =>
            $"Demande ELIA : {Safe(_demandId)}\n" +
            $"UCON ID : {Safe(_uconId)}\n" +
            $"Statut ELIA : {Safe(_demandStatus)}\n" +
            $"Identifiant saisi : {Safe(_inputId)}";

        public string ContractTooltip =>
            $"Contrat formaté 3-7-2 : {Safe(_contractId)}\n" +
            $"NO_CNT (9 chiffres JCL) : {Safe(_jclContract)}\n" +
            $"LISA ID interne : {Safe(_lisaId)}\n" +
            $"Environnement : {Safe(_env)}";

        public string ChannelTooltip =>
            $"Canal de distribution : {ChannelBadgeText} ({Safe(_businessChannel)})\n" +
            $"Code Canal ELIA : {Safe(_channelCode)}\n" +
            $"BUCP / CMDPMT : {Safe(_bucp)} / {Safe(_cmdpmt)}\n" +
            $"Règle de routage : {Safe(_routingRule)}";

        public string CategoryTooltip =>
            $"Catégorie Produit : {CategoryDisplay}\n" +
            $"Code Produit : {Safe(_productCode)} | Processus : {Safe(_processCode)}\n" +
            $"Prime brute : {Safe(_premium)} | RunDate (Date N) : {Safe(_runDate)}\n" +
            $"Supports / Fonds actifs : {Safe(_fundsSummary)}";

        public string JclProgressTooltip =>
            $"Dernier JCL exécuté : {Safe(_lastExecutedJcl)}\n" +
            $"Prochain JCL prévu : {Safe(_nextPlannedJcl)}\n" +
            $"Séquence planifiée : {Safe(_plannedJclSummary)}\n" +
            $"Exécution : {Safe(_stepsInfo)}";

        public string DurationTooltip =>
            $"Horodatage : {Safe(_time)}\n" +
            $"Durée : {Safe(_duration)}\n" +
            $"Environnement : {Safe(_env)}";

        public string FullMessageTooltip =>
            !string.IsNullOrWhiteSpace(_recommendedAction)
                ? $"{_diagnosticSummary}\n\nAction recommandée :\n{_recommendedAction}"
                : _diagnosticSummary;

        public string LisaAndDemandDisplay
        {
            get
            {
                bool hasLisa = !string.IsNullOrWhiteSpace(_lisaId) && _lisaId != "-" && _lisaId != "N/A";
                bool hasDem = !string.IsNullOrWhiteSpace(_demandId) && _demandId != "-" && _demandId != "N/A";
                if (hasLisa && hasDem) return $"{_lisaId} / {_demandId}";
                if (hasLisa) return _lisaId;
                if (hasDem) return _demandId;
                return "-";
            }
        }

        public string CompactProductChannelDisplay
        {
            get
            {
                string prod = ProductProcessDisplay;
                string chan = ChannelPaymentDisplay;
                if (prod != "-" && chan != "-") return $"{prod} · {chan}";
                if (prod != "-") return prod;
                return chan;
            }
        }

        public string ProductProcessDisplay
        {
            get
            {
                bool hasProd = !string.IsNullOrWhiteSpace(_productCode) && _productCode != "-";
                bool hasProc = !string.IsNullOrWhiteSpace(_processCode) && _processCode != "-";
                if (hasProd && hasProc) return $"{_productCode} ({_processCode})";
                if (hasProd) return _productCode;
                if (hasProc) return _processCode;
                return "-";
            }
        }

        public string ChannelPaymentDisplay
        {
            get
            {
                string channelLabel = _businessChannel switch
                {
                    "BANK" => "BANK",
                    "BROKER_NEW_GEN" => "BROKER",
                    _ => !string.IsNullOrWhiteSpace(_businessChannel) && _businessChannel != "UNKNOWN"
                        ? _businessChannel
                        : "-"
                };

                bool hasBucp = !string.IsNullOrWhiteSpace(_bucp) && _bucp != "-";
                bool hasCmd = !string.IsNullOrWhiteSpace(_cmdpmt) && _cmdpmt != "-";

                if (hasBucp || hasCmd)
                {
                    return $"{channelLabel} ({(hasBucp ? _bucp : "-")}/{(hasCmd ? _cmdpmt : "-")})";
                }

                return channelLabel;
            }
        }

        /// <summary>
        /// Met à jour sur place toutes les propriétés modifiées depuis un nouvel état sans recréer la ligne du DataGrid.
        /// </summary>
        public void ApplyFrom(ActivationHistoryItem source)
        {
            ArgumentNullException.ThrowIfNull(source);

            if (!string.IsNullOrWhiteSpace(source.LogicalContractKey))
            {
                LogicalContractKey = source.LogicalContractKey;
            }

            // Conserver le numéro de ligne Excel initial si la mise à jour vient d'une relance Passe 2 sans numéro de ligne
            if (source.RowSortOrder < 999999 || RowSortOrder >= 999999)
            {
                RowNum = source.RowNum;
                RowSortOrder = source.RowSortOrder;
            }

            Time = source.Time;
            Env = source.Env;
            if (!string.IsNullOrWhiteSpace(source.InputId))
            {
                InputId = source.InputId;
            }
            if (source.DemandId != "-")
            {
                DemandId = source.DemandId;
            }
            if (source.DemandStatus != "-")
            {
                DemandStatus = source.DemandStatus;
            }
            if (source.UconId != "-")
            {
                UconId = source.UconId;
            }
            if (source.LisaId != "-")
            {
                LisaId = source.LisaId;
            }
            if (!string.IsNullOrWhiteSpace(source.ContractId) && source.ContractId != "-")
            {
                ContractId = source.ContractId;
            }
            if (source.JclContract != "-")
            {
                JclContract = source.JclContract;
            }
            if (source.ProductCode != "-")
            {
                ProductCode = source.ProductCode;
            }
            if (source.ProcessCode != "-")
            {
                ProcessCode = source.ProcessCode;
            }
            if (source.ChannelCode != "-")
            {
                ChannelCode = source.ChannelCode;
            }
            if (!string.IsNullOrWhiteSpace(source.BusinessChannel))
            {
                BusinessChannel = source.BusinessChannel;
            }
            if (source.DistributionChannel != DistributionChannel.Unknown)
            {
                DistributionChannel = source.DistributionChannel;
            }
            if (source.ProductCategory != ContractProductCategory.Unknown)
            {
                ProductCategory = source.ProductCategory;
            }
            CategoryDisplay = source._categoryDisplay;
            BranchDisplay = source._branchDisplay;

            if (source.Bucp != "-")
            {
                Bucp = source.Bucp;
            }
            if (source.Cmdpmt != "-")
            {
                Cmdpmt = source.Cmdpmt;
            }
            if (source.RunDate != "-")
            {
                RunDate = source.RunDate;
            }
            if (source.RoutingRule != "-")
            {
                RoutingRule = source.RoutingRule;
            }
            Premium = source.Premium;
            FundsSummary = source.FundsSummary;
            IsBranch23 = source.IsBranch23;
            LastExecutedJcl = source.LastExecutedJcl;
            NextPlannedJcl = source.NextPlannedJcl;
            PlannedJclSummary = source.PlannedJclSummary;
            StepsInfo = source.StepsInfo;
            DurationMs = source.DurationMs;
            Duration = source.Duration;
            Status = source.Status;
            DiagnosticSummary = source.DiagnosticSummary;
            RecommendedAction = source.RecommendedAction;
            FullTrace = source.FullTrace;
        }

        private void RaiseStatusDependentProperties()
        {
            OnPropertyChanged(nameof(StatusVisualKind));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(IsPausedBroker));
            OnPropertyChanged(nameof(IsMissingInScnttAfterD2));
            OnPropertyChanged(nameof(ShowQuickResumeBroker));
            OnPropertyChanged(nameof(CanQuickResumeBroker));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsGreen));
            OnPropertyChanged(nameof(MatchesActiveOrReadyFilter));
            OnPropertyChanged(nameof(MatchesBrokerWebFilter));
            OnPropertyChanged(nameof(MatchesCompletedActiveFilter));
            OnPropertyChanged(nameof(MatchesErrorFilter));
            OnPropertyChanged(nameof(JclProgressDisplay));
        }

        public static int ParseRowOrder(string? rowNum)
        {
            if (string.IsNullOrWhiteSpace(rowNum))
            {
                return 999999;
            }

            string trimmed = rowNum.Trim().TrimStart('#');
            return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
                ? parsed
                : 999999;
        }

        private static string Safe(string? value) =>
            string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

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
