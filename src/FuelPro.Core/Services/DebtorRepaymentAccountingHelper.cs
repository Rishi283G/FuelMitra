using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using FuelPro.Core.Models;

namespace FuelPro.Core.Services;

/// <summary>
/// Shared accounting classification helpers for DSM-collected debtor repayments.
/// Distinguishes DSM-collected drawer/digital repayments (tagged with [Entry:...] or [Sub:...])
/// from office/direct repayments so payment-method amounts are preserved without double-counting.
/// </summary>
public static class DebtorRepaymentAccountingHelper
{
    private static readonly Regex DsmOwnershipTagRegex = new(
        @"\[(?:Entry|Sub):[^\]]+\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Returns true if the repayment carries DSM Entry or PWA Submission ownership lineage in ChequeNo.
    /// </summary>
    public static bool HasDsmOwnershipLineage(string? chequeNo)
    {
        return !string.IsNullOrWhiteSpace(chequeNo) && DsmOwnershipTagRegex.IsMatch(chequeNo);
    }

    public static bool IsDsmCollectedRepayment(CreditorRepayment? repayment)
    {
        return repayment != null && repayment.Amount > 0 && HasDsmOwnershipLineage(repayment.ChequeNo);
    }

    /// <summary>
    /// Normalizes a repayment payment mode string to a canonical collection bucket identifier.
    /// </summary>
    public static string NormalizeModeBucket(string? paymentMode)
    {
        if (string.IsNullOrWhiteSpace(paymentMode)) return "CASH";

        string trimmed = paymentMode.Trim();
        string compact = trimmed
            .ToUpperInvariant()
            .Replace(" ", string.Empty)
            .Replace("_", string.Empty)
            .Replace("-", string.Empty)
            .Replace("/", string.Empty);

        if (compact is "CASH" or "CASH1" or "CASH2" or "CASH3" or "CASHINHAND" or "CASHDEPOSIT" or "CASHDEPOSITBANK")
            return "CASH";

        if (compact is "BANKTRANSFER" or "CHEQUE" or "CHECK" or "NEFT" or "RTGS" or "IMPS")
            return "BANK_OR_CHEQUE";

        if (compact is "PHONEPE" or "PHONEPEUPI" or "PHONEPEDIRECT" or "UPI")
            return "PHONEPE";

        if (compact is "CREDITCARD" or "CREDITDEBITCARD" or "CARD")
            return "CREDIT_CARD";

        if (compact.Contains("PINELAB", StringComparison.Ordinal))
            return "PINELABS_CARD";

        if (compact is "PETROCARD" or "PETRO")
            return "PETROCARD";

        return PaymentCollection.NormalizeCollectionTypeCode(trimmed);
    }

    /// <summary>
    /// Returns true when the payment mode settles inside DSM collection buckets (Cash, PhonePe, Google Pay,
    /// MobiKwik, Card, PetroCard, or active dynamic collection types) rather than external bank/cheque clearing.
    /// </summary>
    public static bool IsDrawerOrDigitalCollectionMode(
        string? paymentMode,
        IEnumerable<CollectionTypeMaster>? collectionTypes = null)
    {
        if (string.IsNullOrWhiteSpace(paymentMode)) return true; // Default repayment mode is Cash

        string trimmed = paymentMode.Trim();
        string bucket = NormalizeModeBucket(trimmed);

        if (collectionTypes != null)
        {
            foreach (var ct in collectionTypes.Where(c => c != null && c.IsActive))
            {
                if (MatchesCollectionType(trimmed, ct))
                {
                    return true;
                }
            }
        }

        if (bucket == "BANK_OR_CHEQUE")
        {
            return false;
        }

        return true;
    }

    public static bool MatchesCollectionType(string? paymentMode, CollectionTypeMaster? type)
    {
        if (string.IsNullOrWhiteSpace(paymentMode) || type == null) return false;

        string cleanTCode = type.Code?.Replace("_", string.Empty).Replace(" ", string.Empty) ?? string.Empty;
        string cleanMode = paymentMode.Replace("_", string.Empty).Replace(" ", string.Empty);

        if (string.Equals(paymentMode, type.DisplayName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(paymentMode, type.Code, StringComparison.OrdinalIgnoreCase)
            || string.Equals(cleanMode, cleanTCode, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string modeBucket = NormalizeModeBucket(paymentMode);
        string typeBucket = NormalizeModeBucket(type.Code);
        string dispBucket = NormalizeModeBucket(type.DisplayName);

        return (!string.IsNullOrEmpty(modeBucket) && string.Equals(modeBucket, typeBucket, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(modeBucket) && string.Equals(modeBucket, dispBucket, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Computes the total DSM-collected debtor repayments that are settled inside DSM payment collections.
    /// </summary>
    public static double SumSettledDsmRepayments(
        IEnumerable<CreditorRepayment>? repayments,
        IEnumerable<CollectionTypeMaster>? collectionTypes = null)
    {
        if (repayments == null) return 0;

        double total = 0;
        foreach (var r in repayments)
        {
            if (IsDsmCollectedRepayment(r) && IsDrawerOrDigitalCollectionMode(r.PaymentMode, collectionTypes))
            {
                total += r.Amount;
            }
        }
        return total;
    }
}
