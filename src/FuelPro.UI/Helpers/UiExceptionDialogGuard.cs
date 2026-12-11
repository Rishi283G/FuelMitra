using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Markup;

namespace FuelPro.UI.Helpers;

/// <summary>
/// Implemented by shell ViewModels whose active content view can be cleared safely
/// when template instantiation or visual layout throws an exception.
/// </summary>
public interface IRecoverableViewHost
{
    /// <summary>
    /// Clears or resets the active view so WPF stops re-running a broken layout pass.
    /// Returns true if an active view was cleared.
    /// </summary>
    bool TryRecoverBrokenView();
}

public enum UiExceptionSeverity
{
    Recoverable,
    Fatal
}

public readonly record struct UiExceptionContext(
    bool IsStartupCompleted,
    bool HasHealthyOpenWindow,
    bool WasVisualTreeRecovered);

public sealed record UiExceptionDecision(
    bool ShouldLogFullDetails,
    bool ShouldShowDialog,
    bool ShouldMarkHandled,
    bool ShouldRequestShutdown,
    UiExceptionSeverity Severity,
    string Signature,
    string DialogTitle,
    string DialogMessage,
    string FormattedDetails,
    int SuppressedDuplicateCount);

/// <summary>
/// Thread-safe UI exception presentation guard that prevents re-entrant and repeated
/// dispatcher error dialogs while preserving full diagnostics and safe fatal handling.
/// </summary>
public sealed class UiExceptionDialogGuard
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromSeconds(5);

    private readonly object _syncLock = new();
    private readonly TimeSpan _cooldown;
    private bool _isDialogOpen;
    private string? _lastSignature;
    private DateTime _lastNotificationUtc = DateTime.MinValue;
    private int _suppressedDuplicates;
    private bool _shutdownRequested;

    public UiExceptionDialogGuard(TimeSpan? cooldown = null)
    {
        _cooldown = cooldown ?? DefaultCooldown;
    }

    public bool IsDialogOpen
    {
        get { lock (_syncLock) return _isDialogOpen; }
    }

    public bool ShutdownRequested
    {
        get { lock (_syncLock) return _shutdownRequested; }
    }

    public UiExceptionDecision Evaluate(
        Exception exception,
        DateTime utcNow,
        UiExceptionContext context)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var signature = BuildSignature(exception);
        var details = FormatFullExceptionDetails(exception);
        var severity = ClassifySeverity(exception, context);
        var userMessage = BuildUserMessage(exception, severity);
        var title = severity == UiExceptionSeverity.Fatal
            ? "PyroSync — Critical UI Error"
            : "PyroSync — Error";

        lock (_syncLock)
        {
            var withinCooldown =
                string.Equals(_lastSignature, signature, StringComparison.Ordinal) &&
                _lastNotificationUtc != DateTime.MinValue &&
                (utcNow - _lastNotificationUtc) < _cooldown;

            bool canShowDialog;
            bool shouldLogFullDetails;
            int suppressedCountSnapshot = 0;

            if (_isDialogOpen || withinCooldown)
            {
                _suppressedDuplicates++;
                canShowDialog = false;
                // Log complete diagnostics on first report (or distinct exception), and suppress noisy repeats
                shouldLogFullDetails = !string.Equals(_lastSignature, signature, StringComparison.Ordinal);
                suppressedCountSnapshot = _suppressedDuplicates;
            }
            else
            {
                suppressedCountSnapshot = _suppressedDuplicates;
                _suppressedDuplicates = 0;
                _isDialogOpen = true;
                _lastSignature = signature;
                _lastNotificationUtc = utcNow;
                canShowDialog = true;
                shouldLogFullDetails = true;
            }

            bool shouldRequestShutdown = false;
            if (severity == UiExceptionSeverity.Fatal && !_shutdownRequested)
            {
                _shutdownRequested = true;
                shouldRequestShutdown = true;
            }

            // Always mark DispatcherUnhandledException handled when either:
            // - the exception is recoverable (view recovered or healthy shell window stays active), OR
            // - we are performing an orderly fatal shutdown after guarded notification/log flush.
            bool shouldMarkHandled = severity == UiExceptionSeverity.Recoverable || shouldRequestShutdown || _shutdownRequested;

            return new UiExceptionDecision(
                ShouldLogFullDetails: shouldLogFullDetails,
                ShouldShowDialog: canShowDialog,
                ShouldMarkHandled: shouldMarkHandled,
                ShouldRequestShutdown: shouldRequestShutdown,
                Severity: severity,
                Signature: signature,
                DialogTitle: title,
                DialogMessage: userMessage,
                FormattedDetails: details,
                SuppressedDuplicateCount: suppressedCountSnapshot);
        }
    }

    /// <summary>
    /// Marks any non-dispatcher modal error dialog (such as a failed login window transition)
    /// as currently displayed so re-entrant dispatcher events cannot stack nested popups.
    /// </summary>
    public bool TryBeginManualDialog(Exception exception, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var signature = BuildSignature(exception);

        lock (_syncLock)
        {
            var withinCooldown =
                string.Equals(_lastSignature, signature, StringComparison.Ordinal) &&
                _lastNotificationUtc != DateTime.MinValue &&
                (utcNow - _lastNotificationUtc) < _cooldown;

            if (_isDialogOpen || withinCooldown)
            {
                _suppressedDuplicates++;
                return false;
            }

            _suppressedDuplicates = 0;
            _isDialogOpen = true;
            _lastSignature = signature;
            _lastNotificationUtc = utcNow;
            return true;
        }
    }

    public void EndDialog()
    {
        lock (_syncLock)
        {
            _isDialogOpen = false;
        }
    }

    public void Reset()
    {
        lock (_syncLock)
        {
            _isDialogOpen = false;
            _lastSignature = null;
            _lastNotificationUtc = DateTime.MinValue;
            _suppressedDuplicates = 0;
            _shutdownRequested = false;
        }
    }

    public static UiExceptionSeverity ClassifySeverity(Exception exception, UiExceptionContext context)
    {
        if (IsCatastrophicException(exception))
        {
            return UiExceptionSeverity.Fatal;
        }

        if (!context.IsStartupCompleted && !context.HasHealthyOpenWindow)
        {
            return UiExceptionSeverity.Fatal;
        }

        if (IsVisualInitializationOrTemplateException(exception) &&
            !context.WasVisualTreeRecovered &&
            !context.HasHealthyOpenWindow)
        {
            return UiExceptionSeverity.Fatal;
        }

        return UiExceptionSeverity.Recoverable;
    }

    public static bool IsVisualInitializationOrTemplateException(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is XamlParseException || current is ResourceReferenceKeyNotFoundException)
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsCatastrophicException(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is OutOfMemoryException ||
                current is StackOverflowException ||
                current is AccessViolationException ||
                current is TypeInitializationException)
            {
                return true;
            }
        }
        return false;
    }

    public static string BuildSignature(Exception exception)
    {
        var baseEx = exception.GetBaseException();
        var outerType = exception.GetType().FullName ?? exception.GetType().Name;
        var baseType = baseEx.GetType().FullName ?? baseEx.GetType().Name;
        var baseMsg = (baseEx.Message ?? string.Empty).Trim();
        return $"{outerType}|{baseType}|{baseMsg}";
    }

    public static string BuildUserMessage(Exception exception, UiExceptionSeverity severity)
    {
        var baseEx = exception.GetBaseException();
        var primary = string.IsNullOrWhiteSpace(exception.Message) ? "Unexpected UI error." : exception.Message.Trim();
        var root = string.IsNullOrWhiteSpace(baseEx.Message) ? string.Empty : baseEx.Message.Trim();

        var summary = (!string.IsNullOrEmpty(root) && !string.Equals(primary, root, StringComparison.Ordinal))
            ? $"{primary}\n\nDetails: {root}"
            : primary;

        return severity == UiExceptionSeverity.Fatal
            ? $"A critical interface error prevented the window from loading safely:\n\n{summary}\n\nFull diagnostics have been written to the application log."
            : $"An error occurred while updating the view:\n\n{summary}\n\nThe view has been safely reset and full diagnostics have been logged.";
    }

    public static string FormatFullExceptionDetails(Exception exception)
    {
        var sb = new StringBuilder();
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        AppendExceptionRecursive(sb, exception, depth: 0, visited);
        return sb.ToString();
    }

    private static void AppendExceptionRecursive(
        StringBuilder sb,
        Exception exception,
        int depth,
        HashSet<Exception> visited)
    {
        if (!visited.Add(exception))
        {
            return;
        }

        string indent = new string(' ', depth * 2);
        sb.AppendLine($"{indent}[Exception #{depth}] {exception.GetType().FullName}: {exception.Message}");

        if (exception is XamlParseException xamlEx)
        {
            sb.AppendLine($"{indent}  XAML Location: Line={xamlEx.LineNumber}, Position={xamlEx.LinePosition}, BaseUri={xamlEx.BaseUri}");
        }

        if (!string.IsNullOrWhiteSpace(exception.Source))
        {
            sb.AppendLine($"{indent}  Source: {exception.Source}");
        }

        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            sb.AppendLine($"{indent}  StackTrace:");
            foreach (var line in exception.StackTrace.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                sb.AppendLine($"{indent}    {line.TrimEnd()}");
            }
        }

        if (exception is AggregateException aggEx)
        {
            foreach (var inner in aggEx.InnerExceptions)
            {
                AppendExceptionRecursive(sb, inner, depth + 1, visited);
            }
        }
        else if (exception.InnerException != null)
        {
            AppendExceptionRecursive(sb, exception.InnerException, depth + 1, visited);
        }
    }

    /// <summary>
    /// Attempts to recover from a broken child view or failed un-rendered window on the dispatcher
    /// before deciding whether any healthy visual state remains.
    /// </summary>
    public static UiExceptionContext TryRecoverBrokenVisualState(
        Application? app,
        Exception exception,
        bool isStartupCompleted,
        IEnumerable<Window>? windowsOverride = null)
    {
        IEnumerable<Window>? sourceWindows = null;
        Window? mainWindow = null;

        if (app != null && app.Dispatcher.CheckAccess())
        {
            sourceWindows = app.Windows.OfType<Window>().ToList();
            mainWindow = app.MainWindow;
        }
        else if (windowsOverride != null)
        {
            sourceWindows = windowsOverride.ToList();
            mainWindow = sourceWindows.FirstOrDefault();
        }

        if (sourceWindows == null)
        {
            return new UiExceptionContext(isStartupCompleted, HasHealthyOpenWindow: false, WasVisualTreeRecovered: false);
        }

        bool recovered = false;
        bool isVisualError = IsVisualInitializationOrTemplateException(exception);

        var openWindows = sourceWindows.ToList();

        if (isVisualError)
        {
            foreach (var window in openWindows)
            {
                if (!window.Dispatcher.CheckAccess())
                    continue;

                if (window.DataContext is IRecoverableViewHost recoverableHost &&
                    recoverableHost.TryRecoverBrokenView())
                {
                    recovered = true;
                }
            }

            // Close any un-loaded / partially initialized non-main window so no broken orphan window remains
            foreach (var window in openWindows)
            {
                if (!window.Dispatcher.CheckAccess())
                    continue;

                if (!window.IsLoaded && !ReferenceEquals(window, mainWindow))
                {
                    try
                    {
                        window.Close();
                        recovered = true;
                    }
                    catch
                    {
                        // Ignore cleanup exception during emergency window close
                    }
                }
            }
        }

        var remainingWindows = (app != null && app.Dispatcher.CheckAccess())
            ? app.Windows.OfType<Window>().ToList()
            : openWindows;

        bool hasHealthyWindow = remainingWindows.Any(w =>
            w.Dispatcher.CheckAccess() &&
            w.IsVisible &&
            w.IsLoaded &&
            w.ActualWidth > 0 &&
            w.ActualHeight > 0);

        // Fallback during tests / startup immediately after Show() before ActualWidth/Loaded settles
        if (!hasHealthyWindow)
        {
            hasHealthyWindow = remainingWindows.Any(w => w.Dispatcher.CheckAccess() && w.IsVisible && w.IsLoaded);
        }

        // If a visual error occurred inside the sole remaining unloaded window (for instance during its first layout),
        // close it so it doesn't linger in a broken blank/unusable visual state.
        if (isVisualError && !hasHealthyWindow && !recovered)
        {
            foreach (var broken in remainingWindows.Where(w => w.Dispatcher.CheckAccess() && !w.IsLoaded))
            {
                try { broken.Close(); } catch { /* ignore */ }
            }
        }

        return new UiExceptionContext(
            IsStartupCompleted: isStartupCompleted,
            HasHealthyOpenWindow: hasHealthyWindow,
            WasVisualTreeRecovered: recovered);
    }
}
