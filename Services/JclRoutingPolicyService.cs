using AutoActivator.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace AutoActivator.Services
{
    /// <summary>
    /// Décision immuable de routage JCL par profil de contrat et par passe d'exécution.
    /// </summary>
    public sealed record JclRoutingDecision
    {
        public ContractProductCategory ProductCategory { get; init; } =
            ContractProductCategory.Unknown;

        public DistributionChannel DistributionChannel { get; init; } =
            DistributionChannel.Unknown;

        public ActivationExecutionPhase ExecutionPhase { get; init; } =
            ActivationExecutionPhase.StandardOrMixedPass;

        public ActivationJobSelection EffectiveSelection { get; init; } =
            ActivationJobSelection.PremeliaOnly();

        public bool PauseBeforeD0ForBrokerWeb { get; init; }

        public bool RequireImmediateScnttGuardAfterD2 { get; init; }

        public string NextPlannedJcl { get; init; } = "-";

        public IReadOnlyList<string> DeferredBrokerPostWebSteps { get; init; } =
            Array.Empty<string>();

        public IReadOnlyList<string> AppliedInvariantLocks { get; init; } =
            Array.Empty<string>();

        public string PlannedSequenceSummary { get; init; } = string.Empty;

        public string DiagnosticSummary { get; init; } = string.Empty;
    }

    /// <summary>
    /// Moteur pur, déterministe et sans I/O de routage strict des JCL par profil de contrat.
    /// Applique systématiquement les 4 verrous invariants de sécurité métier, y compris
    /// lorsque l'utilisateur lance « tous les jobs » sur un batch hétérogène :
    /// - Verrou 1 : Aucun job fonds/VNI (SQL VNI, LVDQFG03, LVDQFG01, LVD1PE01) sur C01_Branch21 ni C05_WithoutFunds.
    /// - Verrou 2 : Aucun job de facturation (ADDPRCT, SQL PRCTT0, LVPP06U, LVPG22U) sur C05.
    /// - Verrou 3 : Pause automatique obligatoire avant LI1J04D0 en Passe 1 sur tout contrat Broker.
    /// - Verrou 4 : Reprise stricte à partir de LI1J04D0 en Passe 2 Broker + garde-fou LV.SCNTT0 immédiat post-D2.
    /// </summary>
    public sealed class JclRoutingPolicyService
    {
        public static JclRoutingPolicyService Default { get; } = new();

        public JclRoutingDecision Resolve(
            ContractProductCategory productCategory,
            DistributionChannel distributionChannel,
            ActivationExecutionPhase executionPhase,
            string? processCode = null,
            string? productCode = null,
            int activeFundFeatureCount = 0,
            IReadOnlyCollection<string>? resolvedFunds = null,
            ActivationJobSelection? requestedSelection = null,
            bool skipPrime = false,
            bool branch23ActivationOnly = false,
            bool forceWithFunds = false,
            bool isAlreadyActiveInLisa = false)
        {
            ContractProductCategory effectiveCategory = productCategory != ContractProductCategory.Unknown
                ? productCategory
                : ContractProfileClassifier.ResolveCategory(
                    processCode,
                    productCode,
                    activeFundFeatureCount,
                    resolvedFunds,
                    forceWithFunds);

            ActivationExecutionPhase effectivePhase = skipPrime &&
                                                      executionPhase == ActivationExecutionPhase.StandardOrMixedPass
                ? ActivationExecutionPhase.SkipPrimeReplay
                : executionPhase;

            ActivationJobSelection selection = (requestedSelection ?? BuildDefaultSelectionForCategory(effectiveCategory))
                .Clone();

            var locks = new List<string>();

            bool isC05 = effectiveCategory.IsC05() || ContractProfileClassifier.IsC05Process(processCode);
            bool allowsFundsAndVni =
                effectiveCategory.RequiresFundsAndVniJobs() &&
                !branch23ActivationOnly;

            // =========================================================================
            // VERROU INVARIANT 1 : Interdiction absolue de SQL VNI / LVDQ hors profils Avec Fonds
            // =========================================================================
            if (!allowsFundsAndVni)
            {
                if (selection.HasAnyBranch23Step)
                {
                    locks.Add(branch23ActivationOnly
                        ? "LOCK_1_BRANCH23_ACTIVATION_ONLY_NO_LVDQ"
                        : $"LOCK_1_NO_FUNDS_JCL_ON_{effectiveCategory}");
                }

                selection.RunLvdqFg03 = false;
                selection.RunBranch23SqlVni = false;
                selection.RunLvdqFg01 = false;
                selection.RunLvd1Pe01 = false;
            }

            // =========================================================================
            // VERROU INVARIANT 2 : Interdiction absolue de la facturation sur C05 (ou SkipPrime)
            // =========================================================================
            if (isC05 || skipPrime || effectivePhase == ActivationExecutionPhase.SkipPrimeReplay)
            {
                if (selection.HasAnyBillingJob)
                {
                    locks.Add(isC05
                        ? "LOCK_2_NO_BILLING_JCL_ON_C05"
                        : "LOCK_2_SKIP_PRIME_NO_BILLING");
                }

                selection.RunAddPrct = false;
                selection.UseSqlPrctInsert = false;
                selection.RunLvpp06u = false;
                selection.RunLvpg22u = false;
            }

            // =========================================================================
            // VERROU INVARIANT 4 : Passe 2 de reprise Broker à partir de LI1J04D0
            // =========================================================================
            if (effectivePhase == ActivationExecutionPhase.BrokerResumeFromD0)
            {
                locks.Add("LOCK_4_BROKER_RESUME_FROM_D0_NO_BILLING_REPLAY");

                selection.RunAddPrct = false;
                selection.UseSqlPrctInsert = false;
                selection.RunLvpp06u = false;
                selection.RunLvpg22u = false;

                if (requestedSelection == null || !requestedSelection.IsBranch23OnlySelection)
                {
                    selection.RunLi1j04d0 = requestedSelection?.RunLi1j04d0 ?? true;
                    selection.RunLi1j04d2 = requestedSelection?.RunLi1j04d2 ?? true;
                }

                if (allowsFundsAndVni)
                {
                    selection.RunLvdqFg03 = requestedSelection?.RunLvdqFg03 ?? true;
                    selection.RunBranch23SqlVni = requestedSelection?.RunBranch23SqlVni ?? true;
                    selection.RunLvdqFg01 = requestedSelection?.RunLvdqFg01 ?? true;
                    selection.RunLvd1Pe01 = requestedSelection?.RunLvd1Pe01 ?? false;
                }
                else
                {
                    selection.RunLvdqFg03 = false;
                    selection.RunBranch23SqlVni = false;
                    selection.RunLvdqFg01 = false;
                    selection.RunLvd1Pe01 = false;
                }

                locks.Add("LOCK_4_IMMEDIATE_SCNTT0_GUARD_AFTER_D2");

                string resumeSummary = BuildStepSummaryWithGuard(selection, allowsFundsAndVni, requireScnttGuard: true);

                return new JclRoutingDecision
                {
                    ProductCategory = effectiveCategory,
                    DistributionChannel = distributionChannel,
                    ExecutionPhase = effectivePhase,
                    EffectiveSelection = selection,
                    PauseBeforeD0ForBrokerWeb = false,
                    RequireImmediateScnttGuardAfterD2 = true,
                    NextPlannedJcl = FirstPlannedStepOrDash(selection, allowsFundsAndVni),
                    DeferredBrokerPostWebSteps = Array.Empty<string>(),
                    AppliedInvariantLocks = locks,
                    PlannedSequenceSummary = resumeSummary,
                    DiagnosticSummary = BuildDiagnosticSummary(
                        effectiveCategory,
                        distributionChannel,
                        effectivePhase,
                        pauseBeforeD0: false,
                        requireScnttGuard: true,
                        resumeSummary,
                        locks)
                };
            }

            // =========================================================================
            // VERROU INVARIANT 3 : Pause obligatoire avant LI1J04D0 en Passe 1 sur canal Broker
            // =========================================================================
            bool isExplicitPostWebManualSubset =
                !isC05 &&
                requestedSelection != null &&
                !requestedSelection.HasAnyBillingJob &&
                (requestedSelection.HasAnyImsJob || requestedSelection.HasAnyBranch23Step);

            bool shouldPauseBrokerBeforeD0 =
                effectivePhase == ActivationExecutionPhase.StandardOrMixedPass &&
                distributionChannel == DistributionChannel.Broker &&
                !isAlreadyActiveInLisa &&
                !isExplicitPostWebManualSubset;

            if (shouldPauseBrokerBeforeD0)
            {
                locks.Add("LOCK_3_BROKER_PAUSE_BEFORE_LI1J04D0");

                ActivationJobSelection pass2Projection = ActivationJobSelection.ForBrokerResumeFromD0(
                    includeFundsAndVni: allowsFundsAndVni,
                    includeOptionalPe01: allowsFundsAndVni && (requestedSelection?.RunLvd1Pe01 ?? false));

                IReadOnlyList<string> deferredSteps = pass2Projection.ToOrderedStepNames(includeBranch23: allowsFundsAndVni);

                selection.RunLi1j04d0 = false;
                selection.RunLi1j04d2 = false;
                selection.RunLvdqFg03 = false;
                selection.RunBranch23SqlVni = false;
                selection.RunLvdqFg01 = false;
                selection.RunLvd1Pe01 = false;

                string pass1Part = selection.HasAnyBillingJob
                    ? $"{selection.ToShortSummary(includeBranch23: false)} -> [PAUSE WEB BROKER]"
                    : "[PAUSE WEB BROKER (0 JCL pré-D0)]";

                string pass2Part = BuildStepSummaryWithGuard(
                    pass2Projection,
                    allowsFundsAndVni,
                    requireScnttGuard: true);

                string fullPlannedSummary = $"Passe 1: {pass1Part} || Passe 2: {pass2Part}";

                return new JclRoutingDecision
                {
                    ProductCategory = effectiveCategory,
                    DistributionChannel = distributionChannel,
                    ExecutionPhase = effectivePhase,
                    EffectiveSelection = selection,
                    PauseBeforeD0ForBrokerWeb = true,
                    RequireImmediateScnttGuardAfterD2 = true,
                    NextPlannedJcl = "LI1J04D0",
                    DeferredBrokerPostWebSteps = deferredSteps,
                    AppliedInvariantLocks = locks,
                    PlannedSequenceSummary = fullPlannedSummary,
                    DiagnosticSummary = BuildDiagnosticSummary(
                        effectiveCategory,
                        distributionChannel,
                        effectivePhase,
                        pauseBeforeD0: true,
                        requireScnttGuard: true,
                        fullPlannedSummary,
                        locks)
                };
            }

            // Exécution continue (Banque ou Rejeu explicite post-Web)
            bool requireImmediateScnttGuard =
                (allowsFundsAndVni && selection.HasAnyBranch23Step) ||
                distributionChannel == DistributionChannel.Broker;

            if (requireImmediateScnttGuard && selection.RunLi1j04d2)
            {
                locks.Add("GUARD_SCNTT0_IMMEDIATE_AFTER_D2");
            }

            string continuousSummary = BuildStepSummaryWithGuard(
                selection,
                allowsFundsAndVni,
                requireScnttGuard: requireImmediateScnttGuard && selection.RunLi1j04d2 && selection.HasAnyBranch23Step);

            return new JclRoutingDecision
            {
                ProductCategory = effectiveCategory,
                DistributionChannel = distributionChannel,
                ExecutionPhase = effectivePhase,
                EffectiveSelection = selection,
                PauseBeforeD0ForBrokerWeb = false,
                RequireImmediateScnttGuardAfterD2 = requireImmediateScnttGuard,
                NextPlannedJcl = isAlreadyActiveInLisa
                    ? "-"
                    : FirstPlannedStepOrDash(selection, allowsFundsAndVni),
                DeferredBrokerPostWebSteps = Array.Empty<string>(),
                AppliedInvariantLocks = locks,
                PlannedSequenceSummary = continuousSummary,
                DiagnosticSummary = BuildDiagnosticSummary(
                    effectiveCategory,
                    distributionChannel,
                    effectivePhase,
                    pauseBeforeD0: false,
                    requireScnttGuard: requireImmediateScnttGuard,
                    continuousSummary,
                    locks)
            };
        }

        public string BuildPlannedPreview(
            ContractProductCategory category,
            DistributionChannel channel,
            string? processCode = null,
            bool isAlreadyActiveInLisa = false)
        {
            if (isAlreadyActiveInLisa)
            {
                return "Contrat déjà actif en LISA (aucun JCL requis)";
            }

            JclRoutingDecision decision = Resolve(
                productCategory: category,
                distributionChannel: channel,
                executionPhase: ActivationExecutionPhase.StandardOrMixedPass,
                processCode: processCode,
                activeFundFeatureCount: category.RequiresFundsAndVniJobs() ? 1 : 0,
                isAlreadyActiveInLisa: false);

            return decision.PlannedSequenceSummary;
        }

        private static ActivationJobSelection BuildDefaultSelectionForCategory(
            ContractProductCategory category)
        {
            return category switch
            {
                ContractProductCategory.C01_Branch23 => ActivationJobSelection.ForC01Branch23Full(),
                ContractProductCategory.C05_WithoutFunds => ActivationJobSelection.ForC05WithoutFunds(),
                ContractProductCategory.C05_WithFunds => ActivationJobSelection.ForC05WithFunds(),
                _ => ActivationJobSelection.ForC01Branch21Full()
            };
        }

        private static string BuildStepSummaryWithGuard(
            ActivationJobSelection selection,
            bool includeBranch23,
            bool requireScnttGuard)
        {
            var parts = new List<string>();
            if (selection.RunAddPrct) parts.Add("ADDPRCT");
            if (selection.UseSqlPrctInsert) parts.Add("SQL:PRCTT0");
            if (selection.RunLvpp06u) parts.Add("LVPP06U");
            if (selection.RunLvpg22u) parts.Add("LVPG22U");
            if (selection.RunLi1j04d0) parts.Add("LI1J04D0");
            if (selection.RunLi1j04d2) parts.Add("LI1J04D2");

            if (requireScnttGuard && selection.RunLi1j04d2)
            {
                parts.Add("[SCNTT0=4]");
            }

            if (includeBranch23)
            {
                if (selection.RunBranch23SqlVni) parts.Add("SQL:VNI");
                if (selection.RunLvdqFg03) parts.Add("LVDQFG03(N)");
                if (selection.RunLvdqFg01) parts.Add("LVDQFG01(N+2)");
                if (selection.RunLvd1Pe01) parts.Add("LVD1PE01");
            }

            return parts.Count == 0
                ? "Aucun job sélectionné"
                : string.Join(" -> ", parts);
        }

        private static string FirstPlannedStepOrDash(
            ActivationJobSelection selection,
            bool includeBranch23)
        {
            IReadOnlyList<string> ordered = selection.ToOrderedStepNames(includeBranch23);
            return ordered.Count > 0 ? ordered[0] : "-";
        }

        private static string BuildDiagnosticSummary(
            ContractProductCategory category,
            DistributionChannel channel,
            ActivationExecutionPhase phase,
            bool pauseBeforeD0,
            bool requireScnttGuard,
            string sequence,
            IReadOnlyCollection<string> locks)
        {
            string locksText = locks.Count == 0
                ? "NONE"
                : string.Join(",", locks);

            return
                $"Profile={category} | Channel={channel} | Phase={phase} | " +
                $"BrokerPause={(pauseBeforeD0 ? "YES" : "NO")} | " +
                $"ScnttPostD2Guard={(requireScnttGuard ? "YES" : "NO")} | " +
                $"Locks=[{locksText}] | Sequence={sequence}";
        }
    }
}
