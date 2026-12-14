using System.Net;
using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Tests;

public sealed class DependencyConditionsTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "dependencies");
    private static ComposeProject Load() => new ComposeFileLoader().Load(Fixture, "compose.yaml");

    [Fact]
    public async Task Generate_RoundTripsBothFormsAndFlagsInStrictMode()
    {
        var result = await new ComposeService().GenerateAsync(new ComposeProjectContext
        {
            WorkingDirectory = Fixture, ComposeFileName = "compose.yaml", ProjectName = "test",
            ValidationMode = ComposeValidationMode.Strict, Profiles = ["extra"]
        }, new ComposeGenerateOptions { IncludeRenderedYaml = true });
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "compose.yaml"), result.RenderedYaml);
            var project = new ComposeFileLoader().Load(directory.FullName, "compose.yaml");
            var original = Load();
            // The generated name still comes from the project context.
            Assert.Equal("name", Assert.Single(project.Diagnostics).PropertyPath);
            foreach (var service in original.Services)
            {
                var roundTrip = Assert.Single(project.Services, item => item.Name == service.Name);
                Assert.Equal(service.DependsOn, roundTrip.DependsOn);
                Assert.Equal(service.DependencyOptions, roundTrip.DependencyOptions);
            }
            Assert.Empty(project.Services.Single(item => item.Name == "migrate").DependencyOptions);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EmptySelections_DoNotRestartOrTearDownTheProject()
    {
        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "dependencies", WorkingDirectory = Fixture, ComposeFileName = "compose.yaml",
            SocketPath = "npipe://./pipe/compose-sharp-validation-test-missing"
        };
        await service.RestartAsync(context, new ComposeRestartOptions { Services = [] });
        await service.DownAsync(context, new ComposeDownOptions { Services = [], RemoveVolumes = true });
    }

    [Fact]
    public void Plan_OptionalMissingOrInactiveServicesAreSkippedAndDownReversesOnlySelection()
    {
        var project = Load();
        var startup = DependencyOrderPlanner.PlanStartup(project, null, ["APP"]);
        Assert.Equal(["db", "migrate", "api", "app"], startup.Select(item => item.Name));
        Assert.Equal(["app", "api", "migrate", "db"],
            DependencyOrderPlanner.PlanShutdown(project, startup.Select(item => item.Name).ToList()));
        Assert.Equal(["api", "db"], DependencyOrderPlanner.PlanShutdown(project, ["db", "api"]));
        Assert.Equal(["db", "migrate", "cache", "api", "app"],
            DependencyOrderPlanner.PlanStartup(project, ["extra"], ["app"]).Select(item => item.Name));
        Assert.Equal(["db", "cache"],
            DependencyOrderPlanner.PlanStartup(project, null, ["cache"]).Select(item => item.Name));
        Assert.Empty(DependencyOrderPlanner.PlanStartup(project, null, []));
    }

    [Fact]
    public void Plan_RejectsInactiveRequiredServiceAndOptionalCyclesWhenPresent()
    {
        var project = Load();
        var cache = project.Services.Single(item => item.Name == "cache");
        var app = project.Services[0] with
        {
            DependsOn = ["cache"], DependencyOptions = new Dictionary<string, ComposeDependency> { ["cache"] = new() }
        };
        var required = project with { Services = [app, cache] };
        var error = Assert.Throws<InvalidOperationException>(() => DependencyOrderPlanner.PlanStartup(required, null, ["app"]));
        Assert.Contains("cache", error.Message);
        var cycle = project with
        {
            Services = [project.Services[0] with { DependsOn = ["cache"] }, cache with { DependsOn = ["app"] }]
        };
        var cyclic = Assert.Throws<InvalidOperationException>(() =>
            DependencyOrderPlanner.PlanStartup(cycle, ["extra"], ["app"]));
        Assert.Contains("app -> cache -> app", cyclic.Message);
    }

    [Theory]
    [InlineData(false, true, "db,api,app")]
    [InlineData(true, true, "db")]
    [InlineData(false, false, "db")]
    public async Task ExplicitRestart_TraversesOptedInDependentsOnlyAfterAnActualRestart(
        bool noDeps, bool hasContainers, string expected)
    {
        var project = Load();
        var calls = new List<string>();
        await DependencyOrderPlanner.RestartAsync(project, null, ["db"], noDeps, name =>
        {
            calls.Add(name);
            return Task.FromResult(hasContainers);
        }, CancellationToken.None);
        Assert.Equal(expected.Split(','), calls);
        // Docker auto-restart is configured only on db; migrate's short edge does not propagate it.
        var db = project.Services.Single(item => item.Name == "db");
        Assert.Equal(RestartPolicyKind.Always, ContainerLifecycle.BuildRestartPolicy(db.Restart)!.Name);
        Assert.Null(ContainerLifecycle.BuildRestartPolicy(project.Services[0].Restart));
    }

    [Fact]
    public async Task Started_IgnoresHealth_WhileShortSyntaxAndHealthyWaitForEveryReplica()
    {
        var running = State("running", health: "starting");
        await Wait(new(), (_, _) => Task.FromResult(running));
        foreach (var options in new ComposeDependency?[] { null, new("service_healthy") })
        {
            var polls = 0;
            await Wait(options, (id, _) => Task.FromResult(
                id == "second" && polls++ == 0 ? running : State("running", health: "healthy")));
            Assert.Equal(2, polls);
        }
    }

    [Theory]
    [InlineData("service_healthy", "running", null, 0, "no enabled health check")]
    [InlineData("service_healthy", "running", "unhealthy", 0, "unhealthy")]
    [InlineData("service_started", "exited", null, 0, "exited")]
    [InlineData("service_completed_successfully", "exited", null, 17, "code 17")]
    [InlineData("service_completed_successfully", "dead", null, 0, "dead")]
    public async Task UnmetConditions_BlockRequiredDependenciesAndWarnOnOptionalOnes(
        string condition, string status, string? health, int code, string reason)
    {
        var response = State(status, code, health);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait(new(condition), (_, _) => Task.FromResult(response)));
        Assert.Contains("app", error.Message);
        Assert.Contains("db", error.Message);
        Assert.Contains(reason, error.Message);
        var warnings = new List<string>();
        await Wait(new(condition, Required: false), (_, _) => Task.FromResult(response), warn: warnings.Add);
        Assert.Contains(reason, Assert.Single(warnings));
    }

    [Fact]
    public async Task MissingReplica_BlocksRequiredButWarnsWhenOptional()
    {
        var missing = new DockerApiException(HttpStatusCode.NotFound, "missing");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait(new(), (_, _) => throw missing));
        Assert.Same(missing, error.InnerException);
        var warnings = new List<string>();
        await Wait(new(Required: false), (_, _) => throw missing, warn: warnings.Add);
        Assert.Contains("disappeared", Assert.Single(warnings));

        await DependencyReadiness.WaitAsync("app", "db", new(Required: false),
            _ => Task.FromResult<IReadOnlyList<ContainerListResponse>>([]),
            (_, _) => throw new InvalidOperationException("Unexpected inspection"),
            null, warnings.Add, CancellationToken.None);
        Assert.Contains("no containers", warnings.Last());
    }

    [Fact]
    public async Task Completion_RequiresAllRegularReplicasToExitZero()
    {
        var polls = 0;
        await Wait(new("service_completed_successfully"), (id, _) => Task.FromResult(
            id == "second" && polls++ == 0 ? State("running") : State("exited")));
        Assert.Equal(2, polls);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Wait(new("service_completed_successfully"), (id, _) =>
                Task.FromResult(State("exited", id == "second" ? 8 : 0))));
        Assert.Contains("second", error.Message);
        Assert.Contains("code 8", error.Message);
    }

    [Fact]
    public async Task Optional_DoesNotSwallowCancellationOrDaemonErrors()
    {
        var optional = new ComposeDependency(Required: false);
        var failure = new DockerApiException(HttpStatusCode.InternalServerError, "failed");
        Assert.Same(failure, await Assert.ThrowsAsync<DockerApiException>(() => Wait(optional, (_, _) => throw failure)));
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait(optional, (_, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(State("running"));
        }, ct: cancellation.Token));
    }

    [Fact]
    public async Task Timeout_BoundsInspectionAndOnlySkipsOptionalEdges()
    {
        static async Task<ContainerInspectResponse> Pending(string _, CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return State("running");
        }

        var limit = TimeSpan.FromMilliseconds(100);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => Wait(new(), Pending, limit));
        Assert.Contains("app", error.Message);
        Assert.Contains("db", error.Message);
        var warnings = new List<string>();
        await Wait(new(Required: false), Pending, limit, warnings.Add);
        Assert.Contains("timed out", Assert.Single(warnings));
    }

    private static ContainerInspectResponse State(string status, int code = 0, string? health = null) => new()
    {
        State = new ContainerState
        {
            Status = status, Running = status == "running", ExitCode = code,
            Health = health is null ? null : new Health { Status = health }
        }
    };

    private static Task Wait(ComposeDependency? options, Func<string, CancellationToken, Task<ContainerInspectResponse>> inspect,
        TimeSpan? timeout = null, Action<string>? warn = null, CancellationToken ct = default)
    {
        IReadOnlyList<ContainerListResponse> replicas =
        [
            new() { ID = "first" }, new() { ID = "second" },
            new() { ID = "one-off", Labels = new Dictionary<string, string> { [ComposeConstants.OneOffLabel] = "True" } }
        ];
        return DependencyReadiness.WaitAsync("app", "db", options, _ => Task.FromResult(replicas),
            (id, token) =>
            {
                Assert.NotEqual("one-off", id);
                return inspect(id, token);
            }, timeout ?? TimeSpan.FromSeconds(5), warn ?? (message => Assert.Fail(message)), ct);
    }
}
