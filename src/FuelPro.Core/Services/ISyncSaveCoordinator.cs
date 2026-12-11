using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace FuelPro.Core.Services;

/// <summary>
/// Exposes the underlying DbContext type for transactional coordination when DI registers FuelProDbContext directly.
/// </summary>
public interface IDbContextAccessor
{
    DbContext CurrentDbContext { get; }
}

/// <summary>
/// Coordinates active DSM save workflows with background synchronization
/// to prevent mid-save pulls/pushes without deadlocking nested save scopes.
/// </summary>
public interface ISyncSaveCoordinator
{
    /// <summary>
    /// Enters a re-entrant save coordination scope for the current async execution flow.
    /// The outermost scope waits for any in-flight sync cycle to finish (up to bounded timeout)
    /// and prevents new sync cycles until the returned scope is disposed.
    /// </summary>
    Task<IAsyncDisposable> BeginSaveScopeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enters a re-entrant save coordination scope, optionally cancelling any in-flight HTTP wait
    /// if background sync holds the lock longer than a brief drain window (for urgent local DSM saves).
    /// </summary>
    Task<IAsyncDisposable> BeginSaveScopeAsync(CancellationToken cancellationToken, bool preemptInFlightSyncHttp)
        => BeginSaveScopeAsync(cancellationToken);

    /// <summary>
    /// Gets whether at least one DSM save scope is currently active.
    /// </summary>
    bool IsSaveInProgress { get; }
}
