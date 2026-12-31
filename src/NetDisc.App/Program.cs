// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows.Forms;
using NetDisc.Core;
using NetDisc.Core.Adapters;
using NetDisc.Core.Autostart;
using NetDisc.Core.Logging;
using NetDisc.Core.Processes;
using NetDisc.Core.State;
using NetDisc.Core.Storage;
using NetDisc.Core.Switching;

namespace NetDisc.App;

internal static class Program
{
    private const string MutexName = @"Global\NetDiscTray.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        var silent = Array.Exists(
            args,
            argument => string.Equals(argument, "--autostart", StringComparison.OrdinalIgnoreCase));

        var forceEnableAll = Array.Exists(
            args,
            argument => string.Equals(argument, "--force-enable-all", StringComparison.OrdinalIgnoreCase));

        var allowRemote = Array.Exists(
            args,
            argument => string.Equals(argument, "--allow-remote", StringComparison.OrdinalIgnoreCase));

        var storage = new WindowsStorageSecurity();
        var root = ProtectedStorageLayout.EnsureDirectory(storage, AppPaths.RootDirectory);

        if (!root.Succeeded)
        {
            return FailStorage(root.Detail, silent);
        }

        var logs = ProtectedStorageLayout.EnsureDirectory(storage, AppPaths.LogDirectory);

        if (!logs.Succeeded)
        {
            return FailStorage(logs.Detail, silent);
        }

        using var log = new FileAppLog(AppPaths.LogDirectory);

        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            log.LogError("app.unhandled", eventArgs.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            log.LogError("task.unobserved", eventArgs.Exception);
            eventArgs.SetObserved();
        };

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, eventArgs) => log.LogError("ui.unhandled", eventArgs.Exception);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try
        {
            using var guard = new SingleInstanceGuard(MutexName);

            if (!guard.IsFirstInstance)
            {
                log.LogInfo("app.already_running");

                if (forceEnableAll)
                {
                    MessageBox.Show(
                        Strings.ForceEnableAllNeedsExit,
                        Strings.AppName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else if (!silent)
                {
                    MessageBox.Show(
                        Strings.AlreadyRunning,
                        Strings.AppName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }

                return 1;
            }

            var migration = LegacyJournalMigrator.Migrate(
                AppPaths.LegacyStateFile,
                AppPaths.StateFile,
                AppPaths.LegacyBackupDirectory,
                storage,
                log);

            if (migration.Outcome == LegacyMigrationOutcome.Failed)
            {
                if (!silent)
                {
                    MessageBox.Show(
                        Strings.LegacyJournalMigrationFailed,
                        Strings.AppName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }

                return 2;
            }

            var sessionProbe = new WindowsSessionProbe();

            log.LogInfo(
                "app.start",
                ("version", AppInfo.Version),
                ("remote_session", sessionProbe.IsRemoteSession),
                ("allow_remote", allowRemote));

            var catalog = new WindowsAdapterCatalog(log);
            var journal = new StateJournal(AppPaths.StateFile, log);
            var processRunner = new ProcessRunner();
            var switcher = new NetshAdapterSwitcher(processRunner, catalog, log);
            var autostart = new AutostartManager(new WindowsTaskScheduler(), log);

            // The coordinator outlives reconciliation: the tray menu calls the
            // same instance, so a click and a startup recovery can never run at
            // the same time.
            using var coordinator = new ToggleCoordinator(catalog, switcher, journal, log, sessionProbe, allowRemote);

            // Explicit escape hatch: enable every disabled physical adapter and
            // clear the journal, then exit without showing a tray. The exit code
            // tells the caller whether every adapter was verified enabled.
            if (forceEnableAll)
            {
                var forced = coordinator.ForceEnableAllAsync().GetAwaiter().GetResult();

                log.LogInfo(
                    "app.force_enable_all",
                    ("state", forced.State.ToString()),
                    ("outcome", forced.Outcome.ToString()),
                    ("detail", forced.Detail));

                return forced.Succeeded ? 0 : 1;
            }

            // Reconciliation runs before the icon appears. A journal left behind
            // by an earlier run describes an operation this tool started and did
            // not finish, and the tray must not claim a state the adapters are
            // not in. Blocking here is safe: no Windows Forms synchronization
            // context exists until Application.Run, and the engine awaits with
            // ConfigureAwait(false) throughout. Nothing is touched when no
            // journal exists.
            var recovery = coordinator.RecoverOnStartupAsync().GetAwaiter().GetResult();

            if (recovery.Outcome != ToggleOutcome.NothingToDo)
            {
                log.LogInfo(
                    "app.recovery",
                    ("outcome", recovery.Outcome.ToString()),
                    ("detail", recovery.Detail));
            }

            using var context = new TrayApplicationContext(log, catalog, coordinator, autostart);
            Application.Run(context);

            log.LogInfo("app.stopped");
            return 0;
        }
        catch (Exception exception)
        {
            // Top level boundary: an exception here must never escape as an
            // unhandled crash, because the tray icon would disappear silently.
            log.LogError("app.start_failed", exception);

            if (!silent)
            {
                MessageBox.Show(
                    Strings.StartupFailed,
                    Strings.AppName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            return 2;
        }
    }

    private static int FailStorage(string? detail, bool silent)
    {
        if (!silent)
        {
            MessageBox.Show(
                Strings.StorageUnavailable(detail),
                Strings.AppName,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        return 2;
    }
}
