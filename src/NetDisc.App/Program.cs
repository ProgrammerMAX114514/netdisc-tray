// SPDX-License-Identifier: Apache-2.0

using System;
using System.Windows.Forms;
using NetDisc.Core;
using NetDisc.Core.Adapters;
using NetDisc.Core.Logging;

namespace NetDisc.App;

internal static class Program
{
    private const string MutexName = @"Global\NetDiscTray.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        AppPaths.EnsureCreated();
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

        var silent = Array.Exists(
            args,
            argument => string.Equals(argument, "--autostart", StringComparison.OrdinalIgnoreCase));

        try
        {
            using var guard = new SingleInstanceGuard(MutexName);

            if (!guard.IsFirstInstance)
            {
                log.LogInfo("app.already_running");
                if (!silent)
                {
                    MessageBox.Show(
                        Strings.AlreadyRunning,
                        Strings.AppName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }

                return 1;
            }

            log.LogInfo("app.start", ("version", typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown"));

            using var context = new TrayApplicationContext(log, new WindowsAdapterCatalog());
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
}
