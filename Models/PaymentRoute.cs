using System;
using System.Collections.Generic;

namespace AutoActivator.Models
{
    /// <summary>
    /// Source unique de vérité pour le routage de paiement LISA/ELIA (BUCP / CMDPMT).
    /// Centralise la matrice métier strictement par ChannelCode ELIA (IT5HDMDCCDI) :
    /// - BANK (01, 02, 04, 05, 13, 18, 22, 23, 24) -> BUCP = 00382, CMDPMT = 8
    /// - BROKER_NEW_GEN (03, 06..12, 14..17, 19..21) -> BUCP = 80819, CMDPMT = H
    /// Note : Les codes processus (C01, C02, C03, C05) ne sont JAMAIS assimilés à un canal
    /// afin d'interdire tout faux routage Broker d'un contrat Banque.
    /// </summary>
    public sealed record PaymentRoute(
        string ChannelCode,
        PreActivationBusinessChannel BusinessChannel,
        string BusinessChannelName,
        string Bucp,
        string Cmdpmt,
        string RuleDescription)
    {
        private static readonly HashSet<string> BankCodes = new(StringComparer.OrdinalIgnoreCase)
        {
            "01", "02", "04", "05", "13", "18", "22", "23", "24",
            "BANK", "BANQUE", "BNK", "00382", "382", "00182", "182"
        };

        private static readonly HashSet<string> BrokerCodes = new(StringComparer.OrdinalIgnoreCase)
        {
            "03", "06", "07", "08", "09", "10", "11", "12",
            "14", "15", "16", "17", "19", "20", "21",
            "BROKER", "COURTIER", "BRK", "BROKER_NEW_GEN", "80819", "49797"
        };

        public static readonly PaymentRoute Bank = new(
            ChannelCode: "BANK",
            BusinessChannel: PreActivationBusinessChannel.Bank,
            BusinessChannelName: "BANK",
            Bucp: "00382",
            Cmdpmt: "8",
            RuleDescription: "BANK -> BUCP=00382, CMDPMT=8");

        public static readonly PaymentRoute BrokerNewGen = new(
            ChannelCode: "BROKER_NEW_GEN",
            BusinessChannel: PreActivationBusinessChannel.BrokerNewGeneration,
            BusinessChannelName: "BROKER_NEW_GEN",
            Bucp: "80819",
            Cmdpmt: "H",
            RuleDescription: "BROKER_NEW_GEN -> BUCP=80819, CMDPMT=H");

        public static bool TryFromChannel(string? channelCode, out PaymentRoute? route)
        {
            string normalized = (channelCode ?? string.Empty).Trim().ToUpperInvariant();
            if (normalized.Length == 1 && char.IsDigit(normalized[0]))
            {
                normalized = "0" + normalized;
            }

            if (BankCodes.Contains(normalized))
            {
                route = Bank with { ChannelCode = normalized };
                return true;
            }

            if (BrokerCodes.Contains(normalized))
            {
                route = BrokerNewGen with { ChannelCode = normalized };
                return true;
            }

            route = null;
            return false;
        }

        public static bool TryFromBucpAndCmd(string? bucp, string? cmdpmt, out PaymentRoute? route)
        {
            string normalizedBucp = (bucp ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(normalizedBucp))
            {
                normalizedBucp = normalizedBucp.PadLeft(5, '0');
            }

            string normalizedCmd = (cmdpmt ?? string.Empty).Trim().ToUpperInvariant();

            if ((normalizedBucp == Bank.Bucp || normalizedBucp == "00182") &&
                normalizedCmd == Bank.Cmdpmt)
            {
                route = Bank with { Bucp = normalizedBucp, Cmdpmt = normalizedCmd };
                return true;
            }

            if ((normalizedBucp == BrokerNewGen.Bucp && normalizedCmd == BrokerNewGen.Cmdpmt) ||
                (normalizedBucp == "49797" && (normalizedCmd == "X" || normalizedCmd == "H")))
            {
                route = BrokerNewGen with { Bucp = normalizedBucp, Cmdpmt = normalizedCmd };
                return true;
            }

            route = null;
            return false;
        }
    }
}
