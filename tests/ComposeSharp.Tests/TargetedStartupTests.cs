using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;

namespace ComposeSharp.Tests;

public sealed class TargetedStartupTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "dependencies");
    private static ComposeProject Load() => new ComposeFileLoader().Load(Fixture, "compose.yaml");

    [Fact]
    public void ExplicitTargets_ExcludeDirectTransitiveAndProfileDependencies()
    {
        var project = Load();
        var app = Assert.Single(DependencyOrderPlanner.PlanLifecycleStartup(project, ["extra"], ["app", "app"]));
        Assert.Same(project.Services[0], app);
        Assert.Equal(["api", "cache", "missing"], app.DependsOn);

        // An explicit profile member is eligible by itself, not with its peers or dependencies.
        var cache = Assert.Single(DependencyOrderPlanner.PlanLifecycleStartup(project, null, ["cache"]));
        Assert.Equal("cache", cache.Name);
        Assert.Empty(DependencyOrderPlanner.PlanLifecycleStartup(project, ["extra"], []));
    }

    [Fact]
    public void ExplicitTargets_OnlyExactNamesSelectActiveOrProfiledServices()
    {
        var project = Load();
        var selected = DependencyOrderPlanner.PlanLifecycleStartup(project, null, ["app", "Api", "CACHE"]);
        Assert.Equal("app", Assert.Single(selected).Name);
        Assert.Empty(DependencyOrderPlanner.PlanLifecycleStartup(project, ["extra"], ["APP", "Cache"]));
        Assert.Equal(["cache", "app"], DependencyOrderPlanner.PlanLifecycleStartup(
            project, null, ["app", "CACHE", "cache"]).Select(item => item.Name));
        Assert.Contains("absent", Assert.Throws<InvalidOperationException>(() =>
            DependencyOrderPlanner.PlanLifecycleStartup(project, null, ["app", "CACHE", "absent"])).Message);
    }

    [Fact]
    public async Task CaseVariantsAlone_DoNotContactDockerOrProvisionInfrastructure()
    {
        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "case-variants", WorkingDirectory = Fixture, ComposeFileName = "compose.yaml",
            SocketPath = "npipe://./pipe/compose-sharp-validation-test-missing"
        };
        await service.UpAsync(context, new ComposeUpOptions { Services = ["APP", "Cache"] });
        await service.CreateAsync(context, new ComposeCreateOptions { Services = ["APP", "Cache"] });
        await service.StartAsync(context, new ComposeStartOptions { Services = ["APP", "Cache"] });
    }

    [Fact]
    public void ExplicitTargets_OrderOnlySelectedEdgesAndPreserveConditionsAndPeerOrder()
    {
        var selected = DependencyOrderPlanner.PlanLifecycleStartup(
            Load(), null, ["cache", "app", "api", "db"]);
        Assert.Equal(["db", "api", "cache", "app"], selected.Select(service => service.Name));
        Assert.Equal("service_healthy", selected[1].DependencyOptions["db"].Condition);
        Assert.False(selected[3].DependencyOptions["cache"].Required);
    }

    [Fact]
    public void FullProject_StillUsesActiveProfilesAndValidatesRequiredDependencies()
    {
        var project = Load();
        Assert.Equal(["db", "migrate", "api", "app"],
            DependencyOrderPlanner.PlanLifecycleStartup(project, null, null).Select(service => service.Name));
        Assert.Equal(["db", "unrelated", "migrate", "cache", "api", "app"],
            DependencyOrderPlanner.PlanLifecycleStartup(project, ["extra"], null).Select(service => service.Name));

        var inactive = project with
        {
            Services = project.Services.Select(item => item.Name == "db" ? item with { Profiles = ["extra"] } : item).ToList()
        };
        Assert.Contains("db", Assert.Throws<InvalidOperationException>(() =>
            DependencyOrderPlanner.PlanLifecycleStartup(inactive, null, null)).Message);
        Assert.Equal("api", Assert.Single(DependencyOrderPlanner.PlanLifecycleStartup(inactive, null, ["api"])).Name);
    }

    [Fact]
    public void ExplicitTargets_RejectUnknownNamesAndOnlyCyclesWithinSelection()
    {
        var project = Load();
        var app = project.Services[0];
        var api = project.Services[1] with { DependsOn = ["app"] };
        var cycle = project with { Services = [app, api] };

        Assert.Same(app, Assert.Single(DependencyOrderPlanner.PlanLifecycleStartup(cycle, null, ["app"])));
        Assert.Contains("app -> api -> app", Assert.Throws<InvalidOperationException>(() =>
            DependencyOrderPlanner.PlanLifecycleStartup(cycle, null, ["app", "api"])).Message);
        Assert.Contains("unknown", Assert.Throws<InvalidOperationException>(() =>
            DependencyOrderPlanner.PlanLifecycleStartup(project, null, ["app", "unknown"])).Message);
    }

    [Fact]
    public async Task EmptyTargets_DoNothingEvenWithoutAComposeFile()
    {
        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "no-targets", WorkingDirectory = Fixture, ComposeFileName = "absent.yaml",
            SocketPath = "npipe://./pipe/compose-sharp-validation-test-missing"
        };
        await service.UpAsync(context, new ComposeUpOptions { Services = [] });
        await service.CreateAsync(context, new ComposeCreateOptions { Services = [] });
        await service.StartAsync(context, new ComposeStartOptions { Services = [] });
    }
}
