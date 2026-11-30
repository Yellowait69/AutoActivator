using AutoActivator.Config;
using System;
using System.Collections.Generic;
using System.Linq;

namespace AutoActivator.Models
{
    /// <summary>
    /// Catégorie exacte de produit / processus déterminant la séquence JCL autorisée.
    /// </summary>
    public enum ContractProductCategory
    {
        Unknown = 0,

        /// <summary>
        /// Processus avec facturation préalable (C01 / C02 / C03) sans fonds actifs (Branche 21).
        /// Séquence : ADDPRCT -> LVPP06U -> LVPG22U -> LI1J04D0 -> LI1J04D2.
        /// </summary>
        C01_Branch21 = 1,

        /// <summary>
        /// Processus avec facturation préalable (C01 / C02 / C03) et fonds actifs (Branche 23).
        /// Séquence : ADDPRCT -> LVPP06U -> LVPG22U -> LI1J04D0 -> LI1J04D2 -> SQL VNI -> LVDQFG03 -> LVDQFG01.
        /// </summary>
        C01_Branch23 = 2,

        /// <summary>
        /// Processus direct C05 sans facturation et sans fonds actifs.
        /// Séquence : LI1J04D0 -> LI1J04D2 uniquement.
        /// </summary>
        C05_WithoutFunds = 3,

        /// <summary>
        /// Processus direct C05 sans facturation mais avec fonds actifs.
        /// Séquence : LI1J04D0 -> LI1J04D2 -> SQL VNI -> LVDQFG03 -> LVDQFG01.
        /// </summary>
        C05_WithFunds = 4
    }

    /// <summary>
    /// Canal de distribution métier déterminant l'exécution continue (Banque)
    /// ou scindée avec pause avant LI1J04D0 (Broker).
    /// </summary>
    public enum DistributionChannel
    {
        Unknown = 0,
        Bank = 1,
        Broker = 2
    }

    /// <summary>
    /// Cycle de vie complet d'un contrat dans le moteur d'activation unitaire et batch.
    /// </summary>
    public enum ContractExecutionLifecycleState
    {
        Unknown = 0,
        Queued = 1,
        PreAnalyzing = 2,
        Ready = 3,
        RunningPreD0 = 4,
        WaitingBrokerManualWeb = 5,
        RunningImsActivation = 6,
        RunningFundsAndVni = 7,
        CompletedSuccess = 8,
        PendingAsyncLisa = 9,
        AlreadyActive = 10,
        MissingInScnttAfterD2 = 11,
        Failed = 12,
        Cancelled = 13
    }

    /// <summary>
    /// Phase d'exécution demandée au moteur d'orchestration.
    /// </summary>
    public enum ActivationExecutionPhase
    {
        /// <summary>
        /// Passe 1 standard (Unitaire ou Batch mixte) :
        /// - Banque : exécution complète de bout en bout.
        /// - Broker : exécution uniquement des jobs préalables à LI1J04D0, puis mise en pause automatique.
        /// </summary>
        StandardOrMixedPass = 0,

        /// <summary>
        /// Passe 2 de reprise Broker après activation manuelle sur l'outil Web externe :
        /// démarre strictement à LI1J04D0 -> LI1J04D2 (+ VNI/LVDQ si catégorie avec fonds),
        /// avec garde-fou LV.SCNTT0 obligatoire immédiatement après LI1J04D2.
        /// </summary>
        BrokerResumeFromD0 = 1,

        /// <summary>
        /// Rejeu explicite Skip Prime demandé par l'opérateur :
        /// ignore la facturation et exécute directement à partir de LI1J04D0 sans pause pré-D0.
        /// </summary>
        SkipPrimeReplay = 2
    }

    /// <summary>
    /// Résultat du pré-contrôle SQL optionnel avant la relance d'un contrat Broker (Passe 2).
    /// Aucune colonne ELIA connue ne certifiant à 100 % l'action Web externe, NotAvailable renvoie
    /// la responsabilité de preuve métier au garde-fou LV.SCNTT0 post-LI1J04D2.
    /// </summary>
    public enum BrokerWebPreCheckStatus
    {
        NotAvailable = 0,
        ConfirmedActive = 1,
        WarningNotConfirmed = 2
    }

    public sealed record BrokerWebPreCheckResult(
        BrokerWebPreCheckStatus Status,
        string Detail);

    /// <summary>
    /// Règles pures et déterministes de classification des profils produits (C01/C05, B21/B23,
    /// Avec/Sans Fonds) et des canaux de distribution (Banque vs Broker).
    /// </summary>
    public static class ContractProfileClassifier
    {
        public static bool IsC05Process(string? processCode) =>
            string.Equals(NormalizeCode(processCode), "C05", StringComparison.OrdinalIgnoreCase);

        public static bool IsBillingProcess(string? processCode)
        {
            string normalized = NormalizeCode(processCode);
            return normalized is "C01" or "C02" or "C03";
        }

        /// <summary>
        /// Détermine la catégorie exacte du contrat avant son activation :
        /// - Pour C05 : la variante Avec Fonds vs Sans Fonds repose strictement sur la présence
        ///   effective de fonds actifs résolus (ou surcharge explicite), jamais sur une liste statique
        ///   de codes produits afin de protéger les contrats C05 souscrits sans fonds.
        /// - Pour C01/C02/C03 : combine les fonds actifs résolus et le référentiel KnownBranch23Products.
        /// </summary>
        public static ContractProductCategory ResolveCategory(
            string? processCode,
            string? productCode,
            int activeFundFeatureCount,
            IReadOnlyCollection<string>? resolvedFunds = null,
            bool forceWithFunds = false)
        {
            string normalizedProcess = NormalizeCode(processCode);
            string normalizedProduct = NormalizeCode(productCode);

            bool hasActiveResolvedFunds =
                forceWithFunds ||
                activeFundFeatureCount > 0 ||
                (resolvedFunds != null && resolvedFunds.Any(code => !string.IsNullOrWhiteSpace(code)));

            if (normalizedProcess == "C05")
            {
                return hasActiveResolvedFunds
                    ? ContractProductCategory.C05_WithFunds
                    : ContractProductCategory.C05_WithoutFunds;
            }

            bool isKnownBr23Product =
                !string.IsNullOrWhiteSpace(normalizedProduct) &&
                Settings.PreActivationRouting.IsKnownBranch23Product(normalizedProduct);

            if (IsBillingProcess(normalizedProcess))
            {
                return (hasActiveResolvedFunds || isKnownBr23Product)
                    ? ContractProductCategory.C01_Branch23
                    : ContractProductCategory.C01_Branch21;
            }

            if (!string.IsNullOrWhiteSpace(normalizedProduct) || hasActiveResolvedFunds)
            {
                return (hasActiveResolvedFunds || isKnownBr23Product)
                    ? ContractProductCategory.C01_Branch23
                    : ContractProductCategory.C01_Branch21;
            }

            return ContractProductCategory.Unknown;
        }

        public static DistributionChannel ResolveDistributionChannel(
            ActivationPaymentChannel paymentChannel,
            string? businessChannel = null,
            string? channelCode = null,
            string? bucp = null,
            string? cmdpmt = null)
        {
            if (paymentChannel == ActivationPaymentChannel.Bank)
            {
                return DistributionChannel.Bank;
            }

            if (paymentChannel == ActivationPaymentChannel.BrokerNewGeneration)
            {
                return DistributionChannel.Broker;
            }

            if (!string.IsNullOrWhiteSpace(channelCode))
            {
                string normalizedCode = Settings.ActivationAutomation.NormalizeChannelCode(channelCode);
                if (Settings.ActivationAutomation.IsBankChannel(normalizedCode))
                {
                    return DistributionChannel.Bank;
                }

                if (Settings.ActivationAutomation.IsBrokerNewGenerationChannel(normalizedCode))
                {
                    return DistributionChannel.Broker;
                }
            }

            if (!string.IsNullOrWhiteSpace(businessChannel))
            {
                string normalizedBus = businessChannel.Trim().ToUpperInvariant();
                if (normalizedBus is "BANK" or "BANK_P48LV" or "BANQUE")
                {
                    return DistributionChannel.Bank;
                }

                if (normalizedBus.StartsWith("BROKER", StringComparison.Ordinal) ||
                    normalizedBus == "COURTIER")
                {
                    return DistributionChannel.Broker;
                }
            }

            if (!string.IsNullOrWhiteSpace(bucp))
            {
                string normalizedBucp = bucp.Trim().PadLeft(5, '0');
                string normalizedCmd = (cmdpmt ?? string.Empty).Trim().ToUpperInvariant();

                if ((normalizedBucp == Settings.ActivationAutomation.BankBucp ||
                     normalizedBucp == Settings.ActivationAutomation.BankLegacyBucp) &&
                    (string.IsNullOrEmpty(normalizedCmd) || normalizedCmd == Settings.ActivationAutomation.BankCmdpmt))
                {
                    return DistributionChannel.Bank;
                }

                if ((normalizedBucp == Settings.ActivationAutomation.BrokerNewGenerationBucp &&
                     (string.IsNullOrEmpty(normalizedCmd) || normalizedCmd == Settings.ActivationAutomation.BrokerNewGenerationCmdpmt)) ||
                    (normalizedBucp == Settings.ActivationAutomation.BrokerLegacyBucp &&
                     (string.IsNullOrEmpty(normalizedCmd) ||
                      normalizedCmd == Settings.ActivationAutomation.BrokerLegacyCmdpmtX ||
                      normalizedCmd == Settings.ActivationAutomation.BrokerLegacyCmdpmtH)))
                {
                    return DistributionChannel.Broker;
                }
            }

            return DistributionChannel.Unknown;
        }

        public static bool IsC05(this ContractProductCategory category) =>
            category is ContractProductCategory.C05_WithoutFunds
                or ContractProductCategory.C05_WithFunds;

        public static bool RequiresBillingJobs(this ContractProductCategory category) =>
            category is ContractProductCategory.C01_Branch21
                or ContractProductCategory.C01_Branch23;

        public static bool RequiresFundsAndVniJobs(this ContractProductCategory category) =>
            category is ContractProductCategory.C01_Branch23
                or ContractProductCategory.C05_WithFunds;

        public static string ToDisplayBadge(
            this ContractProductCategory category,
            string? processCode = null)
        {
            string proc = NormalizeCode(processCode);
            string billingPrefix = proc is "C02" or "C03" ? proc : "C01";

            return category switch
            {
                ContractProductCategory.C01_Branch21 => $"{billingPrefix} B21",
                ContractProductCategory.C01_Branch23 => $"{billingPrefix} B23",
                ContractProductCategory.C05_WithoutFunds => "C05 Sans Fonds",
                ContractProductCategory.C05_WithFunds => "C05 Avec Fonds",
                _ => "Profil Inconnu"
            };
        }

        public static string ToDetailedLabel(
            this ContractProductCategory category,
            string? processCode = null)
        {
            string proc = NormalizeCode(processCode);
            string billingPrefix = proc is "C02" or "C03" ? proc : "C01";

            return category switch
            {
                ContractProductCategory.C01_Branch21 => $"{billingPrefix} — Branche 21 (Sans fonds)",
                ContractProductCategory.C01_Branch23 => $"{billingPrefix} — Branche 23 (Avec fonds)",
                ContractProductCategory.C05_WithoutFunds => "C05 — Sans Fonds (D0 + D2)",
                ContractProductCategory.C05_WithFunds => "C05 — Avec Fonds (D0 + D2 + VNI/LVDQ)",
                _ => "Catégorie non résolue"
            };
        }

        public static string ToChannelBadge(this DistributionChannel channel) =>
            channel switch
            {
                DistributionChannel.Bank => "BANQUE",
                DistributionChannel.Broker => "BROKER",
                _ => "INCONNU"
            };

        public static string ToStatusBadge(this ContractExecutionLifecycleState state) =>
            state switch
            {
                ContractExecutionLifecycleState.Queued => "EN FILE",
                ContractExecutionLifecycleState.PreAnalyzing => "ANALYSE SQL",
                ContractExecutionLifecycleState.Ready => "PRÊT",
                ContractExecutionLifecycleState.RunningPreD0 => "EN COURS (PRÉ-D0)",
                ContractExecutionLifecycleState.WaitingBrokerManualWeb => "PAUSE WEB BROKER",
                ContractExecutionLifecycleState.RunningImsActivation => "EN COURS (D0/D2)",
                ContractExecutionLifecycleState.RunningFundsAndVni => "EN COURS (FONDS)",
                ContractExecutionLifecycleState.CompletedSuccess => "ACTIVÉ",
                ContractExecutionLifecycleState.PendingAsyncLisa => "EN COURS LISA",
                ContractExecutionLifecycleState.AlreadyActive => "DÉJÀ ACTIF",
                ContractExecutionLifecycleState.MissingInScnttAfterD2 => "ABSENT SCNTT0 (WEB?)",
                ContractExecutionLifecycleState.Failed => "ÉCHEC",
                ContractExecutionLifecycleState.Cancelled => "ANNULÉ",
                _ => "-"
            };

        private static string NormalizeCode(string? value) =>
            string.IsNullOrWhiteSpace(value)
                ? string.Empty
                : value.Trim().ToUpperInvariant();
    }
}
