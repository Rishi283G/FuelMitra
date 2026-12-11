using System;
using System.Text.RegularExpressions;

namespace FuelPro.Core.Services;

/// <summary>
/// Canonical helper to construct, parse, and match stable parent entry and submission identity tags
/// within CreditorRepayment.ChequeNo while preserving user notes and respecting MaxLength(100).
/// </summary>
public static class DsmRepaymentIdentityHelper
{
    private const int MaxChequeLength = 100;
    private static readonly Regex SubmissionTagRegex = new(@"\[Sub:([a-fA-F0-9]{32})(?::(\d+))?\]", RegexOptions.Compiled);
    private static readonly Regex EntryTagRegex = new(@"\[Entry:(\d+)(?::(\d+))?\]", RegexOptions.Compiled);

    public static string BuildSubmissionTag(Guid submissionId, int index)
        => $"[Sub:{submissionId:N}:{index}]";

    public static string BuildEntryTag(int entryId, int index)
        => $"[Entry:{entryId}:{index}]";

    public static bool MatchesSubmission(string? chequeNo, Guid submissionId, int index)
    {
        if (string.IsNullOrWhiteSpace(chequeNo)) return false;
        string exact = $"[Sub:{submissionId:N}:{index}]";
        if (chequeNo.IndexOf(exact, StringComparison.OrdinalIgnoreCase) >= 0) return true;

        string baseTag = $"[Sub:{submissionId:N}]";
        return index == 0 && chequeNo.IndexOf(baseTag, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool MatchesEntry(string? chequeNo, int entryId, int index)
    {
        if (string.IsNullOrWhiteSpace(chequeNo) || entryId <= 0) return false;
        string exact = $"[Entry:{entryId}:{index}]";
        if (chequeNo.IndexOf(exact, StringComparison.OrdinalIgnoreCase) >= 0) return true;

        string baseTag = $"[Entry:{entryId}]";
        return index == 0 && chequeNo.IndexOf(baseTag, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool MatchesEntryAnyIndex(string? chequeNo, int entryId)
    {
        if (string.IsNullOrWhiteSpace(chequeNo) || entryId <= 0) return false;
        return chequeNo.IndexOf($"[Entry:{entryId}:", StringComparison.OrdinalIgnoreCase) >= 0
            || chequeNo.IndexOf($"[Entry:{entryId}]", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool MatchesSubmissionAnyIndex(string? chequeNo, Guid submissionId)
    {
        if (string.IsNullOrWhiteSpace(chequeNo) || submissionId == Guid.Empty) return false;
        return chequeNo.IndexOf($"[Sub:{submissionId:N}:", StringComparison.OrdinalIgnoreCase) >= 0
            || chequeNo.IndexOf($"[Sub:{submissionId:N}]", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public static bool HasAnyOwnershipTag(string? chequeNo)
    {
        if (string.IsNullOrWhiteSpace(chequeNo)) return false;
        return EntryTagRegex.IsMatch(chequeNo) || SubmissionTagRegex.IsMatch(chequeNo);
    }

    public static bool TryExtractSubmissionId(string? chequeNo, out Guid submissionId)
    {
        submissionId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(chequeNo)) return false;
        var m = SubmissionTagRegex.Match(chequeNo);
        return m.Success && Guid.TryParseExact(m.Groups[1].Value, "N", out submissionId);
    }

    public static int ExtractTagIndex(string? chequeNo)
    {
        if (string.IsNullOrWhiteSpace(chequeNo)) return int.MaxValue;
        var entryMatch = EntryTagRegex.Match(chequeNo);
        if (entryMatch.Success)
        {
            return entryMatch.Groups[2].Success && int.TryParse(entryMatch.Groups[2].Value, out var idx) ? idx : 0;
        }
        var subMatch = SubmissionTagRegex.Match(chequeNo);
        if (subMatch.Success)
        {
            return subMatch.Groups[2].Success && int.TryParse(subMatch.Groups[2].Value, out var idx) ? idx : 0;
        }
        return int.MaxValue;
    }

    public static string BuildNormalizedChequeNo(string? userNotes, string dsmName, int entryId, Guid? submissionId, int index)
    {
        string cleanDsm = !string.IsNullOrWhiteSpace(dsmName) ? dsmName.Trim() : "General";
        string? entryTag = entryId > 0 ? BuildEntryTag(entryId, index) : null;
        string? subTag = submissionId.HasValue && submissionId.Value != Guid.Empty
            ? BuildSubmissionTag(submissionId.Value, index)
            : null;

        if (entryTag != null && subTag != null)
        {
            string combinedTag = $"{entryTag} {subTag}";
            string minimalCombined = $"DSM: {cleanDsm} {combinedTag}";
            if (minimalCombined.Length <= MaxChequeLength)
            {
                return FormatChequeNo(userNotes, cleanDsm, combinedTag);
            }
        }

        return FormatChequeNo(userNotes, cleanDsm, entryTag ?? subTag);
    }

    public static string FormatChequeNo(string? userNotes, string dsmName, string? identityTag)
    {
        string cleanDsm = !string.IsNullOrWhiteSpace(dsmName) ? dsmName.Trim() : "General";
        string tagPart = !string.IsNullOrWhiteSpace(identityTag) ? $" {identityTag.Trim()}" : "";
        string dsmPart = $"DSM: {cleanDsm}{tagPart}";

        string cleanUser = ExtractUserNotes(userNotes, cleanDsm);

        if (string.IsNullOrWhiteSpace(cleanUser))
        {
            return dsmPart.Length > MaxChequeLength ? dsmPart.Substring(0, MaxChequeLength) : dsmPart;
        }

        string full = $"{cleanUser} ({dsmPart})";
        if (full.Length <= MaxChequeLength)
        {
            return full;
        }

        string suffix = $" ({dsmPart})";
        int availableForNotes = MaxChequeLength - suffix.Length;
        if (availableForNotes > 3)
        {
            return $"{cleanUser.Substring(0, availableForNotes - 3)}...{suffix}";
        }

        return dsmPart.Length > MaxChequeLength ? dsmPart.Substring(0, MaxChequeLength) : dsmPart;
    }

    public static string ExtractUserNotes(string? chequeNo, string? dsmTagOrName = null)
    {
        if (string.IsNullOrWhiteSpace(chequeNo)) return string.Empty;

        string cur = chequeNo.Trim();
        cur = SubmissionTagRegex.Replace(cur, "").Trim();
        cur = EntryTagRegex.Replace(cur, "").Trim();
        cur = Regex.Replace(cur, @"\(\s*DSM:[^)]*\)", "", RegexOptions.IgnoreCase).Trim();

        if (cur.StartsWith("DSM:", StringComparison.OrdinalIgnoreCase))
        {
            int nextSpace = cur.IndexOf(' ');
            cur = nextSpace >= 0 ? cur.Substring(nextSpace).Trim() : string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(dsmTagOrName))
        {
            cur = cur.Replace($"DSM: {dsmTagOrName}", "", StringComparison.OrdinalIgnoreCase).Trim();
            cur = cur.Replace(dsmTagOrName, "", StringComparison.OrdinalIgnoreCase).Trim();
        }

        cur = Regex.Replace(cur, @"\s+", " ").Trim();
        cur = cur.Trim('(', ')', '[', ']', '-').Trim();

        return cur;
    }
}
