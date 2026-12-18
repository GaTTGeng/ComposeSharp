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
