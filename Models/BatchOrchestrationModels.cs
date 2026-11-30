using AutoActivator.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace AutoActivator.Models
{
    /// <summary>
    /// Résultat complet et prêt pour l'UI de la pré-analyse SQL d'un identifiant unitaire
    /// (Demand ID ou N° de contrat) via ActivationDataService.PreAnalyzeSingleInputAsync.
    /// </summary>
    public sealed class SingleInputPreAnalysisResult
    {
        public string RawInput { get; init; } = string.Empty;

        public bool IsDemandId { get; init; }

        /// <summary>
        /// Environnement complet normalisé ("D000" ou "Q000").
        /// </summary>
        public string Environment { get; init; } = "Q000";

        public ActivationLookupResult Lookup { get; init; } = new();

        public PreActivationRoutingInfo? PreActivationRouting { get; init; }

        public AutomaticActivationPlan Plan { get; init; } = null!;

        public JclRoutingDecision JclDecision { get; init; } = new();

        public IReadOnlyList<ActivationPlanIssue> ValidationIssues { get; init; } =
            Array.Empty<ActivationPlanIssue>();

        public ContractProductCategory ProductCategory => JclDecision.ProductCategory;

        public DistributionChannel DistributionChannel => JclDecision.DistributionChannel;

        public bool IsAlreadyActive => Plan.IsAlreadyActive;

        public bool WillPauseBeforeD0ForBrokerWeb => JclDecision.PauseBeforeD0ForBrokerWeb;

        public bool HasBlockingIssues => ValidationIssues.Any(i => i.IsBlocking);

        public bool IsReadyForExecution =>
            Lookup.FoundInElia &&
            !string.IsNullOrWhiteSpace(Plan.ContractNumber) &&
            !IsAlreadyActive &&
            !HasBlockingIssues;
    }

    /// <summary>
    /// Groupe d'ordonnancement prioritaire calculé à l'issue de la Sous-phase A (Pré-analyse SQL)
    /// pour l'exécution intelligente de la Sous-phase B (Batch mixte Banque / Broker).
    /// </summary>
    public enum BatchExecutionGroup
    {
        /// <summary>
        /// Contrat introuvable ou bloqué par la validation métier avant soumission JCL.
        /// </summary>
        BlockedOrInvalid = 0,

        /// <summary>
        /// Contrat déjà actif en LISA (LV.SCNTT0 C_ETAT_CNT = '4') — aucun JCL à lancer.
        /// </summary>
        AlreadyActive = 1,

        /// <summary>
        /// Priorité 1 immédiate : Contrat C05 Broker (0 JCL pré-D0, zéro attente Mainframe) -> mise en file Broker instantanée.
        /// </summary>
        BrokerZeroPreD0ImmediateQueue = 2,

        /// <summary>
        /// Priorité 2 Mainframe : Contrat C01/C02/C03 Broker -> exécute ADDPRCT -> LVPP06U -> LVPG22U en priorité sur Mainframe,
        /// puis rejoint immédiatement la file Broker avant LI1J04D0.
        /// </summary>
        BrokerWithPreD0Priority = 3,

        /// <summary>
        /// Priorité 3 continue : Contrat Banque (C01 B21, C01 B23, C05 Sans Fonds, C05 Avec Fonds) ou rejeu explicite ->
        /// exécution complète de bout en bout sans interruption.
        /// </summary>
        BankContinuousExecution = 4
    }

    /// <summary>
    /// Ligne pré-analysée d'un fichier Batch (Sous-phase A), utilisable directement par l'UI (aperçu du lot)
    /// et par l'orchestrateur d'exécution prioritaire (Sous-phase B).
    /// </summary>
    public sealed class BatchPreAnalyzedRow
    {
        public int RowNumber { get; init; }

        public string RawInput { get; init; } = string.Empty;

        public string TestId { get; init; } = string.Empty;

        public bool IsDemandId { get; init; }

        public string Environment { get; init; } = "Q000";

        public ActivationLookupResult Lookup { get; init; } = new();

        public PreActivationRoutingInfo? Routing { get; init; }

        public AutomaticActivationPlan? Plan { get; init; }

        public JclRoutingDecision JclDecision { get; init; } = new();

        public BatchExecutionGroup ExecutionGroup { get; init; } =
            BatchExecutionGroup.BlockedOrInvalid;

        public ContractActivationTrace Trace { get; init; } = new();

        public bool? Branch23Override { get; init; }

        public ContractProductCategory? CategoryOverride { get; init; }

        public string? RowFunds { get; init; }

        public IReadOnlyDictionary<string, string> EffectiveOverrides { get; init; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string BlockingReason { get; init; } = string.Empty;

        public ContractProductCategory ProductCategory => Trace.ProductCategory;

        public DistributionChannel DistributionChannel => Trace.DistributionChannel;

        public bool RequiresMainframeSessionInPass1 =>
            ExecutionGroup == BatchExecutionGroup.BrokerWithPreD0Priority ||
            (ExecutionGroup == BatchExecutionGroup.BankContinuousExecution &&
             JclDecision.EffectiveSelection.HasAnyStep);
    }

    /// <summary>
    /// Synthèse structurée d'une pré-analyse SQL complète d'un lot Excel/CSV (PreAnalyzeBatchAsync).
    /// </summary>
    public sealed class BatchPreAnalysisSummary
    {
        public string FilePath { get; init; } = string.Empty;

        public string Environment { get; init; } = "Q000";

        public DateTime AnalyzedAt { get; init; } = DateTime.Now;

        public long DurationMs { get; init; }

        public IReadOnlyList<BatchPreAnalyzedRow> Rows { get; init; } =
            Array.Empty<BatchPreAnalyzedRow>();

        public int TotalCount => Rows.Count;

        public int ReadyCount => Rows.Count(r =>
            r.ExecutionGroup is BatchExecutionGroup.BrokerZeroPreD0ImmediateQueue
                or BatchExecutionGroup.BrokerWithPreD0Priority
                or BatchExecutionGroup.BankContinuousExecution);

        public int AlreadyActiveCount =>
            Rows.Count(r => r.ExecutionGroup == BatchExecutionGroup.AlreadyActive);

        public int BlockedCount =>
            Rows.Count(r => r.ExecutionGroup == BatchExecutionGroup.BlockedOrInvalid);

        public int C01Branch21Count =>
            Rows.Count(r => r.ProductCategory == ContractProductCategory.C01_Branch21);

        public int C01Branch23Count =>
            Rows.Count(r => r.ProductCategory == ContractProductCategory.C01_Branch23);

        public int C05WithoutFundsCount =>
            Rows.Count(r => r.ProductCategory == ContractProductCategory.C05_WithoutFunds);

        public int C05WithFundsCount =>
            Rows.Count(r => r.ProductCategory == ContractProductCategory.C05_WithFunds);

        public int BankCount =>
            Rows.Count(r => r.DistributionChannel == DistributionChannel.Bank);

        public int BrokerCount =>
            Rows.Count(r => r.DistributionChannel == DistributionChannel.Broker);

        public int ImmediateC05BrokerCount =>
            Rows.Count(r => r.ExecutionGroup == BatchExecutionGroup.BrokerZeroPreD0ImmediateQueue);

        public int PriorityC01BrokerCount =>
            Rows.Count(r => r.ExecutionGroup == BatchExecutionGroup.BrokerWithPreD0Priority);

        public bool AnyRequiresMainframeSessionInPass1 =>
            Rows.Any(r => r.RequiresMainframeSessionInPass1);

        public bool AnyRequiresFundsTemplatesInPass1 =>
            Rows.Any(r =>
                r.ExecutionGroup == BatchExecutionGroup.BankContinuousExecution &&
                r.ProductCategory.RequiresFundsAndVniJobs() &&
                r.JclDecision.EffectiveSelection.HasAnyBranch23Step);
    }
}
