using System.Net;
using System.Text;
using System.Text.Json;
using ComposeSharp.Api;
using ComposeSharp.Engine;
using Docker.DotNet;

namespace ComposeSharp.Tests;

public sealed class ComposePsTests
{
    private static readonly ComposeProjectContext Context = new()
    {
        ProjectName = "status-project",
        WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dependencies"),
        SocketPath = "unix:///not-a-live-daemon.sock"
    };

    [Theory]
    [InlineData("exited", 0L, 0)]
    [InlineData("exited", 42L, 42)]
    [InlineData("dead", -1L, -1)]
    [InlineData("exited", 0xC0000005L, unchecked((int)0xC0000005))]
    public async Task PsAsync_ReturnsStructuredExitCode(string state, long daemonCode, int expected)
    {
        var requests = new List<string>();
        var service = CreateService(request =>
        {
            requests.Add(request.AbsolutePath);
            if (request.AbsolutePath == "/containers/json")
                Assert.Contains("all=1", request.Query);
            return request.AbsolutePath switch
            {
                "/containers/json" => Json($$$"""
                    [{"Id":"job","Names":["/app"],"Created":1766570000,"Image":"app","State":"{{{state}}}","Status":"Exited (0) 2 seconds ago",
                      "Labels":{"com.docker.compose.service":"app"}}]
                    """),
                "/containers/job/json" => Json($$$"""{"State":{"Status":"{{{state}}}","ExitCode":{{{daemonCode}}} } }"""),
                _ => throw new InvalidOperationException($"Unexpected request: {request}")
            };
        });

        var container = Assert.Single(await service.PsAsync(Context));
        Assert.Equal(expected, container.ExitCode);
        Assert.Equal(new[] { "/containers/json", "/containers/job/json" }, requests);
    }

    [Fact]
    public async Task PsAsync_PreservesFiltersAndDoesNotInspectRunningContainers()
    {
        var requests = new List<string>();
        var service = CreateService(request =>
        {
            requests.Add(request.AbsolutePath);
            Assert.Equal("/containers/json", request.AbsolutePath);
            var query = request.Query[1..].Split('&')
                .Select(option => option.Split('=', 2))
                .ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(parts[1]));
            Assert.Equal("0", query.GetValueOrDefault("all", "0"));
            using var filters = JsonDocument.Parse(query["filters"]);
            Assert.True(filters.RootElement.GetProperty("label")
                .GetProperty("com.docker.compose.project=status-project").GetBoolean());

            return Json("""
                [{"Id":"run","Names":["/app"],"Created":1766570000,"Image":"app","State":"running","Status":"Up 1 minute",
                  "Labels":{"com.docker.compose.service":"app"}},
                 {"Id":"other","Names":["/migrate"],"Created":1766570000,"Image":"migrate","State":"exited","Status":"Exited (42)",
                  "Labels":{"com.docker.compose.service":"migrate"}}]
                """);
        });

        var container = Assert.Single(await service.PsAsync(Context, new ComposePsOptions { All = false, Services = ["app"] }));
        Assert.Equal("run", container.ID);
        Assert.Equal("running", container.State);
        Assert.Equal("app", container.Service);
        Assert.Equal("status-project", container.Project);
        Assert.Equal(0, container.ExitCode);
        Assert.Single(requests);
    }

    [Fact]
    public async Task PsAsync_OmitsContainersThatDisappearAndUsesZeroWhenNoExitCodeIsAvailable()
    {
        var service = CreateService(request => request.AbsolutePath switch
        {
            "/containers/json" => Json("""
                [{"Id":"missing","Names":["/missing"],"Created":1766570000,"Image":"app","State":"exited","Status":"Exited (42)","Labels":{"com.docker.compose.service":"app"}},
                 {"Id":"restarted","Names":["/restarted"],"Created":1766570000,"Image":"app","State":"exited","Status":"Exited (42)","Labels":{"com.docker.compose.service":"app"}},
                 {"Id":"no-state","Names":["/no-state"],"Created":1766570000,"Image":"app","State":"dead","Status":"Dead","Labels":{"com.docker.compose.service":"app"}},
                 {"Id":"new","Names":["/new"],"Created":1766570000,"Image":"app","State":"created","Labels":{"com.docker.compose.service":"app"}}]
                """),
            "/containers/missing/json" => Json("""{"message":"No such container: missing"}""", HttpStatusCode.NotFound),
            "/containers/restarted/json" => Json("""{"State":{"Status":"running","Running":true,"ExitCode":42}}"""),
            "/containers/no-state/json" => Json("{}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request}")
        });

        var result = await service.PsAsync(Context);

        Assert.Equal(new[] { "restarted", "no-state", "new" }, result.Select(container => container.ID));
        Assert.All(result, container => Assert.Equal(0, container.ExitCode));
    }

    [Fact]
    public async Task PsAsync_DoesNotMaskInspectErrorsOtherThanNotFound()
    {
        var service = CreateService(request => request.AbsolutePath switch
        {
            "/containers/json" => ExitedJob(),
            "/containers/job/json" => Json("""{"message":"access denied"}""", HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException($"Unexpected request: {request}")
        });

        var error = await Assert.ThrowsAsync<DockerApiException>(() => service.PsAsync(Context));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task PsAsync_CancellationReachesInFlightInspection()
    {
        var inspecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService(async (request, cancellationToken) =>
        {
            switch (request.AbsolutePath)
            {
                case "/containers/json":
                    return ExitedJob();
                case "/containers/job/json":
                    inspecting.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new InvalidOperationException("Expected cancellation");
                default:
                    throw new InvalidOperationException($"Unexpected request: {request}");
            }
        });

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listing = service.PsAsync(Context, cancellationToken: cancellation.Token);
        var first = await Task.WhenAny(inspecting.Task, listing).WaitAsync(cancellation.Token);
        Assert.Same(inspecting.Task, first);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static HttpResponseMessage ExitedJob() => Json("""
        [{"Id":"job","Names":["/job"],"Created":1766570000,"Image":"app","State":"exited","Status":"Exited (42)",
          "Labels":{"com.docker.compose.service":"app"}}]
        """);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ComposeService CreateService(Func<Uri, HttpResponseMessage> send) =>
        CreateService((uri, _) => Task.FromResult(send(uri)));

    private static ComposeService CreateService(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new DockerClientFactory(endpoint =>
            new DockerClientConfiguration(endpoint, new ResponseCredentials(send)).CreateClient()));

    private sealed class ResponseCredentials(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : Credentials
    {
        public override bool IsTlsCredentials() => false;
        public override HttpMessageHandler GetHandler(HttpMessageHandler innerHandler)
        {
            innerHandler.Dispose();
            return new ResponseHandler(send);
        }
    }

    private sealed class ResponseHandler(Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return send(request.RequestUri!, cancellationToken);
        }
    }
}
