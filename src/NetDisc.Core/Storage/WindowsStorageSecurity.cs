// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NetDisc.Core.Storage;

/// <summary>
/// Windows implementation of the protected storage policy: native directory
/// creation with an explicit security descriptor, handle based reparse point
/// checks and readback of owner, DACL and the mandatory integrity label.
/// </summary>
public sealed class WindowsStorageSecurity : IStorageSecurity
{
    private const uint ErrorFileNotFound = 2;
    private const uint ErrorPathNotFound = 3;
    private const uint ErrorAlreadyExists = 183;

    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;

    private const uint SeFileObject = 1;
    private const uint LabelSecurityInformation = 0x00000010;
    private const uint SddlRevision1 = 1;
    private const uint VolumeNameDos = 0;

    private const uint TokenAdjustPrivileges = 0x00000020;
    private const uint TokenQuery = 0x00000008;
    private const int SePrivilegeEnabled = 0x00000002;
    private const int ErrorNotAllAssigned = 1300;
    private const int ErrorPrivilegeNotHeld = 1314;

    /// <inheritdoc />
    public StorageDirectorySnapshot Inspect(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        using var handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var error = (uint)Marshal.GetLastWin32Error();

            if (error is ErrorFileNotFound or ErrorPathNotFound)
            {
                return new StorageDirectorySnapshot(
                    Exists: false,
                    IsDirectory: false,
                    IsReparsePoint: false,
                    FinalPath: null,
                    OwnerSid: null,
                    AccessRulesProtected: false,
                    AccessRules: Array.Empty<StorageAccessRule>(),
                    IntegritySddl: null);
            }

            throw new Win32Exception((int)error);
        }

        if (!GetFileInformationByHandle(handle, out var information))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var isDirectory = (information.FileAttributes & FileAttributeDirectory) != 0;
        var isReparsePoint = (information.FileAttributes & FileAttributeReparsePoint) != 0;

        if (!isDirectory || isReparsePoint)
        {
            return new StorageDirectorySnapshot(
                Exists: true,
                IsDirectory: isDirectory,
                IsReparsePoint: isReparsePoint,
                FinalPath: null,
                OwnerSid: null,
                AccessRulesProtected: false,
                AccessRules: Array.Empty<StorageAccessRule>(),
                IntegritySddl: null);
        }

        var finalPath = ReadFinalPath(handle);
        var directorySecurity = new DirectoryInfo(path).GetAccessControl(
            AccessControlSections.Access | AccessControlSections.Owner);
        var owner = directorySecurity.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        var rules = new List<StorageAccessRule>();

        foreach (FileSystemAccessRule rule in directorySecurity.GetAccessRules(
                     includeExplicit: true,
                     includeInherited: true,
                     targetType: typeof(SecurityIdentifier)))
        {
            var identity = rule.IdentityReference as SecurityIdentifier;

            if (identity is null)
            {
                continue;
            }

            rules.Add(new StorageAccessRule(
                identity.Value,
                (uint)rule.FileSystemRights,
                rule.AccessControlType == AccessControlType.Allow,
                rule.IsInherited,
                rule.InheritanceFlags.HasFlag(InheritanceFlags.ContainerInherit),
                rule.InheritanceFlags.HasFlag(InheritanceFlags.ObjectInherit),
                rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly),
                rule.PropagationFlags.HasFlag(PropagationFlags.NoPropagateInherit)));
        }

        return new StorageDirectorySnapshot(
            Exists: true,
            IsDirectory: true,
            IsReparsePoint: false,
            FinalPath: finalPath,
            OwnerSid: owner?.Value,
            AccessRulesProtected: directorySecurity.AreAccessRulesProtected,
            AccessRules: rules,
            IntegritySddl: ReadIntegrityLabel(path));
    }

    /// <inheritdoc />
    public bool TryCreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                ProtectedStorageLayout.ExpectedSecuritySddl,
                SddlRevision1,
                out var descriptor,
                out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            // The security descriptor carries an explicit owner
            // (Administrators) and a mandatory label SACL. Windows requires
            // SeRestorePrivilege for the first and SeSecurityPrivilege for the
            // second; the elevated process holds both but they start disabled.
            using var restore = EnablePrivilege("SeRestorePrivilege");
            using var security = EnablePrivilege("SeSecurityPrivilege");

            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false,
            };

            if (CreateDirectoryW(path, ref attributes))
            {
                return true;
            }

            var error = (uint)Marshal.GetLastWin32Error();

            if (error == ErrorAlreadyExists)
            {
                return false;
            }

            throw new Win32Exception((int)error);
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }

    private static string ReadFinalPath(SafeFileHandle handle)
    {
        var capacity = 512;

        while (true)
        {
            var buffer = new char[capacity];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)capacity, VolumeNameDos);

            if (length == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (length < capacity)
            {
                return new string(buffer, 0, (int)length);
            }

            capacity = (int)length + 1;
        }
    }

    private static string? ReadIntegrityLabel(string path)
    {
        using var security = EnablePrivilege("SeSecurityPrivilege");

        var error = GetNamedSecurityInfoW(
            path,
            SeFileObject,
            LabelSecurityInformation,
            out _,
            out _,
            out _,
            out var sacl,
            out var securityDescriptor);

        if (error != 0)
        {
            throw new Win32Exception(unchecked((int)error));
        }

        try
        {
            if (sacl == IntPtr.Zero)
            {
                return null;
            }

            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(
                    securityDescriptor,
                    SddlRevision1,
                    LabelSecurityInformation,
                    out var label,
                    out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                return Marshal.PtrToStringUni(label);
            }
            finally
            {
                _ = LocalFree(label);
            }
        }
        finally
        {
            if (securityDescriptor != IntPtr.Zero)
            {
                _ = LocalFree(securityDescriptor);
            }
        }
    }

    private static PrivilegeScope EnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        TokenPrivileges previous = default;

        try
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out var luid))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var state = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Privilege = luid,
                Attributes = SePrivilegeEnabled,
            };

            Marshal.SetLastPInvokeError(0);

            if (!AdjustTokenPrivileges(
                    token,
                    disableAllPrivileges: false,
                    ref state,
                    Marshal.SizeOf<TokenPrivileges>(),
                    out previous,
                    out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var error = Marshal.GetLastPInvokeError();

            if (error == ErrorNotAllAssigned)
            {
                throw new Win32Exception(
                    ErrorPrivilegeNotHeld,
                    "The process token does not hold " + privilegeName + ".");
            }

            var scope = new PrivilegeScope(token, previous);
            token = IntPtr.Zero;
            return scope;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                _ = CloseHandle(token);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;

        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public int PrivilegeCount;

        public Luid Privilege;

        public int Attributes;
    }

    private sealed class PrivilegeScope : IDisposable
    {
        private IntPtr _token;
        private readonly TokenPrivileges _previous;

        public PrivilegeScope(IntPtr token, TokenPrivileges previous)
        {
            _token = token;
            _previous = previous;
        }

        public void Dispose()
        {
            if (_token == IntPtr.Zero)
            {
                return;
            }

            var token = _token;
            _token = IntPtr.Zero;

            try
            {
                if (_previous.PrivilegeCount > 0)
                {
                    var previous = _previous;
                    _ = AdjustTokenPrivileges(
                        token,
                        disableAllPrivileges: false,
                        ref previous,
                        Marshal.SizeOf<TokenPrivileges>(),
                        out _,
                        out _);
                }
            }
            catch (Exception exception) when (exception is EntryPointNotFoundException)
            {
                // Nothing to restore when the privilege call itself is absent.
            }
            finally
            {
                _ = CloseHandle(token);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;

        public IntPtr SecurityDescriptor;

        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;

        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;

        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;

        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;

        public uint VolumeSerialNumber;

        public uint FileSizeHigh;

        public uint FileSizeLow;

        public uint NumberOfLinks;

        public uint FileIndexHigh;

        public uint FileIndexLow;
    }

    // Classic DllImport is used because LibraryImport needs AllowUnsafeBlocks,
    // which NetDisc.Core turns off on purpose. The handles are passed to
    // SafeFileHandle and every pointer returned by the security APIs is freed
    // with LocalFree in a finally block.
#pragma warning disable SYSLIB1054
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(
        string lpPathName,
        ref SecurityAttributes lpSecurityAttributes);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSddlRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor,
        uint requestedStringSddlRevision,
        uint securityInformation,
        out IntPtr stringSecurityDescriptor,
        out uint stringSecurityDescriptorLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(
        string pObjectName,
        uint objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(
        string? lpSystemName,
        string lpName,
        out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState,
        int bufferLength,
        out TokenPrivileges previousState,
        out int returnLength);
#pragma warning restore SYSLIB1054
}
