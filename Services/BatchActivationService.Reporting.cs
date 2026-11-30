using AutoActivator.Models;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    public sealed partial class BatchActivationService
    {
        private static async Task WriteBatchReportAsync(
            string reportPath,
            DateTime batchStartTime,
            long totalBatchMilliseconds,
            bool skipPrime,
            string environment,
            string defaultProcess,
            string cus,
            string bucp,
            string cmdpmt,
            IReadOnlyList<ContractActivationTrace> orderedTraces,
            bool isCancelled,
            int successCount,
            int alreadyActiveCount,
            int pausedBrokerCount,
            int errorCount,
            ActivationInputMode inputMode)
        {
            var builder = new StringBuilder(32768);
            int totalProcessed = orderedTraces.Count;
            double averageSeconds = totalProcessed > 0
                ? totalBatchMilliseconds / 1000.0 / totalProcessed
                : 0.0;
            double nonErrorRate = totalProcessed > 0
                ? Math.Round((double)(successCount + alreadyActiveCount + pausedBrokerCount) / totalProcessed * 100.0, 1)
                : 0.0;

            int c01B21Count = orderedTraces.Count(t => t.ProductCategory == ContractProductCategory.C01_Branch21);
            int c01B23Count = orderedTraces.Count(t => t.ProductCategory == ContractProductCategory.C01_Branch23);
            int c05NoFundsCount = orderedTraces.Count(t => t.ProductCategory == ContractProductCategory.C05_WithoutFunds);
            int c05WithFundsCount = orderedTraces.Count(t => t.ProductCategory == ContractProductCategory.C05_WithFunds);
            int bankCount = orderedTraces.Count(t => t.DistributionChannel == DistributionChannel.Bank);
            int brokerCount = orderedTraces.Count(t => t.DistributionChannel == DistributionChannel.Broker);

            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                "               AUTO-ACTIVATOR - DETAILED BATCH ACTIVATION REPORT (BANQUE & BROKER)");
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                $"Execution Date     : {batchStartTime:yyyy-MM-dd HH:mm:ss} -> {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine(
                $"Total Batch Time   : {totalBatchMilliseconds / 1000.0:F2}s ({averageSeconds:F2}s average/item)");
            builder.AppendLine(
                $"Batch State        : {(isCancelled ? "CANCELLED, PARTIAL REPORT" : "COMPLETED")}");
            builder.AppendLine(
                $"Environment        : {environment}000");
            builder.AppendLine(
                $"ESCWA Node         : {MicroFocusApiService.ActiveServer ?? "N/A"}");
            builder.AppendLine(
                $"Input Mode         : {inputMode}");
            builder.AppendLine(
                $"Process Policy     : {defaultProcess}");
            builder.AppendLine(
                $"Business Routing   : CUS='{cus}' | Override BUCP='{(string.IsNullOrWhiteSpace(bucp) ? "-" : bucp.PadLeft(5, '0'))}' | " +
                $"Override CMDPMT='{(string.IsNullOrWhiteSpace(cmdpmt) ? "-" : cmdpmt)}' | " +
                $"Per-row SQL routing={(inputMode.UsesSqlAutocomplete() ? "ENABLED" : "DISABLED")} | " +
                $"Skip Prime={(skipPrime ? "YES" : "NO")}");
            builder.AppendLine(
                $"Profiles Breakdown : C01 B21 = {c01B21Count} | C01 B23 = {c01B23Count} | " +
                $"C05 Sans Fonds = {c05NoFundsCount} | C05 Avec Fonds = {c05WithFundsCount}");
            builder.AppendLine(
                $"Channels Breakdown : Banque = {bankCount} | Broker = {brokerCount}");
            builder.AppendLine(
                "---------------------------------------------------------------------------------------------------------");
            builder.AppendLine(
                $"Summary            : Processed={totalProcessed} | Activated={successCount} | " +
                $"Paused Broker Web={pausedBrokerCount} | Already Active={alreadyActiveCount} | " +
                $"Failed={errorCount} | Success+Paused Rate={nonErrorRate:F1}%");
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine();

            AppendOverviewSection(builder, orderedTraces);
            AppendBrokerPausedSection(builder, orderedTraces, environment);
            AppendDiagnosticSection(builder, orderedTraces);
            AppendSuccessfulSection(builder, orderedTraces);

            using var writer = new StreamWriter(
                reportPath,
                append: false,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            await writer.WriteAsync(builder.ToString()).ConfigureAwait(false);
        }

        private static async Task WriteBrokerResumeReportAsync(
            string reportPath,
            DateTime startTime,
            long totalMilliseconds,
            string shortEnvironment,
            string cusLabel,
            IReadOnlyList<ContractActivationTrace> traces,
            bool isCancelled,
            int successCount,
            int alreadyActiveCount,
            int missingInScnttCount,
            int errorCount,
            int retainedInQueueCount)
        {
            var builder = new StringBuilder(32768);
            int totalProcessed = traces.Count;
            double averageSeconds = totalProcessed > 0
                ? totalMilliseconds / 1000.0 / totalProcessed
                : 0.0;

            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                "        AUTO-ACTIVATOR - BROKER PASS 2 RESUME REPORT (FROM LI1J04D0 AFTER WEB ACTIVATION)");
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                $"Execution Date     : {startTime:yyyy-MM-dd HH:mm:ss} -> {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine(
                $"Total Resume Time  : {totalMilliseconds / 1000.0:F2}s ({averageSeconds:F2}s average/item)");
            builder.AppendLine(
                $"Resume State       : {(isCancelled ? "CANCELLED, PARTIAL REPORT" : "COMPLETED")}");
            builder.AppendLine(
                $"Environment        : {shortEnvironment}000");
            builder.AppendLine(
                $"ESCWA Node         : {MicroFocusApiService.ActiveServer ?? "N/A"}");
            builder.AppendLine(
                $"CUS                : {cusLabel}");
            builder.AppendLine(
                "---------------------------------------------------------------------------------------------------------");
            builder.AppendLine(
                $"Summary            : Processed={totalProcessed} | Activated={successCount} | " +
                $"Already Active={alreadyActiveCount} | Absent SCNTT0 post-D2={missingInScnttCount} | " +
                $"Total Errors={errorCount} | Retained in Broker Queue={retainedInQueueCount}");
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine();

            AppendOverviewSection(builder, traces);
            AppendDiagnosticSection(builder, traces);
            AppendSuccessfulSection(builder, traces);

            using var writer = new StreamWriter(
                reportPath,
                append: false,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            await writer.WriteAsync(builder.ToString()).ConfigureAwait(false);
        }

        private static void AppendOverviewSection(
            StringBuilder builder,
            IReadOnlyList<ContractActivationTrace> traces)
        {
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                "SECTION 1 - QUICK OVERVIEW (EXACT EXCEL ROW, PROFILE C01/C05 & CHANNEL BANQUE/BROKER)");
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                "ExcelRow | Input / Demand   | Contract        | JCL ID    | " +
                "Product | Proc | Ch | Canal      | Catégorie      | Last JCL     | Next JCL | Duration | Status");
            builder.AppendLine(
                "---------+------------------+-----------------+-----------+" +
                "---------+------+----+------------+----------------+--------------+----------+----------+------------------------");

            foreach (ContractActivationTrace trace in traces)
            {
                string duration = $"{trace.TotalDurationMs / 1000.0:F1}s";
                string status = trace.FinalStatus switch
                {
                    "SUCCESS" => "SUCCESS (ACTIVÉ)",
                    "ALREADY_ACTIVE" => "ALREADY ACTIVE",
                    "WAITING_BROKER_WEB" => "PAUSE WEB BROKER",
                    "MISSING_IN_SCNTT0_AFTER_D2" => "ABSENT SCNTT0 (WEB?)",
                    "PENDING_ASYNC_LISA_CREATION" => "PENDING ASYNC LISA",
                    "CANCELLED" => "CANCELLED",
                    _ => "FAILED: " + trace.FailureStage
                };

                string proc = !string.IsNullOrWhiteSpace(trace.ProcessCode)
                    ? trace.ProcessCode
                    : trace.Channel;

                builder.AppendLine(
                    $"#{trace.RowNum,-7} | " +
                    $"{Truncate(trace.RawInput, 16),-16} | " +
                    $"{Truncate(trace.ResolvedContract, 15),-15} | " +
                    $"{Truncate(trace.JclContract, 9),-9} | " +
                    $"{Truncate(trace.ProductCode, 7),-7} | " +
                    $"{Truncate(proc, 4),-4} | " +
                    $"{Truncate(trace.EliaChannelCode, 2),-2} | " +
                    $"{Truncate(trace.DistributionChannel.ToChannelBadge(), 10),-10} | " +
                    $"{Truncate(trace.CategoryDisplay, 14),-14} | " +
                    $"{Truncate(trace.LastExecutedJcl, 12),-12} | " +
                    $"{Truncate(trace.NextPlannedJcl, 8),-8} | " +
                    $"{duration,8} | " +
                    status);
            }

            builder.AppendLine();
        }

        private static void AppendBrokerPausedSection(
            StringBuilder builder,
            IReadOnlyList<ContractActivationTrace> traces,
            string shortEnvironment)
        {
            List<ContractActivationTrace> pausedBrokers = traces
                .Where(t => t.IsPausedForBrokerWeb)
                .ToList();

            if (pausedBrokers.Count == 0)
            {
                return;
            }

            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                $"SECTION 2 - BROKER CONTRACTS PAUSED BEFORE LI1J04D0 — READY FOR MANUAL WEB ACTIVATION ({pausedBrokers.Count})");
            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                $"Environnement : {shortEnvironment}000 | Ces contrats ont terminé leurs prérequis pré-D0 et sont sauvegardés dans");
            builder.AppendLine(
                "data/state/pending_broker_queue.json. Passez-les sous statut « Actif » sur la page Web externe puis cliquez");
            builder.AppendLine(
                "sur « Relancer » pour exécuter automatiquement LI1J04D0 -> LI1J04D2 (+ VNI/LVDQ si Avec Fonds).");
            builder.AppendLine();
            builder.AppendLine("--- Numéros de contrat formatés 3-7-2 (prêts à copier-coller) ---");

            var formattedList = new List<string>();
            foreach (ContractActivationTrace trace in pausedBrokers)
            {
                string c372 = ContractNumberHelper.FormatDisplay372(trace.ResolvedContract);
                builder.AppendLine(
                    $"  {c372,-16} | Demand={DisplayValue(trace.DemandId),-10} | {trace.CategoryDisplay,-15} | " +
                    $"Pré-D0={trace.LastExecutedJcl} | Reprise={string.Join(" -> ", trace.DeferredBrokerPostWebSteps)}");
                if (c372 != "-" && !formattedList.Contains(c372, StringComparer.OrdinalIgnoreCase))
                {
                    formattedList.Add(c372);
                }
            }

            builder.AppendLine();
            builder.AppendLine($"Liste compacte (séparée par ';') : {string.Join(";", formattedList)}");
            builder.AppendLine();

            foreach (ContractActivationTrace trace in pausedBrokers)
            {
                ActivationDataService.AppendContractTraceDetails(
                    builder,
                    trace,
                    includeHeaderBanner: true);
            }
        }

        private static void AppendDiagnosticSection(
            StringBuilder builder,
            IReadOnlyList<ContractActivationTrace> traces)
        {
            List<ContractActivationTrace> nonActivated = traces
                .Where(trace =>
                    !string.Equals(trace.FinalStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase) &&
                    !trace.IsPausedForBrokerWeb)
                .ToList();

            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                $"SECTION 3 - NON-ACTIVATED / FAILED / ALREADY-ACTIVE DIAGNOSTICS ({nonActivated.Count})");
            builder.AppendLine(
                "=========================================================================================================");

            if (nonActivated.Count == 0)
            {
                builder.AppendLine("No failed or rejected items.");
                builder.AppendLine();
                return;
            }

            foreach (ContractActivationTrace trace in nonActivated)
            {
                ActivationDataService.AppendContractTraceDetails(
                    builder,
                    trace,
                    includeHeaderBanner: true);
            }
        }

        private static void AppendSuccessfulSection(
            StringBuilder builder,
            IReadOnlyList<ContractActivationTrace> traces)
        {
            List<ContractActivationTrace> successful = traces
                .Where(trace => string.Equals(trace.FinalStatus, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                .ToList();

            builder.AppendLine(
                "=========================================================================================================");
            builder.AppendLine(
                $"SECTION 4 - SUCCESSFUL EXECUTION TIMELINES ({successful.Count})");
            builder.AppendLine(
                "=========================================================================================================");

            if (successful.Count == 0)
            {
                builder.AppendLine("No item completed with SUCCESS in this pass.");
                return;
            }

            foreach (ContractActivationTrace trace in successful)
            {
                ActivationDataService.AppendContractTraceDetails(
                    builder,
                    trace,
                    includeHeaderBanner: true);
            }
        }

        private static string BuildReportPath(
            string outputDirectory,
            bool skipPrime,
            bool cancelled,
            bool includeUniqueSuffix = false)
        {
            string skipSuffix = skipPrime ? "_SKIP_PRIME" : string.Empty;
            string cancellationSuffix = cancelled ? "_PARTIAL_CANCELLED" : string.Empty;
            string uniqueSuffix = includeUniqueSuffix
                ? "_" + Guid.NewGuid().ToString("N").Substring(0, 6)
                : string.Empty;

            string fileName =
                $"Activation_Batch{skipSuffix}{cancellationSuffix}_{DateTime.Now:yyyyMMdd_HHmmss}{uniqueSuffix}.txt";

            return Path.Combine(outputDirectory, fileName);
        }

        private static string BuildBrokerResumeReportPath(
            string outputDirectory,
            bool cancelled,
            bool includeUniqueSuffix = false)
        {
            string cancellationSuffix = cancelled ? "_PARTIAL_CANCELLED" : string.Empty;
            string uniqueSuffix = includeUniqueSuffix
                ? "_" + Guid.NewGuid().ToString("N").Substring(0, 6)
                : string.Empty;

            string fileName =
                $"Activation_BrokerResume{cancellationSuffix}_{DateTime.Now:yyyyMMdd_HHmmss}{uniqueSuffix}.txt";

            return Path.Combine(outputDirectory, fileName);
        }

        private static string Truncate(string? value, int maximumLength)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "-";
            }

            if (maximumLength <= 1)
            {
                return value.Substring(0, 1);
            }

            return value.Length <= maximumLength
                ? value
                : value.Substring(0, maximumLength - 1) + "…";
        }
    }
}
