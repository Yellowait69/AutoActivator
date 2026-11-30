using System.Collections.Generic;

namespace AutoActivator.Sql
{
    public static partial class SqlQueries
    {
        private static void AddPreActivationQueries(
            IDictionary<string, string> queries,
            string fj1)
        {
            queries["GET_PRE_ACTIVATION_ROUTING"] = $@"
;WITH RawDemand AS
(
    SELECT TOP (1)
        d.IT5HDMDAIDN AS DemandId,
        d.IT5HDMDDCRE AS DemandCreationDate,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') AS ProductCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') AS ProcessCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCCDI)), '') AS ChannelCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCAPL)), '') AS ApplicationChannelCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCSTA)), '') AS DemandStatus,
        d.IT5HDMDAIDNDMDREF AS ReferenceDemandId,
        d.IT5HDMDAIDNDMDLIE AS LinkedDemandId,
        d.IT5HDMDNSEQAVE AS AddendumSequence,
        d.IT5HDMDNREFEXNDOS AS ExternalDossierRef,
        d.IT5HDMDDTISMAJDB2 AS LastEliaUpdate
    FROM {fj1}.[TB5HDMD] AS d WITH (NOLOCK)
    WHERE d.IT5HDMDAIDN = @DemandId
    ORDER BY
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
        d.IT5HDMDDTISMAJDB2 DESC
),
DemandData AS
(
    SELECT
        rd.DemandId,
        rd.DemandCreationDate,
        COALESCE(rd.ProductCode, rel.ProductCode) AS ProductCode,
        COALESCE(rd.ProcessCode, rel.ProcessCode) AS ProcessCode,
        COALESCE(rd.ChannelCode, rel.ChannelCode) AS ChannelCode,
        COALESCE(rd.ApplicationChannelCode, rel.ApplicationChannelCode) AS ApplicationChannelCode,
        rd.DemandStatus,
        rd.ReferenceDemandId,
        rd.LinkedDemandId,
        rd.AddendumSequence,
        rd.LastEliaUpdate
    FROM RawDemand AS rd
    OUTER APPLY
    (
        SELECT TOP (1)
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') AS ProductCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPCS)), '') AS ProcessCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') AS ChannelCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCAPL)), '') AS ApplicationChannelCode
        FROM {fj1}.[TB5HDMD] AS d2 WITH (NOLOCK)
        WHERE d2.IT5HDMDAIDN <> rd.DemandId
          AND (
                 (rd.ReferenceDemandId IS NOT NULL AND rd.ReferenceDemandId > 0 AND d2.IT5HDMDAIDN = rd.ReferenceDemandId)
              OR (rd.LinkedDemandId IS NOT NULL AND rd.LinkedDemandId > 0 AND d2.IT5HDMDAIDN = rd.LinkedDemandId)
              OR d2.IT5HDMDAIDNDMDREF = rd.DemandId
              OR d2.IT5HDMDAIDNDMDLIE = rd.DemandId
              OR (
                     NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), rd.ExternalDossierRef))), '') IS NOT NULL
                 AND NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), rd.ExternalDossierRef))), '0') IS NOT NULL
                 AND d2.IT5HDMDNREFEXNDOS = rd.ExternalDossierRef
                 )
              )
        ORDER BY
            CASE WHEN rd.ReferenceDemandId IS NOT NULL AND d2.IT5HDMDAIDN = rd.ReferenceDemandId THEN 0 ELSE 1 END,
            CASE WHEN rd.LinkedDemandId IS NOT NULL AND d2.IT5HDMDAIDN = rd.LinkedDemandId THEN 0 ELSE 1 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
            d2.IT5HDMDDTISMAJDB2 DESC
    ) AS rel
)
SELECT TOP (1)
    demand.DemandId,
    demand.DemandCreationDate,
    COALESCE(demand.ProductCode, uconDemand.ProductCode) AS ProductCode,
    COALESCE(demand.ProcessCode, uconDemand.ProcessCode) AS ProcessCode,
    COALESCE(demand.ChannelCode, uconDemand.ChannelCode) AS ChannelCode,
    COALESCE(demand.ApplicationChannelCode, uconDemand.ApplicationChannelCode) AS ApplicationChannelCode,
    demand.DemandStatus,
    demand.ReferenceDemandId,
    demand.LinkedDemandId,
    COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(demand.AddendumSequence, 0)) AS AddendumSequence,
    demand.LastEliaUpdate,
    h.IT5UCONAIDN AS EliaContractId,
    NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') AS ContractNumber,
    u.IT5UCONDDEB AS ContractStartDate,
    premium.PremiumSequence,
    premium.GrossPremium,
    premium.NetPremium,
    premium.FirstPaymentDate,
    premium.PaymentDate,
    payment.PaymentMethodCode,
    payment.PremiumGroupType,
    ISNULL(fundInfo.ActiveFundFeatureCount, 0) AS ActiveFundFeatureCount,
    ISNULL(fundInfo.HistoricalFundFeatureCount, 0) AS HistoricalFundFeatureCount,
    ISNULL(fundInfo.FormulaFeatureCount, 0) AS FormulaFeatureCount,
    ISNULL(fundInfo.ActiveFundFeatureCount, 0) AS FundFeatureCount,
    CASE
        WHEN h.IT5UCONAIDN IS NULL THEN 'DEMAND_FOUND_NO_ELIA_CONTRACT'
        WHEN NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') IS NULL THEN 'ELIA_CONTRACT_FOUND_NO_CONTRACT_NUMBER'
        WHEN COALESCE(demand.ProductCode, uconDemand.ProductCode) IS NULL THEN 'PRODUCT_NOT_RESOLVED'
        WHEN COALESCE(demand.ProcessCode, uconDemand.ProcessCode) IS NULL THEN 'PROCESS_NOT_RESOLVED'
        WHEN COALESCE(demand.ChannelCode, uconDemand.ChannelCode) IS NULL THEN 'CHANNEL_NOT_RESOLVED'
        ELSE 'OK'
    END AS RoutingStatus
FROM DemandData AS demand
LEFT JOIN {fj1}.[TB5HELT] AS h WITH (NOLOCK)
    ON (
           h.IT5HDMDAIDN = demand.DemandId
        OR (demand.ReferenceDemandId IS NOT NULL AND demand.ReferenceDemandId > 0 AND h.IT5HDMDAIDN = demand.ReferenceDemandId)
        OR (demand.LinkedDemandId IS NOT NULL AND demand.LinkedDemandId > 0 AND h.IT5HDMDAIDN = demand.LinkedDemandId)
       )
LEFT JOIN {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    ON u.IT5UCONAIDN = h.IT5UCONAIDN
OUTER APPLY
(
    SELECT TOP (1)
        NULLIF(LTRIM(RTRIM(du.IT5HDMDCPRD)), '') AS ProductCode,
        NULLIF(LTRIM(RTRIM(du.IT5HDMDCPCS)), '') AS ProcessCode,
        NULLIF(LTRIM(RTRIM(du.IT5HDMDCCDI)), '') AS ChannelCode,
        NULLIF(LTRIM(RTRIM(du.IT5HDMDCAPL)), '') AS ApplicationChannelCode
    FROM {fj1}.[TB5HELT] AS hu WITH (NOLOCK)
    INNER JOIN {fj1}.[TB5HDMD] AS du WITH (NOLOCK)
        ON du.IT5HDMDAIDN = hu.IT5HDMDAIDN
    WHERE h.IT5UCONAIDN IS NOT NULL
      AND hu.IT5UCONAIDN = h.IT5UCONAIDN
      AND hu.IT5HDMDAIDN <> demand.DemandId
    ORDER BY
        CASE WHEN NULLIF(LTRIM(RTRIM(du.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(du.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
        du.IT5HDMDDTISMAJDB2 DESC,
        hu.IT5HDMDAIDN DESC
) AS uconDemand
OUTER APPLY
(
    SELECT TOP (1)
        p.IT5UAVENSEQ AS PremiumSequence,
        p.IT5UPRPUBRU AS GrossPremium,
        p.IT5UPRPUNET AS NetPremium,
        p.IT5UPRPDPMRPAI AS FirstPaymentDate,
        p.IT5UPRPDVRS AS PaymentDate
    FROM {fj1}.[TB5UPRP] AS p WITH (NOLOCK)
    WHERE p.IT5UCONAIDN = h.IT5UCONAIDN
    ORDER BY
        CASE WHEN p.IT5UPRPUBRU IS NOT NULL AND p.IT5UPRPUBRU > 0 THEN 0 ELSE 1 END,
        p.IT5UAVENSEQ DESC,
        CASE WHEN p.IT5UPRPUNET IS NOT NULL THEN 0 ELSE 1 END,
        p.IT5UPRPUBRU DESC,
        p.IT5UPRPUNET DESC
) AS premium
OUTER APPLY
(
    SELECT TOP (1)
        NULLIF(LTRIM(RTRIM(pm.IT5UPMPCMDEPAI)), '') AS PaymentMethodCode,
        NULLIF(LTRIM(RTRIM(pm.IT5UPMPCCTYPGRPPRI)), '') AS PremiumGroupType
    FROM {fj1}.[TB5UPMP] AS pm WITH (NOLOCK)
    WHERE pm.IT5UCONAIDN = h.IT5UCONAIDN
    ORDER BY pm.IT5UAVENSEQ DESC, pm.IT5UGARCGAR
) AS payment
OUTER APPLY
(
    SELECT
        COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(demand.AddendumSequence, 0)) AS TargetAve,
        COALESCE(
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = h.IT5UCONAIDN
                  AND (
                         COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(demand.AddendumSequence, 0)) IS NULL
                      OR ffx.IT5UAVENSEQ <= COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(demand.AddendumSequence, 0))
                      )
            ),
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = h.IT5UCONAIDN
            )
        ) AS EffectiveGffAve,
        (
            SELECT MAX(prfx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
            WHERE prfx.IT5UCONAIDN = h.IT5UCONAIDN
        ) AS MaxPrfAve
) AS aveScope
OUTER APPLY
(
    SELECT
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
            WHERE ff.IT5UCONAIDN = h.IT5UCONAIDN
              AND (aveScope.EffectiveGffAve IS NULL OR ff.IT5UAVENSEQ = aveScope.EffectiveGffAve)
              AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
              AND (ff.IT5UGFFDIAC IS NULL
                OR ff.IT5UGFFDIAC <= '1900-01-01'
                OR ff.IT5UGFFDIAC >= '2999-12-31')
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prf WITH (NOLOCK)
            WHERE prf.IT5UCONAIDN = h.IT5UCONAIDN
              AND NULLIF(LTRIM(RTRIM(prf.IT5UPRFCFND)), '') IS NOT NULL
              AND (
                     (prf.IT5UPRFPRPIFND IS NULL AND prf.IT5UPRFQETIFND IS NULL)
                  OR ISNULL(prf.IT5UPRFPRPIFND, 0) > 0
                  OR ISNULL(prf.IT5UPRFQETIFND, 0) > 0
                  )
              AND (
                     CASE
                         WHEN UPPER(ISNULL(COALESCE(demand.ProcessCode, uconDemand.ProcessCode), '')) = 'C05'
                             THEN CASE
                                      WHEN aveScope.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = aveScope.TargetAve THEN 1
                                      WHEN aveScope.TargetAve IS NULL
                                           AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve
                                           AND prf.IT5UAVENSEQ >= ISNULL(aveScope.EffectiveGffAve, 0) THEN 1
                                      ELSE 0
                                  END
                         ELSE CASE
                                  WHEN (premium.PremiumSequence IS NOT NULL AND prf.IT5UAVENSEQ = premium.PremiumSequence)
                                    OR (aveScope.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = aveScope.TargetAve)
                                    OR (premium.PremiumSequence IS NULL AND aveScope.TargetAve IS NULL AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve) THEN 1
                                  ELSE 0
                              END
                     END = 1
                  )
        ) AS ActiveFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ffAll WITH (NOLOCK)
            WHERE ffAll.IT5UCONAIDN = h.IT5UCONAIDN
              AND (NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFNDDSI)), '') IS NOT NULL)
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prfAll WITH (NOLOCK)
            WHERE prfAll.IT5UCONAIDN = h.IT5UCONAIDN
              AND NULLIF(LTRIM(RTRIM(prfAll.IT5UPRFCFND)), '') IS NOT NULL
        ) AS HistoricalFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UFML] AS fml WITH (NOLOCK)
            WHERE fml.IT5UCONAIDN = h.IT5UCONAIDN
        ) AS FormulaFeatureCount
) AS fundInfo
ORDER BY
    CASE WHEN h.IT5UCONAIDN IS NULL THEN 1 ELSE 0 END,
    CASE WHEN NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') IS NULL THEN 1 ELSE 0 END,
    CASE WHEN h.IT5HDMDAIDN = demand.DemandId THEN 0 ELSE 1 END,
    h.IT5UCONAIDN DESC;";

            queries["GET_ELIA_DEMAND_ROUTING"] = $@"
;WITH RawDemand AS
(
    SELECT TOP (1)
        d.IT5HDMDAIDN AS DemandId,
        d.IT5HDMDDCRE AS DemandCreationDate,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') AS ProductCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') AS ProcessCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCCDI)), '') AS ChannelCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCAPL)), '') AS ApplicationChannelCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCSTA)), '') AS DemandStatus,
        d.IT5HDMDAIDNDMDREF AS ReferenceDemandId,
        d.IT5HDMDAIDNDMDLIE AS LinkedDemandId,
        d.IT5HDMDNSEQAVE AS AddendumSequence,
        d.IT5HDMDNREFEXNDOS AS ExternalDossierRef,
        d.IT5HDMDDTISMAJDB2 AS LastEliaUpdate
    FROM {fj1}.[TB5HDMD] AS d WITH (NOLOCK)
    WHERE d.IT5HDMDAIDN = @DemandId
    ORDER BY
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCAPL)), '') IS NULL THEN 1 ELSE 0 END,
        d.IT5HDMDDTISMAJDB2 DESC
)
SELECT TOP (1)
    rd.DemandId,
    rd.DemandCreationDate,
    COALESCE(rd.ProductCode, rel.ProductCode) AS ProductCode,
    COALESCE(rd.ProcessCode, rel.ProcessCode) AS ProcessCode,
    COALESCE(rd.ChannelCode, rel.ChannelCode) AS ChannelCode,
    COALESCE(rd.ApplicationChannelCode, rel.ApplicationChannelCode) AS ApplicationChannelCode,
    rd.DemandStatus,
    rd.ReferenceDemandId,
    rd.LinkedDemandId,
    rd.AddendumSequence,
    rd.LastEliaUpdate
FROM RawDemand AS rd
OUTER APPLY
(
    SELECT TOP (1)
        NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') AS ProductCode,
        NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPCS)), '') AS ProcessCode,
        NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') AS ChannelCode,
        NULLIF(LTRIM(RTRIM(d2.IT5HDMDCAPL)), '') AS ApplicationChannelCode
    FROM {fj1}.[TB5HDMD] AS d2 WITH (NOLOCK)
    WHERE d2.IT5HDMDAIDN <> rd.DemandId
      AND (
             (rd.ReferenceDemandId IS NOT NULL AND rd.ReferenceDemandId > 0 AND d2.IT5HDMDAIDN = rd.ReferenceDemandId)
          OR (rd.LinkedDemandId IS NOT NULL AND rd.LinkedDemandId > 0 AND d2.IT5HDMDAIDN = rd.LinkedDemandId)
          OR d2.IT5HDMDAIDNDMDREF = rd.DemandId
          OR d2.IT5HDMDAIDNDMDLIE = rd.DemandId
          OR (
                 NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), rd.ExternalDossierRef))), '') IS NOT NULL
             AND NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), rd.ExternalDossierRef))), '0') IS NOT NULL
             AND d2.IT5HDMDNREFEXNDOS = rd.ExternalDossierRef
             )
          )
    ORDER BY
        CASE WHEN rd.ReferenceDemandId IS NOT NULL AND d2.IT5HDMDAIDN = rd.ReferenceDemandId THEN 0 ELSE 1 END,
        CASE WHEN rd.LinkedDemandId IS NOT NULL AND d2.IT5HDMDAIDN = rd.LinkedDemandId THEN 0 ELSE 1 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
        d2.IT5HDMDDTISMAJDB2 DESC
) AS rel;";

            queries["GET_ELIA_DEMAND_CONTRACT_CONTEXT"] = $@"
SELECT DISTINCT
    h.IT5HDMDAIDN AS DemandId,
    h.IT5HPRONSEQ AS ProposalSequence,
    h.IT5UCONAIDN AS EliaContractId,
    h.IT5HELTNSEQCON AS ContractSequence,
    h.IT5HELTNSEQAVEREF AS ReferenceAddendumSequence,
    h.IT5HELTNSEQAVENOU AS NewAddendumSequence,
    NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') AS ContractNumber
FROM {fj1}.[TB5HELT] AS h
LEFT JOIN {fj1}.[TB5UCON] AS u
    ON u.IT5UCONAIDN = h.IT5UCONAIDN
WHERE h.IT5HDMDAIDN = @DemandId
ORDER BY
    EliaContractId,
    ProposalSequence,
    ContractSequence,
    ReferenceAddendumSequence,
    NewAddendumSequence;";

            queries["GET_ELIA_PREMIUM_BY_DEMAND"] = $@"
SELECT TOP (1)
    h.IT5HDMDAIDN AS DemandId,
    p.IT5UCONAIDN AS EliaContractId,
    p.IT5UAVENSEQ AS PremiumSequence,
    p.IT5UPRPUBRU AS GrossPremium,
    p.IT5UPRPUNET AS NetPremium
FROM {fj1}.[TB5HELT] AS h WITH (NOLOCK)
INNER JOIN {fj1}.[TB5UPRP] AS p WITH (NOLOCK)
    ON p.IT5UCONAIDN = h.IT5UCONAIDN
WHERE h.IT5HDMDAIDN = @DemandId
ORDER BY
    CASE WHEN p.IT5UPRPUBRU IS NOT NULL AND p.IT5UPRPUBRU > 0 THEN 0 ELSE 1 END,
    p.IT5UAVENSEQ DESC,
    CASE WHEN p.IT5UPRPUNET IS NOT NULL THEN 0 ELSE 1 END,
    p.IT5UPRPUBRU DESC,
    p.IT5UPRPUNET DESC,
    p.IT5UCONAIDN DESC;";

            queries["GET_ELIA_PAYMENT_METHOD_BY_DEMAND"] = $@"
SELECT
    h.IT5HDMDAIDN AS DemandId,
    pm.IT5UCONAIDN AS EliaContractId,
    pm.IT5UAVENSEQ AS AddendumSequence,
    NULLIF(LTRIM(RTRIM(pm.IT5UGARCGAR)), '') AS GuaranteeCode,
    NULLIF(LTRIM(RTRIM(pm.IT5UPMPCMDEPAI)), '') AS PaymentMethodCode,
    NULLIF(LTRIM(RTRIM(pm.IT5UPMPCCTYPGRPPRI)), '') AS PremiumGroupType,
    pm.IT5UPMPDDEB AS StartDate,
    pm.IT5UPMPDDMD AS MandateDate,
    NULLIF(LTRIM(RTRIM(pm.IT5UPMPCSTATMDA)), '') AS MandateStatus,
    pm.IT5UPMPBIUTLBE AS UsageIndicator,
    pm.IT5UPMPBPRIPRT AS PremiumIndicator
FROM {fj1}.[TB5HELT] AS h WITH (NOLOCK)
INNER JOIN {fj1}.[TB5UPMP] AS pm WITH (NOLOCK)
    ON pm.IT5UCONAIDN = h.IT5UCONAIDN
WHERE h.IT5HDMDAIDN = @DemandId
ORDER BY pm.IT5UAVENSEQ DESC, pm.IT5UGARCGAR;";

            queries["GET_ELIA_FUND_FEATURES_BY_DEMAND"] = $@"
SELECT DISTINCT
    h.IT5HDMDAIDN AS DemandId,
    ff.IT5UCONAIDN AS EliaContractId,
    ff.IT5UAVENSEQ AS AddendumSequence,
    NULLIF(LTRIM(RTRIM(ff.IT5UGARCGAR)), '') AS GuaranteeCode,
    ff.IT5UGFFNSEQ AS FundSequence,
    NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') AS FundCode,
    NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') AS SecondaryFundCode,
    ff.IT5UGFFDACF AS FundActivationDate,
    ff.IT5UGFFDIAC AS FundEndDate,
    CAST(NULL AS decimal(18, 6)) AS FundPercentage,
    NULLIF(LTRIM(RTRIM(ff.IT5UGFFBRAC)), '') AS FundIndicator
FROM {fj1}.[TB5HELT] AS h WITH (NOLOCK)
INNER JOIN {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
    ON ff.IT5UCONAIDN = h.IT5UCONAIDN
WHERE h.IT5HDMDAIDN = @DemandId
  AND ff.IT5UAVENSEQ = COALESCE(
        (
            SELECT MAX(ffx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
            WHERE ffx.IT5UCONAIDN = h.IT5UCONAIDN
              AND (NULLIF(h.IT5HELTNSEQAVENOU, 0) IS NULL OR ffx.IT5UAVENSEQ <= h.IT5HELTNSEQAVENOU)
        ),
        (
            SELECT MAX(ffx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
            WHERE ffx.IT5UCONAIDN = h.IT5UCONAIDN
        ))
  AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
    OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
  AND (ff.IT5UGFFDIAC IS NULL
    OR ff.IT5UGFFDIAC <= '1900-01-01'
    OR ff.IT5UGFFDIAC >= '2999-12-31')
ORDER BY AddendumSequence DESC, GuaranteeCode, FundSequence;";

            queries["GET_ELIA_FUND_FEATURES_BY_CONTRACT"] = $@"
DECLARE @RawContract varchar(64) = LTRIM(RTRIM(@ContractNumber));
DECLARE @Compact varchar(64) = REPLACE(REPLACE(REPLACE(@RawContract, '-', ''), ' ', ''), '.', '');
DECLARE @Formatted372 varchar(64) = CASE
    WHEN LEN(@Compact) = 12 THEN SUBSTRING(@Compact, 1, 3) + '-' + SUBSTRING(@Compact, 4, 7) + '-' + SUBSTRING(@Compact, 11, 2)
    ELSE @RawContract
END;

IF EXISTS (SELECT 1 FROM {fj1}.[TB5UCON] WITH (NOLOCK) WHERE IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract))
    SELECT DISTINCT
        u.IT5UCONAIDN AS EliaContractId,
        LTRIM(RTRIM(u.IT5UCONLREFEXN)) AS ContractNumber,
        ff.IT5UAVENSEQ AS AddendumSequence,
        NULLIF(LTRIM(RTRIM(ff.IT5UGARCGAR)), '') AS GuaranteeCode,
        ff.IT5UGFFNSEQ AS FundSequence,
        NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') AS FundCode,
        NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') AS SecondaryFundCode,
        ff.IT5UGFFDACF AS FundActivationDate,
        ff.IT5UGFFDIAC AS FundEndDate,
        CAST(NULL AS decimal(18, 6)) AS FundPercentage,
        NULLIF(LTRIM(RTRIM(ff.IT5UGFFBRAC)), '') AS FundIndicator
    FROM {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    INNER JOIN {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
        ON ff.IT5UCONAIDN = u.IT5UCONAIDN
    WHERE u.IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract)
      AND ff.IT5UAVENSEQ = (
            SELECT MAX(ffx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
            WHERE ffx.IT5UCONAIDN = u.IT5UCONAIDN)
      AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
        OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
      AND (ff.IT5UGFFDIAC IS NULL
        OR ff.IT5UGFFDIAC <= '1900-01-01'
        OR ff.IT5UGFFDIAC >= '2999-12-31')
    ORDER BY EliaContractId, AddendumSequence DESC, GuaranteeCode, FundSequence;
ELSE
    SELECT DISTINCT
        u.IT5UCONAIDN AS EliaContractId,
        LTRIM(RTRIM(u.IT5UCONLREFEXN)) AS ContractNumber,
        ff.IT5UAVENSEQ AS AddendumSequence,
        NULLIF(LTRIM(RTRIM(ff.IT5UGARCGAR)), '') AS GuaranteeCode,
        ff.IT5UGFFNSEQ AS FundSequence,
        NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') AS FundCode,
        NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') AS SecondaryFundCode,
        ff.IT5UGFFDACF AS FundActivationDate,
        ff.IT5UGFFDIAC AS FundEndDate,
        CAST(NULL AS decimal(18, 6)) AS FundPercentage,
        NULLIF(LTRIM(RTRIM(ff.IT5UGFFBRAC)), '') AS FundIndicator
    FROM {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    INNER JOIN {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
        ON ff.IT5UCONAIDN = u.IT5UCONAIDN
    WHERE REPLACE(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '-', '') = @Compact
      AND ff.IT5UAVENSEQ = (
            SELECT MAX(ffx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
            WHERE ffx.IT5UCONAIDN = u.IT5UCONAIDN)
      AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
        OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
      AND (ff.IT5UGFFDIAC IS NULL
        OR ff.IT5UGFFDIAC <= '1900-01-01'
        OR ff.IT5UGFFDIAC >= '2999-12-31')
    ORDER BY EliaContractId, AddendumSequence DESC, GuaranteeCode, FundSequence;";

            queries["GET_ELIA_PREMIUM_FUNDS_BY_CONTRACT_ID"] = $@"
SELECT DISTINCT
    p.IT5UCONAIDN AS EliaContractId,
    p.IT5UAVENSEQ AS AddendumSequence,
    NULLIF(LTRIM(RTRIM(p.IT5UGARCGAR)), '') AS GuaranteeCode,
    NULLIF(LTRIM(RTRIM(p.IT5UPRPCTYPGRPPRI)), '') AS PremiumGroupType,
    NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') AS FundCode,
    p.IT5UPRFPRPIFND AS FundProportionRaw,
    p.IT5UPRFQETIFND AS FundQuantityRaw,
    p.IT5UPRFDTISMAJDB2 AS LastEliaUpdate,
    CAST(NULL AS varchar(6)) AS SecondaryFundCode,
    CAST(NULL AS decimal(18, 6)) AS FundPercentage,
    'TB5UPRF' AS FundSource
FROM {fj1}.[TB5UPRF] AS p WITH (NOLOCK)
WHERE p.IT5UCONAIDN = @EliaContractId
  AND p.IT5UAVENSEQ = @AddendumSequence
  AND p.IT5UGARCGAR = @GuaranteeCode
  AND NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') IS NOT NULL
  AND (
         (p.IT5UPRFPRPIFND IS NULL AND p.IT5UPRFQETIFND IS NULL)
      OR ISNULL(p.IT5UPRFPRPIFND, 0) > 0
      OR ISNULL(p.IT5UPRFQETIFND, 0) > 0
      )
ORDER BY EliaContractId, AddendumSequence DESC, GuaranteeCode, PremiumGroupType, FundCode;";

            queries["GET_ELIA_PREMIUM_FUNDS_BY_DEMAND"] = $@"
SELECT DISTINCT
    h.IT5HDMDAIDN AS DemandId,
    p.IT5UCONAIDN AS EliaContractId,
    p.IT5UAVENSEQ AS AddendumSequence,
    NULLIF(LTRIM(RTRIM(p.IT5UGARCGAR)), '') AS GuaranteeCode,
    NULLIF(LTRIM(RTRIM(p.IT5UPRPCTYPGRPPRI)), '') AS PremiumGroupType,
    NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') AS FundCode,
    p.IT5UPRFPRPIFND AS FundProportionRaw,
    p.IT5UPRFQETIFND AS FundQuantityRaw,
    p.IT5UPRFDTISMAJDB2 AS LastEliaUpdate,
    CAST(NULL AS varchar(6)) AS SecondaryFundCode,
    CAST(NULL AS decimal(18, 6)) AS FundPercentage,
    'TB5UPRF' AS FundSource
FROM {fj1}.[TB5HELT] AS h WITH (NOLOCK)
INNER JOIN {fj1}.[TB5UPRF] AS p WITH (NOLOCK)
    ON p.IT5UCONAIDN = h.IT5UCONAIDN
LEFT JOIN {fj1}.[TB5HDMD] AS d WITH (NOLOCK)
    ON d.IT5HDMDAIDN = h.IT5HDMDAIDN
WHERE h.IT5HDMDAIDN = @DemandId
  AND NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') IS NOT NULL
  AND (
         (p.IT5UPRFPRPIFND IS NULL AND p.IT5UPRFQETIFND IS NULL)
      OR ISNULL(p.IT5UPRFPRPIFND, 0) > 0
      OR ISNULL(p.IT5UPRFQETIFND, 0) > 0
      )
  AND (
         CASE
             WHEN UPPER(ISNULL(LTRIM(RTRIM(d.IT5HDMDCPCS)), '')) = 'C05'
                 THEN CASE
                          WHEN COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(d.IT5HDMDNSEQAVE, 0)) IS NOT NULL
                               AND p.IT5UAVENSEQ = COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(d.IT5HDMDNSEQAVE, 0)) THEN 1
                          WHEN COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(d.IT5HDMDNSEQAVE, 0)) IS NULL
                               AND p.IT5UAVENSEQ = (
                                   SELECT MAX(prfx.IT5UAVENSEQ)
                                   FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
                                   WHERE prfx.IT5UCONAIDN = h.IT5UCONAIDN)
                               AND p.IT5UAVENSEQ >= ISNULL((
                                   SELECT MAX(ffx.IT5UAVENSEQ)
                                   FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                                   WHERE ffx.IT5UCONAIDN = h.IT5UCONAIDN), 0) THEN 1
                          ELSE 0
                      END
             ELSE CASE
                      WHEN p.IT5UAVENSEQ = COALESCE(
                               NULLIF(h.IT5HELTNSEQAVENOU, 0),
                               NULLIF(d.IT5HDMDNSEQAVE, 0),
                               (SELECT MAX(prfx.IT5UAVENSEQ) FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK) WHERE prfx.IT5UCONAIDN = h.IT5UCONAIDN))
                        OR p.IT5UAVENSEQ = (
                               SELECT MAX(prfx.IT5UAVENSEQ)
                               FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
                               WHERE prfx.IT5UCONAIDN = h.IT5UCONAIDN) THEN 1
                      ELSE 0
                  END
         END = 1
      )
ORDER BY EliaContractId, AddendumSequence DESC, GuaranteeCode, PremiumGroupType, FundCode;";

            queries["GET_ELIA_PREMIUM_FUNDS_BY_CONTRACT"] = $@"
DECLARE @RawContract varchar(64) = LTRIM(RTRIM(@ContractNumber));
DECLARE @Compact varchar(64) = REPLACE(REPLACE(REPLACE(@RawContract, '-', ''), ' ', ''), '.', '');
DECLARE @Formatted372 varchar(64) = CASE
    WHEN LEN(@Compact) = 12 THEN SUBSTRING(@Compact, 1, 3) + '-' + SUBSTRING(@Compact, 4, 7) + '-' + SUBSTRING(@Compact, 11, 2)
    ELSE @RawContract
END;

IF EXISTS (SELECT 1 FROM {fj1}.[TB5UCON] WITH (NOLOCK) WHERE IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract))
    SELECT DISTINCT
        LTRIM(RTRIM(u.IT5UCONLREFEXN)) AS ContractNumber,
        p.IT5UCONAIDN AS EliaContractId,
        p.IT5UAVENSEQ AS AddendumSequence,
        NULLIF(LTRIM(RTRIM(p.IT5UGARCGAR)), '') AS GuaranteeCode,
        NULLIF(LTRIM(RTRIM(p.IT5UPRPCTYPGRPPRI)), '') AS PremiumGroupType,
        NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') AS FundCode,
        p.IT5UPRFPRPIFND AS FundProportionRaw,
        p.IT5UPRFQETIFND AS FundQuantityRaw,
        p.IT5UPRFDTISMAJDB2 AS LastEliaUpdate,
        CAST(NULL AS varchar(6)) AS SecondaryFundCode,
        CAST(NULL AS decimal(18, 6)) AS FundPercentage,
        'TB5UPRF' AS FundSource
    FROM {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    INNER JOIN {fj1}.[TB5UPRF] AS p WITH (NOLOCK)
        ON p.IT5UCONAIDN = u.IT5UCONAIDN
    WHERE u.IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract)
      AND p.IT5UAVENSEQ = (
            SELECT MAX(prfx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
            WHERE prfx.IT5UCONAIDN = u.IT5UCONAIDN)
      AND p.IT5UAVENSEQ >= ISNULL((
            SELECT MAX(ffx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
            WHERE ffx.IT5UCONAIDN = u.IT5UCONAIDN), 0)
      AND NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') IS NOT NULL
      AND (
             (p.IT5UPRFPRPIFND IS NULL AND p.IT5UPRFQETIFND IS NULL)
          OR ISNULL(p.IT5UPRFPRPIFND, 0) > 0
          OR ISNULL(p.IT5UPRFQETIFND, 0) > 0
          )
    ORDER BY EliaContractId, AddendumSequence DESC, GuaranteeCode, PremiumGroupType, FundCode;
ELSE
    SELECT DISTINCT
        LTRIM(RTRIM(u.IT5UCONLREFEXN)) AS ContractNumber,
        p.IT5UCONAIDN AS EliaContractId,
        p.IT5UAVENSEQ AS AddendumSequence,
        NULLIF(LTRIM(RTRIM(p.IT5UGARCGAR)), '') AS GuaranteeCode,
        NULLIF(LTRIM(RTRIM(p.IT5UPRPCTYPGRPPRI)), '') AS PremiumGroupType,
        NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') AS FundCode,
        p.IT5UPRFPRPIFND AS FundProportionRaw,
        p.IT5UPRFQETIFND AS FundQuantityRaw,
        p.IT5UPRFDTISMAJDB2 AS LastEliaUpdate,
        CAST(NULL AS varchar(6)) AS SecondaryFundCode,
        CAST(NULL AS decimal(18, 6)) AS FundPercentage,
        'TB5UPRF' AS FundSource
    FROM {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    INNER JOIN {fj1}.[TB5UPRF] AS p WITH (NOLOCK)
        ON p.IT5UCONAIDN = u.IT5UCONAIDN
    WHERE REPLACE(REPLACE(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '-', ''), ' ', '') = @Compact
      AND p.IT5UAVENSEQ = (
            SELECT MAX(prfx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
            WHERE prfx.IT5UCONAIDN = u.IT5UCONAIDN)
      AND p.IT5UAVENSEQ >= ISNULL((
            SELECT MAX(ffx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
            WHERE ffx.IT5UCONAIDN = u.IT5UCONAIDN), 0)
      AND NULLIF(LTRIM(RTRIM(p.IT5UPRFCFND)), '') IS NOT NULL
      AND (
             (p.IT5UPRFPRPIFND IS NULL AND p.IT5UPRFQETIFND IS NULL)
          OR ISNULL(p.IT5UPRFPRPIFND, 0) > 0
          OR ISNULL(p.IT5UPRFQETIFND, 0) > 0
          )
    ORDER BY EliaContractId, AddendumSequence DESC, GuaranteeCode, PremiumGroupType, FundCode;";

            queries["GET_ELIA_FUND_FEATURE_COUNT_BY_DEMAND"] = $@"
;WITH TargetContext AS
(
    SELECT TOP (1)
        d.IT5HDMDAIDN AS DemandId,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') AS ProcessCode,
        COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(d.IT5HDMDNSEQAVE, 0)) AS TargetAve,
        h.IT5UCONAIDN AS UconId
    FROM {fj1}.[TB5HDMD] AS d WITH (NOLOCK)
    LEFT JOIN {fj1}.[TB5HELT] AS h WITH (NOLOCK)
        ON (
               h.IT5HDMDAIDN = d.IT5HDMDAIDN
            OR (d.IT5HDMDAIDNDMDREF IS NOT NULL AND d.IT5HDMDAIDNDMDREF > 0 AND h.IT5HDMDAIDN = d.IT5HDMDAIDNDMDREF)
            OR (d.IT5HDMDAIDNDMDLIE IS NOT NULL AND d.IT5HDMDAIDNDMDLIE > 0 AND h.IT5HDMDAIDN = d.IT5HDMDAIDNDMDLIE)
           )
    WHERE d.IT5HDMDAIDN = @DemandId
    ORDER BY
        CASE WHEN h.IT5UCONAIDN IS NULL THEN 1 ELSE 0 END,
        CASE WHEN h.IT5HDMDAIDN = d.IT5HDMDAIDN THEN 0 ELSE 1 END,
        h.IT5UCONAIDN DESC
)
SELECT
    ISNULL(counts.ActiveFundFeatureCount, 0) AS ActiveFundFeatureCount,
    ISNULL(counts.HistoricalFundFeatureCount, 0) AS HistoricalFundFeatureCount,
    ISNULL(counts.FormulaFeatureCount, 0) AS FormulaFeatureCount,
    ISNULL(counts.ActiveFundFeatureCount, 0) AS FundFeatureCount
FROM TargetContext AS tc
OUTER APPLY
(
    SELECT
        COALESCE(
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = tc.UconId
                  AND (tc.TargetAve IS NULL OR ffx.IT5UAVENSEQ <= tc.TargetAve)
            ),
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = tc.UconId
            )
        ) AS EffectiveGffAve,
        (
            SELECT MAX(prfx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
            WHERE prfx.IT5UCONAIDN = tc.UconId
        ) AS MaxPrfAve
) AS aveScope
OUTER APPLY
(
    SELECT
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
            WHERE tc.UconId IS NOT NULL
              AND ff.IT5UCONAIDN = tc.UconId
              AND (aveScope.EffectiveGffAve IS NULL OR ff.IT5UAVENSEQ = aveScope.EffectiveGffAve)
              AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
              AND (ff.IT5UGFFDIAC IS NULL
                OR ff.IT5UGFFDIAC <= '1900-01-01'
                OR ff.IT5UGFFDIAC >= '2999-12-31')
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prf WITH (NOLOCK)
            WHERE tc.UconId IS NOT NULL
              AND prf.IT5UCONAIDN = tc.UconId
              AND NULLIF(LTRIM(RTRIM(prf.IT5UPRFCFND)), '') IS NOT NULL
              AND (
                     (prf.IT5UPRFPRPIFND IS NULL AND prf.IT5UPRFQETIFND IS NULL)
                  OR ISNULL(prf.IT5UPRFPRPIFND, 0) > 0
                  OR ISNULL(prf.IT5UPRFQETIFND, 0) > 0
                  )
              AND (
                     CASE
                         WHEN UPPER(ISNULL(tc.ProcessCode, '')) = 'C05'
                             THEN CASE
                                      WHEN tc.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = tc.TargetAve THEN 1
                                      WHEN tc.TargetAve IS NULL
                                           AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve
                                           AND prf.IT5UAVENSEQ >= ISNULL(aveScope.EffectiveGffAve, 0) THEN 1
                                      ELSE 0
                                  END
                         ELSE CASE
                                  WHEN (tc.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = tc.TargetAve)
                                    OR prf.IT5UAVENSEQ = aveScope.MaxPrfAve THEN 1
                                  ELSE 0
                              END
                     END = 1
                  )
        ) AS ActiveFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ffAll WITH (NOLOCK)
            WHERE tc.UconId IS NOT NULL
              AND ffAll.IT5UCONAIDN = tc.UconId
              AND (NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFNDDSI)), '') IS NOT NULL)
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prfAll WITH (NOLOCK)
            WHERE tc.UconId IS NOT NULL
              AND prfAll.IT5UCONAIDN = tc.UconId
              AND NULLIF(LTRIM(RTRIM(prfAll.IT5UPRFCFND)), '') IS NOT NULL
        ) AS HistoricalFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UFML] AS fml WITH (NOLOCK)
            WHERE tc.UconId IS NOT NULL
              AND fml.IT5UCONAIDN = tc.UconId
        ) AS FormulaFeatureCount
) AS counts;";

            queries["GET_ELIA_ALL_FUNDS_BY_UCON"] = $@"
SELECT
    ff.IT5UCONAIDN AS EliaContractId,
    ff.IT5UAVENSEQ AS AddendumSequence,
    NULLIF(LTRIM(RTRIM(ff.IT5UGARCGAR)), '') AS GuaranteeCode,
    ff.IT5UGFFNSEQ AS FundSequence,
    NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') AS FundCode,
    NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') AS SecondaryFundCode,
    ff.IT5UGFFDACF AS FundActivationDate,
    ff.IT5UGFFDIAC AS FundEndDate,
    CAST(NULL AS decimal(18, 6)) AS FundPercentage,
    NULLIF(LTRIM(RTRIM(ff.IT5UGFFBRAC)), '') AS FundIndicator,
    'TB5UGFF' AS FundSource
FROM {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
WHERE ff.IT5UCONAIDN = @EliaId
  AND ff.IT5UAVENSEQ = (
        SELECT MAX(ffx.IT5UAVENSEQ)
        FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
        WHERE ffx.IT5UCONAIDN = @EliaId)
  AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
    OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
  AND (ff.IT5UGFFDIAC IS NULL
    OR ff.IT5UGFFDIAC <= '1900-01-01'
    OR ff.IT5UGFFDIAC >= '2999-12-31')
UNION ALL
SELECT
    prf.IT5UCONAIDN AS EliaContractId,
    prf.IT5UAVENSEQ AS AddendumSequence,
    NULLIF(LTRIM(RTRIM(prf.IT5UGARCGAR)), '') AS GuaranteeCode,
    CAST(NULL AS int) AS FundSequence,
    NULLIF(LTRIM(RTRIM(prf.IT5UPRFCFND)), '') AS FundCode,
    CAST(NULL AS varchar(6)) AS SecondaryFundCode,
    CAST(NULL AS datetime2) AS FundActivationDate,
    CAST(NULL AS datetime2) AS FundEndDate,
    prf.IT5UPRFPRPIFND AS FundPercentage,
    CAST(NULL AS varchar(10)) AS FundIndicator,
    'TB5UPRF' AS FundSource
FROM {fj1}.[TB5UPRF] AS prf WITH (NOLOCK)
WHERE prf.IT5UCONAIDN = @EliaId
  AND prf.IT5UAVENSEQ = (
        SELECT MAX(prfx.IT5UAVENSEQ)
        FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
        WHERE prfx.IT5UCONAIDN = @EliaId)
  AND prf.IT5UAVENSEQ >= ISNULL((
        SELECT MAX(ffx.IT5UAVENSEQ)
        FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
        WHERE ffx.IT5UCONAIDN = @EliaId), 0)
  AND NULLIF(LTRIM(RTRIM(prf.IT5UPRFCFND)), '') IS NOT NULL
  AND (
         (prf.IT5UPRFPRPIFND IS NULL AND prf.IT5UPRFQETIFND IS NULL)
      OR ISNULL(prf.IT5UPRFPRPIFND, 0) > 0
      OR ISNULL(prf.IT5UPRFQETIFND, 0) > 0
      );";
        }

        private static void AddLegacyContextQueries(
            IDictionary<string, string> queries,
            string fj1)
        {
            queries["GET_INTERNAL_ID"] = @"
DECLARE @CompactContract nvarchar(64) =
    REPLACE(REPLACE(LTRIM(RTRIM(@ContractNumber)), '-', ''), ' ', '');
DECLARE @DerivedNoCnt decimal(15, 0) = CASE
    WHEN LEN(@CompactContract) = 12 THEN TRY_CONVERT(decimal(15, 0), SUBSTRING(@CompactContract, 2, 9))
    WHEN LEN(@CompactContract) = 9 THEN TRY_CONVERT(decimal(15, 0), @CompactContract)
    ELSE NULL
END;

IF @DerivedNoCnt IS NOT NULL
    SELECT TOP (1) NO_CNT
    FROM [LV].[SCNTT0] WITH (NOLOCK)
    WHERE NO_CNT = @DerivedNoCnt;
ELSE
    SELECT TOP (1) NO_CNT
    FROM [LV].[SCNTT0] WITH (NOLOCK)
    WHERE REPLACE(REPLACE(LTRIM(RTRIM(NO_CNT_EXTENDED)), '-', ''), ' ', '') = @CompactContract
    ORDER BY NO_CNT;";

            queries["GET_ELIA_ID"] = $@"
DECLARE @RawContract varchar(64) = LTRIM(RTRIM(@ContractNumber));
DECLARE @Compact varchar(64) = REPLACE(REPLACE(REPLACE(@RawContract, '-', ''), ' ', ''), '.', '');
DECLARE @Formatted372 varchar(64) = CASE
    WHEN LEN(@Compact) = 12 THEN SUBSTRING(@Compact, 1, 3) + '-' + SUBSTRING(@Compact, 4, 7) + '-' + SUBSTRING(@Compact, 11, 2)
    ELSE @RawContract
END;

IF EXISTS
(
    SELECT 1
    FROM {fj1}.[TB5UCON] WITH (NOLOCK)
    WHERE IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract)
)
    SELECT TOP (1)
        IT5UCONAIDN,
        NULLIF(LTRIM(RTRIM(IT5UCONLREFEXN)), '') AS ContractNumber
    FROM {fj1}.[TB5UCON] WITH (NOLOCK)
    WHERE IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract)
    ORDER BY IT5UCONAIDN DESC;
ELSE
    SELECT TOP (1)
        IT5UCONAIDN,
        NULLIF(LTRIM(RTRIM(IT5UCONLREFEXN)), '') AS ContractNumber
    FROM {fj1}.[TB5UCON] WITH (NOLOCK)
    WHERE REPLACE(REPLACE(LTRIM(RTRIM(IT5UCONLREFEXN)), '-', ''), ' ', '') LIKE @Compact + '%'
       OR (
              LEN(@Compact) = 9
          AND SUBSTRING(REPLACE(REPLACE(LTRIM(RTRIM(IT5UCONLREFEXN)), '-', ''), ' ', ''), 2, 9) = @Compact
          )
    ORDER BY IT5UCONAIDN DESC;";

            queries["GET_ELIA_DEMAND_IDS"] = $@"
SELECT DISTINCT
    IT5HDMDAIDN
FROM {fj1}.[TB5HELT] WITH (NOLOCK)
WHERE IT5UCONAIDN = @EliaId
ORDER BY IT5HDMDAIDN;";

            queries["GET_CONTRACT_BY_DEMAND"] = $@"
SELECT TOP (1)
    NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') AS IT5UCONLREFEXN
FROM {fj1}.[TB5HELT] AS h WITH (NOLOCK)
INNER JOIN {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    ON u.IT5UCONAIDN = h.IT5UCONAIDN
WHERE h.IT5HDMDAIDN = @DemandId
  AND NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') IS NOT NULL
ORDER BY
    u.IT5UCONAIDN DESC;";

            queries["GET_CONTRACT_BY_RELATED_DEMAND"] = $@"
SELECT TOP (1)
    u.IT5UCONAIDN AS EliaContractId,
    NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') AS ContractNumber
FROM {fj1}.[TB5HDMD] AS d1 WITH (NOLOCK)
INNER JOIN {fj1}.[TB5HDMD] AS d2 WITH (NOLOCK)
    ON (
           (d1.IT5HDMDAIDNDMDREF IS NOT NULL AND d1.IT5HDMDAIDNDMDREF > 0 AND d2.IT5HDMDAIDN = d1.IT5HDMDAIDNDMDREF)
        OR (d1.IT5HDMDAIDNDMDLIE IS NOT NULL AND d1.IT5HDMDAIDNDMDLIE > 0 AND d2.IT5HDMDAIDN = d1.IT5HDMDAIDNDMDLIE)
        OR d2.IT5HDMDAIDNDMDREF = d1.IT5HDMDAIDN
        OR d2.IT5HDMDAIDNDMDLIE = d1.IT5HDMDAIDN
        OR (
               NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), d1.IT5HDMDNREFEXNDOS))), '') IS NOT NULL
           AND NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), d1.IT5HDMDNREFEXNDOS))), '0') IS NOT NULL
           AND d2.IT5HDMDNREFEXNDOS = d1.IT5HDMDNREFEXNDOS
           )
       )
INNER JOIN {fj1}.[TB5HELT] AS h WITH (NOLOCK)
    ON h.IT5HDMDAIDN = d2.IT5HDMDAIDN
INNER JOIN {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    ON u.IT5UCONAIDN = h.IT5UCONAIDN
WHERE d1.IT5HDMDAIDN = @DemandId
  AND NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') IS NOT NULL
ORDER BY u.IT5UCONAIDN DESC;";

            queries["GET_CONTRACT_BY_POLICYHOLDER_UCON"] = $@"
SELECT TOP (1)
    u2.IT5UCONAIDN AS EliaContractId,
    NULLIF(LTRIM(RTRIM(u2.IT5UCONLREFEXN)), '') AS ContractNumber
FROM {fj1}.[TB5UAVE] AS a1 WITH (NOLOCK)
INNER JOIN {fj1}.[TB5UCON] AS u1 WITH (NOLOCK)
    ON u1.IT5UCONAIDN = a1.IT5UCONAIDN
INNER JOIN {fj1}.[TB5UAVE] AS a2 WITH (NOLOCK)
    ON a2.IT5UPNRAIDN = a1.IT5UPNRAIDN
INNER JOIN {fj1}.[TB5UCON] AS u2 WITH (NOLOCK)
    ON u2.IT5UCONAIDN = a2.IT5UCONAIDN
WHERE a1.IT5UCONAIDN = @EliaId
  AND a1.IT5UPNRAIDN IS NOT NULL
  AND a1.IT5UPNRAIDN > 0
  AND NULLIF(LTRIM(RTRIM(u2.IT5UCONLREFEXN)), '') IS NOT NULL
  AND (u1.IT5UCONDDEB IS NULL OR u2.IT5UCONDDEB = u1.IT5UCONDDEB)
ORDER BY u2.IT5UCONAIDN DESC;";

            queries["GET_FULL_CONTEXT_BY_DEMAND"] = $@"
;WITH RawDemand AS
(
    SELECT TOP (1)
        d.IT5HDMDAIDN AS DemandId,
        d.IT5HDMDDCRE AS DemandCreationDate,
        d.IT5HDMDAIDNDMDREF AS ReferenceDemandId,
        d.IT5HDMDAIDNDMDLIE AS LinkedDemandId,
        d.IT5HDMDNSEQAVE AS AddendumSequence,
        d.IT5HDMDNREFEXNDOS AS ExternalDossierRef,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') AS ProductCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') AS ProcessCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCCDI)), '') AS ChannelCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCAPL)), '') AS ApplicationChannelCode,
        NULLIF(LTRIM(RTRIM(d.IT5HDMDCSTA)), '') AS DemandStatus,
        d.IT5HDMDDTISMAJDB2 AS LastEliaUpdate
    FROM {fj1}.[TB5HDMD] AS d WITH (NOLOCK)
    WHERE d.IT5HDMDAIDN = @DemandId
    ORDER BY
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
        d.IT5HDMDDTISMAJDB2 DESC
),
DemandData AS
(
    SELECT
        rd.DemandId,
        rd.DemandCreationDate,
        rd.ReferenceDemandId,
        rd.LinkedDemandId,
        rd.AddendumSequence,
        COALESCE(rd.ProductCode, rel.ProductCode) AS ProductCode,
        COALESCE(rd.ProcessCode, rel.ProcessCode) AS ProcessCode,
        COALESCE(rd.ChannelCode, rel.ChannelCode) AS ChannelCode,
        COALESCE(rd.ApplicationChannelCode, rel.ApplicationChannelCode) AS ApplicationChannelCode,
        rd.DemandStatus,
        rd.LastEliaUpdate
    FROM RawDemand AS rd
    OUTER APPLY
    (
        SELECT TOP (1)
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') AS ProductCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPCS)), '') AS ProcessCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') AS ChannelCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCAPL)), '') AS ApplicationChannelCode
        FROM {fj1}.[TB5HDMD] AS d2 WITH (NOLOCK)
        WHERE d2.IT5HDMDAIDN <> rd.DemandId
          AND (
                 (rd.ReferenceDemandId IS NOT NULL AND rd.ReferenceDemandId > 0 AND d2.IT5HDMDAIDN = rd.ReferenceDemandId)
              OR (rd.LinkedDemandId IS NOT NULL AND rd.LinkedDemandId > 0 AND d2.IT5HDMDAIDN = rd.LinkedDemandId)
              OR d2.IT5HDMDAIDNDMDREF = rd.DemandId
              OR d2.IT5HDMDAIDNDMDLIE = rd.DemandId
              OR (
                     NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), rd.ExternalDossierRef))), '') IS NOT NULL
                 AND NULLIF(LTRIM(RTRIM(CONVERT(varchar(50), rd.ExternalDossierRef))), '0') IS NOT NULL
                 AND d2.IT5HDMDNREFEXNDOS = rd.ExternalDossierRef
                 )
              )
        ORDER BY
            CASE WHEN rd.ReferenceDemandId IS NOT NULL AND d2.IT5HDMDAIDN = rd.ReferenceDemandId THEN 0 ELSE 1 END,
            CASE WHEN rd.LinkedDemandId IS NOT NULL AND d2.IT5HDMDAIDN = rd.LinkedDemandId THEN 0 ELSE 1 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
            d2.IT5HDMDDTISMAJDB2 DESC
    ) AS rel
),
ContractData AS
(
    SELECT TOP (1)
        demand.DemandId,
        demand.DemandCreationDate,
        h.IT5UCONAIDN AS UconId,
        COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(demand.AddendumSequence, 0)) AS TargetAve,
        NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') AS ContractNumber,
        u.IT5UCONDDEB AS ContractStartDate,
        COALESCE(demand.ProductCode, uconDemand.ProductCode) AS ProductCode,
        COALESCE(demand.ProcessCode, uconDemand.ProcessCode) AS ProcessCode,
        COALESCE(demand.ChannelCode, uconDemand.ChannelCode) AS ChannelCode,
        COALESCE(demand.ApplicationChannelCode, uconDemand.ApplicationChannelCode) AS ApplicationChannelCode,
        demand.DemandStatus,
        demand.LastEliaUpdate
    FROM DemandData AS demand
    LEFT JOIN {fj1}.[TB5HELT] AS h WITH (NOLOCK)
        ON (
               h.IT5HDMDAIDN = demand.DemandId
            OR (demand.ReferenceDemandId IS NOT NULL AND demand.ReferenceDemandId > 0 AND h.IT5HDMDAIDN = demand.ReferenceDemandId)
            OR (demand.LinkedDemandId IS NOT NULL AND demand.LinkedDemandId > 0 AND h.IT5HDMDAIDN = demand.LinkedDemandId)
           )
    LEFT JOIN {fj1}.[TB5UCON] AS u WITH (NOLOCK)
        ON u.IT5UCONAIDN = h.IT5UCONAIDN
    OUTER APPLY
    (
        SELECT TOP (1)
            NULLIF(LTRIM(RTRIM(du.IT5HDMDCPRD)), '') AS ProductCode,
            NULLIF(LTRIM(RTRIM(du.IT5HDMDCPCS)), '') AS ProcessCode,
            NULLIF(LTRIM(RTRIM(du.IT5HDMDCCDI)), '') AS ChannelCode,
            NULLIF(LTRIM(RTRIM(du.IT5HDMDCAPL)), '') AS ApplicationChannelCode
        FROM {fj1}.[TB5HELT] AS hu WITH (NOLOCK)
        INNER JOIN {fj1}.[TB5HDMD] AS du WITH (NOLOCK)
            ON du.IT5HDMDAIDN = hu.IT5HDMDAIDN
        WHERE h.IT5UCONAIDN IS NOT NULL
          AND hu.IT5UCONAIDN = h.IT5UCONAIDN
          AND hu.IT5HDMDAIDN <> demand.DemandId
        ORDER BY
            CASE WHEN NULLIF(LTRIM(RTRIM(du.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(du.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
            du.IT5HDMDDTISMAJDB2 DESC,
            hu.IT5HDMDAIDN DESC
    ) AS uconDemand
    ORDER BY
        CASE WHEN h.IT5UCONAIDN IS NULL THEN 1 ELSE 0 END,
        CASE WHEN NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '') IS NULL THEN 1 ELSE 0 END,
        CASE WHEN h.IT5HDMDAIDN = demand.DemandId THEN 0 ELSE 1 END,
        h.IT5UCONAIDN DESC
)
SELECT TOP (1)
    contractData.DemandId,
    contractData.DemandCreationDate,
    contractData.UconId,
    contractData.ContractNumber,
    contractData.ContractStartDate,
    contractData.ProductCode,
    contractData.ProcessCode,
    contractData.ChannelCode,
    contractData.ApplicationChannelCode,
    contractData.DemandStatus,
    lisa.InternalId,
    lisa.LisaContractNumber,
    premium.PremiumSequence,
    premium.GrossPremium,
    premium.NetPremium,
    premium.FirstPaymentDate,
    premium.PaymentDate,
    payment.PaymentMethodCode,
    payment.PremiumGroupType,
    ISNULL(fundInfo.ActiveFundFeatureCount, 0) AS ActiveFundFeatureCount,
    ISNULL(fundInfo.HistoricalFundFeatureCount, 0) AS HistoricalFundFeatureCount,
    ISNULL(fundInfo.FormulaFeatureCount, 0) AS FormulaFeatureCount,
    ISNULL(fundInfo.ActiveFundFeatureCount, 0) AS FundFeatureCount,
    CASE
        WHEN contractData.DemandId IS NULL THEN 'DEMAND NOT FOUND'
        WHEN contractData.UconId IS NULL THEN 'DEMAND FOUND - ELIA CONTRACT NOT LINKED'
        WHEN contractData.ContractNumber IS NULL THEN 'ELIA FOUND - CONTRACT NUMBER NOT AVAILABLE'
        WHEN contractData.ProductCode IS NULL THEN 'ELIA FOUND - PRODUCT NOT FOUND'
        WHEN contractData.ProcessCode IS NULL THEN 'ELIA FOUND - PROCESS NOT FOUND'
        WHEN contractData.ChannelCode IS NULL THEN 'ELIA FOUND - CHANNEL NOT FOUND'
        WHEN lisa.InternalId IS NULL THEN 'ELIA FOUND - LISA NOT FOUND'
        WHEN premium.GrossPremium IS NULL AND UPPER(ISNULL(contractData.ProcessCode, '')) <> 'C05' THEN 'CONTRACT FOUND - PREMIUM NOT FOUND'
        ELSE 'OK'
    END AS DiagnosticStatus
FROM ContractData AS contractData
OUTER APPLY
(
    SELECT CASE
        WHEN LEN(REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', '')) = 12
            THEN TRY_CONVERT(decimal(15, 0), SUBSTRING(REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', ''), 2, 9))
        WHEN LEN(REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', '')) = 9
            THEN TRY_CONVERT(decimal(15, 0), REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', ''))
        ELSE NULL
    END AS DerivedNoCnt
) AS derivedLisa
OUTER APPLY
(
    SELECT TOP (1)
        s.NO_CNT AS InternalId,
        LTRIM(RTRIM(s.NO_CNT_EXTENDED)) AS LisaContractNumber
    FROM [LV].[SCNTT0] AS s WITH (NOLOCK)
    WHERE s.NO_CNT = derivedLisa.DerivedNoCnt
) AS lisaDirect
OUTER APPLY
(
    SELECT TOP (1)
        s.NO_CNT AS InternalId,
        LTRIM(RTRIM(s.NO_CNT_EXTENDED)) AS LisaContractNumber
    FROM [LV].[SCNTT0] AS s WITH (NOLOCK)
    WHERE derivedLisa.DerivedNoCnt IS NULL
      AND contractData.ContractNumber IS NOT NULL
      AND REPLACE(LTRIM(RTRIM(s.NO_CNT_EXTENDED)), '-', '') =
          REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', '')
    ORDER BY s.NO_CNT
) AS lisaExtended
OUTER APPLY
(
    SELECT
        COALESCE(lisaDirect.InternalId, lisaExtended.InternalId) AS InternalId,
        COALESCE(lisaDirect.LisaContractNumber, lisaExtended.LisaContractNumber) AS LisaContractNumber
) AS lisa
OUTER APPLY
(
    SELECT TOP (1)
        p.IT5UAVENSEQ AS PremiumSequence,
        p.IT5UPRPUBRU AS GrossPremium,
        p.IT5UPRPUNET AS NetPremium,
        p.IT5UPRPDPMRPAI AS FirstPaymentDate,
        p.IT5UPRPDVRS AS PaymentDate
    FROM {fj1}.[TB5UPRP] AS p WITH (NOLOCK)
    WHERE p.IT5UCONAIDN = contractData.UconId
    ORDER BY
        CASE WHEN p.IT5UPRPUBRU IS NOT NULL AND p.IT5UPRPUBRU > 0 THEN 0 ELSE 1 END,
        p.IT5UAVENSEQ DESC,
        CASE WHEN p.IT5UPRPUNET IS NOT NULL THEN 0 ELSE 1 END,
        p.IT5UPRPUBRU DESC,
        p.IT5UPRPUNET DESC
) AS premium
OUTER APPLY
(
    SELECT TOP (1)
        NULLIF(LTRIM(RTRIM(pm.IT5UPMPCMDEPAI)), '') AS PaymentMethodCode,
        NULLIF(LTRIM(RTRIM(pm.IT5UPMPCCTYPGRPPRI)), '') AS PremiumGroupType
    FROM {fj1}.[TB5UPMP] AS pm WITH (NOLOCK)
    WHERE pm.IT5UCONAIDN = contractData.UconId
    ORDER BY pm.IT5UAVENSEQ DESC, pm.IT5UGARCGAR
) AS payment
OUTER APPLY
(
    SELECT
        COALESCE(
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = contractData.UconId
                  AND (contractData.TargetAve IS NULL OR ffx.IT5UAVENSEQ <= contractData.TargetAve)
            ),
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = contractData.UconId
            )
        ) AS EffectiveGffAve,
        (
            SELECT MAX(prfx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
            WHERE prfx.IT5UCONAIDN = contractData.UconId
        ) AS MaxPrfAve
) AS aveScope
OUTER APPLY
(
    SELECT
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
            WHERE ff.IT5UCONAIDN = contractData.UconId
              AND (aveScope.EffectiveGffAve IS NULL OR ff.IT5UAVENSEQ = aveScope.EffectiveGffAve)
              AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
              AND (ff.IT5UGFFDIAC IS NULL
                OR ff.IT5UGFFDIAC <= '1900-01-01'
                OR ff.IT5UGFFDIAC >= '2999-12-31')
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prf WITH (NOLOCK)
            WHERE prf.IT5UCONAIDN = contractData.UconId
              AND NULLIF(LTRIM(RTRIM(prf.IT5UPRFCFND)), '') IS NOT NULL
              AND (
                     (prf.IT5UPRFPRPIFND IS NULL AND prf.IT5UPRFQETIFND IS NULL)
                  OR ISNULL(prf.IT5UPRFPRPIFND, 0) > 0
                  OR ISNULL(prf.IT5UPRFQETIFND, 0) > 0
                  )
              AND (
                     CASE
                         WHEN UPPER(ISNULL(contractData.ProcessCode, '')) = 'C05'
                             THEN CASE
                                      WHEN contractData.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = contractData.TargetAve THEN 1
                                      WHEN contractData.TargetAve IS NULL
                                           AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve
                                           AND prf.IT5UAVENSEQ >= ISNULL(aveScope.EffectiveGffAve, 0) THEN 1
                                      ELSE 0
                                  END
                         ELSE CASE
                                  WHEN (premium.PremiumSequence IS NOT NULL AND prf.IT5UAVENSEQ = premium.PremiumSequence)
                                    OR (contractData.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = contractData.TargetAve)
                                    OR (premium.PremiumSequence IS NULL AND contractData.TargetAve IS NULL AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve) THEN 1
                                  ELSE 0
                              END
                     END = 1
                  )
        ) AS ActiveFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ffAll WITH (NOLOCK)
            WHERE ffAll.IT5UCONAIDN = contractData.UconId
              AND (NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFNDDSI)), '') IS NOT NULL)
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prfAll WITH (NOLOCK)
            WHERE prfAll.IT5UCONAIDN = contractData.UconId
              AND NULLIF(LTRIM(RTRIM(prfAll.IT5UPRFCFND)), '') IS NOT NULL
        ) AS HistoricalFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UFML] AS fml WITH (NOLOCK)
            WHERE fml.IT5UCONAIDN = contractData.UconId
        ) AS FormulaFeatureCount
) AS fundInfo;";

            queries["GET_FULL_CONTEXT_BY_CONTRACT"] = $@"
DECLARE @RawContract varchar(64) = LTRIM(RTRIM(@ContractNumber));
DECLARE @Compact varchar(64) = REPLACE(REPLACE(REPLACE(@RawContract, '-', ''), ' ', ''), '.', '');
DECLARE @Formatted372 varchar(64) = CASE
    WHEN LEN(@Compact) = 12 THEN SUBSTRING(@Compact, 1, 3) + '-' + SUBSTRING(@Compact, 4, 7) + '-' + SUBSTRING(@Compact, 11, 2)
    ELSE @RawContract
END;

DECLARE @MatchedUcon TABLE
(
    UconId decimal(18, 0) NOT NULL,
    ContractNumber varchar(64) NULL,
    ContractStartDate datetime2 NULL
);

INSERT INTO @MatchedUcon (UconId, ContractNumber, ContractStartDate)
SELECT TOP (1)
    u.IT5UCONAIDN,
    NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), ''),
    u.IT5UCONDDEB
FROM {fj1}.[TB5UCON] AS u WITH (NOLOCK)
WHERE u.IT5UCONLREFEXN IN (@Formatted372, @Compact, @RawContract)
ORDER BY u.IT5UCONAIDN DESC;

IF NOT EXISTS (SELECT 1 FROM @MatchedUcon)
BEGIN
    INSERT INTO @MatchedUcon (UconId, ContractNumber, ContractStartDate)
    SELECT TOP (1)
        u.IT5UCONAIDN,
        NULLIF(LTRIM(RTRIM(u.IT5UCONLREFEXN)), ''),
        u.IT5UCONDDEB
    FROM {fj1}.[TB5UCON] AS u WITH (NOLOCK)
    WHERE REPLACE(REPLACE(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '-', ''), ' ', '') LIKE @Compact + '%'
       OR (
              LEN(@Compact) = 9
          AND SUBSTRING(REPLACE(REPLACE(LTRIM(RTRIM(u.IT5UCONLREFEXN)), '-', ''), ' ', ''), 2, 9) = @Compact
          )
    ORDER BY u.IT5UCONAIDN DESC;
END;

;WITH ContractData AS
(
    SELECT TOP (1)
        primaryDemand.DemandId,
        primaryDemand.DemandCreationDate,
        u.UconId,
        primaryDemand.TargetAve,
        u.ContractNumber,
        u.ContractStartDate,
        COALESCE(primaryDemand.ProductCode, fallbackDemand.ProductCode) AS ProductCode,
        COALESCE(primaryDemand.ProcessCode, fallbackDemand.ProcessCode) AS ProcessCode,
        COALESCE(primaryDemand.ChannelCode, fallbackDemand.ChannelCode) AS ChannelCode,
        COALESCE(primaryDemand.ApplicationChannelCode, fallbackDemand.ApplicationChannelCode) AS ApplicationChannelCode,
        primaryDemand.DemandStatus
    FROM @MatchedUcon AS u
    OUTER APPLY
    (
        SELECT TOP (1)
            h.IT5HDMDAIDN AS DemandId,
            d.IT5HDMDDCRE AS DemandCreationDate,
            COALESCE(NULLIF(h.IT5HELTNSEQAVENOU, 0), NULLIF(d.IT5HDMDNSEQAVE, 0)) AS TargetAve,
            NULLIF(LTRIM(RTRIM(d.IT5HDMDCPRD)), '') AS ProductCode,
            NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') AS ProcessCode,
            NULLIF(LTRIM(RTRIM(d.IT5HDMDCCDI)), '') AS ChannelCode,
            NULLIF(LTRIM(RTRIM(d.IT5HDMDCAPL)), '') AS ApplicationChannelCode,
            NULLIF(LTRIM(RTRIM(d.IT5HDMDCSTA)), '') AS DemandStatus,
            d.IT5HDMDDTISMAJDB2 AS LastEliaUpdate
        FROM {fj1}.[TB5HELT] AS h WITH (NOLOCK)
        LEFT JOIN {fj1}.[TB5HDMD] AS d WITH (NOLOCK)
            ON d.IT5HDMDAIDN = h.IT5HDMDAIDN
        WHERE h.IT5UCONAIDN = u.UconId
        ORDER BY
            CASE
                WHEN UPPER(LTRIM(RTRIM(ISNULL(d.IT5HDMDCPCS, '')))) IN ('C01', 'C02', 'C03', 'C05') THEN 0
                WHEN NULLIF(LTRIM(RTRIM(d.IT5HDMDCPCS)), '') IS NOT NULL THEN 1
                ELSE 2
            END,
            d.IT5HDMDDTISMAJDB2 DESC,
            h.IT5HDMDAIDN DESC
    ) AS primaryDemand
    OUTER APPLY
    (
        SELECT TOP (1)
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') AS ProductCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPCS)), '') AS ProcessCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') AS ChannelCode,
            NULLIF(LTRIM(RTRIM(d2.IT5HDMDCAPL)), '') AS ApplicationChannelCode
        FROM {fj1}.[TB5HELT] AS h2 WITH (NOLOCK)
        INNER JOIN {fj1}.[TB5HDMD] AS d2 WITH (NOLOCK)
            ON d2.IT5HDMDAIDN = h2.IT5HDMDAIDN
        WHERE h2.IT5UCONAIDN = u.UconId
        ORDER BY
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCCDI)), '') IS NULL THEN 1 ELSE 0 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPRD)), '') IS NULL THEN 1 ELSE 0 END,
            CASE WHEN NULLIF(LTRIM(RTRIM(d2.IT5HDMDCPCS)), '') IS NULL THEN 1 ELSE 0 END,
            d2.IT5HDMDDTISMAJDB2 DESC,
            h2.IT5HDMDAIDN DESC
    ) AS fallbackDemand
)
SELECT TOP (1)
    contractData.DemandId,
    contractData.DemandCreationDate,
    contractData.UconId,
    contractData.ContractNumber,
    contractData.ContractStartDate,
    contractData.ProductCode,
    contractData.ProcessCode,
    contractData.ChannelCode,
    contractData.ApplicationChannelCode,
    contractData.DemandStatus,
    lisa.InternalId,
    lisa.LisaContractNumber,
    premium.PremiumSequence,
    premium.GrossPremium,
    premium.NetPremium,
    premium.FirstPaymentDate,
    premium.PaymentDate,
    payment.PaymentMethodCode,
    payment.PremiumGroupType,
    ISNULL(fundInfo.ActiveFundFeatureCount, 0) AS ActiveFundFeatureCount,
    ISNULL(fundInfo.HistoricalFundFeatureCount, 0) AS HistoricalFundFeatureCount,
    ISNULL(fundInfo.FormulaFeatureCount, 0) AS FormulaFeatureCount,
    ISNULL(fundInfo.ActiveFundFeatureCount, 0) AS FundFeatureCount,
    CASE
        WHEN contractData.ContractNumber IS NULL THEN 'CONTRACT NOT FOUND'
        WHEN contractData.ProductCode IS NULL THEN 'ELIA FOUND - PRODUCT NOT FOUND'
        WHEN contractData.ProcessCode IS NULL THEN 'ELIA FOUND - PROCESS NOT FOUND'
        WHEN contractData.ChannelCode IS NULL THEN 'ELIA FOUND - CHANNEL NOT FOUND'
        WHEN lisa.InternalId IS NULL THEN 'ELIA FOUND - LISA NOT FOUND'
        WHEN premium.GrossPremium IS NULL AND UPPER(ISNULL(contractData.ProcessCode, '')) <> 'C05' THEN 'CONTRACT FOUND - PREMIUM NOT FOUND'
        ELSE 'OK'
    END AS DiagnosticStatus
FROM ContractData AS contractData
OUTER APPLY
(
    SELECT CASE
        WHEN LEN(REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', '')) = 12
            THEN TRY_CONVERT(decimal(15, 0), SUBSTRING(REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', ''), 2, 9))
        WHEN LEN(REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', '')) = 9
            THEN TRY_CONVERT(decimal(15, 0), REPLACE(REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', ''), ' ', ''))
        ELSE NULL
    END AS DerivedNoCnt
) AS derivedLisa
OUTER APPLY
(
    SELECT TOP (1)
        s.NO_CNT AS InternalId,
        LTRIM(RTRIM(s.NO_CNT_EXTENDED)) AS LisaContractNumber
    FROM [LV].[SCNTT0] AS s WITH (NOLOCK)
    WHERE s.NO_CNT = derivedLisa.DerivedNoCnt
) AS lisaDirect
OUTER APPLY
(
    SELECT TOP (1)
        s.NO_CNT AS InternalId,
        LTRIM(RTRIM(s.NO_CNT_EXTENDED)) AS LisaContractNumber
    FROM [LV].[SCNTT0] AS s WITH (NOLOCK)
    WHERE derivedLisa.DerivedNoCnt IS NULL
      AND contractData.ContractNumber IS NOT NULL
      AND REPLACE(LTRIM(RTRIM(s.NO_CNT_EXTENDED)), '-', '') =
          REPLACE(LTRIM(RTRIM(contractData.ContractNumber)), '-', '')
    ORDER BY s.NO_CNT
) AS lisaExtended
OUTER APPLY
(
    SELECT
        COALESCE(lisaDirect.InternalId, lisaExtended.InternalId) AS InternalId,
        COALESCE(lisaDirect.LisaContractNumber, lisaExtended.LisaContractNumber) AS LisaContractNumber
) AS lisa
OUTER APPLY
(
    SELECT TOP (1)
        p.IT5UAVENSEQ AS PremiumSequence,
        p.IT5UPRPUBRU AS GrossPremium,
        p.IT5UPRPUNET AS NetPremium,
        p.IT5UPRPDPMRPAI AS FirstPaymentDate,
        p.IT5UPRPDVRS AS PaymentDate
    FROM {fj1}.[TB5UPRP] AS p WITH (NOLOCK)
    WHERE p.IT5UCONAIDN = contractData.UconId
    ORDER BY
        CASE WHEN p.IT5UPRPUBRU IS NOT NULL AND p.IT5UPRPUBRU > 0 THEN 0 ELSE 1 END,
        p.IT5UAVENSEQ DESC,
        CASE WHEN p.IT5UPRPUNET IS NOT NULL THEN 0 ELSE 1 END,
        p.IT5UPRPUBRU DESC,
        p.IT5UPRPUNET DESC
) AS premium
OUTER APPLY
(
    SELECT TOP (1)
        NULLIF(LTRIM(RTRIM(pm.IT5UPMPCMDEPAI)), '') AS PaymentMethodCode,
        NULLIF(LTRIM(RTRIM(pm.IT5UPMPCCTYPGRPPRI)), '') AS PremiumGroupType
    FROM {fj1}.[TB5UPMP] AS pm WITH (NOLOCK)
    WHERE pm.IT5UCONAIDN = contractData.UconId
    ORDER BY pm.IT5UAVENSEQ DESC, pm.IT5UGARCGAR
) AS payment
OUTER APPLY
(
    SELECT
        COALESCE(
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = contractData.UconId
                  AND (contractData.TargetAve IS NULL OR ffx.IT5UAVENSEQ <= contractData.TargetAve)
            ),
            (
                SELECT MAX(ffx.IT5UAVENSEQ)
                FROM {fj1}.[TB5UGFF] AS ffx WITH (NOLOCK)
                WHERE ffx.IT5UCONAIDN = contractData.UconId
            )
        ) AS EffectiveGffAve,
        (
            SELECT MAX(prfx.IT5UAVENSEQ)
            FROM {fj1}.[TB5UPRF] AS prfx WITH (NOLOCK)
            WHERE prfx.IT5UCONAIDN = contractData.UconId
        ) AS MaxPrfAve
) AS aveScope
OUTER APPLY
(
    SELECT
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ff WITH (NOLOCK)
            WHERE ff.IT5UCONAIDN = contractData.UconId
              AND (aveScope.EffectiveGffAve IS NULL OR ff.IT5UAVENSEQ = aveScope.EffectiveGffAve)
              AND (NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ff.IT5UGFFCFNDDSI)), '') IS NOT NULL)
              AND (ff.IT5UGFFDIAC IS NULL
                OR ff.IT5UGFFDIAC <= '1900-01-01'
                OR ff.IT5UGFFDIAC >= '2999-12-31')
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prf WITH (NOLOCK)
            WHERE prf.IT5UCONAIDN = contractData.UconId
              AND NULLIF(LTRIM(RTRIM(prf.IT5UPRFCFND)), '') IS NOT NULL
              AND (
                     (prf.IT5UPRFPRPIFND IS NULL AND prf.IT5UPRFQETIFND IS NULL)
                  OR ISNULL(prf.IT5UPRFPRPIFND, 0) > 0
                  OR ISNULL(prf.IT5UPRFQETIFND, 0) > 0
                  )
              AND (
                     CASE
                         WHEN UPPER(ISNULL(contractData.ProcessCode, '')) = 'C05'
                             THEN CASE
                                      WHEN contractData.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = contractData.TargetAve THEN 1
                                      WHEN contractData.TargetAve IS NULL
                                           AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve
                                           AND prf.IT5UAVENSEQ >= ISNULL(aveScope.EffectiveGffAve, 0) THEN 1
                                      ELSE 0
                                  END
                         ELSE CASE
                                  WHEN (premium.PremiumSequence IS NOT NULL AND prf.IT5UAVENSEQ = premium.PremiumSequence)
                                    OR (contractData.TargetAve IS NOT NULL AND prf.IT5UAVENSEQ = contractData.TargetAve)
                                    OR (premium.PremiumSequence IS NULL AND contractData.TargetAve IS NULL AND prf.IT5UAVENSEQ = aveScope.MaxPrfAve) THEN 1
                                  ELSE 0
                              END
                     END = 1
                  )
        ) AS ActiveFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UGFF] AS ffAll WITH (NOLOCK)
            WHERE ffAll.IT5UCONAIDN = contractData.UconId
              AND (NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFND)), '') IS NOT NULL
                OR NULLIF(LTRIM(RTRIM(ffAll.IT5UGFFCFNDDSI)), '') IS NOT NULL)
        ) +
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UPRF] AS prfAll WITH (NOLOCK)
            WHERE prfAll.IT5UCONAIDN = contractData.UconId
              AND NULLIF(LTRIM(RTRIM(prfAll.IT5UPRFCFND)), '') IS NOT NULL
        ) AS HistoricalFundFeatureCount,
        (
            SELECT COUNT_BIG(*)
            FROM {fj1}.[TB5UFML] AS fml WITH (NOLOCK)
            WHERE fml.IT5UCONAIDN = contractData.UconId
        ) AS FormulaFeatureCount
) AS fundInfo;";
        }

        private static void AddBranch23MovementQueries(IDictionary<string, string> queries)
        {
            queries["BR23_LAST_FUND_MOVEMENT"] = @"
SELECT
    ISNULL(MAX(movement.NO_ORD_MVT_FONDS), 0) AS LastMovementNumber
FROM [LV].[FMVGT0] AS movement WITH (NOLOCK)
WHERE movement.C_STE = @Company
  AND movement.NO_CNT = @Contract;";

            queries["BR23_NEW_FUND_MOVEMENT_FUNDS"] = @"
SELECT
    movement.NO_ORD_MVT_FONDS,
    movement.TY_MVT_FONDS,
    movement.C_ETAT_MVT_FONDS,
    NULLIF(LTRIM(RTRIM(movement.NM_JOB_DMOD)), '') AS LastJob,
    NULLIF(LTRIM(RTRIM(detail.C_FONDS)), '') AS FundCode
FROM [LV].[FMVGT0] AS movement WITH (NOLOCK)
INNER JOIN [LV].[FMVDT0] AS detail WITH (NOLOCK)
    ON detail.C_STE = movement.C_STE
   AND detail.NO_CNT = movement.NO_CNT
   AND detail.NO_ORD_MVT_FONDS = movement.NO_ORD_MVT_FONDS
WHERE movement.C_STE = @Company
  AND movement.NO_CNT = @Contract
  AND movement.NO_ORD_MVT_FONDS > @LastMovementBefore
  AND NULLIF(LTRIM(RTRIM(detail.C_FONDS)), '') IS NOT NULL
ORDER BY movement.NO_ORD_MVT_FONDS, detail.C_FONDS;";
        }
    }
}
