// SPDX-License-Identifier: Apache-2.0

using System;

namespace NetDisc.Core.Logging;

/// <summary>
/// Minimal structured log. Fields are written as <c>key=value</c> pairs so that
/// a log line stays readable and greppable without a parsing library.
/// </summary>
/// <remarks>
/// Implementations must never throw: logging failures are downgraded to a no-op
/// so that a full disk cannot take the tray application down.
/// </remarks>
public interface IAppLog
{
    /// <summary>Records a normal event.</summary>
    void LogInfo(string eventName, params (string Key, object? Value)[] fields);

    /// <summary>Records an unexpected but recoverable event.</summary>
    void LogWarning(string eventName, params (string Key, object? Value)[] fields);

    /// <summary>Records a failure, optionally with an exception.</summary>
    void LogError(string eventName, Exception? exception, params (string Key, object? Value)[] fields);
}
