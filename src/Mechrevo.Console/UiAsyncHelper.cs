using Mechrevo.Controls;
using Mechrevo.Motion;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mechrevo.Console;

/// <summary>
/// Shared UI concurrency &amp; GPU-driven in-place loading helpers (ADR-0006):
/// - Anti-flicker 120ms threshold so fast hardware writes never flash spinners.
/// - try/finally guaranteed unlock so buttons and switches can never lock permanently.
/// - Serialized latest-value coalescing for continuous sliders &amp; fan curves.
/// </summary>
public static class UiAsyncHelper
{
    public const int DefaultLoadingDelayMs = 120;

    public static async Task RunWithDelayedLoadingAsync(
        DispatcherQueue dispatcher,
        Func<Task> action,
        Action showLoading,
        Action hideLoading,
        int delayMs = DefaultLoadingDelayMs)
    {
        bool shown = false;
        bool completed = false;
        var timer = dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (completed) return;
            shown = true;
            showLoading();
        };
        timer.Start();

        try
        {
            await action();
        }
        finally
        {
            completed = true;
            timer.Stop();
            if (shown)
                hideLoading();
        }
    }

    public static async Task RunBusyControlsAsync(
        DispatcherQueue dispatcher,
        Control[] controlsToLock,
        Func<Task> action,
        LucideIcon? iconToSpin = null,
        FrameworkElement? shimmerRail = null,
        Action? onDelayedBusyStart = null,
        Action? onDelayedBusyEnd = null,
        int delayMs = DefaultLoadingDelayMs)
    {
        var prevStates = new bool[controlsToLock.Length];
        for (int i = 0; i < controlsToLock.Length; i++)
        {
            prevStates[i] = controlsToLock[i].IsEnabled;
            controlsToLock[i].IsEnabled = false;
        }

        LucideGlyph savedGlyph = iconToSpin?.Glyph ?? LucideGlyph.Loader;
        try
        {
            await RunWithDelayedLoadingAsync(
                dispatcher,
                action,
                showLoading: () =>
                {
                    if (iconToSpin is not null)
                    {
                        savedGlyph = iconToSpin.Glyph;
                        iconToSpin.Glyph = LucideGlyph.Loader;
                        BezierMotionSystem.StartSpinnerRotation(iconToSpin);
                    }
                    if (shimmerRail is not null)
                        BezierMotionSystem.StartRailShimmerPulse(shimmerRail);
                    onDelayedBusyStart?.Invoke();
                },
                hideLoading: () =>
                {
                    if (iconToSpin is not null)
                    {
                        BezierMotionSystem.StopSpinnerRotation(iconToSpin);
                        iconToSpin.Glyph = savedGlyph;
                    }
                    if (shimmerRail is not null)
                        BezierMotionSystem.StopRailShimmerPulse(shimmerRail);
                    onDelayedBusyEnd?.Invoke();
                },
                delayMs);
        }
        finally
        {
            for (int i = 0; i < controlsToLock.Length; i++)
            {
                controlsToLock[i].IsEnabled = prevStates[i];
            }
        }
    }
}

/// <summary>
/// Debounced (180ms), serialized latest-value coalescing committer for continuous sliders &amp; curves.
/// Never interrupts an in-flight EC hardware write and guarantees the final resting slider value is written.
/// </summary>
public sealed class CoalescedHardwareCommitter
{
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _debounceTimer;
    private readonly Func<Task> _commitAsync;
    private readonly Action<bool>? _onSyncVisualChanged;

    private bool _debounceActive;
    private bool _isFlushing;
    private bool _hasPendingAfterFlush;

    /// <summary>True while user is actively sliding or waiting for their latest edit to commit.</summary>
    public bool IsEditingOrSyncing => _debounceActive || _isFlushing || _hasPendingAfterFlush;

    public CoalescedHardwareCommitter(
        DispatcherQueue dispatcher,
        Func<Task> commitAsync,
        Action<bool>? onSyncVisualChanged = null,
        int debounceMs = 180)
    {
        _dispatcher = dispatcher;
        _commitAsync = commitAsync;
        _onSyncVisualChanged = onSyncVisualChanged;

        _debounceTimer = dispatcher.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(debounceMs);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += async (_, _) =>
        {
            _debounceActive = false;
            await FlushAsync();
        };
    }

    public void Schedule()
    {
        _debounceActive = true;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    public void CommitImmediately()
    {
        _debounceTimer.Stop();
        _debounceActive = false;
        _ = FlushAsync();
    }

    public void CancelPending()
    {
        _debounceTimer.Stop();
        _debounceActive = false;
        _hasPendingAfterFlush = false;
    }

    private async Task FlushAsync()
    {
        if (_isFlushing)
        {
            _hasPendingAfterFlush = true;
            return;
        }

        _isFlushing = true;
        try
        {
            await UiAsyncHelper.RunWithDelayedLoadingAsync(
                _dispatcher,
                async () =>
                {
                    do
                    {
                        _hasPendingAfterFlush = false;
                        await _commitAsync();
                    } while (_hasPendingAfterFlush);
                },
                showLoading: () => _onSyncVisualChanged?.Invoke(true),
                hideLoading: () => _onSyncVisualChanged?.Invoke(false));
        }
        finally
        {
            _isFlushing = false;
        }
    }
}
