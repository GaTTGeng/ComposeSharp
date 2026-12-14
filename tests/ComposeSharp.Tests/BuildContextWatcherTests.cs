// Rider inspection rationale: The inline lambda keeps the local assertion or callback context visible.
// ReSharper disable ConvertClosureToMethodGroup
// Rider inspection rationale: This synchronous path is intentionally used here; switching overloads changes fixture or call sequencing.
// ReSharper disable MethodHasAsyncOverload
// Rider inspection rationale: Cancellation is intentionally not part of this short-lived helper or test scenario.
// ReSharper disable MethodSupportsCancellation
using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Engine.Internal;

namespace ComposeSharp.Tests;

public sealed class BuildContextWatcherTests
{
    [Fact]
    public async Task ObserveAsync_WithNoBuildContextsCompletesImmediately()
    {
        await using var changes = BuildContextWatcher.ObserveAsync([], continuous: false).GetAsyncEnumerator();
        Assert.False(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ObserveAsync_WatchesAllContextsAndFansOutSharedChangesContinuously()
    {
        var root = CreateTempDirectory();
        var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        var separate = Directory.CreateDirectory(Path.Combine(root, "separate")).FullName;
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var changes = BuildContextWatcher.ObserveAsync(
                [new("zeta", shared), new("other", separate), new("alpha", shared)],
                continuous: true, () => ready.SetResult()).GetAsyncEnumerator();

            var first = changes.MoveNextAsync().AsTask();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var otherPath = Directory.CreateDirectory(Path.Combine(separate, "first")).FullName;
            Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("other", changes.Current.ServiceName);
            Assert.Equal(otherPath, changes.Current.Path);
            Assert.Equal("rebuild", changes.Current.Action);

            var sharedPath = Directory.CreateDirectory(Path.Combine(shared, "second")).FullName;
            Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("alpha", changes.Current.ServiceName);
            Assert.Equal(sharedPath, changes.Current.Path);
            Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("zeta", changes.Current.ServiceName);
            Assert.Equal(sharedPath, changes.Current.Path);

            var nextPath = Directory.CreateDirectory(Path.Combine(shared, "third")).FullName;
            Assert.True(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("alpha", changes.Current.ServiceName);
            Assert.Equal(nextPath, changes.Current.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObserveAsync_CancellationStopsWithoutReportingAChange(bool continuous)
    {
        var root = CreateTempDirectory();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var changes = BuildContextWatcher.ObserveAsync(
                [new("app", root)], continuous, () => ready.SetResult(), cancellation.Token).GetAsyncEnumerator();

            var pending = changes.MoveNextAsync().AsTask();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(cancellation.Token, exception.CancellationToken);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("change")]
    [InlineData("delete")]
    [InlineData("rename")]
    public async Task ObserveAsync_ReportsExistingEntryChanges(string operation)
    {
        var root = CreateTempDirectory();
        var original = Path.Combine(root, "original.txt");
        File.WriteAllText(original, "before");
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var changes = BuildContextWatcher.ObserveAsync(
                [new("app", root)], continuous: true, () => ready.SetResult()).GetAsyncEnumerator();
            var pending = changes.MoveNextAsync().AsTask();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var expectedPath = original;
            switch (operation)
            {
                case "change":
                    File.AppendAllText(original, "after");
                    break;
                case "delete":
                    File.Delete(original);
                    break;
                case "rename":
                    expectedPath = Path.Combine(root, "renamed.txt");
                    File.Move(original, expectedPath);
                    break;
            }

            Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal("app", changes.Current.ServiceName);
            Assert.Equal(expectedPath, changes.Current.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ObserveAsync_RejectsMissingContextBeforeStartingAnyWatcher()
    {
        var root = CreateTempDirectory();
        try
        {
            var missing = Path.Combine(root, "missing");
            await using var changes = BuildContextWatcher.ObserveAsync(
                [new("valid", root), new("broken", missing)], continuous: false).GetAsyncEnumerator();
            var exception = await Assert.ThrowsAsync<DirectoryNotFoundException>(
                () => changes.MoveNextAsync().AsTask());
            Assert.Contains("broken", exception.Message);
            Assert.Contains(missing, exception.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_DefaultReportsEachServiceOnceThenCompletes()
    {
        var root = CreateTempDirectory();
        try
        {
            var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            WriteCompose(root, """
                services:
                  worker:
                    build: ./other
                  web:
                    build: ./shared
                  api:
                    build: ./shared/
                  image:
                    image: example/image
                """);
            IComposeService service = new ComposeService();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var changes = service.WatchAsync(CreateContext(root)).GetAsyncEnumerator(timeout.Token);

            // The first service in the file is still quiet when the shared directory changes.
            var first = changes.MoveNextAsync().AsTask();
            Directory.CreateDirectory(Path.Combine(shared, "first"));
            Assert.True(await first);
            Assert.Equal("api", changes.Current.ServiceName);
            Assert.Equal(shared, changes.Current.Path);
            Assert.Equal("rebuild", changes.Current.Action);
            Assert.True(await changes.MoveNextAsync());
            Assert.Equal("web", changes.Current.ServiceName);
            Assert.Equal(shared, changes.Current.Path);

            Directory.CreateDirectory(Path.Combine(shared, "again"));
            Directory.CreateDirectory(Path.Combine(other, "last"));
            Assert.True(await changes.MoveNextAsync());
            Assert.Equal("worker", changes.Current.ServiceName);
            Assert.Equal(other, changes.Current.Path);
            Assert.False(await changes.MoveNextAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_ImplicitBuildContextRequiresContinuousOptIn()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteCompose(root, """
                services:
                  web:
                    build:
                      dockerfile: Dockerfile
                """);
            var service = new ComposeService();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using (var once = service.WatchAsync(CreateContext(root), new ComposeWatchOptions(), timeout.Token)
                             .GetAsyncEnumerator())
                Assert.False(await once.MoveNextAsync());

            await using var changes = service.WatchAsync(CreateContext(root),
                new ComposeWatchOptions { Continuous = true }, timeout.Token).GetAsyncEnumerator();
            var pending = changes.MoveNextAsync().AsTask();
            var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            Assert.True(await pending);
            Assert.Equal(first, changes.Current.Path);

            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            // Repeated notifications for the first entry are legal in continuous mode.
            do
            {
                Assert.True(await changes.MoveNextAsync());
                Assert.Equal("web", changes.Current.ServiceName);
            } while (changes.Current.Path != second);
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => changes.MoveNextAsync().AsTask());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_RejectsUnknownRequestedService()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteCompose(root, """
                services:
                  app:
                    image: example/app
                """);
            await using var changes = new ComposeService().WatchAsync(
                CreateContext(root), new ComposeWatchOptions { Services = ["missing"] }).GetAsyncEnumerator();
            var exception = await Assert.ThrowsAsync<ArgumentException>(() => changes.MoveNextAsync().AsTask());
            Assert.Contains("missing", exception.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_EmptyServiceSelectionCompletes()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteCompose(root, """
                services:
                  app:
                    build: ./missing
                """);
            await using var changes = new ComposeService().WatchAsync(
                CreateContext(root), new ComposeWatchOptions { Services = [] }).GetAsyncEnumerator();
            Assert.False(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_IgnoresInactiveProfileContextButExplicitSelectionIncludesIt()
    {
        var root = CreateTempDirectory();
        try
        {
            WriteCompose(root, """
                services:
                  app:
                    image: example/app
                  debug:
                    build: ./missing
                    profiles: [debug]
                """);
            var service = new ComposeService();
            await using (var changes = service.WatchAsync(CreateContext(root)).GetAsyncEnumerator())
                Assert.False(await changes.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));

            await using var explicitChanges = service.WatchAsync(
                CreateContext(root), new ComposeWatchOptions { Services = ["debug"] }).GetAsyncEnumerator();
            var exception = await Assert.ThrowsAsync<DirectoryNotFoundException>(
                () => explicitChanges.MoveNextAsync().AsTask());
            Assert.Contains("debug", exception.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_PruneIsRejectedBeforeLoadingProject()
    {
        var root = CreateTempDirectory();
        try
        {
            await using var changes = new ComposeService().WatchAsync(
                CreateContext(root), new ComposeWatchOptions { Prune = true }).GetAsyncEnumerator();
            await Assert.ThrowsAsync<NotSupportedException>(() => changes.MoveNextAsync().AsTask());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_PreCancelledTokenThrowsBeforeLoadingProject()
    {
        var root = CreateTempDirectory();
        try
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await using var changes = new ComposeService().WatchAsync(
                CreateContext(root), cancellationToken: cancellation.Token).GetAsyncEnumerator();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => changes.MoveNextAsync().AsTask());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WatchAsync_NoUpAndQuietObserveWithoutDockerConnection()
    {
        var root = CreateTempDirectory();
        try
        {
            var buildContext = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            WriteCompose(root, """
                services:
                  app:
                    build: ./app
                """);
            var context = CreateContext(root) with { SocketPath = "invalid://unreachable" };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var changes = new ComposeService().WatchAsync(context,
                new ComposeWatchOptions { NoUp = true, Quiet = true }, cancellation.Token).GetAsyncEnumerator();
            try
            {
                // Starting enumeration registers the watcher synchronously, avoiding a startup race.
                var pending = changes.MoveNextAsync().AsTask();
                Directory.CreateDirectory(Path.Combine(buildContext, "changed"));
                Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal("app", changes.Current.ServiceName);
                Assert.Equal("rebuild", changes.Current.Action);
                Assert.Equal(buildContext, changes.Current.Path);
                Assert.False(await changes.MoveNextAsync());
            }
            finally
            {
                cancellation.Cancel();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ComposeProjectContext CreateContext(string root) => new()
    {
        ProjectName = "watch-tests",
        WorkingDirectory = root,
        ComposeFileName = "compose.yaml"
    };

    private static void WriteCompose(string root, string contents) =>
        File.WriteAllText(Path.Combine(root, "compose.yaml"), contents);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"compose-watch-{Guid.NewGuid():N}");
        return Directory.CreateDirectory(path).FullName;
    }
}
// ReSharper restore MethodSupportsCancellation
// ReSharper restore MethodHasAsyncOverload
// ReSharper restore ConvertClosureToMethodGroup
