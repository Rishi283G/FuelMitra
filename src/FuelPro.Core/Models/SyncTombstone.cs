using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace FuelPro.Core.Models;

/// <summary>
/// Local-only anti-resurrection tombstone log recording deleted SyncGuids (from local deletes
/// or pulled Supabase SyncChangeLogs DELETE tombstones) so stale machines cannot resurrect deleted rows.
/// </summary>
[Table("SyncTombstones")]
public class SyncTombstone
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    [MaxLength(100)]
    public string StationId { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string TableName { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string RecordGuid { get; set; } = string.Empty;

    public int LocalRecordId { get; set; }

    [MaxLength(100)]
    public string SourceMachineId { get; set; } = string.Empty;

    public DateTime DeletedAtUtc { get; set; } = DateTime.UtcNow;
}
