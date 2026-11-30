using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    /// <summary>
    /// Service d'extraction SQL en masse directement depuis un fichier Excel (.xls/.xlsx) ou CSV.
    /// Préserve le numéro de ligne exact d'Excel, propage la classification complète (C01 B21/B23,
    /// C05 Sans/Avec Fonds, Banque/Broker, BROKER PRÉ-D0, C_PROP et périodes de taux) sans modifier
    /// le format de dump CSV consommé par ComparisonOrchestrator.
    /// </summary>
    public class BatchExtractionService
    {
        private readonly ExtractionService _extractionService;

        public BatchExtractionService(ExtractionService extractionService)
        {
            _extractionService = extractionService ?? throw new ArgumentNullException(nameof(extractionService));
        }

        public async Task<string> PerformBatchExtractionAsync(
            string filePath,
            string env,
            Action<BatchProgressInfo> onProgressUpdate,
            bool isDemandId = false,
            CancellationToken token = default)
        {
            _ = isDemandId;
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("The specified batch file could not be found.", filePath);
            }

            env = Settings.NormalizeEnvironmentSuffix(env);
            string tempDirPath = Path.Combine(Path.GetTempPath(), $"AutoActivator_Batch_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDirPath);

            string finalMergedPath = Settings.OutputDir;

            try
            {
                IReadOnlyList<BatchFileRow> batchRows =
                    await ExcelHelper.ReadBatchRowsAsync(filePath, token).ConfigureAwait(false);

                string origFileName = Path.GetFileNameWithoutExtension(filePath);
                if (origFileName.StartsWith("Converted_Ext_", StringComparison.OrdinalIgnoreCase))
                {
                    origFileName = origFileName.Substring("Converted_Ext_".Length);
                }

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                Directory.CreateDirectory(Settings.OutputDir);

                char envLetter = !string.IsNullOrEmpty(env) ? char.ToUpperInvariant(env[0]) : 'U';
                string combinedPath = Path.Combine(Settings.OutputDir, $"Extraction_{origFileName}_{envLetter}_{timestamp}.csv");
                finalMergedPath = combinedPath;

                int totalItems = batchRows.Count;
                int processedItems = 0;
                long completedTableSubSteps = 0;
                const double EstimatedStepsPerContract = 56.0;

                onProgressUpdate?.Invoke(new BatchProgressInfo
                {
                    Environment = env,
                    Status = "STARTING",
                    CurrentItem = 0,
                    TotalItems = totalItems,
                    FilePath = combinedPath
                });

                if (totalItems == 0)
                {
                    await WriteMergedBatchOutputAsync(combinedPath, tempDirPath, 0, token.IsCancellationRequested)
                        .ConfigureAwait(false);
                    return finalMergedPath;
                }

                using var semaphore = new SemaphoreSlim(12);

                async Task ProcessContractItemAsync(BatchFileRow item, int index)
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();

                        await semaphore.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            token.ThrowIfCancellationRequested();

                            bool itemIsDemandId = ExcelHelper.IsDemandIdInput(item.RawInput);

                            ExtractionResult result = await _extractionService
                                .PerformExtractionAsync(
                                    item.RawInput,
                                    env,
                                    false,
                                    itemIsDemandId,
                                    token,
                                    onStepProgress: (_, _, stepMsg) =>
                                    {
                                        long subStep = Interlocked.Increment(ref completedTableSubSteps);
                                        if ((subStep & 3) != 1)
                                        {
                                            return;
                                        }

                                        int doneContracts = Volatile.Read(ref processedItems);
                                        double smoothTotal = subStep / EstimatedStepsPerContract;
                                        double fraction = Math.Clamp(smoothTotal - doneContracts, 0.02, 0.94);

                                        onProgressUpdate?.Invoke(new BatchProgressInfo
                                        {
                                            RowNum = item.RowNumber,
                                            Environment = env,
                                            ContractId = item.RawInput,
                                            Status = "SUBSTEP",
                                            StatusMessage = stepMsg,
                                            CurrentItem = doneContracts,
                                            TotalItems = totalItems,
                                            IntraItemFraction = fraction
                                        });
                                    })
                                .ConfigureAwait(false);

                            token.ThrowIfCancellationRequested();

                            string displayContract = !string.IsNullOrWhiteSpace(result.ContractReference) &&
                                                     !string.Equals(result.ContractReference, "Not found", StringComparison.OrdinalIgnoreCase)
                                ? result.ContractReference
                                : item.RawInput;

                            // Format de rapport global strictement préservé pour ComparisonOrchestrator / ComparisonView
                            if (!string.IsNullOrWhiteSpace(result.LisaContent) || !string.IsNullOrWhiteSpace(result.EliaContent))
                            {
                                var localReport = new StringBuilder(65536);
                                localReport.AppendLine(new string('=', 80));
                                localReport.AppendLine($"### GLOBAL CONTRACT REPORT: {displayContract} | JCL: {result.JclContract} | EXCEL ROW: #{item.RowNumber} | TEST ID: {item.TestId} | ENV: {env} | BRANCH: {result.BranchDisplay} | BUCP/CMD: {result.Bucp}/{result.Cmdpmt} | FONDS: {result.FundsSummary} ###");
                                localReport.AppendLine($"Contrat (3-7-2)      : {displayContract} | JCL (9 chiffres / NO_CNT) : {result.JclContract} | LISA ID : {result.InternalId}");
                                localReport.AppendLine($"Demand ID / ELIA ID  : {result.DemandId} / UCON {result.UconId} (Statut Demand : {result.DemandStatus})");
                                localReport.AppendLine($"Produit / Process    : {result.ProductCode} / {result.ProcessCode} (ChannelCode ELIA : {result.ChannelCode})");
                                localReport.AppendLine($"Canal & Paiement     : {result.BusinessChannel} -> BUCP = {result.Bucp} | CMDPMT = {result.Cmdpmt} ({result.RoutingRule})");
                                localReport.AppendLine($"Prime Brute / JCL    : {result.Premium} € -> AMOUNT = {result.AmountJcl}");
                                localReport.AppendLine($"Date N (Run Date)    : {result.RunDate} ({result.RunDateSource}) | Date N+2 (Consolidation BR23) : {result.ConsolidationDate}");
                                localReport.AppendLine($"Branche & Fonds      : {result.BranchDisplay} ({result.BranchDetectionReason}) | Fonds : {result.FundsSummary}");
                                localReport.AppendLine(new string('=', 80));

                                if (!string.IsNullOrWhiteSpace(result.LisaContent))
                                {
                                    localReport.AppendLine("--- LISA SECTION ---");
                                    localReport.Append(result.LisaContent).AppendLine();
                                }

                                if (!string.IsNullOrWhiteSpace(result.EliaContent))
                                {
                                    localReport.AppendLine($"--- ELIA SECTION (UCON: {result.UconId}) ---");
                                    localReport.Append(result.EliaContent).AppendLine();
                                }

                                string tempFile = Path.Combine(tempDirPath, $"{index}.tmp");
                                using var writer = new StreamWriter(tempFile, false, Encoding.UTF8);
                                await writer.WriteAsync(localReport.ToString()).ConfigureAwait(false);
                            }

                            int current = Interlocked.Increment(ref processedItems);
                            string itemStatus = result.LisaState switch
                            {
                                ExtractionLisaState.ActiveInLisa => "OK",
                                ExtractionLisaState.BrokerPreD0Paused => "BROKER PRE-D0",
                                ExtractionLisaState.ReadyEliaOnly => "ELIA ONLY",
                                _ => "KO"
                            };

                            onProgressUpdate?.Invoke(new BatchProgressInfo
                            {
                                RowNum = item.RowNumber,
                                Environment = env,
                                TestId = item.TestId,
                                ContractId = displayContract,
                                JclContract = string.IsNullOrWhiteSpace(result.JclContract) ? "-" : result.JclContract,
                                InternalId = result.InternalId,
                                LisaScnttStateCode = result.LisaScnttStateCode,
                                Product = string.IsNullOrWhiteSpace(result.ProductCode) ? "-" : result.ProductCode,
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
                                FundFeatureCount = result.FundFeatureCount,
                                ResolvedFunds = result.ResolvedFunds ?? new List<string>(),
                                LisaMovementState = result.LisaMovementState,
                                LatestVniSummary = result.LatestVniSummary,
                                FundsSummary = string.IsNullOrWhiteSpace(result.FundsSummary) ? "-" : result.FundsSummary,
                                IsBranch23 = result.IsBranch23,
                                IsActivated = result.IsActivated,
                                BranchDisplay = result.BranchDisplay,
                                Premium = string.IsNullOrWhiteSpace(result.Premium) ? "0" : result.Premium,
                                UconId = result.UconId,
                                DemandId = result.DemandId,
                                FilePath = combinedPath,
                                Status = itemStatus,
                                StatusMessage = result.StatusMessage,
                                TablesExtractedCount = result.TablesExtractedCount,
                                CurrentItem = current,
                                TotalItems = totalItems
                            });
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        int current = Interlocked.Increment(ref processedItems);
                        onProgressUpdate?.Invoke(new BatchProgressInfo
                        {
                            RowNum = item.RowNumber,
                            Environment = env,
                            TestId = item.TestId,
                            ContractId = item.RawInput,
                            InternalId = "Error",
                            Product = "-",
                            ProductCode = "-",
                            ProcessCode = "-",
                            ChannelCode = "-",
                            BusinessChannel = "-",
                            LisaState = ExtractionLisaState.NotFoundOrError,
                            IsBranch23 = false,
                            BranchDisplay = "Profil Inconnu",
                            Premium = "0",
                            UconId = "Error",
                            DemandId = itemIsDemandFallback(item.RawInput),
                            FilePath = combinedPath,
                            Status = ex.Message.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0 ? "Not found in DB" : "SQL Error",
                            StatusMessage = ex.Message,
                            CurrentItem = current,
                            TotalItems = totalItems
                        });
                    }
                }

                var tasks = batchRows
                    .Select((item, index) => ProcessContractItemAsync(item, index))
                    .ToList();

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Permet l'écriture du snapshot partiel ci-dessous
                }

                string partialSuffix = token.IsCancellationRequested ? "_PARTIAL_CANCELLED" : string.Empty;
                if (!string.IsNullOrEmpty(partialSuffix))
                {
                    combinedPath = Path.Combine(Settings.OutputDir, $"Extraction_{origFileName}_{envLetter}{partialSuffix}_{timestamp}.csv");
                    finalMergedPath = combinedPath;
                }

                try
                {
                    await WriteMergedBatchOutputAsync(combinedPath, tempDirPath, totalItems, token.IsCancellationRequested).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    string alternativePath = Path.Combine(Settings.OutputDir, $"Extraction_{origFileName}_{envLetter}{partialSuffix}_{timestamp}_{Guid.NewGuid().ToString("N").Substring(0, 4)}.csv");
                    await WriteMergedBatchOutputAsync(alternativePath, tempDirPath, totalItems, token.IsCancellationRequested).ConfigureAwait(false);
                    finalMergedPath = alternativePath;
                }
            }
            finally
            {
                if (Directory.Exists(tempDirPath))
                {
                    try
                    {
                        Directory.Delete(tempDirPath, true);
                    }
                    catch
                    {
                        // Ignorer verrouillage temporaire antivirus
                    }
                }
            }

            return finalMergedPath;
        }

        private static string itemIsDemandFallback(string rawInput) =>
            ExcelHelper.IsDemandIdInput(rawInput) ? rawInput : "N/A";

        private static async Task WriteMergedBatchOutputAsync(string outputPath, string tempDirPath, int totalItems, bool isCancelled)
        {
            bool anyDataWritten = false;

            using var finalWriter = new StreamWriter(outputPath, false, Encoding.UTF8);
            char[] buffer = new char[16384];

            for (int i = 0; i < totalItems; i++)
            {
                string tempFile = Path.Combine(tempDirPath, $"{i}.tmp");

                if (File.Exists(tempFile))
                {
                    anyDataWritten = true;

                    using var tempReader = new StreamReader(tempFile, Encoding.UTF8);
                    int charsRead;
                    while ((charsRead = await tempReader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        await finalWriter.WriteAsync(buffer, 0, charsRead).ConfigureAwait(false);
                    }
                }
            }

            if (!anyDataWritten)
            {
                if (isCancelled)
                {
                    await finalWriter.WriteAsync("EXTRACTION CANCELLED BEFORE ANY CONTRACT WAS FOUND.").ConfigureAwait(false);
                }
                else
                {
                    await finalWriter.WriteAsync("NO CONTRACT FOUND.").ConfigureAwait(false);
                }
            }
        }
    }
}
