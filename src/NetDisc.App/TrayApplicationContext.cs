// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NetDisc.Core;
using NetDisc.Core.Adapters;
using NetDisc.Core.Autostart;
using NetDisc.Core.Logging;
using NetDisc.Core.Switching;

namespace NetDisc.App;

/// <summary>
/// Owns the notification area icon and its context menu. The menu exposes one
/// switch command; the coordinator decides from the journal and the current
/// adapter state whether that command disconnects or reconnects.
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    /// <summary>
    /// How often the tray re-reads the adapter state on its own. A network
    /// change raises an event that refreshes immediately, so this is only the
    /// backstop for the changes the event does not report: a driver reset that
    /// leaves the address unchanged, or an event that arrives before the device
    /// state has settled.
    /// </summary>
    private const int PollIntervalMilliseconds = 30_000;

    private readonly IAppLog _log;
    private readonly IAdapterCatalog _catalog;
    private readonly ToggleCoordinator _coordinator;
    private readonly AutostartManager _autostart;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly ToolStripMenuItem _exitItem;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly Dictionary<TrayIconState, Icon> _icons = new();

    private SynchronizationContext? _uiContext;
    private bool _switching;
    private bool _refreshing;
    private bool _refreshQueued;
    private bool _disposed;
    private bool _autostartBusy;
    private (ToggleState State, int Count, bool Switching, bool Complete)? _painted;

    public TrayApplicationContext(
        IAppLog log,
        IAdapterCatalog catalog,
        ToggleCoordinator coordinator,
        AutostartManager autostart)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _autostart = autostart ?? throw new ArgumentNullException(nameof(autostart));

        // All four glyphs are created once and kept for the lifetime of the
        // context. Replacing NotifyIcon.Icon with an icon that was just disposed
        // leaves the notification area holding a dead handle.
        var size = SystemInformation.SmallIconSize.Width;

        foreach (var state in Enum.GetValues<TrayIconState>())
        {
            _icons[state] = TrayIconFactory.Create(state, size);
        }

        _statusItem = new ToolStripMenuItem(Strings.StatusStarting) { Enabled = false };

        // Disabled until the first enumeration finishes: a switch request sent
        // while the status is still unknown would race the startup query and
        // could act on an adapter list that is about to change.
        _toggleItem = new ToolStripMenuItem(Strings.MenuDisconnect, null, OnToggle) { Enabled = false };
        _autostartItem = new ToolStripMenuItem(Strings.MenuStartWithWindows, null, OnAutostartClick);
        _exitItem = new ToolStripMenuItem(Strings.MenuExit, null, OnExit);

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_autostartItem);
        _menu.Items.Add(Strings.MenuOpenLogFolder, null, OnOpenLogFolder);
        _menu.Items.Add(Strings.MenuAbout, null, OnAboutClick);
        _menu.Items.Add(_exitItem);

        _icon = new NotifyIcon
        {
            Icon = _icons[TrayIconState.Connected],
            Text = Strings.TooltipStarting,
            ContextMenuStrip = _menu,
            Visible = true,
        };

        // The double click runs the same request as the menu command, through the
        // same gate. It is a second way to ask, not a second path: a click that
        // lands while a switch runs is dropped by RunToggleAsync, and the menu
        // and the icon cannot disagree about what is happening.
        _icon.DoubleClick += OnToggle;

        // A Windows Forms timer, not a System.Threading one: the tick has to
        // arrive on the thread that owns the controls.
        _pollTimer = new System.Windows.Forms.Timer { Interval = PollIntervalMilliseconds };
        _pollTimer.Tick += OnPollTick;

        // The catalog query is started from the first idle callback, not from the
        // constructor: until Application.Run enters the message loop there is no
        // Windows Forms synchronization context to post results back to.
        Application.Idle += OnFirstIdle;
    }

    private void OnFirstIdle(object? sender, EventArgs e)
    {
        Application.Idle -= OnFirstIdle;

        _uiContext = SynchronizationContext.Current;

        // The event arrives on a worker thread and is only a hint: it fires for
        // any address change, and it can fire several times for one adapter.
        // Both entries converge in RequestRefresh, which coalesces them.
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _pollTimer.Start();

        _ = RefreshStatusAsync(announce: true);
        _ = RefreshAutostartAsync();
    }

    private async Task RefreshAutostartAsync()
    {
        var enabled = false;

        try
        {
            enabled = await _autostart.IsEnabledAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // An unreadable task state shows as not enabled; the click handler
            // reports the failure if the user tries to change it.
            _log.LogError("autostart.query_failed", exception);
        }

        PostUi(() =>
        {
            if (!_disposed)
            {
                _autostartItem.Checked = enabled;
            }
        });
    }

    private async void OnAutostartClick(object? sender, EventArgs e)
    {
        try
        {
            await RunAutostartAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _log.LogError("tray.autostart_handler_failed", exception);
        }
    }

    private async Task RunAutostartAsync()
    {
        if (_autostartBusy)
        {
            return;
        }

        _autostartBusy = true;
        _autostartItem.Enabled = false;
        UpdateExitItem();

        try
        {
            var target = !_autostartItem.Checked;
            AutostartResult result;

            try
            {
                result = await _autostart
                    .SetEnabledAsync(target, Environment.ProcessPath)
                    .ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                _log.LogError("tray.autostart_exception", exception);
                result = new AutostartResult(AutostartOutcome.UnexpectedFailure, exception.GetType().Name);
            }

            _log.LogInfo(
                "tray.autostart",
                ("enabled", target),
                ("outcome", result.Outcome.ToString()),
                ("detail", result.Detail));

            if (!result.Succeeded)
            {
                _log.LogWarning(
                    "tray.autostart_failed",
                    ("outcome", result.Outcome.ToString()),
                    ("detail", result.Detail));
                MessageBox.Show(
                    Strings.AutostartFailedMessage(result.Outcome, result.Detail),
                    Strings.AppName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _autostartBusy = false;

            if (!_disposed)
            {
                _autostartItem.Enabled = true;
                UpdateExitItem();
            }
        }

        // Re-read the task rather than trusting the result, so the check mark
        // always shows what Task Scheduler reports.
        await RefreshAutostartAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Re-reads the adapter state and paints the menu from the coordinator's
    /// state. The enumeration runs on a worker thread; the contact with the
    /// controls happens on the UI thread through <see cref="PostUi"/>.
    /// </summary>
    /// <param name="announce">
    /// True when the refresh is the visible result of something the user did -
    /// starting the tool or switching. Only those write a snapshot line, so a
    /// thirty second poll cannot turn the log into a list of identical entries.
    /// </param>
    private async Task RefreshStatusAsync(bool announce)
    {
        AdapterEnumeration? observation = null;

        try
        {
            observation = await _catalog.EnumerateAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _log.LogError("catalog.failed", exception);
        }

        var state = _coordinator.State;
        var enabledPhysical = 0;
        var unknownIncluded = false;

        if (observation is not null)
        {
            foreach (var adapter in observation.Snapshots)
            {
                if (!adapter.Classification.Include)
                {
                    continue;
                }

                if (adapter.EnabledState == AdapterEnabledState.Enabled)
                {
                    enabledPhysical++;
                }
                else if (adapter.EnabledState == AdapterEnabledState.Unknown)
                {
                    unknownIncluded = true;
                }
            }

            // The observation decides whether the journal still describes this
            // machine: an adapter enabled from Device Manager, or a USB adapter
            // that was unplugged, makes the record stale. Observe never changes
            // an adapter, and an incomplete observation leaves the journal and
            // the state alone. A rejected call (a switch holds the gate) leaves
            // the state as the switch reported it.
            try
            {
                state = _coordinator.Observe(observation).State;
            }
            catch (Exception exception)
            {
                _log.LogError("tray.reconcile_failed", exception);
            }

            if (announce)
            {
                _log.LogInfo(
                    "catalog.snapshot",
                    ("adapters", observation.Snapshots.Count),
                    ("physical_enabled", enabledPhysical),
                    ("observation", observation.Completeness.ToString()));
            }
        }

        var trustworthyObservation = observation is not null && observation.IsComplete && !unknownIncluded;
        PostUi(() => ApplyState(state, observation is null ? null : enabledPhysical, trustworthyObservation));
    }

    private void OnPollTick(object? sender, EventArgs e) => RequestRefresh();

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        // This arrives on a worker thread. It is a hint, not a state: it fires
        // for any address change and can fire several times for one adapter.
        PostUi(RequestRefresh);
    }

    /// <summary>
    /// Starts a refresh, or queues one behind the refresh already running.
    /// </summary>
    private void RequestRefresh()
    {
        if (_disposed || _switching)
        {
            // A switch repaints when it finishes. Refreshing in the middle would
            // paint the state the switch is about to change.
            return;
        }

        if (_refreshing)
        {
            _refreshQueued = true;
            return;
        }

        _ = RefreshLoopAsync();
    }

    private async Task RefreshLoopAsync()
    {
        _refreshing = true;

        try
        {
            do
            {
                _refreshQueued = false;
                await RefreshStatusAsync(announce: false).ConfigureAwait(true);
            }
            while (_refreshQueued && !_switching && !_disposed);
        }
        catch (Exception exception)
        {
            // A refresh is background work. It must not reach the message loop.
            _log.LogError("tray.refresh_failed", exception);
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// Paints one tray state. A null adapter count or an incomplete observation
    /// means the enumeration could not be trusted; the tray must not show a
    /// green connected state then, so it shows that the adapter query failed
    /// while the switch command still follows the coordinator's state.
    /// </summary>
    private void ApplyState(ToggleState state, int? enabledPhysical, bool observationComplete)
    {
        // A poll repaints the same three controls every thirty seconds otherwise.
        // The busy flag is part of the key because it decides the menu item's
        // enabled state: leaving it out would keep the command greyed out after
        // a switch whose result matched what was already on screen. The
        // observation quality is part of the key so a failed query is repainted
        // once the next observation succeeds.
        var key = (state, enabledPhysical ?? -1, _switching, observationComplete);

        if (_painted == key)
        {
            return;
        }

        _painted = key;

        switch (state)
        {
            case ToggleState.Disconnected:
                SetIcon(TrayIconState.Disconnected);
                _statusItem.Text = Strings.StatusDisconnected;
                _icon.Text = Strings.TooltipDisconnected;
                _toggleItem.Text = Strings.MenuReconnect;
                _toggleItem.Enabled = !_switching;
                break;

            case ToggleState.Disconnecting:
            case ToggleState.Reconnecting:
                SetIcon(TrayIconState.Busy);
                _statusItem.Text = state == ToggleState.Disconnecting
                    ? Strings.StatusDisconnecting
                    : Strings.StatusReconnecting;
                _icon.Text = Strings.TooltipBusy;
                _toggleItem.Enabled = false;
                break;

            case ToggleState.Faulted:
                SetIcon(TrayIconState.Faulted);
                _statusItem.Text = Strings.StatusFaulted;
                _icon.Text = Strings.TooltipFaulted;
                _toggleItem.Text = Strings.MenuReconnect;
                _toggleItem.Enabled = !_switching;
                break;

            default:
                if (!observationComplete)
                {
                    SetIcon(TrayIconState.Faulted);
                    _statusItem.Text = Strings.StatusQueryFailed;
                    _icon.Text = Strings.TooltipQueryFailed;
                }
                else
                {
                    SetIcon(TrayIconState.Connected);
                    _statusItem.Text = enabledPhysical is null
                        ? Strings.StatusConnectedUnknown
                        : Strings.StatusConnected(enabledPhysical.Value);
                    _icon.Text = enabledPhysical is null
                        ? Strings.TooltipConnectedUnknown
                        : Strings.TooltipConnected(enabledPhysical.Value);
                }

                _toggleItem.Text = Strings.MenuDisconnect;
                _toggleItem.Enabled = !_switching;
                break;
        }

        UpdateExitItem();
    }

    // Exit is unavailable while a switch or an autostart change runs. Leaving
    // mid-switch drops the rest of the operation and the rollback that would
    // restore it; leaving mid-autostart creates an unverified task.
    private void UpdateExitItem() => _exitItem.Enabled = !_switching && !_autostartBusy;

    private void SetIcon(TrayIconState state) => _icon.Icon = _icons[state];

    private async void OnToggle(object? sender, EventArgs e)
    {
        // Every part of the handler runs behind this boundary. An exception that
        // reaches the message loop from an async void handler tears down the
        // thread that owns the tray icon, and the user would see the icon
        // disappear with no explanation.
        try
        {
            await RunToggleAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            _log.LogError("tray.toggle_handler_failed", exception);
        }
    }

    private async Task RunToggleAsync()
    {
        if (_switching)
        {
            return;
        }

        _switching = true;

        try
        {
            // The request can take several seconds: netsh runs once per adapter
            // and each result is verified against the device state. Showing the
            // busy glyph before the call is what tells the user the click
            // registered.
            var disconnecting = _coordinator.State is not (ToggleState.Disconnected or ToggleState.Faulted);
            SetIcon(TrayIconState.Busy);
            _statusItem.Text = disconnecting ? Strings.StatusDisconnecting : Strings.StatusReconnecting;
            _icon.Text = Strings.TooltipBusy;
            _toggleItem.Enabled = false;
            _exitItem.Enabled = false;

            // These were written outside ApplyState, so the cached key no longer
            // describes the controls. Clearing it forces the repaint that
            // follows the switch to run even when the state did not change.
            _painted = null;

            ToggleResult result;

            try
            {
                result = await _coordinator.ToggleAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                _log.LogError("tray.toggle_exception", exception);
                result = new ToggleResult(ToggleState.Faulted, ToggleOutcome.UnexpectedFailure, exception.GetType().Name);
            }

            _log.LogInfo("tray.toggle", ("state", result.State.ToString()), ("outcome", result.Outcome.ToString()));

            // The dialog is shown while _switching is still true on purpose. A
            // double click on the icon lands on the same handler as the menu
            // command, and a second request from behind a modal dialog is the
            // one way a double click could undo what the dialog just reported.
            if (!result.Succeeded)
            {
                _log.LogWarning("tray.toggle_failed", ("outcome", result.Outcome.ToString()), ("detail", result.Detail));
                MessageBox.Show(
                    Strings.ToggleFailedMessage(result.Outcome, result.Detail),
                    Strings.AppName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _switching = false;
            UpdateExitItem();
        }

        // Repaint after the dialog closes. ApplyState enables the menu item from
        // _switching, so painting while the flag was still set would leave the
        // command greyed out for the rest of the session.
        try
        {
            await RefreshStatusAsync(announce: true).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            // The switch already happened. Failing to repaint the menu must not
            // be reported as a failed switch.
            _log.LogError("tray.refresh_failed", exception);
        }
    }

    /// <summary>
    /// Applies a UI change on the thread that owns the controls. The enumeration
    /// and the switch both run on worker threads, so writing the menu item and
    /// the tooltip directly would be a cross-thread control update.
    /// </summary>
    private void PostUi(Action action)
    {
        if (_uiContext is null || ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            action();
            return;
        }

        try
        {
            _uiContext.Post(_ => action(), null);
        }
        catch (InvalidOperationException)
        {
            // The address event can arrive on a worker thread while the message
            // loop shuts down, when there is no message queue left to post to.
            // Nothing needs repainting at that point.
        }
    }

    private void OnOpenLogFolder(object? sender, EventArgs e)
    {
        TryStartShell(AppPaths.LogDirectory);
    }

    private void OnAboutClick(object? sender, EventArgs e)
    {
        using var form = new AboutForm(AppInfo.Version, TryStartShell);
        form.ShowDialog();
    }

    /// <summary>
    /// Opens a folder or URL through the shell. This is the only shell launch
    /// site in the application; everything it opens comes from a constant or
    /// from <see cref="AppPaths"/>.
    /// </summary>
    private void TryStartShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            _log.LogError("shell.open_failed", exception, ("path", target));
        }
    }

    private void OnExit(object? sender, EventArgs e)
    {
        if (_switching || _autostartBusy)
        {
            // The menu item is disabled while either operation runs, so this
            // only catches a click that was already queued when it started.
            _log.LogWarning("app.exit_blocked");
            return;
        }

        _log.LogInfo("app.exit_requested");
        _icon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;

            Application.Idle -= OnFirstIdle;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _pollTimer.Stop();
            _pollTimer.Tick -= OnPollTick;
            _pollTimer.Dispose();
            _icon.DoubleClick -= OnToggle;
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();

            foreach (var icon in _icons.Values)
            {
                icon.Dispose();
            }

            _icons.Clear();
        }

        base.Dispose(disposing);
    }
}
