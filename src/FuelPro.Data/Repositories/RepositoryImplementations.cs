using Microsoft.EntityFrameworkCore;
using FuelPro.Core.Common;
using FuelPro.Core.DTOs;
using FuelPro.Core.Models;
using FuelPro.Core.Models.AGS;
using FuelPro.Core.Repositories;
using FuelPro.Core.Services;
using Serilog;

namespace FuelPro.Data.Repositories;

public class SettingsRepository : ISettingsRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<SettingsRepository>();

    public SettingsRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<Setting>> GetSettingsAsync()
    {
        try
        {
            var settings = await _context.Settings.AsNoTracking().FirstOrDefaultAsync();
            if (settings == null)
            {
                settings = new Setting
                {
                    HsdRate = 90.35,
                    MsIRate = 103.81,
                    MsIIRate = 103.81
                };
                _context.Settings.Add(settings);
                await _context.SaveChangesAsync();
            }
            return Result<Setting>.Ok(settings);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get settings");
            return Result<Setting>.Fail($"Failed to load settings: {ex.Message}");
        }
    }

    public async Task<Result> SaveSettingsAsync(Setting settings)
    {
        try
        {
            settings.LastUpdated = DateTime.Now;
            _context.Settings.Update(settings);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save settings");
            return Result.Fail($"Failed to save settings: {ex.Message}");
        }
    }
}

public class UserRepository : IUserRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<UserRepository>();

    public UserRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<User>> GetByUsernameAsync(string username)
    {
        try
        {
            var user = await _context.Users
                .FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower() && u.IsActive);
            return user != null
                ? Result<User>.Ok(user)
                : Result<User>.Fail("User not found");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get user {Username}", username);
            return Result<User>.Fail($"Failed to find user: {ex.Message}");
        }
    }

    public async Task<Result<List<User>>> GetAllUsersAsync()
    {
        try
        {
            var users = await _context.Users.OrderBy(u => u.Username).ToListAsync();
            return Result<List<User>>.Ok(users);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get all users");
            return Result<List<User>>.Fail($"Failed to load users: {ex.Message}");
        }
    }

    public async Task<Result<User>> CreateUserAsync(User user)
    {
        try
        {
            _context.Users.Add(user);
            await _context.SaveChangesAsync();
            return Result<User>.Ok(user);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to create user");
            return Result<User>.Fail($"Failed to create user: {ex.Message}");
        }
    }

    public async Task<Result> UpdateUserAsync(User user)
    {
        try
        {
            _context.Users.Update(user);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update user");
            return Result.Fail($"Failed to update user: {ex.Message}");
        }
    }

    public async Task<Result> DeleteUserAsync(int userId)
    {
        try
        {
            var user = await _context.Users.FindAsync(userId);
            if (user == null) return Result.Fail("User not found");
            user.IsActive = false; // soft delete
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete user {UserId}", userId);
            return Result.Fail($"Failed to delete user: {ex.Message}");
        }
    }
}

public class ShiftRepository : IShiftRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<ShiftRepository>();

    public ShiftRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<Shift>> GetOrCreateShiftAsync(DateTime date, string shiftType)
    {
        try
        {
            var dateOnly = date.Date;
            var altShift = shiftType == "A" ? "I" : (shiftType == "B" ? "II" : (shiftType == "C" ? "III" : (shiftType == "I" ? "A" : (shiftType == "II" ? "B" : (shiftType == "III" ? "C" : shiftType)))));
            var shift = await _context.Shifts
                .FirstOrDefaultAsync(s => s.ShiftDate == dateOnly && (s.ShiftType == shiftType || s.ShiftType == altShift));

            if (shift == null)
            {
                shift = new Shift
                {
                    ShiftDate = dateOnly,
                    ShiftType = shiftType,
                    IsLocked = false,
                    CreatedAt = DateTime.Now
                };
                _context.Shifts.Add(shift);
                try
                {
                    await _context.SaveChangesAsync();
                }
                catch (Exception saveEx)
                {
                    _logger.Warning(saveEx, "Shift insert SaveChangesAsync failed, attempting fallback query for shift {Date} {ShiftType}", dateOnly, shiftType);
                    shift = await _context.Shifts
                        .FirstOrDefaultAsync(s => s.ShiftDate == dateOnly && (s.ShiftType == shiftType || s.ShiftType == altShift));
                    if (shift == null)
                        throw;
                }
            }

            return Result<Shift>.Ok(shift);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get/create shift for {Date} {ShiftType}", date, shiftType);
            return Result<Shift>.Fail($"Failed to access shift: {ex.Message}");
        }
    }

    public async Task<Result<Shift>> GetShiftAsync(DateTime date, string shiftType)
    {
        try
        {
            var dateOnly = date.Date;
            var altShift = shiftType == "A" ? "I" : (shiftType == "B" ? "II" : (shiftType == "C" ? "III" : (shiftType == "I" ? "A" : (shiftType == "II" ? "B" : (shiftType == "III" ? "C" : shiftType)))));
            var shift = await _context.Shifts
                .AsNoTracking()
                .Include(s => s.DsmEntries)
                .FirstOrDefaultAsync(s => s.ShiftDate == dateOnly && (s.ShiftType == shiftType || s.ShiftType == altShift));

            return shift != null
                ? Result<Shift>.Ok(shift)
                : Result<Shift>.Fail("Shift not found");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift");
            return Result<Shift>.Fail($"Failed to load shift: {ex.Message}");
        }
    }

    public async Task<Result<Shift>> GetShiftByIdAsync(int shiftId)
    {
        try
        {
            var shift = await _context.Shifts
                .AsNoTracking()
                .Include(s => s.DsmEntries)
                .FirstOrDefaultAsync(s => s.ShiftId == shiftId);

            return shift != null
                ? Result<Shift>.Ok(shift)
                : Result<Shift>.Fail("Shift not found");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift {ShiftId}", shiftId);
            return Result<Shift>.Fail($"Failed to load shift: {ex.Message}");
        }
    }

    public async Task<Result<List<Shift>>> GetShiftsForDateAsync(DateTime date)
    {
        try
        {
            var dateOnly = date.Date;
            var shifts = await _context.Shifts
                .AsNoTracking()
                .Where(s => s.ShiftDate == dateOnly)
                .OrderBy(s => s.ShiftType)
                .ToListAsync();
            return Result<List<Shift>>.Ok(shifts);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shifts for date {Date}", date);
            return Result<List<Shift>>.Fail($"Failed to load shifts: {ex.Message}");
        }
    }

    public async Task<Result> LockShiftAsync(int shiftId)
    {
        try
        {
            var shift = await _context.Shifts.FindAsync(shiftId);
            if (shift == null) return Result.Fail("Shift not found");
            shift.IsLocked = true;
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to lock shift {ShiftId}", shiftId);
            return Result.Fail($"Failed to lock shift: {ex.Message}");
        }
    }

    public async Task<Result<bool>> IsShiftLockedAsync(int shiftId)
    {
        try
        {
            var shift = await _context.Shifts.FindAsync(shiftId);
            return Result<bool>.Ok(shift?.IsLocked ?? false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to check shift lock status");
            return Result<bool>.Fail($"Failed to check shift lock: {ex.Message}");
        }
    }

    public async Task<Result<List<Shift>>> GetShiftsByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var start = startDate.Date;
            var end = endDate.Date;
            var shifts = await _context.Shifts
                .AsNoTracking()
                .Include(s => s.DsmEntries)
                .Where(s => s.ShiftDate >= start && s.ShiftDate < end.AddDays(1))
                .OrderBy(s => s.ShiftDate)
                .ThenBy(s => s.ShiftType)
                .ToListAsync();
            return Result<List<Shift>>.Ok(shifts);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shifts by date range {Start} to {End}", startDate, endDate);
            return Result<List<Shift>>.Fail($"Failed to load shifts: {ex.Message}");
        }
    }

    public async Task<Result> UpdateShiftAsync(Shift shift)
    {
        try
        {
            var existing = await _context.Shifts.FindAsync(shift.ShiftId);
            if (existing == null) return Result.Fail("Shift not found");
            
            existing.CardSettlementPosTotal = shift.CardSettlementPosTotal;
            existing.IsLocked = shift.IsLocked;
            
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update shift {ShiftId}", shift.ShiftId);
            return Result.Fail($"Failed to update shift: {ex.Message}");
        }
    }
}

public class DsmEntryRepository : IDsmEntryRepository, FuelPro.Core.Services.IDbContextAccessor
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<DsmEntryRepository>();

    public DsmEntryRepository(FuelProDbContext context) => _context = context;

    DbContext FuelPro.Core.Services.IDbContextAccessor.CurrentDbContext => _context;

    public async Task<Result<DsmEntry>> GetByIdAsync(int dsmEntryId)
    {
        try
        {
            var entry = await _context.DsmEntries.FindAsync(dsmEntryId);
            return entry != null
                ? Result<DsmEntry>.Ok(entry)
                : Result<DsmEntry>.Fail("DSM Entry not found");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get DSM entry {Id}", dsmEntryId);
            return Result<DsmEntry>.Fail($"Failed to load DSM entry: {ex.Message}");
        }
    }

    public async Task<Result<DsmEntry>> GetFullEntryAsync(int dsmEntryId)
    {
        try
        {
            var entry = await _context.DsmEntries
                .AsNoTracking()
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.TestingEntries)
                .Include(e => e.Expenses)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .Include(e => e.Shift)
                .FirstOrDefaultAsync(e => e.DsmEntryId == dsmEntryId);

            return entry != null
                ? Result<DsmEntry>.Ok(entry)
                : Result<DsmEntry>.Fail("DSM Entry not found");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get full DSM entry {Id}", dsmEntryId);
            return Result<DsmEntry>.Fail($"Failed to load DSM entry: {ex.Message}");
        }
    }

    public async Task<Result<List<DsmEntry>>> GetEntriesForShiftAsync(int shiftId)
    {
        try
        {
            var entries = await _context.DsmEntries
                .AsNoTracking()
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.TestingEntries)
                .Include(e => e.Expenses)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .Where(e => e.ShiftId == shiftId)
                .OrderBy(e => e.CreatedAt)
                .ToListAsync();

            return Result<List<DsmEntry>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get entries for shift {ShiftId}", shiftId);
            return Result<List<DsmEntry>>.Fail($"Failed to load entries: {ex.Message}");
        }
    }

    public async Task<Result<DsmEntry>> SaveEntryAsync(DsmEntry entry)
    {
        try
        {
            entry.UpdatedAt = DateTime.Now;
            if (entry.DsmEntryId == 0)
            {
                entry.CreatedAt = DateTime.Now;
                _context.DsmEntries.Add(entry);
            }
            else
            {
                var existing = await _context.DsmEntries.FindAsync(entry.DsmEntryId);
                if (existing != null)
                {
                    var originalCreatedAt = existing.CreatedAt;
                    var originalIsReconciled = existing.IsReconciled;
                    _context.Entry(existing).CurrentValues.SetValues(entry);
                    existing.CreatedAt = originalCreatedAt;
                    existing.IsReconciled = originalIsReconciled;
                    entry = existing;
                }
                else
                {
                    _context.DsmEntries.Update(entry);
                }
            }
            await _context.SaveChangesAsync();
            return Result<DsmEntry>.Ok(entry);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save DSM entry");
            return Result<DsmEntry>.Fail($"Failed to save DSM entry: {ex.Message}");
        }
    }

    public async Task<Result> DeleteEntryAsync(int dsmEntryId)
    {
        try
        {
            var entry = await _context.DsmEntries.FindAsync(dsmEntryId);
            if (entry == null) return Result.Fail("DSM Entry not found");
            _context.DsmEntries.Remove(entry);
            await _context.SaveChangesAsync();
            FuelPro.Core.Services.DsmEntryService.RaiseDsmEntryChanged();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete DSM entry {Id}", dsmEntryId);
            return Result.Fail($"Failed to delete DSM entry: {ex.Message}");
        }
    }

    public async Task<Result<bool>> IsDuplicateAsync(int shiftId, int pumpId, string dsmName, int? excludeId = null)
    {
        try
        {
            var query = _context.DsmEntries
                .Where(e => e.ShiftId == shiftId && e.PumpId == pumpId && e.DsmName == dsmName);

            if (excludeId.HasValue)
                query = query.Where(e => e.DsmEntryId != excludeId.Value);

            var exists = await query.AnyAsync();
            return Result<bool>.Ok(exists);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to check duplicate");
            return Result<bool>.Fail($"Failed to check duplicate: {ex.Message}");
        }
    }

    public async Task<Result<List<string>>> GetDistinctDsmNamesAsync()
    {
        try
        {
            var names = await _context.DsmEntries
                .Select(e => e.DsmName)
                .Distinct()
                .OrderBy(n => n)
                .ToListAsync();
            return Result<List<string>>.Ok(names);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get DSM names");
            return Result<List<string>>.Fail($"Failed to load names: {ex.Message}");
        }
    }

    public async Task<Result<List<DsmEntry>>> GetEntriesForDsmAndMonthAsync(string dsmName, int year, int month)
    {
        try
        {
            var targetName = (dsmName ?? "").Trim();
            var targetUpper = targetName.ToUpper();
            var startDate = new DateTime(year, month, 1);
            var endDate = startDate.AddMonths(1).AddDays(-1);

            var entries = await _context.DsmEntries
                .AsNoTracking()
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.TestingEntries)
                .Include(e => e.Expenses)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .Where(e => (e.DsmName == targetName || e.DsmName.ToUpper() == targetUpper) && 
                            e.Shift != null && e.Shift.ShiftDate >= startDate && 
                            e.Shift.ShiftDate <= endDate)
                .OrderBy(e => e.Shift!.ShiftDate)
                .ThenBy(e => e.Shift!.ShiftType)
                .ToListAsync();

            return Result<List<DsmEntry>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get DSM entries for {DsmName} in {Year}-{Month}", dsmName, year, month);
            return Result<List<DsmEntry>>.Fail($"Failed to load entries: {ex.Message}");
        }
    }

    public async Task<Result<List<DsmEntry>>> GetEntriesForMonthAsync(int year, int month)
    {
        try
        {
            var startDate = new DateTime(year, month, 1);
            var endDate = startDate.AddMonths(1).AddDays(-1);

            var entries = await _context.DsmEntries
                .AsNoTracking()
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.TestingEntries)
                .Include(e => e.Expenses)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .Where(e => e.Shift != null && e.Shift.ShiftDate >= startDate && 
                            e.Shift.ShiftDate <= endDate)
                .OrderBy(e => e.Shift!.ShiftDate)
                .ThenBy(e => e.Shift!.ShiftType)
                .ToListAsync();

            return Result<List<DsmEntry>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get DSM entries for month {Year}-{Month}", year, month);
            return Result<List<DsmEntry>>.Fail($"Failed to load entries: {ex.Message}");
        }
    }

    public async Task<Result<List<DsmEntry>>> GetEntriesForDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var start = startDate.Date;
            var end = endDate.Date;
            var entries = await _context.DsmEntries
                .AsNoTracking()
                .Include(e => e.Shift)
                .Include(e => e.NozzleReadings)
                .Include(e => e.PaymentCollection)
                    .ThenInclude(p => p.Items)
                .Include(e => e.DebitEntries)
                .Include(e => e.TestingEntries)
                .Include(e => e.Expenses)
                .Include(e => e.CashDenominations)
                .Include(e => e.PersonalDebtors)
                .Include(e => e.KhandharePetroleumEntries)
                .Include(e => e.QrPayments)
                .Where(e => e.Shift != null && e.Shift.ShiftDate >= start && e.Shift.ShiftDate < end.AddDays(1))
                .OrderBy(e => e.Shift!.ShiftDate)
                .ThenBy(e => e.Shift!.ShiftType)
                .ToListAsync();
            return Result<List<DsmEntry>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get DSM entries for date range {Start} to {End}", startDate, endDate);
            return Result<List<DsmEntry>>.Fail($"Failed to load entries: {ex.Message}");
        }
    }
}

public class NozzleReadingRepository : INozzleReadingRepository
{
    private readonly FuelProDbContext _context;
    private readonly IShiftCycleService _shiftCycleService;
    private readonly ILogger _logger = Log.ForContext<NozzleReadingRepository>();

    public NozzleReadingRepository(FuelProDbContext context, IShiftCycleService? shiftCycleService = null)
    {
        _context = context;
        _shiftCycleService = shiftCycleService ?? new ShiftCycleService();
    }

    public async Task<Result<List<NozzleReading>>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var readings = await _context.NozzleReadings
                .Where(r => r.DsmEntryId == dsmEntryId)
                .OrderBy(r => r.NozzleNumber)
                .ToListAsync();
            return Result<List<NozzleReading>>.Ok(readings);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get nozzle readings for {DsmEntryId}", dsmEntryId);
            return Result<List<NozzleReading>>.Fail($"Failed to load readings: {ex.Message}");
        }
    }

    public async Task<Result<Dictionary<int, double>>> GetPreviousShiftClosingsAsync(DateTime date, string shiftType, int pumpId, int? currentDsmEntryId = null)
    {
        var detailsRes = await GetPreviousShiftClosingDetailsAsync(date, shiftType, pumpId, currentDsmEntryId);
        if (!detailsRes.Success) return Result<Dictionary<int, double>>.Fail(detailsRes.Error);
        return Result<Dictionary<int, double>>.Ok(detailsRes.Data!.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ClosingReading));
    }

    public async Task<(DateTime Date, string ShiftType)> ResolvePreviousShiftAsync(DateTime date, string shiftType)
    {
        var normShift = _shiftCycleService.NormalizeShiftType(shiftType);
        var cycleMode = await ResolveStationCycleModeAsync(date.Date);
        return ShiftCycleService.GetPreviousShift(date.Date, normShift, cycleMode);
    }

    private async Task<ShiftCycleMode> ResolveStationCycleModeAsync(DateTime anchorDate)
    {
        var settingInfo = await _context.Settings
            .AsNoTracking()
            .Select(s => new { s.PumpStationName, s.Shift3Manager })
            .FirstOrDefaultAsync();

        bool hasRecentShiftC = !string.IsNullOrWhiteSpace(settingInfo?.Shift3Manager);
        if (!hasRecentShiftC &&
            !string.IsNullOrWhiteSpace(settingInfo?.PumpStationName) &&
            !settingInfo.PumpStationName.Contains("Mitali", StringComparison.OrdinalIgnoreCase))
        {
            var windowStart = anchorDate.Date.AddDays(-15);
            var shiftCAliases = ShiftCycleService.GetShiftTypeAliases("C");
            hasRecentShiftC = await _context.Shifts
                .AsNoTracking()
                .AnyAsync(s => s.ShiftDate >= windowStart
                    && s.ShiftDate <= anchorDate.Date
                    && shiftCAliases.Contains(s.ShiftType));
        }

        return ShiftCycleService.DetermineCycleMode(settingInfo?.PumpStationName, hasRecentShiftC);
    }

    public async Task<Result<Dictionary<int, PredecessorClosingDetail>>> GetPreviousShiftClosingDetailsAsync(DateTime date, string shiftType, int pumpId, int? currentDsmEntryId = null)
    {
        try
        {
            var normShift = _shiftCycleService.NormalizeShiftType(shiftType);
            var pumpNozzles = PumpConfiguration.GetNozzlesForPump(pumpId, date.Date);
            if (pumpNozzles == null || pumpNozzles.Length == 0)
            {
                return Result<Dictionary<int, PredecessorClosingDetail>>.Ok(new Dictionary<int, PredecessorClosingDetail>());
            }

            var resolvedClosings = new Dictionary<int, PredecessorClosingDetail>();
            var remainingNozzles = new HashSet<int>(pumpNozzles);

            var cycleMode = await ResolveStationCycleModeAsync(date.Date);
            DateTime currDate = date.Date;
            string currShift = normShift;
            var (immediatePredDate, immediatePredShift) = ShiftCycleService.GetPreviousShift(date.Date, normShift, cycleMode);

            // Bounded operational shift horizon: 15 operational shifts.
            // Safe and bounded because retail stations operate continuously, and unoperated pumps
            // in night shifts resume within 1-2 shifts.
            const int maxHops = 15;
            int hops = 0;
            bool isCurrentShift = true;

            while (remainingNozzles.Count > 0 && hops < maxHops)
            {
                if (!isCurrentShift)
                {
                    hops++;
                }

                var shiftAliases = ShiftCycleService.GetShiftTypeAliases(currShift);
                var remList = remainingNozzles.ToList();

                var query = _context.NozzleReadings
                    .AsNoTracking()
                    .Include(r => r.DsmEntry)
                    .ThenInclude(e => e!.Shift)
                    .Where(r => r.DsmEntry != null
                        && r.DsmEntry.Shift != null
                        && r.ClosingReading > 0
                        && remList.Contains(r.NozzleNumber)
                        && r.DsmEntry.Shift.ShiftDate.Date == currDate.Date
                        && shiftAliases.Contains(r.DsmEntry.Shift.ShiftType));

                if (isCurrentShift)
                {
                    if (currentDsmEntryId.HasValue)
                    {
                        int cId = currentDsmEntryId.Value;
                        query = query.Where(r => 
                            (r.DsmEntry!.ReconciledToPumpId.HasValue ? r.DsmEntry.ReconciledToPumpId.Value : r.DsmEntry.DsmEntryId) < cId);
                    }
                    // If currentDsmEntryId is null, any already-approved entry in the current shift is a valid chronological predecessor.
                }

                // Determine latest record per nozzle strictly by persisted record chronology (NOT ClosingReading value)
                var shiftClosings = await query
                    .GroupBy(r => r.NozzleNumber)
                    .Select(g => new { 
                        NozzleNumber = g.Key, 
                        Closing = g.OrderByDescending(x => x.DsmEntry!.UpdatedAt)
                                   .ThenByDescending(x => x.DsmEntry!.CreatedAt)
                                   .ThenByDescending(x => x.DsmEntry!.ReconciledToPumpId.HasValue ? x.DsmEntry.ReconciledToPumpId.Value : x.DsmEntry.DsmEntryId)
                                   .ThenByDescending(x => x.NozzleReadingId)
                                   .Select(x => x.ClosingReading)
                                   .FirstOrDefault() 
                    })
                    .ToListAsync();

                foreach (var item in shiftClosings)
                {
                    if (!resolvedClosings.ContainsKey(item.NozzleNumber))
                    {
                        resolvedClosings[item.NozzleNumber] = new PredecessorClosingDetail
                        {
                            NozzleNumber = item.NozzleNumber,
                            ClosingReading = item.Closing,
                            ShiftDate = currDate,
                            ShiftType = currShift,
                            PumpId = pumpId,
                            HopsBack = isCurrentShift ? 1 : hops
                        };
                        remainingNozzles.Remove(item.NozzleNumber);
                    }
                }

                if (remainingNozzles.Count == 0)
                    break;

                // Move backward to previous operational shift in the station's sequence
                (currDate, currShift) = ShiftCycleService.GetPreviousShift(currDate, currShift, cycleMode);
                isCurrentShift = false;
            }

            if (resolvedClosings.Count == 0)
            {
                return Result<Dictionary<int, PredecessorClosingDetail>>.Fail($"Predecessor shift chain starting at {immediatePredShift} on {immediatePredDate:dd-MMM-yyyy} has no recorded closing readings.");
            }

            return Result<Dictionary<int, PredecessorClosingDetail>>.Ok(resolvedClosings);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get previous-shift closings for date {Date} shift {ShiftType} pump {PumpId}", date, shiftType, pumpId);
            return Result<Dictionary<int, PredecessorClosingDetail>>.Fail($"Failed to load previous-shift closings: {ex.Message}");
        }
    }

    public async Task<Result> SaveReadingsAsync(int dsmEntryId, List<NozzleReading> readings)
    {
        try
        {
            var existing = await _context.NozzleReadings.Where(r => r.DsmEntryId == dsmEntryId).ToListAsync();
            _context.NozzleReadings.RemoveRange(existing);

            var distinctReadings = (readings ?? new List<NozzleReading>())
                .GroupBy(r => r.NozzleNumber)
                .Select(g => g.Last())
                .ToList();

            foreach (var r in distinctReadings)
            {
                r.NozzleReadingId = 0;
                r.DsmEntryId = dsmEntryId;
                r.DsmEntry = null;
                if (r.ClosingReading < r.OpeningReading)
                {
                    throw new ArgumentException("Closing cannot be less than opening");
                }
                r.SaleLitres = r.ClosingReading - r.OpeningReading;
                r.Amount = r.SaleLitres * r.Rate;
            }
            _context.NozzleReadings.AddRange(distinctReadings);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save nozzle readings");
            return Result.Fail($"Failed to save readings: {ex.Message}");
        }
    }
}

public class PaymentRepository : IPaymentRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<PaymentRepository>();

    public PaymentRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<PaymentCollection>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var payment = await _context.PaymentCollections
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.DsmEntryId == dsmEntryId);
            return payment != null
                ? Result<PaymentCollection>.Ok(payment)
                : Result<PaymentCollection>.Ok(new PaymentCollection { DsmEntryId = dsmEntryId });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get payment for {DsmEntryId}", dsmEntryId);
            return Result<PaymentCollection>.Fail($"Failed to load payment: {ex.Message}");
        }
    }

    public async Task<Result> SavePaymentAsync(PaymentCollection payment)
    {
        try
        {
            payment.DsmEntry = null;

            // Detach any stale tracked PaymentCollection / PaymentCollectionItem entities for this DSM entry
            // so concurrent background sync updates in SQLite cannot raise DbUpdateConcurrencyException.
            var staleCollections = _context.ChangeTracker.Entries<PaymentCollection>()
                .Where(e => e.Entity.DsmEntryId == payment.DsmEntryId)
                .ToList();
            var trackedPaymentIds = staleCollections.Select(e => e.Entity.PaymentId).Where(id => id > 0).ToHashSet();
            if (payment.PaymentId > 0) trackedPaymentIds.Add(payment.PaymentId);

            foreach (var staleItemEntry in _context.ChangeTracker.Entries<PaymentCollectionItem>()
                         .Where(e => trackedPaymentIds.Contains(e.Entity.PaymentId) || staleCollections.Any(c => ReferenceEquals(e.Entity.PaymentCollection, c.Entity)))
                         .ToList())
            {
                staleItemEntry.State = EntityState.Detached;
            }
            foreach (var staleCollEntry in staleCollections)
            {
                staleCollEntry.State = EntityState.Detached;
            }

            var existing = await _context.PaymentCollections
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.DsmEntryId == payment.DsmEntryId);

            if (existing != null)
            {
                existing.PhonePeCardMorning = payment.PhonePeCardMorning;
                existing.PhonePeCardDay = payment.PhonePeCardDay;
                existing.PhonePeCardNight = payment.PhonePeCardNight;
                existing.PhonePeMorning = payment.PhonePeMorning;
                existing.PhonePeDay = payment.PhonePeDay;
                existing.PhonePeNight = payment.PhonePeNight;
                existing.CreditCardMorning = payment.CreditCardMorning;
                existing.CreditCardDay = payment.CreditCardDay;
                existing.CreditCardNight = payment.CreditCardNight;
                existing.PetroCardMorning = payment.PetroCardMorning;
                existing.PetroCardDay = payment.PetroCardDay;
                existing.PetroCardNight   = payment.PetroCardNight;
                existing.CashDeposit = payment.CashDeposit;
                existing.Others      = payment.Others;
                existing.CollectionReduction = payment.CollectionReduction;
                existing.CollectionReductionRemark = payment.CollectionReductionRemark;
                existing.CardTid     = payment.CardTid;
                existing.CardBatch   = payment.CardBatch;
                existing.PhonePeTid  = payment.PhonePeTid;
                existing.PhonePeBatch = payment.PhonePeBatch;
                existing.PetroCardTid = payment.PetroCardTid;
                existing.PetroCardBatch = payment.PetroCardBatch;
                existing.CreditCardTidMorning = payment.CreditCardTidMorning;
                existing.CreditCardBatchMorning = payment.CreditCardBatchMorning;
                existing.CreditCardTidDay = payment.CreditCardTidDay;
                existing.CreditCardBatchDay = payment.CreditCardBatchDay;
                existing.CreditCardTidNight = payment.CreditCardTidNight;
                existing.CreditCardBatchNight = payment.CreditCardBatchNight;
                existing.PetroCardTidMorning = payment.PetroCardTidMorning;
                existing.PetroCardBatchMorning = payment.PetroCardBatchMorning;
                existing.PetroCardTidDay = payment.PetroCardTidDay;
                existing.PetroCardBatchDay = payment.PetroCardBatchDay;
                existing.PetroCardTidNight = payment.PetroCardTidNight;
                existing.PetroCardBatchNight = payment.PetroCardBatchNight;
                existing.PhonePeTidMorning = payment.PhonePeTidMorning;
                existing.PhonePeBatchMorning = payment.PhonePeBatchMorning;
                existing.PhonePeTidDay = payment.PhonePeTidDay;
                existing.PhonePeBatchDay = payment.PhonePeBatchDay;
                existing.PhonePeTidNight = payment.PhonePeTidNight;
                existing.PhonePeBatchNight = payment.PhonePeBatchNight;

                // Synchronize dynamic collection items & DynamicItemsJson preserving TransactionId + IsSyntheticSummary
                var serializedJson = payment.Items != null && payment.Items.Count > 0
                    ? PaymentCollection.SerializeDynamicItemsJson(payment.Items)
                    : (string.IsNullOrWhiteSpace(payment.DynamicItemsJson) ? null : payment.DynamicItemsJson);
                existing.DynamicItemsJson = serializedJson;
                payment.DynamicItemsJson = serializedJson;

                var existingItemsSnapshot = existing.Items?.ToList() ?? new List<PaymentCollectionItem>();
                PaymentCollection.ReconcileItems(
                    existingItemsSnapshot,
                    payment.Items,
                    existing.PaymentId,
                    added =>
                    {
                        added.PaymentCollection = existing;
                        _context.PaymentCollectionItems.Add(added);
                    },
                    removed =>
                    {
                        _context.PaymentCollectionItems.Remove(removed);
                    });
            }
            else
            {
                if (payment.Items != null && payment.Items.Count > 0)
                {
                    payment.DynamicItemsJson = PaymentCollection.SerializeDynamicItemsJson(payment.Items);
                }
                _context.PaymentCollections.Add(payment);
            }
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save payment");
            return Result.Fail($"Failed to save payment: {ex.Message}");
        }
    }
}

public class DebitEntryRepository : IDebitEntryRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<DebitEntryRepository>();

    public DebitEntryRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<DebitEntry>>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var debits = await _context.DebitEntries
                .Where(d => d.DsmEntryId == dsmEntryId)
                .ToListAsync();
            return Result<List<DebitEntry>>.Ok(debits);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get debits for {DsmEntryId}", dsmEntryId);
            return Result<List<DebitEntry>>.Fail($"Failed to load debits: {ex.Message}");
        }
    }

    public async Task<Result> SaveDebitsAsync(int dsmEntryId, List<DebitEntry> debits)
    {
        try
        {
            var existing = await _context.DebitEntries.Where(d => d.DsmEntryId == dsmEntryId).ToListAsync();
            _context.DebitEntries.RemoveRange(existing);

            // Deduplicate incoming debits to prevent accidental duplication
            var distinctDebits = new List<DebitEntry>();
            if (debits != null)
            {
                foreach (var d in debits)
                {
                    if (string.IsNullOrWhiteSpace(d.DebtorName) || d.Amount <= 0) continue;
                    
                    if (!distinctDebits.Any(existingD => 
                        string.Equals(existingD.DebtorName?.Trim(), d.DebtorName?.Trim(), StringComparison.OrdinalIgnoreCase)
                        && Math.Abs(existingD.Amount - d.Amount) < 0.001
                        && string.Equals(existingD.ChequeNo?.Trim(), d.ChequeNo?.Trim(), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existingD.VehicleNumber?.Trim(), d.VehicleNumber?.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        d.DebitId = 0;
                        d.DsmEntryId = dsmEntryId;
                        d.DsmEntry = null;
                        distinctDebits.Add(d);
                    }
                }
            }

            // Auto-register any new debtor name in Creditors table
            bool newCreditorAdded = false;
            foreach (var d in distinctDebits)
            {
                var cleanName = d.DebtorName.Trim();
                var creditor = await _context.Creditors
                    .FirstOrDefaultAsync(c => c.Name.ToLower() == cleanName.ToLower());

                if (creditor == null)
                {
                    creditor = new Creditor
                    {
                        Name = cleanName,
                        IsActive = true,
                        CreatedAt = DateTime.Now
                    };
                    _context.Creditors.Add(creditor);
                    await _context.SaveChangesAsync(); // generate CreditorId
                    newCreditorAdded = true;
                }

                if (!string.IsNullOrWhiteSpace(d.VehicleNumber))
                {
                    var cleanVeh = d.VehicleNumber.Trim();
                    var hasVeh = await _context.DebtorVehicles
                        .AnyAsync(v => v.CreditorId == creditor.CreditorId && v.VehicleNumber.ToLower() == cleanVeh.ToLower());
                    if (!hasVeh)
                    {
                        _context.DebtorVehicles.Add(new DebtorVehicle
                        {
                            CreditorId = creditor.CreditorId,
                            VehicleNumber = cleanVeh,
                            CreatedAt = DateTime.Now
                        });
                        newCreditorAdded = true;
                    }
                }
            }

            _context.DebitEntries.AddRange(distinctDebits);
            await _context.SaveChangesAsync();

            if (newCreditorAdded)
            {
                FuelPro.Core.Services.DsmEntryService.RaiseDebtorChanged();
            }

            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save debits");
            return Result.Fail($"Failed to save debits: {ex.Message}");
        }
    }
}

public class TestingEntryRepository : ITestingEntryRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<TestingEntryRepository>();

    public TestingEntryRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<TestingEntry>>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var entries = await _context.TestingEntries
                .Where(t => t.DsmEntryId == dsmEntryId).ToListAsync();
            return Result<List<TestingEntry>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get testing entries");
            return Result<List<TestingEntry>>.Fail($"Failed to load testing entries: {ex.Message}");
        }
    }

    public async Task<Result> SaveTestingEntriesAsync(int dsmEntryId, List<TestingEntry> testingEntries)
    {
        try
        {
            var existing = await _context.TestingEntries.Where(t => t.DsmEntryId == dsmEntryId).ToListAsync();
            _context.TestingEntries.RemoveRange(existing);

            foreach (var t in testingEntries)
            {
                t.TestingId = 0;
                t.DsmEntryId = dsmEntryId;
                t.DsmEntry = null;
            }
            _context.TestingEntries.AddRange(testingEntries);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save testing entries");
            return Result.Fail($"Failed to save testing entries: {ex.Message}");
        }
    }
}

public class ExpenseRepository : IExpenseRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<ExpenseRepository>();

    public ExpenseRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<Expense>>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var expenses = await _context.Expenses
                .Where(e => e.DsmEntryId == dsmEntryId).ToListAsync();
            return Result<List<Expense>>.Ok(expenses);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get expenses for DSM {Id}", dsmEntryId);
            return Result<List<Expense>>.Fail($"Failed to load expenses: {ex.Message}");
        }
    }

    public async Task<Result<List<Expense>>> GetByShiftIdAsync(int shiftId)
    {
        try
        {
            var expenses = await _context.Expenses
                .Where(e => e.ShiftId == shiftId && e.DsmEntryId == null).ToListAsync();
            return Result<List<Expense>>.Ok(expenses);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift expenses");
            return Result<List<Expense>>.Fail($"Failed to load expenses: {ex.Message}");
        }
    }

    public async Task<Result> SaveExpensesAsync(int dsmEntryId, List<Expense> expenses)
    {
        try
        {
            var existing = await _context.Expenses.Where(e => e.DsmEntryId == dsmEntryId).ToListAsync();
            _context.Expenses.RemoveRange(existing);

            var distinctExpenses = new List<Expense>();
            if (expenses != null)
            {
                foreach (var e in expenses)
                {
                    if (string.IsNullOrWhiteSpace(e.Description) || e.Amount <= 0) continue;

                    if (!distinctExpenses.Any(existingE =>
                        string.Equals(existingE.Description?.Trim(), e.Description?.Trim(), StringComparison.OrdinalIgnoreCase)
                        && Math.Abs(existingE.Amount - e.Amount) < 0.001))
                    {
                        e.ExpenseId = 0;
                        e.DsmEntryId = dsmEntryId;
                        e.DsmEntry = null;
                        distinctExpenses.Add(e);
                    }
                }
            }

            _context.Expenses.AddRange(distinctExpenses);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save expenses");
            return Result.Fail($"Failed to save expenses: {ex.Message}");
        }
    }

    public async Task<Result<Expense>> AddShiftExpenseAsync(int shiftId, string description, double amount)
    {
        try
        {
            var expense = new Expense
            {
                ShiftId = shiftId,
                DsmEntryId = null,
                Description = description,
                Amount = amount
            };
            _context.Expenses.Add(expense);
            await _context.SaveChangesAsync();
            return Result<Expense>.Ok(expense);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add shift expense");
            return Result<Expense>.Fail($"Failed to add expense: {ex.Message}");
        }
    }

    public async Task<Result> DeleteExpenseAsync(int expenseId)
    {
        try
        {
            var expense = await _context.Expenses.FindAsync(expenseId);
            if (expense == null) return Result.Fail("Expense not found");
            _context.Expenses.Remove(expense);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete expense {Id}", expenseId);
            return Result.Fail($"Failed to delete expense: {ex.Message}");
        }
    }

    public async Task<Result<List<Expense>>> GetExpensesByShiftIdsAsync(List<int> shiftIds)
    {
        try
        {
            var expenses = await _context.Expenses
                .Where(e => e.ShiftId != null && shiftIds.Contains(e.ShiftId.Value) && e.DsmEntryId == null)
                .ToListAsync();
            return Result<List<Expense>>.Ok(expenses);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get expenses for shift IDs");
            return Result<List<Expense>>.Fail($"Failed to load expenses: {ex.Message}");
        }
    }
}

public class CashDenominationRepository : ICashDenominationRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<CashDenominationRepository>();

    public CashDenominationRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<CashDenomination>>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var denoms = await _context.CashDenominations
                .Where(c => c.DsmEntryId == dsmEntryId).ToListAsync();
            return Result<List<CashDenomination>>.Ok(denoms);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get cash denominations");
            return Result<List<CashDenomination>>.Fail($"Failed to load cash: {ex.Message}");
        }
    }

    public async Task<Result> SaveCashDenominationsAsync(int dsmEntryId, List<CashDenomination> denominations)
    {
        try
        {
            var existing = await _context.CashDenominations
                .Where(c => c.DsmEntryId == dsmEntryId).ToListAsync();

            foreach (var d in denominations)
            {
                d.DsmEntryId = dsmEntryId;
                d.DsmEntry = null;
                d.RecalculateTotal();

                var match = existing.FirstOrDefault(e => e.CashType == d.CashType);
                if (match != null)
                {
                    match.Coins = d.Coins;
                    match.Denom10 = d.Denom10;
                    match.Denom20 = d.Denom20;
                    match.Denom50 = d.Denom50;
                    match.Denom100 = d.Denom100;
                    match.Denom200 = d.Denom200;
                    match.Denom500 = d.Denom500;
                    match.TotalAmount = d.TotalAmount;
                    _context.Entry(match).State = EntityState.Modified;
                }
                else
                {
                    _context.CashDenominations.Add(d);
                }
            }

            var passedTypes = denominations.Select(d => d.CashType).ToList();
            var toDelete = existing.Where(e => !passedTypes.Contains(e.CashType)).ToList();
            if (toDelete.Any())
            {
                _context.CashDenominations.RemoveRange(toDelete);
            }

            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save cash denominations");
            return Result.Fail($"Failed to save cash: {ex.Message}");
        }
    }
}

public class ShiftOtherCashRepository : IShiftOtherCashRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<ShiftOtherCashRepository>();

    public ShiftOtherCashRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<ShiftOtherCash>>> GetByShiftAsync(DateTime date, string shiftNumber)
    {
        try
        {
            var dateOnly = date.Date;
            var altShift = shiftNumber == "A" ? "I" : (shiftNumber == "B" ? "II" : (shiftNumber == "C" ? "III" : (shiftNumber == "I" ? "A" : (shiftNumber == "II" ? "B" : (shiftNumber == "III" ? "C" : shiftNumber)))));
            var entries = await _context.ShiftOtherCash
                .Where(e => e.ShiftDate == dateOnly && (e.ShiftNumber == shiftNumber || e.ShiftNumber == altShift))
                .OrderBy(e => e.CreatedAt)
                .ToListAsync();
            return Result<List<ShiftOtherCash>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift other cash");
            return Result<List<ShiftOtherCash>>.Fail($"Failed to load other cash: {ex.Message}");
        }
    }

    public async Task<Result<ShiftOtherCash>> AddAsync(ShiftOtherCash entry)
    {
        try
        {
            entry.CreatedAt = DateTime.Now;
            if (!string.IsNullOrEmpty(entry.ShiftNumber))
            {
                entry.ShiftNumber = entry.ShiftNumber == "A" ? "I" : entry.ShiftNumber == "B" ? "II" : entry.ShiftNumber == "C" ? "III" : entry.ShiftNumber;
            }
            _context.ShiftOtherCash.Add(entry);
            await _context.SaveChangesAsync();
            return Result<ShiftOtherCash>.Ok(entry);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add shift other cash");
            return Result<ShiftOtherCash>.Fail($"Failed to add: {ex.Message}");
        }
    }

    public async Task<Result> DeleteAsync(int shiftOtherCashId)
    {
        try
        {
            var entry = await _context.ShiftOtherCash.FindAsync(shiftOtherCashId);
            if (entry == null) return Result.Fail("Entry not found");
            _context.ShiftOtherCash.Remove(entry);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete shift other cash {Id}", shiftOtherCashId);
            return Result.Fail($"Failed to delete: {ex.Message}");
        }
    }

    public async Task<Result<List<ShiftOtherCash>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var start = startDate.Date;
            var endExclusive = endDate.Date.AddDays(1);
            var entries = await _context.ShiftOtherCash
                .AsNoTracking()
                .Where(e => e.ShiftDate >= start && e.ShiftDate < endExclusive)
                .OrderBy(e => e.ShiftDate)
                .ToListAsync();
            return Result<List<ShiftOtherCash>>.Ok(entries);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift other cash for range");
            return Result<List<ShiftOtherCash>>.Fail($"Failed to load other cash: {ex.Message}");
        }
    }
}

public class ShiftFuelRateRepository : IShiftFuelRateRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<ShiftFuelRateRepository>();

    public ShiftFuelRateRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<ShiftFuelRate>>> GetByShiftAsync(DateTime date, string shiftNumber)
    {
        try
        {
            var dateOnly = date.Date;
            var altShift = shiftNumber == "A" ? "I" : (shiftNumber == "B" ? "II" : (shiftNumber == "C" ? "III" : (shiftNumber == "I" ? "A" : (shiftNumber == "II" ? "B" : (shiftNumber == "III" ? "C" : shiftNumber)))));
            var rates = await _context.ShiftFuelRates
                .Where(r => r.ShiftDate == dateOnly && (r.ShiftNumber == shiftNumber || r.ShiftNumber == altShift))
                .ToListAsync();
            return Result<List<ShiftFuelRate>>.Ok(rates);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get shift fuel rates");
            return Result<List<ShiftFuelRate>>.Fail($"Failed to load rates: {ex.Message}");
        }
    }

    public async Task<Result> SaveRateAsync(ShiftFuelRate rate)
    {
        try
        {
            var dateOnly = rate.ShiftDate.Date;
            var altShift = rate.ShiftNumber == "A" ? "I" : (rate.ShiftNumber == "B" ? "II" : (rate.ShiftNumber == "C" ? "III" : (rate.ShiftNumber == "I" ? "A" : (rate.ShiftNumber == "II" ? "B" : (rate.ShiftNumber == "III" ? "C" : rate.ShiftNumber)))));
            var existing = await _context.ShiftFuelRates
                .FirstOrDefaultAsync(r => r.ShiftDate == dateOnly
                    && (r.ShiftNumber == rate.ShiftNumber || r.ShiftNumber == altShift)
                    && r.FuelType == rate.FuelType);

            if (existing != null)
            {
                existing.OverrideRate = rate.OverrideRate;
                existing.ShiftId = rate.ShiftId;
            }
            else
            {
                _context.ShiftFuelRates.Add(rate);
            }
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save shift fuel rate");
            return Result.Fail($"Failed to save rate: {ex.Message}");
        }
    }
}

public class DsmProfileRepository : IDsmProfileRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<DsmProfileRepository>();

    public DsmProfileRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<DsmProfile>>> GetAllAsync()
    {
        try
        {
            var profiles = await _context.DsmProfiles.AsNoTracking().OrderBy(p => p.DsmName).ToListAsync();
            return Result<List<DsmProfile>>.Ok(profiles);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get DSM profiles");
            return Result<List<DsmProfile>>.Fail($"Failed to load DSM profiles: {ex.Message}");
        }
    }

    public async Task<Result<DsmProfile>> AddAsync(DsmProfile profile)
    {
        try
        {
            var existing = await _context.DsmProfiles
                .FirstOrDefaultAsync(p => p.DsmName.ToLower() == profile.DsmName.ToLower());
            if (existing != null) return Result<DsmProfile>.Fail("DSM Name already exists");

            _context.DsmProfiles.Add(profile);
            await _context.SaveChangesAsync();
            return Result<DsmProfile>.Ok(profile);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add DSM profile");
            return Result<DsmProfile>.Fail($"Failed to add profile: {ex.Message}");
        }
    }

    public async Task<Result> UpdateAsync(DsmProfile profile)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(profile.DsmName))
            {
                return Result.Fail("DSM name is required.");
            }

            var nameConflict = await _context.DsmProfiles
                .AnyAsync(p => p.DsmProfileId != profile.DsmProfileId && p.DsmName.ToLower() == profile.DsmName.ToLower());
            if (nameConflict)
            {
                return Result.Fail("A DSM profile with this name already exists.");
            }

            var existing = await _context.DsmProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.DsmProfileId == profile.DsmProfileId);
            string? oldName = existing?.DsmName?.Trim();
            string newName = profile.DsmName.Trim();

            var tracked = _context.DsmProfiles.Local.FirstOrDefault(p => p.DsmProfileId == profile.DsmProfileId);
            if (tracked != null)
            {
                _context.Entry(tracked).CurrentValues.SetValues(profile);
            }
            else
            {
                _context.DsmProfiles.Update(profile);
            }

            // Propagate name change everywhere across the software if name changed
            if (!string.IsNullOrWhiteSpace(oldName) && !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                var users = await _context.DsmUsers.Where(u => u.FullName.ToLower() == oldName.ToLower()).ToListAsync();
                foreach (var u in users) u.FullName = newName;

                var debtors = await _context.DsmPersonalDebtors.Where(d => d.DsmName.ToLower() == oldName.ToLower()).ToListAsync();
                foreach (var d in debtors) d.DsmName = newName;

                var balances = await _context.OpeningBalances
                    .Where(b => (b.EntityType == "DsmLoss" || b.EntityType == "DSM") &&
                                b.EntityIdentifier.ToLower() == oldName.ToLower())
                    .ToListAsync();
                foreach (var b in balances)
                {
                    b.EntityIdentifier = newName;
                }

                var entries = await _context.DsmEntries.Where(e => e.DsmName.ToLower() == oldName.ToLower()).ToListAsync();
                foreach (var e in entries) e.DsmName = newName;

                var adjustments = await _context.DsmSalaryAdjustments.Where(a => a.DsmName.ToLower() == oldName.ToLower()).ToListAsync();
                foreach (var a in adjustments) a.DsmName = newName;

                var qrEntries = await _context.DsmQrPayments.Where(q => q.DsmName.ToLower() == oldName.ToLower() || q.TargetDsmName.ToLower() == oldName.ToLower()).ToListAsync();
                foreach (var q in qrEntries)
                {
                    if (string.Equals(q.DsmName, oldName, StringComparison.OrdinalIgnoreCase)) q.DsmName = newName;
                    if (string.Equals(q.TargetDsmName, oldName, StringComparison.OrdinalIgnoreCase)) q.TargetDsmName = newName;
                }

                var kpEntries = await _context.KhandharePetroleumEntries.Where(k => k.DsmName.ToLower() == oldName.ToLower()).ToListAsync();
                foreach (var k in kpEntries) k.DsmName = newName;
            }

            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update DSM profile");
            return Result.Fail($"Failed to update profile: {ex.Message}");
        }
    }

    public async Task<Result> DeleteAsync(int id)
    {
        try
        {
            var profile = await _context.DsmProfiles.FindAsync(id);
            if (profile == null) return Result.Fail("Profile not found");
            _context.DsmProfiles.Remove(profile);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete DSM profile {Id}", id);
            return Result.Fail($"Failed to delete profile: {ex.Message}");
        }
    }
}

public class CreditorRepaymentRepository : ICreditorRepaymentRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<CreditorRepaymentRepository>();

    public CreditorRepaymentRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<CreditorRepayment>>> GetByDateAsync(DateTime date)
    {
        try
        {
            var dateOnly = date.Date;
            var repayments = await _context.CreditorRepayments
                .Where(r => r.RepaymentDate >= dateOnly && r.RepaymentDate < dateOnly.AddDays(1))
                .OrderBy(r => r.CreatedAt)
                .ToListAsync();
            return Result<List<CreditorRepayment>>.Ok(repayments);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get creditor repayments for {Date}", date);
            return Result<List<CreditorRepayment>>.Fail($"Failed to load repayments: {ex.Message}");
        }
    }

    public async Task<Result<List<CreditorRepayment>>> GetByMonthAsync(int year, int month)
    {
        try
        {
            var startDate = new DateTime(year, month, 1);
            var endDate = startDate.AddMonths(1);

            var repayments = await _context.CreditorRepayments
                .Where(r => r.RepaymentDate >= startDate && r.RepaymentDate < endDate)
                .OrderBy(r => r.RepaymentDate)
                .ToListAsync();
            return Result<List<CreditorRepayment>>.Ok(repayments);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get creditor repayments for month {Year}-{Month}", year, month);
            return Result<List<CreditorRepayment>>.Fail($"Failed to load repayments: {ex.Message}");
        }
    }

    public async Task<Result<CreditorRepayment>> AddAsync(CreditorRepayment repayment)
    {
        try
        {
            repayment.CreatedAt = DateTime.Now;
            _context.CreditorRepayments.Add(repayment);
            await _context.SaveChangesAsync();
            return Result<CreditorRepayment>.Ok(repayment);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add creditor repayment");
            return Result<CreditorRepayment>.Fail($"Failed to add repayment: {ex.Message}");
        }
    }

    public async Task<Result> DeleteAsync(int id)
    {
        try
        {
            var repayment = await _context.CreditorRepayments.FindAsync(id);
            if (repayment == null) return Result.Fail("Repayment not found");
            _context.CreditorRepayments.Remove(repayment);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete creditor repayment {Id}", id);
            return Result.Fail($"Failed to delete repayment: {ex.Message}");
        }
    }

    public async Task<Result<List<CreditorRepayment>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var start = startDate.Date;
            var end = endDate.Date;
            var repayments = await _context.CreditorRepayments
                .Where(r => r.RepaymentDate >= start && r.RepaymentDate < end.AddDays(1))
                .OrderBy(r => r.RepaymentDate)
                .ToListAsync();
            return Result<List<CreditorRepayment>>.Ok(repayments);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get creditor repayments for range");
            return Result<List<CreditorRepayment>>.Fail($"Failed to load repayments: {ex.Message}");
        }
    }
}

public class AgsImportRepository : IAgsImportRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<AgsImportRepository>();

    public AgsImportRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<AgsShiftImport>> SaveShiftImportAsync(AgsShiftImport import)
    {
        try
        {
            import.ImportedAt = DateTime.Now;
            if (!string.IsNullOrEmpty(import.ShiftType))
            {
                import.ShiftType = import.ShiftType == "A" ? "I" : import.ShiftType == "B" ? "II" : import.ShiftType == "C" ? "III" : import.ShiftType;
            }
            if (import.AgsShiftImportId == 0)
                _context.AgsShiftImports.Add(import);
            else
                _context.AgsShiftImports.Update(import);
            await _context.SaveChangesAsync();
            return Result<AgsShiftImport>.Ok(import);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save AGS shift import");
            return Result<AgsShiftImport>.Fail($"Failed to save import: {ex.Message}");
        }
    }

    public async Task<Result<AgsShiftImport?>> GetActiveShiftImportAsync(DateTime date, string shiftType)
    {
        try
        {
            var dateOnly = date.Date;
            var altShift = shiftType == "A" ? "I" : (shiftType == "B" ? "II" : (shiftType == "C" ? "III" : (shiftType == "I" ? "A" : (shiftType == "II" ? "B" : (shiftType == "III" ? "C" : shiftType)))));
            var record = await _context.AgsShiftImports
                .Include(x => x.NozzleReadings)
                .Include(x => x.TankStocks)
                .FirstOrDefaultAsync(x => x.ImportDate == dateOnly && (x.ShiftType == shiftType || x.ShiftType == altShift) && x.IsActive);
            return Result<AgsShiftImport?>.Ok(record);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get AGS shift import for {Date} {Shift}", date, shiftType);
            return Result<AgsShiftImport?>.Fail($"Failed to load import: {ex.Message}");
        }
    }

    public async Task<Result<List<AgsShiftImport>>> GetShiftsForDateAsync(DateTime date)
    {
        try
        {
            var dateOnly = date.Date;
            var records = await _context.AgsShiftImports
                .Include(x => x.NozzleReadings)
                .Include(x => x.TankStocks)
                .Where(x => x.ImportDate == dateOnly && x.IsActive)
                .OrderBy(x => x.ShiftType)
                .ToListAsync();
            return Result<List<AgsShiftImport>>.Ok(records);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get AGS shifts for {Date}", date);
            return Result<List<AgsShiftImport>>.Fail($"Failed to load shifts: {ex.Message}");
        }
    }

    public async Task<Result> SoftDeleteShiftImportAsync(int agsShiftImportId)
    {
        try
        {
            var record = await _context.AgsShiftImports.FindAsync(agsShiftImportId);
            if (record == null) return Result.Fail("AGS import not found");
            record.IsActive = false;
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to soft-delete AGS import {Id}", agsShiftImportId);
            return Result.Fail($"Failed to delete import: {ex.Message}");
        }
    }

    public async Task<Result<AgsDailySummary>> SaveDailySummaryAsync(AgsDailySummary summary)
    {
        try
        {
            summary.LastUpdatedAt = DateTime.Now;
            var existing = await _context.AgsDailySummaries
                .FirstOrDefaultAsync(x => x.SummaryDate == summary.SummaryDate.Date);

            if (existing != null)
            {
                // Update all fields in-place
                existing.DayTotalHsdLitres   = summary.DayTotalHsdLitres;
                existing.DayTotalMsILitres   = summary.DayTotalMsILitres;
                existing.DayTotalMsIILitres  = summary.DayTotalMsIILitres;
                existing.HsdDayOpeningStock  = summary.HsdDayOpeningStock;
                existing.HsdDayClosingStock  = summary.HsdDayClosingStock;
                existing.MsIDayOpeningStock  = summary.MsIDayOpeningStock;
                existing.MsIDayClosingStock  = summary.MsIDayClosingStock;
                existing.MsIIDayOpeningStock = summary.MsIIDayOpeningStock;
                existing.MsIIDayClosingStock = summary.MsIIDayClosingStock;
                existing.ShiftAImported      = summary.ShiftAImported;
                existing.ShiftBImported      = summary.ShiftBImported;
                existing.ShiftCImported      = summary.ShiftCImported;
                existing.NozzleDaySalesJson  = summary.NozzleDaySalesJson;
                existing.ShiftBreakdownJson  = summary.ShiftBreakdownJson;
                existing.LastUpdatedAt       = summary.LastUpdatedAt;
                await _context.SaveChangesAsync();
                try
                {
                    await TankDailyStockRepository.UpdateTankDailyStocksStaticAsync(_context, summary.SummaryDate.Date, existing);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to update tank stocks after updating summary");
                }
                return Result<AgsDailySummary>.Ok(existing);
            }
            else
            {
                _context.AgsDailySummaries.Add(summary);
                await _context.SaveChangesAsync();
                try
                {
                    await TankDailyStockRepository.UpdateTankDailyStocksStaticAsync(_context, summary.SummaryDate.Date, summary);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to update tank stocks after adding summary");
                }
                return Result<AgsDailySummary>.Ok(summary);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save AGS daily summary for {Date}", summary.SummaryDate);
            return Result<AgsDailySummary>.Fail($"Failed to save summary: {ex.Message}");
        }
    }

    public async Task<Result<AgsDailySummary?>> GetDailySummaryAsync(DateTime date)
    {
        try
        {
            var dateOnly = date.Date;
            var record = await _context.AgsDailySummaries
                .FirstOrDefaultAsync(x => x.SummaryDate == dateOnly);
            return Result<AgsDailySummary?>.Ok(record);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get AGS daily summary for {Date}", date);
            return Result<AgsDailySummary?>.Fail($"Failed to load summary: {ex.Message}");
        }
    }

    public async Task<Result<List<AgsShiftImport>>> GetImportHistoryAsync(int count = 30)
    {
        try
        {
            var records = await _context.AgsShiftImports
                .Where(x => x.IsActive)
                .OrderByDescending(x => x.ImportDate)
                .ThenBy(x => x.ShiftType)
                .Take(count)
                .ToListAsync();
            return Result<List<AgsShiftImport>>.Ok(records);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get AGS import history");
            return Result<List<AgsShiftImport>>.Fail($"Failed to load history: {ex.Message}");
        }
    }

    public async Task<Result<List<AgsShiftImport>>> GetActiveImportsFromDateAsync(DateTime startDate)
    {
        try
        {
            var dateOnly = startDate.Date;
            var records = await _context.AgsShiftImports
                .Include(x => x.NozzleReadings)
                .Include(x => x.TankStocks)
                .Where(x => x.IsActive && x.ImportDate >= dateOnly)
                .ToListAsync();
            return Result<List<AgsShiftImport>>.Ok(records);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get active imports from date {Date}", startDate);
            return Result<List<AgsShiftImport>>.Fail(ex.Message);
        }
    }
}

public class CreditorRepository : ICreditorRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<CreditorRepository>();

    public CreditorRepository(FuelProDbContext context)
    {
        _context = context;
    }

    public async Task<Result<List<Creditor>>> GetAllAsync()
    {
        try
        {
            var items = await _context.Creditors.OrderBy(c => c.Name).ToListAsync();
            return Result<List<Creditor>>.Ok(items);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get all creditors");
            return Result<List<Creditor>>.Fail($"Failed to load creditors: {ex.Message}");
        }
    }

    public async Task<Result<List<Creditor>>> GetAllActiveAsync()
    {
        try
        {
            var items = await _context.Creditors.Where(c => c.IsActive).OrderBy(c => c.Name).ToListAsync();
            return Result<List<Creditor>>.Ok(items);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get active creditors");
            return Result<List<Creditor>>.Fail($"Failed to load active creditors: {ex.Message}");
        }
    }

    public async Task<Result<List<Creditor>>> GetAllActiveWithVehiclesAsync()
    {
        try
        {
            var items = await _context.Creditors
                .Include(c => c.Vehicles.Where(v => v.IsActive))
                .Where(c => c.IsActive)
                .OrderBy(c => c.Name)
                .ToListAsync();
            return Result<List<Creditor>>.Ok(items);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get active creditors with vehicles");
            return Result<List<Creditor>>.Fail($"Failed to load creditors: {ex.Message}");
        }
    }

    public async Task<Result<Creditor>> AddAsync(Creditor creditor)
    {
        try
        {
            var existing = await _context.Creditors
                .FirstOrDefaultAsync(c => c.Name.ToLower() == creditor.Name.ToLower());
                
            if (existing != null)
            {
                if (!existing.IsActive)
                {
                    existing.IsActive = true;
                    existing.Phone = creditor.Phone;
                    await _context.SaveChangesAsync();
                    return Result<Creditor>.Ok(existing);
                }
                return Result<Creditor>.Fail("A creditor with this name already exists.");
            }

            _context.Creditors.Add(creditor);
            await _context.SaveChangesAsync();
            return Result<Creditor>.Ok(creditor);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add creditor: {Name}", creditor.Name);
            return Result<Creditor>.Fail($"Failed to add creditor: {ex.Message}");
        }
    }

    public async Task<Result> UpdateAsync(Creditor creditor)
    {
        try
        {
            var nameConflict = await _context.Creditors
                .AnyAsync(c => c.CreditorId != creditor.CreditorId && c.Name.ToLower() == creditor.Name.ToLower() && c.IsActive);
            if (nameConflict)
            {
                return Result.Fail("A creditor with this name already exists.");
            }

            var tracked = _context.Creditors.Local.FirstOrDefault(c => c.CreditorId == creditor.CreditorId);
            if (tracked != null)
            {
                _context.Entry(tracked).CurrentValues.SetValues(creditor);
            }
            else
            {
                _context.Creditors.Update(creditor);
            }
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update creditor: {Id}", creditor.CreditorId);
            return Result.Fail($"Failed to update creditor: {ex.Message}");
        }
    }

    public async Task<Result> SoftDeleteAsync(int creditorId)
    {
        try
        {
            var c = await _context.Creditors.FindAsync(creditorId);
            if (c == null) return Result.Fail("Creditor not found.");
            
            c.IsActive = false;
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to soft delete creditor: {Id}", creditorId);
            return Result.Fail($"Failed to delete creditor: {ex.Message}");
        }
    }
}

public class PumpExpenseRepository : IPumpExpenseRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<PumpExpenseRepository>();

    public PumpExpenseRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<PumpExpense>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var start = startDate.Date;
            var endExclusive = endDate.Date.AddDays(1);
            var list = await _context.PumpExpenses
                .AsNoTracking()
                .Where(e => e.ExpenseDate >= start && e.ExpenseDate < endExclusive)
                .OrderBy(e => e.ExpenseDate)
                .ToListAsync();
            return Result<List<PumpExpense>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get pump expenses by date range");
            return Result<List<PumpExpense>>.Fail($"Failed to load pump expenses: {ex.Message}");
        }
    }

    public async Task<Result<PumpExpense>> GetByDateAsync(DateTime date)
    {
        try
        {
            var item = await _context.PumpExpenses
                .FirstOrDefaultAsync(e => e.ExpenseDate == date.Date);
            return item != null 
                ? Result<PumpExpense>.Ok(item) 
                : Result<PumpExpense>.Fail("No expense entry for this date.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get pump expense by date");
            return Result<PumpExpense>.Fail($"Failed to load pump expense: {ex.Message}");
        }
    }

    public async Task<Result<PumpExpense>> GetByIdAsync(int id)
    {
        try
        {
            var item = await _context.PumpExpenses.FindAsync(id);
            return item != null 
                ? Result<PumpExpense>.Ok(item) 
                : Result<PumpExpense>.Fail("Expense not found.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get pump expense by id");
            return Result<PumpExpense>.Fail($"Failed to load pump expense: {ex.Message}");
        }
    }

    public async Task<Result<PumpExpense>> AddOrUpdateAsync(PumpExpense expense)
    {
        try
        {
            if (expense.Id > 0)
            {
                var existing = await _context.PumpExpenses.FindAsync(expense.Id);
                if (existing != null)
                {
                    existing.ExpenseDate = expense.ExpenseDate.Date;
                    existing.Rent = expense.Rent;
                    existing.Salary = expense.Salary;
                    existing.TripSheetLoss = expense.TripSheetLoss;
                    existing.DsmShort = expense.DsmShort;
                    existing.BankingExpenses = expense.BankingExpenses;
                    existing.BpclPortalExpenses = expense.BpclPortalExpenses;
                    existing.FuelAndTravel = expense.FuelAndTravel;
                    existing.OilPurchase = expense.OilPurchase;
                    existing.RepairsAndMaintenance = expense.RepairsAndMaintenance;
                    existing.ElectricityExpenses = expense.ElectricityExpenses;
                    existing.OfficeExpenses = expense.OfficeExpenses;
                    existing.PrintingExpense = expense.PrintingExpense;
                    existing.OtherDescription = expense.OtherDescription;
                    existing.OtherAmount = expense.OtherAmount;
                    existing.Remarks = expense.Remarks;
                    
                    _context.PumpExpenses.Update(existing);
                    await _context.SaveChangesAsync();
                    return Result<PumpExpense>.Ok(existing);
                }
            }

            // Always create a new separate entry when Id is 0
            expense.ExpenseDate = expense.ExpenseDate.Date;
            expense.CreatedAt = DateTime.Now;
            _context.PumpExpenses.Add(expense);
            await _context.SaveChangesAsync();
            return Result<PumpExpense>.Ok(expense);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save pump expense");
            return Result<PumpExpense>.Fail($"Failed to save pump expense: {ex.Message}");
        }
    }

    public async Task<Result> DeleteAsync(int id)
    {
        try
        {
            var existing = await _context.PumpExpenses.FindAsync(id);
            if (existing != null)
            {
                _context.PumpExpenses.Remove(existing);
                await _context.SaveChangesAsync();
            }
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete pump expense");
            return Result.Fail($"Failed to delete: {ex.Message}");
        }
    }
}

public class DebtorVehicleRepository : IDebtorVehicleRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<DebtorVehicleRepository>();

    public DebtorVehicleRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<DebtorVehicle>>> GetByCreditorIdAsync(int creditorId)
    {
        try
        {
            var vehicles = await _context.DebtorVehicles
                .Where(v => v.CreditorId == creditorId && v.IsActive)
                .OrderBy(v => v.VehicleNumber)
                .ToListAsync();
            return Result<List<DebtorVehicle>>.Ok(vehicles);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get vehicles for creditor {Id}", creditorId);
            return Result<List<DebtorVehicle>>.Fail($"Failed to load vehicles: {ex.Message}");
        }
    }

    public async Task<Result<DebtorVehicle>> AddAsync(DebtorVehicle vehicle)
    {
        try
        {
            vehicle.CreatedAt = DateTime.Now;
            _context.DebtorVehicles.Add(vehicle);
            await _context.SaveChangesAsync();
            return Result<DebtorVehicle>.Ok(vehicle);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add vehicle for creditor {Id}", vehicle.CreditorId);
            return Result<DebtorVehicle>.Fail($"Failed to add vehicle: {ex.Message}");
        }
    }

    public async Task<Result> DeleteAsync(int debtorVehicleId)
    {
        try
        {
            var vehicle = await _context.DebtorVehicles.FindAsync(debtorVehicleId);
            if (vehicle == null) return Result.Fail("Vehicle not found");
            vehicle.IsActive = false;
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete vehicle {Id}", debtorVehicleId);
            return Result.Fail($"Failed to delete vehicle: {ex.Message}");
        }
    }

    public async Task<Result> UpdateVehicleNumberAsync(int vehicleId, string vehicleNumber)
    {
        try
        {
            var vehicle = await _context.DebtorVehicles.FindAsync(vehicleId);
            if (vehicle == null) return Result.Fail("Vehicle not found");
            vehicle.VehicleNumber = vehicleNumber;
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update vehicle {Id}", vehicleId);
            return Result.Fail($"Failed to update vehicle: {ex.Message}");
        }
    }
}

public class DsmPersonalDebtorRepository : IDsmPersonalDebtorRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<DsmPersonalDebtorRepository>();

    public DsmPersonalDebtorRepository(FuelProDbContext context)
    {
        _context = context;
    }

    public async Task<Result<List<DsmPersonalDebtor>>> GetByDsmEntryIdAsync(int dsmEntryId)
    {
        try
        {
            var list = await _context.DsmPersonalDebtors
                .Where(d => d.DsmEntryId == dsmEntryId)
                .ToListAsync();
            return Result<List<DsmPersonalDebtor>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get personal debtors for entry {EntryId}", dsmEntryId);
            return Result<List<DsmPersonalDebtor>>.Fail(ex.Message);
        }
    }

    public async Task<Result> SavePersonalDebtorsAsync(int dsmEntryId, List<DsmPersonalDebtor> personalDebtors)
    {
        try
        {
            // 1. Remove existing ones
            var existing = await _context.DsmPersonalDebtors
                .Where(d => d.DsmEntryId == dsmEntryId)
                .ToListAsync();
            _context.DsmPersonalDebtors.RemoveRange(existing);

            // 2. Set Entry ID and DsmName / Date / Time
            var entry = await _context.DsmEntries.FindAsync(dsmEntryId);
            if (entry != null)
            {
                foreach (var pd in personalDebtors)
                {
                    pd.DsmEntryId = dsmEntryId;
                    pd.DsmName = entry.DsmName;
                    
                    // Fetch shift date if needed
                    var shift = await _context.Shifts.FindAsync(entry.ShiftId);
                    if (shift != null)
                    {
                        pd.Date = shift.ShiftDate;
                    }
                }
            }

            // 3. Add new ones
            _context.DsmPersonalDebtors.AddRange(personalDebtors);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to save personal debtors for entry {EntryId}", dsmEntryId);
            return Result.Fail($"Failed to save personal debtors: {ex.Message}");
        }
    }

    public async Task<Result<List<DsmPersonalDebtorRepayment>>> GetRepaymentsByDateAsync(DateTime date)
    {
        try
        {
            var dateOnly = date.Date;
            var list = await _context.DsmPersonalDebtorRepayments
                .Include(r => r.DsmPersonalDebtor)
                .Include(r => r.Shift)
                .Where(r => r.Date.Date == dateOnly)
                .ToListAsync();
            return Result<List<DsmPersonalDebtorRepayment>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get personal debtor repayments for date {Date}", date);
            return Result<List<DsmPersonalDebtorRepayment>>.Fail(ex.Message);
        }
    }

    public async Task<Result<List<DsmPersonalDebtorRepayment>>> GetRepaymentsByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var start = startDate.Date;
            var end = endDate.Date;
            var list = await _context.DsmPersonalDebtorRepayments
                .Include(r => r.DsmPersonalDebtor)
                .Include(r => r.Shift)
                .Where(r => r.Date.Date >= start && r.Date.Date <= end)
                .ToListAsync();
            return Result<List<DsmPersonalDebtorRepayment>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get personal debtor repayments for range {Start}-{End}", startDate, endDate);
            return Result<List<DsmPersonalDebtorRepayment>>.Fail(ex.Message);
        }
    }
}


public class FuelTankerRepository : IFuelTankerRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<FuelTankerRepository>();

    public FuelTankerRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<FuelTanker>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            var list = await _context.FuelTankers
                .Where(t => t.TankerDate.Date >= startDate.Date && t.TankerDate.Date <= endDate.Date)
                .OrderByDescending(t => t.TankerDate)
                .ToListAsync();
            return Result<List<FuelTanker>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get fuel tankers");
            return Result<List<FuelTanker>>.Fail($"Failed to load tankers: {ex.Message}");
        }
    }

    public async Task<Result<FuelTanker>> AddAsync(FuelTanker tanker)
    {
        try
        {
            _context.FuelTankers.Add(tanker);
            await _context.SaveChangesAsync();
            return Result<FuelTanker>.Ok(tanker);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to add fuel tanker");
            return Result<FuelTanker>.Fail($"Failed to add tanker: {ex.Message}");
        }
    }

    public async Task<Result<FuelTanker>> UpdateAsync(FuelTanker tanker)
    {
        try
        {
            _context.FuelTankers.Update(tanker);
            await _context.SaveChangesAsync();
            return Result<FuelTanker>.Ok(tanker);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to update fuel tanker");
            return Result<FuelTanker>.Fail($"Failed to update tanker: {ex.Message}");
        }
    }

    public async Task<Result> DeleteAsync(int fuelTankerId)
    {
        try
        {
            var tanker = await _context.FuelTankers.FindAsync(fuelTankerId);
            if (tanker == null)
                return Result.Fail("Tanker not found.");
            _context.FuelTankers.Remove(tanker);
            await _context.SaveChangesAsync();
            return Result.Ok();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to delete fuel tanker {Id}", fuelTankerId);
            return Result.Fail($"Failed to delete tanker: {ex.Message}");
        }
    }
}

public class TankDailyStockRepository : ITankDailyStockRepository
{
    private readonly FuelProDbContext _context;
    private readonly ILogger _logger = Log.ForContext<TankDailyStockRepository>();

    public TankDailyStockRepository(FuelProDbContext context) => _context = context;

    public async Task<Result<List<TankDailyStock>>> GetByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        try
        {
            // Rebuild/backfill if TankDailyStocks table is empty but daily summaries exist
            var hasSummaries = await _context.AgsDailySummaries.AnyAsync();
            var hasStocks = await _context.TankDailyStocks.AnyAsync();
            if (hasSummaries && !hasStocks)
            {
                _logger.Information("Rebuilding TankDailyStocks from AgsDailySummaries...");
                var summaries = await _context.AgsDailySummaries.ToListAsync();
                foreach (var sum in summaries)
                {
                    await UpdateTankDailyStocksStaticAsync(_context, sum.SummaryDate, sum);
                }
            }

            var list = await _context.TankDailyStocks
                .Where(s => s.Date.Date >= startDate.Date && s.Date.Date <= endDate.Date)
                .OrderByDescending(s => s.Date)
                .ToListAsync();
            return Result<List<TankDailyStock>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get tank daily stocks");
            return Result<List<TankDailyStock>>.Fail($"Failed to load stocks: {ex.Message}");
        }
    }

    private static string NormalizeShift(string? shiftType)
    {
        if (string.IsNullOrWhiteSpace(shiftType)) return "A";
        var clean = shiftType.Trim().ToUpperInvariant();
        return clean switch
        {
            "A" or "SHIFT A" or "I" or "SHIFT I" or "1" => "A",
            "B" or "SHIFT B" or "II" or "SHIFT II" or "2" => "B",
            "C" or "SHIFT C" or "III" or "SHIFT III" or "3" => "C",
            _ when clean.EndsWith("A") || clean.StartsWith("A") => "A",
            _ when clean.EndsWith("B") || clean.StartsWith("B") => "B",
            _ when clean.EndsWith("C") || clean.StartsWith("C") => "C",
            _ => clean
        };
    }

    private static bool FuelMatches(string? a, string? b)
    {
        return AgsInventoryService.FuelMatches(a, b);
    }

    public static async Task UpdateTankDailyStocksStaticAsync(FuelProDbContext context, DateTime date, AgsDailySummary summary)
    {
        try
        {
            var activeImports = await context.AgsShiftImports
                .Include(i => i.TankStocks)
                .Where(i => i.ImportDate.Date == date.Date && i.IsActive)
                .ToListAsync();

            var dsmEntries = await context.DsmEntries
                .Include(e => e.TestingEntries)
                .Where(e => e.Shift != null && e.Shift.ShiftDate.Date == date.Date)
                .ToListAsync();

            double msITesting = 0;
            double hsdTesting = 0;
            double msIITesting = 0;

            foreach (var entry in dsmEntries)
            {
                foreach (var t in entry.TestingEntries)
                {
                    var cat = PumpConfiguration.GetTestingTankCategory(t.FuelType, entry.PumpId, date.Date);
                    if (cat == "MS") msITesting += t.Litres;
                    else if (cat == "HSD") hsdTesting += t.Litres;
                    else if (cat == "HSD-II") msIITesting += t.Litres;
                }
            }

            var fuelTypes = new[] { "HSD", "MS-I", "MS-II", "CNG" };
            var shiftB = activeImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == "B");
            var shiftC = activeImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == "C");
            var shiftA = activeImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == "A");
            var lastImport = shiftC ?? shiftB ?? shiftA;

            int? shiftId = null;
            if (lastImport != null)
            {
                var dbShift = await context.Shifts
                    .FirstOrDefaultAsync(s => s.ShiftDate.Date == date.Date && 
                        (s.ShiftType == lastImport.ShiftType || s.ShiftType == NormalizeShift(lastImport.ShiftType)));
                shiftId = dbShift?.ShiftId;
            }

            foreach (var ft in fuelTypes)
            {
                var stocks = activeImports.SelectMany(i => i.TankStocks).Where(t => FuelMatches(t.FuelType, ft)).ToList();

                double opening = 0;
                double closing = 0;
                double sale = 0;
                double purchased = 0;
                double dip = 0;
                double manual = 0;
                double testing = ft switch
                {
                    "HSD" => hsdTesting,
                    "MS-I" => msITesting,
                    "MS-II" => msIITesting,
                    _ => 0
                };

                if (ft == "CNG")
                {
                    sale = dsmEntries
                        .SelectMany(e => e.NozzleReadings ?? new List<NozzleReading>())
                        .Where(r => string.Equals(r.FuelType, "CNG", StringComparison.OrdinalIgnoreCase))
                        .Sum(r => r.SaleLitres);
                    opening = shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.OpeningStockLitres 
                           ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.OpeningStockLitres 
                           ?? shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.OpeningStockLitres 
                           ?? 0;
                    closing = shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingStockLitres 
                           ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingStockLitres 
                           ?? shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingStockLitres 
                           ?? (opening - sale);
                    dip = 0;
                    var cngMeasured = shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft) && (t.HasPhysicalDip || t.DipSource == "Manual"))?.ClosingStockLitres 
                           ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft) && (t.HasPhysicalDip || t.DipSource == "Manual"))?.ClosingStockLitres 
                           ?? shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft) && (t.HasPhysicalDip || t.DipSource == "Manual"))?.ClosingStockLitres;
                    manual = cngMeasured ?? 0;
                }
                else if (stocks.Any())
                {
                    opening = shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.OpeningStockLitres 
                           ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.OpeningStockLitres 
                           ?? shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.OpeningStockLitres 
                           ?? 0;
                    closing = shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingStockLitres 
                           ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingStockLitres 
                           ?? shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingStockLitres 
                           ?? 0;
                    sale = stocks.Sum(t => t.FuelDispensedLitres);
                    purchased = stocks.Sum(t => t.ReceiptLitres);
                    dip = shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingDipMM 
                       ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingDipMM 
                       ?? shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft))?.ClosingDipMM 
                       ?? 0;
                    var measured = shiftC?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft) && t.HasPhysicalDip && t.DipSource != "DipOnly")?.ClosingStockLitres 
                                ?? shiftB?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft) && t.HasPhysicalDip && t.DipSource != "DipOnly")?.ClosingStockLitres 
                                ?? shiftA?.TankStocks?.FirstOrDefault(t => FuelMatches(t.FuelType, ft) && t.HasPhysicalDip && t.DipSource != "DipOnly")?.ClosingStockLitres;
                    manual = measured ?? 0;
                }
                else
                {
                    // Fallback to daily summary values if TankStocks are empty
                    opening = ft switch
                    {
                        "HSD" => summary.HsdDayOpeningStock,
                        "MS-I" => summary.MsIDayOpeningStock,
                        "MS-II" => summary.MsIIDayOpeningStock,
                        _ => 0
                    };
                    closing = ft switch
                    {
                        "HSD" => summary.HsdDayClosingStock,
                        "MS-I" => summary.MsIDayClosingStock,
                        "MS-II" => summary.MsIIDayClosingStock,
                        _ => 0
                    };
                    sale = ft switch
                    {
                        "HSD" => summary.DayTotalHsdLitres,
                        "MS-I" => summary.DayTotalMsILitres,
                        "MS-II" => summary.DayTotalMsIILitres,
                        _ => 0
                    };
                    manual = 0;
                }

                var existingStock = await context.TankDailyStocks
                    .FirstOrDefaultAsync(s => s.Date.Date == date.Date && FuelMatches(s.FuelType, ft));

                if (existingStock != null)
                {
                    existingStock.OpeningStock = opening;
                    existingStock.DaySaleLitres = sale;
                    existingStock.TestingLitres = testing;
                    existingStock.PurchasedLitres = purchased;
                    existingStock.ClosingStock = closing;
                    existingStock.DipMm = dip;
                    if (manual > 0.001) existingStock.ManualStock = manual;
                    existingStock.ShiftId = shiftId;
                    existingStock.LastUpdated = DateTime.Now;
                    context.TankDailyStocks.Update(existingStock);
                }
                else
                {
                    var newStock = new TankDailyStock
                    {
                        Date = date.Date,
                        FuelType = ft,
                        OpeningStock = opening,
                        DaySaleLitres = sale,
                        TestingLitres = testing,
                        PurchasedLitres = purchased,
                        ClosingStock = closing,
                        DipMm = dip,
                        ManualStock = manual,
                        ShiftId = shiftId,
                        LastUpdated = DateTime.Now
                    };
                    context.TankDailyStocks.Add(newStock);
                }
            }

            await context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to update TankDailyStocks for date {Date}", date);
        }
    }

    public async Task<Result<TankStockHistoryResultDto>> GetDetailedHistoryAsync(DateTime startDate, DateTime endDate, string? fuelFilter = null)
    {
        try
        {
            var result = new TankStockHistoryResultDto();

            // Load relevant active imports without tracking
            var activeImports = await _context.AgsShiftImports
                .AsNoTracking()
                .Include(i => i.TankStocks)
                .Include(i => i.NozzleReadings)
                .Where(i => i.ImportDate.Date >= startDate.Date.AddDays(-2) && i.ImportDate.Date <= endDate.Date && i.IsActive)
                .ToListAsync();

            // Load daily summaries
            var dailySummaries = await _context.AgsDailySummaries
                .AsNoTracking()
                .Where(s => s.SummaryDate.Date >= startDate.Date && s.SummaryDate.Date <= endDate.Date)
                .ToListAsync();

            // Load DSM entries
            var dsmEntries = await _context.DsmEntries
                .AsNoTracking()
                .Include(e => e.NozzleReadings)
                .Include(e => e.TestingEntries)
                .Include(e => e.Shift)
                .Where(e => e.Shift != null && e.Shift.ShiftDate.Date >= startDate.Date.AddDays(-2) && e.Shift.ShiftDate.Date <= endDate.Date)
                .ToListAsync();

            // Load fuel tankers
            var tankers = await _context.FuelTankers
                .AsNoTracking()
                .Where(t => t.TankerDate.Date >= startDate.Date && t.TankerDate.Date <= endDate.Date)
                .ToListAsync();

            // Load historical daily stocks
            var historicalDailyStocks = await _context.TankDailyStocks
                .AsNoTracking()
                .Where(s => s.Date.Date >= startDate.Date && s.Date.Date <= endDate.Date)
                .ToListAsync();

            var allFuelTypes = new[] { "HSD", "MS-I", "MS-II", "CNG" };
            var activeFuels = allFuelTypes;
            if (!string.IsNullOrWhiteSpace(fuelFilter) && fuelFilter != "All" && fuelFilter != "All Fuels")
            {
                activeFuels = allFuelTypes.Where(f => FuelMatches(f, fuelFilter)).ToArray();
            }

            var shiftOrder = new[] { "B", "C", "A" };

            for (var dt = startDate.Date; dt <= endDate.Date; dt = dt.AddDays(1))
            {
                var daySummary = dailySummaries.FirstOrDefault(s => s.SummaryDate.Date == dt);
                var dayImports = activeImports.Where(i => i.ImportDate.Date == dt).ToList();
                var dayDsm = dsmEntries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date == dt).ToList();
                var dayTankers = tankers.Where(t => t.TankerDate.Date == dt).ToList();

                var comparisonDto = new TankDateComparisonDto { Date = dt };

                foreach (var fuel in activeFuels)
                {
                    double daySales = 0;
                    double dayTesting = 0;
                    double dayReceipts = 0;
                    double dayOpeningStock = 0;
                    double? dayClosingStock = null;
                    double? dayMeasuredStock = null;
                    bool hasDayOpening = false;
                    bool hasShiftB = false;
                    bool hasShiftC = false;
                    bool hasShiftA = false;

                    foreach (var shift in shiftOrder)
                    {
                        var shiftImport = dayImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == shift || string.Equals(i.ShiftType, shift, StringComparison.OrdinalIgnoreCase));
                        var shiftDsm = dayDsm.Where(e => NormalizeShift(e.Shift?.ShiftType) == shift || string.Equals(e.Shift?.ShiftType, shift, StringComparison.OrdinalIgnoreCase)).ToList();

                        if (shift == "B") hasShiftB = shiftImport != null || shiftDsm.Count > 0;
                        if (shift == "C") hasShiftC = shiftImport != null || shiftDsm.Count > 0;
                        if (shift == "A") hasShiftA = shiftImport != null || shiftDsm.Count > 0;

                        // Only generate shift row if shift data exists or there are DSM entries
                        if (shiftImport == null && shiftDsm.Count == 0)
                        {
                            continue;
                        }

                        var tankStock = shiftImport?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));

                        // 1. Resolve Opening Stock & Continuity Status
                        double openingStock = 0;
                        string continuity = "DirectPredecessor";

                        if (shift == "B")
                        {
                            // Predecessor is Shift A of D-1
                            var predA = activeImports.FirstOrDefault(i => i.ImportDate.Date == dt.AddDays(-1) && (NormalizeShift(i.ShiftType) == "A" || string.Equals(i.ShiftType, "A", StringComparison.OrdinalIgnoreCase)));
                            var predATank = predA?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                            if (predATank != null)
                            {
                                openingStock = predATank.ClosingStockLitres;
                                continuity = "DirectPredecessor";
                            }
                            else
                            {
                                // Case B: Shift A of D-1 is missing from AGS, reconstruct from Shift C of D-1 + Shift A DSM of D-1
                                var predC = activeImports.FirstOrDefault(i => i.ImportDate.Date == dt.AddDays(-1) && (NormalizeShift(i.ShiftType) == "C" || string.Equals(i.ShiftType, "C", StringComparison.OrdinalIgnoreCase)));
                                var predCTank = predC?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                                var shiftADsm = dsmEntries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date == dt.AddDays(-1) && (NormalizeShift(e.Shift?.ShiftType) == "A" || string.Equals(e.Shift?.ShiftType, "A", StringComparison.OrdinalIgnoreCase))).ToList();

                                if (predCTank != null && shiftADsm.Count > 0)
                                {
                                    double aSales = shiftADsm.SelectMany(e => e.NozzleReadings ?? new List<NozzleReading>())
                                                             .Where(r => FuelMatches(r.FuelType, fuel))
                                                             .Sum(r => r.SaleLitres);
                                    double aTesting = shiftADsm.SelectMany(e => e.TestingEntries ?? new List<TestingEntry>())
                                                               .Where(t => FuelMatches(t.FuelType, fuel))
                                                               .Sum(t => t.Litres);
                                    openingStock = Math.Round(predCTank.ClosingStockLitres - aSales + aTesting, 2);
                                    continuity = "Reconstructed";
                                }
                                else if (tankStock != null && tankStock.OpeningStockLitres > 0)
                                {
                                    openingStock = tankStock.OpeningStockLitres;
                                    continuity = "Incomplete";
                                }
                                else
                                {
                                    continuity = "Incomplete";
                                }
                            }
                        }
                        else if (shift == "C")
                        {
                            // Predecessor is Shift B of D
                            var predB = dayImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == "B" || string.Equals(i.ShiftType, "B", StringComparison.OrdinalIgnoreCase));
                            var predBTank = predB?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                            if (predBTank != null)
                            {
                                openingStock = predBTank.ClosingStockLitres;
                                continuity = "DirectPredecessor";
                            }
                            else if (tankStock != null && tankStock.OpeningStockLitres > 0)
                            {
                                openingStock = tankStock.OpeningStockLitres;
                                continuity = "Incomplete";
                            }
                            else
                            {
                                continuity = "Incomplete";
                            }
                        }
                        else if (shift == "A")
                        {
                            // Predecessor is Shift C of D
                            var predC = dayImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == "C" || string.Equals(i.ShiftType, "C", StringComparison.OrdinalIgnoreCase));
                            var predCTank = predC?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                            if (predCTank != null)
                            {
                                openingStock = predCTank.ClosingStockLitres;
                                continuity = "DirectPredecessor";
                            }
                            else
                            {
                                // If Shift C of D is missing from AGS, reconstruct from Shift B of D + Shift C DSM of D
                                var predB = dayImports.FirstOrDefault(i => NormalizeShift(i.ShiftType) == "B" || string.Equals(i.ShiftType, "B", StringComparison.OrdinalIgnoreCase));
                                var predBTank = predB?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                                var shiftCDsm = dayDsm.Where(e => NormalizeShift(e.Shift?.ShiftType) == "C" || string.Equals(e.Shift?.ShiftType, "C", StringComparison.OrdinalIgnoreCase)).ToList();

                                if (predBTank != null && shiftCDsm.Count > 0)
                                {
                                    double cSales = shiftCDsm.SelectMany(e => e.NozzleReadings ?? new List<NozzleReading>())
                                                             .Where(r => FuelMatches(r.FuelType, fuel))
                                                             .Sum(r => r.SaleLitres);
                                    double cTesting = shiftCDsm.SelectMany(e => e.TestingEntries ?? new List<TestingEntry>())
                                                               .Where(t => FuelMatches(t.FuelType, fuel))
                                                               .Sum(t => t.Litres);
                                    openingStock = Math.Round(predBTank.ClosingStockLitres - cSales + cTesting, 2);
                                    continuity = "Reconstructed";
                                }
                                else if (predBTank != null)
                                {
                                    openingStock = predBTank.ClosingStockLitres;
                                    continuity = "DirectPredecessor";
                                }
                                else
                                {
                                    // Case: Backward compatibility for historical data where Shift C/B are on D-1
                                    var predC_prev = activeImports.FirstOrDefault(i => i.ImportDate.Date == dt.AddDays(-1) && (NormalizeShift(i.ShiftType) == "C" || string.Equals(i.ShiftType, "C", StringComparison.OrdinalIgnoreCase)));
                                    var predCTank_prev = predC_prev?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                                    if (predCTank_prev != null)
                                    {
                                        openingStock = predCTank_prev.ClosingStockLitres;
                                        continuity = "DirectPredecessor";
                                    }
                                    else
                                    {
                                        var predB_prev = activeImports.FirstOrDefault(i => i.ImportDate.Date == dt.AddDays(-1) && (NormalizeShift(i.ShiftType) == "B" || string.Equals(i.ShiftType, "B", StringComparison.OrdinalIgnoreCase)));
                                        var predBTank_prev = predB_prev?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                                        var shiftCDsm_prev = dsmEntries.Where(e => e.Shift != null && e.Shift.ShiftDate.Date == dt.AddDays(-1) && (NormalizeShift(e.Shift?.ShiftType) == "C" || string.Equals(e.Shift?.ShiftType, "C", StringComparison.OrdinalIgnoreCase))).ToList();

                                        if (predBTank_prev != null && shiftCDsm_prev.Count > 0)
                                        {
                                            double cSales = shiftCDsm_prev.SelectMany(e => e.NozzleReadings ?? new List<NozzleReading>())
                                                                         .Where(r => FuelMatches(r.FuelType, fuel))
                                                                         .Sum(r => r.SaleLitres);
                                            double cTesting = shiftCDsm_prev.SelectMany(e => e.TestingEntries ?? new List<TestingEntry>())
                                                                           .Where(t => FuelMatches(t.FuelType, fuel))
                                                                           .Sum(t => t.Litres);
                                            openingStock = Math.Round(predBTank_prev.ClosingStockLitres - cSales + cTesting, 2);
                                            continuity = "Reconstructed";
                                        }
                                        else if (tankStock != null && tankStock.OpeningStockLitres > 0)
                                        {
                                            openingStock = tankStock.OpeningStockLitres;
                                            continuity = "Incomplete";
                                        }
                                        else
                                        {
                                            continuity = "Incomplete";
                                        }
                                    }
                                }
                            }
                        }

                        // The first active shift establishes the day opening stock baseline
                        if (!hasDayOpening && openingStock > 0.001)
                        {
                            dayOpeningStock = openingStock;
                            hasDayOpening = true;
                        }

                        // 2. Dispensed / Sales
                        double dispensed = 0;
                        if (fuel == "CNG")
                        {
                            dispensed = shiftDsm
                                .SelectMany(e => e.NozzleReadings ?? new List<NozzleReading>())
                                .Where(r => string.Equals(r.FuelType, "CNG", StringComparison.OrdinalIgnoreCase))
                                .Sum(r => r.SaleLitres);
                            if (dispensed == 0 && tankStock != null && tankStock.FuelDispensedLitres > 0)
                            {
                                dispensed = tankStock.FuelDispensedLitres;
                            }
                        }
                        else
                        {
                            if (shiftImport != null && shiftImport.NozzleReadings != null && shiftImport.NozzleReadings.Any(r => FuelMatches(r.FuelType, fuel)))
                            {
                                dispensed = shiftImport.NozzleReadings.Where(r => FuelMatches(r.FuelType, fuel)).Sum(r => r.NetSaleLitres);
                            }
                            else if (tankStock != null && tankStock.FuelDispensedLitres > 0)
                            {
                                dispensed = tankStock.FuelDispensedLitres;
                            }
                            else
                            {
                                dispensed = shiftDsm
                                    .SelectMany(e => e.NozzleReadings ?? new List<NozzleReading>())
                                    .Where(r => FuelMatches(r.FuelType, fuel))
                                    .Sum(r => r.SaleLitres);
                            }
                        }

                        // 3. Testing
                        double testing = 0;
                        if (fuel != "CNG")
                        {
                            foreach (var entry in shiftDsm)
                            {
                                foreach (var t in entry.TestingEntries ?? new List<TestingEntry>())
                                {
                                    var cat = PumpConfiguration.GetTestingTankCategory(t.FuelType, entry.PumpId, dt);
                                    if ((cat == "HSD" && fuel == "HSD") ||
                                        (cat == "MS" && fuel == "MS-I") ||
                                        ((cat == "HSD-II" || cat == "SPEED") && (fuel == "MS-II" || fuel == "SPEED")))
                                    {
                                        testing += t.Litres;
                                    }
                                }
                            }
                        }

                        // 4. Receipts
                        double receipts = 0;
                        bool isRecipient = (shift == "B") || (!hasShiftB && shift == "C") || (!hasShiftB && !hasShiftC && shift == "A");

                        if (tankStock != null && tankStock.ReceiptLitres > 0)
                        {
                            // If this shift is not the canonical recipient because an earlier shift is present on this date,
                            // do not count stale fallback receipts to avoid double-counting
                            bool earlierShiftExists = (shift == "C" && hasShiftB) || (shift == "A" && (hasShiftB || hasShiftC));
                            if (!earlierShiftExists)
                            {
                                receipts = tankStock.ReceiptLitres;
                            }
                        }
                        else if (isRecipient)
                        {
                            bool alreadyRecorded = dayImports.Any(i => i.TankStocks != null && i.TankStocks.Any(ts => FuelMatches(ts.FuelType, fuel) && ts.ReceiptLitres > 0));
                            if (!alreadyRecorded)
                            {
                                receipts = dayTankers.Where(t => FuelMatches(t.FuelType, fuel)).Sum(t => t.Quantity);
                            }
                        }

                        double bookStock = Math.Round(openingStock - dispensed + testing + receipts, 2);

                        // 5. Measurement Provenance
                        var prov = AgsInventoryService.ResolveMeasurementProvenance(
                            tankStock, 
                            shiftImport, 
                            daySummary?.ShiftBreakdownJson, 
                            shift, 
                            fuel);

                        if (!prov.HasMeasurement && FuelMatches(fuel, "MS-II"))
                        {
                            var altFuel = fuel == "MS-II" ? "SPEED" : "MS-II";
                            var altProv = AgsInventoryService.ResolveMeasurementProvenance(
                                tankStock,
                                shiftImport,
                                daySummary?.ShiftBreakdownJson,
                                shift,
                                altFuel);
                            if (altProv.HasMeasurement)
                            {
                                prov = altProv;
                            }
                        }

                        bool hasMeasurement = prov.HasMeasurement;
                        bool isDipOnly = hasMeasurement && prov.Source == "DipOnly";
                        double? measuredStock = (hasMeasurement && !isDipOnly) ? prov.MeasuredStock : null;
                        double? variance = measuredStock.HasValue ? Math.Round(measuredStock.Value - bookStock, 2) : null;
                        string varianceStatus = "NotRecorded";

                        if (isDipOnly)
                        {
                            varianceStatus = "Dip Recorded";
                        }
                        else if (measuredStock.HasValue)
                        {
                            if (Math.Abs(variance!.Value) < 0.001) varianceStatus = "Balanced";
                            else if (variance.Value > 0) varianceStatus = "Excess";
                            else varianceStatus = "Shortage";
                        }
                        else
                        {
                            varianceStatus = fuel == "CNG" ? "N/A" : "Dip Not Recorded";
                        }

                        var shiftItem = new TankShiftHistoryItemDto
                        {
                            OperationalDate = dt,
                            ShiftType = shift,
                            FuelType = fuel,
                            TankName = fuel switch { "HSD" => "Tank 1", "MS-I" => "Tank 2", "MS-II" or "SPEED" => "Tank 3", _ => fuel },
                            OpeningStock = openingStock,
                            FuelDispensed = dispensed,
                            TestingLitres = testing,
                            Receipts = receipts,
                            BookStock = bookStock,
                            DipMm = (fuel == "CNG") ? 0 : (hasMeasurement ? prov.DipValue : 0),
                            MeasuredStock = measuredStock,
                            Variance = variance,
                            HasPhysicalMeasurement = hasMeasurement && !isDipOnly,
                            MeasurementSource = prov.Source ?? "None",
                            VarianceStatus = varianceStatus,
                            ContinuityStatus = continuity,
                            Unit = fuel == "CNG" ? "Kg" : "L"
                        };

                        result.ShiftRows.Add(shiftItem);
                        comparisonDto.Shifts.Add(shiftItem);

                        daySales += dispensed;
                        dayTesting += testing;
                        dayReceipts += receipts;
                        dayClosingStock = (hasMeasurement && !isDipOnly && measuredStock.HasValue) ? measuredStock.Value : bookStock;
                        if (measuredStock.HasValue) dayMeasuredStock = measuredStock;
                    }

                    // Build daily summary row
                    if (hasShiftA || hasShiftB || hasShiftC)
                    {
                        var histRecord = historicalDailyStocks.FirstOrDefault(s => s.Date.Date == dt.Date && FuelMatches(s.FuelType, fuel));
                        if (dayOpeningStock <= 0.001 && histRecord != null && histRecord.OpeningStock > 0)
                        {
                            dayOpeningStock = histRecord.OpeningStock;
                        }

                        // Fallback to previous day closing stock if opening is still not established
                        if (dayOpeningStock <= 0.001)
                        {
                            var prevImport = activeImports.FirstOrDefault(i => i.ImportDate.Date == dt.AddDays(-1) && (NormalizeShift(i.ShiftType) == "C" || string.Equals(i.ShiftType, "C", StringComparison.OrdinalIgnoreCase)));
                            var prevImportTank = prevImport?.TankStocks?.FirstOrDefault(ts => FuelMatches(ts.FuelType, fuel));
                            if (prevImportTank != null && prevImportTank.ClosingStockLitres > 0)
                            {
                                dayOpeningStock = prevImportTank.ClosingStockLitres;
                            }
                            else
                            {
                                var prevHist = historicalDailyStocks.FirstOrDefault(s => s.Date.Date == dt.AddDays(-1).Date && FuelMatches(s.FuelType, fuel));
                                if (prevHist != null && prevHist.ClosingStock > 0)
                                {
                                    dayOpeningStock = prevHist.ClosingStock;
                                }
                            }
                        }

                        if (!dayMeasuredStock.HasValue && histRecord != null)
                        {
                            if (histRecord.ManualStock > 0.001)
                            {
                                dayMeasuredStock = histRecord.ManualStock;
                            }
                        }

                        // Total tanker receipts for the day if not already counted
                        double totalTankerLitres = dayTankers.Where(t => FuelMatches(t.FuelType, fuel)).Sum(t => t.Quantity);
                        if (dayReceipts == 0 && totalTankerLitres > 0)
                        {
                            dayReceipts = totalTankerLitres;
                        }

                        double dayBookStock = 0;
                        double? dayVar = null;

                        if (dayOpeningStock > 0.001)
                        {
                            dayBookStock = Math.Round(dayOpeningStock - daySales + dayTesting + dayReceipts, 2);
                            dayVar = dayMeasuredStock.HasValue 
                                ? Math.Round(dayMeasuredStock.Value - dayBookStock, 2) 
                                : null;
                        }
                        else
                        {
                            // If opening stock cannot be established, do NOT display negative sales as closing book stock
                            // and do not compute a misleading variance.
                            dayBookStock = 0;
                            dayVar = null;
                        }

                        string status = hasShiftC ? "Complete" : ((hasShiftA || hasShiftB) ? "Provisional" : "Incomplete");

                        var dailyRow = new TankDailyHistoryItemDto
                        {
                            Date = dt,
                            FuelType = fuel,
                            DayOpeningStock = dayOpeningStock,
                            DaySales = daySales,
                            DayTesting = dayTesting,
                            DayReceipts = dayReceipts,
                            DayBookStock = dayBookStock,
                            DayClosingStock = dayClosingStock ?? (dayMeasuredStock ?? dayBookStock),
                            DayMeasuredStock = dayMeasuredStock,
                            DayVariance = dayVar,
                            Status = status,
                            Unit = fuel == "CNG" ? "Kg" : "L"
                        };

                        result.DailyRows.Add(dailyRow);
                    }
                }

                if (comparisonDto.Shifts.Count > 0)
                {
                    result.DateComparisons.Add(comparisonDto);
                }
            }

            return Result<TankStockHistoryResultDto>.Ok(result);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get detailed tank stock history");
            return Result<TankStockHistoryResultDto>.Fail($"Failed to load detailed history: {ex.Message}");
        }
    }

    public async Task<Result<List<TankDailyStock>>> GetByDateAsync(DateTime date)
    {
        try
        {
            var list = await _context.TankDailyStocks
                .Where(s => s.Date.Date == date.Date)
                .ToListAsync();
            return Result<List<TankDailyStock>>.Ok(list);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get tank daily stock for date {Date}", date);
            return Result<List<TankDailyStock>>.Fail($"Failed to load stock: {ex.Message}");
        }
    }

    public async Task<Result<TankDailyStock>> UpsertAsync(TankDailyStock stock)
    {
        try
        {
            var existing = await _context.TankDailyStocks
                .FirstOrDefaultAsync(s => s.Date.Date == stock.Date.Date && s.FuelType == stock.FuelType);

            if (existing != null)
            {
                existing.OpeningStock = stock.OpeningStock;
                existing.DaySaleLitres = stock.DaySaleLitres;
                existing.TestingLitres = stock.TestingLitres;
                existing.PurchasedLitres = stock.PurchasedLitres;
                existing.ClosingStock = stock.ClosingStock;
                existing.DipMm = stock.DipMm;
                existing.ManualStock = stock.ManualStock;
                existing.LastUpdated = DateTime.Now;
                _context.TankDailyStocks.Update(existing);
                await _context.SaveChangesAsync();
                return Result<TankDailyStock>.Ok(existing);
            }
            else
            {
                _context.TankDailyStocks.Add(stock);
                await _context.SaveChangesAsync();
                return Result<TankDailyStock>.Ok(stock);
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to upsert tank daily stock");
            return Result<TankDailyStock>.Fail($"Failed to save stock: {ex.Message}");
        }
    }
}
