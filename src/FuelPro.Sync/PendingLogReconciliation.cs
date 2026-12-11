using System;
using System.Collections.Generic;

namespace FuelPro.Sync;

public enum PendingLogReconciliationAction
{
    ClearedIdentical,
    ClearedMissingBothSides,
    AppliedRemoteTombstone,
    KeptDeletePush,
    NeedsReviewDiffers,
    StillPendingNew
}

public sealed class PendingLogReconciliationItem
{
    public int LogId { get; set; }
    public string TableName { get; set; } = string.Empty;
    public int RecordId { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string SyncGuid { get; set; } = string.Empty;
    public PendingLogReconciliationAction Action { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? LocalSummary { get; set; }
    public string? RemoteSummary { get; set; }
}

public sealed class PendingLogTableSummary
{
    public string TableName { get; set; } = string.Empty;
    public int ClearedCount { get; set; }
    public int NeedsReviewCount { get; set; }
    public int MissingCount { get; set; }
    public int RemoteTombstoneCount { get; set; }
    public int KeptDeletePushCount { get; set; }
    public int StillPendingCount { get; set; }
}

public sealed class PendingLogReconciliationReport
{
    public bool IsDryRun { get; set; }
    public string? BackupTableName { get; set; }
    public DateTime ScannedAtUtc { get; set; } = DateTime.UtcNow;
    public int TotalPendingExamined { get; set; }
    public int ClearedCount { get; set; }
    public int NeedsReviewCount { get; set; }
    public int MissingBothSidesCount { get; set; }
    public int RemoteTombstoneCount { get; set; }
    public int KeptDeletePushCount { get; set; }
    public int StillPendingPushCount { get; set; }
    public Dictionary<string, PendingLogTableSummary> PerTableCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<PendingLogReconciliationItem> Items { get; } = new();
}
