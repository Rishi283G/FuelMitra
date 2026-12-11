using System;
using FuelPro.Core.Services;

namespace FuelPro.UI.ViewModels;

/// <summary>
/// Thin forwarding facade over FuelPro.Core.Services.DsmRepaymentIdentityHelper
/// so UI ViewModels and existing tests share the exact Core implementation.
/// </summary>
public static class RepaymentIdentityHelper
{
    public static string BuildSubmissionTag(Guid submissionId, int index)
        => DsmRepaymentIdentityHelper.BuildSubmissionTag(submissionId, index);

    public static string BuildEntryTag(int entryId, int index)
        => DsmRepaymentIdentityHelper.BuildEntryTag(entryId, index);

    public static bool MatchesSubmission(string? chequeNo, Guid submissionId, int index)
        => DsmRepaymentIdentityHelper.MatchesSubmission(chequeNo, submissionId, index);

    public static bool MatchesEntry(string? chequeNo, int entryId, int index)
        => DsmRepaymentIdentityHelper.MatchesEntry(chequeNo, entryId, index);

    public static bool MatchesEntryAnyIndex(string? chequeNo, int entryId)
        => DsmRepaymentIdentityHelper.MatchesEntryAnyIndex(chequeNo, entryId);

    public static bool MatchesSubmissionAnyIndex(string? chequeNo, Guid submissionId)
        => DsmRepaymentIdentityHelper.MatchesSubmissionAnyIndex(chequeNo, submissionId);

    public static bool HasAnyOwnershipTag(string? chequeNo)
        => DsmRepaymentIdentityHelper.HasAnyOwnershipTag(chequeNo);

    public static bool TryExtractSubmissionId(string? chequeNo, out Guid submissionId)
        => DsmRepaymentIdentityHelper.TryExtractSubmissionId(chequeNo, out submissionId);

    public static int ExtractTagIndex(string? chequeNo)
        => DsmRepaymentIdentityHelper.ExtractTagIndex(chequeNo);

    public static string BuildNormalizedChequeNo(string? userNotes, string dsmName, int entryId, Guid? submissionId, int index)
        => DsmRepaymentIdentityHelper.BuildNormalizedChequeNo(userNotes, dsmName, entryId, submissionId, index);

    public static string FormatChequeNo(string? userNotes, string dsmName, string? identityTag)
        => DsmRepaymentIdentityHelper.FormatChequeNo(userNotes, dsmName, identityTag);

    public static string ExtractUserNotes(string? chequeNo, string? dsmTagOrName = null)
        => DsmRepaymentIdentityHelper.ExtractUserNotes(chequeNo, dsmTagOrName);
}
