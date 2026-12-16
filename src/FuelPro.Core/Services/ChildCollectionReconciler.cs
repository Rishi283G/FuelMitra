using FuelPro.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.Core.Services;

/// <summary>
/// Reconciles child collections of a DsmEntry in place by primary key / SyncGuid first,
/// followed by 1-to-1 signature matching with consumed-row tracking so identical rows
/// (for example two same-amount debits on different vehicles/slips) remain distinct
/// and surviving primary keys + SyncIdMappings are preserved across edits.
/// </summary>
public static class ChildCollectionReconciler
{
    public static async Task ReconcileDebitEntriesAsync(
        DbContext context,
        int dsmEntryId,
        IEnumerable<DebitEntry>? incoming,
        CancellationToken ct = default)
    {
        var existing = (await context.Set<DebitEntry>()
            .Where(d => d.DsmEntryId == dsmEntryId)
            .OrderBy(d => d.DebitId)
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .Where(d => !DebitEntry.IsChequeBounceCharge(d))
            .ToList();

        var validIncoming = (incoming ?? Enumerable.Empty<DebitEntry>())
            .Where(d => !string.IsNullOrWhiteSpace(d.DebtorName) && d.Amount > 0)
            .ToList();

        var consumed = new HashSet<int>();
        var toAdd = new List<DebitEntry>();

        // Pass 1: exact PK match
        var pass2Queue = new List<DebitEntry>();
        foreach (var item in validIncoming)
        {
            if (item.DebitId > 0)
            {
                var target = existing.FirstOrDefault(e => e.DebitId == item.DebitId && !consumed.Contains(e.DebitId));
                if (target != null)
                {
                    CopyDebitFields(target, item, dsmEntryId);
                    consumed.Add(target.DebitId);
                    continue;
                }
            }
            pass2Queue.Add(item);
        }

        // Pass 2a: exact full signature (1-to-1 with consumed tracking so two same-amount debits stay distinct)
        var pass2bQueue = new List<DebitEntry>();
        foreach (var item in pass2Queue)
        {
            var normDebtor = Norm(item.DebtorName);
            var normSlip = Norm(item.ChequeNo);
            var normVehicle = Norm(item.VehicleNumber);
            var normMethod = Norm(string.IsNullOrEmpty(item.PaymentMethod) ? "Credit" : item.PaymentMethod);

            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.DebitId) &&
                string.Equals(Norm(e.DebtorName), normDebtor, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(e.Amount - item.Amount) < 0.001 &&
                string.Equals(Norm(e.ChequeNo), normSlip, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(e.VehicleNumber), normVehicle, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(string.IsNullOrEmpty(e.PaymentMethod) ? "Credit" : e.PaymentMethod), normMethod, StringComparison.OrdinalIgnoreCase));

            if (target != null)
            {
                CopyDebitFields(target, item, dsmEntryId);
                consumed.Add(target.DebitId);
            }
            else
            {
                pass2bQueue.Add(item);
            }
        }

        // Pass 2b: relaxed signature fallback when PK was not supplied after edit (slip/vehicle/amount change)
        foreach (var item in pass2bQueue)
        {
            var normDebtor = Norm(item.DebtorName);
            var normSlip = Norm(item.ChequeNo);

            DebitEntry? target = null;
            if (!string.IsNullOrEmpty(normSlip))
            {
                target = existing.FirstOrDefault(e =>
                    !consumed.Contains(e.DebitId) &&
                    string.Equals(Norm(e.DebtorName), normDebtor, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Norm(e.ChequeNo), normSlip, StringComparison.OrdinalIgnoreCase));
            }

            target ??= existing.FirstOrDefault(e =>
                !consumed.Contains(e.DebitId) &&
                string.Equals(Norm(e.DebtorName), normDebtor, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(e.Amount - item.Amount) < 0.001);

            if (target != null)
            {
                CopyDebitFields(target, item, dsmEntryId);
                consumed.Add(target.DebitId);
            }
            else
            {
                var fresh = new DebitEntry();
                CopyDebitFields(fresh, item, dsmEntryId);
                fresh.CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt;
                toAdd.Add(fresh);
            }
        }

        var toRemove = existing.Where(e => !consumed.Contains(e.DebitId)).ToList();
        if (toRemove.Count > 0)
            context.Set<DebitEntry>().RemoveRange(toRemove);
        if (toAdd.Count > 0)
            await context.Set<DebitEntry>().AddRangeAsync(toAdd, ct).ConfigureAwait(false);
    }

    public static async Task ReconcileExpensesAsync(
        DbContext context,
        int dsmEntryId,
        IEnumerable<Expense>? incoming,
        CancellationToken ct = default)
    {
        var existing = await context.Set<Expense>()
            .Where(e => e.DsmEntryId == dsmEntryId)
            .OrderBy(e => e.ExpenseId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var validIncoming = (incoming ?? Enumerable.Empty<Expense>())
            .Where(e => !string.IsNullOrWhiteSpace(e.Description) && e.Amount > 0)
            .ToList();

        var consumed = new HashSet<int>();
        var toAdd = new List<Expense>();
        var pass2Queue = new List<Expense>();

        foreach (var item in validIncoming)
        {
            if (item.ExpenseId > 0)
            {
                var target = existing.FirstOrDefault(e => e.ExpenseId == item.ExpenseId && !consumed.Contains(e.ExpenseId));
                if (target != null)
                {
                    CopyExpenseFields(target, item, dsmEntryId);
                    consumed.Add(target.ExpenseId);
                    continue;
                }
            }
            pass2Queue.Add(item);
        }

        var pass2bQueue = new List<Expense>();
        foreach (var item in pass2Queue)
        {
            var normDesc = Norm(item.Description);
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.ExpenseId) &&
                string.Equals(Norm(e.Description), normDesc, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(e.Amount - item.Amount) < 0.001);

            if (target != null)
            {
                CopyExpenseFields(target, item, dsmEntryId);
                consumed.Add(target.ExpenseId);
            }
            else
            {
                pass2bQueue.Add(item);
            }
        }

        foreach (var item in pass2bQueue)
        {
            var normDesc = Norm(item.Description);
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.ExpenseId) &&
                string.Equals(Norm(e.Description), normDesc, StringComparison.OrdinalIgnoreCase));

            if (target != null)
            {
                CopyExpenseFields(target, item, dsmEntryId);
                consumed.Add(target.ExpenseId);
            }
            else
            {
                var fresh = new Expense();
                CopyExpenseFields(fresh, item, dsmEntryId);
                toAdd.Add(fresh);
            }
        }

        var toRemove = existing.Where(e => !consumed.Contains(e.ExpenseId)).ToList();
        if (toRemove.Count > 0)
            context.Set<Expense>().RemoveRange(toRemove);
        if (toAdd.Count > 0)
            await context.Set<Expense>().AddRangeAsync(toAdd, ct).ConfigureAwait(false);
    }

    public static async Task ReconcilePersonalDebtorsAsync(
        DbContext context,
        int dsmEntryId,
        string dsmName,
        DateTime shiftDate,
        IEnumerable<DsmPersonalDebtor>? incoming,
        CancellationToken ct = default)
    {
        var existing = await context.Set<DsmPersonalDebtor>()
            .Where(p => p.DsmEntryId == dsmEntryId)
            .OrderBy(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var validIncoming = (incoming ?? Enumerable.Empty<DsmPersonalDebtor>()).ToList();
        var consumed = new HashSet<int>();
        var toAdd = new List<DsmPersonalDebtor>();
        var pass2Queue = new List<DsmPersonalDebtor>();

        foreach (var item in validIncoming)
        {
            DsmPersonalDebtor? target = null;
            if (item.Id > 0)
            {
                target = existing.FirstOrDefault(e => e.Id == item.Id && !consumed.Contains(e.Id));
            }
            if (target == null && !string.IsNullOrWhiteSpace(item.SyncGuid))
            {
                var normGuid = item.SyncGuid.Trim();
                target = existing.FirstOrDefault(e =>
                    !consumed.Contains(e.Id) &&
                    !string.IsNullOrWhiteSpace(e.SyncGuid) &&
                    string.Equals(e.SyncGuid.Trim(), normGuid, StringComparison.OrdinalIgnoreCase));
            }

            if (target != null)
            {
                CopyPersonalDebtorFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                pass2Queue.Add(item);
            }
        }

        var pass2bQueue = new List<DsmPersonalDebtor>();
        foreach (var item in pass2Queue)
        {
            bool isAutoShortage = IsAutoShortageRemark(item.Remarks);
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.Id) &&
                ((isAutoShortage && IsAutoShortageRemark(e.Remarks)) ||
                 (!isAutoShortage &&
                  string.Equals(Norm(e.Remarks), Norm(item.Remarks), StringComparison.OrdinalIgnoreCase) &&
                  Math.Abs(e.Amount - item.Amount) < 0.001 &&
                  string.Equals(Norm(e.PaymentMethod), Norm(item.PaymentMethod), StringComparison.OrdinalIgnoreCase))));

            if (target != null)
            {
                CopyPersonalDebtorFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                pass2bQueue.Add(item);
            }
        }

        foreach (var item in pass2bQueue)
        {
            var normRemarks = Norm(item.Remarks);
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.Id) &&
                !string.IsNullOrEmpty(normRemarks) &&
                string.Equals(Norm(e.Remarks), normRemarks, StringComparison.OrdinalIgnoreCase));

            if (target != null)
            {
                CopyPersonalDebtorFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                var fresh = new DsmPersonalDebtor
                {
                    SyncGuid = string.IsNullOrWhiteSpace(item.SyncGuid) ? Guid.NewGuid().ToString() : item.SyncGuid.Trim(),
                    CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt
                };
                CopyPersonalDebtorFields(fresh, item, dsmEntryId, dsmName, shiftDate);
                toAdd.Add(fresh);
            }
        }

        var toRemove = existing.Where(e => !consumed.Contains(e.Id)).ToList();
        if (toRemove.Count > 0)
            context.Set<DsmPersonalDebtor>().RemoveRange(toRemove);
        if (toAdd.Count > 0)
            await context.Set<DsmPersonalDebtor>().AddRangeAsync(toAdd, ct).ConfigureAwait(false);
    }

    public static async Task ReconcileKhandharePetroleumEntriesAsync(
        DbContext context,
        int dsmEntryId,
        string dsmName,
        DateTime shiftDate,
        IEnumerable<KhandharePetroleumEntry>? incoming,
        CancellationToken ct = default)
    {
        var existing = await context.Set<KhandharePetroleumEntry>()
            .Where(k => k.DsmEntryId == dsmEntryId)
            .OrderBy(k => k.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var validIncoming = (incoming ?? Enumerable.Empty<KhandharePetroleumEntry>()).ToList();
        var consumed = new HashSet<int>();
        var toAdd = new List<KhandharePetroleumEntry>();
        var pass2Queue = new List<KhandharePetroleumEntry>();

        foreach (var item in validIncoming)
        {
            KhandharePetroleumEntry? target = null;
            if (item.Id > 0)
                target = existing.FirstOrDefault(e => e.Id == item.Id && !consumed.Contains(e.Id));
            if (target == null && !string.IsNullOrWhiteSpace(item.SyncGuid))
            {
                var normGuid = item.SyncGuid.Trim();
                target = existing.FirstOrDefault(e =>
                    !consumed.Contains(e.Id) &&
                    !string.IsNullOrWhiteSpace(e.SyncGuid) &&
                    string.Equals(e.SyncGuid.Trim(), normGuid, StringComparison.OrdinalIgnoreCase));
            }

            if (target != null)
            {
                CopyKpFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                pass2Queue.Add(item);
            }
        }

        var pass2bQueue = new List<KhandharePetroleumEntry>();
        foreach (var item in pass2Queue)
        {
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.Id) &&
                string.Equals(Norm(e.Name), Norm(item.Name), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(e.SlipNumber), Norm(item.SlipNumber), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(e.VehicleNumber), Norm(item.VehicleNumber), StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(e.Amount - item.Amount) < 0.001);

            if (target != null)
            {
                CopyKpFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                pass2bQueue.Add(item);
            }
        }

        foreach (var item in pass2bQueue)
        {
            var normSlip = Norm(item.SlipNumber);
            var target = !string.IsNullOrEmpty(normSlip)
                ? existing.FirstOrDefault(e =>
                    !consumed.Contains(e.Id) &&
                    string.Equals(Norm(e.SlipNumber), normSlip, StringComparison.OrdinalIgnoreCase))
                : existing.FirstOrDefault(e =>
                    !consumed.Contains(e.Id) &&
                    string.Equals(Norm(e.Name), Norm(item.Name), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Norm(e.VehicleNumber), Norm(item.VehicleNumber), StringComparison.OrdinalIgnoreCase));

            if (target != null)
            {
                CopyKpFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                var fresh = new KhandharePetroleumEntry
                {
                    SyncGuid = string.IsNullOrWhiteSpace(item.SyncGuid) ? Guid.NewGuid().ToString() : item.SyncGuid.Trim(),
                    CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt
                };
                CopyKpFields(fresh, item, dsmEntryId, dsmName, shiftDate);
                toAdd.Add(fresh);
            }
        }

        var toRemove = existing.Where(e => !consumed.Contains(e.Id)).ToList();
        if (toRemove.Count > 0)
            context.Set<KhandharePetroleumEntry>().RemoveRange(toRemove);
        if (toAdd.Count > 0)
            await context.Set<KhandharePetroleumEntry>().AddRangeAsync(toAdd, ct).ConfigureAwait(false);
    }

    public static async Task ReconcileQrPaymentEntriesAsync(
        DbContext context,
        int dsmEntryId,
        string dsmName,
        DateTime shiftDate,
        IEnumerable<DsmQrPaymentEntry>? incoming,
        CancellationToken ct = default)
    {
        var existing = await context.Set<DsmQrPaymentEntry>()
            .Where(q => q.DsmEntryId == dsmEntryId)
            .OrderBy(q => q.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var validIncoming = (incoming ?? Enumerable.Empty<DsmQrPaymentEntry>()).ToList();
        var consumed = new HashSet<int>();
        var toAdd = new List<DsmQrPaymentEntry>();
        var pass2Queue = new List<DsmQrPaymentEntry>();

        foreach (var item in validIncoming)
        {
            DsmQrPaymentEntry? target = null;
            if (item.Id > 0)
                target = existing.FirstOrDefault(e => e.Id == item.Id && !consumed.Contains(e.Id));
            if (target == null && !string.IsNullOrWhiteSpace(item.SyncGuid))
            {
                var normGuid = item.SyncGuid.Trim();
                target = existing.FirstOrDefault(e =>
                    !consumed.Contains(e.Id) &&
                    !string.IsNullOrWhiteSpace(e.SyncGuid) &&
                    string.Equals(e.SyncGuid.Trim(), normGuid, StringComparison.OrdinalIgnoreCase));
            }

            if (target != null)
            {
                CopyQrFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                pass2Queue.Add(item);
            }
        }

        var pass2bQueue = new List<DsmQrPaymentEntry>();
        foreach (var item in pass2Queue)
        {
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.Id) &&
                string.Equals(Norm(e.TargetDsmName), Norm(item.TargetDsmName), StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(e.Amount - item.Amount) < 0.001 &&
                string.Equals(Norm(e.Tid), Norm(item.Tid), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(e.Batch), Norm(item.Batch), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(e.Slot), Norm(item.Slot), StringComparison.OrdinalIgnoreCase));

            if (target != null)
            {
                CopyQrFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                pass2bQueue.Add(item);
            }
        }

        foreach (var item in pass2bQueue)
        {
            var target = existing.FirstOrDefault(e =>
                !consumed.Contains(e.Id) &&
                string.Equals(Norm(e.TargetDsmName), Norm(item.TargetDsmName), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Norm(e.Slot), Norm(item.Slot), StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(Norm(item.Tid)) || string.Equals(Norm(e.Tid), Norm(item.Tid), StringComparison.OrdinalIgnoreCase)));

            if (target != null)
            {
                CopyQrFields(target, item, dsmEntryId, dsmName, shiftDate);
                consumed.Add(target.Id);
            }
            else
            {
                var fresh = new DsmQrPaymentEntry
                {
                    SyncGuid = string.IsNullOrWhiteSpace(item.SyncGuid) ? Guid.NewGuid().ToString() : item.SyncGuid.Trim(),
                    CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt
                };
                CopyQrFields(fresh, item, dsmEntryId, dsmName, shiftDate);
                toAdd.Add(fresh);
            }
        }

        var toRemove = existing.Where(e => !consumed.Contains(e.Id)).ToList();
        if (toRemove.Count > 0)
            context.Set<DsmQrPaymentEntry>().RemoveRange(toRemove);
        if (toAdd.Count > 0)
            await context.Set<DsmQrPaymentEntry>().AddRangeAsync(toAdd, ct).ConfigureAwait(false);
    }

    private static void CopyDebitFields(DebitEntry target, DebitEntry src, int dsmEntryId)
    {
        if (target.DsmEntryId != dsmEntryId)
        {
            target.DsmEntryId = dsmEntryId;
            if (target.DsmEntry != null && target.DsmEntry.DsmEntryId != dsmEntryId)
                target.DsmEntry = null;
        }
        target.DebtorName = (src.DebtorName ?? string.Empty).Trim();
        target.Amount = src.Amount;
        var canonicalSlip = !string.IsNullOrWhiteSpace(src.SlipNumber) ? src.SlipNumber : src.ChequeNo;
        target.ChequeNo = !string.IsNullOrWhiteSpace(src.ChequeNo) ? src.ChequeNo : canonicalSlip;
        target.SlipNumber = canonicalSlip;
        target.VehicleNumber = src.VehicleNumber;
        target.Remarks = src.Remarks;
        target.EntryTime = src.EntryTime;
        target.Fuel = src.Fuel;
        target.PaymentMethod = string.IsNullOrEmpty(src.PaymentMethod) ? "Credit" : src.PaymentMethod;
        target.CardTid = src.CardTid;
        target.CardBatch = src.CardBatch;
        target.Denom500 = src.Denom500;
        target.Denom200 = src.Denom200;
        target.Denom100 = src.Denom100;
        target.Denom50 = src.Denom50;
        target.Denom20 = src.Denom20;
        target.Denom10 = src.Denom10;
        target.Coins = src.Coins;
    }

    private static void CopyExpenseFields(Expense target, Expense src, int dsmEntryId)
    {
        if (target.DsmEntryId != dsmEntryId)
        {
            target.DsmEntryId = dsmEntryId;
            if (target.DsmEntry != null && target.DsmEntry.DsmEntryId != dsmEntryId)
                target.DsmEntry = null;
        }
        target.Description = (src.Description ?? string.Empty).Trim();
        target.Amount = src.Amount;
    }

    private static void CopyPersonalDebtorFields(
        DsmPersonalDebtor target,
        DsmPersonalDebtor src,
        int dsmEntryId,
        string dsmName,
        DateTime shiftDate)
    {
        if (target.DsmEntryId != dsmEntryId)
        {
            target.DsmEntryId = dsmEntryId;
            if (target.DsmEntry != null && target.DsmEntry.DsmEntryId != dsmEntryId)
                target.DsmEntry = null;
        }
        target.DsmName = dsmName;
        target.Date = shiftDate;
        target.Time = !string.IsNullOrEmpty(src.Time)
            ? src.Time
            : (!string.IsNullOrEmpty(target.Time) ? target.Time : DateTime.Now.ToString("hh:mm tt"));
        target.Amount = src.Amount;
        target.Remarks = src.Remarks;
        target.PaymentMethod = string.IsNullOrEmpty(src.PaymentMethod) ? "Cash" : src.PaymentMethod;
        target.EntryType = string.IsNullOrEmpty(src.EntryType) ? "Operational" : src.EntryType;
    }

    private static void CopyKpFields(
        KhandharePetroleumEntry target,
        KhandharePetroleumEntry src,
        int dsmEntryId,
        string dsmName,
        DateTime shiftDate)
    {
        if (target.DsmEntryId != dsmEntryId)
        {
            target.DsmEntryId = dsmEntryId;
            if (target.DsmEntry != null && target.DsmEntry.DsmEntryId != dsmEntryId)
                target.DsmEntry = null;
        }
        target.DsmName = dsmName;
        target.Date = shiftDate;
        target.Name = src.Name ?? string.Empty;
        target.VehicleNumber = src.VehicleNumber;
        target.SlipNumber = src.SlipNumber ?? string.Empty;
        target.Amount = src.Amount;
    }

    private static void CopyQrFields(
        DsmQrPaymentEntry target,
        DsmQrPaymentEntry src,
        int dsmEntryId,
        string dsmName,
        DateTime shiftDate)
    {
        if (target.DsmEntryId != dsmEntryId)
        {
            target.DsmEntryId = dsmEntryId;
            if (target.DsmEntry != null && target.DsmEntry.DsmEntryId != dsmEntryId)
                target.DsmEntry = null;
        }
        target.DsmName = dsmName;
        target.Date = shiftDate;
        target.TargetDsmName = src.TargetDsmName ?? string.Empty;
        target.Amount = src.Amount;
        target.Tid = src.Tid;
        target.Batch = src.Batch;
        target.Slot = src.Slot;
    }

    private static bool IsAutoShortageRemark(string? remarks)
        => !string.IsNullOrEmpty(remarks) && remarks.Contains("Shortage", StringComparison.OrdinalIgnoreCase);

    private static string Norm(string? s) => (s ?? string.Empty).Trim();
}
