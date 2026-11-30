using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Services;
using AutoActivator.Sql;
using AutoActivator.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator
{
    public static class Program
    {
        public static async Task RunCliAsync(string[] args)
        {
            try
            {
                Settings.EnsureDirectoriesExist();
                SqlQueries.ValidateRequiredQueries();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] Initialization failed: {ex.Message}");
                return;
            }

            if (args != null && args.Any(a =>
                    string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase)))
            {
                PrintCliHelp();
                return;
            }

            while (true)
            {
                Console.WriteLine("\n==================================================");
                Console.WriteLine("       AUTO-ACTIVATOR L.I.S.A (.NET VERSION)      ");
                Console.WriteLine("==================================================");
                Console.WriteLine("1. Run Single Extraction (LISA & ELIA)");
                Console.WriteLine("2. Run Batch Extraction (CSV / Excel)");
                Console.WriteLine("3. Run Massive Batch Activation (C01/C05, Bank & Broker Pass 1)");
                Console.WriteLine("4. Run Comparison");
                Console.WriteLine("5. Resume Pending Broker Queue (Pass 2 from LI1J04D0)");
                Console.WriteLine("0. Exit");
                Console.WriteLine("==================================================");
                Console.Write("Your choice: ");

                string? choice = Console.ReadLine()?.Trim();
                if (choice == null)
                {
                    return;
                }

                switch (choice)
                {
                    case "1":
                        await RunTestExtractionAsync();
                        break;
                    case "2":
                        await RunBatchExtractionAsync();
                        break;
                    case "3":
                        await RunActivationAsync();
                        break;
                    case "4":
                        RunComparison();
                        break;
                    case "5":
                        await RunResumePendingBrokersAsync();
                        break;
                    case "0":
                        return;
                    default:
                        Console.WriteLine("Invalid choice.");
                        break;
                }
            }
        }

        public static void PrintCliHelp()
        {
            Console.WriteLine("AutoActivator CLI (--cli)");
            Console.WriteLine("Supported profiles : C01 B21, C01 B23, C05 Sans Fonds, C05 Avec Fonds");
            Console.WriteLine("Supported channels : Bank (1-pass continuous) & Broker (2-pass pause before LI1J04D0)");
            Console.WriteLine("Environments       : D000 (IM7T) | Q000 (IM7C)");
        }

        // -----------------------------------------------------------
        // 1. SINGLE EXTRACTION
        // -----------------------------------------------------------
        private static async Task RunTestExtractionAsync()
        {
            Console.WriteLine("\n--- Starting Single Extraction ---");
            Console.Write("Search by (1) Contract Number or (2) Demand ID? [1]: ");
            bool isDemandId = Console.ReadLine()?.Trim() == "2";

            Console.Write(isDemandId ? "Enter Demand ID: " : "Enter the contract number (e.g., 182-2728195-31): ");
            string? input = Console.ReadLine()?.Trim();

            if (string.IsNullOrWhiteSpace(input))
            {
                return;
            }

            Console.Write("Environment suffix (e.g., D000 or Q000) [D000]: ");
            string envSuffix = Settings.NormalizeEnvironmentSuffix(Console.ReadLine());

            var extractionService = new ExtractionService();

            try
            {
                ExtractionResult result = await extractionService.PerformExtractionAsync(input, envSuffix, true, isDemandId);
                Console.WriteLine(
                    $"\nExtraction completed! State: {result.LisaState} | Category: {result.BranchDisplay} | Channel: {result.DistributionChannel}");
                Console.WriteLine(
                    $"Contract: {result.ContractReference} | Internal ID: {result.InternalId} | Premium: {result.Premium}");
                if (!string.IsNullOrEmpty(result.FilePath))
                {
                    Console.WriteLine($"File generated in:\n--> {result.FilePath}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] Extraction failed:\n{ex}");
            }
        }

        // -----------------------------------------------------------
        // 2. BATCH EXTRACTION
        // -----------------------------------------------------------
        private static async Task RunBatchExtractionAsync()
        {
            Console.WriteLine("\n--- Starting Batch Extraction ---");
            Console.Write("Path to CSV/Excel file: ");
            string? filePath = Console.ReadLine()?.Trim('\"', ' ');

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                Console.WriteLine("[ERROR] File not found.");
                return;
            }

            Console.Write("Search by (1) Contract Number or (2) Demand ID? [1]: ");
            bool isDemandId = Console.ReadLine()?.Trim() == "2";

            Console.Write("Environment suffix (e.g., D000 or Q000) [D000]: ");
            string envSuffix = Settings.NormalizeEnvironmentSuffix(Console.ReadLine());

            try
            {
                var extractionService = new ExtractionService();
                var batchService = new BatchExtractionService(extractionService);

                string mergedPath = await batchService.PerformBatchExtractionAsync(
                    filePath,
                    envSuffix,
                    info =>
                    {
                        if (!string.Equals(info.Status, "SUBSTEP", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(info.Status, "STARTING", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.WriteLine(
                                $"[{info.CurrentItem}/{info.TotalItems}] Row {info.RowNum} | {info.ContractId} | {info.BranchDisplay} | {info.LisaState}");
                        }
                    },
                    isDemandId,
                    CancellationToken.None);

                Console.WriteLine($"\nBatch extraction completed! File generated:\n--> {mergedPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] Batch extraction failed:\n{ex}");
            }
        }

        // -----------------------------------------------------------
        // 3. ACTIVATION (Mode MASSIVE BATCH — SQL Autocomplete C01/C05)
        // -----------------------------------------------------------
        private static async Task RunActivationAsync()
        {
            Console.WriteLine("\n--- Starting Massive Batch Activation ---");
            Console.Write("Environment suffix (e.g., D000 or Q000) [D000]: ");
            string envSuffix = Settings.NormalizeEnvironmentSuffix(Console.ReadLine());
            string envLetter = envSuffix.Substring(0, 1);

            Console.Write("Username Mainframe (e.g., XA3894): ");
            string? usernameInput = Console.ReadLine()?.Trim();
            string username = string.IsNullOrWhiteSpace(usernameInput) ? Settings.DbConfig.Uid : usernameInput;

            Console.Write("Password Mainframe: ");
            string password = Console.ReadLine()?.Trim() ?? string.Empty;

            Console.WriteLine("\nHow do you want to load the contracts?");
            Console.WriteLine("1. Enter a single contract / Demand ID manually");
            Console.WriteLine($"2. Load a list from a file (located in '{Settings.InputDir}')");
            Console.Write("Choice: ");
            string? inputChoice = Console.ReadLine()?.Trim();

            var contractsToProcess = new List<string>();

            if (inputChoice == "1")
            {
                Console.Write("Enter contract number or Demand ID: ");
                string? contract = Console.ReadLine()?.Trim();
                if (!string.IsNullOrWhiteSpace(contract))
                {
                    contractsToProcess.Add(contract);
                }
            }
            else if (inputChoice == "2")
            {
                Console.Write("Enter the file name (e.g., contrats.txt): ");
                string fileName = Console.ReadLine()?.Trim() ?? string.Empty;
                string filePath = Path.Combine(Settings.InputDir, fileName);

                if (File.Exists(filePath))
                {
                    contractsToProcess = File.ReadAllLines(filePath)
                        .Where(line => !string.IsNullOrWhiteSpace(line))
                        .Select(line => line.Trim())
                        .ToList();
                    Console.WriteLine($"\n[INFO] Successfully loaded {contractsToProcess.Count} contracts from {fileName}.");
                }
                else
                {
                    Console.WriteLine($"[ERROR] File not found: {filePath}");
                    return;
                }
            }
            else
            {
                Console.WriteLine("[ERROR] Invalid choice. Returning to main menu.");
                return;
            }

            if (contractsToProcess.Count == 0)
            {
                Console.WriteLine("[WARNING] No contracts to process. Aborting activation.");
                return;
            }

            Console.Write("Enter CUS [Default: MDEEM]: ");
            string? cusInput = Console.ReadLine()?.Trim();
            string cus = string.IsNullOrWhiteSpace(cusInput) ? "MDEEM" : cusInput.ToUpperInvariant();

            string tempCsvPath = Path.Combine(Settings.InputDir, $"temp_batch_{Guid.NewGuid():N}.csv");

            try
            {
                File.WriteAllText(tempCsvPath, "Contract\n" + string.Join("\n", contractsToProcess), Encoding.UTF8);

                var dataService = new ActivationDataService();
                var batchActivationService = new BatchActivationService(dataService);

                Console.WriteLine($"\n[INFO] Launching SQL-Autocompleted Activation for {contractsToProcess.Count} item(s)...");

                var result = await batchActivationService.RunBatchAsync(
                    filePath: tempCsvPath,
                    isDemandId: false,
                    envValue: envLetter,
                    cus: cus,
                    bucp: string.Empty,
                    cmdpmt: string.Empty,
                    channel: string.Empty,
                    skipPrime: false,
                    username: username,
                    password: password,
                    outputDir: Settings.OutputDir,
                    onProgress: msg => Console.WriteLine(msg),
                    token: CancellationToken.None);

                Console.WriteLine("\n==================================================");
                Console.WriteLine("BATCH ACTIVATION PROCESS FINISHED!");
                Console.WriteLine(
                    $"Success: {result.successCount} | Paused Broker Web: {result.pausedBrokerCount} | Already Active: {result.alreadyActiveCount} | Errors: {result.errorCount}");
                Console.WriteLine($"Report saved at: {result.reportPath}");
                Console.WriteLine("==================================================");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FATAL ERROR] Bulk Activation failed:\n{ex}");
            }
            finally
            {
                if (File.Exists(tempCsvPath))
                {
                    File.Delete(tempCsvPath);
                }
            }
        }

        // -----------------------------------------------------------
        // 4. COMPARISON
        // -----------------------------------------------------------
        private static void RunComparison()
        {
            Console.WriteLine("\n--- Starting Comparator ---");
            Console.Write("Path to Base File (e.g., ExtractionLISA_...): ");
            string? baseFile = Console.ReadLine()?.Trim('\"', ' ');

            Console.Write("Path to Target File (e.g., snapshot/ExtractionLISA_...): ");
            string? targetFile = Console.ReadLine()?.Trim('\"', ' ');

            if (string.IsNullOrWhiteSpace(baseFile) ||
                string.IsNullOrWhiteSpace(targetFile) ||
                !File.Exists(baseFile) ||
                !File.Exists(targetFile))
            {
                Console.WriteLine("[ERROR] One or both files do not exist.");
                return;
            }

            var orchestrator = new ComparisonOrchestrator();
            try
            {
                var report = orchestrator.RunFullComparison(baseFile, targetFile);

                Console.WriteLine("\n=== COMPARISON REPORT ===");
                Console.WriteLine($"Global Success: {report.GlobalSuccessPercentage}%");
                Console.WriteLine($"Total Rows Compared: {report.TotalRowsCompared}");
                Console.WriteLine($"Total Differences: {report.TotalDifferencesFound}\n");

                foreach (var fileResult in report.FileResults)
                {
                    Console.WriteLine($"[{fileResult.Status}] {fileResult.FileType} - {fileResult.TableName}");
                    if (!fileResult.IsMatch && !string.IsNullOrEmpty(fileResult.ErrorDetails))
                    {
                        Console.WriteLine(fileResult.ErrorDetails);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR] Comparison failed:\n{ex}");
            }
        }

        // -----------------------------------------------------------
        // 5. RESUME PENDING BROKER QUEUE (PASS 2 FROM LI1J04D0)
        // -----------------------------------------------------------
        private static async Task RunResumePendingBrokersAsync()
        {
            Console.WriteLine("\n--- Resume Pending Broker Queue (Pass 2 from LI1J04D0) ---");
            Console.Write("Environment suffix (D000 or Q000) [D000]: ");
            string envSuffix = Settings.NormalizeEnvironmentSuffix(Console.ReadLine());

            var dataService = new ActivationDataService();
            IReadOnlyList<PendingBrokerActivationItem> items =
                await dataService.BrokerQueueService.GetItemsByEnvironmentAsync(envSuffix);

            if (items.Count == 0)
            {
                Console.WriteLine($"[INFO] No pending Broker contracts in queue for {envSuffix}.");
                return;
            }

            Console.WriteLine($"\nPending Broker contracts for {envSuffix} ({items.Count}):");
            foreach (PendingBrokerActivationItem item in items)
            {
                Console.WriteLine(
                    $"  • {item.ContractFormatted372} (NO_CNT={item.ContractNoCnt9}, Demand={item.DemandId}) | {item.CategoryDisplay} | {item.StatusBadge}");
            }

            Console.Write("\nHave all contracts been manually set to 'Actif' on the Web portal? (y/N): ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Console.Write("Username Mainframe: ");
            string? usernameInput = Console.ReadLine()?.Trim();
            string username = string.IsNullOrWhiteSpace(usernameInput) ? Settings.DbConfig.Uid : usernameInput;

            Console.Write("Password Mainframe: ");
            string password = Console.ReadLine()?.Trim() ?? string.Empty;

            List<PendingBrokerActivationItem> eligibleItems = items
                .Where(i => !string.Equals(i.LastStatus, "PENDING_ASYNC_LISA_CREATION", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var batchService = new BatchActivationService(dataService);
            var resumeResult = await batchService.ResumePendingBrokersAsync(
                itemsToResume: eligibleItems,
                targetEnvironment: envSuffix,
                username: username,
                password: password,
                outputDir: Settings.OutputDir,
                onProgress: Console.WriteLine,
                token: CancellationToken.None);

            Console.WriteLine("\n==================================================");
            Console.WriteLine("BROKER PASS 2 RESUME FINISHED!");
            Console.WriteLine(
                $"Activated: {resumeResult.successCount} | Missing SCNTT0 after D2: {resumeResult.missingInScnttCount} | Retained in Queue: {resumeResult.retainedInQueueCount} | Already Active: {resumeResult.alreadyActiveCount} | Errors: {resumeResult.errorCount}");
            Console.WriteLine($"Report saved at: {resumeResult.reportPath}");
            Console.WriteLine("==================================================");
        }
    }
}
