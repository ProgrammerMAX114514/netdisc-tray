// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;

namespace NetDisc.App;

/// <summary>
/// Keeps a single tray instance alive across logon sessions. A manual start and
/// the logon task can race, so the second process must exit quietly.
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private bool _disposed;

    public SingleInstanceGuard(string name)
    {
        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        IsFirstInstance = createdNew;
    }

    public bool IsFirstInstance { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (IsFirstInstance)
        {
            _mutex.ReleaseMutex();
        }

        _mutex.Dispose();
        GC.SuppressFinalize(this);
    }
}
