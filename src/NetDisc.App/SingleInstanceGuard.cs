// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;

namespace NetDisc.App;

/// <summary>
/// Keeps a single tray instance alive across logon sessions. A manual start and
/// the logon task can race, so the second process must exit quietly.
/// </summary>
/// <remarks>
/// Ownership is requested explicitly with a zero timeout instead of relying on
/// <c>initiallyOwned</c>. That flag makes the constructor decide what to do when
/// the named mutex already exists, and its behaviour differs between the case
/// where a live instance owns it and the case where a killed instance left it
/// abandoned. Here the two cases are separate branches that can each be read.
/// </remarks>
internal sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex? _mutex;
    private bool _disposed;

    public SingleInstanceGuard(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Mutex? mutex = null;
        bool isFirst;

        try
        {
            mutex = new Mutex(initiallyOwned: false, name);
            isFirst = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // The previous instance was killed without releasing the mutex. The
            // exception itself means ownership was granted to this thread, which
            // is exactly the state the crash recovery path has to survive, so
            // continue as the first instance rather than exiting.
            isFirst = true;
        }
        catch (UnauthorizedAccessException)
        {
            // A higher privileged instance owns the mutex and its security
            // descriptor denies this process. That is still "already running".
            isFirst = false;
        }

        _mutex = mutex;
        IsFirstInstance = isFirst;
    }

    public bool IsFirstInstance { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_mutex is null)
        {
            return;
        }

        if (IsFirstInstance)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ownership was lost before shutdown, so there is nothing to
                // release. Closing the handle is still required.
            }
        }

        _mutex.Dispose();
        GC.SuppressFinalize(this);
    }
}
