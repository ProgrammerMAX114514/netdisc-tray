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

        FileAppLog? log = null;

        // Top level boundary: directory preparation, log creation and the tray
        // itself all run inside this try. A failure before the log exists is
        // still reported without it and returns a non-zero code instead of
        // disappearing before a tray icon appears.
        try
        {
            var storage = new WindowsStorageSecurity();
            var preparation = StartupBootstrap.Prepare(
                storage,
                AppPaths.RootDirectory,
                AppPaths.LogDirectory,
                directory => new FileAppLog(directory));

            if (!preparation.Succeeded)
            {
                return FailStartup(preparation.FailedStage, preparation.Detail, silent);
            }

            var appLog = preparation.Log!;
            log = appLog;

            AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
                appLog.LogError("app.unhandled", eventArgs.ExceptionObject as Exception);

            TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
            {
                appLog.LogError("task.unobserved", eventArgs.Exception);
                eventArgs.SetObserved();
            };

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, eventArgs) => appLog.LogError("ui.unhandled", eventArgs.Exception);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using var guard = new SingleInstanceGuard(MutexName);

            if (!guard.IsFirstInstance)
            {
                appLog.LogInfo("app.already_running");

                if (forceEnableAll)
                {
                    TryShowMessage(Strings.ForceEnableAllNeedsExit, MessageBoxIcon.Information);
                }
                else if (!silent)
                {
                    TryShowMessage(Strings.AlreadyRunning, MessageBoxIcon.Information);
                }

                return 1;
            }

            var migration = LegacyJournalMigrator.Migrate(
                AppPaths.LegacyStateFile,
                AppPaths.StateFile,
                AppPaths.LegacyBackupDirectory,
                storage,
                appLog);

            if (migration.Outcome == LegacyMigrationOutcome.Failed)
            {
                if (!silent)
                {
                    TryShowMessage(Strings.LegacyJournalMigrationFailed, MessageBoxIcon.Error);
                }

                return 2;
            }

            var sessionProbe = new WindowsSessionProbe();

            appLog.LogInfo(
                "app.start",
                ("version", AppInfo.Version),
                ("remote_session", sessionProbe.IsRemoteSession),
                ("allow_remote", allowRemote));

            var catalog = new WindowsAdapterCatalog(appLog);
            var journal = new StateJournal(AppPaths.StateFile, appLog);
            var processRunner = new ProcessRunner();
            var switcher = new NetshAdapterSwitcher(processRunner, catalog, appLog);
            var autostart = new AutostartManager(new WindowsTaskScheduler(), appLog);

            // The coordinator outlives reconciliation: the tray menu calls the
            // same instance, so a click and a startup recovery can never run at
            // the same time.
            using var coordinator = new ToggleCoordinator(catalog, switcher, journal, appLog, sessionProbe, allowRemote);

            // Explicit escape hatch: enable every disabled physical adapter and
            // clear the journal, then exit without showing a tray. The exit code
            // tells the caller whether every adapter was verified enabled.
            if (forceEnableAll)
            {
                var forced = coordinator.ForceEnableAllAsync().GetAwaiter().GetResult();

                appLog.LogInfo(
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
                appLog.LogInfo(
                    "app.recovery",
                    ("outcome", recovery.Outcome.ToString()),
                    ("detail", recovery.Detail));
            }

            using var context = new TrayApplicationContext(appLog, catalog, coordinator, autostart);
            Application.Run(context);

            appLog.LogInfo("app.stopped");
            return 0;
        }
        catch (Exception exception)
        {
            // Top level boundary: an exception here must never escape as an
            // unhandled crash, because the tray icon would disappear silently.
            if (log is not null)
            {
                log.LogError("app.start_failed", exception);
            }

            if (!silent)
            {
                TryShowMessage(
                    log is null ? Strings.StartupFailedNoLog : Strings.StartupFailed,
                    MessageBoxIcon.Error);
            }

            return 2;
        }
        finally
        {
            log?.Dispose();
        }
    }

    private static int FailStartup(StartupStage stage, string? detail, bool silent)
    {
        if (!silent)
        {
            TryShowMessage(
                stage == StartupStage.Log ? Strings.LogUnavailable : Strings.StorageUnavailable(detail),
                MessageBoxIcon.Error);
        }

        return 2;
    }

    private static void TryShowMessage(string message, MessageBoxIcon icon)
    {
        try
        {
            MessageBox.Show(
                message,
                Strings.AppName,
                MessageBoxButtons.OK,
                icon);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The fallback UI must not turn into a second unhandled failure; the
            // non-zero exit code still reports that startup did not succeed.
        }
    }
}
