using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using ComposeSharp.Api;
using Microsoft.Win32.SafeHandles;

namespace ComposeSharp.Engine.Internal;

/// <summary>Filesystem primitives for publishing a completed archive without copying over the target.</summary>
internal static class ExportFileSystem
{
    internal const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const int BufferSize = 81920;
    private const FileOptions TransferOptions = FileOptions.Asynchronous | FileOptions.SequentialScan;
    private const int LinuxNoData = 61;
    private const int LinuxNotSupported = 95;

    internal static void ValidateDestination(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            ValidateWindowsPath(path);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(AsWindowsExtendedPath(path)); }
            catch (FileNotFoundException) { return; }

            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
                return;
        }
        else if (OperatingSystem.IsLinux())
        {
            // statx with AT_SYMLINK_NOFOLLOW examines the entry without opening special files.
            const int currentDirectory = -100;
            const int noFollow = 0x100;
            const uint statxType = 1;
            LinuxStatx stat;
            try
            {
                if (Statx(currentDirectory, path, noFollow, statxType, out stat) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == 2) return; // ENOENT
                    if (error == 38) throw new PlatformNotSupportedException("Container export requires Linux statx.");
                    throw new IOException("Could not inspect the export output.", new Win32Exception(error));
                }
            }
            catch (EntryPointNotFoundException error)
            {
                throw new PlatformNotSupportedException("Container export requires libc with statx support.", error);
            }
            if ((stat.Mask & statxType) != 0 && (stat.Mode & 0xf000) == 0x8000) return; // S_IFREG
        }
        else
        {
            throw new PlatformNotSupportedException("Atomic private container export is supported on Linux and Windows.");
        }
        throw new IOException("The export output must be absent or a regular file, not a link or special file.");
    }

    internal static FileStream CreatePrivateTemporary(string path)
    {
        if (OperatingSystem.IsWindows()) return CreateWindowsTemporary(path);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = BufferSize,
            Options = TransferOptions,
            UnixCreateMode = PrivateMode
        });
    }

    internal static void VerifyPrivateTemporary(FileStream stream)
    {
        if (OperatingSystem.IsWindows())
        {
            VerifyWindowsTemporary(stream);
            return;
        }
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();

        // A directory default ACL can install named entries with an empty group mask even for a
        // 0600 create. Drop them before writing, then normalize and check the mode on the open inode.
        if (RemoveAccessAcl(stream.SafeFileHandle, "system.posix_acl_access") != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is not LinuxNoData and not LinuxNotSupported)
                throw new IOException("Could not remove the export temporary file's inherited access ACL.", new Win32Exception(error));
        }

        File.SetUnixFileMode(stream.SafeFileHandle, PrivateMode);
        if (File.GetUnixFileMode(stream.SafeFileHandle) != PrivateMode)
            throw new IOException("The export temporary file could not be restricted to mode 0600.");
    }

    internal static void Commit(string temporary, string path)
    {
        // Neither primitive enables cross-device copy/delete. A failed replacement request can be
        // ambiguous (for example, a remote filesystem can retry after losing a successful reply).
        if (OperatingSystem.IsWindows()
            ? MoveFileEx(AsWindowsExtendedPath(temporary), AsWindowsExtendedPath(path), 1) // REPLACE_EXISTING only
            : Rename(temporary, path) == 0)
            return;

        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        throw new ComposeExportCommitOutcomeUnknownException(
            "The export replacement did not report success; inspect the output before retrying.", error);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsTemporary(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("Could not determine the export file owner.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(AsWindowsExtendedPath(path)).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions,
            FileShare.None, BufferSize, TransferOptions, security);
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyWindowsTemporary(FileStream stream)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        var security = stream.GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (user is null || !user.Equals(security.GetOwner(typeof(SecurityIdentifier))) ||
            !security.AreAccessRulesProtected || rules.Count != 1 ||
            rules[0] is not FileSystemAccessRule { AccessControlType: AccessControlType.Allow, IsInherited: false } rule ||
            !user.Equals(rule.IdentityReference))
            throw new IOException("The export temporary file could not be restricted to its owner.");
    }

    private static void ValidateWindowsPath(string path)
    {
        // Normal drive-qualified paths only: no device namespaces, alternate streams or UNC paths.
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(3).Contains(':'))
            throw new IOException("The export output must be a local drive path, not a device or stream.");
        foreach (var component in path[3..].Split('\\'))
        {
            if (component.Length == 0 || component.EndsWith('.') || component.EndsWith(' ') ||
                IsWindowsDeviceName(component.Split('.', 2)[0].TrimEnd(' ')))
                throw new IOException("The export output must use normal Windows file and directory names.");
        }
    }

    private static bool IsWindowsDeviceName(string name)
    {
        var upper = name.ToUpperInvariant();
        return upper is "AUX" or "CON" or "CONIN$" or "CONOUT$" or "NUL" or "PRN" ||
            upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) ||
                upper.StartsWith("LPT", StringComparison.Ordinal)) &&
            (char.IsAsciiDigit(upper[3]) || upper[3] is '¹' or '²' or '³');
    }

    private static string AsWindowsExtendedPath(string path) => @"\\?\" + path;

    // Linux statx is fixed-width on all architectures; only these fields from linux/stat.h are needed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStatx stat);

    [DllImport("libc", EntryPoint = "fremovexattr", SetLastError = true)]
    private static extern int RemoveAccessAcl(SafeFileHandle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", ExactSpelling = true, CharSet = CharSet.Unicode,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);
}
