using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using ComposeSharp.Api;
using ComposeSharp.Engine.Internal;

namespace ComposeSharp.Tests;

public sealed class ContainerExportTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("compose-export-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteExportPublishesOnlyTheNewBytes(bool destinationExists)
    {
        var path = CreateDestination(destinationExists);
        byte[] replacement = [1, 2, 3];

        await ContainerExport.WriteAsync(new MemoryStream(replacement), path, default);

        Assert.Equal(replacement, await File.ReadAllBytesAsync(path));
        AssertOwnerOnly(path);
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(_directory)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InterruptedCopyKeepsDestinationAndCleansTemporaryFile(bool destinationExists, bool cancel)
    {
        var path = CreateDestination(destinationExists);
        using var cancellation = new CancellationTokenSource();
        var archive = new InterruptedStream(cancel ? cancellation : null);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ContainerExport.WriteAsync(archive, path, cancellation.Token));
        else
            Assert.Equal("export interrupted", (await Assert.ThrowsAsync<IOException>(
                () => ContainerExport.WriteAsync(archive, path, default))).Message);

        Assert.True(archive.PrefixRead);
        Assert.True(archive.Disposed);
        AssertUnchanged(path, destinationExists);
    }

    [Fact]
    public async Task FailedStreamCompletionDoesNotReplaceDestination()
    {
        var path = CreateDestination(true);

        var error = await Assert.ThrowsAsync<IOException>(
            () => ContainerExport.WriteAsync(new FailedCompletionStream(), path, default));

        Assert.Equal("export completion failed", error.Message);
        AssertUnchanged(path, destinationExists: true);
    }

    [Fact]
    public async Task StagingIsPrivateBeforeTheTransferStarts()
    {
        var path = CreateDestination(true);
        await ContainerExport.WriteAsync(new ObservedArchive([42], () =>
        {
            var staged = Assert.Single(Directory.EnumerateFiles(_directory, ".compose-export-*.tmp"));
            if (OperatingSystem.IsLinux())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(staged));
            Assert.Equal("original", File.ReadAllText(path));
            return Task.CompletedTask;
        }), path, default);
        AssertOwnerOnly(path);
    }

    [Fact]
    public async Task ReplacementLeavesTheOtherHardLinkPointingAtTheOldBytes()
    {
        var path = CreateDestination(true);
        var otherName = Path.Combine(_directory, "other.tar");
        var linked = OperatingSystem.IsWindows() ? WindowsHardLink(otherName, path, IntPtr.Zero) : LinuxHardLink(path, otherName) == 0;
        Assert.True(linked, $"Could not create test hard link: {Marshal.GetLastPInvokeError()}");

        await ContainerExport.WriteAsync(new MemoryStream([42]), path, default);

        Assert.Equal(new byte[] { 42 }, await File.ReadAllBytesAsync(path));
        Assert.Equal("original", File.ReadAllText(otherName));
    }

    [Fact]
    public async Task ReplacementDoesNotCopyTheOldLinuxAccessAcl()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = CreateDestination(true);
        var acl = new byte[44]; // POSIX xattr version plus owner, named user, group, mask and other.
        BinaryPrimitives.WriteUInt32LittleEndian(acl, 2);
        WriteAclEntry(acl.AsSpan(4), 1, 6, uint.MaxValue);
        WriteAclEntry(acl.AsSpan(12), 2, 4, EffectiveUserId());
        WriteAclEntry(acl.AsSpan(20), 4, 0, uint.MaxValue);
        WriteAclEntry(acl.AsSpan(28), 16, 4, uint.MaxValue);
        WriteAclEntry(acl.AsSpan(36), 32, 0, uint.MaxValue);
        var result = SetLinuxAcl(path, "system.posix_acl_access", acl, (nuint)acl.Length, 0);
        var error = Marshal.GetLastPInvokeError();
        if (result != 0 && error == 95) return; // Filesystem does not implement POSIX ACLs.
        Assert.True(result == 0, $"Could not install test ACL: {error}");
        Assert.True(GetLinuxAcl(path, "system.posix_acl_access", IntPtr.Zero, 0) > 0);

        await ContainerExport.WriteAsync(new MemoryStream([42]), path, default);

        Assert.Equal((nint)(-1), GetLinuxAcl(path, "system.posix_acl_access", IntPtr.Zero, 0));
        Assert.Equal(61, Marshal.GetLastPInvokeError()); // ENODATA
        AssertOwnerOnly(path);
    }

    [Fact]
    public async Task SymbolicLinkOutputIsRejectedAndItsTargetIsNotModified()
    {
        var original = CreateDestination(true);
        var link = Path.Combine(_directory, "link.tar");
        File.CreateSymbolicLink(link, original);

        var archive = new ObservedArchive([42], () => throw new InvalidOperationException("A link must not start the archive copy."));
        await Assert.ThrowsAsync<IOException>(() => ContainerExport.WriteAsync(archive, link, default));

        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal("original", File.ReadAllText(original));
        Assert.Empty(Directory.EnumerateFiles(_directory, ".compose-export-*.tmp"));
    }

    [Fact]
    public async Task DirectoryOutputIsRejected()
    {
        var path = CreateDestination(false);
        Directory.CreateDirectory(path);
        await Assert.ThrowsAsync<IOException>(() => ContainerExport.WriteAsync(new MemoryStream([42]), path, default));
        Assert.True(Directory.Exists(path));
        Assert.Empty(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public async Task LinuxNamedPipeIsRejectedWithoutOpeningIt()
    {
        if (!OperatingSystem.IsLinux()) return;
        var path = CreateDestination(false);
        Assert.Equal(0, MakeLinuxFifo(path, 0x180));
        await Assert.ThrowsAsync<IOException>(() => ContainerExport.WriteAsync(new MemoryStream([42]), path, default));
    }

    [Fact]
    public async Task ConcurrentExportsPublishWholeArchivesInCommitOrder()
    {
        var path = CreateDestination(true);
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = ContainerExport.WriteAsync(new ObservedArchive([1, 1, 1], () =>
        {
            firstReady.SetResult();
            return firstMayFinish.Task;
        }), path, default);
        var second = ContainerExport.WriteAsync(new ObservedArchive([2, 2], () =>
        {
            secondReady.SetResult();
            return secondMayFinish.Task;
        }), path, default);
        try
        {
            await Task.WhenAll(firstReady.Task, secondReady.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("original", File.ReadAllText(path));
            secondMayFinish.SetResult();
            await second;
            Assert.Equal(new byte[] { 2, 2 }, await File.ReadAllBytesAsync(path));
            firstMayFinish.SetResult();
            await first;
            Assert.Equal(new byte[] { 1, 1, 1 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            firstMayFinish.TrySetResult();
            secondMayFinish.TrySetResult();
            await Task.WhenAll(first, second);
        }
        Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(_directory)));
    }

    [Fact]
    public async Task CancellationAtTransferCompletionDoesNotReplaceTheDestination()
    {
        var path = CreateDestination(true);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ContainerExport.WriteAsync(
            new CompletionCallbackArchive(cancellation.Cancel), path, cancellation.Token));
        AssertUnchanged(path, destinationExists: true);
    }

    [Fact]
    public void NativeReplacementErrorIsDistinguishedFromPrecommitFailure()
    {
        var path = CreateDestination(true);
        var missingStagedPath = Path.Combine(_directory, "missing.tar");
        Assert.Throws<ComposeExportCommitOutcomeUnknownException>(() => ExportFileSystem.Commit(missingStagedPath, path));
        AssertUnchanged(path, destinationExists: true);
    }

    private static void AssertOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new FileInfo(path).GetAccessControl();
            Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
            Assert.True(security.AreAccessRulesProtected);
            var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
            Assert.Equal(identity.User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.False(rule.IsInherited);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    private static void WriteAclEntry(Span<byte> entry, ushort tag, ushort permissions, uint user)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(entry, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], permissions);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], user);
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinuxHardLink([MarshalAs(UnmanagedType.LPUTF8Str)] string oldPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WindowsHardLink(string newPath, string oldPath, IntPtr attributes);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeLinuxFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUserId();

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetLinuxAcl([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, byte[] value, nuint size, int flags);

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetLinuxAcl([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, IntPtr value, nuint size);

    private sealed class ObservedArchive(byte[] data, Func<Task> beforeCopy) : MemoryStream(data)
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await beforeCopy();
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }
    }

    private sealed class CompletionCallbackArchive(Action onCompletion) : MemoryStream([42])
    {
        public override ValueTask DisposeAsync()
        {
            onCompletion();
            return base.DisposeAsync();
        }
    }

    private string CreateDestination(bool exists)
    {
        var path = Path.Combine(_directory, "filesystem.tar");
        if (exists)
            File.WriteAllText(path, "original");
        return path;
    }

    private void AssertUnchanged(string path, bool destinationExists)
    {
        if (destinationExists)
        {
            Assert.Equal("original", File.ReadAllText(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(_directory)));
        }
        else
        {
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.EnumerateFiles(_directory));
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class FailedCompletionStream() : MemoryStream([1, 2, 3])
    {
        public override ValueTask DisposeAsync() =>
            ValueTask.FromException(new IOException("export completion failed"));
    }

    private sealed class InterruptedStream(CancellationTokenSource? cancellation) : Stream
    {
        public bool PrefixRead { get; private set; }
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!PrefixRead)
            {
                PrefixRead = true;
                buffer.Span[0] = 42;
                return ValueTask.FromResult(1);
            }
            if (cancellation is not null)
            {
                cancellation.Cancel();
                return ValueTask.FromCanceled<int>(cancellationToken);
            }
            return ValueTask.FromException<int>(new IOException("export interrupted"));
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
