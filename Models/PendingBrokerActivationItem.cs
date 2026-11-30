using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace AutoActivator.Models
{
    /// <summary>
    /// État opérationnel d'un contrat dans la file d'attente Broker persistée (data/state/pending_broker_queue.json).
    /// </summary>
    public enum PendingBrokerQueueState
    {
        /// <summary>
        /// Passe 1 terminée avec succès avant LI1J04D0 : en attente de passage manuel en « Actif » sur la page Web externe.
        /// </summary>
        WaitingBrokerWeb = 0,

        /// <summary>
        /// Passe 2 lancée mais le contrat est absent (ou non à l'état 4) dans LV.SCNTT0 après LI1J04D2.
        /// Conservé dans la file avec alerte explicite afin de pouvoir le relancer en 1 clic après correction Web.
        /// </summary>
        MissingInScnttAfterD2 = 1,

        /// <summary>
        /// Passe 2 interrompue par une erreur JCL, SQL ou réseau.
        /// Conservé dans la file afin de permettre une relance sans perte de contexte.
        /// </summary>
        ResumeFailed = 2,

        /// <summary>
        /// Activation LISA confirmée (ACTIVÉ ou DÉJÀ ACTIF) ; destiné au retrait automatique / purge.
        /// </summary>
        Completed = 3
    }

    /// <summary>
    /// Instantané sérialisable d'une étape JCL pré-D0 exécutée lors de la Passe 1
    /// afin de reconstituer fidèlement la chronologie complète lors de la Passe 2.
    /// </summary>
    public sealed class PendingBrokerStepSnapshot
    {
        public int StepOrder { get; set; }
        public string JobName { get; set; } = string.Empty;
        public string SubJobName { get; set; } = "-";
        public string JclName { get; set; } = string.Empty;
        public string PhaseDescription { get; set; } = string.Empty;
        public string JobNum { get; set; } = "-";
        public string SubJobNum { get; set; } = string.Empty;
        public string Status { get; set; } = "Complete";
        public string ReturnCode { get; set; } = "0000";
        public string SubJobReturnCode { get; set; } = string.Empty;
        public DateTime? StartTime { get; set; }
        public DateTime? EndTime { get; set; }
        public long DurationMs { get; set; }
        public int PollCount { get; set; }
        public string ServerNode { get; set; } = "-";
        public string ServerRegion { get; set; } = string.Empty;
        public string BusinessChannel { get; set; } = string.Empty;
        public string Bucp { get; set; } = string.Empty;
        public string Cmdpmt { get; set; } = string.Empty;
        public string ChannelCode { get; set; } = string.Empty;
        public string RoutingRule { get; set; } = string.Empty;
        public bool IsBranch23Step { get; set; }
        public string DiagnosticHint { get; set; } = string.Empty;
        public string ErrorMessage { get; set; } = string.Empty;

        public static PendingBrokerStepSnapshot FromExecutionStep(JobStepExecutionInfo step)
        {
            ArgumentNullException.ThrowIfNull(step);

            return new PendingBrokerStepSnapshot
            {
                StepOrder = step.StepOrder,
                JobName = step.JobName ?? string.Empty,
                SubJobName = step.SubJobName ?? "-",
                JclName = step.JclName ?? string.Empty,
                PhaseDescription = step.PhaseDescription ?? string.Empty,
                JobNum = step.JobNum ?? "-",
                SubJobNum = step.SubJobNum ?? string.Empty,
                Status = step.Status ?? "Complete",
                ReturnCode = step.ReturnCode ?? "-",
                SubJobReturnCode = step.SubJobReturnCode ?? string.Empty,
                StartTime = step.StartTime,
                EndTime = step.EndTime,
                DurationMs = step.DurationMs,
                PollCount = step.PollCount,
                ServerNode = step.ServerNode ?? "-",
                ServerRegion = step.ServerRegion ?? string.Empty,
                BusinessChannel = step.BusinessChannel ?? string.Empty,
                Bucp = step.Bucp ?? string.Empty,
                Cmdpmt = step.Cmdpmt ?? string.Empty,
                ChannelCode = step.ChannelCode ?? string.Empty,
                RoutingRule = step.RoutingRule ?? string.Empty,
                IsBranch23Step = step.IsBranch23Step,
                DiagnosticHint = step.DiagnosticHint ?? string.Empty,
                ErrorMessage = step.ErrorMessage ?? string.Empty
            };
        }

        public JobStepExecutionInfo ToExecutionStep()
        {
            return new JobStepExecutionInfo
            {
                StepOrder = StepOrder,
                JobName = JobName ?? string.Empty,
                SubJobName = string.IsNullOrWhiteSpace(SubJobName) ? "-" : SubJobName,
                JclName = JclName ?? string.Empty,
                PhaseDescription = string.IsNullOrWhiteSpace(PhaseDescription)
                    ? $"[Passe 1 Pré-D0] {JobName}"
                    : (PhaseDescription.StartsWith("[Passe 1", StringComparison.OrdinalIgnoreCase)
                        ? PhaseDescription
                        : $"[Passe 1] {PhaseDescription}"),
                JobNum = string.IsNullOrWhiteSpace(JobNum) ? "-" : JobNum,
                SubJobNum = SubJobNum ?? string.Empty,
                Status = string.IsNullOrWhiteSpace(Status) ? "Complete" : Status,
                ReturnCode = string.IsNullOrWhiteSpace(ReturnCode) ? "-" : ReturnCode,
                SubJobReturnCode = SubJobReturnCode ?? string.Empty,
                StartTime = StartTime,
                EndTime = EndTime,
                DurationMs = DurationMs,
                PollCount = PollCount,
                ServerNode = string.IsNullOrWhiteSpace(ServerNode) ? "-" : ServerNode,
                ServerRegion = ServerRegion ?? string.Empty,
                BusinessChannel = BusinessChannel ?? string.Empty,
                Bucp = Bucp ?? string.Empty,
                Cmdpmt = Cmdpmt ?? string.Empty,
                ChannelCode = ChannelCode ?? string.Empty,
                RoutingRule = RoutingRule ?? string.Empty,
                IsBranch23Step = IsBranch23Step,
                DiagnosticHint = DiagnosticHint ?? string.Empty,
                ErrorMessage = ErrorMessage ?? string.Empty
            };
        }
    }

    /// <summary>
    /// Élément complet persisté dans data/state/pending_broker_queue.json pour la reprise Broker (Passe 2).
    /// Contient l'intégralité du contexte SQL/JCL résolu en Passe 1 afin d'exécuter LI1J04D0 -> LI1J04D2
    /// (+ VNI/LVDQ si applicable) sans aucune devinette risquée.
    /// </summary>
    public sealed class PendingBrokerActivationItem
    {
        public string QueueKey { get; set; } = string.Empty;

        /// <summary>
        /// Environnement complet normalisé ("D000" ou "Q000").
        /// </summary>
        public string Environment { get; set; } = "Q000";

        public int RowNum { get; set; }

        public string RawInput { get; set; } = string.Empty;

        public bool IsDemandId { get; set; }

        public string DemandId { get; set; } = string.Empty;

        /// <summary>
        /// Numéro de contrat externe formaté 3-7-2 (ex: "182-2728195-31") destiné au copier-coller Web.
        /// </summary>
        public string ContractFormatted372 { get; set; } = string.Empty;

        /// <summary>
        /// Numéro de contrat technique LISA / JCL sur 9 chiffres (NO_CNT).
        /// </summary>
        public string ContractNoCnt9 { get; set; } = string.Empty;

        public string UconId { get; set; } = string.Empty;

        public string ProductCode { get; set; } = string.Empty;

        public string ProcessCode { get; set; } = string.Empty;

        public string ChannelCode { get; set; } = string.Empty;

        public string ApplicationChannelCode { get; set; } = string.Empty;

        public string BusinessChannel { get; set; } = "BROKER_NEW_GEN";

        public string Bucp { get; set; } = string.Empty;

        public string Cmdpmt { get; set; } = string.Empty;

        public string RoutingRule { get; set; } = string.Empty;

        public ContractProductCategory ProductCategory { get; set; } =
            ContractProductCategory.Unknown;

        public List<string> ResolvedFunds { get; set; } = new();

        public string FundsSource { get; set; } = string.Empty;

        public int FundFeatureCount { get; set; }

        /// <summary>
        /// Date métier d'exécution DRUN au format yyyyMMdd.
        /// </summary>
        public string RunDate { get; set; } = string.Empty;

        public string RunDateSource { get; set; } = string.Empty;

        public string RawPremium { get; set; } = "0.00";

        public string NetPremium { get; set; } = "0.00";

        public string Cus { get; set; } = "MDEEM";

        public bool RequestedLvd1Pe01 { get; set; }

        public DateTime PausedAt { get; set; } = DateTime.Now;

        public DateTime LastUpdatedAt { get; set; } = DateTime.Now;

        public DateTime? LastResumeAttemptAt { get; set; }

        public int ResumeAttemptCount { get; set; }

        public PendingBrokerQueueState QueueState { get; set; } =
            PendingBrokerQueueState.WaitingBrokerWeb;

        public string LastStatus { get; set; } = "WAITING_BROKER_WEB";

        public string LastDiagnosticMessage { get; set; } = string.Empty;

        public string PreD0StepsSummary { get; set; } = string.Empty;

        public List<string> DeferredPostWebSteps { get; set; } = new();

        public List<PendingBrokerStepSnapshot> PreD0Steps { get; set; } = new();

        [JsonIgnore]
        public string ShortEnvironment =>
            Environment.StartsWith("D", StringComparison.OrdinalIgnoreCase) ? "D" : "Q";

        [JsonIgnore]
        public string CategoryDisplay =>
            ProductCategory.ToDisplayBadge(ProcessCode);

        [JsonIgnore]
        public bool RequiresFundsAndVni =>
            ProductCategory.RequiresFundsAndVniJobs();

        [JsonIgnore]
        public string FundsDisplay =>
            ResolvedFunds != null && ResolvedFunds.Count > 0
                ? string.Join(", ", ResolvedFunds)
                : (RequiresFundsAndVni ? $"Avec fonds ({FundFeatureCount})" : "-");

        [JsonIgnore]
        public bool HasAlert =>
            QueueState is PendingBrokerQueueState.MissingInScnttAfterD2
                or PendingBrokerQueueState.ResumeFailed;

        [JsonIgnore]
        public string StatusBadge => QueueState switch
        {
            PendingBrokerQueueState.WaitingBrokerWeb => "EN ATTENTE WEB",
            PendingBrokerQueueState.MissingInScnttAfterD2 => "ABSENT SCNTT0 (WEB?)",
            PendingBrokerQueueState.ResumeFailed => $"ÉCHEC REPRISE (#{ResumeAttemptCount})",
            PendingBrokerQueueState.Completed => "TERMINÉ",
            _ => LastStatus
        };

        [JsonIgnore]
        public string PausedAtDisplay =>
            PausedAt.ToString("dd/MM HH:mm:ss", CultureInfo.InvariantCulture);

        [JsonIgnore]
        public string ResumeStepsPreview =>
            DeferredPostWebSteps != null && DeferredPostWebSteps.Count > 0
                ? string.Join(" -> ", DeferredPostWebSteps)
                : (RequiresFundsAndVni
                    ? "LI1J04D0 -> LI1J04D2 -> [SCNTT0=4] -> SQL:VNI -> LVDQFG03 -> LVDQFG01" + (RequestedLvd1Pe01 ? " -> LVD1PE01" : string.Empty)
                    : "LI1J04D0 -> LI1J04D2 -> [SCNTT0=4]");
    }

    /// <summary>
    /// Enveloppe JSON versionnée du fichier data/state/pending_broker_queue.json.
    /// </summary>
    public sealed class PendingBrokerQueueDocument
    {
        public int SchemaVersion { get; set; } = 1;

        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

        public List<PendingBrokerActivationItem> Items { get; set; } = new();
    }
}
