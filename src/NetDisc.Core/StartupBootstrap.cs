// SPDX-License-Identifier: Apache-2.0

using System;
using NetDisc.Core.Logging;
using NetDisc.Core.Storage;

namespace NetDisc.Core;

/// <summary>Stage that stopped startup before the tray was created.</summary>
public enum StartupStage
{
    /// <summary>Directories and log are ready.</summary>
    Ready,

    /// <summary>A protected data directory could not be prepared.</summary>
    Storage,

    /// <summary>The protected directories are ready but the log could not be opened.</summary>
    Log,
}

/// <summary>
/// Result of preparing the protected directories and the log. A failure here
/// is reported without the log, because the log may be what failed.
/// </summary>
/// <typeparam name="TLog">Concrete log type created by the caller.</typeparam>
/// <param name="Succeeded">True when the log is ready to use.</param>
/// <param name="Log">The created log when <paramref name="Succeeded"/> is true.</param>
/// <param name="FailedStage">Stage that failed, or <see cref="StartupStage.Ready"/>.</param>
/// <param name="Detail">Failure token without exception messages or paths.</param>
public sealed record StartupPreparation<TLog>(bool Succeeded, TLog? Log, StartupStage FailedStage, string? Detail)
    where TLog : class, IAppLog;

/// <summary>
/// Startup boundary for the protected directories and the log. Unexpected
/// storage exceptions and log creation failures become a result instead of
/// escaping, so the caller can still show a message and exit non-zero.
/// </summary>
public static class StartupBootstrap
{
    /// <summary>
    /// Ensures <paramref name="rootDirectory"/> and then <paramref name="logDirectory"/>
    /// satisfy the protected storage policy and creates the log in the latter.
    /// </summary>
    public static StartupPreparation<TLog> Prepare<TLog>(
        IStorageSecurity storage,
        string rootDirectory,
        string logDirectory,
        Func<string, TLog> logFactory)
        where TLog : class, IAppLog
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(logFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);

        var root = Ensure(storage, rootDirectory, "root_failed");

        if (!root.Succeeded)
        {
            return new StartupPreparation<TLog>(false, null, StartupStage.Storage, root.Detail);
        }

        var logs = Ensure(storage, logDirectory, "logs_failed");

        if (!logs.Succeeded)
        {
            return new StartupPreparation<TLog>(false, null, StartupStage.Storage, logs.Detail);
        }

        try
        {
            var log = logFactory(logDirectory);

            return log is null
                ? new StartupPreparation<TLog>(false, null, StartupStage.Log, "log_failed:null")
                : new StartupPreparation<TLog>(true, log, StartupStage.Ready, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new StartupPreparation<TLog>(false, null, StartupStage.Log, "log_failed:" + exception.GetType().Name);
        }
    }

    private static StorageSetupResult Ensure(IStorageSecurity storage, string directory, string prefix)
    {
        try
        {
            return ProtectedStorageLayout.EnsureDirectory(storage, directory);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new StorageSetupResult(false, prefix + ":" + exception.GetType().Name);
        }
    }
}
