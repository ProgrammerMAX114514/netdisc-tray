// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Drawing;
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

        _ = RefreshStatusAsync();
    }

    private async Task RefreshStatusAsync()
    {
        try
        {
            var adapters = await _catalog.EnumerateAsync().ConfigureAwait(true);
            var physical = 0;

            foreach (var adapter in adapters)
            {
                if (adapter.Classification.Include)
                {
                    physical++;
                }
            }

            _statusItem.Text = $"Status: ready ({physical} adapters)";
            _icon.Text = $"NetDisc: ready, {physical} adapters";
            _log.LogInfo("catalog.snapshot", ("adapters", adapters.Count), ("physical", physical));
        }
        catch (Exception exception)
        {
            _log.LogError("catalog.failed", exception);
            _statusItem.Text = "Status: adapter query failed";
        }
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
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _idleIcon.Dispose();
        }

        base.Dispose(disposing);
    }
}
