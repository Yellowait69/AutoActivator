using AutoActivator.Config;
using AutoActivator.Models;
using AutoActivator.Sql;
using AutoActivator.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AutoActivator.Services
{
    public class ExtractionService
    {
        private readonly BrokerPendingQueueService _brokerQueueService;

        public ExtractionService(BrokerPendingQueueService? brokerQueueService = null)
        {
            _brokerQueueService = brokerQueueService ?? BrokerPendingQueueService.Default;
        }

        public async Task<ExtractionResult> PerformExtractionAsync(
            string targetContract,
            string envSuffix,
            bool saveIndividualFile = true,
            bool isDemandId = false,
            CancellationToken token = default,
            Action<int, int, string>? onStepProgress = null,
            string? fileTag = null)
        {
            _ = fileTag;
            if (string.IsNullOrWhiteSpace(targetContract))
            {
                throw new ArgumentException("The input value is empty.", nameof(targetContract));
            }

            token.ThrowIfCancellationRequested();

            envSuffix = Settings.NormalizeEnvironmentSuffix(envSuffix);
            string cleanedInput = targetContract.Replace("\u00A0", "").Replace("\uFEFF", "").Trim();
            onStepProgress?.Invoke(1, 5, $"Résolution SQL Contrat / Demand ID ({cleanedInput}) en {envSuffix}...");
            var db = new DatabaseManager(envSuffix);
            var envQueries = SqlQueries.GetQueries(envSuffix);

            string cleanedContract = cleanedInput;
            string eliaUconId = "Not found";
            string eliaDemandId = "Not found";
            string primaryDemandId = string.Empty;
            string internalIdString = "Not found";
            string lisaScnttStateCode = string.Empty;
            string premiumAmount = "0";
            string productCode = string.Empty;
            string lisaProductCode = "-";
            string cProp = "-";
            var interestRates = new ConcurrentBag<InterestRatePeriod>();
            string processCode = string.Empty;
            string channelCode = string.Empty;
            string demandStatus = string.Empty;
            string prctBucp = string.Empty;
            string prctCmdpmt = string.Empty;
            string lisaMvtState = string.Empty;
            DateTime? firstPaymentDate = null;
            DateTime? paymentDate = null;
            DateTime? contractStartDate = null;
            DateTime? demandCreationDate = null;
            var activeDiscoveredFunds = new ConcurrentBag<string>();
            int fundFeatureCount = 0;
            int tablesExtractedCount = 0;
            long? internalIdValue = null;

            // 1. Résolution du contexte complet ELIA / LISA (incluant ActiveFundFeatureCount et coalescence ChannelCode C05)
            bool canQueryAsDemand = decimal.TryParse(
                cleanedInput,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out _);
            bool effectiveFirstIsDemand = isDemandId && canQueryAsDemand;

            string contextQueryKey = effectiveFirstIsDemand ? "GET_FULL_CONTEXT_BY_DEMAND" : "GET_FULL_CONTEXT_BY_CONTRACT";
            string contextParamName = effectiveFirstIsDemand ? "@DemandId" : "@ContractNumber";

            DataTable dtContext = new DataTable();
            try
            {
                dtContext = await db.GetDataAsync(
                    envQueries[contextQueryKey],
                    new Dictionary<string, object> { { contextParamName, cleanedInput } },
                    token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"[ExtractionService] Primary context query warning: {ex.Message}");
            }

            // Bascule auto-détection Demand ID <-> N° Contrat si le premier mode ne retourne rien
            if (dtContext.Rows.Count == 0 && (!effectiveFirstIsDemand ? canQueryAsDemand : true))
            {
                dtContext.Dispose();
                dtContext = new DataTable();
                string alternateQueryKey = !effectiveFirstIsDemand ? "GET_FULL_CONTEXT_BY_DEMAND" : "GET_FULL_CONTEXT_BY_CONTRACT";
                string alternateParamName = !effectiveFirstIsDemand ? "@DemandId" : "@ContractNumber";
                try
                {
                    dtContext = await db.GetDataAsync(
                        envQueries[alternateQueryKey],
                        new Dictionary<string, object> { { alternateParamName, cleanedInput } },
                        token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Diagnostics.Debug.WriteLine($"[ExtractionService] Alternate context query warning: {ex.Message}");
                }
            }

            using (dtContext)
            {
                if (dtContext.Rows.Count > 0)
                {
                    DataRow ctxRow = dtContext.Rows[0];

                    if (dtContext.Columns.Contains("ContractNumber") && ctxRow["ContractNumber"] != DBNull.Value)
                    {
                        string? cNum = ctxRow["ContractNumber"]?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(cNum))
                        {
                            cleanedContract = cNum;
                        }
                    }

                    if (dtContext.Columns.Contains("UconId") && ctxRow["UconId"] != DBNull.Value)
                    {
                        string? uId = ctxRow["UconId"]?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(uId))
                        {
                            eliaUconId = uId;
                        }
                    }

                    if (dtContext.Columns.Contains("DemandId") && ctxRow["DemandId"] != DBNull.Value)
                    {
                        string? dId = ctxRow["DemandId"]?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(dId))
                        {
                            eliaDemandId = dId;
                            primaryDemandId = dId;
                        }
                    }

                    if (dtContext.Columns.Contains("ProductCode") && ctxRow["ProductCode"] != DBNull.Value)
                    {
                        productCode = ctxRow["ProductCode"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
                    }

                    if (dtContext.Columns.Contains("ProcessCode") && ctxRow["ProcessCode"] != DBNull.Value)
                    {
                        processCode = ctxRow["ProcessCode"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
                    }

                    if (dtContext.Columns.Contains("ChannelCode") && ctxRow["ChannelCode"] != DBNull.Value)
                    {
                        channelCode = ctxRow["ChannelCode"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
                    }

                    if (dtContext.Columns.Contains("DemandStatus") && ctxRow["DemandStatus"] != DBNull.Value)
                    {
                        demandStatus = ctxRow["DemandStatus"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
                    }

                    string fundCol = dtContext.Columns.Contains("ActiveFundFeatureCount")
                        ? "ActiveFundFeatureCount"
                        : "FundFeatureCount";
                    if (dtContext.Columns.Contains(fundCol) && ctxRow[fundCol] != DBNull.Value &&
                        int.TryParse(ctxRow[fundCol]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fCount))
                    {
                        fundFeatureCount = fCount;
                    }

                    if (dtContext.Columns.Contains("InternalId") && ctxRow["InternalId"] != DBNull.Value)
                    {
                        internalIdValue = Convert.ToInt64(ctxRow["InternalId"], CultureInfo.InvariantCulture);
                        internalIdString = internalIdValue.Value.ToString(CultureInfo.InvariantCulture);
                    }

                    if (dtContext.Columns.Contains("GrossPremium") && ctxRow["GrossPremium"] != DBNull.Value)
                    {
                        string? gPrem = ctxRow["GrossPremium"]?.ToString()?.Trim();
                        if (!string.IsNullOrEmpty(gPrem))
                        {
                            premiumAmount = FormatDecimalString(gPrem);
                        }
                    }

                    if (dtContext.Columns.Contains("FirstPaymentDate") && ctxRow["FirstPaymentDate"] != DBNull.Value)
                    {
                        firstPaymentDate = TryParseSqlDate(ctxRow["FirstPaymentDate"]);
                    }

                    if (dtContext.Columns.Contains("PaymentDate") && ctxRow["PaymentDate"] != DBNull.Value)
                    {
                        paymentDate = TryParseSqlDate(ctxRow["PaymentDate"]);
                    }

                    if (dtContext.Columns.Contains("ContractStartDate") && ctxRow["ContractStartDate"] != DBNull.Value)
                    {
                        contractStartDate = TryParseSqlDate(ctxRow["ContractStartDate"]);
                    }

                    if (dtContext.Columns.Contains("DemandCreationDate") && ctxRow["DemandCreationDate"] != DBNull.Value)
                    {
                        demandCreationDate = TryParseSqlDate(ctxRow["DemandCreationDate"]);
                    }
                }
            }

            token.ThrowIfCancellationRequested();

            // 1c. Repli sur demandes liées / preneur si IT5UCONLREFEXN était absent sur la ligne principale
            if (string.Equals(cleanedContract, cleanedInput, StringComparison.OrdinalIgnoreCase) &&
                effectiveFirstIsDemand)
            {
                if (envQueries.TryGetValue("GET_CONTRACT_BY_RELATED_DEMAND", out string? relQuery) &&
                    decimal.TryParse(cleanedInput, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal numDemand))
                {
                    try
                    {
                        using var dtRel = await db.GetDataAsync(
                            relQuery,
                            new Dictionary<string, object> { { "@DemandId", numDemand } },
                            token).ConfigureAwait(false);
                        if (dtRel.Rows.Count > 0)
                        {
                            string? relContract = dtRel.Rows[0]["ContractNumber"]?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(relContract))
                            {
                                cleanedContract = relContract;
                            }
                            if (eliaUconId == "Not found" && dtRel.Columns.Contains("EliaContractId") && dtRel.Rows[0]["EliaContractId"] != DBNull.Value)
                            {
                                string? relUcon = dtRel.Rows[0]["EliaContractId"]?.ToString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(relUcon))
                                {
                                    eliaUconId = relUcon;
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ExtractionService] Related demand contract fallback note: {ex.Message}");
                    }
                }

                if (string.Equals(cleanedContract, cleanedInput, StringComparison.OrdinalIgnoreCase) &&
                    eliaUconId != "Not found" &&
                    envQueries.TryGetValue("GET_CONTRACT_BY_POLICYHOLDER_UCON", out string? phQuery) &&
                    decimal.TryParse(eliaUconId, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal numUcon))
                {
                    try
                    {
                        using var dtPh = await db.GetDataAsync(
                            phQuery,
                            new Dictionary<string, object> { { "@EliaId", numUcon } },
                            token).ConfigureAwait(false);
                        if (dtPh.Rows.Count > 0)
                        {
                            string? phContract = dtPh.Rows[0]["ContractNumber"]?.ToString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(phContract))
                            {
                                cleanedContract = phContract;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        System.Diagnostics.Debug.WriteLine($"[ExtractionService] Policyholder contract fallback note: {ex.Message}");
                    }
                }
            }

            // 2. Repli direct LISA / ELIA si le contrat existe uniquement dans LISA
            if (!internalIdValue.HasValue && eliaUconId == "Not found")
            {
                var parameters = new Dictionary<string, object> { { "@ContractNumber", cleanedContract } };
                var lisaTask = db.GetDataAsync(envQueries["GET_INTERNAL_ID"], parameters, token);
                var eliaTask = db.GetDataAsync(envQueries["GET_ELIA_ID"], parameters, token);

                await Task.WhenAll(lisaTask, eliaTask).ConfigureAwait(false);

                using (var dtLisa = await lisaTask.ConfigureAwait(false))
                using (var dtElia = await eliaTask.ConfigureAwait(false))
                {
                    if (dtLisa.Rows.Count > 0 && dtLisa.Rows[0]["NO_CNT"] != DBNull.Value)
                    {
                        internalIdValue = Convert.ToInt64(dtLisa.Rows[0]["NO_CNT"], CultureInfo.InvariantCulture);
                        internalIdString = internalIdValue.Value.ToString(CultureInfo.InvariantCulture);
                    }

                    if (dtElia.Rows.Count > 0 && dtElia.Rows[0]["IT5UCONAIDN"] != DBNull.Value)
                    {
                        eliaUconId = dtElia.Rows[0]["IT5UCONAIDN"]?.ToString()?.Trim() ?? "Not found";
                    }
                }
            }

            // 2b. Vérification directe LV000SD0.[LV].[SCNTT0] par clé NO_CNT (récupère aussi C_ETAT_CNT)
            if (!internalIdValue.HasValue && !string.IsNullOrWhiteSpace(cleanedContract))
            {
                try
                {
                    string lisaContractDbName = Settings.DbConfig.GetLisaContractDatabase(envSuffix);
                    var lisaContractDb = new DatabaseManager(envSuffix, lisaContractDbName);
                    if (ContractNumberHelper.TryDeriveNoCnt(cleanedContract, allowTechnicalShortContract: !effectiveFirstIsDemand, out long derivedNoCnt, out _))
                    {
                        using var dtLisaContract = await lisaContractDb.GetDataAsync(
                            "SELECT TOP (1) NO_CNT, LTRIM(RTRIM(C_ETAT_CNT)) AS C_ETAT_CNT FROM [LV].[SCNTT0] WITH (NOLOCK) WHERE NO_CNT = @NoCnt;",
                            new Dictionary<string, object> { { "@NoCnt", derivedNoCnt } },
                            token).ConfigureAwait(false);
                        if (dtLisaContract.Rows.Count > 0 && dtLisaContract.Rows[0]["NO_CNT"] != DBNull.Value)
                        {
                            internalIdValue = Convert.ToInt64(dtLisaContract.Rows[0]["NO_CNT"], CultureInfo.InvariantCulture);
                            internalIdString = internalIdValue.Value.ToString(CultureInfo.InvariantCulture);
                            lisaScnttStateCode = ReadString(dtLisaContract.Rows[0], dtLisaContract, "C_ETAT_CNT");
                        }
                    }
                    else if (!string.Equals(lisaContractDbName, Settings.DbConfig.GetApplicationDatabase(envSuffix), StringComparison.OrdinalIgnoreCase))
                    {
                        using var dtLisaContract = await lisaContractDb.GetDataAsync(
                            envQueries["GET_INTERNAL_ID"],
                            new Dictionary<string, object> { { "@ContractNumber", cleanedContract } },
                            token).ConfigureAwait(false);
                        if (dtLisaContract.Rows.Count > 0 && dtLisaContract.Rows[0]["NO_CNT"] != DBNull.Value)
                        {
                            internalIdValue = Convert.ToInt64(dtLisaContract.Rows[0]["NO_CNT"], CultureInfo.InvariantCulture);
                            internalIdString = internalIdValue.Value.ToString(CultureInfo.InvariantCulture);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Repli non bloquant
                }
            }

            if (!internalIdValue.HasValue && eliaUconId == "Not found")
            {
                throw new Exception($"Contract {cleanedContract} not found. Verify that you are targeting the correct database ({envSuffix} — {Settings.DbConfig.GetServerName(envSuffix)}).");
            }

            string jclContract = ResolveJclContract(cleanedContract, internalIdString);

            int totalProgressSteps = 2
                + (internalIdValue.HasValue ? SqlQueries.LisaTables.Count : 0)
                + (eliaUconId != "Not found" ? SqlQueries.EliaTables.Count + SqlQueries.EliaDemandTables.Count : 0);
            int completedProgressSteps = 1;

            var sbLisa = new StringBuilder(internalIdValue.HasValue ? 32768 : 256);
            var sbElia = new StringBuilder(eliaUconId != "Not found" ? 32768 : 256);

            #region LISA SECTION
            token.ThrowIfCancellationRequested();
            onStepProgress?.Invoke(completedProgressSteps, totalProgressSteps, $"Extraction Tables LISA (LV.*) pour {cleanedContract} (NO_CNT={internalIdString})...");

            if (internalIdValue.HasValue)
            {
                await ExtractAndAppendTablesAsync(
                    envSuffix,
                    envQueries,
                    SqlQueries.LisaTables,
                    "@InternalId",
                    internalIdValue.Value,
                    sbLisa,
                    (tableName, dt) =>
                    {
                        int stepDone = Interlocked.Increment(ref completedProgressSteps);
                        onStepProgress?.Invoke(stepDone, totalProgressSteps, $"{cleanedContract} — Table LISA {tableName} ({stepDone}/{totalProgressSteps})");

                        if (dt.Rows.Count > 0)
                        {
                            Interlocked.Increment(ref tablesExtractedCount);
                        }

                        if (tableName.Equals("LV.SCNTT0", StringComparison.OrdinalIgnoreCase) && dt.Rows.Count > 0)
                        {
                            string st = ReadString(dt.Rows[0], dt, "C_ETAT_CNT");
                            if (!string.IsNullOrWhiteSpace(st))
                            {
                                lisaScnttStateCode = st;
                            }
                        }
                        else if ((tableName.Equals("LV.PCONT0", StringComparison.OrdinalIgnoreCase) ||
                                  tableName.Equals("LV.SWBGT0", StringComparison.OrdinalIgnoreCase)) &&
                                 dt.Rows.Count > 0)
                        {
                            string extractedCProp = ReadString(dt.Rows[0], dt, "C_PROP");
                            if (cProp == "-" && !string.IsNullOrWhiteSpace(extractedCProp))
                            {
                                cProp = extractedCProp.ToUpperInvariant();
                            }
                        }
                        else if (tableName.Equals("FJ1.TB5LGDR", StringComparison.OrdinalIgnoreCase) && dt.Rows.Count > 0)
                        {
                            foreach (DataRow row in dt.Rows)
                            {
                                string rowLisaProduct = ReadString(row, dt, "IT5LGDRLPRD");
                                if (lisaProductCode == "-" && !string.IsNullOrWhiteSpace(rowLisaProduct))
                                {
                                    lisaProductCode = rowLisaProduct.ToUpperInvariant();
                                }

                                interestRates.Add(new InterestRatePeriod
                                {
                                    LisaProductCode = string.IsNullOrWhiteSpace(rowLisaProduct) ? lisaProductCode : rowLisaProduct.ToUpperInvariant(),
                                    CProp = cProp,
                                    StartDate = ReadDate(row, dt, "IT5LGDRDDEBVAL"),
                                    EndDate = ReadDate(row, dt, "IT5LGDRDFINVAL"),
                                    TariffRate = ReadDecimal(row, dt, "IT5LGDRPTAUINTTAR"),
                                    ClientRate = ReadDecimal(row, dt, "IT5LGDRPTAUINTCLI")
                                });
                            }
                        }
                        else if (tableName.Equals("LV.PRCTT0", StringComparison.OrdinalIgnoreCase) && dt.Rows.Count > 0)
                        {
                            DataRow lastRow = dt.Rows[dt.Rows.Count - 1];
                            if (dt.Columns.Contains("NO_BISM_BUCP") && lastRow["NO_BISM_BUCP"] != DBNull.Value)
                            {
                                string? b = lastRow["NO_BISM_BUCP"]?.ToString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(b))
                                {
                                    prctBucp = b.PadLeft(5, '0');
                                }
                            }
                            if (dt.Columns.Contains("C_MD_PMT") && lastRow["C_MD_PMT"] != DBNull.Value)
                            {
                                string? c = lastRow["C_MD_PMT"]?.ToString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(c))
                                {
                                    prctCmdpmt = c.ToUpperInvariant();
                                }
                            }
                            if ((premiumAmount == "0" || premiumAmount == "0.00") &&
                                dt.Columns.Contains("M_PAY") &&
                                lastRow["M_PAY"] != DBNull.Value)
                            {
                                string? m = lastRow["M_PAY"]?.ToString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(m))
                                {
                                    premiumAmount = FormatDecimalString(m);
                                }
                            }
                        }
                        else if (tableName.Equals("LV.FMVDT0", StringComparison.OrdinalIgnoreCase) && dt.Rows.Count > 0)
                        {
                            foreach (DataRow row in dt.Rows)
                            {
                                if (dt.Columns.Contains("C_FONDS") && row["C_FONDS"] != DBNull.Value)
                                {
                                    string? f = row["C_FONDS"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(f))
                                    {
                                        activeDiscoveredFunds.Add(f.ToUpperInvariant());
                                    }
                                }
                                if (dt.Columns.Contains("C_ETAT_MVT_FONDS") && row["C_ETAT_MVT_FONDS"] != DBNull.Value)
                                {
                                    string? st = row["C_ETAT_MVT_FONDS"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(st))
                                    {
                                        lisaMvtState = $"Mvt État {st}";
                                    }
                                }
                            }
                        }
                        else if (tableName.Equals("LV.FMVGT0", StringComparison.OrdinalIgnoreCase) && dt.Rows.Count > 0 && string.IsNullOrWhiteSpace(lisaMvtState))
                        {
                            DataRow lastRow = dt.Rows[dt.Rows.Count - 1];
                            if (dt.Columns.Contains("C_ETAT_MVT_FONDS") && lastRow["C_ETAT_MVT_FONDS"] != DBNull.Value)
                            {
                                string? st = lastRow["C_ETAT_MVT_FONDS"]?.ToString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(st))
                                {
                                    lisaMvtState = $"Mvt État {st}";
                                }
                            }
                        }
                    },
                    token).ConfigureAwait(false);
            }
            else
            {
                sbLisa.AppendLine($"### DIAGNOSTIC : Contract {cleanedContract} missing in LISA ({Settings.DbConfig.GetApplicationDatabase(envSuffix)}) ###");
            }
            #endregion

            #region ELIA SECTION
            token.ThrowIfCancellationRequested();
            onStepProgress?.Invoke(completedProgressSteps, totalProgressSteps, $"Extraction Tables ELIA (FJ1.*) pour {cleanedContract} (UCON={eliaUconId})...");

            if (eliaUconId != "Not found")
            {
                var demandIdsBag = new ConcurrentBag<string>();
                if (!string.IsNullOrWhiteSpace(eliaDemandId) && eliaDemandId != "Not found")
                {
                    foreach (string part in eliaDemandId.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string trimmed = part.Trim();
                        if (trimmed.Length > 0)
                        {
                            demandIdsBag.Add(trimmed);
                        }
                    }
                }

                await ExtractAndAppendTablesAsync(
                    envSuffix,
                    envQueries,
                    SqlQueries.EliaTables,
                    "@EliaId",
                    eliaUconId,
                    sbElia,
                    (tableName, dt) =>
                    {
                        int stepDone = Interlocked.Increment(ref completedProgressSteps);
                        onStepProgress?.Invoke(stepDone, totalProgressSteps, $"{cleanedContract} — Table ELIA {tableName} ({stepDone}/{totalProgressSteps})");

                        if (dt.Rows.Count > 0)
                        {
                            Interlocked.Increment(ref tablesExtractedCount);
                        }

                        if (tableName.Equals("FJ1.TB5HELT", StringComparison.OrdinalIgnoreCase) &&
                            dt.Rows.Count > 0 &&
                            dt.Columns.Contains("IT5HDMDAIDN"))
                        {
                            foreach (DataRow hRow in dt.Rows)
                            {
                                if (hRow["IT5HDMDAIDN"] != DBNull.Value)
                                {
                                    string? dId = hRow["IT5HDMDAIDN"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(dId))
                                    {
                                        demandIdsBag.Add(dId);
                                    }
                                }
                            }
                        }
                        else if (tableName.Equals("FJ1.TB5UCON", StringComparison.OrdinalIgnoreCase) &&
                                 dt.Rows.Count > 0)
                        {
                            if (!contractStartDate.HasValue && dt.Columns.Contains("IT5UCONDDEB"))
                            {
                                contractStartDate = TryParseSqlDate(dt.Rows[0]["IT5UCONDDEB"]);
                            }
                            if (string.Equals(cleanedContract, cleanedInput, StringComparison.OrdinalIgnoreCase) &&
                                dt.Columns.Contains("IT5UCONLREFEXN"))
                            {
                                foreach (DataRow uRow in dt.Rows)
                                {
                                    string? refExn = uRow["IT5UCONLREFEXN"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(refExn))
                                    {
                                        cleanedContract = refExn;
                                        break;
                                    }
                                }
                            }
                        }
                        else if (tableName.Equals("FJ1.TB5UPRP", StringComparison.OrdinalIgnoreCase) &&
                                 dt.Rows.Count > 0)
                        {
                            if (dt.Columns.Contains("IT5UPRPUBRU"))
                            {
                                string? rawPrem = dt.Rows[0]["IT5UPRPUBRU"]?.ToString()?.Trim();
                                if (!string.IsNullOrEmpty(rawPrem))
                                {
                                    premiumAmount = FormatDecimalString(rawPrem);
                                }
                            }
                            if (!paymentDate.HasValue && dt.Columns.Contains("IT5UPRPDVRS"))
                            {
                                paymentDate = TryParseSqlDate(dt.Rows[0]["IT5UPRPDVRS"]);
                            }
                            if (!firstPaymentDate.HasValue && dt.Columns.Contains("IT5UPRPDPMRPAI"))
                            {
                                firstPaymentDate = TryParseSqlDate(dt.Rows[0]["IT5UPRPDPMRPAI"]);
                            }
                        }
                        else if (tableName.Equals("FJ1.TB5UGFF", StringComparison.OrdinalIgnoreCase) &&
                                 dt.Rows.Count > 0)
                        {
                            int openCount = 0;
                            foreach (DataRow row in dt.Rows)
                            {
                                DateTime? endDate = ReadDate(row, dt, "IT5UGFFDIAC");
                                bool isActiveFund = !endDate.HasValue ||
                                                    endDate.Value.Year <= 1900 ||
                                                    endDate.Value.Year >= 2999 ||
                                                    endDate.Value.Date > DateTime.Today;
                                if (!isActiveFund)
                                {
                                    continue;
                                }

                                openCount++;
                                if (dt.Columns.Contains("IT5UGFFCFND") && row["IT5UGFFCFND"] != DBNull.Value)
                                {
                                    string? f1 = row["IT5UGFFCFND"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(f1))
                                    {
                                        activeDiscoveredFunds.Add(f1.ToUpperInvariant());
                                    }
                                }
                                if (dt.Columns.Contains("IT5UGFFCFNDDSI") && row["IT5UGFFCFNDDSI"] != DBNull.Value)
                                {
                                    string? f2 = row["IT5UGFFCFNDDSI"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(f2))
                                    {
                                        activeDiscoveredFunds.Add(f2.ToUpperInvariant());
                                    }
                                }
                            }

                            if (fundFeatureCount == 0 && openCount > 0)
                            {
                                fundFeatureCount = openCount;
                            }
                        }
                        else if (tableName.Equals("FJ1.TB5UPRF", StringComparison.OrdinalIgnoreCase) &&
                                 dt.Rows.Count > 0)
                        {
                            int positiveAllocCount = 0;
                            foreach (DataRow row in dt.Rows)
                            {
                                decimal? pct = ReadDecimal(row, dt, "IT5UPRFPFND");
                                if (pct.HasValue && pct.Value <= 0m)
                                {
                                    continue;
                                }

                                positiveAllocCount++;
                                if (dt.Columns.Contains("IT5UPRFCFND") && row["IT5UPRFCFND"] != DBNull.Value)
                                {
                                    string? f = row["IT5UPRFCFND"]?.ToString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(f))
                                    {
                                        activeDiscoveredFunds.Add(f.ToUpperInvariant());
                                    }
                                }
                            }

                            if (fundFeatureCount == 0 && positiveAllocCount > 0)
                            {
                                fundFeatureCount = positiveAllocCount;
                            }
                        }
                    },
                    token).ConfigureAwait(false);

                List<string> demandIds = demandIdsBag
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(id => decimal.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal d) ? d : decimal.MaxValue)
                    .ToList();

                if (demandIds.Count > 0)
                {
                    if (string.IsNullOrWhiteSpace(primaryDemandId))
                    {
                        primaryDemandId = demandIds[^1];
                    }
                    eliaDemandId = string.Join(", ", demandIds);

                    await ExtractAndAppendTablesAsync(
                        envSuffix,
                        envQueries,
                        SqlQueries.EliaDemandTables,
                        "@DemandIds",
                        string.Join(",", demandIds),
                        sbElia,
                        (tableName, dt) =>
                        {
                            int stepDone = Interlocked.Increment(ref completedProgressSteps);
                            onStepProgress?.Invoke(stepDone, totalProgressSteps, $"{cleanedContract} — Table Demand {tableName} ({stepDone}/{totalProgressSteps})");

                            if (dt.Rows.Count > 0)
                            {
                                Interlocked.Increment(ref tablesExtractedCount);
                            }

                            if (tableName.Equals("FJ1.TB5HDMD", StringComparison.OrdinalIgnoreCase) &&
                                dt.Rows.Count > 0)
                            {
                                // Prioriser la demande cible pour le ProcessCode (ex: C05), mais coalescer ChannelCode/ProductCode depuis les demandes liées si vides
                                DataRow lastDemandRow = dt.Rows[dt.Rows.Count - 1];
                                if (string.IsNullOrWhiteSpace(processCode) && dt.Columns.Contains("IT5HDMDCPCS"))
                                {
                                    processCode = lastDemandRow["IT5HDMDCPCS"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
                                }
                                if (string.IsNullOrWhiteSpace(demandStatus) && dt.Columns.Contains("IT5HDMDCSTA"))
                                {
                                    demandStatus = lastDemandRow["IT5HDMDCSTA"]?.ToString()?.Trim()?.ToUpperInvariant() ?? string.Empty;
                                }
                                if (!demandCreationDate.HasValue && dt.Columns.Contains("IT5HDMDDCRE"))
                                {
                                    demandCreationDate = TryParseSqlDate(lastDemandRow["IT5HDMDDCRE"]);
                                }

                                for (int rIdx = dt.Rows.Count - 1; rIdx >= 0; rIdx--)
                                {
                                    DataRow dRow = dt.Rows[rIdx];
                                    if (string.IsNullOrWhiteSpace(productCode) && dt.Columns.Contains("IT5HDMDCPRD"))
                                    {
                                        string p = ReadString(dRow, dt, "IT5HDMDCPRD");
                                        if (!string.IsNullOrWhiteSpace(p)) productCode = p.ToUpperInvariant();
                                    }
                                    if (string.IsNullOrWhiteSpace(channelCode) && dt.Columns.Contains("IT5HDMDCCDI"))
                                    {
                                        string ch = ReadString(dRow, dt, "IT5HDMDCCDI");
                                        if (!string.IsNullOrWhiteSpace(ch)) channelCode = ch.ToUpperInvariant();
                                    }
                                }

                                if (string.Equals(cleanedContract, cleanedInput, StringComparison.OrdinalIgnoreCase) &&
                                    dt.Columns.Contains("IT5HDMDNREFEXNDOS"))
                                {
                                    foreach (DataRow dRow in dt.Rows)
                                    {
                                        string? refDos = dRow["IT5HDMDNREFEXNDOS"]?.ToString()?.Trim();
                                        if (!string.IsNullOrWhiteSpace(refDos))
                                        {
                                            string digits = new string(refDos.Where(char.IsDigit).ToArray());
                                            if (digits.Length == 12)
                                            {
                                                cleanedContract = refDos;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        },
                        token).ConfigureAwait(false);
                }
            }
            else
            {
                sbElia.AppendLine($"### ELIA SECTION : NO DATA FOUND IN {Settings.DbConfig.GetLifeDatabase(envSuffix)} ###");
            }
            #endregion

            token.ThrowIfCancellationRequested();

            if (!string.Equals(cleanedContract, cleanedInput, StringComparison.OrdinalIgnoreCase))
            {
                jclContract = ResolveJclContract(cleanedContract, internalIdString);
            }
            else if (effectiveFirstIsDemand && internalIdString == "Not found")
            {
                jclContract = "-";
            }

            // 3. Détection SQL pré-D0 (LV.PRCTT0 / LV.PECHT0 / LV.PRIST0) et vérification BrokerPendingQueueService lorsque le contrat est absent de LV.SCNTT0
            bool hasPreD0BillingRows = false;
            bool isInBrokerQueue = false;
            var preD0EvidenceParts = new List<string>();

            if (!internalIdValue.HasValue && jclContract != "-")
            {
                if (ContractNumberHelper.TryDeriveNoCnt(jclContract, allowTechnicalShortContract: true, out long preD0NoCnt, out _))
                {
                    var preD0Probe = await ProbePreD0LisaPaymentTablesAsync(envSuffix, preD0NoCnt, token).ConfigureAwait(false);
                    if (preD0Probe.HasAnyRow)
                    {
                        hasPreD0BillingRows = true;
                        preD0EvidenceParts.Add($"PRCTT0={preD0Probe.PrctCount}/PECHT0={preD0Probe.PechtCount}/PRIST0={preD0Probe.PristCount}");
                        if (string.IsNullOrWhiteSpace(prctBucp) && !string.IsNullOrWhiteSpace(preD0Probe.LastBucp))
                        {
                            prctBucp = preD0Probe.LastBucp.PadLeft(5, '0');
                        }
                        if (string.IsNullOrWhiteSpace(prctCmdpmt) && !string.IsNullOrWhiteSpace(preD0Probe.LastCmdpmt))
                        {
                            prctCmdpmt = preD0Probe.LastCmdpmt.ToUpperInvariant();
                        }
                    }
                }
            }

            if (!internalIdValue.HasValue)
            {
                try
                {
                    IReadOnlyList<PendingBrokerActivationItem> queuedEnvItems =
                        await _brokerQueueService.GetItemsByEnvironmentAsync(envSuffix, includeCompleted: false, token)
                            .ConfigureAwait(false);

                    PendingBrokerActivationItem? matchedQueueItem = queuedEnvItems.FirstOrDefault(q =>
                        (jclContract != "-" && string.Equals(q.ContractNoCnt9, jclContract, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(cleanedContract) &&
                         !string.IsNullOrWhiteSpace(q.ContractFormatted372) &&
                         string.Equals(
                             ContractNumberHelper.FormatDisplay372(cleanedContract),
                             q.ContractFormatted372,
                             StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(primaryDemandId) &&
                         string.Equals(q.DemandId, primaryDemandId, StringComparison.OrdinalIgnoreCase)));

                    if (matchedQueueItem != null)
                    {
                        isInBrokerQueue = true;
                        preD0EvidenceParts.Add($"File Broker {envSuffix}");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Diagnostics.Debug.WriteLine($"[ExtractionService] Broker queue check note: {ex.Message}");
                }
            }

            // 4. Classification stricte Canal (sans jamais replier ChannelCode sur ProcessCode) & Catégorie Produit (C01 B21/B23, C05 Sans/Avec Fonds)
            List<string> uniqueFunds = activeDiscoveredFunds
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string businessChannel = "-";
            string bucp = "-";
            string cmdpmt = "-";
            string routingRule = "-";

            if (!string.IsNullOrWhiteSpace(channelCode))
            {
                var confirmedRouting = PreActivationRoutingService.ResolveConfirmedPaymentRouting(channelCode);
                if (!string.IsNullOrWhiteSpace(confirmedRouting.Bucp))
                {
                    businessChannel = confirmedRouting.BusinessChannel;
                    bucp = confirmedRouting.Bucp;
                    cmdpmt = confirmedRouting.Cmdpmt;
                    routingRule = AutomaticActivationPlan.ResolveRouting(channelCode).Rule;
                }
            }

            if (!string.IsNullOrWhiteSpace(prctBucp))
            {
                bucp = prctBucp;
            }
            if (!string.IsNullOrWhiteSpace(prctCmdpmt))
            {
                cmdpmt = prctCmdpmt;
            }
            if (businessChannel == "-" && bucp != "-")
            {
                businessChannel = bucp switch
                {
                    "00382" or "00182" => "BANK",
                    "80819" => "BROKER_NEW_GEN",
                    "49797" => "BROKER_LEGACY",
                    _ => "-"
                };
            }
            if (businessChannel == "-" && isInBrokerQueue)
            {
                businessChannel = "BROKER_NEW_GEN";
            }

            DistributionChannel distributionChannel = ContractProfileClassifier.ResolveDistributionChannel(
                ActivationPaymentChannel.Unknown,
                businessChannel == "-" ? null : businessChannel,
                channelCode,
                bucp == "-" ? null : bucp,
                cmdpmt == "-" ? null : cmdpmt);

            if (distributionChannel == DistributionChannel.Unknown && isInBrokerQueue)
            {
                distributionChannel = DistributionChannel.Broker;
            }

            ContractProductCategory productCategory = ContractProfileClassifier.ResolveCategory(
                processCode,
                productCode,
                Math.Max(fundFeatureCount, uniqueFunds.Count),
                uniqueFunds);

            bool isBranch23 = productCategory.RequiresFundsAndVniJobs();
            string branchDisplay = productCategory != ContractProductCategory.Unknown
                ? productCategory.ToDisplayBadge(processCode)
                : (isBranch23 ? "Branche 23" : "Branche 21");

            string branchDetectionReason = productCategory switch
            {
                ContractProductCategory.C05_WithFunds =>
                    $"Processus C05 avec {Math.Max(fundFeatureCount, uniqueFunds.Count)} fonds actif(s) résolu(s)",
                ContractProductCategory.C05_WithoutFunds =>
                    "Processus C05 sans fonds actif (D0 + D2 uniquement)",
                ContractProductCategory.C01_Branch23 =>
                    fundFeatureCount > 0 || uniqueFunds.Count > 0
                        ? $"ELIA TB5UGFF/TB5UPRF ({Math.Max(fundFeatureCount, uniqueFunds.Count)} fonds actif(s))"
                        : $"ProductCode '{productCode}' référencé en Branche 23",
                _ => $"Processus {(string.IsNullOrWhiteSpace(processCode) ? "C01" : processCode)} / Produit '{(string.IsNullOrWhiteSpace(productCode) ? "-" : productCode)}' sans fonds"
            };

            // Diagnostic précis de l'état LISA / ELIA
            ExtractionLisaState lisaState;
            if (internalIdValue.HasValue)
            {
                lisaState = ExtractionLisaState.ActiveInLisa;
            }
            else if (distributionChannel == DistributionChannel.Broker && (hasPreD0BillingRows || isInBrokerQueue))
            {
                lisaState = ExtractionLisaState.BrokerPreD0Paused;
            }
            else if (eliaUconId != "Not found")
            {
                lisaState = ExtractionLisaState.ReadyEliaOnly;
            }
            else
            {
                lisaState = ExtractionLisaState.NotFoundOrError;
            }

            // Extraction de la dernière VNI (LV000GD0.LV.GFCRT0) pour les supports actifs
            onStepProgress?.Invoke(Math.Max(1, totalProgressSteps - 1), totalProgressSteps, $"Vérification VNI & Routage ({branchDisplay}) pour {cleanedContract}...");
            string latestVniInfo = string.Empty;
            if (uniqueFunds.Count > 0)
            {
                latestVniInfo = await TryExtractFundValuationsAsync(
                        envSuffix,
                        uniqueFunds,
                        sbLisa,
                        () => Interlocked.Increment(ref tablesExtractedCount),
                        token)
                    .ConfigureAwait(false);
            }
            onStepProgress?.Invoke(totalProgressSteps, totalProgressSteps, $"Synthèse & écriture du snapshot CSV pour {cleanedContract} ({tablesExtractedCount} tables)...");

            bool validDvrs = paymentDate.HasValue &&
                             (!contractStartDate.HasValue || paymentDate.Value.Date >= contractStartDate.Value.Date) &&
                             (!firstPaymentDate.HasValue || paymentDate.Value.Date >= firstPaymentDate.Value.Date);
            DateTime? resolvedRunDate = validDvrs
                ? paymentDate
                : (firstPaymentDate ?? contractStartDate ?? demandCreationDate ?? paymentDate);
            string runDateSource = validDvrs
                ? "TB5UPRP.IT5UPRPDVRS (DateVersement)"
                : firstPaymentDate.HasValue
                    ? "TB5UPRP.IT5UPRPDPMRPAI (DatePremierePrime)"
                    : contractStartDate.HasValue
                        ? "TB5UCON.IT5UCONDDEB (DateDebutContrat)"
                        : demandCreationDate.HasValue
                            ? "TB5HDMD.IT5HDMDDCRE"
                            : paymentDate.HasValue
                                ? "TB5UPRP.IT5UPRPDVRS"
                                : "-";
            string runDateDisplay = resolvedRunDate.HasValue
                ? resolvedRunDate.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
                : "-";
            string consolidationDateDisplay = resolvedRunDate.HasValue
                ? BankingCalendar.AddBankBusinessDays(resolvedRunDate.Value, Settings.Branch23.ConsolidationBankBusinessDays)
                    .ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
                : "-";
            string amountJcl = decimal.TryParse(premiumAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal parsedPrem) && parsedPrem > 0m
                ? AutomaticActivationPlan.FormatAmountForJcl(parsedPrem)
                : "-";

            string fundsSummary = "-";
            if (uniqueFunds.Count > 0)
            {
                var parts = new List<string> { string.Join(", ", uniqueFunds) };
                if (!string.IsNullOrWhiteSpace(lisaMvtState))
                {
                    parts.Add(lisaMvtState);
                }
                if (!string.IsNullOrWhiteSpace(latestVniInfo))
                {
                    parts.Add(latestVniInfo);
                }
                fundsSummary = string.Join(" | ", parts);
            }
            else if (isBranch23 && !string.IsNullOrWhiteSpace(lisaMvtState))
            {
                fundsSummary = lisaMvtState;
            }

            List<InterestRatePeriod> orderedInterestRates = interestRates
                .OrderBy(rate => rate.StartDate ?? DateTime.MaxValue)
                .ThenBy(rate => rate.EndDate ?? DateTime.MaxValue)
                .ToList();

            if (lisaProductCode == "-")
            {
                lisaProductCode = cProp != "-"
                    ? cProp
                    : (orderedInterestRates
                        .Select(rate => rate.LisaProductCode)
                        .FirstOrDefault(code => !string.IsNullOrWhiteSpace(code) && code != "-") ?? "-");
            }

            string interestRatesSummary = BuildInterestRatesSummary(orderedInterestRates);
            string finalLisaContent = sbLisa.ToString();
            string finalEliaContent = sbElia.ToString();
            string savedFilePath = Settings.OutputDir;

            if (saveIndividualFile)
            {
                Directory.CreateDirectory(Settings.OutputDir);
                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string safeContractName = SanitizeFileName(cleanedContract);
                string envLetter = !string.IsNullOrEmpty(envSuffix) ? envSuffix.Substring(0, 1).ToUpperInvariant() : "U";
                string combinedPath = Path.Combine(Settings.OutputDir, $"Extraction_{envLetter}_Uniq_{safeContractName}_{timestamp}.csv");

                string lisaHeader =
                    "================================================================================\n" +
                    $"=== SECTION LISA (INTERNAL ID: {internalIdString} | JCL ID: {jclContract} | BUCP/CMD: {bucp}/{cmdpmt} | BRANCH: {branchDisplay} | FONDS: {fundsSummary} | DB: {Settings.DbConfig.GetApplicationDatabase(envSuffix)}) ===\n" +
                    "================================================================================\n";
                string eliaHeader =
                    "================================================================================\n" +
                    $"=== SECTION ELIA (UCON ID: {eliaUconId} | DEMAND: {eliaDemandId} | PRODUCT: {(string.IsNullOrWhiteSpace(productCode) ? "-" : productCode)} | PROCESS: {(string.IsNullOrWhiteSpace(processCode) ? "-" : processCode)} | CANAL: {businessChannel} ({(string.IsNullOrWhiteSpace(channelCode) ? "-" : channelCode)}) | PRIME: {premiumAmount} | BRANCH: {branchDisplay} | DB: {Settings.DbConfig.GetLifeDatabase(envSuffix)}) ===\n" +
                    "================================================================================\n";

                try
                {
                    await WriteIndividualExtractionFileAsync(combinedPath, lisaHeader, finalLisaContent, eliaHeader, finalEliaContent).ConfigureAwait(false);
                    savedFilePath = combinedPath;
                }
                catch (IOException)
                {
                    string alternativePath = Path.Combine(Settings.OutputDir, $"Extraction_{envLetter}_Uniq_{safeContractName}_{timestamp}_{Guid.NewGuid().ToString("N").Substring(0, 4)}.csv");
                    await WriteIndividualExtractionFileAsync(alternativePath, lisaHeader, finalLisaContent, eliaHeader, finalEliaContent).ConfigureAwait(false);
                    savedFilePath = alternativePath;
                }
            }

            string preD0EvidenceText = string.Join(" + ", preD0EvidenceParts);

            return new ExtractionResult
            {
                ContractReference = cleanedContract,
                JclContract = jclContract,
                FilePath = savedFilePath,
                StatusMessage = $"Extraction saved | ID: {internalIdString} | État: {lisaState} | Produit LISA: {lisaProductCode} | {branchDisplay} | {fundsSummary}",
                InternalId = internalIdString,
                LisaScnttStateCode = lisaScnttStateCode,
                UconId = eliaUconId,
                DemandId = eliaDemandId,
                LisaContent = finalLisaContent,
                EliaContent = finalEliaContent,
                Premium = premiumAmount,
                AmountJcl = amountJcl,
                ProductCode = string.IsNullOrWhiteSpace(productCode) ? "-" : productCode,
                LisaProductCode = lisaProductCode,
                CProp = cProp,
                InterestRates = orderedInterestRates,
                InterestRatesSummary = interestRatesSummary,
                ProcessCode = string.IsNullOrWhiteSpace(processCode) ? "-" : processCode,
                ChannelCode = string.IsNullOrWhiteSpace(channelCode) ? "-" : channelCode,
                BusinessChannel = businessChannel,
                DistributionChannel = distributionChannel,
                ProductCategory = productCategory,
                LisaState = lisaState,
                HasPreD0LisaBillingRows = hasPreD0BillingRows,
                IsInBrokerPendingQueue = isInBrokerQueue,
                PreD0Evidence = preD0EvidenceText,
                Bucp = bucp,
                Cmdpmt = cmdpmt,
                RoutingRule = routingRule,
                RunDate = runDateDisplay,
                RunDateSource = runDateSource,
                ConsolidationDate = consolidationDateDisplay,
                BranchDetectionReason = branchDetectionReason,
                DemandStatus = string.IsNullOrWhiteSpace(demandStatus) ? "-" : demandStatus,
                FundFeatureCount = fundFeatureCount,
                ResolvedFunds = uniqueFunds,
                LisaMovementState = lisaMvtState,
                LatestVniSummary = latestVniInfo,
                FundsSummary = fundsSummary,
                IsBranch23 = isBranch23,
                IsActivated = lisaState == ExtractionLisaState.ActiveInLisa,
                BranchDisplay = branchDisplay,
                TablesExtractedCount = tablesExtractedCount
            };
        }

        private static async Task<(long PrctCount, long PechtCount, long PristCount, string LastBucp, string LastCmdpmt, bool HasAnyRow)> ProbePreD0LisaPaymentTablesAsync(
            string envSuffix,
            long noCnt,
            CancellationToken token)
        {
            const string sql = @"
SELECT
    (SELECT COUNT_BIG(*) FROM [LV].[PRCTT0] WITH (NOLOCK) WHERE NO_CNT = @NoCnt) AS PrctCount,
    (SELECT COUNT_BIG(*) FROM [LV].[PECHT0] WITH (NOLOCK) WHERE NO_CNT = @NoCnt) AS PechtCount,
    (SELECT COUNT_BIG(*) FROM [LV].[PRIST0] WITH (NOLOCK) WHERE NO_CNT = @NoCnt) AS PristCount,
    (SELECT TOP (1) LTRIM(RTRIM(CAST(NO_BISM_BUCP AS VARCHAR(16)))) FROM [LV].[PRCTT0] WITH (NOLOCK) WHERE NO_CNT = @NoCnt ORDER BY TSTAMP_CRT_RCT DESC) AS LastBucp,
    (SELECT TOP (1) LTRIM(RTRIM(C_MD_PMT)) FROM [LV].[PRCTT0] WITH (NOLOCK) WHERE NO_CNT = @NoCnt ORDER BY TSTAMP_CRT_RCT DESC) AS LastCmdpmt;";

            try
            {
                string paymentDbName = Settings.DbConfig.GetLisaPaymentDatabase(envSuffix);
                var paymentDb = new DatabaseManager(envSuffix, paymentDbName);
                using DataTable dt = await paymentDb.GetDataAsync(
                    sql,
                    new Dictionary<string, object> { ["@NoCnt"] = noCnt },
                    token).ConfigureAwait(false);

                if (dt.Rows.Count == 0)
                {
                    return (0, 0, 0, string.Empty, string.Empty, false);
                }

                DataRow row = dt.Rows[0];
                long prct = row["PrctCount"] != DBNull.Value ? Convert.ToInt64(row["PrctCount"], CultureInfo.InvariantCulture) : 0;
                long pecht = row["PechtCount"] != DBNull.Value ? Convert.ToInt64(row["PechtCount"], CultureInfo.InvariantCulture) : 0;
                long prist = row["PristCount"] != DBNull.Value ? Convert.ToInt64(row["PristCount"], CultureInfo.InvariantCulture) : 0;
                string lastBucp = ReadString(row, dt, "LastBucp");
                string lastCmd = ReadString(row, dt, "LastCmdpmt");

                return (prct, pecht, prist, lastBucp, lastCmd, prct > 0 || pecht > 0 || prist > 0);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (0, 0, 0, string.Empty, string.Empty, false);
            }
        }

        private static string ReadString(DataRow row, DataTable table, string columnName)
        {
            if (!table.Columns.Contains(columnName) || row[columnName] == DBNull.Value)
            {
                return string.Empty;
            }
            return row[columnName]?.ToString()?.Trim() ?? string.Empty;
        }

        private static DateTime? ReadDate(DataRow row, DataTable table, string columnName)
        {
            return table.Columns.Contains(columnName) ? TryParseSqlDate(row[columnName]) : null;
        }

        private static decimal? ReadDecimal(DataRow row, DataTable table, string columnName)
        {
            if (!table.Columns.Contains(columnName) || row[columnName] == DBNull.Value)
            {
                return null;
            }
            if (row[columnName] is decimal value)
            {
                return value;
            }
            string raw = row[columnName]?.ToString()?.Trim().Replace(',', '.') ?? string.Empty;
            return decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal parsed)
                ? parsed
                : null;
        }

        private static string BuildInterestRatesSummary(IReadOnlyList<InterestRatePeriod> rates)
        {
            return rates.Count == 0
                ? "- (aucun taux TB5LGDR trouvé)"
                : string.Join(" ; ", rates.Select(rate => rate.Display));
        }

        private static async Task<string> TryExtractFundValuationsAsync(
            string envSuffix,
            IReadOnlyList<string> funds,
            StringBuilder sbLisa,
            Action onTableAdded,
            CancellationToken token)
        {
            if (funds == null || funds.Count == 0)
            {
                return string.Empty;
            }

            try
            {
                string valuationDbName = Settings.DbConfig.GetFundValuationDatabase(envSuffix);
                var valuationDb = new DatabaseManager(envSuffix, valuationDbName);

                var parameters = new Dictionary<string, object>();
                var paramNames = new List<string>();
                for (int i = 0; i < funds.Count; i++)
                {
                    string pName = $"@f{i}";
                    paramNames.Add(pName);
                    parameters[pName] = funds[i];
                }

                string inClause = string.Join(", ", paramNames);
                string sql = $@"
SELECT TOP (30)
    LTRIM(RTRIM(C_FONDS)) AS C_FONDS,
    D_COURS,
    C_VALID_COURS,
    M_UNT_BANQ,
    D_INTRO_COURS,
    LTRIM(RTRIM(C_DEV)) AS C_DEV,
    LTRIM(RTRIM(NM_JOB_DMOD)) AS NM_JOB_DMOD
FROM [LV].[GFCRT0] WITH (NOLOCK)
WHERE C_FONDS IN ({inClause})
ORDER BY C_FONDS ASC, D_COURS DESC;";

                using DataTable dtVni = await valuationDb.GetDataAsync(sql, parameters, token).ConfigureAwait(false);
                if (dtVni.Rows.Count > 0)
                {
                    onTableAdded();
                    CsvFormatter.AddTableToBuffer(sbLisa, "LV.GFCRT0 (VNI FONDS)", dtVni);
                    DataRow latestRow = dtVni.Rows[0];
                    string latestDate = latestRow["D_COURS"] is DateTime d
                        ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : latestRow["D_COURS"]?.ToString() ?? "-";
                    string latestVal = latestRow["M_UNT_BANQ"] != DBNull.Value
                        ? Convert.ToDecimal(latestRow["M_UNT_BANQ"], CultureInfo.InvariantCulture).ToString("0.000", CultureInfo.InvariantCulture)
                        : "-";
                    return $"VNI {latestDate} ({latestVal})";
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Non bloquant si LV000GD0 n'est pas joignable
            }

            return string.Empty;
        }

        private static string ResolveJclContract(string contractReference, string internalId)
        {
            if (ContractNumberHelper.TryDeriveNoCnt(contractReference, allowTechnicalShortContract: true, out _, out string jcl9))
            {
                return jcl9;
            }

            string internalDigits = new string((internalId ?? string.Empty).Where(char.IsDigit).ToArray());
            if (internalDigits.Length is >= 7 and <= 9)
            {
                return internalDigits;
            }

            return "-";
        }

        private static DateTime? TryParseSqlDate(object? rawValue)
        {
            if (rawValue == null || rawValue == DBNull.Value)
            {
                return null;
            }

            if (rawValue is DateTime dt)
            {
                return dt.Year > 1900 ? dt.Date : null;
            }

            string text = rawValue.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string[] formats = { "yyyy-MM-dd", "yyyyMMdd", "dd/MM/yyyy", "dd-MM-yyyy", "yyyy-MM-dd HH:mm:ss" };
            if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed) ||
                DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                return parsed.Year > 1900 ? parsed.Date : null;
            }

            return null;
        }

        private static string FormatDecimalString(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "0";
            }
            string cleaned = raw.Replace(",", ".").Trim();
            return decimal.TryParse(cleaned, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal parsed)
                ? parsed.ToString("0.00", CultureInfo.InvariantCulture)
                : raw.Trim();
        }

        private static async Task WriteIndividualExtractionFileAsync(
            string path,
            string lisaHeader,
            string lisaContent,
            string eliaHeader,
            string eliaContent)
        {
            using var writer = new StreamWriter(path, false, Encoding.UTF8);
            await writer.WriteAsync(lisaHeader).ConfigureAwait(false);
            await writer.WriteAsync(lisaContent).ConfigureAwait(false);
            await writer.WriteLineAsync().ConfigureAwait(false);
            await writer.WriteAsync(eliaHeader).ConfigureAwait(false);
            await writer.WriteAsync(eliaContent).ConfigureAwait(false);
        }

        private static string SanitizeFileName(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return "Unknown";
            }
            char[] invalidChars = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(input.Length);
            foreach (char c in input)
            {
                sb.Append(invalidChars.Contains(c) ? '_' : c);
            }
            return sb.ToString();
        }

        private async Task ExtractAndAppendTablesAsync(
            string envSuffix,
            IReadOnlyDictionary<string, string> envQueries,
            IReadOnlyList<string> tablesList,
            string parameterName,
            object parameterValue,
            StringBuilder sb,
            Action<string, DataTable>? onTableExtracted,
            CancellationToken token = default)
        {
            string[] resultsArray = new string[tablesList.Count];

            using var semaphore = new SemaphoreSlim(10);
            var tasks = new List<Task>(tablesList.Count);
            var db = new DatabaseManager(envSuffix);
            var queryParams = new Dictionary<string, object> { { parameterName, parameterValue } };

            async Task ExtractSingleTableAsync(int index, string table)
            {
                try
                {
                    token.ThrowIfCancellationRequested();

                    await semaphore.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        token.ThrowIfCancellationRequested();

                        if (envQueries.TryGetValue(table, out string? sql) && !string.IsNullOrEmpty(sql))
                        {
                            using var dt = await db.GetDataAsync(sql, queryParams, token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();

                            onTableExtracted?.Invoke(table, dt);

                            var tempSb = new StringBuilder();
                            CsvFormatter.AddTableToBuffer(tempSb, table, dt);
                            resultsArray[index] = tempSb.ToString();
                        }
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
                    string cleanErr = (ex.Message ?? "SQL Error")
                        .Replace("\r", " ")
                        .Replace("\n", " ")
                        .Trim();
                    resultsArray[index] =
                        "--------------------------------------------------------------------------------\n" +
                        $"### TABLE : {table} | Rows : 0 | EXTRACTION ERROR : {cleanErr}\n" +
                        "--------------------------------------------------------------------------------\n" +
                        "NO DATA FOUND\n\n";
                }
            }

            for (int i = 0; i < tablesList.Count; i++)
            {
                tasks.Add(ExtractSingleTableAsync(i, tablesList[i]));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            foreach (string content in resultsArray)
            {
                if (!string.IsNullOrEmpty(content))
                {
                    sb.Append(content);
                }
            }
        }
    }
}
