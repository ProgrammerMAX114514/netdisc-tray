// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using NetDisc.Core;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;

namespace NetDisc.App;

/// <summary>
/// Owns the notification area icon and its context menu. Switching arrives in a
/// later change; this build exposes diagnostics only.
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly IAppLog _log;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly Icon _idleIcon;
    private readonly IAdapterCatalog _catalog;

    private SynchronizationContext? _uiContext;

    public TrayApplicationContext(IAppLog log, IAdapterCatalog catalog)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));

        var size = SystemInformation.SmallIconSize.Width;
        _idleIcon = TrayIconFactory.Create(TrayIconState.Connected, size);

        _statusItem = new ToolStripMenuItem(Strings.StatusStarting) { Enabled = false };

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(Strings.MenuOpenLogFolder, null, OnOpenLogFolder);
        _menu.Items.Add(Strings.MenuExit, null, OnExit);

        _icon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = Strings.TooltipStarting,
            ContextMenuStrip = _menu,
            Visible = true,
        };

        // The catalog query is started from the first idle callback, not from the
        // constructor: until Application.Run enters the message loop there is no
        // Windows Forms synchronization context to post results back to.
        Application.Idle += OnFirstIdle;
    }

    private void OnFirstIdle(object? sender, EventArgs e)
    {
        Application.Idle -= OnFirstIdle;

        _uiContext = SynchronizationContext.Current;
        _ = RefreshStatusAsync();
    }

    private async Task RefreshStatusAsync()
    {
        try
        {
            var adapters = await _catalog.EnumerateAsync().ConfigureAwait(false);
            var physical = 0;

            foreach (var adapter in adapters)
            {
                if (adapter.Classification.Include)
                {
                    physical++;
                }
            }

            _log.LogInfo("catalog.snapshot", ("adapters", adapters.Count), ("physical", physical));
            PostStatus(Strings.StatusReady(physical), Strings.TooltipReady(physical));
        }
        catch (Exception exception)
        {
            _log.LogError("catalog.failed", exception);
            PostStatus(Strings.StatusQueryFailed, Strings.TooltipQueryFailed);
        }
    }

    /// <summary>
    /// Applies a status change on the UI thread. The enumeration runs on a worker
    /// thread, so writing the menu item and the tooltip directly would be a
    /// cross-thread control update that only happens to work while the catalog
    /// implementation stays synchronous.
    /// </summary>
    private void PostStatus(string text, string tooltip)
    {
        if (_uiContext is null || ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            ApplyStatus(text, tooltip);
            return;
        }

        _uiContext.Post(_ => ApplyStatus(text, tooltip), null);
    }

    private void ApplyStatus(string text, string tooltip)
    {
        _statusItem.Text = text;
        _icon.Text = tooltip;
    }

    private void OnOpenLogFolder(object? sender, EventArgs e)
    {
        TryStartShell(AppPaths.LogDirectory);
    }

    private void TryStartShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            _log.LogError("shell.open_failed", exception, ("path", path));
        }
    }

    private void OnExit(object? sender, EventArgs e)
    {
        _log.LogInfo("app.exit_requested");
        _icon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.Idle -= OnFirstIdle;
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _idleIcon.Dispose();
        }

        base.Dispose(disposing);
    }
}
