// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace NetDisc.Core.Switching;

/// <summary>Answers whether the process runs inside a remote desktop session.</summary>
public interface ISessionProbe
{
    /// <summary>True when the session is remote, for example a Remote Desktop session.</summary>
    bool IsRemoteSession { get; }
}

/// <summary>
/// Reads the Windows session flag. Only the console and Remote Desktop split is
/// visible through <c>GetSystemMetrics(SM_REMOTESESSION)</c>: a third-party
/// remote control tool that drives the console session is not detected, and the
/// documentation says so.
/// </summary>
public sealed class WindowsSessionProbe : ISessionProbe
{
    private const int RemoteSessionMetric = 0x1000;

    /// <inheritdoc />
    public bool IsRemoteSession => GetSystemMetrics(RemoteSessionMetric) != 0;

    // Source generated interop needs AllowUnsafeBlocks, which this assembly
    // turns off on purpose. The classic attribute has no unsafe requirement and
    // this is a single flat integer call.
#pragma warning disable SYSLIB1054
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
#pragma warning restore SYSLIB1054
}
