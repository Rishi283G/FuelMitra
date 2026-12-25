using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using FuelPro.Core.Models;
using FuelPro.Core.Services;
using FuelPro.Data;
using FuelPro.Sync.Security;
using Serilog;

[assembly: InternalsVisibleTo("FuelPro.Tests")]

namespace FuelPro.Sync;

public enum RecordSyncVerificationState
{
    Synced,
    PendingLockContention,
    Offline,
    Failed
}

public sealed record RecordSyncVerificationResult(RecordSyncVerificationState State, string? Message)
{
    public bool Success => State == RecordSyncVerificationState.Synced;
}

public class SyncEngine : IDisposable, ISyncSaveCoordinator
{
    private readonly IServiceProvider _serviceProvider;
    private readonly SyncConfigService _configService;
    private readonly SupabaseHttpClient _httpClient;
    private readonly StationPairingService _pairingService;
    private readonly ILogger _logger = Log.ForContext<SyncEngine>();
    
    private Timer? _syncTimer;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private volatile bool _isSyncing;
    private volatile bool _pullInProgress;
    private int _priorityWaiterCount;
    private int _activeSaveCount;
    public bool IsSyncCycleBusy => _isSyncing || _pullInProgress;
    private readonly object _saveDrainLock = new();
    private TaskCompletionSource<bool> _savesDrainedTcs = CreateCompletedDrainTcs();
    private readonly AsyncLocal<SaveFlowState?> _saveFlowState = new();
    private static readonly TimeSpan SaveCoordinationTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SavePreemptWaitTimeout = TimeSpan.FromMilliseconds(750);
    private readonly object _activeSyncCycleCtsLock = new();
    private CancellationTokenSource? _activeSyncCycleCts;
    private bool _networkSubscribed;
    private volatile string? _lastPushErrorMessage;
    private volatile bool _lastPushWasConflict;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Message, bool IsConflict)> _lastPushErrorsByTable = new(StringComparer.OrdinalIgnoreCase);
    public string? LastPushErrorMessage => _lastPushErrorMessage;

    private void SetTablePushError(string tableName, string message, bool isConflict)
    {
        _lastPushErrorsByTable[tableName] = (message, isConflict);
        _lastPushErrorMessage = message;
        _lastPushWasConflict = isConflict;
    }

    private void ClearAllPushErrors()
    {
        _lastPushErrorsByTable.Clear();
        _lastPushErrorMessage = null;
        _lastPushWasConflict = false;
    }

    private void RefreshPushErrorSummary()
    {
        var remaining = _lastPushErrorsByTable.ToArray();
        if (remaining.Length == 0)
        {
            _lastPushErrorMessage = null;
            _lastPushWasConflict = false;
            return;
        }

        var preferred = remaining.FirstOrDefault(kvp => kvp.Value.IsConflict);
        var chosen = !string.IsNullOrWhiteSpace(preferred.Key) ? preferred.Value : remaining[0].Value;
        _lastPushErrorMessage = chosen.Message;
        _lastPushWasConflict = chosen.IsConflict;
    }
    private bool _isDisposed;
    private bool _isStopped = true;
    private readonly TimeSpan _syncInterval = TimeSpan.FromSeconds(3);
    private DateTime _lastPullTime = DateTime.MinValue;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _knownMissingColumnsByTable = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loggedDeferralKeys = new(StringComparer.OrdinalIgnoreCase);

    internal static readonly TimeSpan DefaultConflictRetryCooldown = TimeSpan.FromSeconds(60);
    private TimeSpan _conflictRetryCooldown = DefaultConflictRetryCooldown;
    internal static readonly TimeSpan DefaultTransientRetryBaseDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxTransientRetryDelay = TimeSpan.FromSeconds(300);
    private TimeSpan _transientRetryBaseDelay = DefaultTransientRetryBaseDelay;
    private Func<DateTime> _utcNowProvider = () => DateTime.UtcNow;
    private string? _lastActiveStationId;

    private sealed record DeferredConflictState(
        string StationId,
        string SyncGuid,
        long MaxLogId,
        DateTime LocalAuthorityUtc,
        DateTime? RemoteUpdatedAtUtc,
        string ErrorMessage,
        DateTime NextRetryUtc);

    private sealed record TransientBackoffState(
        string StationId,
        int ConsecutiveFailures,
        DateTime NextRetryUtc,
        string ErrorMessage,
        int? StatusCode);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string TableName, int RecordId), DeferredConflictState> _deferredConflictCooldowns = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TransientBackoffState> _transientTableBackoffs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _schemaCacheLock = new();
    private readonly object _statusEmitLock = new();
    private (DateTime LastSyncTime, int PendingRecords, bool IsConnected, string StatusMessage)? _lastEmittedStatusKey;
    private string? _absentRemoteTablesBaseUrl;
    private readonly HashSet<string> _absentRemoteTables = new(StringComparer.OrdinalIgnoreCase);

    internal void ConfigureConflictRetryForTesting(TimeSpan cooldown, Func<DateTime>? utcNowProvider = null, TimeSpan? transientBaseDelay = null)
    {
        _conflictRetryCooldown = cooldown;
        if (transientBaseDelay.HasValue)
        {
            _transientRetryBaseDelay = transientBaseDelay.Value;
        }
        if (utcNowProvider != null)
        {
            _utcNowProvider = utcNowProvider;
        }
    }

    public bool IsSaveInProgress => Volatile.Read(ref _activeSaveCount) > 0;

    private static TaskCompletionSource<bool> CreateCompletedDrainTcs()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult(true);
        return tcs;
    }

    private sealed class SaveFlowState
    {
        public int Depth;
    }

    private sealed class NestedSaveScopeHandle : IAsyncDisposable
    {
        private readonly SaveFlowState _state;
        private int _disposed;

        public NestedSaveScopeHandle(SaveFlowState state) => _state = state;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;

            if (_state.Depth > 0)
                _state.Depth--;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class OuterSaveScopeHandle : IAsyncDisposable
    {
        private readonly SyncEngine _owner;
        private readonly SaveFlowState _state;
        private int _disposed;

        public OuterSaveScopeHandle(SyncEngine owner, SaveFlowState state)
        {
            _owner = owner;
            _state = state;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;

            try
            {
                _state.Depth = 0;
                _owner._saveFlowState.Value = null;
            }
            finally
            {
                _owner.DecrementActiveSaveCount();
            }

            return ValueTask.CompletedTask;
        }
    }

    private static readonly JsonSerializerSettings PullJsonSettings = new()
    {
        DateParseHandling = DateParseHandling.None
    };

    public event Action<SyncStatusInfo>? SyncStatusChanged;
    public event Action? PullCompleted;
    public event Action? OperationalDataPulled;
    internal void RaisePullCompleted() => PullCompleted?.Invoke();

    private readonly HashSet<string> _missingReconciledToPumpGuidUrls = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OperationalDsmNotificationTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shifts",
        "DsmEntries",
        "DsmApprovalAudits",
        "NozzleReadings",
        "PaymentCollections",
        "DebitEntries",
        "TestingEntries",
        "Expenses",
        "CashDenominations",
        "ShiftOtherCash",
        "ShiftFuelRates",
        "Creditors",
        "CreditorRepayments",
        "DsmPersonalDebtors",
        "DsmPersonalDebtorRepayments",
        "KhandharePetroleumEntries",
        "DsmQrPayments",
        "AgsShiftImports",
        "AgsNozzleReadings",
        "AgsDailySummaries"
    };

    private static readonly HashSet<string> PettyCashNotificationTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PumpExpenses",
        "ExpenseCategories",
        "PumpExpenseCategoryItems",
        "PettyCashTransactions"
    };

    private static readonly HashSet<string> InventoryNotificationTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProductMasters",
        "OilDefInventories",
        "OilDefPurchases",
        "OilDefDailyLogs",
        "FuelTankers",
        "TankDailyStocks"
    };

    private static readonly HashSet<string> PayrollNotificationTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "DsmProfiles",
        "DsmSalaryAdjustments",
        "DsmSalaryHistories",
        "DsmSalaryPayments"
    };

    private static readonly HashSet<string> DebtorNotificationTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "OpeningBalances",
        "Creditors",
        "CreditorRepayments",
        "DebitEntries",
        "DsmPersonalDebtors",
        "DsmPersonalDebtorRepayments"
    };

    private static readonly HashSet<string> OwnerDebtorPushTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "Creditors",
        "DebitEntries",
        "CreditorRepayments",
        "DsmPersonalDebtors",
        "DsmPersonalDebtorRepayments"
    };

    private void StripKnownMissingColumns(string tableName, IDictionary<string, object?> row)
    {
        if (_knownMissingColumnsByTable.TryGetValue(tableName, out var cols))
        {
            lock (cols)
            {
                foreach (var col in cols)
                {
                    row.Remove(col);
                }
            }
        }
    }

    private void RecordKnownMissingColumn(string tableName, string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName)) return;
        var cols = _knownMissingColumnsByTable.GetOrAdd(tableName, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (cols)
        {
            cols.Add(columnName);
        }
    }
    
    public SyncStatusInfo CurrentStatus { get; private set; } = new();

    public static readonly string[] SyncedTables = new[]
    {
        "Users",
        "Shifts",
        "DsmEntries",
        "DsmApprovalAudits",
        "NozzleReadings",
        "PaymentCollections",
        "DebitEntries",
        "TestingEntries",
        "Expenses",
        "CashDenominations",
        "Settings",
        "ShiftOtherCash",
        "ShiftFuelRates",
        "DsmProfiles",
        "Creditors",
        "CreditorRepayments",
        "AgsShiftImports",
        "AgsNozzleReadings",
        "AgsTankStocks",
        "AgsDailySummaries",
        "ProductMasters",
        "OilDefInventories",
        "OilDefPurchases",
        "OilDefDailyLogs",
        "DsmUsers",
        "DsmPumpAssignments",
        "DsmDevices",
        "DsmApprovalAudits",
        "DsmAttendance",
        "SyncChangeLogs",
        // New tables from P3_shin_nvl
        "DebtorVehicles",
        "OpeningBalances",
        "PumpMappings",
        "AuditLogs",
        "DayLocks",
        "PumpExpenses",
        "ExpenseCategories",
        "PumpExpenseCategoryItems",
        "DsmSalaryAdjustments",
        "DsmPersonalDebtors",
        "DsmPersonalDebtorRepayments",
        "PettyCashTransactions",
        "KhandharePetroleumEntries",
        // Tanker Management
        "FuelTankers",
        "TankDailyStocks",
        // Salary & Payroll
        "DsmSalaryHistories",
        "DsmSalaryPayments"
        // Dynamic Configurations (TankDefinitions, CollectionTypes, AppFeatureSettings, PaymentCollectionItems synced via Settings & PaymentCollections)
    };

    // ── FK Configuration ──────────────────────────────────────────────
    // Maps child table FK properties to the parent table name.
    // Used during both push (local int → parent GUID) and pull (parent GUID → local int).
    private record FkMapping(string FkProperty, string ReferencedTable);
    private record TableSyncConfig(string TableName, FkMapping[] ForeignKeys);

    /// <summary>
    /// Tables ordered by dependency (parents before children).
    /// Users are excluded — each machine manages its own user accounts via seed data.
    /// </summary>
    private static readonly TableSyncConfig[] PullTableOrder = new[]
    {
        new TableSyncConfig("SyncChangeLogs", Array.Empty<FkMapping>()),
        new TableSyncConfig("Settings", Array.Empty<FkMapping>()),
        new TableSyncConfig("PumpMappings", Array.Empty<FkMapping>()),
        new TableSyncConfig("DsmProfiles", Array.Empty<FkMapping>()),
        new TableSyncConfig("DsmUsers", Array.Empty<FkMapping>()),
        new TableSyncConfig("DsmDevices", new[] { new FkMapping("DsmUserId", "DsmUsers") }),
        new TableSyncConfig("DsmPumpAssignments", new[] { new FkMapping("DsmUserId", "DsmUsers") }),
        new TableSyncConfig("DsmAttendance", new[] { new FkMapping("DsmUserId", "DsmUsers") }),
        new TableSyncConfig("Creditors", Array.Empty<FkMapping>()),
        new TableSyncConfig("DebtorVehicles", new[] { new FkMapping("CreditorId", "Creditors") }),
        new TableSyncConfig("OpeningBalances", new[] { new FkMapping("CreditorId", "Creditors") }),
        new TableSyncConfig("ProductMasters", Array.Empty<FkMapping>()),
        new TableSyncConfig("Shifts", Array.Empty<FkMapping>()),
        new TableSyncConfig("AgsShiftImports", Array.Empty<FkMapping>()),
        new TableSyncConfig("AgsDailySummaries", Array.Empty<FkMapping>()),
        new TableSyncConfig("CreditorRepayments", Array.Empty<FkMapping>()),
        new TableSyncConfig("OilDefInventories", new[] { new FkMapping("ProductId", "ProductMasters") }),
        new TableSyncConfig("OilDefPurchases", new[] { new FkMapping("ProductId", "ProductMasters") }),
        new TableSyncConfig("OilDefDailyLogs", new[] {
            new FkMapping("ProductId", "ProductMasters"),
            new FkMapping("ShiftId", "Shifts")
        }),
        new TableSyncConfig("ShiftOtherCash", new[] { new FkMapping("ShiftId", "Shifts") }),
        new TableSyncConfig("ShiftFuelRates", new[] { new FkMapping("ShiftId", "Shifts") }),
        new TableSyncConfig("DsmEntries", new[] { new FkMapping("ShiftId", "Shifts"), new FkMapping("ReconciledToPumpId", "DsmEntries") }),
        new TableSyncConfig("DsmApprovalAudits", Array.Empty<FkMapping>()),
        new TableSyncConfig("NozzleReadings", new[] { new FkMapping("DsmEntryId", "DsmEntries") }),
        new TableSyncConfig("PaymentCollections", new[] { new FkMapping("DsmEntryId", "DsmEntries") }),
        new TableSyncConfig("DebitEntries", new[] { new FkMapping("DsmEntryId", "DsmEntries") }),
        new TableSyncConfig("TestingEntries", new[] { new FkMapping("DsmEntryId", "DsmEntries") }),
        new TableSyncConfig("Expenses", new[] { new FkMapping("DsmEntryId", "DsmEntries"), new FkMapping("ShiftId", "Shifts") }),
        new TableSyncConfig("CashDenominations", new[] { new FkMapping("DsmEntryId", "DsmEntries") }),
        new TableSyncConfig("AgsNozzleReadings", new[] { new FkMapping("AgsShiftImportId", "AgsShiftImports") }),
        new TableSyncConfig("AgsTankStocks", new[] { new FkMapping("AgsShiftImportId", "AgsShiftImports") }),
        // New tables from P3_shin_nvl
        new TableSyncConfig("AuditLogs", Array.Empty<FkMapping>()),
        new TableSyncConfig("DayLocks", Array.Empty<FkMapping>()),
        new TableSyncConfig("PumpExpenses", Array.Empty<FkMapping>()),
        new TableSyncConfig("ExpenseCategories", Array.Empty<FkMapping>()),
        new TableSyncConfig("PumpExpenseCategoryItems", new[] {
            new FkMapping("PumpExpenseId", "PumpExpenses"),
            new FkMapping("CategoryId", "ExpenseCategories")
        }),
        new TableSyncConfig("DsmSalaryAdjustments", Array.Empty<FkMapping>()),
        new TableSyncConfig("DsmPersonalDebtors", new[] { new FkMapping("DsmEntryId", "DsmEntries") }),
        new TableSyncConfig("DsmPersonalDebtorRepayments", new[] { 
            new FkMapping("DsmPersonalDebtorId", "DsmPersonalDebtors"), 
            new FkMapping("ShiftId", "Shifts") 
        }),
        new TableSyncConfig("PettyCashTransactions", new[] {
            new FkMapping("ShiftExpenseId", "Expenses")
        }),
        new TableSyncConfig("KhandharePetroleumEntries", new[] {
            new FkMapping("DsmEntryId", "DsmEntries")
        }),
        new TableSyncConfig("FuelTankers", Array.Empty<FkMapping>()),
        new TableSyncConfig("TankDailyStocks", new[] { new FkMapping("ShiftId", "Shifts") }),
        new TableSyncConfig("DsmSalaryHistories", new[] { new FkMapping("DsmProfileId", "DsmProfiles") }),
        new TableSyncConfig("DsmSalaryPayments", new[] { new FkMapping("DsmProfileId", "DsmProfiles") })
    };

    /// <summary>
    /// Lookup from table name → FK config, used during push to translate FKs.
    /// </summary>
    private static readonly Dictionary<string, FkMapping[]> FkConfigByTable =
        PullTableOrder.ToDictionary(t => t.TableName, t => t.ForeignKeys);

    public SyncEngine(IServiceProvider serviceProvider)
        : this(serviceProvider, new SupabaseHttpClient())
    {
    }

    public SyncEngine(IServiceProvider serviceProvider, SupabaseHttpClient httpClient)
    {
        _serviceProvider = serviceProvider;
        _configService = serviceProvider.GetRequiredService<SyncConfigService>();
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _pairingService = serviceProvider.GetService<StationPairingService>()
            ?? new StationPairingService(_configService, _httpClient);
    }

    public void Start()
    {
        _logger.Information("Starting background sync engine...");
        _isStopped = false;
        if (!_networkSubscribed)
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            _networkSubscribed = true;
        }
        _syncTimer?.Dispose();
        _syncTimer = new Timer(async _ => await OnTimerTickAsync(), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    public void Stop()
    {
        _logger.Information("Stopping background sync engine...");
        _isStopped = true;
        if (_networkSubscribed)
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _networkSubscribed = false;
        }
        CancelActiveSyncCycleHttp();
        _syncTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _syncTimer?.Dispose();
        _syncTimer = null;
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            _ = HandleConnectivityRestoredAsync();
        }
    }

    /// <summary>
    /// Automatically triggers an immediate sync cycle when connectivity returns while offline or when pending changes exist.
    /// </summary>
    public async Task HandleConnectivityRestoredAsync()
    {
        if (_isStopped || _isDisposed || IsSaveInProgress || _isSyncing) return;
        try
        {
            bool shouldTrigger = !CurrentStatus.IsConnected
                || await GetPendingCountAsync().ConfigureAwait(false) > 0
                || await HasPendingOfflineDsmUsersAsync().ConfigureAwait(false);
            if (shouldTrigger)
            {
                _logger.Information("Network connectivity restored; triggering immediate auto-sync cycle.");
                await RunSyncCycleAsync(forcePull: false, waitForLock: false).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Reconnect auto-sync attempt deferred cleanly");
        }
    }

    private void CancelActiveSyncCycleHttp()
    {
        lock (_activeSyncCycleCtsLock)
        {
            try
            {
                _activeSyncCycleCts?.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        Stop();
        _syncLock.Dispose();
    }

    /// <summary>
    /// Synchronously checks/updates AsyncLocal save depth in caller ExecutionContext
    /// so nested save calls never deadlock, while awaiting active sync completion only at the outermost scope.
    /// </summary>
    public Task<IAsyncDisposable> BeginSaveScopeAsync(CancellationToken cancellationToken = default)
        => BeginSaveScopeAsync(cancellationToken, preemptInFlightSyncHttp: false);

    public Task<IAsyncDisposable> BeginSaveScopeAsync(CancellationToken cancellationToken, bool preemptInFlightSyncHttp)
    {
        var currentFlow = _saveFlowState.Value;
        if (currentFlow != null && currentFlow.Depth > 0)
        {
            currentFlow.Depth++;
            return Task.FromResult<IAsyncDisposable>(new NestedSaveScopeHandle(currentFlow));
        }

        var state = new SaveFlowState();
        _saveFlowState.Value = state;
        return EnterOuterSaveScopeAsync(state, cancellationToken, preemptInFlightSyncHttp);
    }

    private async Task<IAsyncDisposable> EnterOuterSaveScopeAsync(SaveFlowState state, CancellationToken cancellationToken, bool preemptInFlightSyncHttp)
    {
        IncrementActiveSaveCount();
        Interlocked.Increment(ref _priorityWaiterCount);
        try
        {
            bool acquired;
            try
            {
                if (preemptInFlightSyncHttp)
                {
                    // Short drain wait first; if background sync is stalled on an offline/slow HTTP call,
                    // cancel its in-flight HTTP wait immediately so local SQLite saves never hang or fail.
                    acquired = await _syncLock.WaitAsync(SavePreemptWaitTimeout, cancellationToken).ConfigureAwait(false);
                    if (!acquired)
                    {
                        CancelActiveSyncCycleHttp();
                        acquired = await _syncLock.WaitAsync(SaveCoordinationTimeout, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    acquired = await _syncLock.WaitAsync(SaveCoordinationTimeout, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _priorityWaiterCount);
            }
            if (!acquired)
            {
                throw new TimeoutException($"Timed out after {SaveCoordinationTimeout.TotalSeconds:0}s waiting for active synchronization to complete before saving.");
            }

            try
            {
                // Releasing immediately proves in-flight sync finished cleanly while _activeSaveCount > 0 blocks new sync cycles.
                _syncLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Engine disposed cleanly while exiting wait
            }

            state.Depth = 1;
            return new OuterSaveScopeHandle(this, state);
        }
        catch
        {
            state.Depth = 0;
            _saveFlowState.Value = null;
            DecrementActiveSaveCount();
            throw;
        }
    }

    private void IncrementActiveSaveCount()
    {
        lock (_saveDrainLock)
        {
            _activeSaveCount++;
            if (_activeSaveCount == 1 && _savesDrainedTcs.Task.IsCompleted)
            {
                _savesDrainedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void DecrementActiveSaveCount()
    {
        lock (_saveDrainLock)
        {
            if (_activeSaveCount > 0)
                _activeSaveCount--;

            if (_activeSaveCount == 0)
            {
                _savesDrainedTcs.TrySetResult(true);
            }
        }
    }

    private async Task<bool> WaitForActiveSavesToDrainAsync(TimeSpan timeout)
    {
        Task drainTask;
        lock (_saveDrainLock)
        {
            if (_activeSaveCount == 0)
                return true;
            drainTask = _savesDrainedTcs.Task;
        }

        var completed = await Task.WhenAny(drainTask, Task.Delay(timeout));
        return completed == drainTask;
    }

    public async Task<int> GetPendingCountAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            return await GetSyncedTablesPendingCountAsync(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get pending sync count");
            return 0;
        }
    }

    private static async Task<int> GetSyncedTablesPendingCountAsync(FuelProDbContext context)
    {
        var pendingTableNames = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => !l.IsSynced && !l.NeedsReview)
            .Select(l => l.TableName)
            .ToListAsync()
            .ConfigureAwait(false);
        return pendingTableNames.Count(t => SyncedTables.Contains(t));
    }

    public async Task<int> GetNeedsReviewCountAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            var names = await context.SyncChangeLogs
                .AsNoTracking()
                .Where(l => !l.IsSynced && l.NeedsReview)
                .Select(l => l.TableName)
                .ToListAsync()
                .ConfigureAwait(false);
            return names.Count(t => SyncedTables.Contains(t));
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to get needs-review sync count");
            return 0;
        }
    }

    public async Task<List<SyncChangeLog>> GetNeedsReviewLogsAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
        return await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => !l.IsSynced && l.NeedsReview)
            .OrderByDescending(l => l.Id)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    internal static SyncIdMapping? SelectStationScopedSettingsMapping(
        IEnumerable<SyncIdMapping> mappings,
        int localSettingId,
        string? stationId,
        IReadOnlyCollection<SyncChangeLog>? settingsChangeLogs = null) =>
        SelectStationScopedMapping(mappings, "Settings", localSettingId, stationId, settingsChangeLogs);

    /// <summary>
    /// Selects the <see cref="SyncIdMapping"/> for (<paramref name="tableName"/>, <paramref name="localId"/>)
    /// scoped to <paramref name="stationId"/>, only falling back to legacy <c>StationId == null</c>
    /// mappings when they are not provably owned by a different synced station.
    /// </summary>
    public static SyncIdMapping? SelectStationScopedMapping(
        IEnumerable<SyncIdMapping> mappings,
        string tableName,
        int localId,
        string? stationId,
        IReadOnlyCollection<SyncChangeLog>? changeLogs = null)
    {
        var list = mappings
            .Where(m => string.Equals(m.TableName, tableName, StringComparison.OrdinalIgnoreCase)
                        && m.LocalId == localId
                        && !string.IsNullOrWhiteSpace(m.RemoteGuid))
            .OrderBy(m => m.Id)
            .ToList();
        if (list.Count == 0) return null;

        var normStation = (stationId ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(normStation))
        {
            var exact = list.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.StationId) &&
                string.Equals(m.StationId.Trim(), normStation, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }

        // Fall back to legacy null/empty StationId mappings only if not provably owned by another synced station.
        foreach (var legacy in list.Where(m => string.IsNullOrWhiteSpace(m.StationId)))
        {
            if (changeLogs != null && !string.IsNullOrEmpty(normStation))
            {
                bool ownedByDifferentStation = IsLegacyMappingOwnedByDifferentStation(
                    legacy, normStation, changeLogs);
                if (ownedByDifferentStation)
                {
                    continue;
                }
            }

            return legacy;
        }

        return string.IsNullOrEmpty(normStation) ? list[0] : null;
    }

    /// <summary>
    /// Selects <see cref="SyncIdMapping"/> rows to remove during deletion cleanup strictly scoped
    /// to <paramref name="activeStationId"/>. Never removes mappings explicitly belonging to another station
    /// or legacy null-StationId mappings owned by another station or mapping a different SyncGuid.
    /// </summary>
    public static List<SyncIdMapping> SelectStationOwnedMappingsForRemoval(
        IEnumerable<SyncIdMapping> mappings,
        string tableName,
        int localId,
        string? targetRecordGuid,
        string? activeStationId,
        IReadOnlyCollection<SyncChangeLog>? changeLogs = null)
    {
        var normStation = (activeStationId ?? string.Empty).Trim();
        var normGuid = (targetRecordGuid ?? string.Empty).Trim();
        var result = new List<SyncIdMapping>();

        foreach (var mapping in mappings)
        {
            if (!string.Equals(mapping.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                continue;

            bool idMatch = mapping.LocalId == localId;
            bool guidMatch = !string.IsNullOrEmpty(normGuid) &&
                string.Equals((mapping.RemoteGuid ?? string.Empty).Trim(), normGuid, StringComparison.OrdinalIgnoreCase);
            if (!idMatch && !guidMatch)
                continue;

            if (!string.IsNullOrWhiteSpace(mapping.StationId))
            {
                if (!string.IsNullOrEmpty(normStation) &&
                    string.Equals(mapping.StationId.Trim(), normStation, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(mapping);
                }
                continue;
            }

            if (IsLegacyMappingOwnedByDifferentStation(mapping, normStation, changeLogs))
                continue;

            if (!string.IsNullOrEmpty(normGuid) &&
                !string.Equals((mapping.RemoteGuid ?? string.Empty).Trim(), normGuid, StringComparison.OrdinalIgnoreCase))
                continue;

            result.Add(mapping);
        }

        return result;
    }

    public static bool IsLegacyMappingOwnedByDifferentStation(
        SyncIdMapping mapping,
        string? activeStationId,
        IReadOnlyCollection<SyncChangeLog>? changeLogs)
    {
        var normStation = (activeStationId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normStation) || changeLogs == null || changeLogs.Count == 0)
            return false;

        if (!string.IsNullOrWhiteSpace(mapping.StationId))
        {
            return !string.Equals(mapping.StationId.Trim(), normStation, StringComparison.OrdinalIgnoreCase);
        }

        var remoteGuid = (mapping.RemoteGuid ?? string.Empty).Trim();
        return changeLogs.Any(l =>
            string.Equals(l.TableName, mapping.TableName, StringComparison.OrdinalIgnoreCase) &&
            l.RecordId == mapping.LocalId &&
            l.IsSynced &&
            !string.IsNullOrWhiteSpace(l.StationId) &&
            !string.Equals(l.StationId.Trim(), normStation, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(l.RecordGuid) ||
             string.Equals(l.RecordGuid.Trim(), remoteGuid, StringComparison.OrdinalIgnoreCase)));
    }

    public static async Task<bool> EnsureStartupSettingsSyncQueuedAsync(FuelProDbContext context, SyncSettings settings)
    {
        var settingEntity = await context.Settings.FirstOrDefaultAsync();
        if (settingEntity == null) return false;

        var stationId = (settings.StationId ?? string.Empty).Trim();
        var stationLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => l.TableName == "Settings")
            .ToListAsync();

        var settingLogged = stationLogs.Any(l =>
            string.Equals((l.StationId ?? string.Empty).Trim(), stationId, StringComparison.OrdinalIgnoreCase));
        if (settingLogged)
        {
            return false;
        }

        var existingSettingsMappings = await context.SyncIdMappings
            .Where(m => m.TableName == "Settings")
            .OrderBy(m => m.Id)
            .ToListAsync();

        var matchedMapping = SelectStationScopedSettingsMapping(
            existingSettingsMappings, settingEntity.SettingId, stationId, stationLogs);

        string recordGuid;
        if (matchedMapping != null && !string.IsNullOrWhiteSpace(matchedMapping.RemoteGuid))
        {
            recordGuid = matchedMapping.RemoteGuid;
            if (string.IsNullOrWhiteSpace(matchedMapping.StationId) && !string.IsNullOrEmpty(stationId))
            {
                matchedMapping.StationId = stationId;
            }
        }
        else
        {
            recordGuid = Guid.NewGuid().ToString();
            context.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "Settings",
                RemoteGuid = recordGuid,
                LocalId = settingEntity.SettingId,
                StationId = string.IsNullOrEmpty(stationId) ? null : stationId
            });
        }

        context.SyncChangeLogs.Add(new SyncChangeLog
        {
            TableName = "Settings",
            RecordId = settingEntity.SettingId,
            Operation = "INSERT",
            CreatedAt = DateTime.Now,
            IsSynced = false,
            SyncGuid = Guid.NewGuid().ToString(),
            RecordGuid = recordGuid,
            StationId = settings.StationId,
            MachineId = settings.MachineId
        });

        await context.SaveChangesAsync();
        Log.Information("Queued Settings for sync to Supabase under station {StationId}", settings.StationId);
        return true;
    }

    private static Dictionary<string, Dictionary<int, string>> BuildStationScopedLocalToGuid(
        IEnumerable<SyncIdMapping> allMappings,
        string? stationId,
        IReadOnlyCollection<SyncChangeLog>? changeLogs = null)
    {
        var map = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var tableGroup in allMappings.GroupBy(m => m.TableName, StringComparer.OrdinalIgnoreCase))
        {
            var tableName = tableGroup.Key;
            var tableList = tableGroup.ToList();
            foreach (var localId in tableList.Select(m => m.LocalId).Distinct())
            {
                var scoped = SelectStationScopedMapping(tableList, tableName, localId, stationId, changeLogs);
                if (scoped != null)
                {
                    if (!map.ContainsKey(tableName))
                        map[tableName] = new Dictionary<int, string>();
                    map[tableName][localId] = scoped.RemoteGuid;
                }
            }
        }

        return map;
    }

    private static Dictionary<string, Dictionary<string, int>> BuildStationScopedGuidToLocal(
        IEnumerable<SyncIdMapping> allMappings,
        string? stationId,
        IReadOnlyCollection<SyncChangeLog>? changeLogs = null)
    {
        var map = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var normStation = (stationId ?? string.Empty).Trim();

        foreach (var m in allMappings)
        {
            if (IsLegacyMappingOwnedByDifferentStation(m, normStation, changeLogs))
                continue;

            if (!map.ContainsKey(m.TableName))
                map[m.TableName] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            map[m.TableName][m.RemoteGuid] = m.LocalId;
        }

        return map;
    }

    private bool TryGetActiveConflictCooldown(
        string tableName,
        int recordId,
        string stationId,
        string syncGuid,
        long opLogId,
        DateTime localAuthorityUtc,
        DateTime utcNow,
        out DeferredConflictState state)
    {
        if (_deferredConflictCooldowns.TryGetValue((tableName, recordId), out state!))
        {
            if (utcNow < state.NextRetryUtc
                && string.Equals(state.StationId, stationId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(state.SyncGuid, syncGuid, StringComparison.OrdinalIgnoreCase)
                && opLogId <= state.MaxLogId
                && state.LocalAuthorityUtc == localAuthorityUtc)
            {
                return true;
            }
        }

        return false;
    }

    private void RecordDeferredConflictCooldown(
        string tableName,
        int recordId,
        string stationId,
        string syncGuid,
        long maxLogId,
        DateTime localAuthorityUtc,
        DateTime? remoteUpdatedAtUtc,
        string errorMessage,
        DateTime utcNow)
    {
        var key = (tableName, recordId);
        var nextRetryUtc = utcNow.Add(_conflictRetryCooldown);
        _deferredConflictCooldowns[key] = new DeferredConflictState(
            stationId,
            syncGuid,
            maxLogId,
            localAuthorityUtc,
            remoteUpdatedAtUtc,
            errorMessage,
            nextRetryUtc);
    }

    private void InvalidateConflictCooldownIfRemoteChanged(string tableName, int recordId, DateTime? remoteUpdatedAtUtc)
    {
        if (_deferredConflictCooldowns.TryGetValue((tableName, recordId), out var state))
        {
            if (state.RemoteUpdatedAtUtc != remoteUpdatedAtUtc)
            {
                _deferredConflictCooldowns.TryRemove((tableName, recordId), out _);
            }
        }
    }

    private bool TryGetActiveTransientBackoff(string tableName, string stationId, DateTime utcNow, out TransientBackoffState state)
    {
        if (_transientTableBackoffs.TryGetValue(tableName, out state!))
        {
            if (utcNow < state.NextRetryUtc &&
                string.Equals(state.StationId, stationId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private TimeSpan RecordTransientTableBackoff(
        string tableName,
        string stationId,
        int statusCode,
        string errorMessage,
        DateTime utcNow,
        HttpResponseMessage? response = null)
    {
        int failures = 1;
        if (_transientTableBackoffs.TryGetValue(tableName, out var prev) &&
            string.Equals(prev.StationId, stationId, StringComparison.OrdinalIgnoreCase))
        {
            failures = prev.ConsecutiveFailures + 1;
        }

        TimeSpan delay;
        if (response?.Headers?.RetryAfter?.Delta is { } retryDelta && retryDelta > TimeSpan.Zero)
        {
            delay = retryDelta > MaxTransientRetryDelay ? MaxTransientRetryDelay : retryDelta;
        }
        else if (response?.Headers?.RetryAfter?.Date is { } retryDate && retryDate.UtcDateTime > utcNow)
        {
            var delta = retryDate.UtcDateTime - utcNow;
            delay = delta > MaxTransientRetryDelay ? MaxTransientRetryDelay : delta;
        }
        else
        {
            var factor = Math.Pow(2, Math.Min(6, failures - 1));
            var baseMs = _transientRetryBaseDelay.TotalMilliseconds * factor;
            var cappedMs = Math.Min(MaxTransientRetryDelay.TotalMilliseconds, baseMs);
            var jitterMs = cappedMs > 0 ? Random.Shared.NextDouble() * (cappedMs * 0.25) : 0;
            delay = TimeSpan.FromMilliseconds(cappedMs + jitterMs);
        }

        _transientTableBackoffs[tableName] = new TransientBackoffState(
            stationId,
            failures,
            utcNow.Add(delay),
            errorMessage,
            statusCode);

        return delay;
    }

    private async Task<HttpResponseMessage> SendUpsertBatchWithMissingColumnRetryAsync(
        string tableName,
        List<Dictionary<string, object?>> payloadBatch)
    {
        foreach (var r in payloadBatch)
        {
            StripKnownMissingColumns(tableName, r);
        }

        var payloadJson = JsonConvert.SerializeObject(payloadBatch);
        var resp = await _httpClient.SendRequestAsync(HttpMethod.Post, tableName, payloadJson, isUpsert: true, onConflict: "SyncGuid").ConfigureAwait(false);

        while (!resp.IsSuccessStatusCode && resp.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            var errorStr = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (IsMissingReconciledToPumpGuidColumnError(tableName, errorStr))
            {
                // Never silently strip ReconciledToPumpGuid or loop-retry when Supabase lacks the column.
                break;
            }
            var colMatch = System.Text.RegularExpressions.Regex.Match(errorStr, @"Could not find the '([^']+)' column");
            if (colMatch.Success)
            {
                var missingCol = colMatch.Groups[1].Value;
                if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(missingCol, "ReconciledToPumpGuid", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                RecordKnownMissingColumn(tableName, missingCol);
                _logger.Warning("Supabase table {Table} is missing column '{Col}'. Stripping and retrying push...", tableName, missingCol);
                foreach (var r in payloadBatch)
                {
                    r.Remove(missingCol);
                }
                payloadJson = JsonConvert.SerializeObject(payloadBatch);
                resp = await _httpClient.SendRequestAsync(HttpMethod.Post, tableName, payloadJson, isUpsert: true, onConflict: "SyncGuid").ConfigureAwait(false);
            }
            else
            {
                break;
            }
        }

        return resp;
    }

    private static bool IsTransientHttpStatus(System.Net.HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return code == 429 || code == 408 || code >= 500;
    }

    private static bool IsSchemaOrAuthWideFailure(System.Net.HttpStatusCode statusCode, string error)
    {
        if (statusCode == System.Net.HttpStatusCode.Unauthorized ||
            statusCode == System.Net.HttpStatusCode.Forbidden ||
            statusCode == System.Net.HttpStatusCode.NotFound)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(error))
            return false;

        return error.Contains("PGRST205", StringComparison.OrdinalIgnoreCase)
            || error.Contains("PGRST204", StringComparison.OrdinalIgnoreCase)
            || error.Contains("PGRST200", StringComparison.OrdinalIgnoreCase)
            || error.Contains("PGRST202", StringComparison.OrdinalIgnoreCase)
            || error.Contains("\"42703\"", StringComparison.OrdinalIgnoreCase)
            || IsMissingReconciledToPumpGuidColumnError("DsmEntries", error)
            || error.Contains("\"42P01\"", StringComparison.OrdinalIgnoreCase)
            || error.Contains("\"42501\"", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Could not find the table", StringComparison.OrdinalIgnoreCase)
            || error.Contains("row-level security", StringComparison.OrdinalIgnoreCase)
            || error.Contains("permission denied", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRecordLevelConflictOrDataError(System.Net.HttpStatusCode statusCode, string error)
    {
        if (statusCode == System.Net.HttpStatusCode.Conflict ||
            error.Contains("duplicate key", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("23505", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (statusCode == System.Net.HttpStatusCode.BadRequest ||
            statusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            return !IsSchemaOrAuthWideFailure(statusCode, error);
        }

        return error.Contains("23503", StringComparison.OrdinalIgnoreCase)
            || error.Contains("23502", StringComparison.OrdinalIgnoreCase)
            || error.Contains("23514", StringComparison.OrdinalIgnoreCase)
            || error.Contains("22P02", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingReconciledToPumpGuidColumnError(string tableName, string error)
    {
        if (!string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(error))
            return false;

        bool isMissingColCode = error.Contains("42703", StringComparison.OrdinalIgnoreCase)
            || error.Contains("PGRST204", StringComparison.OrdinalIgnoreCase);
        return isMissingColCode && error.Contains("ReconciledToPumpGuid", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDsmSlavePayload(Dictionary<string, object?> row)
    {
        if (TryGetDictValue(row, "ReconciledToPumpGuid", out var rg) && rg != null && !string.IsNullOrWhiteSpace(rg.ToString()))
            return true;

        if (TryGetDictValue(row, "ReconciledToPumpId", out var ri) && ri != null)
        {
            var raw = ri.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(raw) && !string.Equals(raw, "0", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static async Task<int?> ResolveUniqueLocalPrimaryDsmEntryIdAsync(
        FuelProDbContext context,
        int? localShiftId,
        string? dsmName)
    {
        var trimmedName = dsmName?.Trim() ?? string.Empty;
        if (!localShiftId.HasValue || localShiftId.Value <= 0 || string.IsNullOrEmpty(trimmedName))
            return null;

        var matchingIds = await context.DsmEntries
            .AsNoTracking()
            .Where(e => e.ShiftId == localShiftId.Value
                        && e.ReconciledToPumpId == null
                        && e.DsmName.Trim().ToLower() == trimmedName.ToLower())
            .Select(e => e.DsmEntryId)
            .ToListAsync()
            .ConfigureAwait(false);

        foreach (var local in context.DsmEntries.Local)
        {
            if (local.ShiftId == localShiftId.Value
                && local.ReconciledToPumpId == null
                && local.DsmEntryId > 0
                && string.Equals((local.DsmName ?? string.Empty).Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)
                && !matchingIds.Contains(local.DsmEntryId))
            {
                matchingIds.Add(local.DsmEntryId);
            }
        }

        return matchingIds.Count == 1 ? matchingIds[0] : null;
    }

    private static async Task<bool> ValidateResolvedPrimaryDsmEntryAsync(
        FuelProDbContext context,
        int primaryLocalId,
        int? slaveShiftId,
        string? slaveDsmName)
    {
        if (primaryLocalId <= 0)
            return false;

        var primary = context.DsmEntries.Local.FirstOrDefault(e => e.DsmEntryId == primaryLocalId)
            ?? await context.DsmEntries.AsNoTracking()
                .FirstOrDefaultAsync(e => e.DsmEntryId == primaryLocalId)
                .ConfigureAwait(false);
        if (primary == null || primary.ReconciledToPumpId.HasValue)
            return false;

        if (slaveShiftId.HasValue && slaveShiftId.Value > 0 && primary.ShiftId != slaveShiftId.Value)
            return false;

        var trimmedSlaveName = (slaveDsmName ?? string.Empty).Trim();
        var trimmedPrimaryName = (primary.DsmName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(trimmedSlaveName) &&
            !string.Equals(trimmedPrimaryName, trimmedSlaveName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private async Task<bool> IsIncomingNozzleReadingPumpCompatibleAsync(
        FuelProDbContext context,
        Dictionary<string, object?> dict,
        string remoteGuid,
        Dictionary<string, int> tableMap)
    {
        if (!TryGetDictValue(dict, "DsmEntryId", out var dsmObj) || dsmObj == null ||
            !int.TryParse(dsmObj.ToString(), out var localDsmEntryId) || localDsmEntryId <= 0)
        {
            return true;
        }

        int nozzleNumber = 0;
        if (TryGetDictValue(dict, "NozzleNumber", out var nrObj) && nrObj != null)
        {
            int.TryParse(nrObj.ToString(), out nozzleNumber);
        }
        else if (tableMap.TryGetValue(remoteGuid, out var existingNrId))
        {
            var existingNr = context.NozzleReadings.Local.FirstOrDefault(n => n.NozzleReadingId == existingNrId)
                ?? await context.NozzleReadings.AsNoTracking().FirstOrDefaultAsync(n => n.NozzleReadingId == existingNrId).ConfigureAwait(false);
            if (existingNr != null)
                nozzleNumber = existingNr.NozzleNumber;
        }

        if (nozzleNumber <= 0)
            return true;

        var parentEntry = context.DsmEntries.Local.FirstOrDefault(e => e.DsmEntryId == localDsmEntryId)
            ?? await context.DsmEntries.AsNoTracking()
                .Include(e => e.Shift)
                .FirstOrDefaultAsync(e => e.DsmEntryId == localDsmEntryId)
                .ConfigureAwait(false);
        if (parentEntry == null)
            return true;

        DateTime? shiftDate = parentEntry.Shift?.ShiftDate;
        if (!shiftDate.HasValue && parentEntry.ShiftId > 0)
        {
            var shift = context.Shifts.Local.FirstOrDefault(s => s.ShiftId == parentEntry.ShiftId)
                ?? await context.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.ShiftId == parentEntry.ShiftId).ConfigureAwait(false);
            shiftDate = shift?.ShiftDate;
        }

        // Use this database's own PumpMappings as authoritative station pump-nozzle ownership
        // (avoiding cross-test / cross-layout false positives from static PumpConfiguration defaults).
        int mappedPumpId = 0;
        if (shiftDate.HasValue && shiftDate.Value.Date < FuelPro.Core.Common.PumpConfiguration.Legacy22PumpCutoffDate)
        {
            mappedPumpId = FuelPro.Core.Common.PumpConfiguration.GetPumpIdForNozzle(nozzleNumber, shiftDate);
        }
        else
        {
            var dbMappings = await context.PumpMappings.AsNoTracking()
                .Where(m => m.NozzleNumber == nozzleNumber)
                .Select(m => new { m.PumpId, m.IsActive })
                .ToListAsync()
                .ConfigureAwait(false);
            if (dbMappings.Count == 0)
            {
                bool anyDbMappings = await context.PumpMappings.AsNoTracking().AnyAsync().ConfigureAwait(false);
                if (!anyDbMappings)
                    return true;
            }
            else
            {
                var activeMatch = dbMappings.FirstOrDefault(m => m.IsActive) ?? dbMappings[0];
                mappedPumpId = activeMatch.PumpId;
            }
        }

        if (mappedPumpId <= 0)
            return true;

        var allowedPumps = new HashSet<int>();
        if (parentEntry.PumpId > 0) allowedPumps.Add(parentEntry.PumpId);
        foreach (var cp in parentEntry.GetEffectiveConnectedPumpIds())
        {
            if (cp > 0) allowedPumps.Add(cp);
        }

        if (parentEntry.ReconciledToPumpId == null)
        {
            var slavePumps = await context.DsmEntries.AsNoTracking()
                .Where(s => s.ShiftId == parentEntry.ShiftId && s.ReconciledToPumpId == parentEntry.DsmEntryId)
                .Select(s => s.PumpId)
                .ToListAsync()
                .ConfigureAwait(false);
            foreach (var sp in slavePumps)
            {
                if (sp > 0) allowedPumps.Add(sp);
            }
        }

        if (allowedPumps.Count == 0 || allowedPumps.Contains(mappedPumpId))
            return true;

        if (_loggedDeferralKeys.Add($"pull-nr-foreign-pump:{remoteGuid}:{localDsmEntryId}:{nozzleNumber}"))
        {
            _logger.Warning(
                "Pull: Blocked foreign-pump NozzleReading SyncGuid={Guid} (Nozzle {NozzleNo}, physical Pump {NozzlePump}) from attaching to DsmEntry LocalId={EntryId} (Pump {EntryPump}, AllowedPumps=[{Allowed}]).",
                remoteGuid, nozzleNumber, mappedPumpId, localDsmEntryId, parentEntry.PumpId, string.Join(",", allowedPumps));
        }

        return false;
    }

    private static bool IsForeignKeyViolationError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;

        return error.Contains("\"23503\"", StringComparison.OrdinalIgnoreCase)
            || error.Contains("violates foreign key constraint", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsTableKnownAbsentRemote(string? baseUrl, string tableName)
    {
        var normUrl = (baseUrl ?? string.Empty).TrimEnd('/');
        lock (_schemaCacheLock)
        {
            if (!string.Equals(_absentRemoteTablesBaseUrl, normUrl, StringComparison.OrdinalIgnoreCase))
            {
                _absentRemoteTablesBaseUrl = normUrl;
                _absentRemoteTables.Clear();
                return false;
            }

            return _absentRemoteTables.Contains(tableName);
        }
    }

    private bool MarkTableAbsentRemote(string? baseUrl, string tableName)
    {
        var normUrl = (baseUrl ?? string.Empty).TrimEnd('/');
        lock (_schemaCacheLock)
        {
            if (!string.Equals(_absentRemoteTablesBaseUrl, normUrl, StringComparison.OrdinalIgnoreCase))
            {
                _absentRemoteTablesBaseUrl = normUrl;
                _absentRemoteTables.Clear();
            }

            return _absentRemoteTables.Add(tableName);
        }
    }

    private async Task ForceSyncSafeAsync()
    {
        try
        {
            await ForceSyncAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Background ForceSyncAsync after station snapshot push failed.");
        }
    }

    public async Task ForceSyncAsync()
    {
        if (_saveFlowState.Value?.Depth > 0)
        {
            _logger.Warning("ForceSyncAsync skipped inside an active save coordination scope to avoid re-entrant deadlock.");
            return;
        }

        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        if (!settings.SyncEnabled || string.IsNullOrEmpty(settings.SupabaseUrl) || string.IsNullOrEmpty(settings.SupabaseApiKey))
        {
            return;
        }

        _logger.Information("Force sync requested.");
        if (IsSaveInProgress)
        {
            await WaitForActiveSavesToDrainAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }

        try
        {
            await QueueAllUnsyncedHistoricalRecordsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to queue unsynced historical records during force sync.");
        }
        await RunSyncCycleAsync(forcePull: true, waitForLock: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a serialized immediate targeted push for <paramref name="tableName"/> (and its parent FKs)
    /// and verifies whether the specified local record has no remaining un-synced pending change logs or
    /// table-scoped push errors, without triggering an unrelated 45-table pull or failing on unrelated table conflicts.
    /// </summary>
    public async Task<(bool Success, string? ErrorMessage)> ForceSyncAndVerifyRecordAsync(string tableName, int localRecordId)
    {
        var detailed = await ForceSyncAndVerifyRecordDetailedAsync(tableName, localRecordId).ConfigureAwait(false);
        return (detailed.Success, detailed.Message);
    }

    /// <summary>
    /// Executes targeted verification and distinguishes confirmed remote synchronization from active-cycle
    /// lock contention, offline transport errors, and genuine push failures.
    /// </summary>
    public async Task<RecordSyncVerificationResult> ForceSyncAndVerifyRecordDetailedAsync(
        string tableName,
        int localRecordId,
        TimeSpan? lockTimeoutOverride = null)
    {
        const string LockContentionPendingMessage = "Cloud verification is still pending; automatic retry will continue.";

        if (_saveFlowState.Value?.Depth > 0)
        {
            _logger.Warning("ForceSyncAndVerifyRecordDetailedAsync skipped inside an active save coordination scope to avoid re-entrant deadlock.");
            return new RecordSyncVerificationResult(RecordSyncVerificationState.PendingLockContention, LockContentionPendingMessage);
        }

        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        if (!settings.SyncEnabled || string.IsNullOrEmpty(settings.SupabaseUrl) || string.IsNullOrEmpty(settings.SupabaseApiKey))
        {
            return new RecordSyncVerificationResult(RecordSyncVerificationState.Failed, "Cloud sync is disabled or unconfigured.");
        }

        if (string.IsNullOrWhiteSpace(settings.StationId))
        {
            return new RecordSyncVerificationResult(RecordSyncVerificationState.Failed, "Sync disabled: Station ID required.");
        }

        try
        {
            var lockTimeout = lockTimeoutOverride ?? TimeSpan.FromSeconds(20);
            if (IsSaveInProgress && !await WaitForActiveSavesToDrainAsync(lockTimeout).ConfigureAwait(false))
            {
                return new RecordSyncVerificationResult(RecordSyncVerificationState.PendingLockContention, LockContentionPendingMessage);
            }

            bool lockAcquired = await AcquireSyncLockForManualOpAsync(lockTimeout).ConfigureAwait(false);
            if (!lockAcquired)
            {
                return await EvaluateRecordStateAfterLockTimeoutAsync(tableName, localRecordId, settings, LockContentionPendingMessage).ConfigureAwait(false);
            }

            bool networkOffline = false;
            string? offlineMessage = null;
            var confirmedPushedRecords = new HashSet<(string TableName, int RecordId)>();
            _isSyncing = true;
            try
            {
                settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
                _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

                var activeStationNorm = (settings.StationId ?? string.Empty).Trim();
                if (!string.Equals(_lastActiveStationId, activeStationNorm, StringComparison.OrdinalIgnoreCase))
                {
                    _lastActiveStationId = activeStationNorm;
                    _deferredConflictCooldowns.Clear();
                }

                if (settings.MultiComputerEnabled)
                {
                    var (isAuthorized, reason) = await _pairingService.CheckDeviceAuthorizationAsync(settings.StationId!, settings.MachineId).ConfigureAwait(false);
                    if (!isAuthorized)
                    {
                        int authPending = await GetPendingCountAsync().ConfigureAwait(false);
                        UpdateStatus(settings.LastSyncTime, authPending, false, $"Access Revoked: {reason}");
                        return new RecordSyncVerificationResult(RecordSyncVerificationState.Failed, $"Access Revoked: {reason}");
                    }
                }

                var authService = _serviceProvider.GetRequiredService<AuthService>();
                bool canPushTable = !authService.IsOwner ||
                    (!string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase) &&
                     !settings.IsDeviceRevoked &&
                     !settings.RequiresReRegistration &&
                     OwnerDebtorPushTables.Contains(tableName));
                if (canPushTable)
                {
                    var targetTables = ResolveTargetTablesWithParents(tableName);
                    await PerformPushCoreAsync(settings, ignoreConflictBackoff: true, targetTables: targetTables, confirmedPushedRecords: confirmedPushedRecords).ConfigureAwait(false);
                }
            }
            catch (Exception netEx) when (netEx is HttpRequestException ||
                                          netEx is System.Net.Sockets.SocketException ||
                                          netEx is TaskCanceledException ||
                                          netEx is System.IO.IOException ||
                                          netEx.InnerException is HttpRequestException ||
                                          netEx.InnerException is System.Net.Sockets.SocketException ||
                                          netEx.InnerException is TaskCanceledException ||
                                          netEx.InnerException is System.IO.IOException)
            {
                _logger.Warning(netEx, "Targeted sync verification network failure (offline mode) for {Table} LocalId={Id}", tableName, localRecordId);
                networkOffline = true;
                int pendingCount = await GetPendingCountAsync().ConfigureAwait(false);
                offlineMessage = BuildOfflineStatusAndMessage(settings.LastSyncTime, pendingCount);
            }
            finally
            {
                _isSyncing = false;
                _syncLock.Release();
            }

            if (networkOffline)
            {
                return new RecordSyncVerificationResult(RecordSyncVerificationState.Offline, offlineMessage);
            }

            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            bool hasPending = await context.SyncChangeLogs
                .AsNoTracking()
                .AnyAsync(l => l.TableName == tableName && l.RecordId == localRecordId && !l.IsSynced)
                .ConfigureAwait(false);

            string? tablePushError = _lastPushErrorsByTable.TryGetValue(tableName, out var tableErrInfo)
                ? tableErrInfo.Message
                : null;

            if (hasPending || !string.IsNullOrWhiteSpace(tablePushError))
            {
                return new RecordSyncVerificationResult(
                    RecordSyncVerificationState.Failed,
                    !string.IsNullOrWhiteSpace(tablePushError) ? tablePushError : CurrentStatus.StatusMessage);
            }

            bool pushedInThisCall = confirmedPushedRecords.Any(r =>
                string.Equals(r.TableName, tableName, StringComparison.OrdinalIgnoreCase) && r.RecordId == localRecordId);

            if (!pushedInThisCall && !CurrentStatus.IsConnected)
            {
                return new RecordSyncVerificationResult(RecordSyncVerificationState.Offline, CurrentStatus.StatusMessage);
            }

            // If this call did not directly push the record (e.g. an earlier cycle had already marked it synced),
            // verify the exact remote record exists for this station before confirming success.

            if (!pushedInThisCall)
            {
                var remoteCheck = await VerifyRecordPresentAtRemoteStationAsync(context, tableName, localRecordId, settings).ConfigureAwait(false);
                if (remoteCheck.IsNetworkFailure)
                {
                    int pendingCount = await GetSyncedTablesPendingCountAsync(context).ConfigureAwait(false);
                    var offMsg = BuildOfflineStatusAndMessage(settings.LastSyncTime, pendingCount);
                    return new RecordSyncVerificationResult(RecordSyncVerificationState.Offline, offMsg);
                }

                if (!remoteCheck.Confirmed)
                {
                    return new RecordSyncVerificationResult(
                        RecordSyncVerificationState.PendingLockContention,
                        remoteCheck.Reason ?? LockContentionPendingMessage);
                }
            }

            return new RecordSyncVerificationResult(RecordSyncVerificationState.Synced, null);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "ForceSyncAndVerifyRecordDetailedAsync failed for {Table} LocalId={Id}", tableName, localRecordId);
            return new RecordSyncVerificationResult(RecordSyncVerificationState.Failed, ex.Message);
        }
    }

    private string BuildOfflineStatusAndMessage(DateTime lastSyncTime, int pendingCount)
    {
        var lastSyncDisplay = lastSyncTime == DateTime.MinValue
            ? "Never"
            : (lastSyncTime.Kind == DateTimeKind.Utc
                ? lastSyncTime.ToLocalTime()
                : lastSyncTime).ToString("dd MMM yyyy hh:mm tt");
        var offlineMessage = $"Offline (waiting to reconnect; {pendingCount} pending)";
        CurrentStatus.IsConnected = false;
        CurrentStatus.PendingRecords = pendingCount;
        CurrentStatus.StatusMessage = $"Offline\nPending Changes: {pendingCount}\nLast Successful Sync:\n{lastSyncDisplay}\nRetrying Automatically...";
        SyncStatusChanged?.Invoke(CurrentStatus);
        return offlineMessage;
    }

    private async Task<RecordSyncVerificationResult> EvaluateRecordStateAfterLockTimeoutAsync(
        string tableName,
        int localRecordId,
        SyncSettings settings,
        string lockContentionPendingMessage)
    {
        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

        int actualPending = await GetSyncedTablesPendingCountAsync(context).ConfigureAwait(false);
        if (actualPending != CurrentStatus.PendingRecords)
        {
            CurrentStatus.PendingRecords = actualPending;
            SyncStatusChanged?.Invoke(CurrentStatus);
        }

        string? tablePushError = _lastPushErrorsByTable.TryGetValue(tableName, out var tableErrInfo)
            ? tableErrInfo.Message
            : null;
        if (!string.IsNullOrWhiteSpace(tablePushError))
        {
            return new RecordSyncVerificationResult(RecordSyncVerificationState.Failed, tablePushError);
        }

        bool hasPending = await context.SyncChangeLogs
            .AsNoTracking()
            .AnyAsync(l => l.TableName == tableName && l.RecordId == localRecordId && !l.IsSynced)
            .ConfigureAwait(false);

        if (!hasPending)
        {
            _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
            var remoteCheck = await VerifyRecordPresentAtRemoteStationAsync(context, tableName, localRecordId, settings).ConfigureAwait(false);
            if (remoteCheck.IsNetworkFailure)
            {
                var offMsg = BuildOfflineStatusAndMessage(settings.LastSyncTime, actualPending);
                return new RecordSyncVerificationResult(RecordSyncVerificationState.Offline, offMsg);
            }

            if (remoteCheck.Confirmed)
            {
                return new RecordSyncVerificationResult(RecordSyncVerificationState.Synced, null);
            }
        }

        return new RecordSyncVerificationResult(RecordSyncVerificationState.PendingLockContention, lockContentionPendingMessage);
    }

    private async Task<(bool Confirmed, bool IsNetworkFailure, string? Reason)> VerifyRecordPresentAtRemoteStationAsync(
        FuelProDbContext context,
        string tableName,
        int localRecordId,
        SyncSettings settings)
    {
        var activeStation = (settings.StationId ?? string.Empty).Trim();
        var stationMappings = await context.SyncIdMappings
            .AsNoTracking()
            .Where(m => m.TableName == tableName && m.LocalId == localRecordId)
            .ToListAsync()
            .ConfigureAwait(false);

        var mapping = stationMappings.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.StationId) &&
                string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase))
            ?? stationMappings.FirstOrDefault(m => string.IsNullOrWhiteSpace(m.StationId));

        if (mapping == null || string.IsNullOrWhiteSpace(mapping.RemoteGuid))
        {
            return (false, false, "Record has no remote SyncGuid mapping yet.");
        }

        var remoteGuid = mapping.RemoteGuid.Trim();
        try
        {
            var selectCols = string.Equals(tableName, "DsmPumpAssignments", StringComparison.OrdinalIgnoreCase)
                ? "SyncGuid,station_id,PumpId,ShiftType,IsActive"
                : "SyncGuid,station_id";
            var endpoint = $"{tableName}?SyncGuid=eq.{Uri.EscapeDataString(remoteGuid)}&station_id=eq.{Uri.EscapeDataString(activeStation)}&select={selectCols}&limit=1";
            var response = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (false, false, $"Cloud verification returned HTTP {(int)response.StatusCode}.");
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var rows = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);

            if (rows == null || rows.Count == 0)
            {
                return (false, false, "Assignment is not yet confirmed at the remote station.");
            }

            var row = rows[0];
            var remoteStation = TryGetDictValue(row, "station_id", out var stObj) && stObj != null ? stObj.ToString()!.Trim() : string.Empty;
            if (!string.IsNullOrWhiteSpace(remoteStation) && !string.Equals(remoteStation, activeStation, StringComparison.OrdinalIgnoreCase))
            {
                return (false, false, $"Remote record station '{remoteStation}' does not match active station '{activeStation}'.");
            }

            if (string.Equals(tableName, "DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
            {
                var localAssignment = await context.DsmPumpAssignments
                    .AsNoTracking()
                    .FirstOrDefaultAsync(a => a.DsmPumpAssignmentId == localRecordId)
                    .ConfigureAwait(false);
                if (localAssignment != null)
                {
                    if (TryGetDictValue(row, "PumpId", out var pObj) && pObj != null && Convert.ToInt32(pObj) != localAssignment.PumpId)
                        return (false, false, "Remote assignment PumpId does not match local assignment.");

                    if (TryGetDictValue(row, "ShiftType", out var sObj) && sObj != null &&
                        !string.Equals(sObj.ToString()!.Trim(), localAssignment.ShiftType.Trim(), StringComparison.OrdinalIgnoreCase))
                        return (false, false, "Remote assignment ShiftType does not match local assignment.");

                    if (TryGetDictValue(row, "IsActive", out var aObj) && aObj != null && Convert.ToBoolean(aObj) != localAssignment.IsActive)
                        return (false, false, "Remote assignment active state does not match local assignment.");
                }
            }

            return (true, false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                   ex is System.Net.Sockets.SocketException ||
                                   ex is TaskCanceledException ||
                                   ex is OperationCanceledException ||
                                   ex is System.IO.IOException ||
                                   ex.InnerException is HttpRequestException ||
                                   ex.InnerException is System.Net.Sockets.SocketException ||
                                   ex.InnerException is TaskCanceledException ||
                                   ex.InnerException is System.IO.IOException)
        {
            _logger.Warning(ex, "Network error while verifying {Table} LocalId={Id} at remote station {Station}", tableName, localRecordId, activeStation);
            return (false, true, ex.Message);
        }
    }

    private async Task<bool> AcquireSyncLockForManualOpAsync(TimeSpan? timeout = null)
    {
        var lockTimeout = timeout ?? TimeSpan.FromSeconds(20);
        const int maxGateRetries = 3;
        for (int attempt = 0; attempt < maxGateRetries; attempt++)
        {
            bool acquired;
            Interlocked.Increment(ref _priorityWaiterCount);
            try
            {
                acquired = await _syncLock.WaitAsync(lockTimeout).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _priorityWaiterCount);
            }

            if (!acquired)
            {
                _logger.Warning("Timed out waiting for sync lock during queued sync request.");
                return false;
            }

            if (!IsSaveInProgress)
            {
                return true;
            }

            _syncLock.Release();
            if (!await WaitForActiveSavesToDrainAsync(lockTimeout).ConfigureAwait(false))
            {
                _logger.Warning("Timed out waiting for active DSM save drain during queued sync retry.");
                return false;
            }
        }

        _logger.Warning("Sync deferred: active DSM save continuously in progress.");
        return false;
    }

    private static HashSet<string> ResolveTargetTablesWithParents(string tableName)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(tableName);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!set.Add(current)) continue;
            if (FkConfigByTable.TryGetValue(current, out var fks))
            {
                foreach (var fk in fks)
                {
                    queue.Enqueue(fk.ReferencedTable);
                }
            }
        }
        return set;
    }

    /// <summary>
    /// Attaches this workstation to <paramref name="newStationId"/> safely:
    /// when a fresh secondary install (no local Shifts or DsmEntries) switches away from its
    /// auto-generated temporary StationId, pulls the station's authoritative cloud state first
    /// so seeded local defaults never overwrite another computer's configured station data.
    /// </summary>
    public async Task AttachToStationAndSyncAsync(string oldStationId, string newStationId)
    {
        var trimmedNew = (newStationId ?? string.Empty).Trim();
        var trimmedOld = (oldStationId ?? string.Empty).Trim();
        var settings = await _configService.GetSettingsAsync();

        if (!string.IsNullOrWhiteSpace(trimmedOld)
            && !string.Equals(trimmedOld, trimmedNew, StringComparison.OrdinalIgnoreCase))
        {
            _deferredConflictCooldowns.Clear();
            ClearAllPushErrors();
        }

        if (!string.IsNullOrWhiteSpace(trimmedOld)
            && !string.Equals(trimmedOld, trimmedNew, StringComparison.OrdinalIgnoreCase)
            && settings.SyncEnabled
            && !string.IsNullOrEmpty(settings.SupabaseUrl)
            && !string.IsNullOrEmpty(settings.SupabaseApiKey))
        {
            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            bool hasOperationalData = await context.DsmEntries.AnyAsync() || await context.Shifts.AnyAsync();
            if (!hasOperationalData)
            {
                await context.Database.ExecuteSqlRawAsync(
                    "UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = {0} WHERE IsSynced = 0 AND StationId = {1}",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), trimmedOld);

                _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
                await PerformPullAsync(settings, forcePull: true);
            }
        }

        await QueueAllHistoricalRecordsForStationAsync(trimmedNew);
        await ForceSyncAsync();
    }

    public async Task QueueAllUnsyncedHistoricalRecordsAsync()
    {
        _logger.Information("Scanning for unsynced historical records to queue...");
        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
        var settings = await _configService.GetSettingsAsync();

        int totalQueued = 0;

        foreach (var tableName in SyncedTables)
        {
            if (tableName == "SyncChangeLogs" || tableName == "Users") continue;

            var entityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == tableName);
            if (entityType == null) continue;

            var pkProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            if (pkProp == null) continue;

            List<int> localIds;
            try
            {
                localIds = await context.Database.SqlQueryRaw<int>(
                    $"SELECT \"{pkProp.Name}\" AS \"Value\" FROM \"{tableName}\"")
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Could not query primary keys for historical sync scan on table {Table}", tableName);
                continue;
            }

            if (localIds.Count == 0) continue;

            var tableMappings = await context.SyncIdMappings
                .AsNoTracking()
                .Where(m => m.TableName == tableName)
                .ToListAsync();
            var tableLogs = await context.SyncChangeLogs
                .AsNoTracking()
                .Where(l => l.TableName == tableName)
                .ToListAsync();

            var normStation = (settings.StationId ?? string.Empty).Trim();
            var mappedIds = new HashSet<int>(localIds.Where(id =>
                SelectStationScopedMapping(tableMappings, tableName, id, normStation, tableLogs) != null));
            var pendingLoggedIds = new HashSet<int>(tableLogs
                .Where(l => !l.IsSynced && string.Equals((l.StationId ?? string.Empty).Trim(), normStation, StringComparison.OrdinalIgnoreCase))
                .Select(l => l.RecordId));

            int queuedForTable = 0;
            foreach (var localId in localIds)
            {
                if (!mappedIds.Contains(localId) && !pendingLoggedIds.Contains(localId))
                {
                    string? recordGuid = null;
                    if (!string.Equals(tableName, "Shifts", StringComparison.OrdinalIgnoreCase))
                    {
                        recordGuid = Guid.NewGuid().ToString();
                        context.SyncIdMappings.Add(new SyncIdMapping
                        {
                            TableName = tableName,
                            LocalId = localId,
                            RemoteGuid = recordGuid,
                            StationId = string.IsNullOrWhiteSpace(normStation) ? null : normStation
                        });
                    }
                    context.SyncChangeLogs.Add(new SyncChangeLog
                    {
                        TableName = tableName,
                        RecordId = localId,
                        Operation = "INSERT",
                        CreatedAt = DateTime.Now,
                        IsSynced = false,
                        StationId = settings.StationId,
                        MachineId = settings.MachineId,
                        SyncGuid = Guid.NewGuid().ToString(),
                        RecordGuid = recordGuid
                    });
                    queuedForTable++;
                    totalQueued++;
                }
            }

            if (queuedForTable > 0)
            {
                _logger.Information("Queued {Count} unsynced historical records for table {Table}", queuedForTable, tableName);
            }
        }

        if (totalQueued > 0)
        {
            await context.SaveChangesAsync();
            _logger.Information("Successfully queued {Count} total historical records for synchronization.", totalQueued);
        }
        else
        {
            _logger.Information("No unsynced historical records found.");
        }
    }

    public async Task QueueAllHistoricalRecordsForStationAsync(string stationId)
    {
        _logger.Information("Queueing all historical records for station {StationId}...", stationId);
        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
        var settings = await _configService.GetSettingsAsync();

        int totalQueued = 0;

        try
        {
            // Backfill stationId for unassigned legacy logs without resetting IsSynced status
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE SyncChangeLogs SET StationId = {0} WHERE StationId IS NULL OR StationId = ''",
                stationId);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to backfill missing stationId on SyncChangeLogs");
        }

        var normStation = (stationId ?? string.Empty).Trim();
        var newlyQueuedProductIds = new HashSet<int>();

        foreach (var tableName in SyncedTables)
        {
            if (tableName == "SyncChangeLogs" || tableName == "Users") continue;

            var entityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == tableName);
            if (entityType == null) continue;

            var pkProperty = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            if (pkProperty == null) continue;

            try
            {
                // Dynamically construct a query to fetch all primary key IDs for this table
                var localIds = await context.Database
                    .SqlQueryRaw<int>($"SELECT [{pkProperty.Name}] FROM [{tableName}]")
                    .ToListAsync();

                if (localIds.Count == 0) continue;

                var tableMappings = await context.SyncIdMappings
                    .AsNoTracking()
                    .Where(m => m.TableName == tableName)
                    .ToListAsync();
                var tableLogs = await context.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => l.TableName == tableName)
                    .ToListAsync();

                var idMappings = new Dictionary<int, string>();
                foreach (var id in localIds)
                {
                    var scoped = SelectStationScopedMapping(tableMappings, tableName, id, normStation, tableLogs);
                    if (scoped != null)
                    {
                        idMappings[id] = scoped.RemoteGuid;
                    }
                }

                var alreadyLoggedIds = new HashSet<int>(tableLogs
                    .Where(l => string.Equals((l.StationId ?? string.Empty).Trim(), normStation, StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.RecordId));

                int queuedForTable = 0;
                foreach (var localId in localIds)
                {
                    // Never re-queue historical records that already have a station-scoped SyncIdMapping
                    // or prior sync log for THIS station; preserve independent identity per station.
                    if (!alreadyLoggedIds.Contains(localId) && !idMappings.ContainsKey(localId))
                    {
                        string? recordGuid = null;
                        if (!string.Equals(tableName, "Shifts", StringComparison.OrdinalIgnoreCase))
                        {
                            recordGuid = Guid.NewGuid().ToString();
                            context.SyncIdMappings.Add(new SyncIdMapping
                            {
                                TableName = tableName,
                                LocalId = localId,
                                RemoteGuid = recordGuid,
                                StationId = string.IsNullOrWhiteSpace(normStation) ? null : normStation
                            });
                        }
                        context.SyncChangeLogs.Add(new SyncChangeLog
                        {
                            TableName = tableName,
                            RecordId = localId,
                            Operation = "INSERT",
                            CreatedAt = DateTime.Now,
                            IsSynced = false,
                            StationId = stationId,
                            MachineId = settings.MachineId,
                            SyncGuid = Guid.NewGuid().ToString(),
                            RecordGuid = recordGuid
                        });
                        if (string.Equals(tableName, "ProductMasters", StringComparison.OrdinalIgnoreCase))
                        {
                            newlyQueuedProductIds.Add(localId);
                        }
                        queuedForTable++;
                        totalQueued++;
                    }
                }

                if (queuedForTable > 0)
                {
                    _logger.Information("Queued {Count} records for table {Table} under station {StationId}", queuedForTable, tableName, stationId);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to dynamically queue historical records for table {Table}", tableName);
            }
        }

        // Heal any already-synced Oil & DEF child records under this station whose parent ProductMasters
        // were missing from this station and just had to be newly queued with fresh station-scoped GUIDs.
        if (newlyQueuedProductIds.Count > 0 && !string.IsNullOrEmpty(normStation))
        {
            var oilChildTables = new (string Table, Func<Task<List<(int Id, int ProductId)>>> Fetch)[]
            {
                ("OilDefInventories", async () => await context.OilDefInventories
                    .Where(x => newlyQueuedProductIds.Contains(x.ProductId))
                    .Select(x => new ValueTuple<int, int>(x.Id, x.ProductId))
                    .ToListAsync()),
                ("OilDefPurchases", async () => await context.OilDefPurchases
                    .Where(x => newlyQueuedProductIds.Contains(x.ProductId))
                    .Select(x => new ValueTuple<int, int>(x.Id, x.ProductId))
                    .ToListAsync()),
                ("OilDefDailyLogs", async () => await context.OilDefDailyLogs
                    .Where(x => newlyQueuedProductIds.Contains(x.ProductId))
                    .Select(x => new ValueTuple<int, int>(x.Id, x.ProductId))
                    .ToListAsync())
            };

            foreach (var (childTable, fetch) in oilChildTables)
            {
                var rows = await fetch();
                if (rows.Count == 0) continue;

                var childLogs = await context.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => l.TableName == childTable)
                    .ToListAsync();

                var syncedForStation = new HashSet<int>(childLogs
                    .Where(l => l.IsSynced && string.Equals((l.StationId ?? string.Empty).Trim(), normStation, StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.RecordId));
                var pendingForStation = new HashSet<int>(childLogs
                    .Where(l => !l.IsSynced && string.Equals((l.StationId ?? string.Empty).Trim(), normStation, StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.RecordId));

                int repairedCount = 0;
                foreach (var (childId, _) in rows)
                {
                    if (syncedForStation.Contains(childId) && !pendingForStation.Contains(childId))
                    {
                        context.SyncChangeLogs.Add(new SyncChangeLog
                        {
                            TableName = childTable,
                            RecordId = childId,
                            Operation = "UPDATE",
                            CreatedAt = DateTime.Now,
                            IsSynced = false,
                            StationId = stationId,
                            MachineId = settings.MachineId,
                            SyncGuid = Guid.NewGuid().ToString()
                        });
                        repairedCount++;
                        totalQueued++;
                    }
                }

                if (repairedCount > 0)
                {
                    _logger.Information("Re-queued {Count} {Table} record(s) under station {StationId} to refresh ProductId FK to station-scoped ProductMasters.", repairedCount, childTable, stationId);
                }
            }
        }

        if (totalQueued > 0)
        {
            await context.SaveChangesAsync();
            _logger.Information("Successfully queued {Count} total historical records for station {StationId}", totalQueued, stationId);
        }
    }

    private async Task OnTimerTickAsync()
    {
        if (_isStopped || _isDisposed) return;

        if (IsSaveInProgress || _pullInProgress)
        {
            _logger.Debug("Background timer sync tick deferred because a DSM save scope or pull cycle is active.");
            if (_syncTimer != null)
            {
                try { _syncTimer.Change(_syncInterval, Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { }
            }
            return;
        }

        try
        {
            await RunSyncCycleAsync(forcePull: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Background timer tick sync failed.");
        }
        finally
        {
            if (!_isStopped && !_isDisposed && _syncTimer != null)
            {
                try
                {
                    _syncTimer.Change(_syncInterval, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task RunSyncCycleAsync(bool forcePull = false, bool waitForLock = false)
    {
        if (waitForLock)
        {
            if (_saveFlowState.Value?.Depth > 0)
            {
                _logger.Warning("RunSyncCycleAsync skipped inside an active save coordination scope.");
                return;
            }

            if (IsSaveInProgress && !await WaitForActiveSavesToDrainAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false))
            {
                _logger.Warning("Timed out waiting for active DSM saves to complete before sync.");
                return;
            }

            if (!await AcquireSyncLockForManualOpAsync().ConfigureAwait(false))
            {
                return;
            }
        }
        else
        {
            if (_isSyncing || _pullInProgress || IsSaveInProgress) return;
            if (!await _syncLock.WaitAsync(0).ConfigureAwait(false)) return;
            if (_pullInProgress || IsSaveInProgress)
            {
                _syncLock.Release();
                return;
            }
        }

        _isSyncing = true;
        using var cycleCts = new CancellationTokenSource();
        lock (_activeSyncCycleCtsLock)
        {
            _activeSyncCycleCts = cycleCts;
        }
        using var httpCancelScope = _httpClient.BeginCancellationScope(cycleCts.Token);
        try
        {
            var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
            if (settings.RequiresReRegistration && !settings.IsDeviceRevoked &&
                !string.IsNullOrWhiteSpace(settings.StationId) && !string.IsNullOrWhiteSpace(settings.SupabaseUrl))
            {
                var autoRegRes = await _pairingService.TryAutoRegisterWithLicenseAsync(settings).ConfigureAwait(false);
                if (autoRegRes.Success)
                {
                    settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(settings.MachineId) &&
                         (!string.IsNullOrWhiteSpace(settings.SupabaseApiKey) || !string.IsNullOrWhiteSpace(settings.PortableRecoveredApiKey)))
                {
                    var (verified, _) = await _pairingService.CheckDeviceAuthorizationAsync(settings.StationId, settings.MachineId).ConfigureAwait(false);
                    if (verified)
                    {
                        settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
                    }
                }
            }

            if (!settings.SyncEnabled || string.IsNullOrEmpty(settings.SupabaseUrl) || string.IsNullOrEmpty(settings.SupabaseApiKey))
            {
                UpdateStatus(settings.LastSyncTime, 0, false, settings.RequiresReRegistration
                    ? "Registration required on this workstation"
                    : "Sync disabled or unconfigured");
                return;
            }

            if (settings.SyncEnabled && string.IsNullOrWhiteSpace(settings.StationId))
            {
                UpdateStatus(settings.LastSyncTime, 0, false, "Sync disabled: Station ID required");
                _logger.Warning("Sync enabled but Station ID is blank. Aborting sync cycle.");
                return;
            }

            _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

            var activeStationNorm = (settings.StationId ?? string.Empty).Trim();
            if (!string.Equals(_lastActiveStationId, activeStationNorm, StringComparison.OrdinalIgnoreCase))
            {
                _lastActiveStationId = activeStationNorm;
                _deferredConflictCooldowns.Clear();
                _transientTableBackoffs.Clear();
            }

            // In Multi-Computer mode (or non-Primary role), verify device authorization & authoritative role before proceeding
            if (settings.MultiComputerEnabled || !string.Equals(settings.ComputerRole, "Primary", StringComparison.OrdinalIgnoreCase))
            {
                var (isAuthorized, reason) = await _pairingService.CheckDeviceAuthorizationAsync(settings.StationId, settings.MachineId).ConfigureAwait(false);
                if (!isAuthorized)
                {
                    int authPending = await GetPendingCountAsync().ConfigureAwait(false);
                    UpdateStatus(settings.LastSyncTime, authPending, false, $"Access Revoked: {reason}");
                    _logger.Warning("Sync cycle aborted: Machine {MachineId} is revoked for station {StationId}: {Reason}", settings.MachineId, settings.StationId, reason);
                    return;
                }

                // Refresh settings in case CheckDeviceAuthorizationAsync synced a role update (Primary/Secondary/Tertiary)
                settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
            }

            var authService = _serviceProvider.GetRequiredService<AuthService>();
            var capabilityService = _serviceProvider.GetService<IComputerCapabilityService>();
            bool isTertiaryReadOnly = string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase)
                || (capabilityService != null && !capabilityService.CanPushCloudSync && !authService.IsOwner);

            bool isOwner = authService.IsOwner;
            bool shouldPull = forcePull || isOwner || isTertiaryReadOnly || settings.MultiComputerEnabled || (DateTime.Now - _lastPullTime).TotalMinutes >= 1;

            // Check roles and route accordingly: Tertiary read-only workstations NEVER push local mutations;
            // Owners on authorized Primary/Secondary workstations push allowed debtor mutations + offline DSM provisioning.
            if (authService.IsOwner || isTertiaryReadOnly)
            {
                if (authService.IsOwner &&
                    !string.Equals(settings.ComputerRole, "Tertiary", StringComparison.OrdinalIgnoreCase) &&
                    !settings.IsDeviceRevoked &&
                    !settings.RequiresReRegistration)
                {
                    await TryProvisionPendingOfflineDsmUsersAsync().ConfigureAwait(false);
                    await PerformPushCoreAsync(settings, ignoreConflictBackoff: forcePull, targetTables: OwnerDebtorPushTables).ConfigureAwait(false);
                }

                if (shouldPull)
                {
                    await PerformPullAsync(settings, forcePull).ConfigureAwait(false);
                    _lastPullTime = DateTime.Now;
                }
            }
            else
            {
                try
                {
                    await EnsureOneTimeConnectedSlavesRepairAsync(settings).ConfigureAwait(false);

                    await PerformPushAsync(settings, ignoreConflictBackoff: forcePull).ConfigureAwait(false);

                    if (shouldPull)
                    {
                        await PerformPullAsync(settings, forcePull).ConfigureAwait(false);
                        _lastPullTime = DateTime.Now;
                    }
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    _logger.Warning(ex, "Concurrency conflict during sync. The changes will be retried in the next sync cycle.");
                    int concPending = await GetPendingCountAsync().ConfigureAwait(false);
                    UpdateStatus(settings.LastSyncTime, concPending, true, "Sync paused (retrying...)");
                }
            }
        }
        catch (OperationCanceledException oce) when (cycleCts.IsCancellationRequested)
        {
            _logger.Information(oce, "Sync cycle HTTP wait cancelled cleanly (preempted by local save or shutdown).");
        }
        catch (Exception ex) when (ex is HttpRequestException ||
                                  ex is System.Net.Sockets.SocketException ||
                                  ex is TaskCanceledException ||
                                  ex is System.IO.IOException ||
                                  ex.InnerException is HttpRequestException ||
                                  ex.InnerException is System.Net.Sockets.SocketException ||
                                  ex.InnerException is TaskCanceledException ||
                                  ex.InnerException is System.IO.IOException)
        {
            _logger.Warning(ex, "Sync cycle network failure (offline mode)");
            
            int pendingCount = await GetPendingCountAsync().ConfigureAwait(false);
            var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
            
            CurrentStatus.IsConnected = false;
            CurrentStatus.PendingRecords = pendingCount;
            var lastSyncDisplay = settings.LastSyncTime == DateTime.MinValue
                ? "Never"
                : (settings.LastSyncTime.Kind == DateTimeKind.Utc
                    ? settings.LastSyncTime.ToLocalTime()
                    : settings.LastSyncTime).ToString("dd MMM yyyy hh:mm tt");
            CurrentStatus.StatusMessage = $"Offline\nPending Changes: {pendingCount}\nLast Successful Sync:\n{lastSyncDisplay}\nRetrying Automatically...";
            EmitStatusChangedIfDistinct(CurrentStatus.LastSyncTime, pendingCount, false, CurrentStatus.StatusMessage, logStatus: false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Sync cycle failed with fatal exception (Database/Data issue)");
            CurrentStatus.IsConnected = false;
            CurrentStatus.StatusMessage = $"Database Error: {ex.Message}";
            EmitStatusChangedIfDistinct(CurrentStatus.LastSyncTime, CurrentStatus.PendingRecords, false, CurrentStatus.StatusMessage, logStatus: false);
            throw; // Let database/mapping errors fail normally
        }
        finally
        {
            lock (_activeSyncCycleCtsLock)
            {
                if (ReferenceEquals(_activeSyncCycleCts, cycleCts))
                    _activeSyncCycleCts = null;
            }
            _isSyncing = false;
            _syncLock.Release();
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // PUSH SYNC — Local changes → Supabase (GUID-based)
    // ═══════════════════════════════════════════════════════════════════

    private async Task<bool> RecordSyncChangeLogTombstoneAsync(SyncChangeLog del, string targetRecordGuid, SyncSettings settings)
    {
        var createdUtc = SyncTimestampHelper.ToUtcDateTime(del.CreatedAt, SyncTimestampSemantics.LocalInstant);
        var nowUtc = DateTime.UtcNow;
        var pushTimestampUtc = createdUtc > nowUtc ? createdUtc : nowUtc;

        var logDict = new Dictionary<string, object?>
        {
            { "SyncGuid", del.SyncGuid },
            { "TableName", del.TableName },
            { "RecordGuid", targetRecordGuid },
            { "Operation", "DELETE" },
            { "station_id", settings.StationId },
            { "machine_id", settings.MachineId },
            { "Timestamp", SyncTimestampHelper.FormatUtcIso(pushTimestampUtc) }
        };
        var logJson = JsonConvert.SerializeObject(new[] { logDict });
        var logResponse = await _httpClient.SendRequestAsync(HttpMethod.Post, "SyncChangeLogs", logJson, isUpsert: false);

        if (logResponse.IsSuccessStatusCode)
        {
            return true;
        }

        // Handle HTTP 409 Conflict (SyncGuid unique constraint violation)
        if (logResponse.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            try
            {
                var verifyResponse = await _httpClient.SendRequestAsync(
                    HttpMethod.Get, $"SyncChangeLogs?SyncGuid=eq.{del.SyncGuid}&limit=1");

                if (!verifyResponse.IsSuccessStatusCode)
                {
                    _logger.Warning("SyncChangeLogs tombstone push returned 409 for SyncGuid={Guid}, but retrieval failed ({StatusCode}). Retaining pending.",
                        del.SyncGuid, verifyResponse.StatusCode);
                    return false;
                }

                var verifyJson = await verifyResponse.Content.ReadAsStringAsync();
                var existingItems = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(verifyJson);
                var existing = existingItems?.FirstOrDefault();

                if (existing == null)
                {
                    _logger.Warning("SyncChangeLogs tombstone push returned 409 for SyncGuid={Guid}, but no existing record was returned. Retaining pending.",
                        del.SyncGuid);
                    return false;
                }

                bool tableMatches = string.Equals(
                    GetDictString(existing, "TableName"), del.TableName, StringComparison.OrdinalIgnoreCase);

                bool recordGuidMatches = string.Equals(
                    GetDictString(existing, "RecordGuid"), targetRecordGuid, StringComparison.OrdinalIgnoreCase);

                bool operationMatches = string.Equals(
                    GetDictString(existing, "Operation"), del.Operation, StringComparison.OrdinalIgnoreCase);

                string remoteStation = GetDictString(existing, "station_id") ?? GetDictString(existing, "StationId") ?? "";
                bool stationMatches = string.Equals(remoteStation, settings.StationId, StringComparison.OrdinalIgnoreCase);

                string remoteMachine = GetDictString(existing, "machine_id") ?? GetDictString(existing, "MachineId") ?? "";
                bool machineMatches = string.Equals(remoteMachine, settings.MachineId, StringComparison.OrdinalIgnoreCase);

                object? remoteTimestamp = existing.TryGetValue("Timestamp", out var tsVal) ? tsVal : (existing.TryGetValue("CreatedAt", out var caVal) ? caVal : null);
                bool timestampMatches = IsRemoteTombstoneTimestampValid(remoteTimestamp, del.CreatedAt);

                if (tableMatches && recordGuidMatches && operationMatches && stationMatches && machineMatches && timestampMatches)
                {
                    _logger.Information("SyncChangeLog tombstone {SyncGuid} already exists with identical payload in Supabase. Treating as acknowledged.", del.SyncGuid);
                    return true;
                }
                else
                {
                    _logger.Error("SyncChangeLogs tombstone conflict for SyncGuid={Guid}! Existing remote payload differs from local: " +
                        "Table({RemoteTable} vs {LocalTable}), RecordGuid({RemoteRg} vs {LocalRg}), Op({RemoteOp} vs {LocalOp}), Station({RemoteSt} vs {LocalSt}), Machine({RemoteMach} vs {LocalMach}), TimestampMatch={TimeMatch}. Conflict preserved.",
                        del.SyncGuid,
                        GetDictString(existing, "TableName"), del.TableName,
                        GetDictString(existing, "RecordGuid"), targetRecordGuid,
                        GetDictString(existing, "Operation"), del.Operation,
                        remoteStation, settings.StationId,
                        remoteMachine, settings.MachineId,
                        timestampMatches);
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Error verifying 409 conflict for SyncChangeLogs tombstone {Guid}", del.SyncGuid);
                return false;
            }
        }

        var error = await logResponse.Content.ReadAsStringAsync();
        _logger.Error("Failed to push DELETE log entry to Supabase SyncChangeLogs (HTTP {StatusCode}): {Error}",
            logResponse.StatusCode, error);
        return false;
    }

    private static bool IsRemoteTombstoneTimestampValid(object? remoteVal, DateTime localCreatedAt)
    {
        if (AreTimestampsEquivalent(remoteVal, localCreatedAt))
            return true;

        if (!TryParseRemoteTimestampUtc(remoteVal, out var remoteUtc))
            return false;

        var localUtc = SyncTimestampHelper.ToUtcDateTime(localCreatedAt, SyncTimestampSemantics.LocalInstant);
        return remoteUtc >= localUtc.AddSeconds(-1) && remoteUtc <= DateTime.UtcNow.AddMinutes(5);
    }

    private static bool TryParseRemoteTimestampUtc(object? remoteVal, out DateTime remoteUtc)
    {
        remoteUtc = default;
        if (remoteVal == null) return false;

        if (remoteVal is DateTime dt)
        {
            remoteUtc = dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime();
            return true;
        }
        if (remoteVal is DateTimeOffset dto)
        {
            remoteUtc = dto.UtcDateTime;
            return true;
        }

        var str = remoteVal.ToString();
        if (string.IsNullOrWhiteSpace(str)) return false;

        if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDto))
        {
            remoteUtc = parsedDto.UtcDateTime;
            return true;
        }
        if (DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDt))
        {
            remoteUtc = parsedDt.ToUniversalTime();
            return true;
        }
        return false;
    }

    private static bool AreTimestampsEquivalent(object? remoteVal, DateTime localDt)
    {
        if (remoteVal == null) return false;

        DateTime remoteUtc;
        if (remoteVal is DateTime dt)
        {
            remoteUtc = dt.ToUniversalTime();
        }
        else if (remoteVal is DateTimeOffset dto)
        {
            remoteUtc = dto.UtcDateTime;
        }
        else
        {
            var str = remoteVal.ToString();
            if (string.IsNullOrWhiteSpace(str)) return false;

            if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDto))
            {
                remoteUtc = parsedDto.UtcDateTime;
            }
            else if (DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDt))
            {
                remoteUtc = parsedDt.ToUniversalTime();
            }
            else
            {
                return false;
            }
        }

        var localUtc = SyncTimestampHelper.ToUtcDateTime(localDt, SyncTimestampSemantics.LocalInstant);
        return Math.Abs((remoteUtc - localUtc).TotalSeconds) <= 1.0;
    }

    private static bool AreSyncPropertyValuesEqual(object? a, object? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        if (a is DateTime da && b is DateTime db)
        {
            return Math.Abs((da - db).TotalMilliseconds) < 1.0;
        }
        if (a is double d1 && b is double d2)
        {
            return Math.Abs(d1 - d2) < 1e-9;
        }
        return Equals(a, b);
    }

    private static bool IsDsmEntryCollectionZeroRemote(Dictionary<string, object?> dict)
    {
        decimal totalColl = 0m;
        if (TryGetDictValue(dict, "TotalCollection", out var tcObj) && tcObj != null)
            decimal.TryParse(tcObj.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out totalColl);
        decimal totalIndirect = 0m;
        if (TryGetDictValue(dict, "TotalInDirect", out var tiObj) && tiObj != null)
            decimal.TryParse(tiObj.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out totalIndirect);
        decimal totalCreditors = 0m;
        if (TryGetDictValue(dict, "TotalCreditors", out var tcrObj) && tcrObj != null)
            decimal.TryParse(tcrObj.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out totalCreditors);

        return totalColl <= 0m && totalIndirect <= 0m && totalCreditors <= 0m;
    }

    private static async Task<bool> IsDsmEntryEffectivelyZeroCollectionAsync(FuelProDbContext context, DsmEntry entry)
    {
        if (entry.TotalCollection > 0m || entry.TotalInDirect > 0m || entry.TotalCreditors > 0m)
            return false;

        var pc = await context.PaymentCollections.FirstOrDefaultAsync(p => p.DsmEntryId == entry.DsmEntryId).ConfigureAwait(false);
        if (pc != null && !await IsPaymentCollectionEffectivelyEmptyAsync(context, pc).ConfigureAwait(false))
            return false;

        return true;
    }

    private static bool IsIncompleteZeroRemotePaymentCollection(Dictionary<string, object?> dict)
    {
        if (TryGetDictValue(dict, "DynamicItemsJson", out var dynObj) && dynObj != null && !string.IsNullOrWhiteSpace(dynObj.ToString()))
        {
            return false;
        }

        string[] numericKeys =
        {
            "PhonePeMorning", "PhonePeDay", "PhonePeNight", "PhonePe",
            "PhonePeCardMorning", "PhonePeCardDay", "PhonePeCardNight", "PhonePeCard",
            "CreditCardMorning", "CreditCardDay", "CreditCardNight", "CreditCard",
            "PetroCardMorning", "PetroCardDay", "PetroCardNight", "PetroCard",
            "CashDeposit", "Others", "CollectionReduction"
        };

        foreach (var k in numericKeys)
        {
            if (TryGetDictValue(dict, k, out var v) && v != null && Convert.ToDouble(v, CultureInfo.InvariantCulture) > 0)
            {
                return false;
            }
        }

        // Full-schema modern desktop payloads carrying explicit machine attribution + all canonical slot keys
        // represent an intentional zeroing/clearing edit rather than an incomplete legacy cloud placeholder.
        bool hasExplicitFullDesktopSchema =
            TryGetDictValue(dict, "machine_id", out var machineVal) && machineVal != null && !string.IsNullOrWhiteSpace(machineVal.ToString()) &&
            TryGetDictValue(dict, "DynamicItemsJson", out _) &&
            TryGetDictValue(dict, "PhonePeMorning", out _) &&
            TryGetDictValue(dict, "CreditCardMorning", out _) &&
            TryGetDictValue(dict, "PetroCardMorning", out _) &&
            TryGetDictValue(dict, "CashDeposit", out _) &&
            TryGetDictValue(dict, "Others", out _);

        return !hasExplicitFullDesktopSchema;
    }

    private async Task<bool> ApplyPaymentCollectionLegacyFallbackAsync(
        FuelProDbContext context,
        PaymentCollection pc,
        Dictionary<string, object?> dict)
    {
        bool changed = false;

        string shiftType = "";
        if (pc.DsmEntryId > 0)
        {
            var shiftRaw = await context.DsmEntries
                .Where(e => e.DsmEntryId == pc.DsmEntryId)
                .Select(e => e.Shift != null ? e.Shift.ShiftType : null)
                .FirstOrDefaultAsync();
            shiftType = (shiftRaw ?? "").Trim().ToUpperInvariant();
        }
        bool isDay = shiftType is "B" or "II";
        bool isNight = shiftType is "C" or "III";

        double? TryGetPositiveLegacy(string key)
        {
            if (TryGetDictValue(dict, key, out var raw) && raw != null)
            {
                double val = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (val > 0) return val;
            }
            return null;
        }

        if (pc.PhonePeMorning == 0 && pc.PhonePeDay == 0 && pc.PhonePeNight == 0)
        {
            var legPh = TryGetPositiveLegacy("PhonePe");
            if (legPh.HasValue)
            {
                if (isDay) pc.PhonePeDay = legPh.Value;
                else if (isNight) pc.PhonePeNight = legPh.Value;
                else pc.PhonePeMorning = legPh.Value;
                changed = true;
            }
        }

        if (pc.PhonePeCardMorning == 0 && pc.PhonePeCardDay == 0 && pc.PhonePeCardNight == 0)
        {
            var legPpc = TryGetPositiveLegacy("PhonePeCard");
            if (legPpc.HasValue)
            {
                if (isDay) pc.PhonePeCardDay = legPpc.Value;
                else if (isNight) pc.PhonePeCardNight = legPpc.Value;
                else pc.PhonePeCardMorning = legPpc.Value;
                changed = true;
            }
        }

        if (pc.CreditCardMorning == 0 && pc.CreditCardDay == 0 && pc.CreditCardNight == 0)
        {
            var legCc = TryGetPositiveLegacy("CreditCard");
            if (legCc.HasValue)
            {
                if (isDay) pc.CreditCardDay = legCc.Value;
                else if (isNight) pc.CreditCardNight = legCc.Value;
                else pc.CreditCardMorning = legCc.Value;
                changed = true;
            }
        }

        if (pc.PetroCardMorning == 0 && pc.PetroCardDay == 0 && pc.PetroCardNight == 0)
        {
            var legPetro = TryGetPositiveLegacy("PetroCard");
            if (legPetro.HasValue)
            {
                if (isDay) pc.PetroCardDay = legPetro.Value;
                else pc.PetroCardNight = legPetro.Value;
                changed = true;
            }
        }

        return changed;
    }

    private static DateTime? TryGetEntityAuthorityUpdatedUtc(DbContext context, object entity)
    {
        var entry = context.Entry(entity);
        var prop = entry.Metadata.FindProperty("UpdatedAt") ?? entry.Metadata.FindProperty("LastUpdated");
        if (prop == null) return null;

        var val = entry.Property(prop.Name).CurrentValue;
        if (val is DateTime dt && dt != default)
        {
            return SyncTimestampHelper.ToUtcDateTime(dt, SyncTimestampHelper.Classify(entry.Metadata.ClrType, prop.Name));
        }

        return null;
    }

    private static DateTime? TryParseRemoteUpdatedAtUtc(Dictionary<string, object?> dict)
    {
        if (TryGetDictValue(dict, "updated_at", out var raw) && raw != null)
        {
            return ParseRemoteUtcOrNull(raw);
        }
        if (TryGetDictValue(dict, "UpdatedAt", out var rawPascal) && rawPascal != null)
        {
            return ParseRemoteUtcOrNull(rawPascal);
        }
        if (TryGetDictValue(dict, "LastUpdated", out var rawLast) && rawLast != null)
        {
            return ParseRemoteUtcOrNull(rawLast);
        }
        return null;
    }

    private static DateTime? ParseRemoteUtcOrNull(object raw)
    {
        try
        {
            if (raw is DateTime dt)
                return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
            if (raw is DateTimeOffset dto)
                return dto.UtcDateTime;
            var str = raw.ToString();
            if (string.IsNullOrWhiteSpace(str)) return null;
            if (DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                return parsed.UtcDateTime;
        }
        catch
        {
            // Malformed timestamp treated as unknown
        }
        return null;
    }

    private sealed record RemoteRowMetadata(string SyncGuid, DateTime? UpdatedAtUtc, string? MachineId, string? StationId);

    private async Task<(bool QuerySucceeded, bool HadJsonPayload, Dictionary<string, RemoteRowMetadata> RowsByGuid)> FetchRemoteMetadataByGuidsAsync(
        string tableName,
        IReadOnlyCollection<string> guids)
    {
        var result = new Dictionary<string, RemoteRowMetadata>(StringComparer.OrdinalIgnoreCase);
        if (guids.Count == 0)
            return (true, true, result);

        const int chunkSize = 50;
        var distinctGuids = guids.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        bool anyJsonPayload = false;

        for (int i = 0; i < distinctGuids.Count; i += chunkSize)
        {
            var chunk = distinctGuids.Skip(i).Take(chunkSize).Select(Uri.EscapeDataString);
            var guidFilter = string.Join(",", chunk);
            var endpoint = $"{tableName}?SyncGuid=in.({guidFilter})&select=SyncGuid,updated_at,machine_id,station_id";
            try
            {
                var response = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode && response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    var errBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (errBody.Contains("station_id", StringComparison.OrdinalIgnoreCase) && errBody.Contains("42703"))
                    {
                        response.Dispose();
                        endpoint = $"{tableName}?SyncGuid=in.({guidFilter})&select=SyncGuid,updated_at,machine_id";
                        response = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
                    }
                }
                if (!response.IsSuccessStatusCode)
                {
                    _logger.Warning("Remote metadata check failed for {Table} with HTTP {StatusCode}.", tableName, (int)response.StatusCode);
                    return (false, anyJsonPayload, result);
                }

                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body))
                {
                    // Minimal test stubs may return empty 200 OK; report unavailable JSON payload cleanly
                    continue;
                }

                anyJsonPayload = true;
                var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(body, PullJsonSettings);
                if (rows == null) continue;

                foreach (var row in rows)
                {
                    if (TryGetDictValue(row, "SyncGuid", out var sgObj) && sgObj != null)
                    {
                        var guid = sgObj.ToString()!;
                        var updatedUtc = TryParseRemoteUpdatedAtUtc(row);
                        string? machineId = TryGetDictValue(row, "machine_id", out var mObj) && mObj != null ? mObj.ToString() : null;
                        string? stationId = TryGetDictValue(row, "station_id", out var sObj) && sObj != null ? sObj.ToString() : null;
                        result[guid] = new RemoteRowMetadata(guid, updatedUtc, machineId, stationId);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException ||
                                       ex is System.Net.Sockets.SocketException ||
                                       ex is TaskCanceledException ||
                                       ex is OperationCanceledException ||
                                       ex is System.IO.IOException ||
                                       ex.InnerException is HttpRequestException ||
                                       ex.InnerException is System.Net.Sockets.SocketException ||
                                       ex.InnerException is TaskCanceledException ||
                                       ex.InnerException is System.IO.IOException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Remote metadata pre-check exception for {Table}.", tableName);
                return (false, anyJsonPayload, result);
            }
        }

        return (true, anyJsonPayload, result);
    }

    private static async Task UpsertLocalSyncTombstoneAsync(
        FuelProDbContext context,
        string stationId,
        string tableName,
        string recordGuid,
        int? localRecordId,
        string? sourceMachineId,
        DateTime deletedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(recordGuid))
            return;

        var normStation = (stationId ?? string.Empty).Trim();
        var normGuid = recordGuid.Trim();

        var existing = context.SyncTombstones.Local.FirstOrDefault(t =>
                string.Equals(t.StationId, normStation, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.TableName, tableName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.RecordGuid, normGuid, StringComparison.OrdinalIgnoreCase))
            ?? await context.SyncTombstones.FirstOrDefaultAsync(t =>
                t.StationId == normStation &&
                t.TableName == tableName &&
                t.RecordGuid == normGuid).ConfigureAwait(false);

        if (existing != null)
        {
            if (deletedAtUtc > existing.DeletedAtUtc)
                existing.DeletedAtUtc = deletedAtUtc;
            if (localRecordId.HasValue && localRecordId.Value > 0)
                existing.LocalRecordId = localRecordId.Value;
            if (!string.IsNullOrWhiteSpace(sourceMachineId))
                existing.SourceMachineId = sourceMachineId.Trim();
        }
        else
        {
            context.SyncTombstones.Add(new SyncTombstone
            {
                StationId = normStation,
                TableName = tableName,
                RecordGuid = normGuid,
                LocalRecordId = localRecordId ?? 0,
                SourceMachineId = (sourceMachineId ?? string.Empty).Trim(),
                DeletedAtUtc = deletedAtUtc
            });
        }
    }

    private async Task<Dictionary<string, (DateTime DeletedAtUtc, string? MachineId)>> FetchRemoteDeleteTombstonesByGuidsAsync(
        string tableName,
        string stationId,
        IReadOnlyCollection<string> guids)
    {
        var result = new Dictionary<string, (DateTime DeletedAtUtc, string? MachineId)>(StringComparer.OrdinalIgnoreCase);
        if (guids.Count == 0)
            return result;

        const int chunkSize = 50;
        var distinctGuids = guids.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var stationFilter = !string.IsNullOrWhiteSpace(stationId)
            ? $"station_id=eq.{Uri.EscapeDataString(stationId.Trim())}&"
            : string.Empty;

        for (int i = 0; i < distinctGuids.Count; i += chunkSize)
        {
            var chunk = distinctGuids.Skip(i).Take(chunkSize).Select(Uri.EscapeDataString);
            var guidFilter = string.Join(",", chunk);
            var endpoint = $"SyncChangeLogs?{stationFilter}TableName=eq.{Uri.EscapeDataString(tableName)}&Operation=eq.DELETE&RecordGuid=in.({guidFilter})&select=Operation,RecordGuid,Timestamp,CreatedAt,machine_id";
            try
            {
                var response = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;

                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(body))
                    continue;

                var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(body, PullJsonSettings);
                if (rows == null) continue;

                foreach (var row in rows)
                {
                    if (TryGetDictValue(row, "Operation", out var opObj) && opObj != null &&
                        !string.Equals(opObj.ToString()!.Trim(), "DELETE", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!TryGetDictValue(row, "RecordGuid", out var rgObj) || rgObj == null) continue;
                    var guid = rgObj.ToString()!.Trim();
                    if (string.IsNullOrEmpty(guid)) continue;

                    DateTime deletedAtUtc = _utcNowProvider();
                    if (TryGetDictValue(row, "Timestamp", out var tsObj) && tsObj != null)
                        deletedAtUtc = ParseRemoteUtcOrNull(tsObj) ?? deletedAtUtc;
                    else if (TryGetDictValue(row, "CreatedAt", out var caObj) && caObj != null)
                        deletedAtUtc = ParseRemoteUtcOrNull(caObj) ?? deletedAtUtc;

                    var machineId = TryGetDictValue(row, "machine_id", out var mObj) && mObj != null ? mObj.ToString() : null;
                    if (!result.TryGetValue(guid, out var existing) || deletedAtUtc > existing.DeletedAtUtc)
                    {
                        result[guid] = (deletedAtUtc, machineId);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException ||
                                       ex is System.Net.Sockets.SocketException ||
                                       ex is TaskCanceledException ||
                                       ex is OperationCanceledException ||
                                       ex is System.IO.IOException ||
                                       ex.InnerException is HttpRequestException ||
                                       ex.InnerException is System.Net.Sockets.SocketException ||
                                       ex.InnerException is TaskCanceledException ||
                                       ex.InnerException is System.IO.IOException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Remote delete tombstone lookup skipped for {Table}.", tableName);
            }
        }

        return result;
    }

    private static bool IsCashDenominationReenableAllowed(
        string tableName,
        DateTime localOrRemoteTimestampUtc,
        DateTime deletedAtUtc,
        bool isSameMachineReplacement = false)
    {
        if (!string.Equals(tableName, "CashDenominations", StringComparison.OrdinalIgnoreCase))
            return false;

        return isSameMachineReplacement || localOrRemoteTimestampUtc > deletedAtUtc.AddSeconds(2);
    }

    private sealed class PendingPullConflictState
    {
        public Dictionary<(string TableName, int RecordId), DateTime> PendingLogsByRecord { get; } = new();
        public HashSet<int> DeferredDsmEntryIds { get; } = new();
        public Dictionary<string, HashSet<int>> DeferredRecordIdsByTable { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ConflictCount { get; set; }
        public int IsolatedDuplicateCount { get; set; }

        public void MarkTableRecordDeferred(string tableName, int recordId)
        {
            if (recordId <= 0) return;
            if (!DeferredRecordIdsByTable.TryGetValue(tableName, out var set))
            {
                set = new HashSet<int>();
                DeferredRecordIdsByTable[tableName] = set;
            }
            set.Add(recordId);
            if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
            {
                DeferredDsmEntryIds.Add(recordId);
            }
        }
    }

    private static async Task SyncPaymentCollectionItemsFromJsonAsync(FuelProDbContext context, PaymentCollection pc)
    {
        List<PaymentCollectionItem>? incomingItems;
        if (string.IsNullOrWhiteSpace(pc.DynamicItemsJson))
        {
            incomingItems = new List<PaymentCollectionItem>();
        }
        else
        {
            incomingItems = JsonConvert.DeserializeObject<List<PaymentCollectionItem>>(pc.DynamicItemsJson);
            if (incomingItems == null) return;
        }

        var existing = await context.PaymentCollectionItems
            .Where(i => i.PaymentId == pc.PaymentId)
            .OrderBy(i => i.Id)
            .ToListAsync();

        if (existing.Count == 0 && incomingItems.Count == 0) return;

        PaymentCollection.ReconcileItems(
            existing,
            incomingItems,
            pc.PaymentId,
            added => context.PaymentCollectionItems.Add(added),
            removed => context.PaymentCollectionItems.Remove(removed));
    }

    private static async Task<bool> IsPaymentCollectionEffectivelyEmptyAsync(FuelProDbContext context, PaymentCollection pc)
    {
        bool scalarsZero =
            pc.PhonePeMorning == 0 && pc.PhonePeDay == 0 && pc.PhonePeNight == 0 &&
            pc.PhonePeCardMorning == 0 && pc.PhonePeCardDay == 0 && pc.PhonePeCardNight == 0 &&
            pc.CreditCardMorning == 0 && pc.CreditCardDay == 0 && pc.CreditCardNight == 0 &&
            pc.PetroCardMorning == 0 && pc.PetroCardDay == 0 && pc.PetroCardNight == 0 &&
            pc.CashDeposit == 0 && pc.Others == 0 && pc.CollectionReduction == 0 &&
            string.IsNullOrWhiteSpace(pc.DynamicItemsJson);

        if (!scalarsZero) return false;
        if (pc.PaymentId <= 0) return true;

        return !await context.PaymentCollectionItems.AnyAsync(i => i.PaymentId == pc.PaymentId).ConfigureAwait(false);
    }

    private static async Task AdoptCanonicalStationMappingAsync(
        FuelProDbContext context,
        SyncSettings settings,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        string tableName,
        int localId,
        string remoteGuid)
    {
        var activeStation = (settings.StationId ?? string.Empty).Trim();
        var staleMappings = await context.SyncIdMappings
            .Where(m => m.TableName == tableName && (m.LocalId == localId || m.RemoteGuid == remoteGuid))
            .ToListAsync();
        var stationScopedStale = staleMappings
            .Where(m => string.IsNullOrWhiteSpace(m.StationId) || string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (stationScopedStale.Count > 0)
        {
            context.SyncIdMappings.RemoveRange(stationScopedStale);
            await context.SaveChangesAsync();
        }
        var localStaleMappings = context.SyncIdMappings.Local
            .Where(m => m.TableName == tableName
                && (m.LocalId == localId || string.Equals(m.RemoteGuid, remoteGuid, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(m.StationId) || string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var localStale in localStaleMappings)
        {
            var localEntry = context.Entry(localStale);
            if (localEntry.State == EntityState.Added)
            {
                localEntry.State = EntityState.Detached;
            }
            else if (localEntry.State != EntityState.Deleted && localEntry.State != EntityState.Detached)
            {
                context.SyncIdMappings.Remove(localStale);
            }
        }
        if (localToGuid.TryGetValue(tableName, out var lMap))
        {
            lMap.Remove(localId);
        }
    }

    private static async Task UpsertCanonicalStationMappingAsync(
        FuelProDbContext context,
        SyncSettings settings,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        string tableName,
        int localId,
        string remoteGuid)
    {
        await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableName, localId, remoteGuid).ConfigureAwait(false);
        var activeStation = (settings.StationId ?? string.Empty).Trim();
        context.SyncIdMappings.Add(new SyncIdMapping
        {
            TableName = tableName,
            LocalId = localId,
            RemoteGuid = remoteGuid,
            StationId = string.IsNullOrEmpty(activeStation) ? null : activeStation
        });
        await context.SaveChangesAsync().ConfigureAwait(false);
        if (!localToGuid.TryGetValue(tableName, out var map))
        {
            map = new Dictionary<int, string>();
            localToGuid[tableName] = map;
        }
        map[localId] = remoteGuid;
    }

    private static void DetachPendingEntityChanges(FuelProDbContext context)
    {
        foreach (var entry in context.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private async Task<bool> BackfillZeroHistoricalPaymentCollectionsAsync(
        FuelProDbContext context,
        SyncSettings settings,
        Dictionary<string, Dictionary<int, string>> localToGuid)
    {
        if (string.IsNullOrWhiteSpace(settings.StationId)) return false;

        var candidates = await context.PaymentCollections
            .Where(p =>
                p.PhonePeMorning == 0 && p.PhonePeDay == 0 && p.PhonePeNight == 0 &&
                p.PhonePeCardMorning == 0 && p.PhonePeCardDay == 0 && p.PhonePeCardNight == 0 &&
                p.CreditCardMorning == 0 && p.CreditCardDay == 0 && p.CreditCardNight == 0 &&
                p.PetroCardMorning == 0 && p.PetroCardDay == 0 && p.PetroCardNight == 0 &&
                p.CashDeposit == 0 && p.Others == 0 &&
                string.IsNullOrEmpty(p.DynamicItemsJson) &&
                p.DsmEntry != null && (p.DsmEntry.TotalInDirect > 0 || p.DsmEntry.TotalCollection > 0) &&
                !context.PaymentCollectionItems.Any(i => i.PaymentId == p.PaymentId))
            .ToListAsync();

        if (candidates.Count == 0) return false;
        if (!localToGuid.TryGetValue("PaymentCollections", out var pcLocalToGuid) || pcLocalToGuid.Count == 0)
            return false;

        var guidToCandidate = new Dictionary<string, PaymentCollection>(StringComparer.OrdinalIgnoreCase);
        foreach (var pc in candidates)
        {
            if (pcLocalToGuid.TryGetValue(pc.PaymentId, out var g) && !string.IsNullOrWhiteSpace(g))
            {
                guidToCandidate[g] = pc;
            }
        }
        if (guidToCandidate.Count == 0) return false;

        int updatedCount = 0;
        var guidList = guidToCandidate.Keys.ToList();
        var stationEscaped = Uri.EscapeDataString(settings.StationId.Trim());

        const int chunkSize = 50;
        for (int offset = 0; offset < guidList.Count; offset += chunkSize)
        {
            var chunk = guidList.Skip(offset).Take(chunkSize).Select(Uri.EscapeDataString);
            var endpoint = $"PaymentCollections?station_id=eq.{stationEscaped}&SyncGuid=in.({string.Join(",", chunk)})";
            var resp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint);
            if (!resp.IsSuccessStatusCode) continue;

            var json = await resp.Content.ReadAsStringAsync();
            var remoteRows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
            if (remoteRows == null || remoteRows.Count == 0) continue;

            FuelProDbContext.BypassTracking = true;
            try
            {
                var paymentType = context.Model.FindEntityType(typeof(PaymentCollection));
                foreach (var dict in remoteRows)
                {
                    var rGuid = GetDictString(dict, "SyncGuid");
                    if (string.IsNullOrWhiteSpace(rGuid) || !guidToCandidate.TryGetValue(rGuid, out var localPc))
                        continue;

                    bool rowChanged = false;
                    var entry = context.Entry(localPc);
                    if (paymentType != null)
                    {
                        foreach (var prop in paymentType.GetProperties())
                        {
                            if (prop.IsPrimaryKey() || prop.Name == nameof(PaymentCollection.DsmEntryId)) continue;
                            if (!TryGetDictValue(dict, prop.Name, out var val) || val == null) continue;

                            var currentVal = entry.Property(prop.Name).CurrentValue;
                            var targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                            if (targetType == typeof(double))
                            {
                                double dVal = Convert.ToDouble(val, CultureInfo.InvariantCulture);
                                if (currentVal is double curD && curD == 0 && dVal > 0)
                                {
                                    entry.Property(prop.Name).CurrentValue = dVal;
                                    rowChanged = true;
                                }
                            }
                            else if (targetType == typeof(string))
                            {
                                var sVal = val.ToString();
                                if (string.IsNullOrWhiteSpace(currentVal as string) && !string.IsNullOrWhiteSpace(sVal))
                                {
                                    entry.Property(prop.Name).CurrentValue = sVal;
                                    rowChanged = true;
                                }
                            }
                        }
                    }

                    if (await ApplyPaymentCollectionLegacyFallbackAsync(context, localPc, dict))
                    {
                        rowChanged = true;
                    }

                    if (rowChanged)
                    {
                        updatedCount++;
                    }
                    if (!string.IsNullOrWhiteSpace(localPc.DynamicItemsJson))
                    {
                        await SyncPaymentCollectionItemsFromJsonAsync(context, localPc);
                    }
                }
                await context.SaveChangesAsync();
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        if (updatedCount > 0)
        {
            _logger.Information("Targeted historical PaymentCollections backfill restored {Count} zero-collection records.", updatedCount);
        }
        return updatedCount > 0;
    }

    private static string GetConnectedSlavesRepairMetaKey(string stationId) =>
        $"Sync.ReconciledToPumpGuidRepairDone:{stationId.Trim()}";

    private bool IsReconciledToPumpGuidMarkedMissing(string? baseUrl)
    {
        var normUrl = (baseUrl ?? string.Empty).TrimEnd('/');
        lock (_schemaCacheLock)
        {
            return !string.IsNullOrEmpty(normUrl) && _missingReconciledToPumpGuidUrls.Contains(normUrl);
        }
    }

    private void MarkReconciledToPumpGuidMissing(string? baseUrl)
    {
        var normUrl = (baseUrl ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrEmpty(normUrl)) return;
        lock (_schemaCacheLock)
        {
            _missingReconciledToPumpGuidUrls.Add(normUrl);
        }
    }

    private void ClearReconciledToPumpGuidMissing(string? baseUrl)
    {
        var normUrl = (baseUrl ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrEmpty(normUrl)) return;
        lock (_schemaCacheLock)
        {
            _missingReconciledToPumpGuidUrls.Remove(normUrl);
        }
    }

    private async Task EnsureOneTimeConnectedSlavesRepairAsync(SyncSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.StationId) ||
            !settings.SyncEnabled ||
            string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
            string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
        {
            return;
        }

        if (IsReconciledToPumpGuidMarkedMissing(settings.SupabaseUrl))
        {
            return;
        }

        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
        var metaKey = GetConnectedSlavesRepairMetaKey(settings.StationId);
        var alreadyDone = await context.AppMeta
            .AsNoTracking()
            .AnyAsync(m => m.Key == metaKey && m.Value == "true")
            .ConfigureAwait(false);
        if (alreadyDone)
        {
            return;
        }

        await RepairConnectedSlavesInternalAsync(settings, forceRun: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Manually triggers or re-runs repair of connected slave DsmEntries to populate remote
    /// <c>DsmEntries.ReconciledToPumpGuid</c> for the current station (primaries first).
    /// </summary>
    public async Task<(bool Success, int RepairedCount, int SkippedCount, string Message)> RepairConnectedSlavesAsync(bool forceRun = true)
    {
        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        if (!settings.SyncEnabled || string.IsNullOrWhiteSpace(settings.SupabaseUrl) || string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
        {
            return (false, 0, 0, "Cloud sync is not configured or disabled.");
        }

        if (string.IsNullOrWhiteSpace(settings.StationId))
        {
            return (false, 0, 0, "Active Station ID is not configured.");
        }

        if (forceRun)
        {
            ClearReconciledToPumpGuidMissing(settings.SupabaseUrl);
        }

        _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);
        return await RepairConnectedSlavesInternalAsync(settings, forceRun).ConfigureAwait(false);
    }

    private async Task<(bool Success, int RepairedCount, int SkippedCount, string Message)> RepairConnectedSlavesInternalAsync(
        SyncSettings settings,
        bool forceRun)
    {
        var activeStation = settings.StationId.Trim();
        var metaKey = GetConnectedSlavesRepairMetaKey(activeStation);

        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

        if (!forceRun)
        {
            var doneRow = await context.AppMeta
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.Key == metaKey && m.Value == "true")
                .ConfigureAwait(false);
            if (doneRow != null)
            {
                return (true, 0, 0, "Connected slaves already repaired for this station.");
            }
        }

        var localSlaves = await context.DsmEntries
            .Where(e => e.ReconciledToPumpId.HasValue)
            .OrderBy(e => e.DsmEntryId)
            .ToListAsync()
            .ConfigureAwait(false);

        if (localSlaves.Count == 0)
        {
            await MarkRepairDoneFlagAsync(context, metaKey).ConfigureAwait(false);
            return (true, 0, 0, "No connected slave entries found to repair.");
        }

        var allMappings = await context.SyncIdMappings.ToListAsync().ConfigureAwait(false);
        var stationProvenanceLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStation && l.StationId != settings.StationId)
            .ToListAsync()
            .ConfigureAwait(false);
        var localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, stationProvenanceLogs);

        var primaryCache = await context.DsmEntries
            .AsNoTracking()
            .Where(e => e.ReconciledToPumpId == null)
            .ToDictionaryAsync(e => e.DsmEntryId)
            .ConfigureAwait(false);

        var validPairs = new List<(DsmEntry Primary, DsmEntry Slave, string PrimaryGuid, string SlaveGuid)>();
        var neededShiftIds = new HashSet<int>();
        var skippedCount = 0;

        foreach (var slave in localSlaves)
        {
            int primaryLocalId = slave.ReconciledToPumpId!.Value;

            if (primaryLocalId <= 0 || primaryLocalId == slave.DsmEntryId)
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped self-referencing or invalid slave DsmEntryId={SlaveId} (ReconciledToPumpId={PrimaryId}).",
                    slave.DsmEntryId, primaryLocalId);
                continue;
            }

            var slaveMappings = allMappings
                .Where(m => string.Equals(m.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && m.LocalId == slave.DsmEntryId)
                .ToList();
            if (slaveMappings.Count > 0 && SelectStationScopedMapping(slaveMappings, "DsmEntries", slave.DsmEntryId, activeStation, stationProvenanceLogs) == null)
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped slave DsmEntryId={SlaveId}: belongs to another station, not '{StationId}'.",
                    slave.DsmEntryId, activeStation);
                continue;
            }

            if (!primaryCache.TryGetValue(primaryLocalId, out var primary))
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped slave DsmEntryId={SlaveId}: missing local primary DsmEntryId={PrimaryId}.",
                    slave.DsmEntryId, primaryLocalId);
                continue;
            }

            if (primary.ShiftId != slave.ShiftId ||
                !string.Equals((primary.DsmName ?? string.Empty).Trim(), (slave.DsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped slave DsmEntryId={SlaveId} (ShiftId={SlaveShift}, Dsm='{SlaveDsm}'): local primary DsmEntryId={PrimaryId} differs (ShiftId={PrimaryShift}, Dsm='{PrimaryDsm}'). Refusing raw local_id attachment.",
                    slave.DsmEntryId, slave.ShiftId, slave.DsmName, primaryLocalId, primary.ShiftId, primary.DsmName);
                continue;
            }

            var primaryScopedMappings = allMappings
                .Where(m => string.Equals(m.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && m.LocalId == primaryLocalId)
                .ToList();
            if (primaryScopedMappings.Count > 0 && SelectStationScopedMapping(primaryScopedMappings, "DsmEntries", primaryLocalId, activeStation, stationProvenanceLogs) == null)
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped slave DsmEntryId={SlaveId}: primary DsmEntryId={PrimaryId} belongs to another station.",
                    slave.DsmEntryId, primaryLocalId);
                continue;
            }

            var distinctStationPrimaryGuids = primaryScopedMappings
                .Where(m => !string.IsNullOrWhiteSpace(m.RemoteGuid) &&
                            (string.IsNullOrWhiteSpace(m.StationId) ||
                             string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase)))
                .Select(m => m.RemoteGuid.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctStationPrimaryGuids.Count > 1)
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped slave DsmEntryId={SlaveId}: ambiguous primary DsmEntryId={PrimaryId} ({Count} SyncGuids).",
                    slave.DsmEntryId, primaryLocalId, distinctStationPrimaryGuids.Count);
                continue;
            }

            var primaryGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, "DsmEntries", primary.DsmEntryId, settings).ConfigureAwait(false);
            var slaveGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, "DsmEntries", slave.DsmEntryId, settings).ConfigureAwait(false);
            if (!Guid.TryParse(primaryGuid, out _) || !Guid.TryParse(slaveGuid, out _) || string.Equals(primaryGuid, slaveGuid, StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                _logger.Warning(
                    "RepairConnectedSlaves skipped slave DsmEntryId={SlaveId}: invalid or self-matching SyncGuid mapping.",
                    slave.DsmEntryId);
                continue;
            }

            neededShiftIds.Add(primary.ShiftId);
            neededShiftIds.Add(slave.ShiftId);
            validPairs.Add((primary, slave, primaryGuid, slaveGuid));
        }

        if (validPairs.Count == 0)
        {
            await context.SaveChangesAsync().ConfigureAwait(false);
            await MarkRepairDoneFlagAsync(context, metaKey).ConfigureAwait(false);
            return (true, 0, skippedCount, $"Repair complete: 0 slave(s) pushed, {skippedCount} skipped.");
        }

        // Ensure referenced Shifts exist remotely before pushing primaries & slaves
        var shiftGuidByLocalId = new Dictionary<int, string>();
        var shiftPayloads = new List<Dictionary<string, object?>>();
        var localShifts = await context.Shifts
            .AsNoTracking()
            .Where(s => neededShiftIds.Contains(s.ShiftId))
            .ToListAsync()
            .ConfigureAwait(false);
        foreach (var sh in localShifts)
        {
            var shGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, "Shifts", sh.ShiftId, settings).ConfigureAwait(false);
            shiftGuidByLocalId[sh.ShiftId] = shGuid;
            var shDict = GetDatabaseValues(context, sh);
            shDict["SyncGuid"] = shGuid;
            shDict["station_id"] = activeStation;
            shDict["local_id"] = sh.ShiftId;
            shDict["machine_id"] = settings.MachineId;
            shDict["updated_at"] = SyncTimestampHelper.FormatUtcIso(TryGetEntityAuthorityUpdatedUtc(context, sh) ?? DateTime.UtcNow);
            shiftPayloads.Add(shDict);
        }

        if (shiftPayloads.Count > 0)
        {
            var shiftGuids = shiftPayloads.Select(d => d["SyncGuid"]!.ToString()!).ToList();
            var (shCheckOk, shHadJson, existingShifts) = await FetchRemoteMetadataByGuidsAsync("Shifts", shiftGuids).ConfigureAwait(false);
            if (!shCheckOk)
            {
                return (false, 0, skippedCount, "Repair deferred: failed to verify Shifts on Supabase.");
            }
            var missingShiftPayloads = shHadJson
                ? shiftPayloads.Where(d => !existingShifts.ContainsKey(d["SyncGuid"]!.ToString()!)).ToList()
                : shiftPayloads;
            if (missingShiftPayloads.Count > 0)
            {
                var shResp = await _httpClient.SendRequestAsync(HttpMethod.Post, "Shifts", JsonConvert.SerializeObject(missingShiftPayloads), isUpsert: true, onConflict: "SyncGuid").ConfigureAwait(false);
                if (!shResp.IsSuccessStatusCode)
                {
                    var err = await shResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return (false, 0, skippedCount, $"Repair failed pushing Shifts: {err}");
                }
            }
        }

        Dictionary<string, object?> BuildDsmRepairDict(DsmEntry entry, string syncGuid, int? localPrimaryId, string? primaryGuid)
        {
            var d = GetDatabaseValues(context, entry);
            d["SyncGuid"] = syncGuid;
            d["station_id"] = activeStation;
            d["local_id"] = entry.DsmEntryId;
            d["machine_id"] = settings.MachineId;
            d["updated_at"] = SyncTimestampHelper.FormatUtcIso(TryGetEntityAuthorityUpdatedUtc(context, entry) ?? DateTime.UtcNow);
            if (shiftGuidByLocalId.TryGetValue(entry.ShiftId, out var sg))
            {
                d["ShiftId"] = sg;
            }
            d["ReconciledToPumpId"] = localPrimaryId;
            d["ReconciledToPumpGuid"] = primaryGuid;
            return d;
        }

        // Push distinct primaries first (only missing remote ones so newer remote edits are never overwritten),
        // then push slaves with dual-written ReconciledToPumpGuid + integer ReconciledToPumpId.
        var distinctPrimaries = validPairs
            .GroupBy(p => p.Primary.DsmEntryId)
            .Select(g => g.First())
            .Select(p => BuildDsmRepairDict(p.Primary, p.PrimaryGuid, null, null))
            .ToList();

        var primaryGuids = distinctPrimaries.Select(d => d["SyncGuid"]!.ToString()!).ToList();
        var (priCheckOk, priHadJson, existingPrimaries) = await FetchRemoteMetadataByGuidsAsync("DsmEntries", primaryGuids).ConfigureAwait(false);
        if (!priCheckOk)
        {
            return (false, 0, skippedCount, "Repair deferred: failed to verify primary DsmEntries on Supabase.");
        }

        var primariesToPush = priHadJson
            ? distinctPrimaries.Where(d => !existingPrimaries.ContainsKey(d["SyncGuid"]!.ToString()!)).ToList()
            : distinctPrimaries;

        if (primariesToPush.Count > 0)
        {
            var priResp = await SendUpsertBatchWithMissingColumnRetryAsync("DsmEntries", primariesToPush).ConfigureAwait(false);
            if (!priResp.IsSuccessStatusCode)
            {
                var err = await priResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (IsMissingReconciledToPumpGuidColumnError("DsmEntries", err))
                {
                    MarkReconciledToPumpGuidMissing(settings.SupabaseUrl);
                    var migMsg = $"Supabase schema migration required: DsmEntries.ReconciledToPumpGuid column is missing (42703/PGRST204): {err}";
                    SetTablePushError("DsmEntries", migMsg, isConflict: false);
                    return (false, 0, skippedCount, migMsg);
                }
                SetTablePushError("DsmEntries", $"Repair failed pushing primary DsmEntries: {err}", isConflict: false);
                return (false, 0, skippedCount, $"Repair failed pushing primary DsmEntries: {err}");
            }
        }

        var slavePayloads = validPairs
            .Select(p => BuildDsmRepairDict(p.Slave, p.SlaveGuid, p.Slave.ReconciledToPumpId, p.PrimaryGuid))
            .ToList();

        var slaveResp = await SendUpsertBatchWithMissingColumnRetryAsync("DsmEntries", slavePayloads).ConfigureAwait(false);
        if (!slaveResp.IsSuccessStatusCode)
        {
            var err = await slaveResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (IsMissingReconciledToPumpGuidColumnError("DsmEntries", err))
            {
                MarkReconciledToPumpGuidMissing(settings.SupabaseUrl);
                var migMsg = $"Supabase schema migration required: DsmEntries.ReconciledToPumpGuid column is missing (42703/PGRST204): {err}";
                SetTablePushError("DsmEntries", migMsg, isConflict: false);
                return (false, 0, skippedCount, migMsg);
            }
            SetTablePushError("DsmEntries", $"Repair failed pushing connected slaves: {err}", isConflict: false);
            return (false, 0, skippedCount, $"Repair failed pushing connected slaves: {err}");
        }

        await context.SaveChangesAsync().ConfigureAwait(false);
        await MarkRepairDoneFlagAsync(context, metaKey).ConfigureAwait(false);

        var summary = $"Repaired {validPairs.Count} connected slave(s) (skipped {skippedCount}).";
        _logger.Information("Connected slaves ReconciledToPumpGuid repair completed for station {StationId}: {Summary}", activeStation, summary);
        return (true, validPairs.Count, skippedCount, summary);
    }

    private static async Task MarkRepairDoneFlagAsync(FuelProDbContext context, string metaKey)
    {
        var row = await context.AppMeta.FirstOrDefaultAsync(m => m.Key == metaKey).ConfigureAwait(false);
        if (row == null)
        {
            context.AppMeta.Add(new AppMeta { Key = metaKey, Value = "true" });
        }
        else
        {
            row.Value = "true";
        }
        await context.SaveChangesAsync().ConfigureAwait(false);
    }

    private static bool IsPaymentCollectionEffectivelyEmptyInMemory(PaymentCollection? pc)
    {
        if (pc == null) return true;
        bool scalarsZero =
            pc.PhonePeMorning == 0 && pc.PhonePeDay == 0 && pc.PhonePeNight == 0 &&
            pc.PhonePeCardMorning == 0 && pc.PhonePeCardDay == 0 && pc.PhonePeCardNight == 0 &&
            pc.CreditCardMorning == 0 && pc.CreditCardDay == 0 && pc.CreditCardNight == 0 &&
            pc.PetroCardMorning == 0 && pc.PetroCardDay == 0 && pc.PetroCardNight == 0 &&
            pc.CashDeposit == 0 && pc.Others == 0 && pc.CollectionReduction == 0 &&
            string.IsNullOrWhiteSpace(pc.DynamicItemsJson);
        return scalarsZero && (pc.Items == null || pc.Items.Count == 0);
    }

    private async Task<Dictionary<string, List<Dictionary<string, object?>>>> FetchMissingDsmChildrenForRecoveryAsync(
        FuelProDbContext context,
        SyncSettings settings,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        PendingPullConflictState conflictState,
        HashSet<string> touchedDsmEntryGuids,
        Dictionary<string, HashSet<string>> fetchedGuidsByTableThisCycle)
    {
        var recoveredByTable = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(settings.StationId)) return recoveredByTable;
        if (!localToGuid.TryGetValue("DsmEntries", out var dsmLocalToGuid) || dsmLocalToGuid.Count == 0)
            return recoveredByTable;

        var mappedIds = dsmLocalToGuid.Keys.ToList();
        var entries = await context.DsmEntries
            .AsNoTracking()
            .Where(e => mappedIds.Contains(e.DsmEntryId))
            .Include(e => e.NozzleReadings)
            .Include(e => e.PaymentCollection)
                .ThenInclude(p => p!.Items)
            .Include(e => e.CashDenominations)
            .Include(e => e.DebitEntries)
            .Include(e => e.TestingEntries)
            .Include(e => e.Expenses)
            .Include(e => e.PersonalDebtors)
            .Include(e => e.KhandharePetroleumEntries)
            .ToListAsync()
            .ConfigureAwait(false);

        if (entries.Count == 0) return recoveredByTable;

        var childTargets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["NozzleReadings"] = new(StringComparer.OrdinalIgnoreCase),
            ["PaymentCollections"] = new(StringComparer.OrdinalIgnoreCase),
            ["CashDenominations"] = new(StringComparer.OrdinalIgnoreCase),
            ["DebitEntries"] = new(StringComparer.OrdinalIgnoreCase),
            ["TestingEntries"] = new(StringComparer.OrdinalIgnoreCase),
            ["Expenses"] = new(StringComparer.OrdinalIgnoreCase),
            ["DsmPersonalDebtors"] = new(StringComparer.OrdinalIgnoreCase),
            ["KhandharePetroleumEntries"] = new(StringComparer.OrdinalIgnoreCase)
        };

        foreach (var entry in entries)
        {
            if (conflictState.DeferredDsmEntryIds.Contains(entry.DsmEntryId) ||
                conflictState.PendingLogsByRecord.ContainsKey(("DsmEntries", entry.DsmEntryId)))
            {
                continue;
            }
            if (!dsmLocalToGuid.TryGetValue(entry.DsmEntryId, out var dsmGuid) || string.IsNullOrWhiteSpace(dsmGuid))
            {
                continue;
            }

            bool wasTouched = touchedDsmEntryGuids.Contains(dsmGuid);
            bool hasExpectedCollection = entry.TotalInDirect > 0 || entry.TotalCollection > 0;
            bool isSlave = entry.ReconciledToPumpId.HasValue;

            if ((entry.NozzleReadings == null || entry.NozzleReadings.Count == 0) && (entry.GrossSales > 0 || wasTouched))
                childTargets["NozzleReadings"].Add(dsmGuid);
            else if (wasTouched)
                childTargets["NozzleReadings"].Add(dsmGuid);

            if (!isSlave && (entry.PaymentCollection == null || (hasExpectedCollection && IsPaymentCollectionEffectivelyEmptyInMemory(entry.PaymentCollection)) || wasTouched))
                childTargets["PaymentCollections"].Add(dsmGuid);

            if (!isSlave && ((hasExpectedCollection && (entry.CashDenominations == null || entry.CashDenominations.Count == 0)) || wasTouched))
                childTargets["CashDenominations"].Add(dsmGuid);

            if (wasTouched || (entry.TotalCreditors > 0 && (entry.DebitEntries == null || entry.DebitEntries.Count == 0)))
                childTargets["DebitEntries"].Add(dsmGuid);

            if (wasTouched)
            {
                childTargets["TestingEntries"].Add(dsmGuid);
                childTargets["Expenses"].Add(dsmGuid);
                childTargets["KhandharePetroleumEntries"].Add(dsmGuid);
            }

            if (wasTouched || (!isSlave && entry.Mismatch < 0 && (entry.PersonalDebtors == null || entry.PersonalDebtors.Count == 0)))
                childTargets["DsmPersonalDebtors"].Add(dsmGuid);
        }

        var stationEscaped = Uri.EscapeDataString(settings.StationId.Trim());
        const int chunkSize = 40;

        foreach (var (childTable, guidSet) in childTargets)
        {
            if (guidSet.Count == 0 || IsTableKnownAbsentRemote(settings.SupabaseUrl, childTable))
                continue;

            fetchedGuidsByTableThisCycle.TryGetValue(childTable, out var alreadySeenGuids);
            var guidList = guidSet.ToList();
            var tableRows = new List<Dictionary<string, object?>>();

            for (int offset = 0; offset < guidList.Count; offset += chunkSize)
            {
                var chunk = guidList.Skip(offset).Take(chunkSize).Select(Uri.EscapeDataString);
                var endpoint = $"{childTable}?station_id=eq.{stationEscaped}&DsmEntryId=in.({string.Join(",", chunk)})&order=SyncGuid.asc";
                HttpResponseMessage resp;
                try
                {
                    resp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (!resp.IsSuccessStatusCode)
                    continue;

                var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json)) continue;

                var fetchedRows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
                if (fetchedRows == null || fetchedRows.Count == 0) continue;

                foreach (var rawRow in fetchedRows)
                {
                    var normRow = new Dictionary<string, object?>(rawRow, StringComparer.OrdinalIgnoreCase);
                    var sg = GetDictString(normRow, "SyncGuid");
                    if (string.IsNullOrWhiteSpace(sg)) continue;
                    if (alreadySeenGuids != null && alreadySeenGuids.Contains(sg)) continue;
                    tableRows.Add(normRow);
                }
            }

            if (tableRows.Count > 0)
            {
                recoveredByTable[childTable] = tableRows;
                _logger.Information("Child-completeness recovery fetched {Count} missing {Table} row(s) for pulled DSM entries.", tableRows.Count, childTable);
            }
        }

        return recoveredByTable;
    }

    private static async Task<bool> SyncCollectionTypesFromJsonAsync(
        FuelProDbContext context,
        string? collectionTypesJson,
        bool removeMissingNonSystem)
    {
        if (string.IsNullOrWhiteSpace(collectionTypesJson)) return false;
        var types = JsonConvert.DeserializeObject<List<CollectionTypeMaster>>(collectionTypesJson);
        if (types == null || types.Count == 0) return false;

        bool configChanged = false;
        var existingCts = await context.CollectionTypes.ToListAsync();
        var processedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ct in types)
        {
            var existingCt = existingCts.FirstOrDefault(x => string.Equals(x.Code, ct.Code, StringComparison.OrdinalIgnoreCase));
            if (existingCt != null)
            {
                if (existingCt.DisplayName != ct.DisplayName ||
                    existingCt.Category != ct.Category ||
                    existingCt.HasTidBatch != ct.HasTidBatch ||
                    existingCt.HasOtp != ct.HasOtp ||
                    existingCt.DisplayOrder != ct.DisplayOrder ||
                    existingCt.IsActive != ct.IsActive ||
                    existingCt.EnableMorning != ct.EnableMorning ||
                    existingCt.EnableDay != ct.EnableDay ||
                    existingCt.EnableNight != ct.EnableNight)
                {
                    existingCt.DisplayName = ct.DisplayName;
                    existingCt.Category = ct.Category;
                    existingCt.HasTidBatch = ct.HasTidBatch;
                    existingCt.HasOtp = ct.HasOtp;
                    existingCt.DisplayOrder = ct.DisplayOrder;
                    existingCt.IsActive = ct.IsActive;
                    existingCt.EnableMorning = ct.EnableMorning;
                    existingCt.EnableDay = ct.EnableDay;
                    existingCt.EnableNight = ct.EnableNight;
                    configChanged = true;
                }
                processedCodes.Add(existingCt.Code);
            }
            else
            {
                context.CollectionTypes.Add(new CollectionTypeMaster
                {
                    Code = ct.Code,
                    DisplayName = ct.DisplayName,
                    Category = ct.Category,
                    HasTidBatch = ct.HasTidBatch,
                    HasOtp = ct.HasOtp,
                    DisplayOrder = ct.DisplayOrder,
                    IsActive = ct.IsActive,
                    EnableMorning = ct.EnableMorning,
                    EnableDay = ct.EnableDay,
                    EnableNight = ct.EnableNight,
                    IsSystem = ct.IsSystem,
                    CreatedAt = DateTime.Now
                });
                processedCodes.Add(ct.Code);
                configChanged = true;
            }
        }

        foreach (var existing in existingCts)
        {
            bool shouldRemove = removeMissingNonSystem
                ? (!existing.IsSystem && !processedCodes.Contains(existing.Code))
                : !processedCodes.Contains(existing.Code);
            if (shouldRemove && !types.Any(t => string.Equals(t.Code, existing.Code, StringComparison.OrdinalIgnoreCase)))
            {
                context.CollectionTypes.Remove(existing);
                configChanged = true;
            }
        }

        return configChanged;
    }

    private static string? GetDictString(Dictionary<string, object?> dict, string key)
    {
        if (dict.TryGetValue(key, out var val) && val != null)
        {
            return val.ToString()?.Trim();
        }
        return null;
    }

    private async Task<bool> HasPendingOfflineDsmUsersAsync()
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
            return await context.DsmUsers.AsNoTracking()
                .AnyAsync(u => !u.IsCloudAuthSynced || !string.IsNullOrEmpty(u.PendingSyncPasswordProtected))
                .ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> TryProvisionPendingOfflineDsmUsersAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();
        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        return await ProvisionPendingOfflineDsmUsersAsync(context, settings).ConfigureAwait(false);
    }

    private async Task<bool> ProvisionPendingOfflineDsmUsersAsync(FuelProDbContext context, SyncSettings settings)
    {
        var pendingUsers = await context.DsmUsers
            .Where(u => !u.IsCloudAuthSynced || !string.IsNullOrEmpty(u.PendingSyncPasswordProtected))
            .OrderBy(u => u.DsmUserId)
            .ToListAsync()
            .ConfigureAwait(false);
        if (pendingUsers.Count == 0) return false;

        if (!settings.SyncEnabled ||
            string.IsNullOrWhiteSpace(settings.SupabaseUrl) ||
            string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
        {
            return false;
        }

        var authAdmin = _serviceProvider.GetService<DsmAuthAdminService>();
        if (authAdmin == null)
        {
            _logger.Warning("DsmAuthAdminService is unavailable in DI; retaining {Count} pending DSM cloud provisioning item(s).", pendingUsers.Count);
            return false;
        }

        bool anyUpdated = false;
        foreach (var user in pendingUsers)
        {
            bool hasPendingPw = !string.IsNullOrEmpty(user.PendingSyncPasswordProtected);
            string? plainPw = null;
            if (hasPendingPw)
            {
                try
                {
                    plainPw = OfflineCredentialProtector.Unprotect(user.PendingSyncPasswordProtected);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Could not decrypt protected pending DSM password for {EmployeeCode} ({FullName}). Re-enter password via Edit if needed.",
                        user.EmployeeCode, user.FullName);
                    continue;
                }
            }

            if (hasPendingPw && !string.IsNullOrEmpty(plainPw))
            {
                if (string.IsNullOrWhiteSpace(user.AuthUserId))
                {
                    var createRes = await authAdmin.CreateDsmAuthUserDetailedAsync(
                        user.Email,
                        user.MobileNumber,
                        plainPw,
                        user.FullName,
                        user.EmployeeCode).ConfigureAwait(false);

                    if (!createRes.Success || string.IsNullOrWhiteSpace(createRes.Data))
                    {
                        if (createRes.FailureKind is not DsmCloudAuthFailureKind.NetworkUnavailable
                            and not DsmCloudAuthFailureKind.SyncDisabled
                            and not DsmCloudAuthFailureKind.OperatorSessionMissingOrExpired
                            and not DsmCloudAuthFailureKind.DeveloperSessionRequired)
                        {
                            SetTablePushError("DsmUsers", createRes.Error, isConflict: false);
                        }
                        _logger.Warning("Deferred cloud provisioning for DSM {FullName} ({Kind}): {Error}",
                            user.FullName, createRes.FailureKind, createRes.Error);
                        continue;
                    }

                    user.AuthUserId = createRes.Data;
                }
                else
                {
                    var updateRes = await authAdmin.UpdateDsmAuthUserProfileDetailedAsync(
                        user.AuthUserId,
                        user.FullName,
                        user.EmployeeCode,
                        user.MobileNumber,
                        user.Email,
                        plainPw).ConfigureAwait(false);

                    if (!updateRes.Success)
                    {
                        _logger.Warning("Deferred cloud password/profile sync for DSM {FullName} ({Kind}): {Error}",
                            user.FullName, updateRes.FailureKind, updateRes.Error);
                        continue;
                    }
                }

                if (!user.IsActive)
                {
                    await authAdmin.ToggleDsmAuthUserActiveDetailedAsync(user.AuthUserId, false).ConfigureAwait(false);
                }

                user.PendingSyncPasswordProtected = null;
                user.IsCloudAuthSynced = true;
                context.Entry(user).State = EntityState.Modified;
                await context.SaveChangesAsync().ConfigureAwait(false);
                anyUpdated = true;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(user.AuthUserId))
                {
                    var profileRes = await authAdmin.UpdateDsmAuthUserProfileDetailedAsync(
                        user.AuthUserId,
                        user.FullName,
                        user.EmployeeCode,
                        user.MobileNumber,
                        user.Email,
                        newPassword: null).ConfigureAwait(false);
                    var activeRes = await authAdmin.ToggleDsmAuthUserActiveDetailedAsync(
                        user.AuthUserId,
                        user.IsActive).ConfigureAwait(false);

                    if (!profileRes.Success || !activeRes.Success)
                    {
                        _logger.Warning("Deferred profile/active cloud update for DSM {FullName} pending retry.", user.FullName);
                        continue;
                    }
                }

                user.PendingSyncPasswordProtected = null;
                user.IsCloudAuthSynced = true;
                context.Entry(user).State = EntityState.Modified;
                await context.SaveChangesAsync().ConfigureAwait(false);
                anyUpdated = true;
            }
        }

        if (anyUpdated)
        {
            var remaining = await context.DsmUsers.AsNoTracking()
                .CountAsync(u => !u.IsCloudAuthSynced || !string.IsNullOrEmpty(u.PendingSyncPasswordProtected))
                .ConfigureAwait(false);
            if (remaining == 0)
            {
                _lastPushErrorsByTable.TryRemove("DsmUsers", out _);
            }
        }

        return anyUpdated;
    }

    private Task PerformPushAsync(SyncSettings settings)
        => PerformPushCoreAsync(settings, ignoreConflictBackoff: false, targetTables: null);

    private Task PerformPushAsync(SyncSettings settings, bool ignoreConflictBackoff)
        => PerformPushCoreAsync(settings, ignoreConflictBackoff, targetTables: null);

    private async Task PerformPushCoreAsync(
        SyncSettings settings,
        bool ignoreConflictBackoff,
        IReadOnlySet<string>? targetTables,
        HashSet<(string TableName, int RecordId)>? confirmedPushedRecords = null)
    {
        using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();

        List<SyncChangeLog> pendingLogs;
        if (targetTables != null)
        {
            var rawTargetPending = await context.SyncChangeLogs
                .Where(l => !l.IsSynced && !l.NeedsReview)
                .OrderBy(l => l.Id)
                .ToListAsync()
                .ConfigureAwait(false);
            pendingLogs = rawTargetPending
                .Where(l => targetTables.Contains(l.TableName) && SyncedTables.Contains(l.TableName))
                .ToList();

            foreach (var t in targetTables)
            {
                _lastPushErrorsByTable.TryRemove(t, out _);
            }
            RefreshPushErrorSummary();

            bool hasPendingDsmTarget = targetTables.Contains("DsmUsers") &&
                await context.DsmUsers.AsNoTracking()
                    .AnyAsync(u => !u.IsCloudAuthSynced || !string.IsNullOrEmpty(u.PendingSyncPasswordProtected))
                    .ConfigureAwait(false);

            if (pendingLogs.Count == 0 && !hasPendingDsmTarget)
            {
                return;
            }
        }
        else
        {
            // Fetch logs that are pending
            var allPendingLogs = await context.SyncChangeLogs
                .Where(l => !l.IsSynced && !l.NeedsReview)
                .OrderBy(l => l.Id)
                .ToListAsync()
                .ConfigureAwait(false);

            // Option 4: Mark Mitali DsmQrPayments logs as locally retained (not pushed to cloud)
            var qrLogs = allPendingLogs.Where(l => l.TableName == "DsmQrPayments").ToList();
            if (qrLogs.Count > 0)
            {
                var qrLogIds = qrLogs.Select(l => l.Id).ToList();
                var paramPlaceholders = string.Join(",", qrLogIds.Select((_, i) => $"@p{i}"));
                var sql = "UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = NULL, RecordGuid = CASE WHEN RecordGuid IS NULL OR RecordGuid = '' THEN 'LOCAL_RETAINED' WHEN RecordGuid LIKE '%LOCAL_RETAINED%' THEN RecordGuid ELSE RecordGuid || ':LOCAL_RETAINED' END WHERE Id IN (" + paramPlaceholders + ")";
                var parameters = qrLogIds.Select((id, i) => new Microsoft.Data.Sqlite.SqliteParameter($"@p{i}", id)).ToArray();
                await context.Database.ExecuteSqlRawAsync(sql, parameters).ConfigureAwait(false);
            }

            // Mark changes for other non-synced internal/configuration tables as handled to prevent accumulation (preserves original behavior)
            var otherIgnoredLogs = allPendingLogs.Where(l => !SyncedTables.Contains(l.TableName) && l.TableName != "DsmQrPayments").ToList();
            if (otherIgnoredLogs.Count > 0)
            {
                var ignoredLogIds = otherIgnoredLogs.Select(l => l.Id).ToList();
                var idsCsv = string.Join(",", ignoredLogIds);
                await context.Database.ExecuteSqlRawAsync(
                    $"UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = '{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}' WHERE Id IN ({idsCsv})").ConfigureAwait(false);
            }

            pendingLogs = allPendingLogs.Where(l => SyncedTables.Contains(l.TableName)).ToList();
            bool hasPendingOfflineDsmUsers = await context.DsmUsers.AsNoTracking()
                .AnyAsync(u => !u.IsCloudAuthSynced || !string.IsNullOrEmpty(u.PendingSyncPasswordProtected))
                .ConfigureAwait(false);

            if (pendingLogs.Count == 0 && !hasPendingOfflineDsmUsers)
            {
                ClearAllPushErrors();
                _deferredConflictCooldowns.Clear();
                UpdateStatus(settings.LastSyncTime, 0, true, "Synced");
                return;
            }

            ClearAllPushErrors();
        }

        bool provisionedAnyDsmUser = false;
        if (targetTables == null || targetTables.Contains("DsmUsers"))
        {
            provisionedAnyDsmUser = await ProvisionPendingOfflineDsmUsersAsync(context, settings).ConfigureAwait(false);
        }

        if (provisionedAnyDsmUser)
        {
            var refreshedPending = await context.SyncChangeLogs
                .Where(l => !l.IsSynced && !l.NeedsReview)
                .OrderBy(l => l.Id)
                .ToListAsync()
                .ConfigureAwait(false);
            pendingLogs = targetTables != null
                ? refreshedPending.Where(l => targetTables.Contains(l.TableName) && SyncedTables.Contains(l.TableName)).ToList()
                : refreshedPending.Where(l => SyncedTables.Contains(l.TableName)).ToList();
        }

        if (pendingLogs.Count == 0)
        {
            var remainingPendingUsers = await context.DsmUsers.AsNoTracking()
                .CountAsync(u => !u.IsCloudAuthSynced || !string.IsNullOrEmpty(u.PendingSyncPasswordProtected))
                .ConfigureAwait(false);
            var remainingTotal = await GetSyncedTablesPendingCountAsync(context).ConfigureAwait(false) + remainingPendingUsers;
            var hasErr = _lastPushErrorsByTable.TryGetValue("DsmUsers", out var dsmErrInfo);
            if (remainingPendingUsers > 0 && hasErr && !string.IsNullOrWhiteSpace(dsmErrInfo.Message))
            {
                UpdateStatus(settings.LastSyncTime, remainingTotal, false, dsmErrInfo.Message);
            }
            else
            {
                UpdateStatus(settings.LastSyncTime, remainingTotal, true, remainingTotal == 0 ? "Synced" : "Sync Pending");
            }
            return;
        }

        var pendingCount = pendingLogs.Count;
        var totalPendingCount = targetTables != null
            ? await GetSyncedTablesPendingCountAsync(context).ConfigureAwait(false)
            : pendingCount;

        // In Multi-Computer mode, verify device authorization immediately before pushing data to cloud
        if (settings.MultiComputerEnabled && _pairingService != null && !string.IsNullOrEmpty(settings.StationId) && !string.IsNullOrEmpty(settings.MachineId))
        {
            var (isAuthorized, reason) = await _pairingService.CheckDeviceAuthorizationAsync(settings.StationId, settings.MachineId).ConfigureAwait(false);
            if (!isAuthorized)
            {
                _logger.Warning("PerformPushAsync aborted: Workstation {MachineId} authorization is revoked: {Reason}. Local pending changes ({Count}) retained safely.",
                    settings.MachineId, reason, totalPendingCount);
                UpdateStatus(settings.LastSyncTime, totalPendingCount, false, $"Access Revoked: {reason}");
                return;
            }
        }

        bool syncingStatusAnnounced = false;
        void AnnounceSyncingIfNeeded()
        {
            if (syncingStatusAnnounced) return;
            syncingStatusAnnounced = true;
            UpdateStatus(settings.LastSyncTime, totalPendingCount, true, "Syncing...");
        }

        // Load existing SyncIdMappings into memory for FK translation (station-scoped across synced tables)
        var activeStationTrim = (settings.StationId ?? string.Empty).Trim();
        var allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync().ConfigureAwait(false);
        var stationProvenanceLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStationTrim && l.StationId != settings.StationId)
            .ToListAsync()
            .ConfigureAwait(false);
        var localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, stationProvenanceLogs);
        var guidOwners = allMappings
            .Where(m => !string.IsNullOrWhiteSpace(m.RemoteGuid))
            .GroupBy(m => $"{m.TableName}\0{m.RemoteGuid.Trim()}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.Id).First(), StringComparer.OrdinalIgnoreCase);

        // Track which SyncGuids have been confirmed pushed to Supabase in this cycle
        var pushedGuids = new HashSet<string>();

        // Group by TableName and order by dependency so parent tables are pushed before child tables
        var groups = pendingLogs
            .GroupBy(l => l.TableName)
            .OrderBy(g => GetPushOrderIndex(g.Key));

        foreach (var group in groups)
        {
            var tableName = group.Key;
            var activeStationForGroup = (settings.StationId ?? string.Empty).Trim();
            var groupUtcNow = _utcNowProvider();
            if (!ignoreConflictBackoff && string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && IsReconciledToPumpGuidMarkedMissing(settings.SupabaseUrl))
            {
                var missingColMsg = "Supabase schema migration required: DsmEntries.ReconciledToPumpGuid column is missing (42703/PGRST204). Run 20261208_dsmentries_reconciled_to_pump_guid_additive.sql and then trigger Repair Connected Slaves.";
                SetTablePushError(tableName, missingColMsg, isConflict: false);
                _logger.Warning("PerformPushAsync skipping DsmEntries push because ReconciledToPumpGuid column was reported missing on {Url}.", settings.SupabaseUrl);
                continue;
            }
            if (!ignoreConflictBackoff && TryGetActiveTransientBackoff(tableName, activeStationForGroup, groupUtcNow, out var activeBackoff))
            {
                SetTablePushError(tableName, activeBackoff.ErrorMessage, isConflict: false);
                _logger.Debug(
                    "PerformPushAsync skipping table {Table} during transient backoff until {NextRetryUtc:o} (failures={Failures}).",
                    tableName, activeBackoff.NextRetryUtc, activeBackoff.ConsecutiveFailures);
                continue;
            }
            
            // 1. Process Deletes first — target by SyncGuid with verified tombstone and immediate acknowledgment
            var deletes = group.Where(l => l.Operation == "DELETE").ToList();
            foreach (var del in deletes)
            {
                var targetRecordGuid = GetExistingSyncGuid(localToGuid, tableName, del.RecordId);
                if (string.IsNullOrEmpty(targetRecordGuid))
                {
                    targetRecordGuid = del.RecordGuid;
                }

                if (string.IsNullOrEmpty(targetRecordGuid))
                {
                    _logger.Warning("Push DELETE: No SyncGuid or RecordGuid mapping found for {Table} LocalId={Id}. Acknowledging local log to avoid infinite loop.", tableName, del.RecordId);
                    await context.Database.ExecuteSqlRawAsync(
                        "UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = {0} WHERE Id = {1}",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), del.Id);
                    continue;
                }

                // Step 1: Ensure the tombstone is confirmed in SyncChangeLogs
                bool tombstoneOk = await RecordSyncChangeLogTombstoneAsync(del, targetRecordGuid, settings);
                if (!tombstoneOk)
                {
                    SetTablePushError(tableName, $"Tombstone unconfirmed for {tableName} SyncGuid={targetRecordGuid}", isConflict: false);
                    _logger.Warning("Push DELETE: Tombstone unconfirmed for {Table} SyncGuid={Guid}. Retaining pending.", tableName, targetRecordGuid);
                    continue; // Retain pending
                }

                AnnounceSyncingIfNeeded();

                var effectiveDelStation = !string.IsNullOrWhiteSpace(del.StationId)
                    ? del.StationId.Trim()
                    : activeStationForGroup;
                var stationDeleteFilter = !string.IsNullOrWhiteSpace(effectiveDelStation)
                    ? $"&station_id=eq.{Uri.EscapeDataString(effectiveDelStation)}"
                    : string.Empty;

                // Step 2: Execute remote DELETE for intended record scoped by SyncGuid + station_id
                var response = await _httpClient.SendRequestAsync(HttpMethod.Delete, $"{tableName}?SyncGuid=eq.{targetRecordGuid}{stationDeleteFilter}");
                bool deleteConfirmed = false;

                if (response.IsSuccessStatusCode)
                {
                    deleteConfirmed = true;
                }
                else if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // HTTP 404 safeguard: Verify target row genuinely absent before treating as success
                    try
                    {
                        var verifyGet = await _httpClient.SendRequestAsync(HttpMethod.Get, $"{tableName}?SyncGuid=eq.{targetRecordGuid}{stationDeleteFilter}&select=SyncGuid&limit=1");
                        if (verifyGet.IsSuccessStatusCode)
                        {
                            var getBody = await verifyGet.Content.ReadAsStringAsync();
                            if (string.IsNullOrWhiteSpace(getBody) || getBody.Trim() == "[]")
                            {
                                _logger.Information("Push DELETE: Target row SyncGuid={Guid} verified absent from Supabase {Table}. Idempotent deletion confirmed.", targetRecordGuid, tableName);
                                deleteConfirmed = true;
                            }
                            else
                            {
                                _logger.Warning("Push DELETE: Row exists in {Table} despite 404 on DELETE. Retaining pending.", tableName);
                            }
                        }
                        else
                        {
                            _logger.Warning("Push DELETE: Verification GET returned {StatusCode} for table {Table}. Preserving error.", verifyGet.StatusCode, tableName);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "Push DELETE: Exception during 404 verification for {Table} SyncGuid={Guid}", tableName, targetRecordGuid);
                    }
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync();
                    _logger.Warning("Failed to delete record SyncGuid={Guid} in Supabase table {Table} (HTTP {StatusCode}): {Error}",
                        targetRecordGuid, tableName, response.StatusCode, error);
                }

                if (!deleteConfirmed)
                {
                    SetTablePushError(tableName, $"Failed to delete {tableName} SyncGuid={targetRecordGuid} on remote.", isConflict: response.StatusCode == System.Net.HttpStatusCode.Conflict);
                    continue; // Retain pending
                }

                // Step 3: Atomically update local synchronization state in SQLite transaction
                try
                {
                    using var tx = await context.Database.BeginTransactionAsync();

                    var candidateMappingsToRemove = await context.SyncIdMappings
                        .Where(m => m.TableName == tableName && (m.LocalId == del.RecordId || m.RemoteGuid == targetRecordGuid))
                        .ToListAsync();
                    var mappingsToRemove = SelectStationOwnedMappingsForRemoval(
                        candidateMappingsToRemove,
                        tableName,
                        del.RecordId,
                        targetRecordGuid,
                        effectiveDelStation,
                        stationProvenanceLogs);
                    if (mappingsToRemove.Count > 0)
                    {
                        context.SyncIdMappings.RemoveRange(mappingsToRemove);
                        await context.SaveChangesAsync();
                    }
                    if (localToGuid.TryGetValue(tableName, out var lDelMap) &&
                        lDelMap.TryGetValue(del.RecordId, out var cachedDelGuid) &&
                        mappingsToRemove.Any(m => string.Equals((m.RemoteGuid ?? string.Empty).Trim(), (cachedDelGuid ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        lDelMap.Remove(del.RecordId);
                    }

                    await context.Database.ExecuteSqlRawAsync(
                        "UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = {0} WHERE Id = {1}",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), del.Id);

                    await tx.CommitAsync();
                    confirmedPushedRecords?.Add((tableName, del.RecordId));
                    _logger.Debug("Push DELETE: Successfully acknowledged local DELETE for {Table} LocalId={Id} RecordGuid={Guid}", tableName, del.RecordId, targetRecordGuid);
                }
                catch (Exception txEx)
                {
                    _logger.Error(txEx, "Failed to atomically acknowledge local DELETE for {Table} LocalId={Id}. Retryability preserved.", tableName, del.RecordId);
                }
            }

            // 2. Process Upserts (inserts/updates) in a batch
            var upsertLogs = group.Where(l => l.Operation == "INSERT" || l.Operation == "UPDATE").ToList();
            if (upsertLogs.Count > 0)
            {
                // Filter to get only the latest operation per record to avoid redundant requests
                var latestOps = upsertLogs
                    .GroupBy(l => l.RecordId)
                    .Select(g => g.Last())
                    .ToList();

                var recordsToUpsert = new List<Dictionary<string, object?>>();
                var itemByDict = new Dictionary<Dictionary<string, object?>, (SyncChangeLog Op, string SyncGuid, DateTime LocalAuthorityUtc)>(ReferenceEqualityComparer.Instance);
                var deferredConflictRecordIds = new HashSet<int>();
                var failedRecordIds = new HashSet<int>();
                bool abortWholeTableUpsert = false;

                var entityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == tableName);
                if (entityType != null)
                {
                    // Collect existing remote mappings BEFORE preparing payloads so we can detect stale overwrites cleanly
                    var candidatePushItems = new List<(SyncChangeLog Op, object Record, Dictionary<string, object?> Dict, string SyncGuid, bool WasPreviouslyMapped, DateTime LocalAuthorityUtc)>();
                    var guidsToVerifyRemote = new List<string>();

                    // ── Translate FK integer IDs → parent SyncGuids ──
                    var slavePrimaryDeps = new Dictionary<int, (int PrimaryLocalId, string PrimaryGuid)>();
                    var rejectedForeignKeyRecordIds = new HashSet<int>();
                    var missingParents = new Dictionary<string, Dictionary<int, Dictionary<string, object?>>>();

                    var activeStation = (settings.StationId ?? string.Empty).Trim();
                    var utcNow = _utcNowProvider();

                    foreach (var op in latestOps)
                    {
                        var record = await context.FindAsync(entityType.ClrType, op.RecordId);
                        if (record != null)
                        {
                            var entityUpdatedUtc = TryGetEntityAuthorityUpdatedUtc(context, record);
                            var logCreatedUtc = SyncTimestampHelper.ToUtcDateTime(op.CreatedAt, SyncTimestampSemantics.LocalInstant);
                            var localAuthorityUtc = entityUpdatedUtc ?? logCreatedUtc;

                            bool hasStationScopedMapping = localToGuid.TryGetValue(tableName, out var existingTableMap)
                                && existingTableMap.ContainsKey(op.RecordId);

                            // Preserve any pre-existing SyncChangeLog.RecordGuid if it belongs to another
                            // station rather than silently generating a new SyncGuid or overwriting remote state.
                            string? explicitOpRecordGuid = string.IsNullOrWhiteSpace(op.RecordGuid)
                                ? upsertLogs.Where(l => l.RecordId == op.RecordId && !string.IsNullOrWhiteSpace(l.RecordGuid))
                                    .Select(l => l.RecordGuid!.Trim())
                                    .LastOrDefault()
                                : op.RecordGuid.Trim();
                            string syncGuid;
                            bool wasPreviouslyMapped;
                            if (!hasStationScopedMapping && explicitOpRecordGuid != null)
                            {
                                var ownerKey = $"{tableName}\0{explicitOpRecordGuid}";
                                guidOwners.TryGetValue(ownerKey, out var guidOwner);
                                bool mappingOwnedByOtherStation = guidOwner != null
                                    && !string.IsNullOrWhiteSpace(guidOwner.StationId)
                                    && !string.Equals(guidOwner.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase);
                                string? syncedLogOwnerStation = stationProvenanceLogs
                                    .Where(l => string.Equals(l.TableName, tableName, StringComparison.OrdinalIgnoreCase)
                                                && l.IsSynced
                                                && !string.IsNullOrWhiteSpace(l.StationId)
                                                && !string.Equals(l.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase)
                                                && (string.Equals((l.RecordGuid ?? string.Empty).Trim(), explicitOpRecordGuid, StringComparison.OrdinalIgnoreCase)
                                                    || (l.RecordId == op.RecordId && guidOwner != null && string.Equals((guidOwner.RemoteGuid ?? string.Empty).Trim(), explicitOpRecordGuid, StringComparison.OrdinalIgnoreCase))))
                                    .Select(l => l.StationId!.Trim())
                                    .FirstOrDefault();

                                if (mappingOwnedByOtherStation || !string.IsNullOrWhiteSpace(syncedLogOwnerStation))
                                {
                                    var ownerStationName = guidOwner?.StationId ?? syncedLogOwnerStation ?? "unknown";
                                    var crossMsg = $"Cross-station conflict pushing {tableName} LocalId={op.RecordId}: SyncGuid {explicitOpRecordGuid} belongs to station '{ownerStationName}', not active station '{activeStation}'.";
                                    deferredConflictRecordIds.Add(op.RecordId);
                                    var effectiveCrossMsg = crossMsg;

                                    if (!ignoreConflictBackoff
                                        && TryGetActiveConflictCooldown(tableName, op.RecordId, activeStation, explicitOpRecordGuid, op.Id, localAuthorityUtc, utcNow, out var cachedCooldown))
                                    {
                                        effectiveCrossMsg = cachedCooldown.ErrorMessage;
                                    }
                                    else
                                    {
                                        RecordDeferredConflictCooldown(tableName, op.RecordId, activeStation, explicitOpRecordGuid, op.Id, localAuthorityUtc, null, crossMsg, utcNow);
                                        _logger.Warning(
                                            "Push conflict deferred (cross-station {Table} mapping preserved): Table={Table}, LocalId={Id}, SyncGuid={Guid}, OwningStation={OwnerStation}, ActiveStation={ActiveStation}",
                                            tableName, tableName, op.RecordId, explicitOpRecordGuid, ownerStationName, activeStation);
                                    }
                                    SetTablePushError(tableName, effectiveCrossMsg, isConflict: true);
                                    continue;
                                }

                                if (tableName == "Settings")
                                {
                                    syncGuid = explicitOpRecordGuid;
                                    wasPreviouslyMapped = true;
                                }
                                else
                                {
                                    wasPreviouslyMapped = hasStationScopedMapping;
                                    syncGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, tableName, op.RecordId, settings);
                                }
                            }
                            else
                            {
                                wasPreviouslyMapped = hasStationScopedMapping;
                                syncGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, tableName, op.RecordId, settings);
                            }

                            if (!ignoreConflictBackoff
                                && TryGetActiveConflictCooldown(tableName, op.RecordId, activeStation, syncGuid, op.Id, localAuthorityUtc, utcNow, out var activeCooldown))
                            {
                                deferredConflictRecordIds.Add(op.RecordId);
                                SetTablePushError(tableName, activeCooldown.ErrorMessage, isConflict: true);
                                continue;
                            }

                            var dict = GetDatabaseValues(context, record);
                            dict["SyncGuid"] = syncGuid;
                            if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                            {
                                // Mixed batches must always carry ReconciledToPumpGuid on every object (null for primaries).
                                dict["ReconciledToPumpGuid"] = null;
                            }

                            if (wasPreviouslyMapped || string.Equals(op.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase))
                            {
                                guidsToVerifyRemote.Add(syncGuid);
                            }

                            // ── Translate FK integer IDs → parent SyncGuids ──
                            bool fkTranslationBlocked = false;
                            if (FkConfigByTable.TryGetValue(tableName, out var fkMappings))
                            {
                                foreach (var fk in fkMappings)
                                {
                                    if (dict.TryGetValue(fk.FkProperty, out var fkVal) && fkVal != null)
                                    {
                                        var localFkId = Convert.ToInt32(fkVal);
                                        // For nullable FKs, 0 means null
                                        if (localFkId == 0)
                                        {
                                            if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                                                string.Equals(fk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                                            {
                                                dict["ReconciledToPumpId"] = null;
                                                dict["ReconciledToPumpGuid"] = null;
                                            }
                                            continue;
                                        }

                                        if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals(fk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                                        {
                                            if (localFkId == op.RecordId)
                                            {
                                                var selfRefMsg = $"Skipped self-referencing slave DsmEntries LocalId={op.RecordId} (ReconciledToPumpId={localFkId} equals own id).";
                                                _logger.Warning(selfRefMsg);
                                                failedRecordIds.Add(op.RecordId);
                                                SetTablePushError(tableName, selfRefMsg, isConflict: false);
                                                fkTranslationBlocked = true;
                                                break;
                                            }

                                            var primaryTarget = await context.DsmEntries
                                                .AsNoTracking()
                                                .FirstOrDefaultAsync(e => e.DsmEntryId == localFkId)
                                                .ConfigureAwait(false);
                                            if (primaryTarget == null)
                                            {
                                                var missingPrimaryMsg = $"Blocked pushing slave DsmEntries LocalId={op.RecordId}: referenced local primary DsmEntryId={localFkId} does not exist.";
                                                failedRecordIds.Add(op.RecordId);
                                                SetTablePushError(tableName, missingPrimaryMsg, isConflict: false);
                                                _logger.Warning(missingPrimaryMsg);
                                                fkTranslationBlocked = true;
                                                break;
                                            }

                                            if (record is DsmEntry slaveEntry &&
                                                (primaryTarget.ReconciledToPumpId.HasValue ||
                                                 primaryTarget.ShiftId != slaveEntry.ShiftId ||
                                                 !string.Equals((primaryTarget.DsmName ?? string.Empty).Trim(), (slaveEntry.DsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)))
                                            {
                                                var mismatchPrimaryMsg =
                                                    $"Blocked pushing slave DsmEntries LocalId={op.RecordId} (ShiftId={slaveEntry.ShiftId}, Dsm='{slaveEntry.DsmName}'): local primary DsmEntryId={localFkId} differs (ShiftId={primaryTarget.ShiftId}, Dsm='{primaryTarget.DsmName}', ReconciledToPumpId={primaryTarget.ReconciledToPumpId}). Refusing raw local_id attachment.";
                                                deferredConflictRecordIds.Add(op.RecordId);
                                                SetTablePushError(tableName, mismatchPrimaryMsg, isConflict: true);
                                                RecordDeferredConflictCooldown(tableName, op.RecordId, activeStation, syncGuid, op.Id, localAuthorityUtc, null, mismatchPrimaryMsg, utcNow);
                                                _logger.Warning(mismatchPrimaryMsg);
                                                fkTranslationBlocked = true;
                                                break;
                                            }

                                            var primaryScopedMappings = allMappings
                                                .Where(m => string.Equals(m.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && m.LocalId == localFkId)
                                                .ToList();
                                            var selectedPrimaryMap = SelectStationScopedMapping(primaryScopedMappings, "DsmEntries", localFkId, activeStation, stationProvenanceLogs);
                                            bool primaryHasOnlyForeignMappings = selectedPrimaryMap == null && primaryScopedMappings.Count > 0;
                                            if (primaryHasOnlyForeignMappings)
                                            {
                                                var crossPrimaryMsg = $"Cross-station conflict pushing slave DsmEntries LocalId={op.RecordId}: primary DsmEntryId={localFkId} belongs to another station.";
                                                deferredConflictRecordIds.Add(op.RecordId);
                                                SetTablePushError(tableName, crossPrimaryMsg, isConflict: true);
                                                RecordDeferredConflictCooldown(tableName, op.RecordId, activeStation, syncGuid, op.Id, localAuthorityUtc, null, crossPrimaryMsg, utcNow);
                                                _logger.Warning(crossPrimaryMsg);
                                                fkTranslationBlocked = true;
                                                break;
                                            }

                                            var distinctStationPrimaryGuids = primaryScopedMappings
                                                .Where(m => !string.IsNullOrWhiteSpace(m.RemoteGuid) &&
                                                            (string.IsNullOrWhiteSpace(m.StationId) ||
                                                             string.IsNullOrWhiteSpace(activeStation) ||
                                                             string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase)))
                                                .Select(m => m.RemoteGuid.Trim())
                                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                                .ToList();
                                            if (distinctStationPrimaryGuids.Count > 1)
                                            {
                                                var ambigMsg = $"Ambiguous primary DsmEntryId={localFkId} mappings ({distinctStationPrimaryGuids.Count} SyncGuids) for slave DsmEntries LocalId={op.RecordId}. Deferring without guessing.";
                                                deferredConflictRecordIds.Add(op.RecordId);
                                                SetTablePushError(tableName, ambigMsg, isConflict: true);
                                                RecordDeferredConflictCooldown(tableName, op.RecordId, activeStation, syncGuid, op.Id, localAuthorityUtc, null, ambigMsg, utcNow);
                                                _logger.Warning(ambigMsg);
                                                fkTranslationBlocked = true;
                                                break;
                                            }
                                        }

                                        var parentGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, fk.ReferencedTable, localFkId, settings);
                                        if (!Guid.TryParse(parentGuid, out _))
                                        {
                                            var invalidGuidMsg = $"Refusing to push {tableName} LocalId={op.RecordId}: resolved non-GUID parent reference '{parentGuid}' for {fk.FkProperty}.";
                                            failedRecordIds.Add(op.RecordId);
                                            SetTablePushError(tableName, invalidGuidMsg, isConflict: false);
                                            _logger.Warning(invalidGuidMsg);
                                            fkTranslationBlocked = true;
                                            break;
                                        }

                                        if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals(fk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                                        {
                                            if (string.Equals(parentGuid, syncGuid, StringComparison.OrdinalIgnoreCase))
                                            {
                                                var selfGuidMsg = $"Skipped self-referencing slave DsmEntries LocalId={op.RecordId} (resolved primary GUID equals own SyncGuid).";
                                                _logger.Warning(selfGuidMsg);
                                                failedRecordIds.Add(op.RecordId);
                                                SetTablePushError(tableName, selfGuidMsg, isConflict: false);
                                                fkTranslationBlocked = true;
                                                break;
                                            }

                                            // Dual-write additive ReconciledToPumpGuid + integer ReconciledToPumpId for older clients.
                                            dict["ReconciledToPumpGuid"] = parentGuid;
                                            dict["ReconciledToPumpId"] = localFkId;
                                            slavePrimaryDeps[op.RecordId] = (localFkId, parentGuid);
                                        }
                                        else
                                        {
                                            // Replace the integer FK with the parent's SyncGuid
                                            dict[fk.FkProperty] = parentGuid;
                                        }

                                        // Check if this parent was already pushed in this cycle or is in the current pending batch
                                        if (!pushedGuids.Contains(parentGuid))
                                        {
                                            // Check if the parent is in the current pending logs (will be pushed as part of its own group)
                                            var parentIsPending = pendingLogs.Any(l => l.TableName == fk.ReferencedTable && l.RecordId == localFkId && !l.IsSynced);
                                            if (!parentIsPending)
                                            {
                                                if (!missingParents.ContainsKey(fk.ReferencedTable))
                                                    missingParents[fk.ReferencedTable] = new Dictionary<int, Dictionary<string, object?>>();

                                                if (!missingParents[fk.ReferencedTable].ContainsKey(localFkId))
                                                {
                                                    var parentEntityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == fk.ReferencedTable);
                                                    if (parentEntityType != null)
                                                    {
                                                        var parentRecord = await context.FindAsync(parentEntityType.ClrType, localFkId);
                                                        if (parentRecord != null)
                                                        {
                                                            var parentDict = GetDatabaseValues(context, parentRecord);
                                                            var parentAuthorityUtc = TryGetEntityAuthorityUpdatedUtc(context, parentRecord);
                                                            parentDict["SyncGuid"] = parentGuid;
                                                            parentDict["station_id"] = settings.StationId;
                                                            parentDict["local_id"] = localFkId;
                                                            parentDict["machine_id"] = settings.MachineId;
                                                            parentDict["updated_at"] = SyncTimestampHelper.FormatUtcIso(parentAuthorityUtc ?? DateTime.UtcNow);
                                                            if (string.Equals(fk.ReferencedTable, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                                                            {
                                                                parentDict["ReconciledToPumpGuid"] = null;
                                                            }

                                                            // Also translate any grandparent FKs on the parent record
                                                            if (FkConfigByTable.TryGetValue(fk.ReferencedTable, out var parentFkMappings))
                                                            {
                                                                foreach (var parentFk in parentFkMappings)
                                                                {
                                                                    if (parentDict.TryGetValue(parentFk.FkProperty, out var parentFkVal) && parentFkVal != null)
                                                                    {
                                                                        var grandparentLocalId = Convert.ToInt32(parentFkVal);
                                                                        if (grandparentLocalId == 0) continue;
                                                                        if (string.Equals(fk.ReferencedTable, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                                                                            string.Equals(parentFk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                                                                        {
                                                                            if (grandparentLocalId == localFkId)
                                                                            {
                                                                                _logger.Warning("Skipped self-referencing ReconciledToPumpId on missing parent DsmEntryId={Id}.", localFkId);
                                                                                parentDict["ReconciledToPumpId"] = null;
                                                                                parentDict["ReconciledToPumpGuid"] = null;
                                                                                continue;
                                                                            }
                                                                            var gpRecord = await context.DsmEntries.AsNoTracking().FirstOrDefaultAsync(e => e.DsmEntryId == grandparentLocalId).ConfigureAwait(false);
                                                                            if (parentRecord is DsmEntry pEntry && (gpRecord == null || gpRecord.ReconciledToPumpId.HasValue || gpRecord.ShiftId != pEntry.ShiftId || !string.Equals((gpRecord.DsmName ?? string.Empty).Trim(), (pEntry.DsmName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)))
                                                                            {
                                                                                _logger.Warning("Blocked mismatched ReconciledToPumpId={GpId} on missing parent DsmEntryId={Id}.", grandparentLocalId, localFkId);
                                                                                parentDict["ReconciledToPumpId"] = null;
                                                                                parentDict["ReconciledToPumpGuid"] = null;
                                                                                continue;
                                                                            }
                                                                            var gpGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, parentFk.ReferencedTable, grandparentLocalId, settings);
                                                                            parentDict["ReconciledToPumpGuid"] = gpGuid;
                                                                            parentDict["ReconciledToPumpId"] = grandparentLocalId;
                                                                            continue;
                                                                        }
                                                                        var grandparentGuid = await GetOrCreateSyncGuidAsync(context, localToGuid, parentFk.ReferencedTable, grandparentLocalId, settings);
                                                                        parentDict[parentFk.FkProperty] = grandparentGuid;
                                                                    }
                                                                }
                                                            }

                                                            missingParents[fk.ReferencedTable][localFkId] = parentDict;
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }

                            if (fkTranslationBlocked)
                            {
                                guidsToVerifyRemote.RemoveAll(g => string.Equals(g, syncGuid, StringComparison.OrdinalIgnoreCase));
                                continue;
                            }

                            // ── Add station metadata & dynamic JSON serialization ──
                            dict["station_id"] = settings.StationId;
                            dict["local_id"] = op.RecordId > 0
                                ? op.RecordId
                                : (record is Setting settingForId && settingForId.SettingId > 0 ? settingForId.SettingId : op.RecordId);
                            dict["machine_id"] = settings.MachineId;
                            dict["updated_at"] = SyncTimestampHelper.FormatUtcIso(entityUpdatedUtc ?? DateTime.UtcNow);

                            if (record is PaymentCollection pcPush)
                            {
                                var dynItems = await context.PaymentCollectionItems.Where(i => i.PaymentId == pcPush.PaymentId).ToListAsync();
                                if (dynItems.Count > 0)
                                {
                                    dict["DynamicItemsJson"] = JsonConvert.SerializeObject(dynItems.Select(i => new
                                    {
                                        i.TransactionId,
                                        i.CollectionTypeCode,
                                        i.Amount,
                                        i.Tid,
                                        i.Batch,
                                        i.Slot,
                                        i.Otp,
                                        i.IsSyntheticSummary
                                    }));
                                }
                            }
                            else if (record is Setting settingRecord)
                            {
                                var activeTanks = await context.TankDefinitions.ToListAsync();
                                foreach (var t in activeTanks)
                                {
                                    t.Rate = settingRecord.GetRateForTank(t.TankName, t.FuelType, 0.0);
                                }
                                var activeCollTypes = await context.CollectionTypes.ToListAsync();
                                var activeFeatures = await context.AppFeatureSettings.ToListAsync();
                                var activePumpMappings = await context.PumpMappings.ToListAsync();

                                dict["TankDefinitionsJson"] = JsonConvert.SerializeObject(activeTanks);
                                dict["CollectionTypesJson"] = JsonConvert.SerializeObject(activeCollTypes);
                                dict["AppFeatureSettingsJson"] = JsonConvert.SerializeObject(activeFeatures);
                                dict["PumpMappingsJson"] = JsonConvert.SerializeObject(activePumpMappings);
                            }

                            candidatePushItems.Add((op, record, dict, syncGuid, wasPreviouslyMapped, localAuthorityUtc));
                        }
                    }

                    // ── Protect against resurrecting tombstoned records before pushing ──
                    var blockedByTombstoneIds = new HashSet<int>();
                    if (candidatePushItems.Count > 0)
                    {
                        var candidateGuids = candidatePushItems
                            .Select(i => i.SyncGuid)
                            .Where(g => !string.IsNullOrWhiteSpace(g))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var localTombstones = await context.SyncTombstones
                            .Where(t => t.TableName == tableName
                                && candidateGuids.Contains(t.RecordGuid)
                                && (string.IsNullOrEmpty(activeStation) || string.IsNullOrEmpty(t.StationId) || t.StationId == activeStation))
                            .ToListAsync();
                        var localTombstoneByGuid = localTombstones
                            .GroupBy(t => t.RecordGuid, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.DeletedAtUtc).First(), StringComparer.OrdinalIgnoreCase);

                        var remoteDeleteByGuid = await FetchRemoteDeleteTombstonesByGuidsAsync(tableName, activeStation, candidateGuids).ConfigureAwait(false);

                        foreach (var item in candidatePushItems)
                        {
                            localTombstoneByGuid.TryGetValue(item.SyncGuid, out var localTomb);
                            remoteDeleteByGuid.TryGetValue(item.SyncGuid, out var remoteDel);
                            bool hasRemoteDel = remoteDeleteByGuid.ContainsKey(item.SyncGuid);

                            if (localTomb == null && !hasRemoteDel)
                                continue;

                            DateTime tombUtc = DateTime.MinValue;
                            if (localTomb != null && localTomb.DeletedAtUtc > tombUtc) tombUtc = localTomb.DeletedAtUtc;
                            if (hasRemoteDel && remoteDel.DeletedAtUtc > tombUtc) tombUtc = remoteDel.DeletedAtUtc;

                            bool isSameMachineCashReplacement = localTomb != null
                                && string.Equals(tableName, "CashDenominations", StringComparison.OrdinalIgnoreCase)
                                && !string.IsNullOrWhiteSpace(settings.MachineId)
                                && string.Equals(localTomb.SourceMachineId, settings.MachineId, StringComparison.OrdinalIgnoreCase)
                                && localTomb.LocalRecordId > 0
                                && item.Op.RecordId != localTomb.LocalRecordId
                                && (!hasRemoteDel || item.LocalAuthorityUtc >= remoteDel.DeletedAtUtc.AddSeconds(-2));

                            if (IsCashDenominationReenableAllowed(tableName, item.LocalAuthorityUtc, tombUtc, isSameMachineCashReplacement))
                            {
                                if (localTomb != null)
                                    context.SyncTombstones.Remove(localTomb);
                                continue;
                            }

                            blockedByTombstoneIds.Add(item.Op.RecordId);
                            guidsToVerifyRemote.RemoveAll(g => string.Equals(g, item.SyncGuid, StringComparison.OrdinalIgnoreCase));

                            await UpsertLocalSyncTombstoneAsync(
                                context,
                                activeStation,
                                tableName,
                                item.SyncGuid,
                                item.Op.RecordId,
                                hasRemoteDel ? remoteDel.MachineId : localTomb?.SourceMachineId,
                                tombUtc).ConfigureAwait(false);

                            // Mark stale pending INSERT/UPDATE logs for this deleted record as synced
                            var staleLogs = await context.SyncChangeLogs
                                .Where(l => l.TableName == tableName && !l.IsSynced && l.Operation != "DELETE"
                                    && (l.RecordId == item.Op.RecordId || l.RecordGuid == item.SyncGuid))
                                .ToListAsync();
                            foreach (var sl in staleLogs)
                            {
                                sl.IsSynced = true;
                                sl.SyncedAt = DateTime.Now;
                            }

                            // Remove stale local entity & mapping without emitting a redundant DELETE changelog
                            FuelProDbContext.BypassTracking = true;
                            try
                            {
                                if (item.Record != null && context.Entry(item.Record).State != EntityState.Detached)
                                {
                                    context.Remove(item.Record);
                                }
                                var candidateStaleMaps = await context.SyncIdMappings
                                    .Where(m => m.TableName == tableName && (m.LocalId == item.Op.RecordId || m.RemoteGuid == item.SyncGuid))
                                    .ToListAsync();
                                var staleMaps = SelectStationOwnedMappingsForRemoval(
                                    candidateStaleMaps,
                                    tableName,
                                    item.Op.RecordId,
                                    item.SyncGuid,
                                    activeStationForGroup,
                                    stationProvenanceLogs);
                                if (staleMaps.Count > 0)
                                    context.SyncIdMappings.RemoveRange(staleMaps);
                                await context.SaveChangesAsync();
                            }
                            finally
                            {
                                FuelProDbContext.BypassTracking = false;
                            }

                            _logger.Warning(
                                "Push blocked by delete tombstone (prevented resurrection): Table={Table}, LocalId={Id}, SyncGuid={Guid}, DeletedAtUtc={DeletedUtc:o}.",
                                tableName, item.Op.RecordId, item.SyncGuid, tombUtc);
                        }

                        if (blockedByTombstoneIds.Count > 0)
                        {
                            candidatePushItems = candidatePushItems
                                .Where(i => !blockedByTombstoneIds.Contains(i.Op.RecordId))
                                .ToList();
                            await context.SaveChangesAsync();
                        }
                    }

                    // ── Verify stale overwrite safety against remote server timestamps ──
                    if (guidsToVerifyRemote.Count > 0)
                    {
                        AnnounceSyncingIfNeeded();
                        var (checkOk, hadJson, remoteMetaByGuid) = await FetchRemoteMetadataByGuidsAsync(tableName, guidsToVerifyRemote).ConfigureAwait(false);
                        if (!checkOk)
                        {
                            _logger.Warning("Push aborted for {Table}: unable to verify remote timestamps before pushing {Count} mapped update(s); retaining pending logs for retry.",
                                tableName, guidsToVerifyRemote.Count);
                            var metaErr = $"Push deferred for {tableName}: remote version check failed.";
                            SetTablePushError(tableName, metaErr, isConflict: false);
                            continue;
                        }

                        foreach (var item in candidatePushItems)
                        {
                            if (hadJson && remoteMetaByGuid.TryGetValue(item.SyncGuid, out var remoteMeta))
                            {
                                if (!string.IsNullOrWhiteSpace(remoteMeta.StationId)
                                    && !string.IsNullOrWhiteSpace(activeStation)
                                    && !string.Equals(remoteMeta.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase))
                                {
                                    var crossMsg = $"Cross-station conflict pushing {tableName} LocalId={item.Op.RecordId}: remote SyncGuid {item.SyncGuid} belongs to station '{remoteMeta.StationId}', not '{activeStation}'.";
                                    deferredConflictRecordIds.Add(item.Op.RecordId);
                                    SetTablePushError(tableName, crossMsg, isConflict: true);
                                    RecordDeferredConflictCooldown(tableName, item.Op.RecordId, activeStation, item.SyncGuid, item.Op.Id, item.LocalAuthorityUtc, remoteMeta.UpdatedAtUtc, crossMsg, utcNow);
                                    _logger.Warning(
                                        "Push conflict deferred (cross-station record protected & pending log retained): Table={Table}, LocalId={Id}, SyncGuid={Guid}, RemoteStation={RemoteStation}, ActiveStation={ActiveStation}",
                                        tableName, item.Op.RecordId, item.SyncGuid, remoteMeta.StationId, activeStation);
                                    continue;
                                }

                                if (remoteMeta.UpdatedAtUtc.HasValue
                                    && remoteMeta.UpdatedAtUtc.Value > item.LocalAuthorityUtc.AddSeconds(2))
                                {
                                    bool isSelfAuthoredOilLogUpdate =
                                        string.Equals(tableName, "OilDefDailyLogs", StringComparison.Ordinal)
                                        && !string.IsNullOrWhiteSpace(settings.MachineId)
                                        && !string.IsNullOrWhiteSpace(remoteMeta.MachineId)
                                        && string.Equals(remoteMeta.MachineId, settings.MachineId, StringComparison.OrdinalIgnoreCase);

                                    if (!isSelfAuthoredOilLogUpdate)
                                    {
                                        var conflictMsg = $"Conflict pushing {tableName} LocalId={item.Op.RecordId}: remote version ({remoteMeta.UpdatedAtUtc:o}) is newer than local ({item.LocalAuthorityUtc:o}).";
                                        deferredConflictRecordIds.Add(item.Op.RecordId);
                                        SetTablePushError(tableName, conflictMsg, isConflict: true);
                                        RecordDeferredConflictCooldown(tableName, item.Op.RecordId, activeStation, item.SyncGuid, item.Op.Id, item.LocalAuthorityUtc, remoteMeta.UpdatedAtUtc, conflictMsg, utcNow);
                                        _logger.Warning(
                                            "Push conflict deferred (preserving server & retaining pending log): Table={Table}, LocalId={Id}, SyncGuid={Guid}, LocalAuthorityUtc={LocalUtc:o}, RemoteUpdatedAtUtc={RemoteUtc:o}, RemoteMachineId={RemoteMachine}, Reason={Reason}",
                                            tableName, item.Op.RecordId, item.SyncGuid, item.LocalAuthorityUtc, remoteMeta.UpdatedAtUtc.Value, remoteMeta.MachineId ?? "", "Remote updated_at is newer than local edit");
                                        continue;
                                    }

                                    _logger.Information(
                                        "Allowing same-machine OilDefDailyLogs update despite local/server clock skew: LocalId={Id}, SyncGuid={Guid}, MachineId={Machine}, LocalAuthorityUtc={LocalUtc:o}, RemoteUpdatedAtUtc={RemoteUtc:o}",
                                        item.Op.RecordId, item.SyncGuid, settings.MachineId, item.LocalAuthorityUtc, remoteMeta.UpdatedAtUtc.Value);
                                }
                            }

                            _deferredConflictCooldowns.TryRemove((tableName, item.Op.RecordId), out _);
                            recordsToUpsert.Add(item.Dict);
                            itemByDict[item.Dict] = (item.Op, item.SyncGuid, item.LocalAuthorityUtc);
                        }
                    }
                    else
                    {
                        foreach (var item in candidatePushItems)
                        {
                            recordsToUpsert.Add(item.Dict);
                            itemByDict[item.Dict] = (item.Op, item.SyncGuid, item.LocalAuthorityUtc);
                        }
                    }

                    if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && slavePrimaryDeps.Count > 0 && recordsToUpsert.Count > 0)
                    {
                        var pendingVerifyPrimaryGuids = new Dictionary<int, (int PrimaryLocalId, string PrimaryGuid)>();
                        foreach (var candidateDict in recordsToUpsert)
                        {
                            if (!itemByDict.TryGetValue(candidateDict, out var candidateMeta)) continue;
                            if (slavePrimaryDeps.TryGetValue(candidateMeta.Op.RecordId, out var depInfo) &&
                                !pushedGuids.Contains(depInfo.PrimaryGuid) &&
                                (deferredConflictRecordIds.Contains(depInfo.PrimaryLocalId) || failedRecordIds.Contains(depInfo.PrimaryLocalId)))
                            {
                                pendingVerifyPrimaryGuids[candidateMeta.Op.RecordId] = depInfo;
                            }
                        }

                        if (pendingVerifyPrimaryGuids.Count > 0)
                        {
                            AnnounceSyncingIfNeeded();
                            var distinctDepGuids = pendingVerifyPrimaryGuids.Values.Select(v => v.PrimaryGuid).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            var (depCheckOk, depHadJson, existingDepParents) = await FetchRemoteMetadataByGuidsAsync("DsmEntries", distinctDepGuids).ConfigureAwait(false);

                            var blockedSlaveIds = new HashSet<int>();
                            foreach (var (slaveId, depInfo) in pendingVerifyPrimaryGuids)
                            {
                                bool remotePrimaryVerified = depCheckOk && depHadJson &&
                                    existingDepParents.TryGetValue(depInfo.PrimaryGuid, out var remParentMeta) &&
                                    (string.IsNullOrWhiteSpace(remParentMeta.StationId) ||
                                     string.IsNullOrWhiteSpace(activeStation) ||
                                     string.Equals(remParentMeta.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase));

                                if (!remotePrimaryVerified)
                                {
                                    blockedSlaveIds.Add(slaveId);
                                    deferredConflictRecordIds.Add(slaveId);
                                    var depMsg = $"Deferred slave DsmEntries LocalId={slaveId}: referenced primary DsmEntryId={depInfo.PrimaryLocalId} ({depInfo.PrimaryGuid}) is not yet synchronized remotely.";
                                    SetTablePushError(tableName, depMsg, isConflict: true);
                                    _logger.Warning(depMsg);
                                }
                            }

                            if (blockedSlaveIds.Count > 0)
                            {
                                recordsToUpsert.RemoveAll(d => itemByDict.TryGetValue(d, out var m) && blockedSlaveIds.Contains(m.Op.RecordId));
                            }
                        }
                    }

                    // ── Verify and push ONLY genuinely missing parent records (never overwrite existing remote parents) ──
                    bool hasParentError = false;
                    foreach (var (parentTable, parentRecords) in missingParents)
                    {
                        if (parentRecords.Count > 0)
                        {
                            AnnounceSyncingIfNeeded();
                            var parentGuids = parentRecords.Values
                                .Select(d => d.TryGetValue("SyncGuid", out var g) ? g?.ToString() : null)
                                .Where(g => !string.IsNullOrEmpty(g))
                                .Cast<string>()
                                .ToList();

                            var (parentCheckOk, parentHadJson, existingRemoteParents) = await FetchRemoteMetadataByGuidsAsync(parentTable, parentGuids);
                            if (!parentCheckOk)
                            {
                                _logger.Warning("Push skipped for child table {ChildTable}: could not verify whether parent records exist in {ParentTable}.", tableName, parentTable);
                                var parentErr = $"Failed to verify parent table {parentTable} in Supabase before pushing {tableName}.";
                                SetTablePushError(tableName, parentErr, isConflict: false);
                                hasParentError = true;
                                break;
                            }

                            var parentList = new List<Dictionary<string, object?>>();
                            foreach (var parentDict in parentRecords.Values)
                            {
                                var pg = parentDict["SyncGuid"]?.ToString() ?? "";
                                if (parentHadJson && existingRemoteParents.TryGetValue(pg, out var existingParentMeta))
                                {
                                    bool belongsToDifferentStation = !string.IsNullOrWhiteSpace(existingParentMeta.StationId)
                                        && !string.IsNullOrWhiteSpace(activeStation)
                                        && !string.Equals(existingParentMeta.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase);
                                    if (belongsToDifferentStation)
                                    {
                                        _logger.Warning(
                                            "missingParents skipped reusing foreign remote parent {Table} SyncGuid={Guid} (RemoteStation={RemoteStation}, ActiveStation={ActiveStation}).",
                                            parentTable, pg, existingParentMeta.StationId, activeStation);
                                    }
                                    else
                                    {
                                        pushedGuids.Add(pg);
                                        _logger.Information(
                                            "Skipping missingParents force-push for existing remote parent {Table} SyncGuid={Guid} (RemoteUpdatedAtUtc={RemoteUtc:o}, RemoteMachineId={RemoteMachine}).",
                                            parentTable, pg, existingParentMeta.UpdatedAtUtc, existingParentMeta.MachineId ?? "");
                                        continue;
                                    }
                                }

                                parentList.Add(parentDict);
                            }

                            if (parentList.Count > 0)
                            {
                                var parentResponse = await SendUpsertBatchWithMissingColumnRetryAsync(parentTable, parentList).ConfigureAwait(false);
                                if (!parentResponse.IsSuccessStatusCode)
                                {
                                    var parentError = await parentResponse.Content.ReadAsStringAsync();
                                    _logger.Error("Failed to push missing parent records for table {Table}: {Error}", parentTable, parentError);
                                    if (parentError.Contains("PGRST205") || parentError.Contains("Could not find the table"))
                                    {
                                        _logger.Warning("Parent table {ParentTable} does not exist in Supabase schema cache (PGRST205). Skipping push for dependent table {ChildTable} until Supabase schema migration is applied.", parentTable, tableName);
                                        hasParentError = true;
                                        break;
                                    }
                                    if (IsMissingReconciledToPumpGuidColumnError(parentTable, parentError))
                                    {
                                        MarkReconciledToPumpGuidMissing(settings.SupabaseUrl);
                                        var migMsg = $"Supabase schema migration required: DsmEntries.ReconciledToPumpGuid column is missing (42703/PGRST204): {parentError}";
                                        _logger.Error(migMsg);
                                        SetTablePushError(tableName, migMsg, isConflict: false);
                                        hasParentError = true;
                                        break;
                                    }

                                    var parentMsg = $"Failed pushing parent {parentTable} for {tableName} (HTTP {(int)parentResponse.StatusCode}): {parentError}";
                                    if (IsTransientHttpStatus(parentResponse.StatusCode))
                                    {
                                        RecordTransientTableBackoff(tableName, activeStation, (int)parentResponse.StatusCode, parentMsg, utcNow, parentResponse);
                                    }
                                    SetTablePushError(tableName, parentMsg, isConflict: parentResponse.StatusCode == System.Net.HttpStatusCode.Conflict);
                                    hasParentError = true;
                                    break;
                                }
                                // Mark these newly pushed parent GUIDs as pushed
                                foreach (var parentDict in parentList)
                                {
                                    if (parentDict.TryGetValue("SyncGuid", out var pg) && pg != null)
                                        pushedGuids.Add(pg.ToString()!);
                                }
                                _logger.Information("Pushed {Count} missing parent records to {Table}", parentList.Count, parentTable);
                            }
                        }
                    }

                    if (hasParentError) continue;
                }

                if (recordsToUpsert.Count > 0)
                {
                    AnnounceSyncingIfNeeded();

                    // Split records to process deactivations (IsActive = false) first, and keep primary DsmEntries ahead of slaves.
                    var deactivations = recordsToUpsert
                        .Where(r => r.TryGetValue("IsActive", out var val) && val is bool b && !b)
                        .OrderBy(r => string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && IsDsmSlavePayload(r) ? 1 : 0)
                        .ToList();
                    var activations = recordsToUpsert
                        .Where(r => !(r.TryGetValue("IsActive", out var val) && val is bool b && !b))
                        .OrderBy(r => string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && IsDsmSlavePayload(r) ? 1 : 0)
                        .ToList();

                    var batches = new List<List<Dictionary<string, object?>>>();
                    if (string.Equals(tableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var subGroup in new[] { deactivations, activations })
                        {
                            var primaries = subGroup.Where(r => !IsDsmSlavePayload(r)).ToList();
                            var slaves = subGroup.Where(IsDsmSlavePayload).ToList();
                            if (primaries.Count > 0) batches.Add(primaries);
                            if (slaves.Count > 0) batches.Add(slaves);
                        }
                    }
                    else
                    {
                        if (deactivations.Count > 0) batches.Add(deactivations);
                        if (activations.Count > 0) batches.Add(activations);
                    }

                    var succeededBatchDicts = new List<Dictionary<string, object?>>();

                    void MarkBatchRecordsFailed(IEnumerable<Dictionary<string, object?>> failedBatch, string errMsg, bool recordPerItemCooldown)
                    {
                        foreach (var r in failedBatch)
                        {
                            if (itemByDict.TryGetValue(r, out var meta))
                            {
                                failedRecordIds.Add(meta.Op.RecordId);
                                if (recordPerItemCooldown)
                                {
                                    RecordDeferredConflictCooldown(
                                        tableName,
                                        meta.Op.RecordId,
                                        activeStationForGroup,
                                        meta.SyncGuid,
                                        meta.Op.Id,
                                        meta.LocalAuthorityUtc,
                                        null,
                                        errMsg,
                                        groupUtcNow);
                                }
                            }
                        }
                    }

                    foreach (var batch in batches)
                    {
                        if (abortWholeTableUpsert)
                        {
                            MarkBatchRecordsFailed(batch, _lastPushErrorsByTable.TryGetValue(tableName, out var eInfo) ? eInfo.Message : $"Push skipped for {tableName}", recordPerItemCooldown: false);
                            continue;
                        }

                        var response = await SendUpsertBatchWithMissingColumnRetryAsync(tableName, batch).ConfigureAwait(false);

                        if (response.IsSuccessStatusCode)
                        {
                            succeededBatchDicts.AddRange(batch);
                            continue;
                        }

                        var error = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        _logger.Warning("Supabase UPSERT returned HTTP {StatusCode} for table {Table}: {Error}", response.StatusCode, tableName, error);

                        if (response.StatusCode == System.Net.HttpStatusCode.NotFound || error.Contains("PGRST205") || error.Contains("Could not find the table"))
                        {
                            if (MarkTableAbsentRemote(settings.SupabaseUrl, tableName))
                            {
                                _logger.Information("Table {Table} is not present in Supabase schema (PGRST205). Skipping remote push/pull for this session.", tableName);
                            }
                            // Table not present in Supabase - allow change logs to be marked synced
                            succeededBatchDicts.AddRange(batch);
                            continue;
                        }

                        if (IsTransientHttpStatus(response.StatusCode))
                        {
                            // Never fan out HTTP 429 / 5xx transient batches into individual requests.
                            var transientMsg = $"Transient HTTP {(int)response.StatusCode} pushing {tableName}: {error}";
                            var delay = RecordTransientTableBackoff(tableName, activeStationForGroup, (int)response.StatusCode, transientMsg, groupUtcNow, response);
                            SetTablePushError(tableName, transientMsg, isConflict: false);
                            MarkBatchRecordsFailed(batch, transientMsg, recordPerItemCooldown: false);
                            abortWholeTableUpsert = true;
                            _logger.Warning("Backing off push for table {Table} for {DelaySec:F1}s after HTTP {StatusCode}. Pending logs preserved.",
                                tableName, delay.TotalSeconds, (int)response.StatusCode);
                            continue;
                        }

                        if (IsMissingReconciledToPumpGuidColumnError(tableName, error))
                        {
                            MarkReconciledToPumpGuidMissing(settings.SupabaseUrl);
                            var migErr = $"Supabase schema migration required: DsmEntries.ReconciledToPumpGuid column is missing (PostgreSQL 42703 / PGRST204). Run 20261208_dsmentries_reconciled_to_pump_guid_additive.sql: {error}";
                            _logger.Error(migErr);
                            SetTablePushError(tableName, migErr, isConflict: false);
                            MarkBatchRecordsFailed(batch, migErr, recordPerItemCooldown: true);
                            abortWholeTableUpsert = true;
                            continue;
                        }

                        if (IsSchemaOrAuthWideFailure(response.StatusCode, error))
                        {
                            var schemaMsg = $"Push blocked for {tableName} (HTTP {(int)response.StatusCode}): {error}";
                            SetTablePushError(tableName, schemaMsg, isConflict: false);
                            MarkBatchRecordsFailed(batch, schemaMsg, recordPerItemCooldown: false);
                            abortWholeTableUpsert = true;
                            continue;
                        }

                        if (batch.Count == 1)
                        {
                            if (IsForeignKeyViolationError(error))
                            {
                                var fkMsg = $"Deferred {tableName} push: parent record not yet available on Supabase ({error})";
                                _logger.Warning(fkMsg);
                                SetTablePushError(tableName, fkMsg, isConflict: false);
                                MarkBatchRecordsFailed(batch, fkMsg, recordPerItemCooldown: false);
                            }
                            else if (response.StatusCode == System.Net.HttpStatusCode.Conflict || error.Contains("duplicate key") || error.Contains("23505"))
                            {
                                var (conflictResolved, conflictErr) = await HandleUpsertConflictAsync(
                                    context, tableName, batch, localToGuid, settings, error).ConfigureAwait(false);
                                if (conflictResolved)
                                {
                                    succeededBatchDicts.Add(batch[0]);
                                }
                                else
                                {
                                    var errMsg = conflictErr ?? $"Conflict pushing {tableName}: {error}";
                                    SetTablePushError(tableName, errMsg, isConflict: true);
                                    MarkBatchRecordsFailed(batch, errMsg, recordPerItemCooldown: true);
                                }
                            }
                            else if (IsRecordLevelConflictOrDataError(response.StatusCode, error))
                            {
                                var recErr = $"Push failed for {tableName}: {error}";
                                SetTablePushError(tableName, recErr, isConflict: false);
                                MarkBatchRecordsFailed(batch, recErr, recordPerItemCooldown: true);
                            }
                            else
                            {
                                var httpErr = $"Supabase UPSERT failed for {tableName} (HTTP {(int)response.StatusCode}): {error}";
                                SetTablePushError(tableName, httpErr, isConflict: false);
                                MarkBatchRecordsFailed(batch, httpErr, recordPerItemCooldown: true);
                            }
                            continue;
                        }

                        // Multi-record batch hit a record-level conflict/data error: isolate per record so healthy siblings succeed.
                        _logger.Information("Isolating {Count} records in {Table} batch after record-level HTTP {StatusCode}.",
                            batch.Count, tableName, (int)response.StatusCode);

                        for (int idx = 0; idx < batch.Count; idx++)
                        {
                            var singleRec = batch[idx];
                            var singleBatch = new List<Dictionary<string, object?>> { singleRec };
                            var singleResp = await SendUpsertBatchWithMissingColumnRetryAsync(tableName, singleBatch).ConfigureAwait(false);
                            if (singleResp.IsSuccessStatusCode)
                            {
                                succeededBatchDicts.Add(singleRec);
                                continue;
                            }

                            var singleErr = await singleResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (IsTransientHttpStatus(singleResp.StatusCode))
                            {
                                var transientMsg = $"Transient HTTP {(int)singleResp.StatusCode} pushing {tableName}: {singleErr}";
                                RecordTransientTableBackoff(tableName, activeStationForGroup, (int)singleResp.StatusCode, transientMsg, groupUtcNow, singleResp);
                                SetTablePushError(tableName, transientMsg, isConflict: false);
                                MarkBatchRecordsFailed(batch.Skip(idx), transientMsg, recordPerItemCooldown: false);
                                abortWholeTableUpsert = true;
                                break;
                            }

                            if (IsMissingReconciledToPumpGuidColumnError(tableName, singleErr))
                            {
                                MarkReconciledToPumpGuidMissing(settings.SupabaseUrl);
                                var migErr = $"Supabase schema migration required: DsmEntries.ReconciledToPumpGuid column is missing (PostgreSQL 42703 / PGRST204). Run 20261208_dsmentries_reconciled_to_pump_guid_additive.sql: {singleErr}";
                                _logger.Error(migErr);
                                SetTablePushError(tableName, migErr, isConflict: false);
                                MarkBatchRecordsFailed(batch.Skip(idx), migErr, recordPerItemCooldown: true);
                                abortWholeTableUpsert = true;
                                break;
                            }

                            if (IsSchemaOrAuthWideFailure(singleResp.StatusCode, singleErr))
                            {
                                var schemaMsg = $"Push blocked for {tableName} (HTTP {(int)singleResp.StatusCode}): {singleErr}";
                                SetTablePushError(tableName, schemaMsg, isConflict: false);
                                MarkBatchRecordsFailed(batch.Skip(idx), schemaMsg, recordPerItemCooldown: false);
                                abortWholeTableUpsert = true;
                                break;
                            }

                            if (IsForeignKeyViolationError(singleErr))
                            {
                                var fkMsg = $"Deferred {tableName} push: parent record not yet available on Supabase ({singleErr})";
                                _logger.Warning(fkMsg);
                                SetTablePushError(tableName, fkMsg, isConflict: false);
                                MarkBatchRecordsFailed(singleBatch, fkMsg, recordPerItemCooldown: false);
                            }
                            else if (singleResp.StatusCode == System.Net.HttpStatusCode.Conflict || singleErr.Contains("duplicate key") || singleErr.Contains("23505"))
                            {
                                var (conflictResolved, conflictErr) = await HandleUpsertConflictAsync(
                                    context, tableName, singleBatch, localToGuid, settings, singleErr).ConfigureAwait(false);
                                if (conflictResolved)
                                {
                                    succeededBatchDicts.Add(singleRec);
                                    continue;
                                }

                                var errMsg = conflictErr ?? $"Conflict pushing {tableName}: {singleErr}";
                                SetTablePushError(tableName, errMsg, isConflict: true);
                                MarkBatchRecordsFailed(singleBatch, errMsg, recordPerItemCooldown: true);
                            }
                            else
                            {
                                var recErr = $"Push failed for {tableName}: {singleErr}";
                                SetTablePushError(tableName, recErr, isConflict: false);
                                MarkBatchRecordsFailed(singleBatch, recErr, recordPerItemCooldown: true);
                            }
                        }
                    }

                    // Mark ONLY actually pushed SyncGuids (excluding failed or deferred records)
                    foreach (var rec in succeededBatchDicts)
                    {
                        if (rec.TryGetValue("SyncGuid", out var sg) && sg != null)
                            pushedGuids.Add(sg.ToString()!);
                    }
                }

                // Mark ONLY actually pushed non-DELETE log entries as synced; preserve deferred & failed conflict logs untouched
                var pushedLogs = group
                    .Where(l => l.Operation != "DELETE" &&
                                !deferredConflictRecordIds.Contains(l.RecordId) &&
                                !failedRecordIds.Contains(l.RecordId))
                    .ToList();
                var upsertLogIds = pushedLogs.Select(l => l.Id).ToList();
                if (upsertLogIds.Count > 0)
                {
                    var idsCsv = string.Join(",", upsertLogIds);
                    await context.Database.ExecuteSqlRawAsync(
                        $"UPDATE SyncChangeLogs SET IsSynced = 1, SyncedAt = '{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}' WHERE Id IN ({idsCsv})").ConfigureAwait(false);

                    if (confirmedPushedRecords != null)
                    {
                        foreach (var pushedLog in pushedLogs)
                        {
                            confirmedPushedRecords.Add((tableName, pushedLog.RecordId));
                        }
                    }
                }

                if (failedRecordIds.Count == 0 && deferredConflictRecordIds.Count == 0 && !abortWholeTableUpsert)
                {
                    _transientTableBackoffs.TryRemove(tableName, out _);
                    _lastPushErrorsByTable.TryRemove(tableName, out _);
                }
            }
        }

        // Save any new SyncIdMappings that were created during push
        await context.SaveChangesAsync().ConfigureAwait(false);

        int pushReviewCount = await context.SyncChangeLogs.AsNoTracking().CountAsync(l => !l.IsSynced && l.NeedsReview).ConfigureAwait(false);
        var remainingPending = await GetSyncedTablesPendingCountAsync(context).ConfigureAwait(false);
        _logger.Information(
            "Push summary: TargetTables={Tables}, InitialPending={Initial}, RemainingPending={Remaining}, NeedsReview={NeedsReview}, Error={Err}.",
            targetTables != null ? targetTables.Count : SyncedTables.Length, pendingCount, remainingPending, pushReviewCount, _lastPushErrorMessage ?? "None");

        RefreshPushErrorSummary();
        if (remainingPending > 0 && !string.IsNullOrWhiteSpace(_lastPushErrorMessage))
        {
            var statusPrefix = _lastPushWasConflict
                ? $"Sync conflict ({remainingPending} pending)"
                : $"Sync error ({remainingPending} pending)";
            UpdateStatus(settings.LastSyncTime, remainingPending, connected: true, $"{statusPrefix}: {_lastPushErrorMessage}");
            return;
        }

        if (remainingPending > 0)
        {
            // When all pending records failed earlier or are suppressed without a specific error summary, emit accurate pending count.
            UpdateStatus(settings.LastSyncTime, remainingPending, connected: true, $"Online ({remainingPending} pending)");
            return;
        }

        if (pushReviewCount > 0)
        {
            var revMsg = !string.IsNullOrWhiteSpace(_lastPushErrorMessage)
                ? $"Needs review ({pushReviewCount}): {_lastPushErrorMessage}"
                : $"Needs review ({pushReviewCount} item(s))";
            UpdateStatus(settings.LastSyncTime, pushReviewCount, connected: true, revMsg);
            return;
        }

        if (targetTables != null)
        {
            if (_lastPushErrorsByTable.IsEmpty)
            {
                ClearAllPushErrors();
            }
            UpdateStatus(settings.LastSyncTime, 0, true, "Online (targeted push complete)");
            return;
        }

        ClearAllPushErrors();
        _deferredConflictCooldowns.Clear();
        _transientTableBackoffs.Clear();
        // Update last sync time in UTC (consistent with PerformPullAsync)
        settings.LastSyncTime = DateTime.UtcNow;
        await _configService.SaveSettingsAsync(settings).ConfigureAwait(false);

        UpdateStatus(settings.LastSyncTime, remainingPending, true, "Synced");
    }

    /// <summary>
    /// Safely verifies and reconciles HTTP 409 / PostgreSQL 23505 conflicts during batch push.
    /// Never blindly marks conflicting writes synced and never blindly deactivates valid remote assignments.
    /// </summary>
    private async Task<(bool Resolved, string? ErrorMessage)> HandleUpsertConflictAsync(
        FuelProDbContext context,
        string tableName,
        List<Dictionary<string, object?>> batch,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        SyncSettings settings,
        string rawError)
    {
        if (string.Equals(tableName, "DsmPumpAssignments", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleDsmPumpAssignmentConflictBatchAsync(context, batch, localToGuid, settings, rawError);
        }

        if (string.Equals(tableName, "CashDenominations", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleCashDenominationConflictBatchAsync(context, batch, localToGuid, settings, rawError);
        }

        if (string.Equals(tableName, "PumpMappings", StringComparison.OrdinalIgnoreCase))
        {
            return await HandlePumpMappingConflictBatchAsync(context, batch, localToGuid, settings, rawError);
        }

        if (string.Equals(tableName, "DsmApprovalAudits", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleDsmApprovalAuditConflictBatchAsync(context, batch, localToGuid, settings, rawError);
        }

        if (string.Equals(tableName, "Users", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleUsersConflictBatchAsync(context, batch, rawError);
        }

        // For non-assignment tables, verify that every SyncGuid in this batch actually exists remotely for this station.
        foreach (var rec in batch)
        {
            var sg = rec.TryGetValue("SyncGuid", out var sgObj) ? sgObj?.ToString() : null;
            if (string.IsNullOrWhiteSpace(sg))
            {
                return (false, $"409 Conflict on {tableName} with missing SyncGuid: {rawError}");
            }

            var endpoint = $"{tableName}?SyncGuid=eq.{Uri.EscapeDataString(sg)}&station_id=eq.{Uri.EscapeDataString(settings.StationId)}&select=SyncGuid&limit=1";
            var verifyResp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint);
            if (!verifyResp.IsSuccessStatusCode)
            {
                return (false, $"409 Conflict verification failed for {tableName} ({verifyResp.StatusCode}): {rawError}");
            }

            var verifyJson = await verifyResp.Content.ReadAsStringAsync();
            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(verifyJson, PullJsonSettings);
            if (rows == null || rows.Count == 0)
            {
                return (false, $"409 Conflict on {tableName} SyncGuid={sg}: another unique key blocked insert and record was not found by SyncGuid.");
            }
        }

        _logger.Information("Verified all {Count} conflicting records exist in Supabase for table {Table}; proceeding.", batch.Count, tableName);
        return (true, null);
    }

    private static async Task MarkRecordLogsNeedsReviewAsync(
        FuelProDbContext context,
        string tableName,
        int recordId,
        string reason)
    {
        var logs = await context.SyncChangeLogs
            .Where(l => !l.IsSynced && l.Operation != "DELETE" && l.TableName == tableName && l.RecordId == recordId)
            .ToListAsync()
            .ConfigureAwait(false);
        if (logs.Count == 0) return;

        var cleanReason = reason.Length > 495 ? reason[..495] : reason;
        foreach (var l in logs)
        {
            l.NeedsReview = true;
            l.ReviewReason = cleanReason;
        }
        await context.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<(bool Resolved, string? ErrorMessage)> HandlePumpMappingConflictBatchAsync(
        FuelProDbContext context,
        List<Dictionary<string, object?>> batch,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        SyncSettings settings,
        string rawError)
    {
        var activeStation = (settings.StationId ?? string.Empty).Trim();
        foreach (var rec in batch)
        {
            int localId = rec.TryGetValue("local_id", out var lidObj) && lidObj != null ? Convert.ToInt32(lidObj) : 0;
            int pumpId = rec.TryGetValue("PumpId", out var pObj) && pObj != null ? Convert.ToInt32(pObj) : 0;
            int nozzleNo = rec.TryGetValue("NozzleNumber", out var nObj) && nObj != null ? Convert.ToInt32(nObj) : 0;

            var localPm = localId > 0
                ? await context.PumpMappings.AsNoTracking().FirstOrDefaultAsync(p => p.PumpMappingId == localId).ConfigureAwait(false)
                : null;
            if (localPm == null || pumpId <= 0 || nozzleNo <= 0)
            {
                var err = $"PumpMappings 409 conflict (LocalId={localId}, Pump={pumpId}, Nozzle={nozzleNo}): {rawError}";
                if (localId > 0) await MarkRecordLogsNeedsReviewAsync(context, "PumpMappings", localId, err).ConfigureAwait(false);
                return (false, err);
            }

            var stFilter = !string.IsNullOrWhiteSpace(activeStation) ? $"station_id=eq.{Uri.EscapeDataString(activeStation)}&" : string.Empty;
            var endpoint = $"PumpMappings?{stFilter}PumpId=eq.{pumpId}&NozzleNumber=eq.{nozzleNo}&select=SyncGuid,PumpId,NozzleNumber,FuelType,TankName,IsActive,station_id&limit=2";
            var resp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var err = $"PumpMappings 409 lookup failed ({resp.StatusCode}): {rawError}";
                await MarkRecordLogsNeedsReviewAsync(context, "PumpMappings", localId, err).ConfigureAwait(false);
                return (false, err);
            }

            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(
                await resp.Content.ReadAsStringAsync().ConfigureAwait(false), PullJsonSettings);
            if (rows == null || rows.Count != 1)
            {
                var err = $"PumpMappings 409 conflict on Pump {pumpId} / Nozzle {nozzleNo}: remote lookup returned {rows?.Count ?? 0} row(s).";
                await MarkRecordLogsNeedsReviewAsync(context, "PumpMappings", localId, err).ConfigureAwait(false);
                return (false, err);
            }

            var remoteRow = rows[0];
            var canonicalGuid = GetDictString(remoteRow, "SyncGuid")?.Trim();
            if (string.IsNullOrWhiteSpace(canonicalGuid))
            {
                var err = $"PumpMappings 409 conflict on Pump {pumpId} / Nozzle {nozzleNo}: empty remote SyncGuid.";
                await MarkRecordLogsNeedsReviewAsync(context, "PumpMappings", localId, err).ConfigureAwait(false);
                return (false, err);
            }

            var remoteFuel = GetDictString(remoteRow, "FuelType")?.Trim() ?? string.Empty;
            var remoteTank = GetDictString(remoteRow, "TankName")?.Trim() ?? string.Empty;
            bool remoteActive = TryGetDictValue(remoteRow, "IsActive", out var actObj) && actObj != null && Convert.ToBoolean(actObj);

            bool identical =
                string.Equals((localPm.FuelType ?? string.Empty).Trim(), remoteFuel, StringComparison.OrdinalIgnoreCase) &&
                string.Equals((localPm.TankName ?? string.Empty).Trim(), remoteTank, StringComparison.OrdinalIgnoreCase) &&
                localPm.IsActive == remoteActive;

            if (!identical)
            {
                var err = $"PumpMappings 409 differs (Pump {pumpId}/Nozzle {nozzleNo}): Local=({localPm.FuelType}/{localPm.TankName}/Active={localPm.IsActive}) vs Remote=({remoteFuel}/{remoteTank}/Active={remoteActive}).";
                await MarkRecordLogsNeedsReviewAsync(context, "PumpMappings", localId, err).ConfigureAwait(false);
                return (false, err);
            }

            await UpsertCanonicalStationMappingAsync(context, settings, localToGuid, "PumpMappings", localId, canonicalGuid).ConfigureAwait(false);
            _logger.Information("Adopted canonical SyncGuid={Guid} for equivalent PumpMappings LocalId={Id} (Pump {Pump}, Nozzle {Nozzle}).",
                canonicalGuid, localId, pumpId, nozzleNo);
        }

        return (true, null);
    }

    private async Task<(bool Resolved, string? ErrorMessage)> HandleDsmApprovalAuditConflictBatchAsync(
        FuelProDbContext context,
        List<Dictionary<string, object?>> batch,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        SyncSettings settings,
        string rawError)
    {
        var activeStation = (settings.StationId ?? string.Empty).Trim();
        foreach (var rec in batch)
        {
            int localId = rec.TryGetValue("local_id", out var lidObj) && lidObj != null ? Convert.ToInt32(lidObj) : 0;
            var subId = GetDictString(rec, "SubmissionId")?.Trim();
            if (localId <= 0 || string.IsNullOrWhiteSpace(subId))
            {
                return (false, $"DsmApprovalAudits 409 conflict with missing key (LocalId={localId}, SubmissionId='{subId}'): {rawError}");
            }

            var stFilter = !string.IsNullOrWhiteSpace(activeStation) ? $"station_id=eq.{Uri.EscapeDataString(activeStation)}&" : string.Empty;
            var endpoint = $"DsmApprovalAudits?{stFilter}SubmissionId=eq.{Uri.EscapeDataString(subId)}&select=SyncGuid,SubmissionId,station_id&limit=2";
            var resp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"DsmApprovalAudits 409 lookup failed ({resp.StatusCode}): {rawError}");
            }

            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(
                await resp.Content.ReadAsStringAsync().ConfigureAwait(false), PullJsonSettings);
            var canonicalGuid = rows?.FirstOrDefault() is Dictionary<string, object?> row
                ? GetDictString(row, "SyncGuid")?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(canonicalGuid))
            {
                var err = $"DsmApprovalAudits 409 conflict for SubmissionId={subId}: remote lookup returned {rows?.Count ?? 0} row(s).";
                await MarkRecordLogsNeedsReviewAsync(context, "DsmApprovalAudits", localId, err).ConfigureAwait(false);
                return (false, err);
            }

            await UpsertCanonicalStationMappingAsync(context, settings, localToGuid, "DsmApprovalAudits", localId, canonicalGuid).ConfigureAwait(false);
            _logger.Information("Adopted canonical SyncGuid={Guid} for DsmApprovalAudits LocalId={Id} (SubmissionId={SubId}).",
                canonicalGuid, localId, subId);
        }

        return (true, null);
    }

    private async Task<(bool Resolved, string? ErrorMessage)> HandleUsersConflictBatchAsync(
        FuelProDbContext context,
        List<Dictionary<string, object?>> batch,
        string rawError)
    {
        string firstMsg = rawError;
        foreach (var rec in batch)
        {
            int localId = rec.TryGetValue("local_id", out var lidObj) && lidObj != null ? Convert.ToInt32(lidObj) : 0;
            var username = GetDictString(rec, "Username") ?? "(unknown)";
            firstMsg = $"Users 409 Username conflict for '{username}' (LocalId={localId}): flagged for Developer review.";
            if (localId > 0)
            {
                await MarkRecordLogsNeedsReviewAsync(context, "Users", localId, firstMsg).ConfigureAwait(false);
            }
        }
        return (false, firstMsg);
    }

    /// <summary>
    /// Compares all local pending SyncChangeLogs against Supabase field-by-field.
    /// Runs in report-only Dry-Run mode by default (dryRun=true) without modifying any database state.
    /// In Apply mode (dryRun=false), backs up SyncChangeLogs first before clearing identical/missing logs,
    /// applying remote delete tombstones, or flagging differing rows as NeedsReview.
    /// </summary>
    public async Task<PendingLogReconciliationReport> ReconcileStalePendingLogsAsync(
        bool dryRun = true,
        CancellationToken ct = default)
    {
        var report = new PendingLogReconciliationReport
        {
            IsDryRun = dryRun,
            ScannedAtUtc = DateTime.UtcNow
        };

        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(settings.SupabaseUrl) || string.IsNullOrWhiteSpace(settings.SupabaseApiKey))
            return report;

        _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

        var activeStation = (settings.StationId ?? string.Empty).Trim();
        var pendingLogs = await context.SyncChangeLogs
            .Where(l => !l.IsSynced && !l.NeedsReview)
            .OrderBy(l => l.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        pendingLogs = pendingLogs.Where(l => SyncedTables.Contains(l.TableName)).ToList();
        report.TotalPendingExamined = pendingLogs.Count;

        if (pendingLogs.Count == 0)
            return report;

        var allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var stationProvenanceLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStation && l.StationId != settings.StationId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, stationProvenanceLogs);

        var logsToMarkSynced = new List<(SyncChangeLog Log, string AuditReason, string? CanonicalGuid)>();
        var logsToMarkReview = new List<(SyncChangeLog Log, string Reason)>();
        var tombstoneRemovals = new List<(SyncChangeLog Log, object Entity, string SyncGuid)>();

        PendingLogTableSummary GetTableSummary(string tbl)
        {
            if (!report.PerTableCounts.TryGetValue(tbl, out var sum))
            {
                sum = new PendingLogTableSummary { TableName = tbl };
                report.PerTableCounts[tbl] = sum;
            }
            return sum;
        }

        // Group pending logs by (TableName, RecordId) taking latest state per record while tracking all logs for cleanup
        foreach (var recGroup in pendingLogs.GroupBy(l => (l.TableName, l.RecordId)))
        {
            ct.ThrowIfCancellationRequested();
            var tableName = recGroup.Key.TableName;
            var recordId = recGroup.Key.RecordId;
            var latestLog = recGroup.Last();
            var summary = GetTableSummary(tableName);

            var entityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == tableName);
            if (entityType == null) continue;

            localToGuid.TryGetValue(tableName, out var tableLocalToGuid);
            string? mappedGuid = tableLocalToGuid != null && tableLocalToGuid.TryGetValue(recordId, out var mg) ? mg : null;
            string? targetGuid = !string.IsNullOrWhiteSpace(mappedGuid)
                ? mappedGuid
                : (!string.IsNullOrWhiteSpace(latestLog.RecordGuid) ? latestLog.RecordGuid.Trim() : null);

            if (string.Equals(latestLog.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(targetGuid))
                {
                    foreach (var l in recGroup)
                    {
                        report.MissingBothSidesCount++;
                        summary.MissingCount++;
                        report.Items.Add(new PendingLogReconciliationItem
                        {
                            LogId = l.Id, TableName = tableName, RecordId = recordId, Operation = l.Operation,
                            SyncGuid = string.Empty, Action = PendingLogReconciliationAction.ClearedMissingBothSides,
                            Reason = "Pending DELETE has no SyncGuid and local record is gone."
                        });
                        logsToMarkSynced.Add((l, "Pending DELETE missing both locally and without SyncGuid", null));
                    }
                    continue;
                }

                var remoteRow = await FetchRemoteSingleRowByGuidAsync(tableName, activeStation, targetGuid).ConfigureAwait(false);
                if (remoteRow != null)
                {
                    report.KeptDeletePushCount++;
                    summary.KeptDeletePushCount++;
                    report.Items.Add(new PendingLogReconciliationItem
                    {
                        LogId = latestLog.Id, TableName = tableName, RecordId = recordId, Operation = latestLog.Operation,
                        SyncGuid = targetGuid, Action = PendingLogReconciliationAction.KeptDeletePush,
                        Reason = "Remote record still exists; DELETE must remain pending to propagate."
                    });
                }
                else
                {
                    foreach (var l in recGroup)
                    {
                        report.MissingBothSidesCount++;
                        summary.MissingCount++;
                        report.Items.Add(new PendingLogReconciliationItem
                        {
                            LogId = l.Id, TableName = tableName, RecordId = recordId, Operation = l.Operation,
                            SyncGuid = targetGuid, Action = PendingLogReconciliationAction.ClearedMissingBothSides,
                            Reason = "Pending DELETE target is already absent remotely."
                        });
                        logsToMarkSynced.Add((l, "Pending DELETE already absent on Supabase", null));
                    }
                }
                continue;
            }

            // INSERT / UPDATE
            var localEntity = await context.FindAsync(entityType.ClrType, recordId).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(targetGuid))
            {
                var remoteDeletes = await FetchRemoteDeleteTombstonesByGuidsAsync(tableName, activeStation, new[] { targetGuid }).ConfigureAwait(false);
                if (remoteDeletes.TryGetValue(targetGuid, out var delInfo))
                {
                    var localAuthUtc = localEntity != null
                        ? (TryGetEntityAuthorityUpdatedUtc(context, localEntity) ?? SyncTimestampHelper.ToUtcDateTime(latestLog.CreatedAt, SyncTimestampSemantics.LocalInstant))
                        : SyncTimestampHelper.ToUtcDateTime(latestLog.CreatedAt, SyncTimestampSemantics.LocalInstant);

                    if (!IsCashDenominationReenableAllowed(tableName, localAuthUtc, delInfo.DeletedAtUtc))
                    {
                        report.RemoteTombstoneCount++;
                        summary.RemoteTombstoneCount++;
                        report.Items.Add(new PendingLogReconciliationItem
                        {
                            LogId = latestLog.Id, TableName = tableName, RecordId = recordId, Operation = latestLog.Operation,
                            SyncGuid = targetGuid, Action = PendingLogReconciliationAction.AppliedRemoteTombstone,
                            Reason = $"Remote DELETE tombstone found at {delInfo.DeletedAtUtc:u}; applying tombstone and clearing stale log."
                        });
                        if (localEntity != null)
                        {
                            tombstoneRemovals.Add((latestLog, localEntity, targetGuid));
                        }
                        foreach (var l in recGroup)
                        {
                            logsToMarkSynced.Add((l, "Cleared stale log due to remote DELETE tombstone", null));
                        }
                        continue;
                    }
                }
            }

            Dictionary<string, object?>? remoteEntityRow = null;
            string? resolvedCanonicalGuid = targetGuid;
            if (!string.IsNullOrWhiteSpace(targetGuid))
            {
                remoteEntityRow = await FetchRemoteSingleRowByGuidAsync(tableName, activeStation, targetGuid).ConfigureAwait(false);
            }
            if (remoteEntityRow == null && localEntity != null)
            {
                remoteEntityRow = await FetchRemoteRowByNaturalKeyAsync(tableName, activeStation, localEntity, localToGuid).ConfigureAwait(false);
                if (remoteEntityRow != null)
                {
                    resolvedCanonicalGuid = GetDictString(remoteEntityRow, "SyncGuid")?.Trim() ?? targetGuid;
                }
            }

            if (localEntity == null)
            {
                if (remoteEntityRow == null)
                {
                    foreach (var l in recGroup)
                    {
                        report.MissingBothSidesCount++;
                        summary.MissingCount++;
                        report.Items.Add(new PendingLogReconciliationItem
                        {
                            LogId = l.Id, TableName = tableName, RecordId = recordId, Operation = l.Operation,
                            SyncGuid = targetGuid ?? string.Empty, Action = PendingLogReconciliationAction.ClearedMissingBothSides,
                            Reason = "Record missing both locally and remotely."
                        });
                        logsToMarkSynced.Add((l, "Record missing both locally and remotely", null));
                    }
                }
                else
                {
                    var reason = $"Local {tableName} #{recordId} is missing while remote SyncGuid={resolvedCanonicalGuid} exists.";
                    report.NeedsReviewCount++;
                    summary.NeedsReviewCount++;
                    report.Items.Add(new PendingLogReconciliationItem
                    {
                        LogId = latestLog.Id, TableName = tableName, RecordId = recordId, Operation = latestLog.Operation,
                        SyncGuid = resolvedCanonicalGuid ?? string.Empty, Action = PendingLogReconciliationAction.NeedsReviewDiffers,
                        Reason = reason
                    });
                    logsToMarkReview.Add((latestLog, reason));
                }
                continue;
            }

            if (remoteEntityRow == null)
            {
                report.StillPendingPushCount++;
                summary.StillPendingCount++;
                report.Items.Add(new PendingLogReconciliationItem
                {
                    LogId = latestLog.Id, TableName = tableName, RecordId = recordId, Operation = latestLog.Operation,
                    SyncGuid = targetGuid ?? string.Empty, Action = PendingLogReconciliationAction.StillPendingNew,
                    Reason = "Remote row does not exist yet; keep pending for push."
                });
                continue;
            }

            var diffs = CompareLocalAndRemoteEntityFields(context, entityType, tableName, localEntity, remoteEntityRow, localToGuid);
            if (diffs.Count == 0)
            {
                foreach (var l in recGroup)
                {
                    report.ClearedCount++;
                    summary.ClearedCount++;
                    report.Items.Add(new PendingLogReconciliationItem
                    {
                        LogId = l.Id, TableName = tableName, RecordId = recordId, Operation = l.Operation,
                        SyncGuid = resolvedCanonicalGuid ?? string.Empty, Action = PendingLogReconciliationAction.ClearedIdentical,
                        Reason = "All business fields match remote row identically."
                    });
                    logsToMarkSynced.Add((l, "Cleared identical local vs remote pending log", resolvedCanonicalGuid));
                }
            }
            else
            {
                var diffSummary = "Differs: " + string.Join("; ", diffs.Take(4));
                report.NeedsReviewCount++;
                summary.NeedsReviewCount++;
                report.Items.Add(new PendingLogReconciliationItem
                {
                    LogId = latestLog.Id, TableName = tableName, RecordId = recordId, Operation = latestLog.Operation,
                    SyncGuid = resolvedCanonicalGuid ?? string.Empty, Action = PendingLogReconciliationAction.NeedsReviewDiffers,
                    Reason = diffSummary
                });
                logsToMarkReview.Add((latestLog, diffSummary));
            }
        }

        if (dryRun)
            return report;

        bool hasWrites = logsToMarkSynced.Count > 0 || logsToMarkReview.Count > 0 || tombstoneRemovals.Count > 0;
        if (!hasWrites)
            return report;

        // Back up SyncChangeLogs BEFORE modifying any logs
        var backupTable = $"SyncChangeLogs_Backup_{DateTime.UtcNow:yyyyMMddHHmmss}";
#pragma warning disable EF1002
        await context.Database.ExecuteSqlRawAsync($"CREATE TABLE IF NOT EXISTS \"{backupTable}\" AS SELECT * FROM \"SyncChangeLogs\"").ConfigureAwait(false);
#pragma warning restore EF1002
        report.BackupTableName = backupTable;

        FuelProDbContext.BypassTracking = true;
        try
        {
            foreach (var (tLog, entity, tombGuid) in tombstoneRemovals)
            {
                await UpsertLocalSyncTombstoneAsync(context, activeStation, tLog.TableName, tombGuid, tLog.RecordId, null, DateTime.UtcNow).ConfigureAwait(false);
                if (context.Entry(entity).State != EntityState.Detached)
                {
                    context.Remove(entity);
                }
                var deadMaps = await context.SyncIdMappings
                    .Where(m => m.TableName == tLog.TableName && (m.LocalId == tLog.RecordId || m.RemoteGuid == tombGuid))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                if (deadMaps.Count > 0)
                    context.SyncIdMappings.RemoveRange(deadMaps);
            }

            foreach (var (log, reason, canonGuid) in logsToMarkSynced)
            {
                log.IsSynced = true;
                log.SyncedAt = DateTime.Now;
                if (!string.IsNullOrWhiteSpace(canonGuid))
                {
                    log.RecordGuid = canonGuid;
                    await UpsertCanonicalStationMappingAsync(context, settings, localToGuid, log.TableName, log.RecordId, canonGuid).ConfigureAwait(false);
                }

                context.AuditLogs.Add(new AuditLog
                {
                    TableName = log.TableName,
                    RecordId = log.RecordId,
                    Action = "SyncReconcileClear",
                    ModifiedBy = "SyncReconciler",
                    ModifiedAt = DateTime.Now,
                    Reason = reason.Length > 495 ? reason[..495] : reason
                });
            }

            foreach (var (log, reason) in logsToMarkReview)
            {
                log.NeedsReview = true;
                log.ReviewReason = reason.Length > 495 ? reason[..495] : reason;
            }

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            FuelProDbContext.BypassTracking = false;
        }

        return report;
    }

    public async Task<(bool Success, string Message)> ResolveReviewLogKeepRemoteAsync(int logId)
    {
        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

        var log = await context.SyncChangeLogs.FirstOrDefaultAsync(l => l.Id == logId).ConfigureAwait(false);
        if (log == null) return (false, "SyncChangeLog entry not found.");

        var activeStation = (settings.StationId ?? string.Empty).Trim();
        var allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync().ConfigureAwait(false);
        var provLogs = await context.SyncChangeLogs.AsNoTracking().Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStation).ToListAsync().ConfigureAwait(false);
        var localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, provLogs);
        var guidToLocal = BuildStationScopedGuidToLocal(allMappings, settings.StationId, provLogs);

        var entityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == log.TableName);
        if (entityType == null) return (false, $"Unknown table '{log.TableName}'.");

        var localEntity = await context.FindAsync(entityType.ClrType, log.RecordId).ConfigureAwait(false);
        string? mappedGuid = localToGuid.TryGetValue(log.TableName, out var tg) && tg.TryGetValue(log.RecordId, out var mg) ? mg : log.RecordGuid;

        Dictionary<string, object?>? remoteRow = !string.IsNullOrWhiteSpace(mappedGuid)
            ? await FetchRemoteSingleRowByGuidAsync(log.TableName, activeStation, mappedGuid).ConfigureAwait(false)
            : null;
        if (remoteRow == null && localEntity != null)
        {
            remoteRow = await FetchRemoteRowByNaturalKeyAsync(log.TableName, activeStation, localEntity, localToGuid).ConfigureAwait(false);
        }
        if (remoteRow == null)
        {
            return (false, $"Remote row for {log.TableName} #{log.RecordId} was not found on Supabase.");
        }

        var canonicalGuid = GetDictString(remoteRow, "SyncGuid")?.Trim() ?? mappedGuid;
        if (string.IsNullOrWhiteSpace(canonicalGuid))
            return (false, "Remote row returned empty SyncGuid.");

        FuelProDbContext.BypassTracking = true;
        try
        {
            if (localEntity != null)
            {
                var entry = context.Entry(localEntity);
                var fkMapByProp = FkConfigByTable.TryGetValue(log.TableName, out var fks)
                    ? fks.ToDictionary(f => f.FkProperty, f => f.ReferencedTable, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var prop in entityType.GetProperties())
                {
                    if (prop.IsPrimaryKey()) continue;
                    if (!TryGetDictValue(remoteRow, prop.Name, out var rVal)) continue;

                    if (fkMapByProp.TryGetValue(prop.Name, out var refTable) && rVal != null && Guid.TryParse(rVal.ToString(), out _))
                    {
                        if (guidToLocal.TryGetValue(refTable, out var refMap) && refMap.TryGetValue(rVal.ToString()!.Trim(), out var refLocalId))
                        {
                            rVal = refLocalId;
                        }
                        else
                        {
                            continue;
                        }
                    }

                    if (rVal == null)
                    {
                        if (Nullable.GetUnderlyingType(prop.ClrType) != null || !prop.ClrType.IsValueType)
                            entry.Property(prop.Name).CurrentValue = null;
                        continue;
                    }

                    var targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                    object converted = targetType == typeof(DateTime)
                        ? SyncTimestampHelper.ParseForPull(entityType.ClrType, prop.Name, rVal)
                        : targetType == typeof(Guid)
                            ? Guid.Parse(rVal.ToString()!)
                            : targetType.IsEnum
                                ? Enum.Parse(targetType, rVal.ToString()!)
                                : Convert.ChangeType(rVal, targetType, CultureInfo.InvariantCulture);
                    entry.Property(prop.Name).CurrentValue = converted;
                }
            }

            await UpsertCanonicalStationMappingAsync(context, settings, localToGuid, log.TableName, log.RecordId, canonicalGuid).ConfigureAwait(false);

            var relatedLogs = await context.SyncChangeLogs
                .Where(l => !l.IsSynced && l.TableName == log.TableName && l.RecordId == log.RecordId)
                .ToListAsync()
                .ConfigureAwait(false);
            foreach (var rl in relatedLogs)
            {
                rl.IsSynced = true;
                rl.SyncedAt = DateTime.Now;
                rl.NeedsReview = false;
                rl.ReviewReason = null;
                rl.RecordGuid = canonicalGuid;
            }

            context.AuditLogs.Add(new AuditLog
            {
                TableName = log.TableName,
                RecordId = log.RecordId,
                Action = "KeepRemote",
                ModifiedBy = "Developer",
                ModifiedAt = DateTime.Now,
                Reason = $"Resolved NeedsReview log #{logId} by keeping remote row ({canonicalGuid})."
            });

            await context.SaveChangesAsync().ConfigureAwait(false);
        }
        finally
        {
            FuelProDbContext.BypassTracking = false;
        }

        return (true, $"Applied remote values and cleared {log.TableName} #{log.RecordId}.");
    }

    public async Task<(bool Success, string Message)> ResolveReviewLogKeepLocalAsync(int logId)
    {
        var settings = await _configService.GetSettingsAsync().ConfigureAwait(false);
        _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

        using var scope = _serviceProvider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

        var log = await context.SyncChangeLogs.FirstOrDefaultAsync(l => l.Id == logId).ConfigureAwait(false);
        if (log == null) return (false, "SyncChangeLog entry not found.");

        var activeStation = (settings.StationId ?? string.Empty).Trim();
        var allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync().ConfigureAwait(false);
        var provLogs = await context.SyncChangeLogs.AsNoTracking().Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStation).ToListAsync().ConfigureAwait(false);
        var localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, provLogs);

        var entityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == log.TableName);
        var localEntity = entityType != null ? await context.FindAsync(entityType.ClrType, log.RecordId).ConfigureAwait(false) : null;
        if (localEntity == null)
            return (false, $"Local {log.TableName} #{log.RecordId} no longer exists.");

        // If a remote row exists under another SyncGuid by natural key (e.g. CashDenominations / PumpMappings), adopt its canonical SyncGuid so push updates rather than hitting 409.
        var remoteNatural = await FetchRemoteRowByNaturalKeyAsync(log.TableName, activeStation, localEntity, localToGuid).ConfigureAwait(false);
        var canonicalGuid = GetDictString(remoteNatural, "SyncGuid")?.Trim();
        if (!string.IsNullOrWhiteSpace(canonicalGuid))
        {
            await UpsertCanonicalStationMappingAsync(context, settings, localToGuid, log.TableName, log.RecordId, canonicalGuid).ConfigureAwait(false);
            log.RecordGuid = canonicalGuid;
        }

        // Bump local authority timestamp / UpdatedAt if entity has one so remote timestamp check accepts local edit
        var updatedProp = entityType!.FindProperty("UpdatedAt") ?? entityType.FindProperty("LastUpdated");
        if (updatedProp != null)
        {
            FuelProDbContext.BypassTracking = true;
            try
            {
                context.Entry(localEntity).Property(updatedProp.Name).CurrentValue = DateTime.Now.AddMinutes(5);
                await context.SaveChangesAsync().ConfigureAwait(false);
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }
        }

        log.NeedsReview = false;
        log.ReviewReason = null;
        log.CreatedAt = DateTime.Now;
        context.AuditLogs.Add(new AuditLog
        {
            TableName = log.TableName,
            RecordId = log.RecordId,
            Action = "KeepLocal",
            ModifiedBy = "Developer",
            ModifiedAt = DateTime.Now,
            Reason = $"Resolved NeedsReview log #{logId} by keeping local values for push."
        });
        await context.SaveChangesAsync().ConfigureAwait(false);

        await PerformPushAsync(settings, ignoreConflictBackoff: true).ConfigureAwait(false);
        return (true, $"Pushed local values for {log.TableName} #{log.RecordId}.");
    }

    private async Task<Dictionary<string, object?>?> FetchRemoteSingleRowByGuidAsync(string tableName, string stationId, string syncGuid)
    {
        if (string.IsNullOrWhiteSpace(syncGuid)) return null;
        var stFilter = !string.IsNullOrWhiteSpace(stationId) ? $"station_id=eq.{Uri.EscapeDataString(stationId)}&" : string.Empty;
        var resp = await _httpClient.SendRequestAsync(HttpMethod.Get, $"{tableName}?{stFilter}SyncGuid=eq.{Uri.EscapeDataString(syncGuid)}&limit=1").ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;
        var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
        return rows != null && rows.Count > 0 ? new Dictionary<string, object?>(rows[0], StringComparer.OrdinalIgnoreCase) : null;
    }

    private async Task<Dictionary<string, object?>?> FetchRemoteRowByNaturalKeyAsync(
        string tableName,
        string stationId,
        object localEntity,
        Dictionary<string, Dictionary<int, string>> localToGuid)
    {
        var stFilter = !string.IsNullOrWhiteSpace(stationId) ? $"station_id=eq.{Uri.EscapeDataString(stationId)}&" : string.Empty;
        string? endpoint = null;

        if (localEntity is PumpMapping pm && pm.PumpId > 0 && pm.NozzleNumber > 0)
        {
            endpoint = $"PumpMappings?{stFilter}PumpId=eq.{pm.PumpId}&NozzleNumber=eq.{pm.NozzleNumber}&limit=1";
        }
        else if (localEntity is CashDenomination cash && cash.DsmEntryId > 0 && !string.IsNullOrWhiteSpace(cash.CashType)
            && localToGuid.TryGetValue("DsmEntries", out var dsmMap) && dsmMap.TryGetValue(cash.DsmEntryId, out var parentGuid))
        {
            endpoint = $"CashDenominations?DsmEntryId=eq.{Uri.EscapeDataString(parentGuid)}&CashType=eq.{Uri.EscapeDataString(cash.CashType)}&limit=1";
        }
        else if (localEntity is User u && !string.IsNullOrWhiteSpace(u.Username))
        {
            endpoint = $"Users?Username=eq.{Uri.EscapeDataString(u.Username.Trim())}&limit=1";
        }
        else if (localEntity is Creditor c && !string.IsNullOrWhiteSpace(c.Name))
        {
            endpoint = $"Creditors?{stFilter}Name=eq.{Uri.EscapeDataString(c.Name.Trim())}&limit=1";
        }
        else if (localEntity is PaymentCollection pc && pc.DsmEntryId > 0
            && localToGuid.TryGetValue("DsmEntries", out var pcDsmMap) && pcDsmMap.TryGetValue(pc.DsmEntryId, out var pcParentGuid))
        {
            endpoint = $"PaymentCollections?DsmEntryId=eq.{Uri.EscapeDataString(pcParentGuid)}&limit=1";
        }

        if (endpoint == null) return null;
        var resp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return null;
        var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
        return rows != null && rows.Count > 0 ? new Dictionary<string, object?>(rows[0], StringComparer.OrdinalIgnoreCase) : null;
    }

    private static List<string> CompareLocalAndRemoteEntityFields(
        FuelProDbContext context,
        Microsoft.EntityFrameworkCore.Metadata.IEntityType entityType,
        string tableName,
        object localEntity,
        Dictionary<string, object?> remoteRow,
        Dictionary<string, Dictionary<int, string>> localToGuid)
    {
        var diffs = new List<string>();
        var localEntry = context.Entry(localEntity);
        var fkMap = FkConfigByTable.TryGetValue(tableName, out var fks)
            ? fks.ToDictionary(f => f.FkProperty, f => f.ReferencedTable, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var skipProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SyncGuid", "CreatedAt", "UpdatedAt", "LastUpdated", "SyncedAt",
            "station_id", "machine_id", "updated_at", "created_at", "local_id"
        };

        foreach (var prop in entityType.GetProperties())
        {
            if (prop.IsPrimaryKey() || skipProps.Contains(prop.Name))
                continue;
            if (!TryGetDictValue(remoteRow, prop.Name, out var remoteVal))
                continue;

            var localVal = localEntry.Property(prop.Name).CurrentValue;

            if (fkMap.TryGetValue(prop.Name, out var refTable))
            {
                string? localFkGuid = null;
                if (localVal != null && int.TryParse(localVal.ToString(), out var fkInt) && fkInt > 0 &&
                    localToGuid.TryGetValue(refTable, out var refMap) && refMap.TryGetValue(fkInt, out var mapped))
                {
                    localFkGuid = mapped;
                }
                var remoteFkStr = remoteVal?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(localFkGuid) && string.IsNullOrWhiteSpace(remoteFkStr))
                    continue;
                if (!string.Equals(localFkGuid, remoteFkStr, StringComparison.OrdinalIgnoreCase))
                    diffs.Add($"{prop.Name}(Local={localFkGuid ?? localVal}, Remote={remoteFkStr})");
                continue;
            }

            if (localVal == null && remoteVal == null) continue;
            if (localVal == null || remoteVal == null)
            {
                if (localVal == null && remoteVal is string rs && string.IsNullOrWhiteSpace(rs)) continue;
                if (remoteVal == null && localVal is string ls && string.IsNullOrWhiteSpace(ls)) continue;
                diffs.Add($"{prop.Name}(Local={localVal ?? "null"}, Remote={remoteVal ?? "null"})");
                continue;
            }

            var coreType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if (coreType == typeof(double) || coreType == typeof(decimal) || coreType == typeof(float))
            {
                double ld = Convert.ToDouble(localVal, CultureInfo.InvariantCulture);
                double rd = Convert.ToDouble(remoteVal, CultureInfo.InvariantCulture);
                if (Math.Abs(ld - rd) >= 0.01)
                    diffs.Add($"{prop.Name}(Local={ld:F2}, Remote={rd:F2})");
            }
            else if (coreType == typeof(bool))
            {
                bool lb = Convert.ToBoolean(localVal, CultureInfo.InvariantCulture);
                bool rb = Convert.ToBoolean(remoteVal, CultureInfo.InvariantCulture);
                if (lb != rb)
                    diffs.Add($"{prop.Name}(Local={lb}, Remote={rb})");
            }
            else if (coreType == typeof(int) || coreType == typeof(long))
            {
                long li = Convert.ToInt64(localVal, CultureInfo.InvariantCulture);
                long ri = Convert.ToInt64(remoteVal, CultureInfo.InvariantCulture);
                if (li != ri)
                    diffs.Add($"{prop.Name}(Local={li}, Remote={ri})");
            }
            else if (coreType == typeof(DateTime))
            {
                var ldt = ((DateTime)localVal).Date;
                var rdt = SyncTimestampHelper.ParseForPull(entityType.ClrType, prop.Name, remoteVal).Date;
                if (ldt != rdt)
                    diffs.Add($"{prop.Name}(Local={ldt:yyyy-MM-dd}, Remote={rdt:yyyy-MM-dd})");
            }
            else
            {
                var ls = localVal.ToString()?.Trim() ?? string.Empty;
                var rs = remoteVal.ToString()?.Trim() ?? string.Empty;
                if (!string.Equals(ls, rs, StringComparison.OrdinalIgnoreCase))
                    diffs.Add($"{prop.Name}(Local='{ls}', Remote='{rs}')");
            }
        }

        return diffs;
    }

    /// <summary>
    /// Reconciles CashDenominations HTTP 409 / 23505 conflicts on natural key (DsmEntryId, CashType)
    /// when local and remote hold different SyncGuids for the same entry & cash drawer.
    /// Adopts the canonical SyncGuid ONLY when parent DsmEntry, station ownership, and all denomination
    /// values match; preserves divergent/ambiguous local pending data without overwriting or deleting remote rows.
    /// </summary>
    private async Task<(bool Resolved, string? ErrorMessage)> HandleCashDenominationConflictBatchAsync(
        FuelProDbContext context,
        List<Dictionary<string, object?>> batch,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        SyncSettings settings,
        string rawError)
    {
        var activeStation = (settings.StationId ?? string.Empty).Trim();
        foreach (var rec in batch)
        {
            var localSyncGuid = rec.TryGetValue("SyncGuid", out var sgObj) ? sgObj?.ToString()?.Trim() : null;
            int localId = rec.TryGetValue("local_id", out var lidObj) && lidObj != null ? Convert.ToInt32(lidObj) : 0;
            var remoteDsmGuid = rec.TryGetValue("DsmEntryId", out var dsmObj) ? dsmObj?.ToString()?.Trim() : null;
            var cashType = rec.TryGetValue("CashType", out var ctObj) ? ctObj?.ToString()?.Trim() : null;

            if (localId <= 0 || string.IsNullOrWhiteSpace(remoteDsmGuid) || string.IsNullOrWhiteSpace(cashType))
            {
                return (false, $"409 Conflict on CashDenominations with incomplete identity/natural key: {rawError}");
            }

            var localCash = await context.Set<CashDenomination>()
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.CashDenomId == localId)
                .ConfigureAwait(false);
            if (localCash == null || !string.Equals(localCash.CashType?.Trim(), cashType, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"409 Conflict on CashDenominations LocalId={localId}: local entity missing or CashType mismatch.");
            }

            // Verify local parent DsmEntry maps deterministically to remoteDsmGuid for the active station
            var parentMappings = await context.SyncIdMappings
                .AsNoTracking()
                .Where(m => m.TableName == "DsmEntries" && m.LocalId == localCash.DsmEntryId)
                .ToListAsync()
                .ConfigureAwait(false);
            var parentLogs = await context.SyncChangeLogs
                .AsNoTracking()
                .Where(l => l.TableName == "DsmEntries" && l.RecordId == localCash.DsmEntryId)
                .ToListAsync()
                .ConfigureAwait(false);
            var localParentMapping = SelectStationScopedMapping(parentMappings, "DsmEntries", localCash.DsmEntryId, activeStation, parentLogs);
            var resolvedParentGuid = localParentMapping?.RemoteGuid?.Trim();
            if (string.IsNullOrWhiteSpace(resolvedParentGuid) &&
                localToGuid.TryGetValue("DsmEntries", out var dsmGuidMap) &&
                dsmGuidMap.TryGetValue(localCash.DsmEntryId, out var memParentGuid))
            {
                resolvedParentGuid = memParentGuid?.Trim();
            }

            if (string.IsNullOrWhiteSpace(resolvedParentGuid) ||
                !string.Equals(resolvedParentGuid, remoteDsmGuid, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"409 Conflict on CashDenominations LocalId={localId}: parent DsmEntryId={localCash.DsmEntryId} mapping is missing or ambiguous.");
            }

            // Verify parent DsmEntry ownership on Supabase
            var parentEndpoint = $"DsmEntries?SyncGuid=eq.{Uri.EscapeDataString(remoteDsmGuid)}&select=SyncGuid,station_id&limit=1";
            var parentResp = await _httpClient.SendRequestAsync(HttpMethod.Get, parentEndpoint).ConfigureAwait(false);
            if (!parentResp.IsSuccessStatusCode)
            {
                return (false, $"409 Conflict parent DsmEntry lookup failed ({parentResp.StatusCode}): {rawError}");
            }

            var parentRows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(
                await parentResp.Content.ReadAsStringAsync().ConfigureAwait(false), PullJsonSettings);
            if (parentRows == null || parentRows.Count == 0)
            {
                return (false, $"409 Conflict on CashDenominations LocalId={localId}: remote parent DsmEntry {remoteDsmGuid} was not found.");
            }

            var remoteParentStation = GetDictString(parentRows[0], "station_id")?.Trim();
            if (!string.IsNullOrWhiteSpace(remoteParentStation) &&
                !string.IsNullOrWhiteSpace(activeStation) &&
                !string.Equals(remoteParentStation, activeStation, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"409 Conflict on CashDenominations LocalId={localId}: parent DsmEntry {remoteDsmGuid} belongs to station '{remoteParentStation}', not '{activeStation}'.");
            }

            // Query by unique index natural key (DsmEntryId, CashType) without hiding rows behind station_id
            var endpoint =
                $"CashDenominations?DsmEntryId=eq.{Uri.EscapeDataString(remoteDsmGuid)}&CashType=eq.{Uri.EscapeDataString(cashType)}" +
                "&select=SyncGuid,station_id,machine_id,DsmEntryId,CashType,Denom500,Denom200,Denom100,Denom50,Denom20,Denom10,Coins,TotalAmount,updated_at&limit=2";
            var lookupResp = await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint).ConfigureAwait(false);
            if (!lookupResp.IsSuccessStatusCode)
            {
                return (false, $"409 Conflict lookup failed for CashDenominations ({lookupResp.StatusCode}): {rawError}");
            }

            var lookupJson = await lookupResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var rows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(lookupJson, PullJsonSettings);
            if (rows == null || rows.Count != 1)
            {
                return (false, $"409 Conflict on CashDenominations ({remoteDsmGuid}/{cashType}) could not uniquely identify conflicting remote row (found {rows?.Count ?? 0}): {rawError}");
            }

            var remoteRow = rows[0];
            var canonicalGuid = GetDictString(remoteRow, "SyncGuid")?.Trim();
            if (string.IsNullOrWhiteSpace(canonicalGuid))
            {
                return (false, $"409 Conflict on CashDenominations ({remoteDsmGuid}/{cashType}) returned empty remote SyncGuid.");
            }

            var remoteStation = GetDictString(remoteRow, "station_id")?.Trim();
            if (!string.IsNullOrWhiteSpace(remoteStation) &&
                !string.IsNullOrWhiteSpace(activeStation) &&
                !string.Equals(remoteStation, activeStation, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Cross-station conflict on CashDenominations ({remoteDsmGuid}/{cashType}): remote row {canonicalGuid} belongs to station '{remoteStation}', not '{activeStation}'.");
            }

            var remoteDsmFromRow = GetDictString(remoteRow, "DsmEntryId")?.Trim();
            var remoteCashType = GetDictString(remoteRow, "CashType")?.Trim();
            if (!string.Equals(remoteDsmFromRow, remoteDsmGuid, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(remoteCashType, cashType, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"409 Conflict on CashDenominations LocalId={localId}: remote natural key does not match ({remoteDsmGuid}/{cashType}).");
            }

            int GetRemoteInt(string key)
                => TryGetDictValue(remoteRow, key, out var v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : 0;
            double GetRemoteDouble(string key)
                => TryGetDictValue(remoteRow, key, out var v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0.0;

            int r500 = GetRemoteInt("Denom500");
            int r200 = GetRemoteInt("Denom200");
            int r100 = GetRemoteInt("Denom100");
            int r50 = GetRemoteInt("Denom50");
            int r20 = GetRemoteInt("Denom20");
            int r10 = GetRemoteInt("Denom10");
            int rCoins = GetRemoteInt("Coins");
            double rTotal = GetRemoteDouble("TotalAmount");

            bool valuesEquivalent =
                localCash.Denom500 == r500 &&
                localCash.Denom200 == r200 &&
                localCash.Denom100 == r100 &&
                localCash.Denom50 == r50 &&
                localCash.Denom20 == r20 &&
                localCash.Denom10 == r10 &&
                localCash.Coins == rCoins &&
                Math.Abs(localCash.TotalAmount - rTotal) < 0.01;

            if (!valuesEquivalent)
            {
                // CashDenomination has no authoritative local UpdatedAt column; never guess edit order or overwrite remote.
                var cashReason = $"CashDenominations 409 mismatch ({cashType}): Local={localCash.TotalAmount:N2}, Remote={rTotal:N2} (RemoteGuid={canonicalGuid}).";
                await MarkRecordLogsNeedsReviewAsync(context, "CashDenominations", localId, cashReason).ConfigureAwait(false);
                _logger.Warning(
                    "CashDenominations 409 flagged NeedsReview without overwriting remote: LocalId={Id}, CashType={CashType}, CanonicalGuid={Guid}, LocalTotal={LocalTotal}, RemoteTotal={RemoteTotal}",
                    localId, cashType, canonicalGuid, localCash.TotalAmount, rTotal);
                return (false, cashReason);
            }

            // Values and parent/station identity are equivalent: idempotently adopt canonical remote SyncGuid
            var oldMappings = await context.SyncIdMappings
                .Where(m => m.TableName == "CashDenominations" &&
                            (m.LocalId == localId || m.RemoteGuid == canonicalGuid || (!string.IsNullOrEmpty(localSyncGuid) && m.RemoteGuid == localSyncGuid)))
                .ToListAsync()
                .ConfigureAwait(false);
            var conflictingForeignMapping = oldMappings.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.StationId) &&
                !string.IsNullOrWhiteSpace(activeStation) &&
                !string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.RemoteGuid, canonicalGuid, StringComparison.OrdinalIgnoreCase));
            if (conflictingForeignMapping != null)
            {
                return (false, $"409 Conflict on CashDenominations LocalId={localId}: remote SyncGuid {canonicalGuid} is mapped locally to station '{conflictingForeignMapping.StationId}'.");
            }

            var stationScopedToRemove = oldMappings
                .Where(m => string.IsNullOrWhiteSpace(m.StationId) || string.Equals(m.StationId.Trim(), activeStation, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (stationScopedToRemove.Count > 0)
            {
                context.SyncIdMappings.RemoveRange(stationScopedToRemove);
                await context.SaveChangesAsync().ConfigureAwait(false);
            }

            context.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = "CashDenominations",
                LocalId = localId,
                RemoteGuid = canonicalGuid,
                StationId = string.IsNullOrEmpty(activeStation) ? null : activeStation
            });
            await context.SaveChangesAsync().ConfigureAwait(false);

            if (!localToGuid.ContainsKey("CashDenominations"))
                localToGuid["CashDenominations"] = new Dictionary<int, string>();
            localToGuid["CashDenominations"][localId] = canonicalGuid;

            _logger.Information(
                "Adopted canonical SyncGuid={Guid} for equivalent CashDenominations LocalId={Id} ({CashType}) without overwriting remote.",
                canonicalGuid, localId, cashType);
        }

        return (true, null);
    }

    private async Task<(bool Resolved, string? ErrorMessage)> HandleDsmPumpAssignmentConflictBatchAsync(
        FuelProDbContext context,
        List<Dictionary<string, object?>> batch,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        SyncSettings settings,
        string rawError)
    {
        foreach (var rec in batch)
        {
            var localSyncGuid = rec.TryGetValue("SyncGuid", out var sgObj) ? sgObj?.ToString() : null;
            int localId = rec.TryGetValue("local_id", out var lidObj) && lidObj != null ? Convert.ToInt32(lidObj) : 0;
            int pumpId = rec.TryGetValue("PumpId", out var pObj) && pObj != null ? Convert.ToInt32(pObj) : 0;
            string shiftType = rec.TryGetValue("ShiftType", out var shObj) ? shObj?.ToString()?.Trim() ?? "" : "";
            string? remoteDsmGuid = rec.TryGetValue("DsmUserId", out var dObj) ? dObj?.ToString() : null;
            bool isActive = rec.TryGetValue("IsActive", out var aObj) && aObj != null && Convert.ToBoolean(aObj);

            if (pumpId <= 0 || string.IsNullOrWhiteSpace(shiftType))
            {
                return (false, $"DsmPumpAssignments conflict on invalid Pump/Shift ({pumpId}/{shiftType}): {rawError}");
            }

            // 1. Check if this exact assignment SyncGuid already exists remotely
            if (!string.IsNullOrWhiteSpace(localSyncGuid))
            {
                var selfResp = await _httpClient.SendRequestAsync(
                    HttpMethod.Get,
                    $"DsmPumpAssignments?SyncGuid=eq.{Uri.EscapeDataString(localSyncGuid)}&station_id=eq.{Uri.EscapeDataString(settings.StationId)}&limit=1");
                if (selfResp.IsSuccessStatusCode)
                {
                    var selfRows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(
                        await selfResp.Content.ReadAsStringAsync(), PullJsonSettings);
                    if (selfRows != null && selfRows.Count > 0)
                    {
                        continue;
                    }
                }
            }

            if (!isActive)
            {
                return (false, $"DsmPumpAssignments deactivation conflict on Pump {pumpId} Shift {shiftType}: {rawError}");
            }

            // 2. Inspect conflicting active remote row(s) on (station_id, PumpId, ShiftType, IsActive=true)
            var activeEndpoint = $"DsmPumpAssignments?station_id=eq.{Uri.EscapeDataString(settings.StationId)}&PumpId=eq.{pumpId}&ShiftType=eq.{Uri.EscapeDataString(shiftType)}&IsActive=eq.true";
            var activeResp = await _httpClient.SendRequestAsync(HttpMethod.Get, activeEndpoint);
            if (!activeResp.IsSuccessStatusCode)
            {
                return (false, $"Unable to inspect conflicting remote assignment for Pump {pumpId} Shift {shiftType} ({activeResp.StatusCode}).");
            }

            var remoteActives = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(
                await activeResp.Content.ReadAsStringAsync(), PullJsonSettings) ?? new List<Dictionary<string, object?>>();

            if (remoteActives.Count == 0)
            {
                // Transient race resolved: retry once
                var retryResp = await _httpClient.SendRequestAsync(
                    HttpMethod.Post, "DsmPumpAssignments", JsonConvert.SerializeObject(new[] { rec }), isUpsert: true, onConflict: "SyncGuid");
                if (!retryResp.IsSuccessStatusCode)
                {
                    return (false, $"DsmPumpAssignments retry failed for Pump {pumpId} Shift {shiftType}: {await retryResp.Content.ReadAsStringAsync()}");
                }
                continue;
            }

            // 3. Check if remote active row is an idempotent identical match
            if (remoteActives.Count == 1)
            {
                var r0 = remoteActives[0];
                var rGuid = GetDictString(r0, "SyncGuid");
                var rDsmGuid = GetDictString(r0, "DsmUserId");
                var rConnJson = GetDictString(r0, "ConnectedPumpIdsJson");
                var lConnJson = rec.TryGetValue("ConnectedPumpIdsJson", out var lcObj) ? lcObj?.ToString() : null;

                if (!string.IsNullOrWhiteSpace(rGuid) &&
                    string.Equals(rDsmGuid, remoteDsmGuid, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(rConnJson ?? "", lConnJson ?? "", StringComparison.OrdinalIgnoreCase) &&
                    localId > 0)
                {
                    var dsmAssignMaps = await context.SyncIdMappings
                        .Where(m => m.TableName == "DsmPumpAssignments" && m.LocalId == localId)
                        .ToListAsync();
                    var dsmAssignLogs = await context.SyncChangeLogs
                        .AsNoTracking()
                        .Where(l => l.TableName == "DsmPumpAssignments" && l.RecordId == localId)
                        .ToListAsync();
                    var existingMap = SelectStationScopedMapping(dsmAssignMaps, "DsmPumpAssignments", localId, settings.StationId, dsmAssignLogs);
                    if (existingMap != null)
                    {
                        existingMap.RemoteGuid = rGuid;
                        if (string.IsNullOrWhiteSpace(existingMap.StationId) && !string.IsNullOrWhiteSpace(settings.StationId))
                            existingMap.StationId = settings.StationId.Trim();
                    }
                    else
                    {
                        context.SyncIdMappings.Add(new SyncIdMapping
                        {
                            TableName = "DsmPumpAssignments",
                            LocalId = localId,
                            RemoteGuid = rGuid,
                            StationId = string.IsNullOrWhiteSpace(settings.StationId) ? null : settings.StationId.Trim()
                        });
                    }
                    if (!localToGuid.ContainsKey("DsmPumpAssignments"))
                        localToGuid["DsmPumpAssignments"] = new Dictionary<int, string>();
                    localToGuid["DsmPumpAssignments"][localId] = rGuid;
                    await context.SaveChangesAsync();
                    continue;
                }
            }

            // 4. Strict authority verification before deactivating any conflicting remote assignment:
            // Only supersede remote row R if we verify locally that R is already deactivated/superseded
            // for this station, pump, shift, DSM, and date (and R was not updated later by another PC).
            var localNewEntity = localId > 0
                ? await context.DsmPumpAssignments.AsNoTracking().FirstOrDefaultAsync(a => a.DsmPumpAssignmentId == localId)
                : null;
            DateTime localNewUtc = localNewEntity != null
                ? SyncTimestampHelper.ToUtcDateTime(localNewEntity.AssignedDate, SyncTimestampSemantics.LocalInstant)
                : DateTime.MinValue;

            bool allConflictsSafelySuperseded = true;
            foreach (var r in remoteActives)
            {
                var rGuid = GetDictString(r, "SyncGuid");
                var rStation = GetDictString(r, "station_id") ?? "";
                var rDsmGuid = GetDictString(r, "DsmUserId");
                var rMachine = GetDictString(r, "machine_id");

                if (string.IsNullOrWhiteSpace(rGuid) ||
                    !string.Equals(rStation.Trim(), settings.StationId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    allConflictsSafelySuperseded = false;
                    break;
                }

                // Resolve local deactivated counterpart for R
                DsmPumpAssignment? localDeactivated = null;
                var rMap = await context.SyncIdMappings.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.TableName == "DsmPumpAssignments" && m.RemoteGuid == rGuid);
                if (rMap != null)
                {
                    var mappedEntity = await context.DsmPumpAssignments.AsNoTracking()
                        .FirstOrDefaultAsync(a => a.DsmPumpAssignmentId == rMap.LocalId);
                    if (mappedEntity != null && !mappedEntity.IsActive && mappedEntity.PumpId == pumpId &&
                        string.Equals(mappedEntity.ShiftType, shiftType, StringComparison.OrdinalIgnoreCase))
                    {
                        localDeactivated = mappedEntity;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(rDsmGuid))
                {
                    var dsmMap = await context.SyncIdMappings.AsNoTracking()
                        .FirstOrDefaultAsync(m => m.TableName == "DsmUsers" && m.RemoteGuid == rDsmGuid);
                    if (dsmMap != null)
                    {
                        localDeactivated = await context.DsmPumpAssignments.AsNoTracking()
                            .Where(a => !a.IsActive && a.DsmUserId == dsmMap.LocalId && a.PumpId == pumpId && a.ShiftType.ToLower() == shiftType.ToLower())
                            .OrderByDescending(a => a.AssignedDate)
                            .FirstOrDefaultAsync();
                    }
                }

                DateTime remoteAssignedUtc = r.TryGetValue("AssignedDate", out var raVal) && raVal != null
                    ? SyncTimestampHelper.ToUtcDateTime(SyncTimestampHelper.ParseForPull(typeof(DsmPumpAssignment), "AssignedDate", raVal), SyncTimestampSemantics.LocalInstant)
                    : DateTime.MaxValue;
                DateTime remoteUpdatedUtc = r.TryGetValue("updated_at", out var ruVal) && ruVal != null && DateTime.TryParse(ruVal.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedRu)
                    ? parsedRu
                    : DateTime.MinValue;

                bool sameMachine = string.Equals(rMachine, settings.MachineId, StringComparison.OrdinalIgnoreCase);
                bool remoteIsNotNewer = localNewEntity != null && remoteAssignedUtc <= localNewUtc && (sameMachine || remoteUpdatedUtc <= localNewUtc);

                if (localDeactivated == null || !remoteIsNotNewer)
                {
                    allConflictsSafelySuperseded = false;
                    _logger.Warning(
                        "Refusing to deactivate conflicting remote active DsmPumpAssignment SyncGuid={RemoteGuid} on Pump {Pump} Shift {Shift} (LocalDeactivatedFound={Found}, SameMachine={SameMachine}, RemoteAssignedUtc={RemoteUtc}, LocalNewUtc={LocalUtc}).",
                        rGuid, pumpId, shiftType, localDeactivated != null, sameMachine, remoteAssignedUtc, localNewUtc);
                    break;
                }

                var patchJson = JsonConvert.SerializeObject(new
                {
                    IsActive = false,
                    updated_at = SyncTimestampHelper.FormatUtcIso(DateTime.UtcNow)
                });
                var patchResp = await _httpClient.SendRequestAsync(
                    HttpMethod.Patch,
                    $"DsmPumpAssignments?SyncGuid=eq.{Uri.EscapeDataString(rGuid)}&station_id=eq.{Uri.EscapeDataString(settings.StationId)}",
                    patchJson);
                if (!patchResp.IsSuccessStatusCode)
                {
                    allConflictsSafelySuperseded = false;
                    break;
                }
            }

            if (!allConflictsSafelySuperseded)
            {
                return (false, $"Active remote assignment conflict on Pump {pumpId} Shift {shiftType}; remote record could not be safely verified as superseded.");
            }

            // Re-attempt upserting the new active assignment after verified stale cleanup
            var retryInsert = await _httpClient.SendRequestAsync(
                HttpMethod.Post, "DsmPumpAssignments", JsonConvert.SerializeObject(new[] { rec }), isUpsert: true, onConflict: "SyncGuid");
            if (!retryInsert.IsSuccessStatusCode)
            {
                return (false, $"DsmPumpAssignments upsert retry failed on Pump {pumpId} Shift {shiftType}: {await retryInsert.Content.ReadAsStringAsync()}");
            }
        }

        return (true, null);
    }

    // ═══════════════════════════════════════════════════════════════════
    // PULL SYNC — Supabase → Local changes (GUID-based)
    // ═══════════════════════════════════════════════════════════════════

    private async Task PerformPullAsync(SyncSettings settings, bool forcePull = false)
    {
        _pullInProgress = true;
        try
        {
            await PerformPullCoreAsync(settings, forcePull).ConfigureAwait(false);
        }
        finally
        {
            _pullInProgress = false;
        }
    }

    private async Task PerformPullCoreAsync(SyncSettings settings, bool forcePull = false)
    {
        using var context = _serviceProvider.GetRequiredService<FuelProDbContext>();
        var pullStartTime = DateTime.UtcNow;
        var upperWatermark = pullStartTime.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
        bool pullSucceededCompletely = true;

        int pendingAtPullStart = await GetSyncedTablesPendingCountAsync(context);
        UpdateStatus(settings.LastSyncTime, pendingAtPullStart, true, "Pulling updates...");

        // Load ALL existing ID mappings into memory for fast bidirectional lookup (station-scoped across all synced tables)
        var activeStationTrim = (settings.StationId ?? string.Empty).Trim();
        var allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync().ConfigureAwait(false);
        var stationProvenanceLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStationTrim && l.StationId != settings.StationId)
            .ToListAsync()
            .ConfigureAwait(false);
        var guidToLocal = BuildStationScopedGuidToLocal(allMappings, settings.StationId, stationProvenanceLogs);
        var localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, stationProvenanceLogs);
        // Per-pull-cycle cache prevents repeated on-demand HTTP requests for identical parent GUIDs
        var verifiedParentCache = new Dictionary<(string TableName, string Guid), int?>();

        var effectivePullTime = settings.LastPullTime == default ? settings.LastSyncTime : settings.LastPullTime;
        var utcEffective = SyncTimestampHelper.ToUtcDateTime(effectivePullTime, SyncTimestampSemantics.LocalInstant);
        bool operationalDataChanged = false;
        bool configOrProfileDsmChanged = false;
        bool pettyCashChanged = false;
        bool inventoryChanged = false;
        bool payrollChanged = false;
        bool debtorChanged = false;
        int totalAppliedRecords = 0;
        var touchedDsmEntryGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fetchedGuidsByTableThisCycle = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var localStationTrim = (settings.StationId ?? string.Empty).Trim();

        // Pre-load pending local non-delete changes so pull (including forcePull) never silently overwrites unsynced edits
        var conflictState = new PendingPullConflictState();
        var pendingPullCheckLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => !l.IsSynced && l.Operation != "DELETE")
            .ToListAsync();
        foreach (var log in pendingPullCheckLogs)
        {
            var key = (log.TableName, log.RecordId);
            var logUtc = SyncTimestampHelper.ToUtcDateTime(log.CreatedAt, SyncTimestampSemantics.LocalInstant);
            if (!conflictState.PendingLogsByRecord.TryGetValue(key, out var existingLogUtc) || logUtc > existingLogUtc)
            {
                conflictState.PendingLogsByRecord[key] = logUtc;
            }
        }

        bool isRecoveryPass = false;
        Dictionary<string, List<Dictionary<string, object?>>>? recoveredRecordsByTable = null;
        while (true)
        {
        foreach (var tableDef in PullTableOrder)
        {
            if (isRecoveryPass && tableDef.TableName == "SyncChangeLogs")
            {
                continue;
            }
            if (tableDef.TableName == "SyncChangeLogs")
            {
                // Special handling for pulling delete propagation logs using its own per-table checkpoint
                var syncLogsEffectivePull = forcePull
                    ? DateTime.MinValue
                    : settings.GetEffectiveTablePullTime("SyncChangeLogs");
                var utcSyncLogsEffective = SyncTimestampHelper.ToUtcDateTime(syncLogsEffectivePull, SyncTimestampSemantics.LocalInstant);
                var logQueryCursor = (forcePull || utcSyncLogsEffective <= DateTime.MinValue.AddMinutes(5))
                    ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)
                    : utcSyncLogsEffective.AddMinutes(-5);
                var logQueryTime = logQueryCursor.ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                const int logPageSize = 500;
                int logOffset = 0;
                var allDeleteLogs = new List<Dictionary<string, object>>();
                bool syncLogsBatchSucceeded = true;
                HttpResponseMessage? lastFailedLogResponse = null;
                string? lastFailedLogError = null;

                while (true)
                {
                    var pagedLogEndpoint = logOffset == 0
                        ? $"SyncChangeLogs?station_id=eq.{settings.StationId}&Timestamp=gt.{logQueryTime}&Timestamp=lte.{upperWatermark}&order=Timestamp.asc,SyncGuid.asc&limit={logPageSize}"
                        : $"SyncChangeLogs?station_id=eq.{settings.StationId}&Timestamp=gt.{logQueryTime}&Timestamp=lte.{upperWatermark}&order=Timestamp.asc,SyncGuid.asc&limit={logPageSize}&offset={logOffset}";
                    var logResponse = await _httpClient.SendRequestAsync(HttpMethod.Get, pagedLogEndpoint);
                    if (logOffset == 0 && logResponse.Headers.Date.HasValue)
                    {
                        pullStartTime = logResponse.Headers.Date.Value.UtcDateTime;
                        // HTTP Date headers have 1-second resolution; extend upperWatermark by 1s so sub-second writes in the current second are not skipped
                        upperWatermark = pullStartTime.AddSeconds(1).ToString(SyncTimestampHelper.UtcFormat, CultureInfo.InvariantCulture);
                    }

                    if (!logResponse.IsSuccessStatusCode)
                    {
                        lastFailedLogResponse = logResponse;
                        lastFailedLogError = await logResponse.Content.ReadAsStringAsync();
                        syncLogsBatchSucceeded = false;
                        break;
                    }

                    var logJson = await logResponse.Content.ReadAsStringAsync();
                    var pageLogs = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(logJson, PullJsonSettings);
                    if (pageLogs == null || pageLogs.Count == 0)
                        break;

                    allDeleteLogs.AddRange(pageLogs);
                    if (pageLogs.Count < logPageSize)
                        break;

                    logOffset += pageLogs.Count;
                }

                if (syncLogsBatchSucceeded)
                {
                    if (allDeleteLogs.Count > 0)
                    {
                        FuelProDbContext.BypassTracking = true;
                        try
                        {
                            int deletedOperationalCount = 0;
                            int deletedDebtorCount = 0;
                            foreach (var logDict in allDeleteLogs)
                            {
                                if (logDict.TryGetValue("machine_id", out var machineIdObj) && machineIdObj?.ToString() == settings.MachineId)
                                {
                                    // Skip logs generated by ourselves
                                    continue;
                                }

                                if (!logDict.TryGetValue("Operation", out var opObj) || opObj?.ToString() != "DELETE") continue;
                                if (!logDict.TryGetValue("TableName", out var tableObj) || tableObj == null) continue;
                                if (!logDict.TryGetValue("RecordGuid", out var guidObj) || guidObj == null) continue;

                                var deletedTableName = tableObj.ToString()!;
                                var deletedRecordGuid = guidObj.ToString()!;

                                DateTime deletedAtUtc = _utcNowProvider();
                                if (TryGetDictValue(logDict, "Timestamp", out var tsObj) && tsObj != null)
                                    deletedAtUtc = ParseRemoteUtcOrNull(tsObj) ?? deletedAtUtc;
                                else if (TryGetDictValue(logDict, "CreatedAt", out var caObj) && caObj != null)
                                    deletedAtUtc = ParseRemoteUtcOrNull(caObj) ?? deletedAtUtc;

                                var srcMachine = TryGetDictValue(logDict, "machine_id", out var srcMObj) ? srcMObj?.ToString() : null;

                                // Find station-scoped mapping
                                var candidateMappings = await context.SyncIdMappings
                                    .Where(m => m.TableName == deletedTableName && m.RemoteGuid == deletedRecordGuid)
                                    .ToListAsync();
                                var mapping = candidateMappings.FirstOrDefault(m =>
                                        !string.IsNullOrWhiteSpace(m.StationId) &&
                                        string.Equals(m.StationId.Trim(), localStationTrim, StringComparison.OrdinalIgnoreCase))
                                    ?? candidateMappings.FirstOrDefault(m => string.IsNullOrWhiteSpace(m.StationId));

                                await UpsertLocalSyncTombstoneAsync(
                                    context, localStationTrim, deletedTableName, deletedRecordGuid,
                                    mapping?.LocalId, srcMachine, deletedAtUtc).ConfigureAwait(false);

                                // Find entity type
                                var targetEntityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == deletedTableName);
                                if (targetEntityType == null) continue;

                                if (mapping != null)
                                {
                                    var localId = mapping.LocalId;
                                    if (conflictState.PendingLogsByRecord.TryGetValue((deletedTableName, localId), out var pendingUtc))
                                    {
                                        // Preserve pending local edit ONLY if CashDenominations was re-enabled strictly later;
                                        // otherwise allow remote DELETE tombstone to clear stale state cleanly.
                                        if (IsCashDenominationReenableAllowed(deletedTableName, pendingUtc, deletedAtUtc))
                                        {
                                            conflictState.ConflictCount++;
                                            conflictState.MarkTableRecordDeferred(deletedTableName, localId);
                                            _logger.Warning("Pull DELETE deferred (preserving newer CashDenomination re-enable): Table={Table}, LocalId={Id}, SyncGuid={Guid}", deletedTableName, localId, deletedRecordGuid);
                                            continue;
                                        }
                                    }
                                    var entity = await context.FindAsync(targetEntityType.ClrType, localId);
                                    if (entity != null)
                                    {
                                        context.Remove(entity);
                                        if (OperationalDsmNotificationTables.Contains(deletedTableName))
                                        {
                                            deletedOperationalCount++;
                                        }
                                        if (DebtorNotificationTables.Contains(deletedTableName))
                                        {
                                            deletedDebtorCount++;
                                        }
                                        _logger.Information("Pull DELETE: Deleted local record from {Table} with LocalId={Id} (SyncGuid={Guid})", deletedTableName, localId, deletedRecordGuid);
                                    }
                                    var relatedMappings = SelectStationOwnedMappingsForRemoval(
                                        candidateMappings,
                                        deletedTableName,
                                        localId,
                                        deletedRecordGuid,
                                        localStationTrim,
                                        stationProvenanceLogs);
                                    if (relatedMappings.Count > 0)
                                    {
                                        context.SyncIdMappings.RemoveRange(relatedMappings);
                                    }
                                }
                            }
                            await context.SaveChangesAsync();
                            if (deletedOperationalCount > 0)
                            {
                                operationalDataChanged = true;
                            }
                            if (deletedDebtorCount > 0)
                            {
                                debtorChanged = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Error processing pull deletes from SyncChangeLogs");
                            pullSucceededCompletely = false;
                            syncLogsBatchSucceeded = false;
                        }
                        finally
                        {
                            FuelProDbContext.BypassTracking = false;
                        }
                    }

                    if (syncLogsBatchSucceeded)
                    {
                        settings.TableLastPullTimes["SyncChangeLogs"] = pullStartTime;
                    }
                }
                else
                {
                    _logger.Warning("Supabase GET failed for SyncChangeLogs: {Error}", lastFailedLogError);
                    pullSucceededCompletely = false;
                }
                continue;
            }

            var entityType = context.Model.GetEntityTypes()
                .FirstOrDefault(t => t.GetTableName() == tableDef.TableName);
            if (entityType == null) continue;

            var pkProp = entityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            if (pkProp == null) continue;

            if (IsTableKnownAbsentRemote(settings.SupabaseUrl, tableDef.TableName))
            {
                continue;
            }

            // Determine the query time for this specific table from per-table checkpoint (conservatively initialized from global cursor).
            // Once a table has a saved checkpoint > MinValue, keep advancing incrementally even if it currently has 0 local rows.
            var tableEffectivePull = forcePull
                ? DateTime.MinValue
                : settings.GetEffectiveTablePullTime(tableDef.TableName);
            var utcTableEffective = SyncTimestampHelper.ToUtcDateTime(tableEffectivePull, SyncTimestampSemantics.LocalInstant);
            var queryCursor = (forcePull || utcTableEffective <= DateTime.MinValue.AddMinutes(5))
                ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)
                : utcTableEffective.AddMinutes(-5);
            var tableQueryTime = queryCursor.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture);

            // Fetch records updated since tableQueryTime for this StationId (strictly isolated per station)
            var stationFilter = !string.IsNullOrWhiteSpace(settings.StationId) ? $"station_id=eq.{settings.StationId.Trim()}" : "station_id=is.null";

            const int pageSize = 500;
            string? cursorTimestamp = null;
            string? cursorGuid = null;
            bool isFallbackKeyPagination = false;
            var records = new List<Dictionary<string, object?>>();
            var pageFetchedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool tableFetchSucceeded = true;
            var tableDeferredInputGuids = settings.GetDeferredPullGuids(tableDef.TableName);
            var tableDeferredRetryGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool tableHadMissingFkOrSaveError = false;

            if (isRecoveryPass)
            {
                if (recoveredRecordsByTable == null ||
                    !recoveredRecordsByTable.TryGetValue(tableDef.TableName, out var recRows) ||
                    recRows.Count == 0)
                {
                    continue;
                }
                records = recRows;
            }
            else
            {
            while (true)
            {
                string pagedEndpoint;
                if (!isFallbackKeyPagination)
                {
                    if (cursorTimestamp == null)
                    {
                        pagedEndpoint = $"{tableDef.TableName}?{stationFilter}&updated_at=gt.{tableQueryTime}&updated_at=lte.{upperWatermark}&order=updated_at.asc,SyncGuid.asc&limit={pageSize}";
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(cursorGuid))
                        {
                            _logger.Warning("Aborting keyset pagination for table {Table} because boundary SyncGuid is empty; retaining pull watermark.", tableDef.TableName);
                            tableFetchSucceeded = false;
                            pullSucceededCompletely = false;
                            break;
                        }
                        pagedEndpoint = $"{tableDef.TableName}?{stationFilter}&updated_at=gte.{cursorTimestamp}&updated_at=lte.{upperWatermark}&or=(updated_at.gt.{cursorTimestamp},SyncGuid.gt.{cursorGuid})&order=updated_at.asc,SyncGuid.asc&limit={pageSize}";
                    }
                }
                else
                {
                    // Fallback keyset pagination using SyncGuid alone
                    if (cursorGuid == null)
                    {
                        pagedEndpoint = $"{tableDef.TableName}?{stationFilter}&order=SyncGuid.asc&limit={pageSize}";
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(cursorGuid))
                        {
                            _logger.Warning("Aborting SyncGuid fallback pagination for table {Table} because cursor SyncGuid is empty; retaining pull watermark.", tableDef.TableName);
                            tableFetchSucceeded = false;
                            pullSucceededCompletely = false;
                            break;
                        }
                        pagedEndpoint = $"{tableDef.TableName}?{stationFilter}&SyncGuid=gt.{cursorGuid}&order=SyncGuid.asc&limit={pageSize}";
                    }
                }

                var response = await _httpClient.SendRequestAsync(HttpMethod.Get, pagedEndpoint);

                if (!response.IsSuccessStatusCode)
                {
                    var error = await response.Content.ReadAsStringAsync();
                    if (!isFallbackKeyPagination && error.Contains("42703"))
                    {
                        if (tableDef.TableName != "Settings")
                        {
                            _logger.Information("Table {Table} returned 42703 (missing updated_at); falling back to keyset pagination on SyncGuid.", tableDef.TableName);
                            isFallbackKeyPagination = true;
                            cursorTimestamp = null;
                            cursorGuid = null;
                            records.Clear();
                            pageFetchedGuids.Clear();
                            continue;
                        }
                        else
                        {
                            _logger.Warning("Table {Table} lacks updated_at and a usable unique pagination key (SyncGuid). Ingestion aborted safely to prevent truncation.", tableDef.TableName);
                            tableFetchSucceeded = false;
                            pullSucceededCompletely = false;
                            break;
                        }
                    }

                    if (error.Contains("PGRST205") || error.Contains("Could not find the table"))
                    {
                        if (MarkTableAbsentRemote(settings.SupabaseUrl, tableDef.TableName))
                        {
                            _logger.Information("Table {Table} not present in Supabase schema (PGRST205); skipping further pull checks for this session.", tableDef.TableName);
                        }
                    }
                    else
                    {
                        _logger.Warning("Supabase GET failed for table {Table} with query {Endpoint}: {Error}", tableDef.TableName, pagedEndpoint, error);
                        tableFetchSucceeded = false;
                        pullSucceededCompletely = false;
                    }
                    break;
                }

                var json = await response.Content.ReadAsStringAsync();
                var pageRawRecords = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
                if (pageRawRecords == null || pageRawRecords.Count == 0)
                {
                    break;
                }

                int newUniqueInPage = 0;
                foreach (var r in pageRawRecords)
                {
                    var normalized = new Dictionary<string, object?>(r, StringComparer.OrdinalIgnoreCase);
                    var rawSg = GetDictString(normalized, "SyncGuid");
                    if (string.IsNullOrWhiteSpace(rawSg) || pageFetchedGuids.Add(rawSg))
                    {
                        records.Add(normalized);
                        newUniqueInPage++;
                    }
                }

                if (newUniqueInPage == 0)
                {
                    break;
                }

                var lastRec = pageRawRecords[pageRawRecords.Count - 1];
                string? lastTimestamp = null;
                string? lastGuid = null;

                if (TryGetDictValue(lastRec, "updated_at", out var utObj) && utObj != null)
                {
                    if (SyncTimestampHelper.TryParseRemoteUtcCursor(utObj, out var parsedTs, out _))
                    {
                        lastTimestamp = parsedTs;
                    }
                    else
                    {
                        lastTimestamp = utObj.ToString()?.Trim();
                    }
                }

                if (TryGetDictValue(lastRec, "SyncGuid", out var sgObj) && sgObj != null)
                {
                    lastGuid = sgObj.ToString()?.Trim();
                }

                if (!isFallbackKeyPagination)
                {
                    if (lastTimestamp == cursorTimestamp && lastGuid == cursorGuid)
                    {
                        _logger.Warning("Keyset pagination cursor did not advance for table {Table} (updated_at={Timestamp}, SyncGuid={Guid}). Breaking pagination to avoid infinite loop.", tableDef.TableName, lastTimestamp, lastGuid);
                        break;
                    }

                    if (string.IsNullOrEmpty(lastTimestamp) || string.IsNullOrEmpty(lastGuid))
                    {
                        _logger.Warning("Boundary record in page for table {Table} is missing updated_at or SyncGuid. Keyset pagination cannot safely advance.", tableDef.TableName);
                        if (pageRawRecords.Count >= pageSize)
                        {
                            tableFetchSucceeded = false;
                            pullSucceededCompletely = false;
                        }
                        break;
                    }

                    cursorTimestamp = lastTimestamp;
                    cursorGuid = lastGuid;
                }
                else
                {
                    if (lastGuid == cursorGuid)
                    {
                        _logger.Warning("SyncGuid pagination cursor did not advance for table {Table} (SyncGuid={Guid}). Breaking pagination to avoid infinite loop.", tableDef.TableName, lastGuid);
                        break;
                    }

                    if (string.IsNullOrEmpty(lastGuid))
                    {
                        _logger.Warning("Boundary record in page for table {Table} is missing SyncGuid. Fallback pagination cannot safely advance.", tableDef.TableName);
                        if (pageRawRecords.Count >= pageSize)
                        {
                            tableFetchSucceeded = false;
                            pullSucceededCompletely = false;
                        }
                        break;
                    }

                    cursorGuid = lastGuid;
                }
            }

            if (!tableFetchSucceeded)
            {
                continue; // Skip processing this table and pin its checkpoint since fetch failed or was incomplete
            }

            // Explicitly retry any previously deferred SyncGuids for this table even if their updated_at precedes tableQueryTime
            if (!forcePull && queryCursor > DateTime.MinValue.AddMinutes(5) && tableDeferredInputGuids.Count > 0)
            {
                var fetchedGuidSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in records)
                {
                    var sg = GetDictString(r, "SyncGuid");
                    if (!string.IsNullOrWhiteSpace(sg)) fetchedGuidSet.Add(sg);
                }

                var missingDeferredGuids = tableDeferredInputGuids
                    .Where(g => !string.IsNullOrWhiteSpace(g) && !fetchedGuidSet.Contains(g))
                    .ToList();

                const int retryChunkSize = 40;
                for (int i = 0; i < missingDeferredGuids.Count; i += retryChunkSize)
                {
                    var chunk = missingDeferredGuids.Skip(i).Take(retryChunkSize).Select(Uri.EscapeDataString);
                    var retryEndpoint =
                        $"{tableDef.TableName}?{stationFilter}&SyncGuid=in.({string.Join(",", chunk)})&updated_at=lte.{upperWatermark}&order=updated_at.asc,SyncGuid.asc";
                    var retryResp = await _httpClient.SendRequestAsync(HttpMethod.Get, retryEndpoint);
                    if (!retryResp.IsSuccessStatusCode)
                    {
                        var retryErr = await retryResp.Content.ReadAsStringAsync();
                        _logger.Warning("Supabase deferred-record retry GET failed for {Table}: {Error}", tableDef.TableName, retryErr);
                        tableFetchSucceeded = false;
                        pullSucceededCompletely = false;
                        break;
                    }

                    var retryJson = await retryResp.Content.ReadAsStringAsync();
                    var retryRows = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(retryJson, PullJsonSettings);
                    if (retryRows != null)
                    {
                        foreach (var rr in retryRows)
                        {
                            var normalizedRow = new Dictionary<string, object?>(rr, StringComparer.OrdinalIgnoreCase);
                            var rGuid = GetDictString(normalizedRow, "SyncGuid");
                            if (!string.IsNullOrWhiteSpace(rGuid) && fetchedGuidSet.Add(rGuid))
                            {
                                records.Add(normalizedRow);
                            }
                        }
                    }
                }

                if (!tableFetchSucceeded)
                {
                    continue;
                }
            }

            if (records.Count > 0)
            {
                if (!fetchedGuidsByTableThisCycle.TryGetValue(tableDef.TableName, out var seenGuids))
                {
                    seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    fetchedGuidsByTableThisCycle[tableDef.TableName] = seenGuids;
                }
                foreach (var recRow in records)
                {
                    var rg = GetDictString(recRow, "SyncGuid");
                    if (!string.IsNullOrWhiteSpace(rg)) seenGuids.Add(rg);
                }
            }
            } // end !isRecoveryPass

            if (records.Count == 0)
            {
                // Clean 0-row pull: clear resolved deferred retry GUIDs (if any) and advance only this table's pull cursor
                if (settings.DeferredPullGuidsByTable.Remove(tableDef.TableName) ||
                    !settings.TableLastPullTimes.TryGetValue(tableDef.TableName, out var existingEmptyTs) ||
                    pullStartTime > existingEmptyTs)
                {
                    settings.TableLastPullTimes[tableDef.TableName] = pullStartTime;
                }
                continue;
            }

            if (!guidToLocal.ContainsKey(tableDef.TableName))
                guidToLocal[tableDef.TableName] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var tableMap = guidToLocal[tableDef.TableName];

            int appliedRecordCount = 0;
            int deferredLegacyIntegerSlaveCount = 0;

            FuelProDbContext.BypassTracking = true;
            try
            {
                async Task ProcessPullRecordBatchAsync(IReadOnlyList<Dictionary<string, object?>> batchRecords)
                {
                    if (batchRecords.Count == 0) return;

                    var newEntities = new List<(object Entity, string RemoteGuid)>();
                    foreach (var dict in batchRecords)
                    {
                    // ── Get the SyncGuid from the pulled record ──
                    if (!TryGetDictValue(dict, "SyncGuid", out var syncGuidObj) || syncGuidObj == null) continue;
                    var remoteGuid = syncGuidObj.ToString()!;

                    // Cross-machine anti-resurrection guard: never re-import a locally or remotely tombstoned record,
                    // regardless of which machine_id originally authored or pushed the payload.
                    var localTombstone = await context.SyncTombstones
                        .FirstOrDefaultAsync(t => t.TableName == tableDef.TableName
                            && t.RecordGuid == remoteGuid
                            && (string.IsNullOrEmpty(localStationTrim) || string.IsNullOrEmpty(t.StationId) || t.StationId == localStationTrim));
                    if (localTombstone != null)
                    {
                        var remoteUpdatedUtcForTomb = TryParseRemoteUpdatedAtUtc(dict) ?? DateTime.MinValue;
                        if (IsCashDenominationReenableAllowed(tableDef.TableName, remoteUpdatedUtcForTomb, localTombstone.DeletedAtUtc))
                        {
                            context.SyncTombstones.Remove(localTombstone);
                        }
                        else
                        {
                            continue;
                        }
                    }

                    // Check local tombstone/layout rules for records from this machine that no longer exist locally
                    if (TryGetDictValue(dict, "machine_id", out var machineIdObj) && machineIdObj != null)
                    {
                        if (machineIdObj.ToString() == settings.MachineId)
                        {
                            // Check if the record actually exists locally
                            bool existsLocally = false;
                            if (tableMap.TryGetValue(remoteGuid, out var pushedLocalId))
                            {
                                var localRecord = await context.FindAsync(entityType.ClrType, pushedLocalId);
                                if (localRecord != null)
                                {
                                    existsLocally = true;
                                }
                            }
                            
                            if (!existsLocally)
                            {
                                // Check if this record was intentionally deleted locally on this machine
                                bool isDeletedLocally = await context.SyncChangeLogs
                                    .AnyAsync(l => l.TableName == tableDef.TableName && l.RecordGuid == remoteGuid && l.Operation == "DELETE");

                                if (isDeletedLocally)
                                {
                                    continue; // Never resurrect records deleted on this machine
                                }

                                // For PumpMappings: if we already have local pump mappings configured, do not re-import obsolete cloud mappings from this machine
                                if (tableDef.TableName == "PumpMappings" && await context.PumpMappings.AnyAsync())
                                {
                                    _logger.Information("Pull: Skipping re-import of missing PumpMapping {SyncGuid} from this machine to prevent overwriting active layout.", remoteGuid);
                                    continue;
                                }
                            }
                            // If existsLocally == true, proceed to Step 3 conflict & timestamp evaluation instead of blindly skipping remote updates.
                        }
                    }

                    // ── Step 1: Remap FK values from parent GUIDs to local IDs ──
                    bool fkFailed = false;
                    bool deferLegacyIntWithoutBlocking = false;
                    bool creditorFkResolvedFromGuid = false;
                    foreach (var fk in tableDef.ForeignKeys)
                    {
                        if (string.Equals(tableDef.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(fk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                        {
                            var guidValStr = TryGetDictValue(dict, "ReconciledToPumpGuid", out var rtpGuidObj) && rtpGuidObj != null
                                ? rtpGuidObj.ToString()?.Trim()
                                : null;
                            var intValStr = TryGetDictValue(dict, "ReconciledToPumpId", out var rtpIntObj) && rtpIntObj != null
                                ? rtpIntObj.ToString()?.Trim()
                                : null;

                            if (!string.IsNullOrWhiteSpace(guidValStr))
                            {
                                if (!Guid.TryParse(guidValStr, out _))
                                {
                                    _logger.Warning(
                                        "Pull: Deferring DsmEntries SyncGuid={Guid} because ReconciledToPumpGuid='{Raw}' is not a valid GUID.",
                                        remoteGuid, guidValStr);
                                    deferLegacyIntWithoutBlocking = true;
                                    break;
                                }

                                if (string.Equals(guidValStr, remoteGuid, StringComparison.OrdinalIgnoreCase))
                                {
                                    _logger.Warning(
                                        "Pull: Deferring self-referencing DsmEntries SyncGuid={Guid} (ReconciledToPumpGuid equals own SyncGuid).",
                                        remoteGuid);
                                    deferLegacyIntWithoutBlocking = true;
                                    break;
                                }

                                int? candidatePrimaryId = null;
                                var refMap = guidToLocal.GetValueOrDefault("DsmEntries");
                                if (refMap != null && refMap.TryGetValue(guidValStr, out var localPrimaryId))
                                {
                                    candidatePrimaryId = localPrimaryId;
                                }
                                else
                                {
                                    var existingMapping = await context.SyncIdMappings
                                        .FirstOrDefaultAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == guidValStr);
                                    if (existingMapping != null && !IsLegacyMappingOwnedByDifferentStation(existingMapping, settings.StationId, stationProvenanceLogs))
                                    {
                                        if (!guidToLocal.ContainsKey("DsmEntries"))
                                            guidToLocal["DsmEntries"] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                                        guidToLocal["DsmEntries"][guidValStr] = existingMapping.LocalId;
                                        candidatePrimaryId = existingMapping.LocalId;
                                    }
                                    else
                                    {
                                        var fkCacheKey = ("DSMENTRIES", guidValStr.ToLowerInvariant());
                                        if (!verifiedParentCache.TryGetValue(fkCacheKey, out var resolvedPrimaryId))
                                        {
                                            resolvedPrimaryId = await FetchAndImportMissingParentAsync(
                                                context, guidToLocal, "DsmEntries", guidValStr, settings);
                                            verifiedParentCache[fkCacheKey] = resolvedPrimaryId;
                                        }

                                        if (resolvedPrimaryId.HasValue)
                                        {
                                            candidatePrimaryId = resolvedPrimaryId.Value;
                                        }
                                        else
                                        {
                                            _logger.Warning(
                                                "Pull: FK ReconciledToPumpGuid={Val} in DsmEntries has no mapping and could not be fetched. Deferring record {Guid}.",
                                                guidValStr, remoteGuid);
                                            fkFailed = true;
                                            break;
                                        }
                                    }
                                }

                                int? localShiftId = TryGetDictValue(dict, "ShiftId", out var lsObj) && lsObj != null && int.TryParse(lsObj.ToString(), out var lsInt)
                                    ? lsInt
                                    : null;
                                var dsmNameStr = TryGetDictValue(dict, "DsmName", out var dnObj) ? dnObj?.ToString() : null;
                                if (!candidatePrimaryId.HasValue ||
                                    !await ValidateResolvedPrimaryDsmEntryAsync(context, candidatePrimaryId.Value, localShiftId, dsmNameStr))
                                {
                                    if (_loggedDeferralKeys.Add($"pull-mismatch:{remoteGuid}:{candidatePrimaryId}"))
                                    {
                                        _logger.Warning(
                                            "Pull: Blocked attaching slave DsmEntries SyncGuid={Guid} (ShiftId={SlaveShift}, Dsm='{SlaveDsm}') to mismatched/slave local DsmEntryId={PrimaryId}; deferring without blocking TableLastPullTimes.",
                                            remoteGuid, localShiftId, dsmNameStr, candidatePrimaryId);
                                    }
                                    deferLegacyIntWithoutBlocking = true;
                                    break;
                                }

                                dict["ReconciledToPumpId"] = candidatePrimaryId.Value;
                            }
                            else if (!string.IsNullOrWhiteSpace(intValStr) && !string.Equals(intValStr, "0", StringComparison.Ordinal))
                            {
                                // Integer-only legacy slave row from unpatched build: resolve locally ONLY on a unique match,
                                // otherwise defer without blocking TableLastPullTimes and never set local reference to NULL.
                                int? uniquePrimaryId = null;
                                if (int.TryParse(intValStr, out var legacyRemoteInt) && legacyRemoteInt > 0)
                                {
                                    int? localShiftId = TryGetDictValue(dict, "ShiftId", out var lsObj) && lsObj != null && int.TryParse(lsObj.ToString(), out var lsInt)
                                        ? lsInt
                                        : null;
                                    var dsmNameStr = TryGetDictValue(dict, "DsmName", out var dnObj) ? dnObj?.ToString() : null;
                                    uniquePrimaryId = await ResolveUniqueLocalPrimaryDsmEntryIdAsync(context, localShiftId, dsmNameStr);
                                }

                                if (uniquePrimaryId.HasValue)
                                {
                                    dict["ReconciledToPumpId"] = uniquePrimaryId.Value;
                                    _logger.Information(
                                        "Pull: Resolved legacy integer-only slave DsmEntries SyncGuid={Guid} (legacy ReconciledToPumpId={Raw}) uniquely to local primary DsmEntryId={PrimaryId}.",
                                        remoteGuid, intValStr, uniquePrimaryId.Value);
                                }
                                else
                                {
                                    deferredLegacyIntegerSlaveCount++;
                                    if (_loggedDeferralKeys.Add($"pull-legacy-int:{remoteGuid}"))
                                    {
                                        _logger.Information(
                                            "Pull: Deferring unresolved/ambiguous integer-only legacy slave DsmEntries SyncGuid={Guid} (ReconciledToPumpId='{Raw}') without blocking TableLastPullTimes.",
                                            remoteGuid, intValStr);
                                    }
                                    deferLegacyIntWithoutBlocking = true;
                                    break;
                                }
                            }
                            else
                            {
                                dict["ReconciledToPumpId"] = null;
                            }
                            continue;
                        }

                        if (!TryGetDictValue(dict, fk.FkProperty, out var fkVal) || fkVal == null) continue;

                        var parentGuid = fkVal.ToString()!;
                        var isOilLogShiftReference = tableDef.TableName == "OilDefDailyLogs"
                            && fk.FkProperty == "ShiftId"
                            && fk.ReferencedTable == "Shifts";

                        // Oil-log shift references must be verified against this station remotely,
                        // even when an old local SyncIdMapping exists.
                        if (isOilLogShiftReference)
                        {
                            if (!Guid.TryParse(parentGuid, out _))
                            {
                                _logger.Warning("Pull: OilDefDailyLogs ShiftId is not a remote GUID; skipping record {Guid}.", remoteGuid);
                                fkFailed = true;
                                break;
                            }

                            var shiftCacheKey = (fk.ReferencedTable.ToUpperInvariant(), parentGuid.Trim().ToLowerInvariant());
                            if (!verifiedParentCache.TryGetValue(shiftCacheKey, out var resolvedShiftId))
                            {
                                resolvedShiftId = await FetchAndImportMissingParentAsync(
                                    context, guidToLocal, fk.ReferencedTable, parentGuid, settings);
                                verifiedParentCache[shiftCacheKey] = resolvedShiftId;
                            }
                            if (!resolvedShiftId.HasValue)
                            {
                                _logger.Warning(
                                    "Pull: OilDefDailyLogs ShiftId {ShiftGuid} is missing or not associated with station {StationId}; skipping record {Guid}.",
                                    parentGuid, settings.StationId, remoteGuid);
                                fkFailed = true;
                                break;
                            }

                            dict[fk.FkProperty] = resolvedShiftId.Value;
                            continue;
                        }

                        // Check if it looks like a GUID (not a plain integer — backward compat)
                        if (Guid.TryParse(parentGuid, out _))
                        {
                            if (string.Equals(tableDef.TableName, "OpeningBalances", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(fk.FkProperty, "CreditorId", StringComparison.OrdinalIgnoreCase))
                            {
                                creditorFkResolvedFromGuid = true;
                            }
                            var refMap = guidToLocal.GetValueOrDefault(fk.ReferencedTable);
                            if (refMap != null && refMap.TryGetValue(parentGuid, out var localFkId))
                            {
                                dict[fk.FkProperty] = localFkId;
                            }
                            else
                            {
                                // Step 1a: Check if SyncIdMappings in local DB already has this mapping for this station
                                var existingMapping = await context.SyncIdMappings
                                    .FirstOrDefaultAsync(m => m.TableName == fk.ReferencedTable && m.RemoteGuid == parentGuid);
                                if (existingMapping != null && !IsLegacyMappingOwnedByDifferentStation(existingMapping, settings.StationId, stationProvenanceLogs))
                                {
                                    if (!guidToLocal.ContainsKey(fk.ReferencedTable))
                                        guidToLocal[fk.ReferencedTable] = new Dictionary<string, int>();
                                    guidToLocal[fk.ReferencedTable][parentGuid] = existingMapping.LocalId;
                                    dict[fk.FkProperty] = existingMapping.LocalId;
                                    continue;
                                }

                                // Step 1b: On-demand fetch of missing parent record from Supabase (cached per pull cycle)
                                var fkCacheKey = (fk.ReferencedTable.ToUpperInvariant(), parentGuid.Trim().ToLowerInvariant());
                                if (!verifiedParentCache.TryGetValue(fkCacheKey, out var resolvedParentId))
                                {
                                    resolvedParentId = await FetchAndImportMissingParentAsync(
                                        context, guidToLocal, fk.ReferencedTable, parentGuid, settings);
                                    verifiedParentCache[fkCacheKey] = resolvedParentId;
                                }

                                if (resolvedParentId.HasValue)
                                {
                                    dict[fk.FkProperty] = resolvedParentId.Value;
                                }
                                else
                                {
                                    _logger.Warning(
                                        "Pull: FK {Fk}={Val} in {Table} has no mapping in {Ref} and could not be fetched. Skipping record {Guid}.",
                                        fk.FkProperty, parentGuid, tableDef.TableName, fk.ReferencedTable, remoteGuid);
                                    fkFailed = true;
                                    break;
                                }
                            }
                        }
                        // else: raw non-GUID value
                        else if (string.Equals(tableDef.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(fk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                        {
                            // Never convert another machine's legacy integer primary ID into a local DsmEntryId.
                            _logger.Warning(
                                "Pull: Rejecting legacy non-GUID ReconciledToPumpId='{RawVal}' on DsmEntries SyncGuid={Guid}; preserving existing local relationship and deferring for retry.",
                                parentGuid, remoteGuid);
                            tableDeferredRetryGuids.Add(remoteGuid);
                            fkFailed = true;
                            break;
                        }
                        else if (string.Equals(tableDef.TableName, "NozzleReadings", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(fk.FkProperty, "DsmEntryId", StringComparison.OrdinalIgnoreCase))
                        {
                            // Never attach an incoming NozzleReading to a local DsmEntry via raw cross-machine integer DsmEntryId.
                            if (_loggedDeferralKeys.Add($"pull-nr-int:{remoteGuid}"))
                            {
                                _logger.Warning(
                                    "Pull: Deferring legacy non-GUID DsmEntryId='{RawVal}' on NozzleReadings SyncGuid={Guid} without blocking TableLastPullTimes.",
                                    parentGuid, remoteGuid);
                            }
                            deferLegacyIntWithoutBlocking = true;
                            break;
                        }
                        // else: it's already a local integer (legacy data on other tables), leave as-is
                    }
                    if (deferLegacyIntWithoutBlocking)
                    {
                        tableDeferredRetryGuids.Add(remoteGuid);
                        continue;
                    }
                    if (fkFailed)
                    {
                        tableDeferredRetryGuids.Add(remoteGuid);
                        pullSucceededCompletely = false;
                        tableHadMissingFkOrSaveError = true;
                        continue;
                    }

                    // ── Protect pending/deferred DsmEntries parents (DsmEntryId children & ReconciledToPumpId slaves) BEFORE Step 2 creates or modifies ANY entity (new or existing) ──
                    bool blockedByDeferredParent = false;
                    foreach (var fk in tableDef.ForeignKeys)
                    {
                        if (!string.Equals(fk.ReferencedTable, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!TryGetDictValue(dict, fk.FkProperty, out var resolvedFkObj) || resolvedFkObj == null)
                            continue;

                        if (int.TryParse(resolvedFkObj.ToString(), out var resolvedParentLocalId) && resolvedParentLocalId > 0)
                        {
                            bool isParentDeferred =
                                conflictState.DeferredDsmEntryIds.Contains(resolvedParentLocalId) ||
                                conflictState.PendingLogsByRecord.ContainsKey(("DsmEntries", resolvedParentLocalId));

                            if (isParentDeferred)
                            {
                                conflictState.ConflictCount++;
                                tableDeferredRetryGuids.Add(remoteGuid);
                                if (string.Equals(tableDef.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                                    tableMap.TryGetValue(remoteGuid, out var mappedSelfId))
                                {
                                    conflictState.MarkTableRecordDeferred("DsmEntries", mappedSelfId);
                                }
                                _logger.Warning(
                                    "Pull conflict deferred (parent record preserved): Table={Table}, SyncGuid={Guid}, ParentTable={ParentTable}, ParentId={ParentId}, MappedLocally={Mapped}, ForcePull={ForcePull}",
                                    tableDef.TableName, remoteGuid, fk.ReferencedTable, resolvedParentLocalId, tableMap.ContainsKey(remoteGuid), forcePull);
                                blockedByDeferredParent = true;
                                break;
                            }
                        }
                    }
                    if (blockedByDeferredParent)
                    {
                        continue;
                    }

                    // ── Verify physical pump ownership before accepting incoming NozzleReadings ──
                    if (string.Equals(tableDef.TableName, "NozzleReadings", StringComparison.OrdinalIgnoreCase) &&
                        !await IsIncomingNozzleReadingPumpCompatibleAsync(context, dict, remoteGuid, tableMap).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // ── Step 2: Find or create the local entity ──
                    object? entity;
                    bool isNew = false;

                    if (tableMap.TryGetValue(remoteGuid, out var existingLocalId))
                    {
                        // We have a mapping — find the local record
                        entity = await context.FindAsync(entityType.ClrType, existingLocalId);
                        if (entity != null &&
                            localToGuid.TryGetValue(tableDef.TableName, out var primaryGuidMap) &&
                            primaryGuidMap.TryGetValue(existingLocalId, out var primaryGuid) &&
                            !string.IsNullOrWhiteSpace(primaryGuid) &&
                            !string.Equals(primaryGuid, remoteGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            bool hasPendingForIsolated = conflictState.PendingLogsByRecord.ContainsKey((tableDef.TableName, existingLocalId));
                            if (hasPendingForIsolated)
                            {
                                conflictState.ConflictCount++;
                            }
                            else
                            {
                                conflictState.IsolatedDuplicateCount++;
                            }
                            _logger.Warning(
                                "Pull duplicate identity isolated: Table={Table}, LocalId={Id}, CanonicalSyncGuid={CanonicalGuid}, DuplicateRemoteGuid={DuplicateGuid}. Preserving canonical local record without merging or overwriting.",
                                tableDef.TableName, existingLocalId, primaryGuid, remoteGuid);
                            continue;
                        }
                        if (entity == null)
                        {
                            if (tableDef.TableName == "PumpMappings")
                            {
                                // Do not resurrect locally deleted pump mappings
                                continue;
                            }
                            bool hasLocalDeleteLog = await context.SyncChangeLogs
                                .AnyAsync(l => l.TableName == tableDef.TableName
                                    && (l.RecordId == existingLocalId || l.RecordGuid == remoteGuid)
                                    && l.Operation == "DELETE");
                            if (hasLocalDeleteLog)
                            {
                                _logger.Information(
                                    "Pull: Skipping re-creation of locally deleted {Table} LocalId={Id} (SyncGuid={Guid}).",
                                    tableDef.TableName, existingLocalId, remoteGuid);
                                continue;
                            }
                            // Mapping is stale (record was deleted locally) — re-create
                            entity = Activator.CreateInstance(entityType.ClrType);
                            if (entity == null) continue;
                            context.Add(entity);
                            isNew = true;
                        }
                    }
                    else
                    {
                        // No mapping — check if a matching record exists locally by business/unique key first
                        object? matchedLocalEntity = null;

                        if (tableDef.TableName == "PumpMappings")
                        {
                            var pIdObj = dict.Keys.FirstOrDefault(k => 
                                string.Equals(k, "PumpId", StringComparison.OrdinalIgnoreCase) || 
                                string.Equals(k, "pump_id", StringComparison.OrdinalIgnoreCase)) is string pKey ? dict[pKey] : null;
                            var nNoObj = dict.Keys.FirstOrDefault(k => 
                                string.Equals(k, "NozzleNumber", StringComparison.OrdinalIgnoreCase) || 
                                string.Equals(k, "nozzle_number", StringComparison.OrdinalIgnoreCase)) is string nKey ? dict[nKey] : null;

                            if (pIdObj != null && nNoObj != null)
                            {
                                int pumpId = Convert.ToInt32(pIdObj);
                                int nozzleNumber = Convert.ToInt32(nNoObj);
                                matchedLocalEntity = context.Set<PumpMapping>().Local
                                    .FirstOrDefault(pm => pm.PumpId == pumpId && pm.NozzleNumber == nozzleNumber);
                                
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<PumpMapping>()
                                        .FirstOrDefaultAsync(pm => pm.PumpId == pumpId && pm.NozzleNumber == nozzleNumber);
                                }
                            }
                        }
                        else if (tableDef.TableName == "Settings")
                        {
                            matchedLocalEntity = context.Set<Setting>().Local.FirstOrDefault();
                            if (matchedLocalEntity == null)
                            {
                                matchedLocalEntity = await context.Set<Setting>().FirstOrDefaultAsync();
                            }
                        }
                        else if (tableDef.TableName == "Shifts")
                        {
                            if (dict.TryGetValue("ShiftDate", out var sDateObj) && sDateObj != null &&
                                dict.TryGetValue("ShiftType", out var sTypeObj) && sTypeObj != null)
                            {
                                DateTime sDate = SyncTimestampHelper.ParseBusinessDate(sDateObj);
                                string sType = sTypeObj.ToString()!;
                                var altType = sType == "A" ? "I" : (sType == "B" ? "II" : (sType == "C" ? "III" : (sType == "I" ? "A" : (sType == "II" ? "B" : (sType == "III" ? "C" : sType)))));

                                matchedLocalEntity = context.Set<Shift>().Local
                                    .FirstOrDefault(s => s.ShiftDate == sDate && (s.ShiftType == sType || s.ShiftType == altType));

                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<Shift>()
                                        .FirstOrDefaultAsync(s => s.ShiftDate == sDate && (s.ShiftType == sType || s.ShiftType == altType));
                                }
                            }
                        }
                        else if (tableDef.TableName == "DsmEntries")
                        {
                            if (dict.TryGetValue("ShiftId", out var sIdObj) && sIdObj != null &&
                                dict.TryGetValue("PumpId", out var pIdObj) && pIdObj != null &&
                                dict.TryGetValue("DsmName", out var dNameObj) && dNameObj != null)
                            {
                                int localShiftId = Convert.ToInt32(sIdObj);
                                int pumpId = Convert.ToInt32(pIdObj);
                                string dsmName = dNameObj.ToString()!.Trim();
                                bool isIncomingSlave = IsDsmSlavePayload(dict);

                                matchedLocalEntity = context.Set<DsmEntry>().Local
                                    .FirstOrDefault(e => e.DsmEntryId > 0
                                        && e.ShiftId == localShiftId
                                        && e.PumpId == pumpId
                                        && e.ReconciledToPumpId.HasValue == isIncomingSlave
                                        && string.Equals((e.DsmName ?? string.Empty).Trim(), dsmName, StringComparison.OrdinalIgnoreCase));

                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<DsmEntry>()
                                        .FirstOrDefaultAsync(e => e.ShiftId == localShiftId
                                            && e.PumpId == pumpId
                                            && (isIncomingSlave ? e.ReconciledToPumpId != null : e.ReconciledToPumpId == null)
                                            && (e.DsmName != null && e.DsmName.Trim().ToLower() == dsmName.ToLower()));
                                }
                            }
                        }
                        else if (tableDef.TableName == "PaymentCollections")
                        {
                            if (dict.TryGetValue("DsmEntryId", out var dsmIdObj) && dsmIdObj != null)
                            {
                                int localDsmEntryId = Convert.ToInt32(dsmIdObj);
                                matchedLocalEntity = context.Set<PaymentCollection>().Local
                                    .FirstOrDefault(p => p.DsmEntryId == localDsmEntryId);

                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<PaymentCollection>()
                                        .FirstOrDefaultAsync(p => p.DsmEntryId == localDsmEntryId);
                                }
                            }
                        }
                        else if (tableDef.TableName == "NozzleReadings")
                        {
                            if (dict.TryGetValue("DsmEntryId", out var dsmIdObj) && dsmIdObj != null &&
                                dict.TryGetValue("NozzleNumber", out var nNoObj) && nNoObj != null)
                            {
                                int localDsmEntryId = Convert.ToInt32(dsmIdObj);
                                int nozzleNumber = Convert.ToInt32(nNoObj);
                                matchedLocalEntity = context.Set<NozzleReading>().Local
                                    .FirstOrDefault(nr => nr.DsmEntryId == localDsmEntryId && nr.NozzleNumber == nozzleNumber);
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<NozzleReading>()
                                        .FirstOrDefaultAsync(nr => nr.DsmEntryId == localDsmEntryId && nr.NozzleNumber == nozzleNumber);
                                }
                            }
                        }
                        else if (tableDef.TableName == "TestingEntries")
                        {
                            if (dict.TryGetValue("DsmEntryId", out var dsmIdObj) && dsmIdObj != null &&
                                dict.TryGetValue("FuelType", out var ftObj) && ftObj != null)
                            {
                                int localDsmEntryId = Convert.ToInt32(dsmIdObj);
                                string fuelType = ftObj.ToString()!.Trim();
                                matchedLocalEntity = context.Set<TestingEntry>().Local
                                    .FirstOrDefault(t => t.DsmEntryId == localDsmEntryId && string.Equals(t.FuelType, fuelType, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<TestingEntry>()
                                        .FirstOrDefaultAsync(t => t.DsmEntryId == localDsmEntryId && (t.FuelType != null && t.FuelType.ToLower() == fuelType.ToLower()));
                                }
                            }
                        }
                        else if (tableDef.TableName == "DebitEntries")
                        {
                            if (dict.TryGetValue("DsmEntryId", out var dsmIdObj) && dsmIdObj != null &&
                                dict.TryGetValue("DebtorName", out var dNameObj) && dNameObj != null)
                            {
                                int localDsmEntryId = Convert.ToInt32(dsmIdObj);
                                string debtorName = dNameObj.ToString()!.Trim();
                                double amt = dict.TryGetValue("Amount", out var amtObj) && amtObj != null ? Convert.ToDouble(amtObj) : 0;
                                string incomingSlip = dict.TryGetValue("SlipNumber", out var slipNumObj) && slipNumObj != null && !string.IsNullOrWhiteSpace(slipNumObj.ToString())
                                    ? slipNumObj.ToString()!.Trim()
                                    : (dict.TryGetValue("ChequeNo", out var slipObj) && slipObj != null ? slipObj.ToString()!.Trim() : "");
                                string incomingVeh = dict.TryGetValue("VehicleNumber", out var vehObj) && vehObj != null ? vehObj.ToString()!.Trim() : "";

                                var candidates = context.Set<DebitEntry>().Local
                                    .Where(d => d.DebitId > 0
                                        && d.DsmEntryId == localDsmEntryId
                                        && string.Equals((d.DebtorName ?? "").Trim(), debtorName, StringComparison.OrdinalIgnoreCase)
                                        && Math.Abs(d.Amount - amt) < 0.01)
                                    .ToList();
                                var dbCandidates = await context.Set<DebitEntry>()
                                    .Where(d => d.DsmEntryId == localDsmEntryId
                                        && (d.DebtorName != null && d.DebtorName.Trim().ToLower() == debtorName.ToLower())
                                        && Math.Abs(d.Amount - amt) < 0.01)
                                    .ToListAsync();
                                foreach (var dbCand in dbCandidates)
                                {
                                    if (!candidates.Any(c => c.DebitId == dbCand.DebitId))
                                        candidates.Add(dbCand);
                                }

                                if (candidates.Count > 0)
                                {
                                    var mappedIds = localToGuid.TryGetValue("DebitEntries", out var debitGuidMap)
                                        ? debitGuidMap.Where(kv => !string.Equals(kv.Value, remoteGuid, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToHashSet()
                                        : new HashSet<int>();
                                    var unmapped = candidates.Where(d => !mappedIds.Contains(d.DebitId)).ToList();
                                    matchedLocalEntity = unmapped.FirstOrDefault(d =>
                                            string.Equals((!string.IsNullOrWhiteSpace(d.SlipNumber) ? d.SlipNumber : d.ChequeNo ?? "").Trim(), incomingSlip, StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals((d.VehicleNumber ?? "").Trim(), incomingVeh, StringComparison.OrdinalIgnoreCase))
                                        ?? unmapped.FirstOrDefault();

                                    if (matchedLocalEntity == null && !string.IsNullOrEmpty(incomingSlip))
                                    {
                                        // Exact non-empty slip + vehicle match already exists under a canonical SyncGuid: isolate instead of inserting a duplicate
                                        matchedLocalEntity = candidates.FirstOrDefault(d =>
                                            mappedIds.Contains(d.DebitId) &&
                                            string.Equals((!string.IsNullOrWhiteSpace(d.SlipNumber) ? d.SlipNumber : d.ChequeNo ?? "").Trim(), incomingSlip, StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals((d.VehicleNumber ?? "").Trim(), incomingVeh, StringComparison.OrdinalIgnoreCase));
                                    }
                                }
                            }
                        }
                        else if (tableDef.TableName == "Expenses")
                        {
                            dict.TryGetValue("DsmEntryId", out var dsmIdObj);
                            dict.TryGetValue("ShiftId", out var sIdObj);
                            dict.TryGetValue("Description", out var descObj);
                            dict.TryGetValue("Amount", out var amtObj);
                            int? localDsmId = dsmIdObj != null ? Convert.ToInt32(dsmIdObj) : null;
                            int? localShiftId = sIdObj != null ? Convert.ToInt32(sIdObj) : null;
                            string desc = descObj?.ToString()?.Trim() ?? "";
                            double amt = amtObj != null ? Convert.ToDouble(amtObj) : 0;

                            if ((localDsmId.HasValue || localShiftId.HasValue) && !string.IsNullOrEmpty(desc))
                            {
                                var candidates = context.Set<Expense>().Local
                                    .Where(e => e.ExpenseId > 0
                                                && (localDsmId.HasValue ? e.DsmEntryId == localDsmId : e.ShiftId == localShiftId)
                                                && string.Equals((e.Description ?? "").Trim(), desc, StringComparison.OrdinalIgnoreCase)
                                                && Math.Abs(e.Amount - amt) < 0.01)
                                    .ToList();
                                var dbCandidates = await context.Set<Expense>()
                                    .Where(e => (localDsmId.HasValue ? e.DsmEntryId == localDsmId : e.ShiftId == localShiftId)
                                                && (e.Description != null && e.Description.Trim().ToLower() == desc.ToLower())
                                                && Math.Abs(e.Amount - amt) < 0.01)
                                    .ToListAsync();
                                foreach (var dbCand in dbCandidates)
                                {
                                    if (!candidates.Any(c => c.ExpenseId == dbCand.ExpenseId))
                                        candidates.Add(dbCand);
                                }

                                if (candidates.Count > 0)
                                {
                                    var mappedIds = localToGuid.TryGetValue("Expenses", out var expGuidMap)
                                        ? expGuidMap.Where(kv => !string.Equals(kv.Value, remoteGuid, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToHashSet()
                                        : new HashSet<int>();
                                    matchedLocalEntity = candidates.FirstOrDefault(e => !mappedIds.Contains(e.ExpenseId));
                                }
                            }
                        }
                        else if (tableDef.TableName == "KhandharePetroleumEntries")
                        {
                            dict.TryGetValue("DsmEntryId", out var dsmIdObj);
                            dict.TryGetValue("SlipNumber", out var slipObj);
                            dict.TryGetValue("Name", out var nameObj);
                            dict.TryGetValue("Amount", out var amtObj);
                            int? localDsmId = dsmIdObj != null ? Convert.ToInt32(dsmIdObj) : null;
                            string slip = slipObj?.ToString()?.Trim() ?? "";
                            string name = nameObj?.ToString()?.Trim() ?? "";
                            double amt = amtObj != null ? Convert.ToDouble(amtObj) : 0;

                            if (localDsmId.HasValue)
                            {
                                matchedLocalEntity = context.Set<KhandharePetroleumEntry>().Local
                                    .FirstOrDefault(k => k.Id > 0 && k.DsmEntryId == localDsmId && 
                                                         (!string.IsNullOrEmpty(slip) ? string.Equals(k.SlipNumber, slip, StringComparison.OrdinalIgnoreCase) : (string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase) && Math.Abs(k.Amount - amt) < 0.01)));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<KhandharePetroleumEntry>()
                                        .FirstOrDefaultAsync(k => k.DsmEntryId == localDsmId && 
                                                                  (!string.IsNullOrEmpty(slip) ? (k.SlipNumber != null && k.SlipNumber.ToLower() == slip.ToLower()) : ((k.Name != null && k.Name.ToLower() == name.ToLower()) && Math.Abs(k.Amount - amt) < 0.01)));
                                }
                            }
                        }

                        else if (tableDef.TableName == "CashDenominations")
                        {
                            // CashDenominations has a UNIQUE index on (DsmEntryId, CashType).
                            // Without this check, pulling the same record twice (or when the
                            // SyncIdMapping is stale) would INSERT a duplicate and crash with
                            // "UNIQUE constraint failed: CashDenominations.DsmEntryId, CashDenominations.CashType".
                            if (dict.TryGetValue("DsmEntryId", out var dsmIdObj) && dsmIdObj != null &&
                                dict.TryGetValue("CashType", out var cashTypeObj) && cashTypeObj != null)
                            {
                                int localDsmEntryId = Convert.ToInt32(dsmIdObj);
                                string cashType = cashTypeObj.ToString()!;

                                matchedLocalEntity = context.Set<CashDenomination>().Local
                                    .FirstOrDefault(cd => cd.DsmEntryId == localDsmEntryId && cd.CashType == cashType);

                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<CashDenomination>()
                                        .FirstOrDefaultAsync(cd => cd.DsmEntryId == localDsmEntryId && cd.CashType == cashType);
                                }
                            }
                        }
                        else if (tableDef.TableName == "PumpMappings")
                        {
                            int pId = 0;
                            if (dict.TryGetValue("PumpId", out var pObj) && pObj != null) pId = Convert.ToInt32(pObj);
                            else if (dict.TryGetValue("pump_id", out var pObj2) && pObj2 != null) pId = Convert.ToInt32(pObj2);

                            int nNo = 0;
                            if (dict.TryGetValue("NozzleNumber", out var nObj) && nObj != null) nNo = Convert.ToInt32(nObj);
                            else if (dict.TryGetValue("nozzle_number", out var nObj2) && nObj2 != null) nNo = Convert.ToInt32(nObj2);

                            if (pId > 0 && nNo > 0)
                            {
                                matchedLocalEntity = context.Set<PumpMapping>().Local
                                    .FirstOrDefault(pm => pm.PumpId == pId && pm.NozzleNumber == nNo);
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<PumpMapping>()
                                        .FirstOrDefaultAsync(pm => pm.PumpId == pId && pm.NozzleNumber == nNo);
                                }
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = context.Set<PumpMapping>().Local
                                        .FirstOrDefault(pm => pm.NozzleNumber == nNo);
                                    if (matchedLocalEntity == null)
                                    {
                                        matchedLocalEntity = await context.Set<PumpMapping>()
                                            .FirstOrDefaultAsync(pm => pm.NozzleNumber == nNo);
                                    }
                                }
                            }
                        }
                        else if (tableDef.TableName == "ProductMasters")
                        {
                            if (dict.TryGetValue("ProductName", out var pNameObj) && pNameObj != null)
                            {
                                string pName = pNameObj.ToString()!.Trim();
                                matchedLocalEntity = context.Set<ProductMaster>().Local
                                    .FirstOrDefault(p => string.Equals(p.ProductName, pName, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<ProductMaster>()
                                        .FirstOrDefaultAsync(p => p.ProductName.ToLower() == pName.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "TankDefinitions")
                        {
                            if (dict.TryGetValue("TankName", out var tNameObj) && tNameObj != null)
                            {
                                string tName = tNameObj.ToString()!.Trim();
                                matchedLocalEntity = context.Set<TankDefinition>().Local
                                    .FirstOrDefault(t => string.Equals(t.TankName, tName, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<TankDefinition>()
                                        .FirstOrDefaultAsync(t => t.TankName.ToLower() == tName.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "AppFeatureSettings")
                        {
                            if (dict.TryGetValue("FeatureKey", out var fKeyObj) && fKeyObj != null &&
                                dict.TryGetValue("TargetRole", out var tRoleObj) && tRoleObj != null)
                            {
                                string fKey = fKeyObj.ToString()!.Trim();
                                string tRole = tRoleObj.ToString()!.Trim();
                                matchedLocalEntity = context.Set<AppFeatureSetting>().Local
                                    .FirstOrDefault(f => string.Equals(f.FeatureKey, fKey, StringComparison.OrdinalIgnoreCase) && string.Equals(f.TargetRole, tRole, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<AppFeatureSetting>()
                                        .FirstOrDefaultAsync(f => f.FeatureKey.ToLower() == fKey.ToLower() && f.TargetRole.ToLower() == tRole.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "CollectionTypes")
                        {
                            if (dict.TryGetValue("Code", out var codeObj) && codeObj != null)
                            {
                                string code = codeObj.ToString()!.Trim();
                                matchedLocalEntity = context.Set<CollectionTypeMaster>().Local
                                    .FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<CollectionTypeMaster>()
                                        .FirstOrDefaultAsync(c => c.Code.ToLower() == code.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "OilDefPurchases")
                        {
                            dict.TryGetValue("ProductId", out var prodIdObj);
                            dict.TryGetValue("PurchaseDate", out var pDateObj);
                            dict.TryGetValue("InvoiceNumber", out var invoiceObj);
                            dict.TryGetValue("Quantity", out var qtyObj);
                            dict.TryGetValue("UnitPrice", out var upObj);
                            int? productId = prodIdObj != null ? Convert.ToInt32(prodIdObj) : null;
                            DateTime? purchaseDate = pDateObj != null ? SyncTimestampHelper.ParseBusinessDate(pDateObj) : null;
                            string invoice = invoiceObj?.ToString()?.Trim() ?? "";
                            double qty = qtyObj != null ? Convert.ToDouble(qtyObj) : 0;
                            double unitPrice = upObj != null ? Convert.ToDouble(upObj) : 0;

                            if (productId.HasValue && purchaseDate.HasValue)
                            {
                                var pDate = purchaseDate.Value.Date;
                                matchedLocalEntity = context.Set<OilDefPurchase>().Local
                                    .FirstOrDefault(p => p.ProductId == productId && p.PurchaseDate.Date == pDate
                                        && string.Equals(p.InvoiceNumber, invoice, StringComparison.OrdinalIgnoreCase)
                                        && Math.Abs(p.Quantity - qty) < 0.01 && Math.Abs(p.UnitPrice - unitPrice) < 0.01);
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<OilDefPurchase>()
                                        .FirstOrDefaultAsync(p => p.ProductId == productId && p.PurchaseDate.Date == pDate
                                            && (p.InvoiceNumber != null && p.InvoiceNumber.ToLower() == invoice.ToLower())
                                            && Math.Abs(p.Quantity - qty) < 0.01 && Math.Abs(p.UnitPrice - unitPrice) < 0.01);
                                }
                            }
                        }
                        else if (tableDef.TableName == "CreditorRepayments")
                        {
                            dict.TryGetValue("CreditorName", out var cNameObj);
                            dict.TryGetValue("RepaymentDate", out var rDateObj);
                            dict.TryGetValue("Amount", out var amtObj);
                            dict.TryGetValue("PaymentMode", out var pmObj);
                            string cName = cNameObj?.ToString()?.Trim() ?? "";
                            DateTime? rDate = rDateObj != null ? SyncTimestampHelper.ParseBusinessDate(rDateObj) : null;
                            double amt = amtObj != null ? Convert.ToDouble(amtObj) : 0;
                            string payMode = pmObj?.ToString()?.Trim() ?? "";

                            if (!string.IsNullOrEmpty(cName) && rDate.HasValue)
                            {
                                var rd = rDate.Value.Date;
                                matchedLocalEntity = context.Set<CreditorRepayment>().Local
                                    .FirstOrDefault(r => r.CreditorName.Equals(cName, StringComparison.OrdinalIgnoreCase)
                                        && r.RepaymentDate.Date == rd && Math.Abs(r.Amount - amt) < 0.01
                                        && string.Equals(r.PaymentMode, payMode, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<CreditorRepayment>()
                                        .FirstOrDefaultAsync(r => r.CreditorName.ToLower() == cName.ToLower()
                                            && r.RepaymentDate.Date == rd && Math.Abs(r.Amount - amt) < 0.01
                                            && r.PaymentMode.ToLower() == payMode.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "DsmPersonalDebtorRepayments")
                        {
                            dict.TryGetValue("DsmPersonalDebtorId", out var debtorIdObj);
                            dict.TryGetValue("Date", out var dateObj);
                            dict.TryGetValue("Amount", out var amtObj);
                            dict.TryGetValue("PaymentMethod", out var pmObj);
                            int? debtorId = debtorIdObj != null ? Convert.ToInt32(debtorIdObj) : null;
                            DateTime? date = dateObj != null ? SyncTimestampHelper.ParseBusinessDate(dateObj) : null;
                            double amt = amtObj != null ? Convert.ToDouble(amtObj) : 0;
                            string payMethod = pmObj?.ToString()?.Trim() ?? "";

                            if (debtorId.HasValue && date.HasValue)
                            {
                                var d = date.Value.Date;
                                matchedLocalEntity = context.Set<DsmPersonalDebtorRepayment>().Local
                                    .FirstOrDefault(r => r.DsmPersonalDebtorId == debtorId && r.Date.Date == d
                                        && Math.Abs(r.Amount - amt) < 0.01
                                        && string.Equals(r.PaymentMethod, payMethod, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<DsmPersonalDebtorRepayment>()
                                        .FirstOrDefaultAsync(r => r.DsmPersonalDebtorId == debtorId && r.Date.Date == d
                                            && Math.Abs(r.Amount - amt) < 0.01
                                            && r.PaymentMethod.ToLower() == payMethod.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "Creditors")
                        {
                            if (dict.TryGetValue("Name", out var nameObj) && nameObj != null)
                            {
                                string cName = nameObj.ToString()!.Trim();
                                matchedLocalEntity = context.Set<Creditor>().Local
                                    .FirstOrDefault(c => string.Equals((c.Name ?? string.Empty).Trim(), cName, StringComparison.OrdinalIgnoreCase));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<Creditor>()
                                        .FirstOrDefaultAsync(c => c.Name.Trim().ToLower() == cName.ToLower());
                                }
                            }
                        }
                        else if (tableDef.TableName == "DsmApprovalAudits")
                        {
                            if (dict.TryGetValue("SubmissionId", out var subIdObj) && subIdObj != null
                                && Guid.TryParse(subIdObj.ToString(), out var parsedSubId) && parsedSubId != Guid.Empty)
                            {
                                matchedLocalEntity = context.Set<DsmApprovalAudit>().Local
                                    .FirstOrDefault(a => a.SubmissionId == parsedSubId);
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<DsmApprovalAudit>()
                                        .OrderByDescending(a => a.ApprovedAt)
                                        .FirstOrDefaultAsync(a => a.SubmissionId == parsedSubId);
                                }
                            }
                        }
                        else if (tableDef.TableName == "OilDefDailyLogs")
                        {
                            dict.TryGetValue("ProductId", out var prodIdObj);
                            dict.TryGetValue("ShiftId", out var shiftIdObj);
                            dict.TryGetValue("LogDate", out var logDateObj);
                            dict.TryGetValue("AdjustmentQuantity", out var adjQtyObj);
                            dict.TryGetValue("AdjustmentType", out var adjTypeObj);
                            dict.TryGetValue("SoldQuantity", out var soldQtyObj);
                            dict.TryGetValue("AddedQuantity", out var addedQtyObj);
                            dict.TryGetValue("Remarks", out var remObj);
                            int? productId = prodIdObj != null ? Convert.ToInt32(prodIdObj) : null;
                            int? shiftId = shiftIdObj != null ? Convert.ToInt32(shiftIdObj) : null;
                            DateTime? logDate = logDateObj != null ? SyncTimestampHelper.ParseBusinessDate(logDateObj) : null;
                            double adjQty = adjQtyObj != null ? Convert.ToDouble(adjQtyObj) : 0;
                            string adjType = adjTypeObj?.ToString()?.Trim() ?? "";
                            double soldQty = soldQtyObj != null ? Convert.ToDouble(soldQtyObj) : 0;
                            double addedQty = addedQtyObj != null ? Convert.ToDouble(addedQtyObj) : 0;
                            string remarks = remObj?.ToString()?.Trim() ?? "";

                            if (productId.HasValue && logDate.HasValue)
                            {
                                var ld = logDate.Value;
                                if (Math.Abs(adjQty) > 0.001)
                                {
                                    // Stock adjustment: match by ProductId, date, AdjustmentQuantity, and AdjustmentType
                                    matchedLocalEntity = OilDefLogSyncMatcher.ForShift(context.Set<OilDefDailyLog>().Local.AsQueryable(), shiftId)
                                        .FirstOrDefault(l => l.ProductId == productId.Value && l.LogDate.Date == ld.Date
                                            && Math.Abs(l.AdjustmentQuantity - adjQty) < 0.01
                                            && string.Equals(l.AdjustmentType ?? "", adjType, StringComparison.OrdinalIgnoreCase)
                                            && (Math.Abs((l.LogDate - ld).TotalMinutes) < 2 || string.Equals(l.Remarks ?? "", remarks, StringComparison.OrdinalIgnoreCase)));

                                    if (matchedLocalEntity == null)
                                    {
                                        matchedLocalEntity = await OilDefLogSyncMatcher.ForShift(context.Set<OilDefDailyLog>(), shiftId)
                                            .FirstOrDefaultAsync(l => l.ProductId == productId.Value && l.LogDate.Date == ld.Date
                                                && Math.Abs(l.AdjustmentQuantity - adjQty) < 0.01
                                                && ((l.AdjustmentType == null && adjType == "") || (l.AdjustmentType != null && l.AdjustmentType.ToLower() == adjType.ToLower())));
                                    }
                                }
                                else if (soldQty > 0.001)
                                {
                                    // Sales log: match by ProductId, date, SoldQuantity
                                    matchedLocalEntity = OilDefLogSyncMatcher.ForShift(context.Set<OilDefDailyLog>().Local.AsQueryable(), shiftId)
                                        .FirstOrDefault(l => l.ProductId == productId.Value && l.LogDate.Date == ld.Date
                                            && Math.Abs(l.SoldQuantity - soldQty) < 0.01 && Math.Abs(l.AdjustmentQuantity) < 0.001);

                                    if (matchedLocalEntity == null)
                                    {
                                        matchedLocalEntity = await OilDefLogSyncMatcher.ForShift(context.Set<OilDefDailyLog>(), shiftId)
                                            .FirstOrDefaultAsync(l => l.ProductId == productId.Value && l.LogDate.Date == ld.Date
                                                && Math.Abs(l.SoldQuantity - soldQty) < 0.01 && Math.Abs(l.AdjustmentQuantity) < 0.001);
                                    }
                                }
                                else if (addedQty > 0.001)
                                {
                                    // Purchase log: match by ProductId, date, AddedQuantity
                                    matchedLocalEntity = OilDefLogSyncMatcher.ForShift(context.Set<OilDefDailyLog>().Local.AsQueryable(), shiftId)
                                        .FirstOrDefault(l => l.ProductId == productId.Value && l.LogDate.Date == ld.Date
                                            && Math.Abs(l.AddedQuantity - addedQty) < 0.01 && Math.Abs(l.AdjustmentQuantity) < 0.001);

                                    if (matchedLocalEntity == null)
                                    {
                                        matchedLocalEntity = await OilDefLogSyncMatcher.ForShift(context.Set<OilDefDailyLog>(), shiftId)
                                            .FirstOrDefaultAsync(l => l.ProductId == productId.Value && l.LogDate.Date == ld.Date
                                                && Math.Abs(l.AddedQuantity - addedQty) < 0.01 && Math.Abs(l.AdjustmentQuantity) < 0.001);
                                    }
                                }
                            }
                        }
                        else if (tableDef.TableName == "OilDefInventories")
                        {
                            dict.TryGetValue("ProductId", out var prodIdObj);
                            dict.TryGetValue("Year", out var yearObj);
                            dict.TryGetValue("Month", out var monthObj);
                            int? productId = prodIdObj != null ? Convert.ToInt32(prodIdObj) : null;
                            int? year = yearObj != null ? Convert.ToInt32(yearObj) : null;
                            int? month = monthObj != null ? Convert.ToInt32(monthObj) : null;

                            if (productId.HasValue && year.HasValue && month.HasValue)
                            {
                                matchedLocalEntity = context.Set<OilDefInventory>().Local
                                    .FirstOrDefault(i => i.ProductId == productId.Value && i.Year == year.Value && i.Month == month.Value);
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<OilDefInventory>()
                                        .FirstOrDefaultAsync(i => i.ProductId == productId.Value && i.Year == year.Value && i.Month == month.Value);
                                }
                            }
                        }
                        else if (tableDef.TableName == "OpeningBalances")
                        {
                            var entityTypeVal = dict.GetValueOrDefault("EntityType")?.ToString()?.Trim();
                            var entityIdentVal = dict.GetValueOrDefault("EntityIdentifier")?.ToString()?.Trim();
                            int? resolvedCreditorId = null;
                            if (creditorFkResolvedFromGuid &&
                                TryGetDictValue(dict, "CreditorId", out var resolvedCredObj) &&
                                resolvedCredObj != null &&
                                int.TryParse(resolvedCredObj.ToString(), out var cidVal) &&
                                cidVal > 0)
                            {
                                resolvedCreditorId = cidVal;
                            }

                            bool isDebtorOb = string.Equals(entityTypeVal, "Debtor", StringComparison.OrdinalIgnoreCase);
                            if (isDebtorOb && resolvedCreditorId.HasValue && int.TryParse(entityIdentVal, out _))
                            {
                                // Re-translate machine-local integer EntityIdentifier to this PC's resolved CreditorId
                                entityIdentVal = resolvedCreditorId.Value.ToString();
                                dict["EntityIdentifier"] = entityIdentVal;
                            }

                            // First match by SyncGuid if existing locally
                            matchedLocalEntity = context.Set<OpeningBalance>().Local
                                .FirstOrDefault(o => o.SyncGuid == remoteGuid);
                            if (matchedLocalEntity == null)
                            {
                                matchedLocalEntity = await context.Set<OpeningBalance>()
                                    .FirstOrDefaultAsync(o => o.SyncGuid == remoteGuid);
                            }

                            // Match active Debtor opening balance by translated CreditorId first (never by un-translated remote integer ID)
                            if (matchedLocalEntity == null && isDebtorOb && resolvedCreditorId.HasValue)
                            {
                                string localCidStr = resolvedCreditorId.Value.ToString();
                                matchedLocalEntity = context.Set<OpeningBalance>().Local
                                    .FirstOrDefault(o => o.IsActive
                                        && string.Equals(o.EntityType, entityTypeVal, StringComparison.OrdinalIgnoreCase)
                                        && (o.CreditorId == resolvedCreditorId.Value || (!o.CreditorId.HasValue && o.EntityIdentifier == localCidStr)));
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<OpeningBalance>()
                                        .FirstOrDefaultAsync(o => o.IsActive
                                            && o.EntityType == entityTypeVal
                                            && (o.CreditorId == resolvedCreditorId.Value || (o.CreditorId == null && o.EntityIdentifier == localCidStr)));
                                }
                            }

                            // Fallback to natural key (EntityType + EntityIdentifier) ONLY when EntityIdentifier is non-numeric (or not a Debtor machine-local ID)
                            bool isRawForeignNumericDebtorId = isDebtorOb && !resolvedCreditorId.HasValue && int.TryParse(entityIdentVal, out _);
                            if (matchedLocalEntity == null && !isRawForeignNumericDebtorId && !string.IsNullOrEmpty(entityTypeVal) && !string.IsNullOrEmpty(entityIdentVal))
                            {
                                matchedLocalEntity = context.Set<OpeningBalance>().Local
                                    .FirstOrDefault(o => o.EntityType == entityTypeVal
                                        && string.Equals((o.EntityIdentifier ?? string.Empty).Trim(), entityIdentVal, StringComparison.OrdinalIgnoreCase)
                                        && o.IsActive);
                                if (matchedLocalEntity == null)
                                {
                                    matchedLocalEntity = await context.Set<OpeningBalance>()
                                        .FirstOrDefaultAsync(o => o.EntityType == entityTypeVal
                                            && o.EntityIdentifier.ToLower() == entityIdentVal.ToLower()
                                            && o.IsActive);
                                }
                            }
                        }
                        else if (tableDef.TableName == "DsmUsers")
                        {
                            var remoteEmpCode = TryGetDictValue(dict, "EmployeeCode", out var ec) && ec != null ? ec.ToString()!.Trim() : null;
                            var remoteMobile = TryGetDictValue(dict, "MobileNumber", out var mn) && mn != null ? mn.ToString()!.Trim() : null;
                            var remoteAuthUser = TryGetDictValue(dict, "AuthUserId", out var au) && au != null ? au.ToString()!.Trim() : null;
                            var remoteFullName = TryGetDictValue(dict, "FullName", out var fn) && fn != null ? fn.ToString()!.Trim() : null;
                            string? remoteStation = null;
                            if (TryGetDictValue(dict, "station_id", out var st1) && st1 != null) remoteStation = st1.ToString()?.Trim();
                            else if (TryGetDictValue(dict, "StationId", out var st2) && st2 != null) remoteStation = st2.ToString()?.Trim();

                            matchedLocalEntity = await MatchLocalDsmUserAsync(
                                context, remoteEmpCode, remoteMobile, remoteAuthUser, remoteFullName, remoteStation, settings.StationId);
                        }
                        else if (tableDef.TableName == "DsmPumpAssignments")
                        {
                            int pId = 0;
                            if (TryGetDictValue(dict, "PumpId", out var pObj) && pObj != null) pId = Convert.ToInt32(pObj);
                            else if (TryGetDictValue(dict, "pump_id", out var pObj2) && pObj2 != null) pId = Convert.ToInt32(pObj2);

                            string sType = "";
                            if (TryGetDictValue(dict, "ShiftType", out var sObj) && sObj != null) sType = sObj.ToString()!.Trim();
                            else if (TryGetDictValue(dict, "shift_type", out var sObj2) && sObj2 != null) sType = sObj2.ToString()!.Trim();

                            bool isActive = false;
                            if (TryGetDictValue(dict, "IsActive", out var aObj) && aObj != null) isActive = Convert.ToBoolean(aObj);
                            else if (TryGetDictValue(dict, "is_active", out var aObj2) && aObj2 != null) isActive = Convert.ToBoolean(aObj2);

                            int localDsmUserId = 0;
                            if (TryGetDictValue(dict, "DsmUserId", out var dObj) && dObj != null) localDsmUserId = Convert.ToInt32(dObj);
                            else if (TryGetDictValue(dict, "dsm_user_id", out var dObj2) && dObj2 != null) localDsmUserId = Convert.ToInt32(dObj2);

                            string? recStationId = null;
                            if (TryGetDictValue(dict, "station_id", out var stObj1) && stObj1 != null) recStationId = stObj1.ToString()?.Trim();
                            else if (TryGetDictValue(dict, "StationId", out var stObj2) && stObj2 != null) recStationId = stObj2.ToString()?.Trim();

                            bool stationMatches = string.IsNullOrEmpty(recStationId) || string.IsNullOrEmpty(settings.StationId) ||
                                string.Equals(recStationId, settings.StationId, StringComparison.OrdinalIgnoreCase);

                            if (stationMatches && pId > 0 && !string.IsNullOrEmpty(sType) && localDsmUserId > 0)
                            {
                                // Mandatory verification: DSM identity (localDsmUserId), PumpId, and ShiftType must match.
                                // Never match solely by PumpId and ShiftType without DSM identity verification!
                                var candidateAssignments = context.Set<DsmPumpAssignment>().Local
                                    .Where(a => a.DsmUserId == localDsmUserId && a.PumpId == pId && string.Equals(a.ShiftType, sType, StringComparison.OrdinalIgnoreCase))
                                    .ToList();

                                if (candidateAssignments.Count == 0)
                                {
                                    candidateAssignments = await context.Set<DsmPumpAssignment>()
                                        .Where(a => a.DsmUserId == localDsmUserId && a.PumpId == pId && a.ShiftType.ToLower() == sType.ToLower())
                                        .ToListAsync();
                                }

                                if (isActive)
                                {
                                    var activeCandidates = candidateAssignments.Where(a => a.IsActive).ToList();
                                    if (activeCandidates.Count == 1)
                                    {
                                        matchedLocalEntity = activeCandidates[0];
                                    }
                                    else if (activeCandidates.Count > 1)
                                    {
                                        _logger.Warning("DsmPumpAssignments: Multiple active assignments found for DSM {DsmId}, Pump {Pump}, Shift {Shift}. Ambiguity detected - skipping adoption.",
                                            localDsmUserId, pId, sType);
                                    }
                                }

                                if (matchedLocalEntity == null && candidateAssignments.Count == 1)
                                {
                                    matchedLocalEntity = candidateAssignments[0];
                                }
                            }
                        }

                        if (matchedLocalEntity != null)
                        {
                            var pkValue = (int)context.Entry(matchedLocalEntity).Property(pkProp.Name).CurrentValue!;

                            // Guard: Check if pkValue is ALREADY mapped to another RemoteGuid
                            bool isAlreadyMappedToDifferentGuid = false;
                            string? mappedGuid = null;
                            if (localToGuid.TryGetValue(tableDef.TableName, out var localMap) &&
                                localMap.TryGetValue(pkValue, out mappedGuid) &&
                                !string.IsNullOrEmpty(mappedGuid) &&
                                !string.Equals(mappedGuid, remoteGuid, StringComparison.OrdinalIgnoreCase))
                            {
                                isAlreadyMappedToDifferentGuid = true;
                            }

                            if (!isAlreadyMappedToDifferentGuid)
                            {
                                var stationMaps = await context.SyncIdMappings
                                    .Where(m => m.TableName == tableDef.TableName && m.LocalId == pkValue && m.RemoteGuid != remoteGuid)
                                    .ToListAsync();
                                var existingDbMapping = SelectStationScopedMapping(stationMaps, tableDef.TableName, pkValue, settings.StationId, stationProvenanceLogs);
                                if (existingDbMapping != null)
                                {
                                    isAlreadyMappedToDifferentGuid = true;
                                    mappedGuid = existingDbMapping.RemoteGuid;
                                }
                            }

                            bool skipDueToLocalConflict = false;
                            if (isAlreadyMappedToDifferentGuid)
                            {
                                if (tableDef.TableName == "CashDenominations" && matchedLocalEntity is CashDenomination matchedCash)
                                {
                                    bool hasPendingCashOrParent = conflictState.PendingLogsByRecord.ContainsKey((tableDef.TableName, pkValue))
                                        || conflictState.PendingLogsByRecord.ContainsKey(("DsmEntries", matchedCash.DsmEntryId))
                                        || conflictState.DeferredDsmEntryIds.Contains(matchedCash.DsmEntryId);
                                    if (hasPendingCashOrParent)
                                    {
                                        conflictState.ConflictCount++;
                                        tableDeferredRetryGuids.Add(remoteGuid);
                                        _logger.Warning(
                                            "Pull conflict deferred for CashDenominations LocalId={Id} ({CashType}) under DsmEntryId={EntryId} because pending local changes exist.",
                                            pkValue, matchedCash.CashType, matchedCash.DsmEntryId);
                                        skipDueToLocalConflict = true;
                                    }
                                    else
                                    {
                                        _logger.Information(
                                            "CashDenominations LocalId={Id} ({CashType}, DsmEntryId={EntryId}) was mapped to superseded GUID {OldGuid}. Adopting incoming canonical GUID {RemoteGuid}.",
                                            pkValue, matchedCash.CashType, matchedCash.DsmEntryId, mappedGuid ?? "(db)", remoteGuid);

                                        await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableDef.TableName, pkValue, remoteGuid);
                                        isAlreadyMappedToDifferentGuid = false;
                                    }
                                }
                                else if (tableDef.TableName == "DsmPumpAssignments" && matchedLocalEntity is DsmPumpAssignment pa)
                                {
                                    // Verify that this is the verified rejected assignment for this exact DSM and pump/shift
                                    _logger.Information("DsmPumpAssignments LocalId={Id} for DSM {DsmId} (Pump {Pump}, Shift {Shift}) was mapped to unconfirmed GUID {OldGuid}. Canonical remote GUID {RemoteGuid} supersedes it.",
                                        pkValue, pa.DsmUserId, pa.PumpId, pa.ShiftType, mappedGuid, remoteGuid);

                                    // 1. Remove stale mapping
                                    var staleMappings = await context.SyncIdMappings
                                        .Where(m => m.TableName == tableDef.TableName && m.LocalId == pkValue)
                                        .ToListAsync();
                                    if (staleMappings.Count > 0)
                                    {
                                        context.SyncIdMappings.RemoveRange(staleMappings);
                                        await context.SaveChangesAsync();
                                    }
                                    if (localToGuid.TryGetValue(tableDef.TableName, out var lMap))
                                    {
                                        lMap.Remove(pkValue);
                                    }

                                    // 2. Narrowly acknowledge/clear only pending SyncChangeLogs for this specific local assignment
                                    var pendingConflictLogs = await context.SyncChangeLogs
                                        .Where(l => l.TableName == "DsmPumpAssignments" && (l.RecordId == pkValue || (mappedGuid != null && l.RecordGuid == mappedGuid)) && !l.IsSynced)
                                        .ToListAsync();
                                    if (pendingConflictLogs.Count > 0)
                                    {
                                        foreach (var log in pendingConflictLogs)
                                        {
                                            log.IsSynced = true;
                                            log.SyncedAt = DateTime.Now;
                                            log.RecordGuid = remoteGuid;
                                        }
                                        await context.SaveChangesAsync();
                                        conflictState.PendingLogsByRecord.Remove((tableDef.TableName, pkValue));
                                        _logger.Information("Acknowledged {Count} pending rejected SyncChangeLogs for DsmPumpAssignment LocalId={Id}",
                                            pendingConflictLogs.Count, pkValue);
                                    }

                                    isAlreadyMappedToDifferentGuid = false;
                                }
                                else if (tableDef.TableName == "PaymentCollections" && matchedLocalEntity is PaymentCollection matchedPc)
                                {
                                    bool hasPendingPaymentOrParent = conflictState.PendingLogsByRecord.ContainsKey((tableDef.TableName, pkValue))
                                        || conflictState.PendingLogsByRecord.ContainsKey(("DsmEntries", matchedPc.DsmEntryId))
                                        || conflictState.DeferredDsmEntryIds.Contains(matchedPc.DsmEntryId);

                                    if (!hasPendingPaymentOrParent
                                        && !IsIncompleteZeroRemotePaymentCollection(dict)
                                        && await IsPaymentCollectionEffectivelyEmptyAsync(context, matchedPc))
                                    {
                                        _logger.Information(
                                            "PaymentCollections LocalId={Id} (DsmEntryId={EntryId}) is an empty placeholder mapped to {OldGuid}; adopting non-zero canonical remote GUID {RemoteGuid}.",
                                            pkValue, matchedPc.DsmEntryId, mappedGuid ?? "(db)", remoteGuid);
                                        await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableDef.TableName, pkValue, remoteGuid);
                                        isAlreadyMappedToDifferentGuid = false;
                                    }
                                    else
                                    {
                                        // PaymentCollection has a strict 1:1 relationship per DsmEntryId; never create a duplicate local row.
                                        conflictState.ConflictCount++;
                                        _logger.Warning(
                                            "Pull duplicate PaymentCollections isolated for DsmEntryId={EntryId} LocalId={Id}: canonical mapping {MappedGuid} preserved over secondary remote {RemoteGuid}.",
                                            matchedPc.DsmEntryId, pkValue, mappedGuid ?? "(db)", remoteGuid);
                                        skipDueToLocalConflict = true;
                                    }
                                }
                                else if (tableDef.TableName == "NozzleReadings" && matchedLocalEntity is NozzleReading matchedNr)
                                {
                                    bool hasPendingNozzleOrParent = conflictState.PendingLogsByRecord.ContainsKey((tableDef.TableName, pkValue))
                                        || conflictState.PendingLogsByRecord.ContainsKey(("DsmEntries", matchedNr.DsmEntryId))
                                        || conflictState.DeferredDsmEntryIds.Contains(matchedNr.DsmEntryId);
                                    if (hasPendingNozzleOrParent)
                                    {
                                        conflictState.ConflictCount++;
                                        tableDeferredRetryGuids.Add(remoteGuid);
                                        _logger.Warning(
                                            "Pull conflict deferred for NozzleReadings LocalId={Id} (Nozzle {NozzleNo}) under DsmEntryId={EntryId} because pending local changes exist.",
                                            pkValue, matchedNr.NozzleNumber, matchedNr.DsmEntryId);
                                        skipDueToLocalConflict = true;
                                    }
                                    else
                                    {
                                        _logger.Information(
                                            "NozzleReadings LocalId={Id} (DsmEntryId={EntryId}, Nozzle {NozzleNo}) was mapped to superseded GUID {OldGuid}. Adopting incoming canonical GUID {RemoteGuid}.",
                                            pkValue, matchedNr.DsmEntryId, matchedNr.NozzleNumber, mappedGuid ?? "(db)", remoteGuid);
                                        await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableDef.TableName, pkValue, remoteGuid);
                                        isAlreadyMappedToDifferentGuid = false;
                                    }
                                }
                                else if (tableDef.TableName == "Creditors" && matchedLocalEntity is Creditor matchedCreditor)
                                {
                                    _logger.Information(
                                        "Creditors LocalId={Id} ('{Name}') was mapped to superseded GUID {OldGuid}. Adopting incoming canonical GUID {RemoteGuid}.",
                                        pkValue, matchedCreditor.Name, mappedGuid ?? "(db)", remoteGuid);
                                    await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableDef.TableName, pkValue, remoteGuid);
                                    isAlreadyMappedToDifferentGuid = false;
                                }
                                else if (tableDef.TableName == "DsmApprovalAudits" && matchedLocalEntity is DsmApprovalAudit matchedAudit)
                                {
                                    _logger.Information(
                                        "DsmApprovalAudits LocalId={Id} (SubmissionId={SubId}) was mapped to superseded GUID {OldGuid}. Adopting incoming canonical GUID {RemoteGuid}.",
                                        pkValue, matchedAudit.SubmissionId, mappedGuid ?? "(db)", remoteGuid);
                                    await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableDef.TableName, pkValue, remoteGuid);
                                    isAlreadyMappedToDifferentGuid = false;
                                }
                                else if (tableDef.TableName == "DsmEntries" && matchedLocalEntity is DsmEntry matchedDsm)
                                {
                                    bool hasPendingDsm = conflictState.PendingLogsByRecord.ContainsKey((tableDef.TableName, pkValue))
                                        || conflictState.DeferredDsmEntryIds.Contains(pkValue);

                                    if (hasPendingDsm)
                                    {
                                        conflictState.ConflictCount++;
                                        tableDeferredRetryGuids.Add(remoteGuid);
                                        _logger.Warning(
                                            "Pull conflict deferred for DsmEntries LocalId={Id} (Shift={ShiftId}, Pump={PumpId}, DSM='{Dsm}') because pending local changes exist (CanonicalGuid={MappedGuid}, RemoteGuid={RemoteGuid}).",
                                            pkValue, matchedDsm.ShiftId, matchedDsm.PumpId, matchedDsm.DsmName, mappedGuid ?? "(db)", remoteGuid);
                                        skipDueToLocalConflict = true;
                                    }
                                    else
                                    {
                                        bool localZeroColl = await IsDsmEntryEffectivelyZeroCollectionAsync(context, matchedDsm).ConfigureAwait(false);
                                        bool remoteZeroColl = IsDsmEntryCollectionZeroRemote(dict);
                                        if (localZeroColl && !remoteZeroColl)
                                        {
                                            _logger.Information(
                                                "DsmEntries LocalId={Id} (Shift={ShiftId}, Pump={PumpId}, DSM='{Dsm}') has zero collection under {OldGuid}; adopting non-zero canonical remote GUID {RemoteGuid}.",
                                                pkValue, matchedDsm.ShiftId, matchedDsm.PumpId, matchedDsm.DsmName, mappedGuid ?? "(db)", remoteGuid);
                                            await AdoptCanonicalStationMappingAsync(context, settings, localToGuid, tableDef.TableName, pkValue, remoteGuid);
                                            isAlreadyMappedToDifferentGuid = false;
                                        }
                                        else
                                        {
                                            conflictState.IsolatedDuplicateCount++;
                                            _logger.Warning(
                                                "Pull duplicate DsmEntries isolated for LocalId={Id} (Shift={ShiftId}, Pump={PumpId}, DSM='{Dsm}'): canonical mapping {MappedGuid} preserved over secondary remote {RemoteGuid} (LocalZeroColl={LocalZero}, RemoteZeroColl={RemoteZero}).",
                                                pkValue, matchedDsm.ShiftId, matchedDsm.PumpId, matchedDsm.DsmName, mappedGuid ?? "(db)", remoteGuid, localZeroColl, remoteZeroColl);
                                            skipDueToLocalConflict = true;
                                        }
                                    }
                                }
                                else if (tableDef.TableName == "DebitEntries" && matchedLocalEntity is DebitEntry matchedDebit)
                                {
                                    bool hasPendingDebitOrParent = conflictState.PendingLogsByRecord.ContainsKey((tableDef.TableName, pkValue))
                                        || conflictState.PendingLogsByRecord.ContainsKey(("DsmEntries", matchedDebit.DsmEntryId))
                                        || conflictState.DeferredDsmEntryIds.Contains(matchedDebit.DsmEntryId);

                                    if (hasPendingDebitOrParent)
                                    {
                                        conflictState.ConflictCount++;
                                        tableDeferredRetryGuids.Add(remoteGuid);
                                        _logger.Warning(
                                            "Pull conflict deferred for DebitEntries LocalId={Id} (Slip='{Slip}') under DsmEntryId={EntryId} because pending local changes exist (CanonicalGuid={MappedGuid}, RemoteGuid={RemoteGuid}).",
                                            pkValue, !string.IsNullOrWhiteSpace(matchedDebit.SlipNumber) ? matchedDebit.SlipNumber : matchedDebit.ChequeNo ?? "", matchedDebit.DsmEntryId, mappedGuid ?? "(db)", remoteGuid);
                                    }
                                    else
                                    {
                                        conflictState.IsolatedDuplicateCount++;
                                        _logger.Warning(
                                            "Pull duplicate DebitEntries isolated for DsmEntryId={EntryId} LocalId={Id} (Slip='{Slip}'): canonical mapping {MappedGuid} preserved over duplicate remote {RemoteGuid}.",
                                            matchedDebit.DsmEntryId, pkValue, !string.IsNullOrWhiteSpace(matchedDebit.SlipNumber) ? matchedDebit.SlipNumber : matchedDebit.ChequeNo ?? "", mappedGuid ?? "(db)", remoteGuid);
                                    }
                                    skipDueToLocalConflict = true;
                                }
                                else
                                {
                                    _logger.Information("Natural-key match for {Table} LocalId={Id} rejected because it is already mapped to remote GUID {MappedGuid}. Treating incoming {RemoteGuid} as a new distinct record.",
                                        tableDef.TableName, pkValue, mappedGuid ?? "(db)", remoteGuid);
                                    matchedLocalEntity = null; // Do not adopt an already-mapped record!
                                }
                            }
                            if (skipDueToLocalConflict) continue;
                        }

                        if (matchedLocalEntity != null)
                        {
                            entity = matchedLocalEntity;
                            var pkValue = (int)context.Entry(matchedLocalEntity).Property(pkProp.Name).CurrentValue!;
                            
                            // Map the remote SyncGuid to this existing local ID
                            tableMap[remoteGuid] = pkValue;
                            if (!localToGuid.ContainsKey(tableDef.TableName))
                                localToGuid[tableDef.TableName] = new Dictionary<int, string>();
                            localToGuid[tableDef.TableName][pkValue] = remoteGuid;

                            context.SyncIdMappings.Add(new SyncIdMapping
                            {
                                TableName = tableDef.TableName,
                                RemoteGuid = remoteGuid,
                                LocalId = pkValue,
                                StationId = !string.IsNullOrWhiteSpace(settings.StationId)
                                    ? settings.StationId.Trim()
                                    : null
                            });
                            isNew = false;
                        }
                        else
                        {
                            // No mapping and no business key match — this is a new record for this machine
                            entity = Activator.CreateInstance(entityType.ClrType);
                            if (entity == null) continue;
                            context.Add(entity);
                            isNew = true;
                        }
                    }

                    // ── Conflict & Stale-Overwrite Protection (enforced even when forcePull == true) ──
                    if (!isNew)
                    {
                        var localPkVal = Convert.ToInt32(context.Entry(entity).Property(pkProp.Name).CurrentValue);
                        var remoteUpdatedUtc = TryParseRemoteUpdatedAtUtc(dict);
                        var localUpdatedUtc = TryGetEntityAuthorityUpdatedUtc(context, entity);
                        string remoteMachineIdStr = TryGetDictValue(dict, "machine_id", out var rmObj) && rmObj != null ? rmObj.ToString() ?? "" : "";

                        // 1. Protect records with pending unsynchronized local changes (timestamped OR non-timestamped tables)
                        if (conflictState.PendingLogsByRecord.TryGetValue((tableDef.TableName, localPkVal), out var pendingLogUtc))
                        {
                            InvalidateConflictCooldownIfRemoteChanged(tableDef.TableName, localPkVal, remoteUpdatedUtc);
                            conflictState.ConflictCount++;
                            tableDeferredRetryGuids.Add(remoteGuid);
                            conflictState.MarkTableRecordDeferred(tableDef.TableName, localPkVal);

                            _logger.Warning(
                                "Pull conflict deferred (preserving pending local change): Table={Table}, LocalId={Id}, SyncGuid={Guid}, ForcePull={ForcePull}, LocalUpdatedUtc={LocalUtc:o}, PendingLogCreatedUtc={PendingUtc:o}, RemoteUpdatedUtc={RemoteUtc:o}, RemoteMachineId={RemoteMachine}, Reason={Reason}",
                                tableDef.TableName, localPkVal, remoteGuid, forcePull, localUpdatedUtc, pendingLogUtc, remoteUpdatedUtc, remoteMachineIdStr, "Pending unsynchronized local changes exist");
                            continue;
                        }

                        // 2. Keep child entities consistent if their parent DsmEntry pull was deferred due to local conflict
                        if (entity is not DsmEntry)
                        {
                            var dsmFkProp = entityType.FindProperty("DsmEntryId");
                            if (dsmFkProp != null)
                            {
                                var fkValObj = context.Entry(entity).Property("DsmEntryId").CurrentValue;
                                if (fkValObj != null && conflictState.DeferredDsmEntryIds.Contains(Convert.ToInt32(fkValObj)))
                                {
                                    conflictState.ConflictCount++;
                                    tableDeferredRetryGuids.Add(remoteGuid);
                                    conflictState.MarkTableRecordDeferred(tableDef.TableName, localPkVal);
                                    _logger.Warning(
                                        "Pull conflict deferred (parent DsmEntry preserved): Table={Table}, LocalId={Id}, SyncGuid={Guid}, ParentDsmEntryId={ParentId}, ForcePull={ForcePull}",
                                        tableDef.TableName, localPkVal, remoteGuid, Convert.ToInt32(fkValObj), forcePull);
                                    continue;
                                }
                            }
                        }

                        // 3. On tables with local authority timestamps, never let an older remote timestamp overwrite a strictly newer local version
                        if (remoteUpdatedUtc.HasValue && localUpdatedUtc.HasValue && remoteUpdatedUtc.Value < localUpdatedUtc.Value.AddSeconds(-2))
                        {
                            conflictState.ConflictCount++;
                            tableDeferredRetryGuids.Add(remoteGuid);
                            conflictState.MarkTableRecordDeferred(tableDef.TableName, localPkVal);

                            _logger.Warning(
                                "Pull conflict deferred (local UpdatedAt is newer than remote): Table={Table}, LocalId={Id}, SyncGuid={Guid}, ForcePull={ForcePull}, LocalUpdatedUtc={LocalUtc:o}, RemoteUpdatedUtc={RemoteUtc:o}, RemoteMachineId={RemoteMachine}",
                                tableDef.TableName, localPkVal, remoteGuid, forcePull, localUpdatedUtc, remoteUpdatedUtc, remoteMachineIdStr);
                            continue;
                        }
                    }

                    // ── Step 3: Set all non-PK properties from Supabase data ──
                    var entry = context.Entry(entity);
                    bool entityHadValueChange = isNew;
                    bool preserveExistingNonZeroPayment = !isNew && entity is PaymentCollection && IsIncompleteZeroRemotePaymentCollection(dict);
                    foreach (var prop in entityType.GetProperties())
                    {
                        if (prop.IsPrimaryKey()) continue;
                        if (entity is DsmUser && (prop.Name == nameof(DsmUser.LocalPasswordHash) ||
                                                  prop.Name == nameof(DsmUser.PendingSyncPasswordProtected) ||
                                                  prop.Name == nameof(DsmUser.IsCloudAuthSynced)))
                            continue;

                        if (TryGetDictValue(dict, prop.Name, out var val))
                        {
                            if (val == null)
                            {
                                var isNullable = Nullable.GetUnderlyingType(prop.ClrType) != null || !prop.ClrType.IsValueType;
                                if (isNullable)
                                {
                                    var existingPropVal = entry.Property(prop.Name).CurrentValue;
                                    if (entity is DsmEntry &&
                                        string.Equals(prop.Name, nameof(DsmEntry.ReconciledToPumpId), StringComparison.Ordinal) &&
                                        existingPropVal != null &&
                                        IsDsmSlavePayload(dict))
                                    {
                                        // Never clear an existing local slave reference when a payload still represents a slave.
                                        continue;
                                    }
                                    if (entity is Setting &&
                                        (prop.Name == nameof(Setting.Shift1Manager) ||
                                         prop.Name == nameof(Setting.Shift2Manager) ||
                                         prop.Name == nameof(Setting.Shift3Manager) ||
                                         prop.Name == nameof(Setting.StationSubtitle) ||
                                         prop.Name == nameof(Setting.StationAddress) ||
                                         prop.Name == nameof(Setting.StationContact) ||
                                         prop.Name == nameof(Setting.OilCompany) ||
                                         prop.Name == nameof(Setting.CustomLogoPath)) &&
                                        existingPropVal != null)
                                    {
                                        // Never wipe local manager names or branding with null from an older remote schema/row.
                                        continue;
                                    }
                                    if (existingPropVal != null)
                                    {
                                        entry.Property(prop.Name).CurrentValue = null;
                                        entityHadValueChange = true;
                                    }
                                }
                            }
                            else
                            {
                                var targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                                object? converted;
                                if (targetType == typeof(DateTime))
                                {
                                    if (entityType.ClrType == typeof(Setting) && prop.Name == nameof(Setting.LastUpdated))
                                    {
                                        TryGetDictValue(dict, "updated_at", out var remoteUpdatedAtVal);
                                        converted = SyncTimestampHelper.ParseSettingsLastUpdatedForPull(val, remoteUpdatedAtVal);
                                    }
                                    else if (SyncTimestampHelper.IsServerUtcWithoutOffsetColumn(entityType.ClrType, prop.Name))
                                    {
                                        TryGetDictValue(dict, "updated_at", out var remoteUpdatedAtVal);
                                        converted = SyncTimestampHelper.ParseAuthorityTimestampForPull(entityType.ClrType, prop.Name, val, remoteUpdatedAtVal);
                                    }
                                    else
                                    {
                                        converted = SyncTimestampHelper.ParseForPull(entityType.ClrType, prop.Name, val);
                                    }
                                }
                                else if (targetType == typeof(Guid))
                                    converted = Guid.Parse(val.ToString()!);
                                else if (targetType == typeof(bool))
                                    converted = Convert.ToBoolean(val);
                                else if (targetType == typeof(int))
                                    converted = Convert.ToInt32(val);
                                else if (targetType == typeof(double))
                                    converted = Convert.ToDouble(val);
                                else if (targetType == typeof(decimal))
                                    converted = Convert.ToDecimal(val);
                                else if (targetType.IsEnum)
                                    converted = Enum.Parse(targetType, val.ToString()!);
                                else
                                    converted = Convert.ChangeType(val, targetType);

                                var existingPropVal = entry.Property(prop.Name).CurrentValue;
                                if (preserveExistingNonZeroPayment && existingPropVal is double curAmt && curAmt > 0 && converted is double newAmt && newAmt == 0)
                                {
                                    continue;
                                }
                                if (!AreSyncPropertyValuesEqual(existingPropVal, converted))
                                {
                                    entry.Property(prop.Name).CurrentValue = converted;
                                    // Updating an already-mapped entity's SyncGuid metadata mirror to match RemoteGuid
                                    // is sync bookkeeping, not a new remote operational/business data change.
                                    if (isNew || !string.Equals(prop.Name, "SyncGuid", StringComparison.OrdinalIgnoreCase))
                                    {
                                        entityHadValueChange = true;
                                    }
                                }
                            }
                        }
                    }

                    if (entity is PaymentCollection pulledPc)
                    {
                        bool pcBackfilled = await ApplyPaymentCollectionLegacyFallbackAsync(context, pulledPc, dict);
                        if (pcBackfilled)
                        {
                            entityHadValueChange = true;
                        }
                    }

                    if (entityHadValueChange)
                    {
                        appliedRecordCount++;
                        if (string.Equals(tableDef.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                        {
                            touchedDsmEntryGuids.Add(remoteGuid);
                        }
                    }
                    if (isNew)
                        newEntities.Add((entity, remoteGuid));
                }

                // Save all changes for this table in one batch
                try
                {
                    await context.SaveChangesAsync();
                }
                catch
                {
                    DetachPendingEntityChanges(context);
                    throw;
                }

                // Create ID mappings for newly inserted entities
                if (newEntities.Count > 0)
                {
                    // Remove any stale mappings for these remote GUIDs (handles re-created records)
                    var remoteGuids = newEntities.Select(e => e.RemoteGuid).ToList();
                    var staleMappings = await context.SyncIdMappings
                        .Where(m => m.TableName == tableDef.TableName && remoteGuids.Contains(m.RemoteGuid))
                        .ToListAsync();
                    if (staleMappings.Count > 0)
                        context.SyncIdMappings.RemoveRange(staleMappings);

                    foreach (var (entity, remoteGuid) in newEntities)
                    {
                        var newLocalId = (int)context.Entry(entity).Property(pkProp.Name).CurrentValue!;
                        tableMap[remoteGuid] = newLocalId;
                        if (!localToGuid.ContainsKey(tableDef.TableName))
                            localToGuid[tableDef.TableName] = new Dictionary<int, string>();
                        localToGuid[tableDef.TableName][newLocalId] = remoteGuid;

                        context.SyncIdMappings.Add(new SyncIdMapping
                        {
                            TableName = tableDef.TableName,
                            RemoteGuid = remoteGuid,
                            LocalId = newLocalId,
                            StationId = !string.IsNullOrWhiteSpace(settings.StationId)
                                ? settings.StationId.Trim()
                                : null
                        });
                    }
                        await context.SaveChangesAsync();
                    }
                }

                if (string.Equals(tableDef.TableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                {
                    var primaryRecords = records
                        .Where(r => !IsDsmSlavePayload(r))
                        .ToList();
                    var slaveRecords = records
                        .Where(IsDsmSlavePayload)
                        .ToList();

                    await ProcessPullRecordBatchAsync(primaryRecords);
                    await ProcessPullRecordBatchAsync(slaveRecords);
                    if (deferredLegacyIntegerSlaveCount > 0)
                    {
                        _logger.Warning(
                            "DsmEntries pull deferred {Count} integer-only legacy slave row(s) without blocking TableLastPullTimes (waiting for primary or ReconciledToPumpGuid backfill).",
                            deferredLegacyIntegerSlaveCount);
                    }
                }
                else
                {
                    await ProcessPullRecordBatchAsync(records);
                }

                if (appliedRecordCount > 0)
                {
                    totalAppliedRecords += appliedRecordCount;
                    if (OperationalDsmNotificationTables.Contains(tableDef.TableName))
                        operationalDataChanged = true;
                    if (PettyCashNotificationTables.Contains(tableDef.TableName))
                        pettyCashChanged = true;
                    if (InventoryNotificationTables.Contains(tableDef.TableName))
                        inventoryChanged = true;
                    if (PayrollNotificationTables.Contains(tableDef.TableName))
                        payrollChanged = true;
                    if (DebtorNotificationTables.Contains(tableDef.TableName))
                        debtorChanged = true;
                }

                _logger.Information("Pulled {Count} records for table {Table}", records.Count, tableDef.TableName);

                // Post-pull recalculations & caches
                if (records.Count > 0)
                {
                    if (tableDef.TableName == "OilDefDailyLogs"
                        || tableDef.TableName == "OilDefPurchases"
                        || tableDef.TableName == "OilDefInventories"
                        || tableDef.TableName == "ProductMasters")
                    {
                        try
                        {
                            var productIds = await context.ProductMasters.Select(p => p.Id).ToListAsync();
                            foreach (var pid in productIds)
                            {
                                var earliestLog = await context.OilDefDailyLogs
                                    .Where(l => l.ProductId == pid)
                                    .OrderBy(l => l.LogDate)
                                    .ThenBy(l => l.Id)
                                    .FirstOrDefaultAsync();
                                if (earliestLog != null)
                                {
                                    var from = earliestLog.LogDate.Date;
                                    var prevLog = await context.OilDefDailyLogs
                                        .Where(l => l.ProductId == pid && l.LogDate.Date < from)
                                        .OrderByDescending(l => l.LogDate)
                                        .ThenByDescending(l => l.Id)
                                        .FirstOrDefaultAsync();

                                    double prevRemaining;
                                    if (prevLog != null)
                                    {
                                        prevRemaining = prevLog.RemainingStock;
                                    }
                                    else
                                    {
                                        var monthInv = await context.OilDefInventories
                                            .Where(i => i.ProductId == pid && i.Year == from.Year && i.Month == from.Month)
                                            .FirstOrDefaultAsync();
                                        prevRemaining = monthInv?.OpeningStock ?? 0.0;
                                    }

                                    var subsequentLogs = await context.OilDefDailyLogs
                                        .Where(l => l.ProductId == pid && l.LogDate.Date >= from)
                                        .OrderBy(l => l.LogDate)
                                        .ThenBy(l => l.Id)
                                        .ToListAsync();

                                    double running = prevRemaining;
                                    foreach (var log in subsequentLogs)
                                    {
                                        running = running + log.AddedQuantity - log.SoldQuantity + log.AdjustmentQuantity;
                                        if (Math.Abs(log.RemainingStock - running) > 1e-9)
                                        {
                                            log.RemainingStock = running;
                                            context.Entry(log).State = EntityState.Modified;
                                        }
                                    }
                                }
                            }
                            await context.SaveChangesAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Failed to recalculate running balances after pull");
                        }
                    }
                    else if (tableDef.TableName == "PaymentCollections")
                    {
                        try
                        {
                            var pcIdsNeedingItems = await context.PaymentCollections
                                .Where(p => !string.IsNullOrEmpty(p.DynamicItemsJson)
                                    && !context.PaymentCollectionItems.Any(i => i.PaymentId == p.PaymentId))
                                .ToListAsync();

                            // Also refresh items for records updated in this pull batch that carry DynamicItemsJson
                            var pulledGuids = records
                                .Select(r => GetDictString(r, "SyncGuid"))
                                .Where(g => !string.IsNullOrWhiteSpace(g))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);

                            var pulledLocalIds = new HashSet<int>();
                            if (guidToLocal.TryGetValue("PaymentCollections", out var pcMap))
                            {
                                foreach (var g in pulledGuids)
                                {
                                    if (pcMap.TryGetValue(g!, out var lid)) pulledLocalIds.Add(lid);
                                }
                            }

                            var pulledWithJson = pulledLocalIds.Count > 0
                                ? await context.PaymentCollections
                                    .Where(p => pulledLocalIds.Contains(p.PaymentId))
                                    .ToListAsync()
                                : new List<PaymentCollection>();

                            var toSyncItems = pulledWithJson
                                .Concat(pcIdsNeedingItems)
                                .GroupBy(p => p.PaymentId)
                                .Select(g => g.First())
                                .ToList();

                            foreach (var pc in toSyncItems)
                            {
                                await SyncPaymentCollectionItemsFromJsonAsync(context, pc);
                            }
                            if (toSyncItems.Count > 0)
                            {
                                await context.SaveChangesAsync();
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Failed to synchronize PaymentCollectionItems from DynamicItemsJson");
                        }
                    }
                    else if (tableDef.TableName == "Settings")
                    {
                        try
                        {
                            var currentSetting = await context.Settings.FirstOrDefaultAsync();
                            if (currentSetting != null)
                            {
                                bool configChanged = false;

                                // 1. Tanks
                                if (!string.IsNullOrWhiteSpace(currentSetting.TankDefinitionsJson))
                                {
                                    var tanks = JsonConvert.DeserializeObject<List<TankDefinition>>(currentSetting.TankDefinitionsJson);
                                    if (tanks != null && tanks.Count > 0)
                                    {
                                        var existingTanks = await context.TankDefinitions.ToListAsync();
                                        var processedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                                        foreach (var t in tanks)
                                        {
                                            var existingTank = existingTanks.FirstOrDefault(x => string.Equals(x.TankName, t.TankName, StringComparison.OrdinalIgnoreCase));
                                            if (existingTank != null)
                                            {
                                                if (Math.Abs(existingTank.CapacityKL - t.CapacityKL) > 0.001 ||
                                                    existingTank.FuelType != t.FuelType ||
                                                    existingTank.IsActive != t.IsActive ||
                                                    existingTank.HasTesting != t.HasTesting)
                                                {
                                                    existingTank.CapacityKL = t.CapacityKL;
                                                    existingTank.FuelType = t.FuelType;
                                                    existingTank.IsActive = t.IsActive;
                                                    existingTank.HasTesting = t.HasTesting;
                                                    configChanged = true;
                                                }
                                                processedNames.Add(existingTank.TankName);
                                            }
                                            else
                                            {
                                                context.TankDefinitions.Add(new TankDefinition
                                                {
                                                    TankName = t.TankName,
                                                    CapacityKL = t.CapacityKL,
                                                    FuelType = t.FuelType,
                                                    IsActive = t.IsActive,
                                                    HasTesting = t.HasTesting,
                                                    CreatedAt = DateTime.Now
                                                });
                                                processedNames.Add(t.TankName);
                                                configChanged = true;
                                            }
                                        }

                                        // Remove obsolete / phantom seed tanks not present in station's tank definitions
                                        foreach (var existing in existingTanks)
                                        {
                                            if (!processedNames.Contains(existing.TankName) &&
                                                !tanks.Any(t => string.Equals(t.TankName, existing.TankName, StringComparison.OrdinalIgnoreCase)))
                                            {
                                                context.TankDefinitions.Remove(existing);
                                                configChanged = true;
                                            }
                                        }
                                    }
                                }

                                // 2. Collection Types (preserve shift enable flags & OTP configuration)
                                if (await SyncCollectionTypesFromJsonAsync(context, currentSetting.CollectionTypesJson, removeMissingNonSystem: true))
                                {
                                    configChanged = true;
                                }

                                // 3. Features
                                if (!string.IsNullOrWhiteSpace(currentSetting.AppFeatureSettingsJson))
                                {
                                    var features = JsonConvert.DeserializeObject<List<AppFeatureSetting>>(currentSetting.AppFeatureSettingsJson);
                                    if (features != null && features.Count > 0)
                                    {
                                        foreach (var feat in features)
                                        {
                                            var existingFeat = await context.AppFeatureSettings.FirstOrDefaultAsync(x => x.FeatureKey == feat.FeatureKey && x.TargetRole == feat.TargetRole);
                                            if (existingFeat != null)
                                            {
                                                if (existingFeat.IsEnabled != feat.IsEnabled ||
                                                    existingFeat.DisplayName != feat.DisplayName ||
                                                    existingFeat.Category != feat.Category ||
                                                    existingFeat.DisplayOrder != feat.DisplayOrder)
                                                {
                                                    existingFeat.IsEnabled = feat.IsEnabled;
                                                    existingFeat.DisplayName = feat.DisplayName;
                                                    existingFeat.Category = feat.Category;
                                                    existingFeat.DisplayOrder = feat.DisplayOrder;
                                                    existingFeat.UpdatedAt = DateTime.Now;
                                                    configChanged = true;
                                                }
                                            }
                                            else
                                            {
                                                context.AppFeatureSettings.Add(new AppFeatureSetting
                                                {
                                                    FeatureKey = feat.FeatureKey,
                                                    TargetRole = feat.TargetRole,
                                                    DisplayName = feat.DisplayName,
                                                    Category = feat.Category,
                                                    DisplayOrder = feat.DisplayOrder,
                                                    IsEnabled = feat.IsEnabled,
                                                    UpdatedAt = DateTime.Now
                                                });
                                                configChanged = true;
                                            }
                                        }
                                    }
                                }

                                // 4. Pump Mappings
                                if (!string.IsNullOrWhiteSpace(currentSetting.PumpMappingsJson))
                                {
                                    var dynamicPumpMappings = JsonConvert.DeserializeObject<List<PumpMapping>>(currentSetting.PumpMappingsJson);
                                    if (dynamicPumpMappings != null && dynamicPumpMappings.Count > 0)
                                    {
                                        var existingMappings = await context.PumpMappings.ToListAsync();
                                        var processedIds = new HashSet<int>();

                                        foreach (var m in dynamicPumpMappings)
                                        {
                                            var existing = existingMappings.FirstOrDefault(x => x.PumpId == m.PumpId && x.NozzleNumber == m.NozzleNumber && !processedIds.Contains(x.PumpMappingId));
                                            if (existing == null)
                                            {
                                                existing = existingMappings.FirstOrDefault(x => x.NozzleNumber == m.NozzleNumber && !processedIds.Contains(x.PumpMappingId));
                                            }

                                            if (existing != null)
                                            {
                                                if (existing.PumpId != m.PumpId ||
                                                    existing.NozzleNumber != m.NozzleNumber ||
                                                    existing.FuelType != m.FuelType ||
                                                    existing.TankName != m.TankName ||
                                                    existing.IsActive != m.IsActive)
                                                {
                                                    existing.PumpId = m.PumpId;
                                                    existing.NozzleNumber = m.NozzleNumber;
                                                    existing.FuelType = m.FuelType;
                                                    existing.TankName = m.TankName;
                                                    existing.IsActive = m.IsActive;
                                                    configChanged = true;
                                                }
                                                processedIds.Add(existing.PumpMappingId);
                                            }
                                            else
                                            {
                                                var newEntity = new PumpMapping
                                                {
                                                    PumpId = m.PumpId,
                                                    NozzleNumber = m.NozzleNumber,
                                                    FuelType = m.FuelType,
                                                    TankName = m.TankName,
                                                    IsActive = m.IsActive,
                                                    CreatedAt = DateTime.Now
                                                };
                                                context.PumpMappings.Add(newEntity);
                                                await context.SaveChangesAsync();
                                                processedIds.Add(newEntity.PumpMappingId);
                                                configChanged = true;
                                            }
                                        }

                                        // Crucial: remove obsolete seeded mappings not present in station's configured pump mappings
                                        foreach (var existing in existingMappings)
                                        {
                                            if (!processedIds.Contains(existing.PumpMappingId))
                                            {
                                                context.PumpMappings.Remove(existing);
                                                configChanged = true;
                                            }
                                        }
                                    }
                                }

                                await context.SaveChangesAsync();

                                if (configChanged)
                                {
                                    var updatedTanks = await context.TankDefinitions.ToListAsync();
                                    var updatedMappings = await context.PumpMappings.ToListAsync();
                                    FuelPro.Core.Common.PumpConfiguration.InitializeFromDb(updatedMappings);
                                    FuelPro.Core.Common.PumpConfiguration.InitializeTanksFromDb(updatedTanks);
                                    FuelPro.Core.Services.DsmEntryService.RaiseStationConfigurationChanged();
                                    configOrProfileDsmChanged = true;
                                    _serviceProvider.GetService<FuelPro.Core.Services.ICollectionTypeService>()?.NotifyCollectionTypesChanged();
                                    var featSvc = _serviceProvider.GetService<FuelPro.Core.Services.IFeatureToggleService>();
                                    if (featSvc != null)
                                    {
                                        await featSvc.RefreshCacheAsync().ConfigureAwait(false);
                                        featSvc.NotifyFeatureConfigurationChanged();
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Failed to deserialize dynamic configurations from Settings");
                        }
                    }
                    else if (tableDef.TableName == "PumpMappings")
                    {
                        try
                        {
                            if (records.Count > 0)
                            {
                                var pulledNozzleKeys = new HashSet<(int PumpId, int NozzleNumber)>();
                                foreach (var r in records)
                                {
                                    int pId = 0;
                                    if (r.TryGetValue("PumpId", out var p) && p != null) pId = Convert.ToInt32(p);
                                    else if (r.TryGetValue("pump_id", out var p2) && p2 != null) pId = Convert.ToInt32(p2);

                                    int nNo = 0;
                                    if (r.TryGetValue("NozzleNumber", out var n) && n != null) nNo = Convert.ToInt32(n);
                                    else if (r.TryGetValue("nozzle_number", out var n2) && n2 != null) nNo = Convert.ToInt32(n2);

                                    if (pId > 0 && nNo > 0) pulledNozzleKeys.Add((pId, nNo));
                                }

                                await context.SaveChangesAsync();
                            }

                            var currentMappings = await context.PumpMappings.ToListAsync();
                            FuelPro.Core.Common.PumpConfiguration.InitializeFromDb(currentMappings);

                            // Dynamically update / synchronize TankDefinitions from PumpMappings if TankDefinitions table is not standalone in cloud
                            var distinctTanksFromMappings = currentMappings
                                .Where(m => !string.IsNullOrWhiteSpace(m.TankName))
                                .GroupBy(m => m.TankName.Trim(), StringComparer.OrdinalIgnoreCase)
                                .ToList();

                            if (distinctTanksFromMappings.Count > 0)
                            {
                                var existingTanks = await context.TankDefinitions.ToListAsync();
                                var validNames = new HashSet<string>(distinctTanksFromMappings.Select(g => g.Key), StringComparer.OrdinalIgnoreCase);

                                // Load tanks from Settings.TankDefinitionsJson to ensure custom tanks are not deleted
                                var currentSettings = await context.Settings.FirstOrDefaultAsync();
                                if (!string.IsNullOrWhiteSpace(currentSettings?.TankDefinitionsJson))
                                {
                                    try
                                    {
                                        var jsonTanks = JsonConvert.DeserializeObject<List<TankDefinition>>(currentSettings.TankDefinitionsJson);
                                        if (jsonTanks != null)
                                        {
                                            foreach (var jt in jsonTanks)
                                            {
                                                if (!string.IsNullOrWhiteSpace(jt.TankName))
                                                    validNames.Add(jt.TankName.Trim());
                                            }
                                        }
                                    }
                                    catch { }
                                }

                                foreach (var et in existingTanks)
                                {
                                    if (!validNames.Contains(et.TankName))
                                    {
                                        context.TankDefinitions.Remove(et);
                                    }
                                }

                                foreach (var g in distinctTanksFromMappings)
                                {
                                    var tankName = g.Key;
                                    var fuelType = g.First().FuelType;
                                    var existing = existingTanks.FirstOrDefault(t => string.Equals(t.TankName, tankName, StringComparison.OrdinalIgnoreCase));
                                    if (existing != null)
                                    {
                                        existing.FuelType = fuelType;
                                        existing.IsActive = true;
                                    }
                                    else
                                    {
                                        context.TankDefinitions.Add(new TankDefinition
                                        {
                                            TankName = tankName,
                                            FuelType = fuelType,
                                            CapacityKL = tankName.Contains("CNG", StringComparison.OrdinalIgnoreCase) ? 5 : 20,
                                            HasTesting = !tankName.Contains("CNG", StringComparison.OrdinalIgnoreCase),
                                            IsActive = true,
                                            CreatedAt = DateTime.Now
                                        });
                                    }
                                }
                                await context.SaveChangesAsync();
                                var currentTanks = await context.TankDefinitions.ToListAsync();
                                FuelPro.Core.Common.PumpConfiguration.InitializeTanksFromDb(currentTanks);
                            }

                            FuelPro.Core.Services.DsmEntryService.RaiseStationConfigurationChanged();
                            configOrProfileDsmChanged = true;
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Failed to reinitialize pump mappings after pull");
                        }
                    }
                    else if (tableDef.TableName == "TankDefinitions")
                    {
                        try
                        {
                            if (records.Count > 0)
                            {
                                var pulledTankNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var r in records)
                                {
                                    string? tName = null;
                                    if (r.TryGetValue("TankName", out var t) && t != null) tName = t.ToString();
                                    else if (r.TryGetValue("tank_name", out var t2) && t2 != null) tName = t2.ToString();

                                    if (!string.IsNullOrWhiteSpace(tName)) pulledTankNames.Add(tName.Trim());
                                }

                                var allLocalTanks = await context.TankDefinitions.ToListAsync();
                                foreach (var localTank in allLocalTanks)
                                {
                                    if (!pulledTankNames.Contains(localTank.TankName))
                                    {
                                        context.TankDefinitions.Remove(localTank);
                                    }
                                }
                                await context.SaveChangesAsync();
                            }

                            var currentTanks = await context.TankDefinitions.ToListAsync();
                            FuelPro.Core.Common.PumpConfiguration.InitializeTanksFromDb(currentTanks);
                            FuelPro.Core.Services.DsmEntryService.RaiseStationConfigurationChanged();
                            configOrProfileDsmChanged = true;
                            _serviceProvider.GetService<IStationConfigurationService>()?.GetAllTanksAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Failed to reinitialize tank definitions after pull");
                        }
                    }
                    else if (tableDef.TableName == "CollectionTypes")
                    {
                        try
                        {
                            _serviceProvider.GetService<FuelPro.Core.Services.ICollectionTypeService>()?.NotifyCollectionTypesChanged();
                        }
                        catch (Exception ex)
                        {
                            _logger.Error(ex, "Failed to notify collection types after pull");
                        }
                    }
                    else if (tableDef.TableName == "DsmPumpAssignments" || tableDef.TableName == "DsmUsers")
                    {
                        try
                        {
                            FuelPro.Core.Services.DsmEntryService.RaiseDsmProfileChanged();
                        }
                        catch (Exception ex)
                        {
                            _logger.Warning(ex, "Failed to raise DsmProfileChanged after pulling {Table}", tableDef.TableName);
                        }
                    }
                }

                // Persist per-table pull cursor ONLY when fetch, FK resolution, and local save all succeeded for this table.
                // Any explicit conflict-deferred SyncGuids are persisted before advancing so they always retry cleanly.
                if (!isRecoveryPass && tableFetchSucceeded && !tableHadMissingFkOrSaveError)
                {
                    settings.TableLastPullTimes[tableDef.TableName] = pullStartTime;
                    if (tableDeferredRetryGuids.Count > 0)
                    {
                        settings.DeferredPullGuidsByTable[tableDef.TableName] = tableDeferredRetryGuids;
                    }
                    else
                    {
                        settings.DeferredPullGuidsByTable.Remove(tableDef.TableName);
                    }
                }
                else if (isRecoveryPass && tableDeferredRetryGuids.Count > 0)
                {
                    if (!settings.DeferredPullGuidsByTable.TryGetValue(tableDef.TableName, out var existingSet))
                    {
                        existingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        settings.DeferredPullGuidsByTable[tableDef.TableName] = existingSet;
                    }
                    foreach (var dg in tableDeferredRetryGuids) existingSet.Add(dg);
                }
            }
            catch (Exception ex)
            {
                DetachPendingEntityChanges(context);
                _logger.Error(ex, "Error processing pulled records for table {Table}", tableDef.TableName);
                pullSucceededCompletely = false;
                tableHadMissingFkOrSaveError = true;
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            if (_isSyncing && (IsSaveInProgress || System.Threading.Volatile.Read(ref _priorityWaiterCount) > 0))
            {
                _isSyncing = false;
                _syncLock.Release();
                try
                {
                    if (IsSaveInProgress)
                    {
                        await WaitForActiveSavesToDrainAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    }
                    var waitDeadline = DateTime.UtcNow.AddSeconds(10);
                    while (System.Threading.Volatile.Read(ref _priorityWaiterCount) > 0 && DateTime.UtcNow < waitDeadline)
                    {
                        await Task.Delay(25).ConfigureAwait(false);
                    }
                }
                finally
                {
                    await _syncLock.WaitAsync().ConfigureAwait(false);
                    _isSyncing = true;
                }

                allMappings = await context.SyncIdMappings.AsNoTracking().ToListAsync().ConfigureAwait(false);
                stationProvenanceLogs = await context.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => l.IsSynced && !string.IsNullOrEmpty(l.StationId) && l.StationId != activeStationTrim && l.StationId != settings.StationId)
                    .ToListAsync()
                    .ConfigureAwait(false);
                guidToLocal = BuildStationScopedGuidToLocal(allMappings, settings.StationId, stationProvenanceLogs);
                localToGuid = BuildStationScopedLocalToGuid(allMappings, settings.StationId, stationProvenanceLogs);

                var refreshedPending = await context.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => !l.IsSynced && l.Operation != "DELETE")
                    .ToListAsync()
                    .ConfigureAwait(false);
                conflictState.PendingLogsByRecord.Clear();
                foreach (var log in refreshedPending)
                {
                    var key = (log.TableName, log.RecordId);
                    var logUtc = SyncTimestampHelper.ToUtcDateTime(log.CreatedAt, SyncTimestampSemantics.LocalInstant);
                    if (!conflictState.PendingLogsByRecord.TryGetValue(key, out var existingLogUtc) || logUtc > existingLogUtc)
                    {
                        conflictState.PendingLogsByRecord[key] = logUtc;
                    }
                }
            }
        }

        if (!isRecoveryPass)
        {
            try
            {
                recoveredRecordsByTable = await FetchMissingDsmChildrenForRecoveryAsync(
                    context, settings, localToGuid, conflictState, touchedDsmEntryGuids, fetchedGuidsByTableThisCycle).ConfigureAwait(false);
                if (recoveredRecordsByTable.Count > 0)
                {
                    isRecoveryPass = true;
                    continue;
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "DSM child completeness recovery check failed; will retry on next cycle.");
            }
        }
        break;
        }

        // Targeted, idempotent backfill ONLY when evidence shows a local PaymentCollection has all zeros
        // while its parent DsmEntry has saved TotalCollection/TotalInDirect > 0. Never overwrites non-zero values.
        try
        {
            if (await BackfillZeroHistoricalPaymentCollectionsAsync(context, settings, localToGuid))
            {
                operationalDataChanged = true;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Targeted historical PaymentCollections backfill failed; will retry on next cycle.");
        }

        // Raise UI refresh notifications ONLY after all operational tables in the pull cycle are persisted.
        if (operationalDataChanged || configOrProfileDsmChanged)
        {
            try
            {
                FuelPro.Core.Services.DsmEntryService.RaiseDsmEntryChanged();
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Error in DsmEntryChanged subscriber after pull");
            }
        }

        if (pettyCashChanged)
        {
            try { FuelPro.Core.Services.DsmEntryService.RaisePettyCashChanged(); }
            catch (Exception ex) { _logger.Warning(ex, "Error in PettyCashChanged subscriber after pull"); }
        }
        if (inventoryChanged)
        {
            try { FuelPro.Core.Services.DsmEntryService.RaiseInventoryChanged(); }
            catch (Exception ex) { _logger.Warning(ex, "Error in InventoryChanged subscriber after pull"); }
        }
        if (payrollChanged)
        {
            try { FuelPro.Core.Services.DsmEntryService.RaisePayrollChanged(); }
            catch (Exception ex) { _logger.Warning(ex, "Error in PayrollChanged subscriber after pull"); }
        }
        if (debtorChanged)
        {
            try { FuelPro.Core.Services.DsmEntryService.RaiseDebtorChanged(); }
            catch (Exception ex) { _logger.Warning(ex, "Error in DebtorChanged subscriber after pull"); }
        }

        if (operationalDataChanged)
        {
            try
            {
                OperationalDataPulled?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Error in OperationalDataPulled subscriber");
            }
        }

        if (conflictState.ConflictCount > 0)
        {
            if (forcePull)
            {
                pullSucceededCompletely = false;
            }
            _logger.Warning(
                "PerformPullAsync deferred {Count} record(s) due to local change conflicts; deferred SyncGuids persisted for retry.",
                conflictState.ConflictCount);
        }

        int remainingPendingAfterPull = await GetSyncedTablesPendingCountAsync(context);
        int remainingReviewAfterPull = await context.SyncChangeLogs.AsNoTracking().CountAsync(l => !l.IsSynced && l.NeedsReview);

        // Update checkpoints: advance LastPullTime unless a table fetch/save failed (or explicit forcePull with conflicts)
        if (pullSucceededCompletely)
        {
            settings.LastPullTime = pullStartTime;
            if (remainingPendingAfterPull == 0 && remainingReviewAfterPull == 0 && string.IsNullOrWhiteSpace(_lastPushErrorMessage))
            {
                settings.LastSyncTime = pullStartTime;
            }
            await _configService.SaveSettingsAsync(settings);
        }
        else
        {
            await _configService.SaveSettingsAsync(settings);
        }

        _logger.Information(
            "Pull summary: Applied={Applied}, DeferredConflicts={Conflicts}, IsolatedDuplicates={IsolatedDuplicates}, Succeeded={Succeeded}, RemainingPending={Pending}, GlobalLastPullUtc={LastPull:o}.",
            totalAppliedRecords, conflictState.ConflictCount, conflictState.IsolatedDuplicateCount, pullSucceededCompletely, remainingPendingAfterPull, settings.LastPullTime);

        if (pullSucceededCompletely)
        {

            if (remainingPendingAfterPull == 0 && string.IsNullOrWhiteSpace(_lastPushErrorMessage))
            {
                UpdateStatus(settings.LastSyncTime, 0, true, "Synced");
            }
            else if (!string.IsNullOrWhiteSpace(_lastPushErrorMessage))
            {
                var statusPrefix = _lastPushWasConflict
                    ? $"Sync conflict ({remainingPendingAfterPull} pending)"
                    : $"Sync error ({remainingPendingAfterPull} pending)";
                UpdateStatus(settings.LastSyncTime, remainingPendingAfterPull, true, $"{statusPrefix}: {_lastPushErrorMessage}");
            }
            else
            {
                UpdateStatus(settings.LastSyncTime, remainingPendingAfterPull, true, $"Online ({remainingPendingAfterPull} pending)");
            }

            try
            {
                PullCompleted?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Error in PullCompleted subscriber");
            }
        }
        else
        {
            // Retain conservative global LastPullTime/LastSyncTime while persisting independent per-table checkpoints
            await _configService.SaveSettingsAsync(settings);
            _logger.Warning("PerformPullAsync completed with partial table failures or deferred conflicts. Global LastPullTime ({LastPullTime}) was retained while independent clean table checkpoints progressed.", settings.LastPullTime);
            int reportedPending = Math.Max(remainingPendingAfterPull, conflictState.ConflictCount);
            var msg = conflictState.ConflictCount > 0
                ? $"Sync conflict ({reportedPending} pending): preserved {conflictState.ConflictCount} local conflict(s) for retry"
                : (!string.IsNullOrWhiteSpace(_lastPushErrorMessage) && reportedPending > 0
                    ? $"{(_lastPushWasConflict ? "Sync conflict" : "Sync error")} ({reportedPending} pending): {_lastPushErrorMessage}"
                    : "Sync completed with warnings (retrying pending tables...)");
            UpdateStatus(settings.LastSyncTime, reportedPending, true, msg);
        }
    }

    /// <summary>
    /// Explicitly pushes the complete station configuration snapshot (pumps, nozzles, tanks, features, collections)
    /// directly to Supabase cloud under the active StationId.
    /// <summary>
    /// Explicitly pushes the complete station configuration snapshot (pumps, nozzles, tanks, features, collections)
    /// directly to Supabase cloud under the active StationId.
    /// </summary>
    public async Task<(bool Success, string Message)> PushStationSnapshotToCloudAsync(string? specificStationId = null)
    {
        var settings = await _configService.GetSettingsAsync();
        if (string.IsNullOrEmpty(settings.SupabaseUrl) || string.IsNullOrEmpty(settings.SupabaseApiKey))
        {
            _logger.Warning("Cannot push station snapshot: Supabase URL or API Key is missing.");
            return (false, "Supabase URL or API Key is not configured. Please enter credentials in Cloud Config.");
        }

        var stationId = !string.IsNullOrWhiteSpace(specificStationId) ? specificStationId.Trim() : settings.StationId.Trim();
        if (string.IsNullOrWhiteSpace(stationId))
        {
            _logger.Warning("Cannot push station snapshot: StationId is empty.");
            return (false, "Station ID is empty. Please set a Station ID.");
        }

        // Multi-Computer Security Guard: Check device authorization before pushing station snapshot
        if (settings.MultiComputerEnabled && _pairingService != null && !string.IsNullOrEmpty(settings.MachineId))
        {
            var (isAuthorized, reason) = await _pairingService.CheckDeviceAuthorizationAsync(stationId, settings.MachineId);
            if (!isAuthorized)
            {
                _logger.Warning("PushStationSnapshotToCloudAsync aborted: Workstation {MachineId} authorization is revoked: {Reason}", settings.MachineId, reason);
                return (false, $"Workstation authorization revoked: {reason}");
            }
        }

        try
        {
            _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

            var localSetting = await context.Settings
                .OrderBy(s => s.SettingId)
                .FirstOrDefaultAsync();
            if (localSetting == null)
            {
                localSetting = new Setting();
                context.Settings.Add(localSetting);
            }

            // 1. Storage Tanks
            var allTanks = await context.TankDefinitions.ToListAsync();
            foreach (var t in allTanks)
            {
                t.Rate = localSetting.GetRateFor(t.TankName, localSetting.GetRateFor(t.FuelType, 0.0));
            }
            localSetting.TankDefinitionsJson = JsonConvert.SerializeObject(allTanks);

            // 2. Pump Mappings
            var allMappings = await context.PumpMappings.ToListAsync();
            localSetting.PumpMappingsJson = JsonConvert.SerializeObject(allMappings);

            // 3. Collection Types
            var allCollections = await context.CollectionTypes.ToListAsync();
            localSetting.CollectionTypesJson = JsonConvert.SerializeObject(allCollections);

            // 4. Feature Settings
            var allFeatures = await context.AppFeatureSettings.ToListAsync();
            localSetting.AppFeatureSettingsJson = JsonConvert.SerializeObject(allFeatures);

            // 5. Pump Connection Rules
            var metaRules = await context.AppMeta.AsNoTracking().FirstOrDefaultAsync(m => m.Key == "Station.PumpConnectionRules").ConfigureAwait(false);
            if (metaRules != null && !string.IsNullOrWhiteSpace(metaRules.Value))
            {
                localSetting.PumpConnectionRulesJson = metaRules.Value;
            }

            var snapshotUtc = DateTime.UtcNow;
            var snapshotLocal = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(snapshotUtc, TimeZoneInfo.Local), DateTimeKind.Unspecified);
            localSetting.LastUpdated = snapshotLocal;

            await context.SaveChangesAsync().ConfigureAwait(false);

            if (localSetting.SettingId <= 0)
            {
                _logger.Error("Cannot push station snapshot: persisted Settings record has invalid SettingId={SettingId} for station {StationId}.",
                    localSetting.SettingId, stationId);
                return (false, "Local Settings record could not be persisted cleanly before cloud sync.");
            }

            var encodedStationId = Uri.EscapeDataString(stationId);

            // Load existing local SyncIdMappings for Settings up-front so remote selection and
            // reconciliation never violate UNIQUE(TableName, RemoteGuid) or steal ownership.
            var localSettingsMappings = await context.SyncIdMappings
                .Where(m => m.TableName == "Settings")
                .OrderBy(m => m.Id)
                .ToListAsync();
            var settingsLogsForPush = await context.SyncChangeLogs
                .AsNoTracking()
                .Where(l => l.TableName == "Settings" && l.RecordId == localSetting.SettingId)
                .ToListAsync();
            var existingMappingForLocal = SelectStationScopedSettingsMapping(
                localSettingsMappings, localSetting.SettingId, stationId, settingsLogsForPush);
            var mappingByRemoteGuid = new Dictionary<string, SyncIdMapping>(StringComparer.OrdinalIgnoreCase);
            foreach (var mapping in localSettingsMappings)
            {
                if (!string.IsNullOrWhiteSpace(mapping.RemoteGuid) && !mappingByRemoteGuid.ContainsKey(mapping.RemoteGuid.Trim()))
                {
                    mappingByRemoteGuid[mapping.RemoteGuid.Trim()] = mapping;
                }
            }

            // Deterministically inspect remote Settings rows for this station (ordered newest-first)
            string? remoteSyncGuid = null;
            int? remoteLocalId = null;
            int? remoteSettingId = null;
            try
            {
                var checkResp = await _httpClient.SendRequestAsync(HttpMethod.Get, $"Settings?station_id=eq.{encodedStationId}&order=updated_at.desc&limit=10");
                if (!checkResp.IsSuccessStatusCode)
                {
                    checkResp = await _httpClient.SendRequestAsync(HttpMethod.Get, $"Settings?StationId=eq.{encodedStationId}&order=updated_at.desc&limit=10");
                }
                if (checkResp.IsSuccessStatusCode)
                {
                    var checkJson = await checkResp.Content.ReadAsStringAsync();
                    var checkList = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(checkJson);
                    var selectedRemoteRow = SelectDeterministicRemoteSettingsRow(
                        checkList,
                        existingMappingForLocal?.RemoteGuid,
                        mappingByRemoteGuid,
                        out int remoteCandidateCount);

                    if (remoteCandidateCount > 1)
                    {
                        _logger.Warning(
                            "Multiple remote Settings records ({Count}) found in Supabase for station {StationId}. Selecting deterministic target without merging or deleting records.",
                            remoteCandidateCount, stationId);
                    }

                    if (selectedRemoteRow != null)
                    {
                        if (TryGetDictValue(selectedRemoteRow, "SyncGuid", out var sgVal) && sgVal != null && !string.IsNullOrWhiteSpace(sgVal.ToString()))
                        {
                            remoteSyncGuid = sgVal.ToString()!.Trim();
                        }
                        if (TryGetDictValue(selectedRemoteRow, "local_id", out var lidVal) && lidVal != null && int.TryParse(lidVal.ToString(), out var parsedLocalId) && parsedLocalId > 0)
                        {
                            remoteLocalId = parsedLocalId;
                        }
                        if (TryGetDictValue(selectedRemoteRow, "SettingId", out var sidVal) && sidVal != null && int.TryParse(sidVal.ToString(), out var parsedSettingId) && parsedSettingId > 0)
                        {
                            remoteSettingId = parsedSettingId;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Could not pre-fetch existing Settings row from Supabase for station {StationId}", stationId);
            }

            string targetSyncGuid;
            SyncIdMapping? remoteOwnerMapping = null;
            if (!string.IsNullOrEmpty(remoteSyncGuid))
            {
                targetSyncGuid = remoteSyncGuid;
                if (mappingByRemoteGuid.TryGetValue(targetSyncGuid, out remoteOwnerMapping))
                {
                    // Preserve existing (TableName, RemoteGuid) ownership — never overwrite or steal another LocalId's mapping
                    if (remoteOwnerMapping.LocalId != localSetting.SettingId)
                    {
                        _logger.Warning(
                            "Remote Settings SyncGuid {SyncGuid} for station {StationId} is already mapped to LocalId={OwnerLocalId} (pushing from LocalId={CurrentLocalId}). Preserving existing SyncIdMapping ownership.",
                            targetSyncGuid, stationId, remoteOwnerMapping.LocalId, localSetting.SettingId);
                    }
                }
                else if (existingMappingForLocal == null)
                {
                    context.SyncIdMappings.Add(new SyncIdMapping
                    {
                        TableName = "Settings",
                        LocalId = localSetting.SettingId,
                        RemoteGuid = targetSyncGuid,
                        StationId = stationId
                    });
                    await context.SaveChangesAsync();
                }
                else if (!string.Equals(existingMappingForLocal.RemoteGuid, targetSyncGuid, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Information("Reconciling local Settings SyncIdMapping from {OldGuid} to established remote SyncGuid {NewGuid} for station {StationId}",
                        existingMappingForLocal.RemoteGuid, targetSyncGuid, stationId);
                    existingMappingForLocal.RemoteGuid = targetSyncGuid;
                    if (string.IsNullOrWhiteSpace(existingMappingForLocal.StationId))
                    {
                        existingMappingForLocal.StationId = stationId;
                    }
                    await context.SaveChangesAsync();
                }
            }
            else if (existingMappingForLocal != null && !string.IsNullOrEmpty(existingMappingForLocal.RemoteGuid))
            {
                targetSyncGuid = existingMappingForLocal.RemoteGuid;
            }
            else
            {
                targetSyncGuid = Guid.NewGuid().ToString();
                while (mappingByRemoteGuid.ContainsKey(targetSyncGuid))
                {
                    targetSyncGuid = Guid.NewGuid().ToString();
                }
                context.SyncIdMappings.Add(new SyncIdMapping
                {
                    TableName = "Settings",
                    LocalId = localSetting.SettingId,
                    RemoteGuid = targetSyncGuid,
                    StationId = stationId
                });
                await context.SaveChangesAsync();
            }

            // Preserve established remote local_id / SettingId when found, otherwise the owning mapping's LocalId or persisted local SettingId
            int fallbackLocalId = remoteOwnerMapping != null && remoteOwnerMapping.LocalId > 0
                ? remoteOwnerMapping.LocalId
                : localSetting.SettingId;
            int targetLocalId = remoteLocalId ?? fallbackLocalId;
            int targetSettingId = remoteSettingId ?? fallbackLocalId;

            // Determine authoritative Speed rate strictly from Speed configuration (never fallback to MsIRate/MsIIRate, and never alias from XP95 or Power)
            double? authoritativeSpeedRate = null;
            if (localSetting.FuelRates.TryGetValue("Speed", out var sRate) && sRate > 0)
                authoritativeSpeedRate = sRate;
            else if (localSetting.FuelRates.TryGetValue("SPEED", out var sRate2) && sRate2 > 0)
                authoritativeSpeedRate = sRate2;
            else if (localSetting.FuelRates.TryGetValue("Speed - 20KL", out var sTankRate) && sTankRate > 0)
                authoritativeSpeedRate = sTankRate;
            else if (localSetting.FuelRates.TryGetValue("SPEED - 20KL", out var sTankRate2) && sTankRate2 > 0)
                authoritativeSpeedRate = sTankRate2;
            else
            {
                var sVal = localSetting.GetRateFor("SPEED", 0.0);
                if (sVal > 0) authoritativeSpeedRate = sVal;
            }

            // Prepare Payload for Supabase Settings table (always includes required NOT NULL identity columns)
            var lastUpdatedValue = localSetting.LastUpdated == default ? snapshotLocal : localSetting.LastUpdated;
            var stationDisplayName = string.IsNullOrWhiteSpace(localSetting.PumpStationName) ? "Fuel Station" : localSetting.PumpStationName;
            var payload = new Dictionary<string, object?>
            {
                ["SyncGuid"] = targetSyncGuid,
                ["station_id"] = stationId,
                ["local_id"] = targetLocalId,
                ["machine_id"] = settings.MachineId,
                ["SettingId"] = targetSettingId,
                ["PumpStationName"] = stationDisplayName,
                ["StationName"] = stationDisplayName,
                ["Shift1Manager"] = localSetting.Shift1Manager,
                ["Shift2Manager"] = localSetting.Shift2Manager,
                ["Shift3Manager"] = localSetting.Shift3Manager,
                ["StationSubtitle"] = localSetting.StationSubtitle,
                ["StationAddress"] = localSetting.StationAddress,
                ["StationContact"] = localSetting.StationContact,
                ["OilCompany"] = localSetting.OilCompany,
                ["CustomLogoPath"] = localSetting.CustomLogoPath,
                ["LastUpdated"] = SyncTimestampHelper.FormatUtcIso(lastUpdatedValue),
                ["PumpMappingsJson"] = localSetting.PumpMappingsJson,
                ["PumpConnectionRulesJson"] = localSetting.PumpConnectionRulesJson,
                ["TankDefinitionsJson"] = localSetting.TankDefinitionsJson,
                ["CollectionTypesJson"] = localSetting.CollectionTypesJson,
                ["AppFeatureSettingsJson"] = localSetting.AppFeatureSettingsJson,
                ["FuelRatesJson"] = localSetting.FuelRatesJson,
                ["fuel_rates_json"] = localSetting.FuelRatesJson,
                ["HsdRate"] = localSetting.HsdRate,
                ["hsd_rate"] = localSetting.HsdRate,
                ["MsIRate"] = localSetting.MsIRate,
                ["ms_i_rate"] = localSetting.MsIRate,
                ["MsIIRate"] = localSetting.MsIIRate,
                ["ms_ii_rate"] = localSetting.MsIIRate,
                ["SpeedRate"] = authoritativeSpeedRate,
                ["speed_rate"] = authoritativeSpeedRate,
                ["CngRate"] = localSetting.CngRate,
                ["cng_rate"] = localSetting.CngRate,
                ["updated_at"] = snapshotUtc.ToString("o")
            };

            StripKnownMissingColumns("Settings", payload);
            bool managerFieldsOmitted = !payload.ContainsKey("Shift1Manager")
                                        || !payload.ContainsKey("Shift2Manager")
                                        || !payload.ContainsKey("Shift3Manager");

            var json = JsonConvert.SerializeObject(payload);
            var response = await _httpClient.SendRequestAsync(HttpMethod.Post, "Settings", json, isUpsert: true, onConflict: "SyncGuid");

            // Auto-strip missing column retry loop (e.g. PGRST204: Could not find the 'xyz' column)
            while (!response.IsSuccessStatusCode && response.StatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                var errorStr = await response.Content.ReadAsStringAsync();
                var colMatch = System.Text.RegularExpressions.Regex.Match(errorStr, @"Could not find the '([^']+)' column");
                if (colMatch.Success)
                {
                    var missingCol = colMatch.Groups[1].Value;
                    RecordKnownMissingColumn("Settings", missingCol);
                    if (string.Equals(missingCol, "Shift1Manager", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(missingCol, "Shift2Manager", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(missingCol, "Shift3Manager", StringComparison.OrdinalIgnoreCase))
                    {
                        managerFieldsOmitted = true;
                    }
                    _logger.Warning("Supabase Settings table is missing column '{Col}'. Stripping and retrying push...", missingCol);
                    payload.Remove(missingCol);
                    json = JsonConvert.SerializeObject(payload);
                    response = await _httpClient.SendRequestAsync(HttpMethod.Post, "Settings", json, isUpsert: true, onConflict: "SyncGuid");
                }
                else
                {
                    break;
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                _logger.Warning("PushStationSnapshotToCloudAsync failed with on_conflict=SyncGuid: {Error}. Retrying with station_id onConflict...", error);
                response = await _httpClient.SendRequestAsync(HttpMethod.Post, "Settings", json, isUpsert: true, onConflict: "station_id");
            }

            bool patchUpdatedAnyRow = false;
            if (!response.IsSuccessStatusCode)
            {
                _logger.Warning("PushStationSnapshotToCloudAsync retrying via direct PATCH Settings?station_id=eq.{StationId}...", stationId);
                var patchResponse = await _httpClient.SendRequestAsync(HttpMethod.Patch, $"Settings?station_id=eq.{encodedStationId}", json, returnRepresentation: true);
                if (!patchResponse.IsSuccessStatusCode)
                {
                    patchResponse = await _httpClient.SendRequestAsync(HttpMethod.Patch, $"Settings?StationId=eq.{encodedStationId}", json, returnRepresentation: true);
                }

                if (patchResponse.IsSuccessStatusCode)
                {
                    var patchBody = await patchResponse.Content.ReadAsStringAsync();
                    patchUpdatedAnyRow = DidPatchUpdateRows(patchBody);
                    if (patchUpdatedAnyRow)
                    {
                        response = patchResponse;
                    }
                    else
                    {
                        _logger.Warning("PushStationSnapshotToCloudAsync PATCH returned success with 0 updated rows for station {StationId}. Falling through to insert.", stationId);
                    }
                }
                else
                {
                    response = patchResponse;
                }
            }

            if (!response.IsSuccessStatusCode && !patchUpdatedAnyRow)
            {
                _logger.Warning("PushStationSnapshotToCloudAsync retrying via plain POST Settings...");
                response = await _httpClient.SendRequestAsync(HttpMethod.Post, "Settings", json, isUpsert: false);
            }

            if (response.IsSuccessStatusCode)
            {
                // Mark Settings change logs covered by this confirmed snapshot push as synced so
                // background push does not re-push stale Settings updates against the snapshot just written.
                var pendingSettingsLogs = await context.SyncChangeLogs
                    .Where(l => l.TableName == "Settings"
                                && l.RecordId == localSetting.SettingId
                                && !l.IsSynced)
                    .ToListAsync()
                    .ConfigureAwait(false);
                var stationMatches = pendingSettingsLogs
                    .Where(l => string.IsNullOrWhiteSpace(l.StationId)
                                || string.Equals(l.StationId.Trim(), stationId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (stationMatches.Count > 0 && !managerFieldsOmitted)
                {
                    var syncedAt = DateTime.Now;
                    foreach (var log in stationMatches)
                    {
                        log.IsSynced = true;
                        log.SyncedAt = syncedAt;
                        log.RecordGuid = targetSyncGuid;
                    }
                    await context.SaveChangesAsync().ConfigureAwait(false);
                    _deferredConflictCooldowns.TryRemove(("Settings", localSetting.SettingId), out _);
                    _lastPushErrorsByTable.TryRemove("Settings", out _);
                    RefreshPushErrorSummary();
                }
                else if (managerFieldsOmitted)
                {
                    _logger.Warning("PushStationSnapshotToCloudAsync for station {StationId} omitted manager fields because the cloud Settings schema lacks them; keeping local Settings change logs pending.", stationId);
                }

                _logger.Information("Successfully pushed complete Station Snapshot to Supabase for station {StationId}", stationId);
                // Also trigger full force sync to push any individual changed rows
                _ = ForceSyncSafeAsync();
                return (true, $"Station layout and configuration successfully saved to Cloud for Station '{stationId}'.");
            }
            else
            {
                var err = await response.Content.ReadAsStringAsync();
                _logger.Error("Failed to push station snapshot to Supabase: {Error}", err);
                return (false, $"Supabase push failed (HTTP {response.StatusCode}): {err}");
            }
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception in PushStationSnapshotToCloudAsync");
            return (false, $"Exception during cloud push: {ex.Message}");
        }
    }

    /// <summary>
    /// Explicitly queries Supabase for the station snapshot for the active StationId,
    /// merges the pump mappings, tanks, collection types, and feature toggles into local SQLite,
    /// cleans up obsolete seed defaults, re-initializes memory caches, and notifies UI.
    /// </summary>
    public async Task<(bool Success, string Message)> PullStationSnapshotFromCloudAsync(string? specificStationId = null)
    {
        var settings = await _configService.GetSettingsAsync();
        if (string.IsNullOrEmpty(settings.SupabaseUrl) || string.IsNullOrEmpty(settings.SupabaseApiKey))
        {
            _logger.Warning("Cannot pull station snapshot: Supabase URL or API Key is missing.");
            return (false, "Supabase URL or API Key is not configured. Please enter credentials in Cloud Config.");
        }

        var stationId = !string.IsNullOrWhiteSpace(specificStationId) ? specificStationId.Trim() : settings.StationId.Trim();
        if (string.IsNullOrWhiteSpace(stationId))
        {
            _logger.Warning("Cannot pull station snapshot: StationId is empty.");
            return (false, "Station ID is empty. Please set a Station ID.");
        }

        try
        {
            _httpClient.Configure(settings.SupabaseUrl, settings.SupabaseApiKey);

            _logger.Information("Pulling station snapshot from Supabase for Station {StationId}...", stationId);
            var encodedStationId = Uri.EscapeDataString(stationId);
            var response = await _httpClient.SendRequestAsync(HttpMethod.Get, $"Settings?station_id=eq.{encodedStationId}&order=updated_at.desc&limit=1");
            if (!response.IsSuccessStatusCode)
            {
                response = await _httpClient.SendRequestAsync(HttpMethod.Get, $"Settings?StationId=eq.{encodedStationId}&order=updated_at.desc&limit=1");
            }

            if (!response.IsSuccessStatusCode)
            {
                var err = await response.Content.ReadAsStringAsync();
                _logger.Warning("Failed to pull Settings for station {StationId}: {Error}", stationId, err);
                return (false, $"Failed to query Supabase (HTTP {response.StatusCode}): {err}");
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var rawList = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
            if (rawList == null || rawList.Count == 0)
            {
                _logger.Warning("No Settings snapshot found in Supabase for station {StationId}", stationId);
                return (false, $"No cloud snapshot found in Supabase for Station ID '{stationId}'. Please click 'Save Preset to Cloud' or 'Push to Cloud' on the configuration machine first.");
            }

            var dict = new Dictionary<string, object?>(rawList[0], StringComparer.OrdinalIgnoreCase);

            using var scope = _serviceProvider.CreateScope();
            using var context = scope.ServiceProvider.GetRequiredService<FuelProDbContext>();

            // Protect newer pending local Settings changes from being overwritten by an older remote cloud snapshot
            var remoteSnapshotUtc = TryParseRemoteUpdatedAtUtc(dict);
            var existingSettingCheck = await context.Settings
                .AsNoTracking()
                .OrderBy(s => s.SettingId)
                .FirstOrDefaultAsync()
                .ConfigureAwait(false);
            if (existingSettingCheck != null)
            {
                var pendingSettingsLogs = await context.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => l.TableName == "Settings" && l.RecordId == existingSettingCheck.SettingId && !l.IsSynced)
                    .OrderByDescending(l => l.Id)
                    .ToListAsync()
                    .ConfigureAwait(false);
                var localAuthorityUtc = existingSettingCheck.LastUpdated != default
                    ? SyncTimestampHelper.ToUtcDateTime(existingSettingCheck.LastUpdated, SyncTimestampSemantics.LocalInstant)
                    : (DateTime?)null;
                if (pendingSettingsLogs.Count > 0)
                {
                    var latestPendingUtc = SyncTimestampHelper.ToUtcDateTime(pendingSettingsLogs[0].CreatedAt, SyncTimestampSemantics.LocalInstant);
                    var effectiveLocalUtc = localAuthorityUtc.HasValue && localAuthorityUtc.Value > latestPendingUtc
                        ? localAuthorityUtc.Value
                        : latestPendingUtc;
                    if (remoteSnapshotUtc.HasValue && remoteSnapshotUtc.Value < effectiveLocalUtc.AddSeconds(-2))
                    {
                        _logger.Warning(
                            "PullStationSnapshotFromCloudAsync preserved newer pending local Settings (LocalUtc={LocalUtc:o}, RemoteUtc={RemoteUtc:o}).",
                            effectiveLocalUtc, remoteSnapshotUtc);
                        return (false, "Preserved newer pending local Settings changes instead of overwriting with older remote snapshot.");
                    }
                }
                else if (remoteSnapshotUtc.HasValue && localAuthorityUtc.HasValue && remoteSnapshotUtc.Value < localAuthorityUtc.Value.AddSeconds(-2))
                {
                    _logger.Warning(
                        "PullStationSnapshotFromCloudAsync skipped older remote Settings snapshot (LocalUtc={LocalUtc:o}, RemoteUtc={RemoteUtc:o}).",
                        localAuthorityUtc, remoteSnapshotUtc);
                    return (false, "Local Settings are newer than the remote snapshot; skipped overwrite.");
                }
            }

            FuelProDbContext.BypassTracking = true;
            try
            {
                var localSetting = await context.Settings
                    .OrderBy(s => s.SettingId)
                    .FirstOrDefaultAsync()
                    .ConfigureAwait(false);
                if (localSetting == null)
                {
                    localSetting = new Setting();
                    context.Settings.Add(localSetting);
                }

                if (TryGetDictValue(dict, "StationName", out var snVal) && snVal != null)
                    localSetting.PumpStationName = snVal.ToString()!;
                else if (TryGetDictValue(dict, "PumpStationName", out var psnVal) && psnVal != null)
                    localSetting.PumpStationName = psnVal.ToString()!;

                if (TryGetDictValue(dict, "Shift1Manager", out var s1MgrVal) && s1MgrVal != null)
                    localSetting.Shift1Manager = s1MgrVal.ToString();
                if (TryGetDictValue(dict, "Shift2Manager", out var s2MgrVal) && s2MgrVal != null)
                    localSetting.Shift2Manager = s2MgrVal.ToString();
                if (TryGetDictValue(dict, "Shift3Manager", out var s3MgrVal) && s3MgrVal != null)
                    localSetting.Shift3Manager = s3MgrVal.ToString();
                if (TryGetDictValue(dict, "StationSubtitle", out var subVal) && subVal != null)
                    localSetting.StationSubtitle = subVal.ToString();
                if (TryGetDictValue(dict, "StationAddress", out var addrVal) && addrVal != null)
                    localSetting.StationAddress = addrVal.ToString();
                if (TryGetDictValue(dict, "StationContact", out var contactVal) && contactVal != null)
                    localSetting.StationContact = contactVal.ToString();
                if (TryGetDictValue(dict, "OilCompany", out var oilCoVal) && oilCoVal != null && !string.IsNullOrWhiteSpace(oilCoVal.ToString()))
                    localSetting.OilCompany = oilCoVal.ToString()!;
                if (TryGetDictValue(dict, "CustomLogoPath", out var logoVal) && logoVal != null)
                    localSetting.CustomLogoPath = logoVal.ToString();

                bool hasRemoteLastUpdated = TryGetDictValue(dict, "LastUpdated", out var rawLastUpdatedVal) && rawLastUpdatedVal != null;
                bool hasRemoteUpdatedAt = TryGetDictValue(dict, "updated_at", out var remoteUpdatedAtVal) && remoteUpdatedAtVal != null;
                if (hasRemoteLastUpdated || hasRemoteUpdatedAt)
                {
                    localSetting.LastUpdated = SyncTimestampHelper.ParseSettingsLastUpdatedForPull(
                        hasRemoteLastUpdated ? rawLastUpdatedVal : null,
                        hasRemoteUpdatedAt ? remoteUpdatedAtVal : null);
                }

                // Persist localSetting early if new so its SettingId can be mapped cleanly to remote SyncGuid
                if (localSetting.SettingId == 0)
                {
                    await context.SaveChangesAsync().ConfigureAwait(false);
                }

            if (TryGetDictValue(dict, "SyncGuid", out var pulledSgVal) && pulledSgVal != null && !string.IsNullOrWhiteSpace(pulledSgVal.ToString()))
            {
                var pulledGuid = pulledSgVal.ToString()!.Trim();
                var allSettingsMaps = await context.SyncIdMappings
                    .Where(m => m.TableName == "Settings")
                    .OrderBy(m => m.Id)
                    .ToListAsync();
                var existingGuidOwner = allSettingsMaps
                    .FirstOrDefault(m => string.Equals(m.RemoteGuid, pulledGuid, StringComparison.OrdinalIgnoreCase));

                if (existingGuidOwner == null)
                {
                    var settingsLogsForPull = await context.SyncChangeLogs
                        .AsNoTracking()
                        .Where(l => l.TableName == "Settings" && l.RecordId == localSetting.SettingId)
                        .ToListAsync();
                    var existingSettingMap = SelectStationScopedSettingsMapping(
                        allSettingsMaps, localSetting.SettingId, stationId, settingsLogsForPull);
                    if (existingSettingMap == null)
                    {
                        context.SyncIdMappings.Add(new SyncIdMapping
                        {
                            TableName = "Settings",
                            LocalId = localSetting.SettingId,
                            RemoteGuid = pulledGuid,
                            StationId = stationId
                        });
                    }
                    else if (!string.Equals(existingSettingMap.RemoteGuid, pulledGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        existingSettingMap.RemoteGuid = pulledGuid;
                        if (string.IsNullOrWhiteSpace(existingSettingMap.StationId))
                        {
                            existingSettingMap.StationId = stationId;
                        }
                    }
                }
                else if (existingGuidOwner.LocalId != localSetting.SettingId)
                {
                    _logger.Warning(
                        "PullStationSnapshotFromCloudAsync preserved existing SyncIdMapping ownership (LocalId={OwnerLocalId}) for remote Settings SyncGuid {SyncGuid}.",
                        existingGuidOwner.LocalId, pulledGuid);
                }
            }

            // 1. Tanks
            if (TryGetDictValue(dict, "TankDefinitionsJson", out var tanksJsonObj) && tanksJsonObj != null)
            {
                var tanksJson = tanksJsonObj.ToString();
                if (!string.IsNullOrWhiteSpace(tanksJson))
                {
                    localSetting.TankDefinitionsJson = tanksJson;
                    var tanks = JsonConvert.DeserializeObject<List<TankDefinition>>(tanksJson);
                    if (tanks != null && tanks.Count > 0)
                    {
                        var existingTanks = await context.TankDefinitions.ToListAsync();
                        var processedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var t in tanks)
                        {
                            var existingTank = existingTanks.FirstOrDefault(x => string.Equals(x.TankName, t.TankName, StringComparison.OrdinalIgnoreCase));
                            if (existingTank != null)
                            {
                                existingTank.CapacityKL = t.CapacityKL;
                                existingTank.FuelType = t.FuelType;
                                existingTank.IsActive = t.IsActive;
                                existingTank.HasTesting = t.HasTesting;
                                processedNames.Add(existingTank.TankName);
                            }
                            else
                            {
                                context.TankDefinitions.Add(new TankDefinition
                                {
                                    TankName = t.TankName,
                                    CapacityKL = t.CapacityKL,
                                    FuelType = t.FuelType,
                                    IsActive = t.IsActive,
                                    HasTesting = t.HasTesting,
                                    CreatedAt = DateTime.Now
                                });
                                processedNames.Add(t.TankName);
                            }
                        }

                        foreach (var existing in existingTanks)
                        {
                            if (!processedNames.Contains(existing.TankName))
                            {
                                context.TankDefinitions.Remove(existing);
                            }
                        }
                    }
                }
            }

            // 2. Collection Types (preserve shift enable flags & OTP configuration)
            if (TryGetDictValue(dict, "CollectionTypesJson", out var ctJsonObj) && ctJsonObj != null)
            {
                var ctJson = ctJsonObj.ToString();
                if (!string.IsNullOrWhiteSpace(ctJson))
                {
                    localSetting.CollectionTypesJson = ctJson;
                    await SyncCollectionTypesFromJsonAsync(context, ctJson, removeMissingNonSystem: false);
                }
            }

            // 3. Feature Settings
            if (TryGetDictValue(dict, "AppFeatureSettingsJson", out var featJsonObj) && featJsonObj != null)
            {
                var featJson = featJsonObj.ToString();
                if (!string.IsNullOrWhiteSpace(featJson))
                {
                    localSetting.AppFeatureSettingsJson = featJson;
                    var features = JsonConvert.DeserializeObject<List<AppFeatureSetting>>(featJson);
                    if (features != null && features.Count > 0)
                    {
                        foreach (var feat in features)
                        {
                            var existingFeat = await context.AppFeatureSettings.FirstOrDefaultAsync(x => x.FeatureKey == feat.FeatureKey && x.TargetRole == feat.TargetRole);
                            if (existingFeat != null)
                            {
                                existingFeat.IsEnabled = feat.IsEnabled;
                                existingFeat.DisplayName = feat.DisplayName;
                                existingFeat.Category = feat.Category;
                                existingFeat.DisplayOrder = feat.DisplayOrder;
                                existingFeat.UpdatedAt = DateTime.Now;
                            }
                            else
                            {
                                context.AppFeatureSettings.Add(new AppFeatureSetting
                                {
                                    FeatureKey = feat.FeatureKey,
                                    TargetRole = feat.TargetRole,
                                    DisplayName = feat.DisplayName,
                                    Category = feat.Category,
                                    DisplayOrder = feat.DisplayOrder,
                                    IsEnabled = feat.IsEnabled,
                                    UpdatedAt = DateTime.Now
                                });
                            }
                        }
                    }
                }
            }

            // 4. Pump Mappings
            if (TryGetDictValue(dict, "PumpMappingsJson", out var pmJsonObj) && pmJsonObj != null)
            {
                var pmJson = pmJsonObj.ToString();
                if (!string.IsNullOrWhiteSpace(pmJson))
                {
                    localSetting.PumpMappingsJson = pmJson;
                    var dynamicPumpMappings = JsonConvert.DeserializeObject<List<PumpMapping>>(pmJson);
                    if (dynamicPumpMappings != null && dynamicPumpMappings.Count > 0)
                    {
                        var existingMappings = await context.PumpMappings.ToListAsync();
                        var processedIds = new HashSet<int>();

                        foreach (var m in dynamicPumpMappings)
                        {
                            var existing = existingMappings.FirstOrDefault(x => x.PumpId == m.PumpId && x.NozzleNumber == m.NozzleNumber && !processedIds.Contains(x.PumpMappingId));
                            if (existing == null)
                            {
                                existing = existingMappings.FirstOrDefault(x => x.NozzleNumber == m.NozzleNumber && !processedIds.Contains(x.PumpMappingId));
                            }

                            if (existing != null)
                            {
                                existing.PumpId = m.PumpId;
                                existing.NozzleNumber = m.NozzleNumber;
                                existing.FuelType = m.FuelType;
                                existing.TankName = m.TankName;
                                existing.IsActive = m.IsActive;
                                processedIds.Add(existing.PumpMappingId);
                            }
                            else
                            {
                                var newEntity = new PumpMapping
                                {
                                    PumpId = m.PumpId,
                                    NozzleNumber = m.NozzleNumber,
                                    FuelType = m.FuelType,
                                    TankName = m.TankName,
                                    IsActive = m.IsActive,
                                    CreatedAt = DateTime.Now
                                };
                                context.PumpMappings.Add(newEntity);
                                await context.SaveChangesAsync();
                                processedIds.Add(newEntity.PumpMappingId);
                            }
                        }

                        foreach (var existing in existingMappings)
                        {
                            if (!processedIds.Contains(existing.PumpMappingId))
                            {
                                context.PumpMappings.Remove(existing);
                            }
                        }
                    }
                }
            }

            // 5. Pump Connection Rules
            if (TryGetDictValue(dict, "PumpConnectionRulesJson", out var pcrJsonObj) && pcrJsonObj != null)
            {
                var pcrJson = pcrJsonObj.ToString();
                if (!string.IsNullOrWhiteSpace(pcrJson))
                {
                    localSetting.PumpConnectionRulesJson = pcrJson;
                    var meta = await context.AppMeta.FirstOrDefaultAsync(m => m.Key == "Station.PumpConnectionRules");
                    if (meta != null)
                    {
                        meta.Value = pcrJson;
                        context.Entry(meta).State = EntityState.Modified;
                    }
                    else
                    {
                        context.AppMeta.Add(new AppMeta { Key = "Station.PumpConnectionRules", Value = pcrJson });
                    }
                }
            }

            // Also check for StationLayoutPresets if present
            try
            {
                if (localSetting.PumpMappingsJson != null && localSetting.TankDefinitionsJson != null)
                {
                    var existingPreset = await context.StationLayoutPresets.FirstOrDefaultAsync(p => p.PresetCode == $"{stationId}-PRESET");
                    var presetPayload = new StationPresetData
                    {
                        PresetName = $"{stationId} Cloud Layout",
                        PresetCode = $"{stationId}-PRESET",
                        Description = $"Preset fetched from Supabase Cloud on {DateTime.Now:dd-MMM-yyyy HH:mm}",
                        Tanks = await context.TankDefinitions.Select(t => new TankPresetItem
                        {
                            TankName = t.TankName,
                            CapacityKL = t.CapacityKL,
                            FuelType = t.FuelType,
                            IsActive = t.IsActive,
                            HasTesting = t.HasTesting
                        }).ToListAsync(),
                        Pumps = (await context.PumpMappings.ToListAsync())
                            .GroupBy(p => p.PumpId)
                            .OrderBy(g => g.Key)
                            .Select(g => new PumpPresetItem
                            {
                                PumpId = g.Key,
                                Nozzles = g.OrderBy(n => n.NozzleNumber).Select(n => new NozzlePresetItem
                                {
                                    NozzleNumber = n.NozzleNumber,
                                    FuelType = n.FuelType,
                                    TankName = n.TankName
                                }).ToList()
                            }).ToList()
                    };

                    var presetJson = JsonConvert.SerializeObject(presetPayload, Formatting.Indented);
                    if (existingPreset != null)
                    {
                        existingPreset.LayoutJson = presetJson;
                        existingPreset.PumpCount = presetPayload.Pumps.Count;
                        existingPreset.NozzleCount = presetPayload.Pumps.SelectMany(p => p.Nozzles).Count();
                        existingPreset.TankCount = presetPayload.Tanks.Count;
                        existingPreset.UpdatedAt = DateTime.Now;
                    }
                    else
                    {
                        context.StationLayoutPresets.Add(new StationLayoutPreset
                        {
                            PresetCode = $"{stationId}-PRESET",
                            PresetName = $"{stationId} Cloud Layout",
                            Description = $"Preset fetched from Supabase Cloud on {DateTime.Now:dd-MMM-yyyy HH:mm}",
                            LayoutJson = presetJson,
                            PumpCount = presetPayload.Pumps.Count,
                            NozzleCount = presetPayload.Pumps.SelectMany(p => p.Nozzles).Count(),
                            TankCount = presetPayload.Tanks.Count,
                            IsActive = true,
                            CreatedAt = DateTime.Now
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to auto-generate local preset from pulled station snapshot");
            }

                await context.SaveChangesAsync().ConfigureAwait(false);
            }
            finally
            {
                FuelProDbContext.BypassTracking = false;
            }

            // Refresh runtime state & caches
            var updatedTanks = await context.TankDefinitions.ToListAsync();
            var updatedMappings = await context.PumpMappings.ToListAsync();
            FuelPro.Core.Common.PumpConfiguration.InitializeFromDb(updatedMappings);
            FuelPro.Core.Common.PumpConfiguration.InitializeTanksFromDb(updatedTanks);
            FuelPro.Core.Services.DsmEntryService.RaiseStationConfigurationChanged();
            FuelPro.Core.Services.DsmEntryService.RaiseDsmEntryChanged();
            _serviceProvider.GetService<FuelPro.Core.Services.ICollectionTypeService>()?.NotifyCollectionTypesChanged();
            var snapshotFeatSvc = _serviceProvider.GetService<FuelPro.Core.Services.IFeatureToggleService>();
            if (snapshotFeatSvc != null)
            {
                await snapshotFeatSvc.RefreshCacheAsync().ConfigureAwait(false);
                snapshotFeatSvc.NotifyFeatureConfigurationChanged();
            }

            _logger.Information("Successfully applied complete Station Snapshot from Supabase for station {StationId}", stationId);
            return (true, $"Successfully applied station configuration from cloud for Station '{stationId}'.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Exception in PullStationSnapshotFromCloudAsync");
            return (false, $"Exception during cloud fetch: {ex.Message}");
        }
    }

    /// <summary>
    /// Matches an incoming remote DsmUser against local DsmUsers using station-aware natural-key verification.
    /// Prefers EmployeeCode with verification, checks MobileNumber/AuthUserId for consistency, and protects against ambiguity.
    /// </summary>
    private async Task<DsmUser?> MatchLocalDsmUserAsync(
        FuelProDbContext context,
        string? remoteEmpCode,
        string? remoteMobile,
        string? remoteAuthUser,
        string? remoteFullName,
        string? remoteStationId,
        string activeStationId)
    {
        // 1. Station context verification
        if (!string.IsNullOrEmpty(remoteStationId) && !string.IsNullOrEmpty(activeStationId) &&
            !string.Equals(remoteStationId, activeStationId, StringComparison.OrdinalIgnoreCase))
        {
            _logger.Warning("Refusing DsmUser natural-key match: remote station {RemoteStation} does not match active station {ActiveStation}.",
                remoteStationId, activeStationId);
            return null;
        }

        var localUsers = await context.DsmUsers.ToListAsync();
        if (localUsers.Count == 0) return null;

        DsmUser? matchedUser = null;

        // 2. Primary: Match by EmployeeCode with verification
        if (!string.IsNullOrEmpty(remoteEmpCode))
        {
            var empMatches = localUsers
                .Where(u => string.Equals(u.EmployeeCode?.Trim(), remoteEmpCode, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (empMatches.Count == 1)
            {
                var candidate = empMatches[0];
                bool mobileConflict = !string.IsNullOrEmpty(remoteMobile) && !string.IsNullOrEmpty(candidate.MobileNumber) &&
                    !string.Equals(candidate.MobileNumber.Trim(), remoteMobile, StringComparison.OrdinalIgnoreCase);
                bool authConflict = !string.IsNullOrEmpty(remoteAuthUser) && !string.IsNullOrEmpty(candidate.AuthUserId) &&
                    !string.Equals(candidate.AuthUserId.Trim(), remoteAuthUser, StringComparison.OrdinalIgnoreCase);

                if (!mobileConflict && !authConflict)
                {
                    matchedUser = candidate;
                }
                else
                {
                    _logger.Warning("DsmUsers match by EmployeeCode={EmpCode} rejected due to conflicting MobileNumber or AuthUserId. Candidate: {CandName}, Remote: {RemoteName}",
                        remoteEmpCode, candidate.FullName, remoteFullName);
                }
            }
            else if (empMatches.Count > 1)
            {
                // Disambiguate using MobileNumber, AuthUserId, or FullName
                var disambiguated = empMatches.Where(u =>
                    (!string.IsNullOrEmpty(remoteMobile) && string.Equals(u.MobileNumber?.Trim(), remoteMobile, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(remoteAuthUser) && string.Equals(u.AuthUserId?.Trim(), remoteAuthUser, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(remoteFullName) && string.Equals(u.FullName?.Trim(), remoteFullName, StringComparison.OrdinalIgnoreCase))
                ).ToList();

                if (disambiguated.Count == 1)
                {
                    matchedUser = disambiguated[0];
                }
                else
                {
                    _logger.Warning("DsmUsers match for EmployeeCode={EmpCode} is ambiguous ({Count} candidates). Skipping adoption.", remoteEmpCode, empMatches.Count);
                }
            }
        }

        // 3. Secondary: Match by MobileNumber (if not matched by EmployeeCode)
        if (matchedUser == null && !string.IsNullOrEmpty(remoteMobile))
        {
            var mobileMatches = localUsers
                .Where(u => string.Equals(u.MobileNumber?.Trim(), remoteMobile, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (mobileMatches.Count == 1)
            {
                var candidate = mobileMatches[0];
                bool authConflict = !string.IsNullOrEmpty(remoteAuthUser) && !string.IsNullOrEmpty(candidate.AuthUserId) &&
                    !string.Equals(candidate.AuthUserId.Trim(), remoteAuthUser, StringComparison.OrdinalIgnoreCase);

                if (!authConflict)
                {
                    matchedUser = candidate;
                }
            }
        }

        // 4. Tertiary: Match by AuthUserId (if not matched yet)
        if (matchedUser == null && !string.IsNullOrEmpty(remoteAuthUser))
        {
            var authMatches = localUsers
                .Where(u => string.Equals(u.AuthUserId?.Trim(), remoteAuthUser, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (authMatches.Count == 1)
            {
                matchedUser = authMatches[0];
            }
        }

        return matchedUser;
    }

    /// <summary>
    /// On-demand pulls a referenced parent record from Supabase by its SyncGuid,
    /// inserting it into the local database and registering its local ID.
    /// </summary>
    private async Task<int?> FetchAndImportMissingParentAsync(
        FuelProDbContext context,
        Dictionary<string, Dictionary<string, int>> guidToLocal,
        string parentTableName,
        string parentGuid,
        SyncSettings settings)
    {
        try
        {
            var parentEntityType = context.Model.GetEntityTypes().FirstOrDefault(t => t.GetTableName() == parentTableName);
            if (parentEntityType == null) return null;
            var pkProp = parentEntityType.FindPrimaryKey()?.Properties.FirstOrDefault();
            if (pkProp == null) return null;

            var parentStationTrim = (settings.StationId ?? string.Empty).Trim();
            bool parentTombstoned = await context.SyncTombstones.AnyAsync(t =>
                t.TableName == parentTableName
                && t.RecordGuid == parentGuid
                && (string.IsNullOrEmpty(parentStationTrim) || string.IsNullOrEmpty(t.StationId) || t.StationId == parentStationTrim));
            if (parentTombstoned)
            {
                _logger.Information("Skipping on-demand import of tombstoned parent {ParentTable} SyncGuid={Guid}.", parentTableName, parentGuid);
                return null;
            }

            _logger.Information("On-demand pulling missing parent {ParentTable} with SyncGuid={Guid}...", parentTableName, parentGuid);
            Dictionary<string, object?>? pDict;
            if (parentTableName == "Shifts")
            {
                pDict = await ShiftParentStationScope.FetchAsync(
                    parentGuid,
                    settings.StationId,
                    async endpoint => await _httpClient.SendRequestAsync(HttpMethod.Get, endpoint));
                if (pDict == null)
                {
                    _logger.Warning("Refusing to import Shift {Guid}: no unique remote row is confirmed for station {StationId}.", parentGuid, settings.StationId);
                    return null;
                }

                var existingShiftMapping = await context.SyncIdMappings
                    .FirstOrDefaultAsync(m => m.TableName == "Shifts" && m.RemoteGuid == parentGuid);
                if (existingShiftMapping != null)
                {
                    var mappedShift = await context.Shifts.FindAsync(existingShiftMapping.LocalId);
                    if (mappedShift == null ||
                        !TryGetDictValue(pDict, "ShiftDate", out var mappedDateValue) || mappedDateValue == null ||
                        !TryGetDictValue(pDict, "ShiftType", out var mappedTypeValue) || mappedTypeValue == null)
                    {
                        return null;
                    }

                    var remoteDate = SyncTimestampHelper.ParseBusinessDate(mappedDateValue);
                    var cycleService = new ShiftCycleService();
                    var remoteType = cycleService.NormalizeShiftType(mappedTypeValue.ToString()!);
                    var localType = cycleService.NormalizeShiftType(mappedShift.ShiftType);
                    if (mappedShift.ShiftDate.Date != remoteDate ||
                        !string.Equals(localType, remoteType, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.Warning("Refusing Shift mapping {Guid}: local shift does not match the station-scoped remote shift.", parentGuid);
                        return null;
                    }

                    if (!guidToLocal.ContainsKey(parentTableName))
                        guidToLocal[parentTableName] = new Dictionary<string, int>();
                    guidToLocal[parentTableName][parentGuid] = existingShiftMapping.LocalId;
                    return existingShiftMapping.LocalId;
                }

                if (guidToLocal.TryGetValue(parentTableName, out var knownShiftMap) &&
                    knownShiftMap.TryGetValue(parentGuid, out var knownLocalShiftId))
                {
                    var mappedShift = await context.Shifts.FindAsync(knownLocalShiftId);
                    if (mappedShift != null &&
                        TryGetDictValue(pDict, "ShiftDate", out var knownDateValue) && knownDateValue != null &&
                        TryGetDictValue(pDict, "ShiftType", out var knownTypeValue) && knownTypeValue != null)
                    {
                        var cycleService = new ShiftCycleService();
                        if (mappedShift.ShiftDate.Date == SyncTimestampHelper.ParseBusinessDate(knownDateValue) &&
                            string.Equals(
                                cycleService.NormalizeShiftType(mappedShift.ShiftType),
                                cycleService.NormalizeShiftType(knownTypeValue.ToString()!),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return knownLocalShiftId;
                        }
                    }

                    _logger.Warning("Refusing Shift mapping {Guid}: station-scoped remote row does not match the local shift.", parentGuid);
                    return null;
                }
            }
            else
            {
                var stationQuery = string.Equals(parentTableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(settings.StationId)
                    ? $"&station_id=eq.{Uri.EscapeDataString(settings.StationId.Trim())}"
                    : string.Empty;
                var response = await _httpClient.SendRequestAsync(HttpMethod.Get, $"{parentTableName}?SyncGuid=eq.{Uri.EscapeDataString(parentGuid)}{stationQuery}");
                if (!response.IsSuccessStatusCode)
                    return null;

                var json = await response.Content.ReadAsStringAsync();
                var records = JsonConvert.DeserializeObject<List<Dictionary<string, object?>>>(json, PullJsonSettings);
                if (records == null || records.Count == 0) return null;
                pDict = records[0];

                if (string.Equals(parentTableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(settings.StationId) &&
                    TryGetDictValue(pDict, "station_id", out var rowStationObj) &&
                    rowStationObj != null &&
                    !string.Equals(rowStationObj.ToString()!.Trim(), settings.StationId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Warning("Refusing to import DsmEntries parent {Guid}: belongs to station '{RemoteStation}', active station is '{ActiveStation}'.",
                        parentGuid, rowStationObj, settings.StationId);
                    return null;
                }
            }

            // DsmUsers natural-key reconciliation: check for existing local record before blind insert
            if (parentTableName == "DsmUsers")
            {
                var remoteEmpCode = TryGetDictValue(pDict, "EmployeeCode", out var ec) && ec != null ? ec.ToString()!.Trim() : null;
                var remoteMobile = TryGetDictValue(pDict, "MobileNumber", out var mn) && mn != null ? mn.ToString()!.Trim() : null;
                var remoteAuthUser = TryGetDictValue(pDict, "AuthUserId", out var au) && au != null ? au.ToString()!.Trim() : null;
                var remoteFullName = TryGetDictValue(pDict, "FullName", out var fn) && fn != null ? fn.ToString()!.Trim() : null;
                string? remoteStation = null;
                if (TryGetDictValue(pDict, "station_id", out var st1) && st1 != null) remoteStation = st1.ToString()?.Trim();
                else if (TryGetDictValue(pDict, "StationId", out var st2) && st2 != null) remoteStation = st2.ToString()?.Trim();

                var matchedLocalUser = await MatchLocalDsmUserAsync(
                    context, remoteEmpCode, remoteMobile, remoteAuthUser, remoteFullName, remoteStation, settings.StationId);

                if (matchedLocalUser != null)
                {
                    int matchedId = matchedLocalUser.DsmUserId;
                    if (!guidToLocal.ContainsKey(parentTableName))
                        guidToLocal[parentTableName] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    guidToLocal[parentTableName][parentGuid] = matchedId;

                    var existingMap = await context.SyncIdMappings
                        .FirstOrDefaultAsync(m => m.TableName == parentTableName && m.RemoteGuid == parentGuid);
                    if (existingMap == null)
                    {
                        context.SyncIdMappings.Add(new SyncIdMapping
                        {
                            TableName = parentTableName,
                            RemoteGuid = parentGuid,
                            LocalId = matchedId,
                            StationId = !string.IsNullOrWhiteSpace(settings.StationId) ? settings.StationId.Trim() : null
                        });
                        await context.SaveChangesAsync();
                    }
                    else if (existingMap.LocalId != matchedId)
                    {
                        existingMap.LocalId = matchedId;
                        await context.SaveChangesAsync();
                    }

                    _logger.Information("Resolved existing local DsmUser '{FullName}' (LocalId={Id}, EmployeeCode={EmpCode}) for remote SyncGuid={Guid}",
                        matchedLocalUser.FullName, matchedId, matchedLocalUser.EmployeeCode, parentGuid);
                    return matchedId;
                }

                // If mobile number already exists locally but was ambiguous or unverified, do not blind-insert
                if (!string.IsNullOrEmpty(remoteMobile) && await context.DsmUsers.AnyAsync(u => u.MobileNumber == remoteMobile))
                {
                    _logger.Warning("Refusing to blind-insert DsmUser for SyncGuid={Guid}: mobile number {Mobile} already exists locally but could not be unambiguously matched.", parentGuid, remoteMobile);
                    return null;
                }
            }
            else if (string.Equals(parentTableName, "Creditors", StringComparison.OrdinalIgnoreCase) &&
                     TryGetDictValue(pDict, "Name", out var cNameObj) && cNameObj != null)
            {
                string cName = cNameObj.ToString()!.Trim();
                if (!string.IsNullOrEmpty(cName))
                {
                    var matchedCreditor = context.Creditors.Local
                        .FirstOrDefault(c => string.Equals((c.Name ?? string.Empty).Trim(), cName, StringComparison.OrdinalIgnoreCase))
                        ?? await context.Creditors
                            .FirstOrDefaultAsync(c => c.Name.Trim().ToLower() == cName.ToLower());
                    if (matchedCreditor != null)
                    {
                        if (!guidToLocal.ContainsKey("Creditors"))
                            guidToLocal["Creditors"] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        guidToLocal["Creditors"][parentGuid] = matchedCreditor.CreditorId;

                        var existingCredMap = await context.SyncIdMappings
                            .FirstOrDefaultAsync(m => m.TableName == "Creditors" && m.LocalId == matchedCreditor.CreditorId);
                        if (existingCredMap == null)
                        {
                            context.SyncIdMappings.Add(new SyncIdMapping
                            {
                                TableName = "Creditors",
                                RemoteGuid = parentGuid,
                                LocalId = matchedCreditor.CreditorId,
                                StationId = !string.IsNullOrWhiteSpace(settings.StationId) ? settings.StationId.Trim() : null
                            });
                            await context.SaveChangesAsync();
                        }

                        _logger.Information("Resolved existing local Creditor '{Name}' (LocalId={Id}) for remote SyncGuid={Guid}",
                            matchedCreditor.Name, matchedCreditor.CreditorId, parentGuid);
                        return matchedCreditor.CreditorId;
                    }
                }
            }

            // Resolve grandparent FKs on the parent if needed
            if (FkConfigByTable.TryGetValue(parentTableName, out var grandParentFks))
            {
                foreach (var gpFk in grandParentFks)
                {
                    if (string.Equals(parentTableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(gpFk.FkProperty, "ReconciledToPumpId", StringComparison.OrdinalIgnoreCase))
                    {
                        var gpGuidRaw = TryGetDictValue(pDict, "ReconciledToPumpGuid", out var gpGuidObj) && gpGuidObj != null
                            ? gpGuidObj.ToString()?.Trim()
                            : null;
                        var gpIntRaw = TryGetDictValue(pDict, "ReconciledToPumpId", out var gpIntObj) && gpIntObj != null
                            ? gpIntObj.ToString()?.Trim()
                            : null;

                        if (!string.IsNullOrWhiteSpace(gpGuidRaw))
                        {
                            if (!Guid.TryParse(gpGuidRaw, out _))
                            {
                                _logger.Warning("Refusing to import parent DsmEntries {Guid}: invalid ReconciledToPumpGuid='{Raw}'.", parentGuid, gpGuidRaw);
                                return null;
                            }
                            if (string.Equals(gpGuidRaw, parentGuid, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.Warning("Refusing self-referencing parent DsmEntries SyncGuid={Guid}.", parentGuid);
                                return null;
                            }
                            int? gpCandidateId = null;
                            var gpMap = guidToLocal.GetValueOrDefault("DsmEntries");
                            if (gpMap != null && gpMap.TryGetValue(gpGuidRaw, out var gpLocalId))
                            {
                                gpCandidateId = gpLocalId;
                            }
                            else
                            {
                                var gpResolved = await FetchAndImportMissingParentAsync(context, guidToLocal, "DsmEntries", gpGuidRaw, settings);
                                if (gpResolved.HasValue)
                                    gpCandidateId = gpResolved.Value;
                                else
                                    return null;
                            }

                            int? gpLocalShiftId = TryGetDictValue(pDict, "ShiftId", out var gpLsObj) && gpLsObj != null && int.TryParse(gpLsObj.ToString(), out var gpLsInt)
                                ? gpLsInt
                                : null;
                            var gpDsmNameStr = TryGetDictValue(pDict, "DsmName", out var gpDnObj) ? gpDnObj?.ToString() : null;
                            if (!gpCandidateId.HasValue ||
                                !await ValidateResolvedPrimaryDsmEntryAsync(context, gpCandidateId.Value, gpLocalShiftId, gpDsmNameStr))
                            {
                                _logger.Warning("Refusing parent DsmEntries {Guid}: ReconciledToPumpGuid={GpGuid} resolved to mismatched/slave local DsmEntryId={GpId}.",
                                    parentGuid, gpGuidRaw, gpCandidateId);
                                return null;
                            }

                            pDict["ReconciledToPumpId"] = gpCandidateId.Value;
                        }
                        else if (!string.IsNullOrWhiteSpace(gpIntRaw) && !string.Equals(gpIntRaw, "0", StringComparison.Ordinal))
                        {
                            int? uniqueGpPrimaryId = null;
                            if (int.TryParse(gpIntRaw, out var gpLegacyInt) && gpLegacyInt > 0)
                            {
                                int? localShiftId = TryGetDictValue(pDict, "ShiftId", out var lsObj) && lsObj != null && int.TryParse(lsObj.ToString(), out var lsInt)
                                    ? lsInt
                                    : null;
                                var gpDsmName = TryGetDictValue(pDict, "DsmName", out var dnObj) ? dnObj?.ToString() : null;
                                uniqueGpPrimaryId = await ResolveUniqueLocalPrimaryDsmEntryIdAsync(context, localShiftId, gpDsmName);
                            }

                            if (!uniqueGpPrimaryId.HasValue)
                            {
                                _logger.Warning("Refusing to import parent DsmEntries {Guid}: unresolved integer-only ReconciledToPumpId='{Raw}'.", parentGuid, gpIntRaw);
                                return null;
                            }
                            pDict["ReconciledToPumpId"] = uniqueGpPrimaryId.Value;
                        }
                        else
                        {
                            pDict["ReconciledToPumpId"] = null;
                        }
                        continue;
                    }

                    if (TryGetDictValue(pDict, gpFk.FkProperty, out var gpVal) && gpVal != null)
                    {
                        var gpGuid = gpVal.ToString()!;
                        if (Guid.TryParse(gpGuid, out _))
                        {
                            if (string.Equals(gpGuid, parentGuid, StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.Warning("Refusing self-referencing parent {ParentTable} SyncGuid={Guid}.", parentTableName, parentGuid);
                                return null;
                            }
                            var gpMap = guidToLocal.GetValueOrDefault(gpFk.ReferencedTable);
                            if (gpMap != null && gpMap.TryGetValue(gpGuid, out var gpLocalId))
                            {
                                pDict[gpFk.FkProperty] = gpLocalId;
                            }
                            else
                            {
                                var gpResolved = await FetchAndImportMissingParentAsync(context, guidToLocal, gpFk.ReferencedTable, gpGuid, settings);
                                if (gpResolved.HasValue)
                                    pDict[gpFk.FkProperty] = gpResolved.Value;
                                else if (string.Equals(parentTableName, "DsmEntries", StringComparison.OrdinalIgnoreCase))
                                    return null;
                            }
                        }
                    }
                }
            }

            if (string.Equals(parentTableName, "DsmEntries", StringComparison.OrdinalIgnoreCase) &&
                TryGetDictValue(pDict, "ShiftId", out var dsmShiftObj) && dsmShiftObj != null &&
                TryGetDictValue(pDict, "PumpId", out var dsmPumpObj) && dsmPumpObj != null &&
                TryGetDictValue(pDict, "DsmName", out var dsmNameObj) && dsmNameObj != null)
            {
                int resolvedShiftId = Convert.ToInt32(dsmShiftObj);
                int resolvedPumpId = Convert.ToInt32(dsmPumpObj);
                string resolvedDsmName = dsmNameObj.ToString()!.Trim();
                bool isIncomingParentSlave = IsDsmSlavePayload(pDict);

                var existingDsm = context.DsmEntries.Local.FirstOrDefault(e =>
                        e.ShiftId == resolvedShiftId
                        && e.PumpId == resolvedPumpId
                        && e.ReconciledToPumpId.HasValue == isIncomingParentSlave
                        && string.Equals((e.DsmName ?? string.Empty).Trim(), resolvedDsmName, StringComparison.OrdinalIgnoreCase))
                    ?? await context.DsmEntries.FirstOrDefaultAsync(e =>
                        e.ShiftId == resolvedShiftId
                        && e.PumpId == resolvedPumpId
                        && (isIncomingParentSlave ? e.ReconciledToPumpId != null : e.ReconciledToPumpId == null)
                        && e.DsmName.Trim().ToLower() == resolvedDsmName.ToLower());

                if (existingDsm != null)
                {
                    var existingDsmMap = await context.SyncIdMappings
                        .FirstOrDefaultAsync(m => m.TableName == "DsmEntries" && m.LocalId == existingDsm.DsmEntryId && m.RemoteGuid != parentGuid);
                    if (existingDsmMap != null)
                    {
                        _logger.Warning("Refusing on-demand DsmEntries natural-key adoption for SyncGuid={Guid}: LocalId={LocalId} already mapped to {ExistingGuid}.",
                            parentGuid, existingDsm.DsmEntryId, existingDsmMap.RemoteGuid);
                        return null;
                    }

                    if (!guidToLocal.ContainsKey("DsmEntries"))
                        guidToLocal["DsmEntries"] = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    guidToLocal["DsmEntries"][parentGuid] = existingDsm.DsmEntryId;

                    var existingRemoteMap = await context.SyncIdMappings
                        .FirstOrDefaultAsync(m => m.TableName == "DsmEntries" && m.RemoteGuid == parentGuid);
                    if (existingRemoteMap == null)
                    {
                        context.SyncIdMappings.Add(new SyncIdMapping
                        {
                            TableName = "DsmEntries",
                            RemoteGuid = parentGuid,
                            LocalId = existingDsm.DsmEntryId,
                            StationId = !string.IsNullOrWhiteSpace(settings.StationId) ? settings.StationId.Trim() : null
                        });
                        await context.SaveChangesAsync();
                    }

                    return existingDsm.DsmEntryId;
                }
            }

            // Create entity
            var parentEntity = Activator.CreateInstance(parentEntityType.ClrType);
            if (parentEntity == null) return null;

            var entry = context.Entry(parentEntity);
            foreach (var prop in parentEntityType.GetProperties())
            {
                if (prop.IsPrimaryKey()) continue;

                if (TryGetDictValue(pDict, prop.Name, out var val))
                {
                    if (val == null)
                    {
                        var isNullable = Nullable.GetUnderlyingType(prop.ClrType) != null || !prop.ClrType.IsValueType;
                        if (isNullable) entry.Property(prop.Name).CurrentValue = null;
                    }
                    else
                    {
                        var targetType = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                        object? converted;
                        if (targetType == typeof(DateTime))
                        {
                            if (SyncTimestampHelper.IsServerUtcWithoutOffsetColumn(parentEntityType.ClrType, prop.Name))
                            {
                                TryGetDictValue(pDict, "updated_at", out var pRemoteUpdatedAt);
                                converted = SyncTimestampHelper.ParseAuthorityTimestampForPull(parentEntityType.ClrType, prop.Name, val, pRemoteUpdatedAt);
                            }
                            else
                            {
                                converted = SyncTimestampHelper.ParseForPull(parentEntityType.ClrType, prop.Name, val);
                            }
                        }
                        else if (targetType == typeof(Guid))
                            converted = Guid.Parse(val.ToString()!);
                        else if (targetType.IsEnum)
                            converted = Enum.Parse(targetType, val.ToString()!);
                        else
                            converted = Convert.ChangeType(val, targetType);
                        entry.Property(prop.Name).CurrentValue = converted;
                    }
                }
            }

            context.Add(parentEntity);
            await context.SaveChangesAsync();

            var newLocalId = (int)entry.Property(pkProp.Name).CurrentValue!;
            if (!guidToLocal.ContainsKey(parentTableName))
                guidToLocal[parentTableName] = new Dictionary<string, int>();
            guidToLocal[parentTableName][parentGuid] = newLocalId;

            context.SyncIdMappings.Add(new SyncIdMapping
            {
                TableName = parentTableName,
                RemoteGuid = parentGuid,
                LocalId = newLocalId,
                StationId = !string.IsNullOrWhiteSpace(settings.StationId) ? settings.StationId.Trim() : null
            });
            await context.SaveChangesAsync();

            _logger.Information("Successfully imported missing parent {ParentTable} (SyncGuid={Guid}) as LocalId={Id}", parentTableName, parentGuid, newLocalId);
            return newLocalId;
        }
        catch (Exception ex)
        {
            DetachPendingEntityChanges(context);
            _logger.Error(ex, "Failed to on-demand import parent {ParentTable} SyncGuid={Guid}", parentTableName, parentGuid);
            return null;
        }
    }


    // ═══════════════════════════════════════════════════════════════════
    // HELPERS
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Gets an existing SyncGuid for a record, or creates and persists a new one.
    /// Also updates the in-memory localToGuid dictionary.
    /// </summary>
    internal async Task<string> GetOrCreateSyncGuidAsync(
        FuelProDbContext context,
        Dictionary<string, Dictionary<int, string>> localToGuid,
        string tableName,
        int localId,
        SyncSettings settings)
    {
        if (!localToGuid.ContainsKey(tableName))
            localToGuid[tableName] = new Dictionary<int, string>();

        if (localToGuid[tableName].TryGetValue(localId, out var existingGuid))
            return existingGuid;

        // Check DB in case the in-memory cache is stale (station-scoped across all synced tables)
        var tableMappings = await context.SyncIdMappings
            .Where(m => m.TableName == tableName && m.LocalId == localId)
            .ToListAsync();
        var tableLogs = await context.SyncChangeLogs
            .AsNoTracking()
            .Where(l => l.TableName == tableName && l.RecordId == localId)
            .ToListAsync();
        var existing = SelectStationScopedMapping(tableMappings, tableName, localId, settings.StationId, tableLogs);
        if (existing != null && !string.IsNullOrEmpty(existing.RemoteGuid))
        {
            if (string.IsNullOrWhiteSpace(existing.StationId) && !string.IsNullOrWhiteSpace(settings.StationId))
            {
                existing.StationId = settings.StationId.Trim();
            }
            localToGuid[tableName][localId] = existing.RemoteGuid;
            return existing.RemoteGuid;
        }

        // Generate new GUID (deterministic canonical GUID for Shifts to guarantee cross-computer consistency)
        var newGuid = Guid.NewGuid().ToString();
        if (tableName == "Shifts")
        {
            var shift = await context.Shifts.FindAsync(localId);
            if (shift != null)
            {
                var normType = DeterministicGuid.NormalizeShiftType(shift.ShiftType);

                // 1. Check if ANY shift for the exact same (ShiftDate, normalized ShiftType)
                // already has a RemoteGuid in SyncIdMappings belonging to this station.
                var shiftLogs = await context.SyncChangeLogs
                    .AsNoTracking()
                    .Where(l => l.TableName == "Shifts" && !string.IsNullOrEmpty(l.StationId))
                    .ToListAsync();
                var existingSameShiftMapping = (await (
                    from s in context.Shifts
                    join m in context.SyncIdMappings on s.ShiftId equals m.LocalId
                    where m.TableName == "Shifts" && s.ShiftDate.Date == shift.ShiftDate.Date
                    select new { s.ShiftId, s.ShiftType, Mapping = m }
                ).ToListAsync())
                .Where(x => !IsLegacyMappingOwnedByDifferentStation(x.Mapping, settings.StationId, shiftLogs))
                .ToList();

                var matchingHistorical = existingSameShiftMapping
                    .FirstOrDefault(x => DeterministicGuid.NormalizeShiftType(x.ShiftType) == normType);

                if (matchingHistorical != null && !string.IsNullOrEmpty(matchingHistorical.Mapping.RemoteGuid))
                {
                    _logger.Information("Reusing existing RemoteGuid {Guid} for Shift {Date:yyyy-MM-dd} {Type} (LocalId={Id})",
                        matchingHistorical.Mapping.RemoteGuid, shift.ShiftDate, normType, localId);
                    localToGuid[tableName][localId] = matchingHistorical.Mapping.RemoteGuid;
                    return matchingHistorical.Mapping.RemoteGuid;
                }

                // 2. Generate canonical deterministic GUID based on stationId, date, and normalized shift type
                var canonicalGuid = DeterministicGuid.CreateCanonicalShiftGuid(settings.StationId, shift.ShiftDate, normType);
                var existingCanonicalMapping = await context.SyncIdMappings
                    .FirstOrDefaultAsync(m => m.TableName == "Shifts" && m.RemoteGuid == canonicalGuid);
                if (existingCanonicalMapping != null)
                {
                    localToGuid[tableName][localId] = canonicalGuid;
                    return canonicalGuid;
                }
                newGuid = canonicalGuid;
            }
        }
        else if (tableName == "CashDenominations")
        {
            var cash = await context.CashDenominations.FindAsync(localId);
            if (cash != null && cash.DsmEntryId > 0 && !string.IsNullOrWhiteSpace(cash.CashType))
            {
                var stationNormCash = (settings.StationId ?? string.Empty).Trim();
                var cashKey = $"Sync.CashGuid.{stationNormCash}.{cash.DsmEntryId}.{cash.CashType.Trim().ToUpperInvariant()}";
                var existingMeta = context.AppMeta.Local.FirstOrDefault(m => m.Key == cashKey)
                    ?? await context.AppMeta.FirstOrDefaultAsync(m => m.Key == cashKey);

                if (existingMeta != null && Guid.TryParse(existingMeta.Value?.Trim(), out _))
                {
                    var candidateGuid = existingMeta.Value.Trim();
                    bool mappedElsewhere = await context.SyncIdMappings.AnyAsync(m =>
                        m.TableName == "CashDenominations" &&
                        m.RemoteGuid == candidateGuid &&
                        m.LocalId != localId &&
                        (string.IsNullOrEmpty(stationNormCash) || string.IsNullOrEmpty(m.StationId) || m.StationId == stationNormCash));
                    if (!mappedElsewhere)
                    {
                        newGuid = candidateGuid;
                        _logger.Information("Reusing preserved CashDenomination SyncGuid {Guid} for DsmEntryId={DsmId}, CashType={CashType} (LocalId={LocalId})",
                            newGuid, cash.DsmEntryId, cash.CashType, localId);
                    }
                }

                if (existingMeta != null)
                {
                    existingMeta.Value = newGuid;
                }
                else
                {
                    context.AppMeta.Add(new AppMeta { Key = cashKey, Value = newGuid });
                }
            }
        }

        context.SyncIdMappings.Add(new SyncIdMapping
        {
            TableName = tableName,
            RemoteGuid = newGuid,
            LocalId = localId,
            StationId = !string.IsNullOrWhiteSpace(settings.StationId)
                ? settings.StationId.Trim()
                : null
        });

        // Queue a sync log so the record is pushed to Supabase under this station if it isn't already queued
        var normStation = (settings.StationId ?? string.Empty).Trim();
        var hasPendingLog = await context.SyncChangeLogs
            .AnyAsync(l => l.TableName == tableName && l.RecordId == localId && !l.IsSynced
                        && (string.IsNullOrEmpty(normStation) || l.StationId == settings.StationId || l.StationId == normStation));
        if (!hasPendingLog)
        {
            context.SyncChangeLogs.Add(new SyncChangeLog
            {
                TableName = tableName,
                RecordId = localId,
                Operation = "INSERT",
                CreatedAt = DateTime.Now,
                IsSynced = false,
                StationId = settings.StationId,
                MachineId = settings.MachineId,
                SyncGuid = Guid.NewGuid().ToString()
            });
            _logger.Information("Queued missing parent record for push: {Table} LocalId={Id}", tableName, localId);
        }

        await context.SaveChangesAsync();

        localToGuid[tableName][localId] = newGuid;
        _logger.Debug("Created SyncGuid {Guid} for {Table} LocalId={Id}", newGuid, tableName, localId);
        return newGuid;
    }

    /// <summary>
    /// Gets an existing SyncGuid from the in-memory cache. Returns null if not found.
    /// </summary>
    private static string? GetExistingSyncGuid(
        Dictionary<string, Dictionary<int, string>> localToGuid,
        string tableName,
        int localId)
    {
        if (localToGuid.TryGetValue(tableName, out var tableMap) && tableMap.TryGetValue(localId, out var guid))
            return guid;
        return null;
    }

    private Dictionary<string, object?> GetDatabaseValues(DbContext context, object entity)
    {
        var values = new Dictionary<string, object?>();
        var entry = context.Entry(entity);
        var tableName = entry.Metadata.GetTableName() ?? string.Empty;
        var pkProperties = entry.Metadata.FindPrimaryKey()?.Properties;
        
        var excludePkTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DsmUsers",
            "DsmPumpAssignments",
            "DsmDevices",
            "DsmApprovalAudits",
            "DsmAttendance"
        };
        
        bool excludePk = excludePkTables.Contains(tableName);

        bool isTestEnv = Environment.GetEnvironmentVariable("FUELPRO_ENV") == "TEST";
        var testExcludeCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PhonePeDay",
            "PhonePeCardDay",
            "CreditCardDay",
            "PetroCardDay",
            "PhonePeTidDay",
            "PhonePeBatchDay",
            "CreditCardTidDay",
            "CreditCardBatchDay",
            "PetroCardTidDay",
            "PetroCardBatchDay"
        };

        foreach (var property in entry.Metadata.GetProperties())
        {
            if (property.Name == "Id" 
                && tableName != "DsmPersonalDebtors" 
                && tableName != "DsmPersonalDebtorRepayments"
                && tableName != "TankDailyStocks"
                && tableName != "DebtorVehicles"
                && tableName != "PumpExpenseCategoryItems"
                && tableName != "DsmSalaryAdjustments"
                && tableName != "AuditLogs") continue;
            if (excludePk && pkProperties != null && pkProperties.Contains(property)) continue;
            if (isTestEnv && tableName == "PaymentCollections" && testExcludeCols.Contains(property.Name)) continue;
            if (tableName == "DsmPumpAssignments" && property.Name == "CompletedDate") continue;
            if (tableName == "DsmPersonalDebtorRepayments" && (property.Name == "CardBatch" || property.Name == "CardTid")) continue;

            if (tableName == "DsmUsers" && (property.Name == nameof(DsmUser.LocalPasswordHash) ||
                                            property.Name == nameof(DsmUser.PendingSyncPasswordProtected) ||
                                            property.Name == nameof(DsmUser.IsCloudAuthSynced))) continue;

            var propVal = entry.Property(property.Name).CurrentValue;
            if (propVal is DateTime dtVal)
            {
                values[property.Name] = SyncTimestampHelper.FormatForPush(entity.GetType(), property.Name, dtVal);
            }
            else
            {
                values[property.Name] = propVal;
            }
        }
        return values;
    }

    private void UpdateStatus(DateTime lastSync, int pending, bool connected, string message)
    {
        CurrentStatus.LastSyncTime = lastSync;
        CurrentStatus.PendingRecords = pending;
        CurrentStatus.IsConnected = connected;
        CurrentStatus.StatusMessage = message;

        EmitStatusChangedIfDistinct(lastSync, pending, connected, message, logStatus: true);
    }

    private void EmitStatusChangedIfDistinct(DateTime lastSync, int pending, bool connected, string message, bool logStatus)
    {
        var key = (lastSync, pending, connected, message ?? string.Empty);
        lock (_statusEmitLock)
        {
            if (_lastEmittedStatusKey.HasValue && _lastEmittedStatusKey.Value.Equals(key))
            {
                return;
            }
            _lastEmittedStatusKey = key;
        }

        if (logStatus)
        {
            _logger.Information("Sync Status: {StatusMessage} | Pending: {PendingRecords} | Last Sync: {LastSyncTime}", message, pending, lastSync);
        }
        SyncStatusChanged?.Invoke(CurrentStatus);
    }

    private static int GetPushOrderIndex(string tableName)
    {
        if (tableName == "Users") return 0;
        
        for (int i = 0; i < PullTableOrder.Length; i++)
        {
            if (PullTableOrder[i].TableName == tableName)
                return i + 1;
        }
        return int.MaxValue;
    }

    private static bool TryGetDictValue(Dictionary<string, object?> dict, string propName, out object? value)
    {
        if (dict.TryGetValue(propName, out value) && value != null) return true;

        // Try underscore / snake_case version e.g. PhonePeMorning -> phone_pe_morning, DsmEntryId -> dsm_entry_id
        var snakeCase = string.Concat(propName.Select((x, i) => i > 0 && char.IsUpper(x) ? "_" + x.ToString() : x.ToString())).ToLower();
        if (dict.TryGetValue(snakeCase, out value) && value != null) return true;

        // Try without underscores e.g. dynamic_items_json -> dynamicitemsjson
        var noUnderscore = propName.Replace("_", "");
        if (dict.TryGetValue(noUnderscore, out value) && value != null) return true;

        if (dict.ContainsKey(propName)) { value = dict[propName]; return true; }
        if (dict.ContainsKey(snakeCase)) { value = dict[snakeCase]; return true; }
        if (dict.ContainsKey(noUnderscore)) { value = dict[noUnderscore]; return true; }

        value = null;
        return false;
    }

    private static Dictionary<string, object?>? SelectDeterministicRemoteSettingsRow(
        List<Dictionary<string, object?>>? rows,
        string? preferredLocalSyncGuid,
        IReadOnlyDictionary<string, SyncIdMapping> mappingByRemoteGuid,
        out int candidateCount)
    {
        candidateCount = 0;
        if (rows == null || rows.Count == 0)
        {
            return null;
        }

        var validRows = new List<(Dictionary<string, object?> Row, string SyncGuid, DateTime UpdatedAt)>();
        foreach (var rawRow in rows)
        {
            if (rawRow == null) continue;
            var dict = new Dictionary<string, object?>(rawRow, StringComparer.OrdinalIgnoreCase);
            if (!TryGetDictValue(dict, "SyncGuid", out var sgVal) || sgVal == null) continue;
            var sg = sgVal.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(sg)) continue;

            var updatedAt = DateTime.MinValue;
            if (TryGetDictValue(dict, "updated_at", out var utVal) && utVal != null &&
                DateTime.TryParse(utVal.ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsedUt))
            {
                updatedAt = parsedUt.ToUniversalTime();
            }
            validRows.Add((dict, sg, updatedAt));
        }

        candidateCount = validRows.Count;
        if (validRows.Count == 0)
        {
            // Fallback to first row if no SyncGuid column present
            return new Dictionary<string, object?>(rows[0], StringComparer.OrdinalIgnoreCase);
        }

        // Order deterministically: newest updated_at first, then lexical SyncGuid tie-breaker
        var ordered = validRows
            .OrderByDescending(r => r.UpdatedAt)
            .ThenBy(r => r.SyncGuid, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 1. Prefer remote row matching the current local Settings record's existing SyncIdMapping
        if (!string.IsNullOrWhiteSpace(preferredLocalSyncGuid))
        {
            var preferredMatch = ordered.FirstOrDefault(r =>
                string.Equals(r.SyncGuid, preferredLocalSyncGuid.Trim(), StringComparison.OrdinalIgnoreCase));
            if (preferredMatch.Row != null)
            {
                return preferredMatch.Row;
            }
        }

        // 2. Otherwise prefer the newest remote row that already owns a SyncIdMapping in SQLite
        var mappedMatch = ordered.FirstOrDefault(r => mappingByRemoteGuid.ContainsKey(r.SyncGuid));
        if (mappedMatch.Row != null)
        {
            return mappedMatch.Row;
        }

        // 3. Otherwise return the newest remote row deterministically
        return ordered[0].Row;
    }

    private static bool DidPatchUpdateRows(string? patchBody)
    {
        if (string.IsNullOrWhiteSpace(patchBody))
        {
            return false;
        }

        var trimmed = patchBody.Trim();
        if (trimmed == "[]")
        {
            return false;
        }

        try
        {
            if (trimmed.StartsWith("["))
            {
                var arr = Newtonsoft.Json.Linq.JArray.Parse(trimmed);
                return arr.Count > 0;
            }
            if (trimmed.StartsWith("{"))
            {
                var obj = Newtonsoft.Json.Linq.JObject.Parse(trimmed);
                return obj.Count > 0;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }
}
