using System;
using System.Collections.Generic;
using System.Globalization;

namespace AutoActivator.Models
{
    /// <summary>
    /// Résultat de la résolution initiale d'un contrat ou d'un Demand ID.
    /// Contient les identifiants ELIA et LISA, le numéro de contrat JCL,
    /// les informations de prime et le profil exact de routing (C01 B21/B23,
    /// C05 Sans/Avec Fonds, Banque vs Broker).
    /// </summary>
    public sealed class ActivationLookupResult
    {
        private ContractProductCategory _productCategory = ContractProductCategory.Unknown;

        public string RawInput { get; set; } = string.Empty;

        public bool IsDemandId { get; set; }

        public bool FoundInElia { get; set; }

        public string ContractNumber { get; set; } = string.Empty;

        public string JclContract { get; set; } = string.Empty;

        public string EliaUconId { get; set; } = "N/A";

        public string DemandId { get; set; } = "N/A";

        public string LisaInternalId { get; set; } = "N/A";

        public string LisaContractNumber { get; set; } = "N/A";

        public string PremiumSequence { get; set; } = "N/A";

        public string RawPremium { get; set; } = "0";

        public string NetPremium { get; set; } = "0";

        public string ResolvedEnvironment { get; set; } = string.Empty;

        public string ProductCode { get; set; } = string.Empty;

        public string ProcessCode { get; set; } = string.Empty;

        public string ChannelCode { get; set; } = string.Empty;

        public string ApplicationChannelCode { get; set; } = string.Empty;

        public string DemandStatus { get; set; } = string.Empty;

        public string PaymentMethodCode { get; set; } = string.Empty;

        public ActivationPaymentChannel PaymentChannel { get; set; } =
            ActivationPaymentChannel.Unknown;

        public string BusinessChannel { get; set; } = string.Empty;

        public string Bucp { get; set; } = string.Empty;

        public string Cmdpmt { get; set; } = string.Empty;

        public string RoutingRule { get; set; } = string.Empty;

        public string RoutingSource { get; set; } = string.Empty;

        public string RunDate { get; set; } = string.Empty;

        public string RunDateSource { get; set; } = string.Empty;

        public string PremiumGroupType { get; set; } = string.Empty;

        public DateTime? ContractStartDate { get; set; }

        public DateTime? FirstPaymentDate { get; set; }

        public DateTime? PaymentDate { get; set; }

        public DateTime? DemandCreationDate { get; set; }

        public int FundFeatureCount { get; set; }

        public int ActiveFundFeatureCount
        {
            get => FundFeatureCount;
            set => FundFeatureCount = Math.Max(0, value);
        }

        public int HistoricalFundFeatureCount { get; set; }

        public int FormulaFeatureCount { get; set; }

        public bool FundFeatureCountEvaluated { get; set; }

        public bool IsActiveInLisa { get; set; }

        public string LisaStateSummary { get; set; } = string.Empty;

        public List<string> ResolvedFunds { get; set; } = new List<string>();

        public string FundsSource { get; set; } = string.Empty;

        public ContractBranchClassification BranchClassification { get; set; } =
            ContractBranchClassification.Unknown;

        public BranchDetectionSource BranchDetectionSource { get; set; } =
            BranchDetectionSource.Unknown;

        public string BranchDetectionReason { get; set; } = string.Empty;

        public PreActivationRoutingStatus RoutingStatus { get; set; } =
            PreActivationRoutingStatus.Unknown;

        public string RoutingDiagnostic { get; set; } = string.Empty;

        public ContractProductCategory ProductCategory
        {
            get => _productCategory != ContractProductCategory.Unknown
                ? _productCategory
                : ContractProfileClassifier.ResolveCategory(
                    ProcessCode,
                    ProductCode,
                    FundFeatureCount,
                    ResolvedFunds,
                    forceWithFunds: !ContractProfileClassifier.IsC05Process(ProcessCode) &&
                                    (BranchClassification == ContractBranchClassification.Branch23 ||
                                     BranchClassification == ContractBranchClassification.CompositeWithFunds));
            set => _productCategory = value;
        }

        public DistributionChannel DistributionChannel =>
            ContractProfileClassifier.ResolveDistributionChannel(
                PaymentChannel,
                BusinessChannel,
                ChannelCode,
                Bucp,
                Cmdpmt);

        public bool IsBrokerChannel => DistributionChannel == DistributionChannel.Broker;

        public bool RequiresBrokerPauseBeforeD0 => IsBrokerChannel && !IsActiveInLisa;

        public string CategoryDisplay => ProductCategory.ToDisplayBadge(ProcessCode);

        public string PlannedJclSummary { get; set; } = string.Empty;

        public bool? IsBranch23
        {
            get
            {
                if (ProductCategory != ContractProductCategory.Unknown)
                {
                    return ProductCategory.RequiresFundsAndVniJobs();
                }

                return BranchClassification switch
                {
                    ContractBranchClassification.Branch23 => true,
                    ContractBranchClassification.CompositeWithFunds => true,
                    ContractBranchClassification.Standard => false,
                    _ => FundFeatureCount > 0 ? true : null
                };
            }
            set
            {
                if (!value.HasValue)
                {
                    return;
                }

                BranchClassification = value.Value
                    ? ContractBranchClassification.Branch23
                    : ContractBranchClassification.Standard;

                if (ContractProfileClassifier.IsC05Process(ProcessCode))
                {
                    _productCategory = value.Value
                        ? ContractProductCategory.C05_WithFunds
                        : ContractProductCategory.C05_WithoutFunds;
                }
                else if (ContractProfileClassifier.IsBillingProcess(ProcessCode) || !string.IsNullOrWhiteSpace(ProductCode))
                {
                    _productCategory = value.Value
                        ? ContractProductCategory.C01_Branch23
                        : ContractProductCategory.C01_Branch21;
                }

                if (BranchDetectionSource == BranchDetectionSource.Unknown)
                {
                    BranchDetectionSource = BranchDetectionSource.ManualOverride;
                }
            }
        }

        public string BranchDisplay =>
            ProductCategory.IsC05()
                ? CategoryDisplay
                : IsBranch23 == true
                    ? "Branche 23"
                    : IsBranch23 == false || !string.IsNullOrWhiteSpace(ProductCode) || FoundInElia
                        ? "Branche 21"
                        : "N/A";

        public string DbDiagnosticStatus { get; set; } = "N/A";

        public long LookupDurationMs { get; set; }

        public string DbError { get; set; } = string.Empty;

        public bool HasContractNumber => !IsMissingValue(ContractNumber);

        public bool HasJclContract => !IsMissingValue(JclContract);

        public bool HasEliaContract => FoundInElia && !IsMissingValue(EliaUconId);

        public bool HasLisaContract => !IsMissingValue(LisaInternalId);

        public bool HasPremium =>
            HasPositiveAmount(RawPremium) ||
            HasPositiveAmount(NetPremium);

        public bool HasFundFeatures => FundFeatureCount > 0;

        public bool HasResolvedPaymentRouting =>
            PaymentChannel != ActivationPaymentChannel.Unknown &&
            !string.IsNullOrWhiteSpace(Bucp) &&
            !string.IsNullOrWhiteSpace(Cmdpmt);

        public string ResolvedBusinessChannel => PaymentChannel switch
        {
            ActivationPaymentChannel.Bank => "BANK",
            ActivationPaymentChannel.BrokerNewGeneration => "BROKER_NEW_GEN",
            _ => string.IsNullOrWhiteSpace(BusinessChannel)
                ? "UNKNOWN"
                : BusinessChannel.Trim().ToUpperInvariant()
        };

        public bool IsReadyForActivation =>
            HasContractNumber &&
            HasJclContract &&
            HasEliaContract;

        public string ToDiagnosticSummary()
        {
            return
                $"Input={Display(RawInput)}, " +
                $"IsDemand={IsDemandId}, " +
                $"Environment={Display(ResolvedEnvironment)}, " +
                $"Demand={Display(DemandId)}, " +
                $"UCON={Display(EliaUconId)}, " +
                $"Contract={Display(ContractNumber)}, " +
                $"JCL={Display(JclContract)}, " +
                $"LISA={Display(LisaInternalId)}, " +
                $"Product={Display(ProductCode)}, " +
                $"Process={Display(ProcessCode)}, " +
                $"Category={CategoryDisplay} ({ProductCategory}), " +
                $"Channel={Display(ChannelCode)}, " +
                $"BusinessChannel={ResolvedBusinessChannel}, " +
                $"BrokerPause={(RequiresBrokerPauseBeforeD0 ? "YES" : "NO")}, " +
                $"BUCP/CMDPMT={Display(Bucp)}/{Display(Cmdpmt)}, " +
                $"RoutingRule={Display(RoutingRule)}, " +
                $"RunDate={Display(RunDate)}, " +
                $"RunDateSource={Display(RunDateSource)}, " +
                $"Premium={Display(RawPremium)}, " +
                $"PaymentMethod={Display(PaymentMethodCode)}, " +
                $"ActiveFundFeatures={FundFeatureCount}, " +
                $"HistoricalFundFeatures={HistoricalFundFeatureCount}, " +
                $"FormulaFeatures={FormulaFeatureCount}, " +
                $"Branch={BranchDisplay} ({BranchClassification}), " +
                $"Routing={RoutingStatus}, " +
                $"DBStatus={Display(DbDiagnosticStatus)}, " +
                $"Lookup={LookupDurationMs}ms";
        }

        public override string ToString() => ToDiagnosticSummary();

        private static bool HasPositiveAmount(string? value)
        {
            string normalized = (value ?? "0").Replace(",", ".").Trim();
            return decimal.TryParse(
                       normalized,
                       NumberStyles.Any,
                       CultureInfo.InvariantCulture,
                       out decimal amount) &&
                   amount > 0m;
        }

        private static bool IsMissingValue(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ||
                   string.Equals(value.Trim(), "N/A", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value.Trim(), "Not found", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value.Trim(), "Not resolved", StringComparison.OrdinalIgnoreCase);
        }

        private static string Display(string? value) =>
            IsMissingValue(value) ? "-" : value!.Trim();
    }
}
