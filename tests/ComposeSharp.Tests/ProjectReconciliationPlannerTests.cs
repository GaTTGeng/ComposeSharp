using System.Globalization;
using System.Text.Json;
using ComposeSharp.Api;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;
using Docker.DotNet.Models;

namespace ComposeSharp.Tests;

public sealed class ProjectReconciliationPlannerTests
{
    private static readonly string Image = "sha256:" + new string('a', 64);
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private readonly ComposeProject _project = new ComposeFileLoader().Load(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "dependencies"), "compose.yaml");

    private Dictionary<string, (int Replicas, string ImageId)> Desired() =>
        _project.Services.ToDictionary(service => service.Name, _ => (1, Image), StringComparer.Ordinal);

    private ContainerListResponse Replica(string name, int index = 1, bool changed = false)
    {
        var service = _project.Services.Single(s => s.Name == name);
        if (changed) service = service with { Environment = ["MODE=previous-placeholder"] };
        return new ContainerListResponse
        {
            ID = $"{name}-{index}", Names = [$"/demo-{name}-{index}"], State = "running", ImageID = Image,
            Labels = new Dictionary<string, string>
            {
                [ComposeConstants.ProjectLabel] = "demo", [ComposeConstants.ServiceLabel] = name,
                [ComposeConstants.OneOffLabel] = "false",
                [ComposeConstants.ContainerNumberLabel] = index.ToString(CultureInfo.InvariantCulture),
                [ComposeConstants.ConfigHashLabel] = ServiceFingerprint.Compute("demo", _project, service, Image, Key)
            }
        };
    }

    private IReadOnlyList<ServicePlan> Plan(IEnumerable<ContainerListResponse> observed,
        IReadOnlyList<string>? requested = null, IReadOnlyList<string>? profiles = null,
        IReadOnlyDictionary<string, (int Replicas, string ImageId)>? desired = null) =>
        ProjectReconciliationPlanner.Plan("demo", _project, profiles, requested, desired ?? Desired(), Key, observed);

    [Fact]
    public void ChangedDependencyHintsOnlyItsExplicitDirectDependentWithoutReplacingTheReplica()
    {
        var db = Replica("db", changed: true);
        var api = Replica("api");
        var input = new[] { Replica("app"), api, db, Replica("migrate") };
        var before = JsonSerializer.Serialize(input);
        var plans = Plan(input, ["APP"]);
        Assert.Equal(["db", "migrate", "api", "app"], plans.Select(p => p.Name));
        Assert.Equal(ReplicaReason.ConfigurationChanged, Assert.Single(plans[0].Replicas).Reason);
        Assert.Equal(new ReplicaDecision(1, api.ID, ReplicaAction.Keep, ReplicaReason.Unchanged),
            Assert.Single(plans[2].Replicas));
        var hint = Assert.Single(plans[2].RestartHints);
        Assert.Equal(1, hint.ReplicaIndex);
        Assert.Equal(["db"], hint.Dependencies);
        // migrate uses short syntax. An advisory for api is not an observed restart of api.
        Assert.All(plans.Where(p => p.Name != "api"), p => Assert.Empty(p.RestartHints));
        Assert.Equal(before, JsonSerializer.Serialize(input));
        var serialized = JsonSerializer.Serialize(plans);
        Assert.DoesNotContain("previous-placeholder", serialized);
        Assert.DoesNotContain(db.Labels[ComposeConstants.ConfigHashLabel], serialized);
        Assert.DoesNotContain(Image, serialized);
    }

    [Fact]
    public void NoReverseExpansionAndNoImplicitProfileActivation()
    {
        var db = Replica("db", changed: true);
        var selected = Plan([db, Replica("cache"), Replica("api")], ["db"], ["extra"]);
        Assert.Equal("db", Assert.Single(selected).Name);
        Assert.Empty(Plan([db], []));
        var explicitProfile = Plan([db, Replica("cache")], ["CACHE"]);
        Assert.Equal(["db", "cache"], explicitProfile.Select(item => item.Name));
        Assert.Equal(["db"], Assert.Single(explicitProfile[1].RestartHints).Dependencies);
        Assert.DoesNotContain(Plan([db]), p => p.Name is "cache" or "unrelated");
    }

    [Fact]
    public void RequiredAndOptionalDependenciesWithoutRestartDoNotPropagate()
    {
        var plans = Plan([Replica("db"), Replica("migrate", changed: true), Replica("api"),
            Replica("cache", changed: true), Replica("app")], ["app"], ["extra"]);
        Assert.Equal(2, plans.Count(p => p.Replicas.Any(r => r.Action == ReplicaAction.Recreate)));
        Assert.All(plans, p => Assert.Empty(p.RestartHints));
        Assert.DoesNotContain(plans, p => p.Name == "unrelated");
    }

    [Fact]
    public void ImageChangeHintsEveryKeptRunningReplicaInIndexOrder()
    {
        var desired = Desired();
        desired["db"] = (1, "sha256:" + new string('b', 64));
        desired["api"] = (2, Image);
        var plans = Plan([Replica("api", 2), Replica("db"), Replica("api")], ["api"], desired: desired);
        Assert.Equal(ReplicaReason.ImageChanged, Assert.Single(plans[0].Replicas).Reason);
        var api = plans.Single(p => p.Name == "api");
        Assert.Equal([1, 2], api.RestartHints.Select(h => h.ReplicaIndex));
        Assert.All(api.RestartHints, h => Assert.Equal(["db"], h.Dependencies));
    }

    [Fact]
    public void OnlyKeptRunningReplicasGetHintsAndOtherDecisionsArePreserved()
    {
        var desired = Desired();
        desired["api"] = (4, Image);
        var stopped = Replica("api", 2);
        stopped.State = "exited";
        var plans = Plan([Replica("db", changed: true), Replica("api", 1), stopped,
            Replica("api", 3, changed: true), Replica("api", 5), Replica("app")], desired: desired);
        var api = plans.Single(p => p.Name == "api");
        Assert.Equal([ReplicaAction.Keep, ReplicaAction.Keep, ReplicaAction.Recreate, ReplicaAction.Create, ReplicaAction.Remove],
            api.Replicas.Select(r => r.Action));
        Assert.Equal(1, Assert.Single(api.RestartHints).ReplicaIndex);
        // Independent change to an existing api replica: app has an explicit edge to api.
        Assert.Equal(["api"], Assert.Single(plans.Single(p => p.Name == "app").RestartHints).Dependencies);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("legacy")]
    [InlineData("unlabeled")]
    [InlineData("image")]
    [InlineData("name")]
    [InlineData("stopped")]
    [InlineData("unknown-state")]
    [InlineData("one-off")]
    [InlineData("foreign-project")]
    [InlineData("foreign-service")]
    [InlineData("mis-cased-label")]
    public void MissingIncomparableOrUnmanagedDependencyDoesNotPropagate(string variant)
    {
        var db = Replica("db", changed: true);
        switch (variant)
        {
            case "legacy": db.Labels[ComposeConstants.ConfigHashLabel] = "legacy"; break;
            case "unlabeled": db.Labels.Remove(ComposeConstants.ConfigHashLabel); break;
            case "image": db.ImageID = ""; break;
            case "name": db.Names = []; break;
            case "stopped": db.State = "exited"; break;
            case "unknown-state": db.State = ""; break;
            case "one-off": db.Labels[ComposeConstants.OneOffLabel] = "true"; break;
            case "foreign-project": db.Labels[ComposeConstants.ProjectLabel] = "Demo"; break;
            case "foreign-service": db.Labels[ComposeConstants.ServiceLabel] = "DB"; break;
            case "mis-cased-label":
                db.Labels.Remove(ComposeConstants.ProjectLabel);
                db.Labels = new Dictionary<string, string>(db.Labels, StringComparer.OrdinalIgnoreCase)
                {
                    [ComposeConstants.ProjectLabel.ToUpperInvariant()] = "demo"
                };
                break;
        }
        var observed = new List<ContainerListResponse> { Replica("api"), Replica("app") };
        if (variant != "missing") observed.Add(db);
        var plans = Plan(observed);
        Assert.All(plans, p => Assert.Empty(p.RestartHints));
        if (variant is "missing" or "one-off" or "foreign-project" or "foreign-service" or "mis-cased-label")
            Assert.Equal(ReplicaAction.Create, Assert.Single(plans[0].Replicas).Action);
    }

    [Fact]
    public void ScaleChangesAndUnchangedConfigurationDoNotPropagate()
    {
        var desired = Desired();
        foreach (var count in new[] { 0, 1, 2 })
        {
            desired["db"] = (count, Image);
            var plans = Plan([Replica("db"), Replica("api"), Replica("app")], desired: desired);
            Assert.All(plans, p => Assert.Empty(p.RestartHints));
        }
    }

    [Fact]
    public void AmbiguousIdentityAndMissingDesiredStateCannotProduceAPartialPlan()
    {
        var db = Replica("db");
        var api = Replica("api");
        api.ID = db.ID;
        Assert.Throws<InvalidOperationException>(() => Plan([db, api]));
        db.Labels[ComposeConstants.OneOffLabel] = "previous-placeholder";
        var error = Assert.Throws<InvalidOperationException>(() => Plan([db]));
        Assert.DoesNotContain("previous-placeholder", error.Message);
        var desired = Desired();
        desired.Remove("db");
        Assert.Throws<InvalidOperationException>(() => Plan([], ["api"], desired: desired));
    }
}
