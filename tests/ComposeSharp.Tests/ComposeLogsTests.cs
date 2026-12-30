using System.Buffers.Binary;
using System.Net;
using System.Text;
using ComposeSharp.Api;
using ComposeSharp.Engine;

namespace ComposeSharp.Tests;

// Console.Out is process-wide; do not redirect it while another collection is running.
[CollectionDefinition("Logs console", DisableParallelization = true)]
public sealed class LogsConsoleCollection { }

[Collection("Logs console")]
public sealed class ComposeLogsTests
{
    private static readonly ComposeProjectContext Context = new()
    {
        ProjectName = "logs-project",
        WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dependencies"),
        SocketPath = "unix:///not-a-live-daemon.sock"
    };

    private static ComposeLogsOptions Options(bool follow) =>
        new() { Services = ["app"], Tail = "7", Follow = follow };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LogsAsync_ForwardsFollowAndFinishesAtEof(bool follow, bool callback)
    {
        var frames = Frames((2, "err-one\n"), (1, "out-one\nout-two\n"), (2, "err-end"));
        Uri? requested = null;
        var service = DockerService(uri => { requested = uri; return new MemoryStream(frames); });
        var sink = callback ? new Recorder() : null;

        using var console = new ConsoleCapture();
        await service.LogsAsync(Context, Options(follow), sink).WaitAsync(TimeSpan.FromSeconds(5));

        AssertLogRequest(requested!, follow);
        if (sink != null)
        {
            Assert.Equal(new[] { ("app", "err-one", true), ("app", "out-one", false),
                ("app", "out-two", false), ("app", "err-end", true) }, sink.Lines);
            Assert.Equal(new[] { "app" }, sink.Completed);
            Assert.Equal("", console.Text);
        }
        else
        {
            var live = string.Join(Environment.NewLine, "err-one", "out-one", "out-two", "err-end", "");
            Assert.Equal(follow ? live : "out-one\nout-two\nerr-one\nerr-end", console.Text);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LogsAsync_CancelsBlockedReadWithoutReportingCompletion(bool follow, bool callback)
    {
        using var stream = new BlockingStream(Frames((1, "ready\n")));
        Uri? requested = null;
        var service = DockerService(uri => { requested = uri; return stream; });
        var sink = callback ? new Recorder() : null;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new ConsoleCapture();
        var logs = service.LogsAsync(Context, Options(follow), sink, cancellation.Token);

        await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var beforeCancellation = console.Text;
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => logs.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        AssertLogRequest(requested!, follow);
        Assert.Equal(follow && !callback ? "ready" + Environment.NewLine : "", beforeCancellation);
        Assert.True(stream.Disposed);
        if (sink != null)
        {
            Assert.Equal(new[] { ("app", "ready", false) }, sink.Lines);
            Assert.Empty(sink.Completed);
        }
    }

    [Fact]
    public async Task LogsAsync_FollowsSecondContainerWhileFirstIsQuiet()
    {
        using var first = new BlockingStream([]);
        using var second = new BlockingStream(Frames((1, "second\n")));
        var service = DockerService(uri => uri.AbsolutePath == "/containers/box/logs" ? first : second, secondContainer: true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var console = new ConsoleCapture();
        var logs = service.LogsAsync(Context, Options(true), cancellationToken: cancel.Token);

        await Task.WhenAll(first.Blocked.Task, second.Blocked.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("second" + Environment.NewLine, console.Text);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => logs.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(first.Disposed);
        Assert.True(second.Disposed);
    }

    [Fact]
    public async Task LogsAsync_FaultInOneReaderCancelsQuietSibling()
    {
        using var quiet = new BlockingStream([]);
        // A truncated Docker frame is an input error, not a clean EOF or cancellation.
        var service = DockerService(uri => uri.AbsolutePath == "/containers/box/logs"
            ? quiet : new MemoryStream([1, 0, 0]), secondContainer: true);
        var sink = new Recorder();

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            service.LogsAsync(Context, Options(true), sink).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(quiet.Blocked.Task.IsCompleted);
        Assert.True(quiet.Disposed);
        Assert.Empty(sink.Completed);
    }

    private static ComposeService DockerService(Func<Uri, Stream> open, bool secondContainer = false) =>
        DockerResponseTransport.CreateService((uri, _) =>
        {
            const string box = """{"Id":"box","Labels":{"com.docker.compose.service":"app"}}""";
            const string other = """{"Id":"other","Labels":{"com.docker.compose.service":"app"}}""";
            HttpContent content = uri.AbsolutePath switch
            {
                "/containers/json" => new StringContent("[" + box + (secondContainer ? "," + other : "") + "]", Encoding.UTF8, "application/json"),
                "/containers/box/logs" or "/containers/other/logs" => new StreamContent(open(uri)),
                _ => throw new InvalidOperationException($"Unexpected request: {uri}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });

    private static void AssertLogRequest(Uri uri, bool follow)
    {
        var query = uri.Query.TrimStart('?').Split('&').Select(x => x.Split('=', 2))
            .ToDictionary(x => x[0], x => x[1]);
        Assert.Equal(follow ? "1" : "0", query.GetValueOrDefault("follow", "0"));
        Assert.Equal("1", query["stdout"]);
        Assert.Equal("1", query["stderr"]);
        Assert.Equal("7", query["tail"]);
    }

    private static byte[] Frames(params (byte Target, string Text)[] frames)
    {
        using var bytes = new MemoryStream();
        foreach (var (target, text) in frames)
        {
            var payload = Encoding.UTF8.GetBytes(text);
            var header = new byte[8];
            header[0] = target;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), payload.Length);
            bytes.Write(header);
            bytes.Write(payload);
        }
        return bytes.ToArray();
    }

    private sealed class Recorder : ILogConsumer
    {
        public List<(string, string, bool)> Lines { get; } = [];
        public List<string> Completed { get; } = [];
        public void OnLog(string serviceName, string message, bool isStdErr) => Lines.Add((serviceName, message, isStdErr));
        public void OnLogComplete(string serviceName) => Completed.Add(serviceName);
        public void OnStatus(string serviceName, string message) { }
    }

    private sealed class ConsoleCapture : IDisposable
    {
        private readonly TextWriter _original = Console.Out;
        private readonly StringWriter _writer = new();
        public ConsoleCapture() => Console.SetOut(_writer);
        public string Text => _writer.ToString();
        public void Dispose() { Console.SetOut(_original); _writer.Dispose(); }
    }

    private sealed class BlockingStream(byte[] initial) : Stream
    {
        private readonly MemoryStream _prefix = new(initial);
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_prefix.Position < _prefix.Length) return await _prefix.ReadAsync(buffer, token);
            Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected cancellation");
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { Disposed = true; _prefix.Dispose(); }
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
