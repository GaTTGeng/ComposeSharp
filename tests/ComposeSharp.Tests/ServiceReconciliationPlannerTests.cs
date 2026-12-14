using System.Globalization;
using System.Text.Json;
using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;
using Docker.DotNet.Models;

namespace ComposeSharp.Tests;

public sealed class ServiceReconciliationPlannerTests
{
    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "reconciliation");
    private static readonly string ImageId = "sha256:" + new string('a', 64);
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private readonly ComposeProject _project = new ComposeFileLoader().Load(Fixture, "compose.yaml");
    private ServiceDefinition App => _project.Services.Single(s => s.Name == "app");

    private string Fingerprint(ServiceDefinition service) =>
        ServiceFingerprint.Compute("demo", _project, service, ImageId, Key);

    private IReadOnlyList<ReplicaDecision> Plan(int count, params ContainerListResponse[] observed) =>
        ServiceReconciliationPlanner.Plan("demo", _project, App, count, ImageId, Key, observed);

    private ContainerListResponse Replica(int index) => new()
    {
        ID = $"id-{index}",
        Names = [$"/demo-app-{index}"],
        ImageID = ImageId,
        State = "running",
        Labels = new Dictionary<string, string>
        {
            [ComposeConstants.ProjectLabel] = "demo",
            [ComposeConstants.ServiceLabel] = "app",
            [ComposeConstants.OneOffLabel] = "False",
            [ComposeConstants.ContainerNumberLabel] = index.ToString(CultureInfo.InvariantCulture),
            [ComposeConstants.ConfigHashLabel] = Fingerprint(App)
        }
    };

    [Fact]
    public void LoadedRequest_HasStableVersionedFingerprintAndNoNewRuntimeLabel()
    {
        var config = new ComposeService().LoadProject(new ComposeProjectContext
        {
            WorkingDirectory = Fixture, ComposeFileName = "compose.yaml",
            ProjectName = "demo", ValidationMode = ComposeValidationMode.Strict
        });
        Assert.Empty(config.Diagnostics);
        Assert.Equal("v1:7DD442CF7F4268D899A2456939E42EDB52883AA0733105519BC3EE76CBFE7016", Fingerprint(App));

        var labels = new LabelHelper().CreateServiceLabels("demo", App, 1);
        var request = ContainerLifecycle.BuildCreateParameters("demo", _project, App, "demo-app-1", labels);
        Assert.Same(labels, request.Labels);
        Assert.Equal("demo-app-1", request.Name);
        Assert.True(request.HostConfig.Init);
        Assert.Equal(2, request.HostConfig.PortBindings["80/tcp"].Count);
        Assert.Equal("demo_cache", request.HostConfig.Mounts[0].Source);
        Assert.Null(request.HostConfig.Mounts[1].Source);
        Assert.NotEqual(Fingerprint(App), labels[ComposeConstants.ConfigHashLabel]);
    }

    [Fact]
    public void CanonicalizesMapsAndEquivalentAppliedInputs_NotOrderedCommandsOrDuplicateEnvKeys()
    {
        var equivalent = App with
        {
            Labels = App.Labels.Reverse().ToDictionary(),
            Environment = App.Environment.Reverse().ToList(),
            Ports = [App.Ports[2] with { Name = "ignored" }, App.Ports[0], App.Ports[1], App.Ports[0]],
            Networks = ["front", "unapplied-secondary"],
            Deploy = App.Deploy! with { Replicas = 5 },
            PullPolicy = "always",
            Build = App.Build! with { Context = "another-path" },
            Secrets = ["unapplied-reference"],
            Volumes = []
        };
        Assert.Equal(Fingerprint(App), Fingerprint(equivalent));
        Assert.NotEqual(Fingerprint(App), Fingerprint(App with { Command = App.Command.Reverse().ToList() }));
        Assert.NotEqual(Fingerprint(App with { Environment = ["A=1", "A=2"] }),
            Fingerprint(App with { Environment = ["A=2", "A=1"] }));
        Assert.NotEqual(Fingerprint(App with { Environment = ["A=1,B=2"] }),
            Fingerprint(App with { Environment = ["A=1", "B=2"] }));
    }

    [Fact]
    public void FingerprintDistinguishesAnExposedTargetFromAbsentAndDynamicallyPublishedPorts()
    {
        var exposed = App with { Ports = [new ComposePort(null, "53/udp", "udp")] };
        Assert.NotEqual(Fingerprint(exposed), Fingerprint(App with { Ports = [] }));
        Assert.NotEqual(Fingerprint(exposed), Fingerprint(App with { Ports = [new ComposePort("0", "53/udp", "udp")] }));
        Assert.Equal(Fingerprint(exposed), Fingerprint(exposed with { Ports = [exposed.Ports[0], exposed.Ports[0]] }));
    }

    [Fact]
    public void EffectiveRequestChanges_AreDetectedIndividually()
    {
        var changes = new[]
        {
            App with { Image = "example/app:next" },
            App with { Entrypoint = ["/other"] },
            App with { Environment = ["ZONE=test", "TOKEN=changed"] },
            App with { Labels = new Dictionary<string, string> { ["example.zone"] = "other" } },
            App with { Mounts = [App.Mounts[0] with { VolumeNoCopy = true }, App.Mounts[1]] },
            App with { Mounts = [App.Mounts[0], App.Mounts[1] with { ReadOnly = true }] },
            App with { Ports = [App.Ports[0], App.Ports[1] with { HostIp = "127.0.0.2" }, App.Ports[2]] },
            App with { Ports = [App.Ports[0], App.Ports[1], App.Ports[2] with { HostPort = "5353" }] },
            App with { Networks = ["back"] },
            App with { Healthcheck = App.Healthcheck! with { Interval = TimeSpan.FromSeconds(6) } },
            App with { Restart = "on-failure:4" },
            App with { Init = false },
            App with { Memory = 4096 },
            App with { DependencyOptions = new Dictionary<string, ComposeDependency>() },
            App with { DependencyOptions = new Dictionary<string, ComposeDependency> { ["db"] = new("service_healthy") } }
        };
        var expected = Fingerprint(App);
        Assert.All(changes, changed => Assert.NotEqual(expected, Fingerprint(changed)));
        Assert.NotEqual(expected, ServiceFingerprint.Compute("demo", _project, App,
            "sha256:" + new string('b', 64), Key));
        Assert.NotEqual(expected, ServiceFingerprint.Compute("demo", _project, App, ImageId, Key.Reverse().ToArray()));
    }

    [Fact]
    public void MatchingIdentitiesKeepIds_IgnoreRuntimeStateAndUnrelatedContainers()
    {
        var otherProject = Replica(1);
        otherProject.Labels[ComposeConstants.ProjectLabel] = "Demo";
        var otherService = Replica(1);
        otherService.Labels[ComposeConstants.ServiceLabel] = "App";
        var oneOff = Replica(0);
        oneOff.Labels[ComposeConstants.OneOffLabel] = "true";
        var second = Replica(2);
        second.State = "exited";
        var result = Plan(2, second, otherProject, new(), otherService, oneOff, Replica(1));
        Assert.Equal([
            new ReplicaDecision(1, "id-1", ReplicaAction.Keep, ReplicaReason.Unchanged),
            new ReplicaDecision(2, "id-2", ReplicaAction.Keep, ReplicaReason.Unchanged)
        ], result);
        Assert.DoesNotContain("example-placeholder", JsonSerializer.Serialize(result));
        Assert.DoesNotContain(Fingerprint(App), JsonSerializer.Serialize(result));
    }

    [Fact]
    public void ChangingAnEnvironmentValue_RecreatesOnlyTheStaleReplicaWithoutExposingValues()
    {
        var changed = App with { Environment = ["ZONE=test", "TOKEN=new-placeholder"] };
        var second = Replica(2);
        second.Labels[ComposeConstants.ConfigHashLabel] = Fingerprint(changed);
        var result = ServiceReconciliationPlanner.Plan("demo", _project, changed, 2, ImageId, Key, [second, Replica(1)]);
        Assert.Equal([
            new ReplicaDecision(1, "id-1", ReplicaAction.Recreate, ReplicaReason.ConfigurationChanged),
            new ReplicaDecision(2, "id-2", ReplicaAction.Keep, ReplicaReason.Unchanged)
        ], result);
        Assert.DoesNotContain("placeholder", JsonSerializer.Serialize(result));
        Assert.Matches("^v1:[A-F0-9]{64}$", Fingerprint(changed));
    }

    [Fact]
    public void MixedSnapshot_OnlyReplacesDriftedOrLegacyReplicasInStableIndexOrder()
    {
        var renamed = Replica(2);
        renamed.Names = ["/old-name"];
        var differentImage = Replica(4);
        differentImage.ImageID = "sha256:" + new string('b', 64);
        var legacy = Replica(5);
        legacy.Labels[ComposeConstants.ConfigHashLabel] = new string('c', 64);
        var noLabel = Replica(6);
        noLabel.Labels.Remove(ComposeConstants.ConfigHashLabel);
        var result = Plan(6, Replica(9), differentImage, noLabel, Replica(3), Replica(7), renamed, legacy);
        Assert.Equal([
            new ReplicaDecision(1, null, ReplicaAction.Create, ReplicaReason.Missing),
            new ReplicaDecision(2, "id-2", ReplicaAction.Recreate, ReplicaReason.NameChanged),
            new ReplicaDecision(3, "id-3", ReplicaAction.Keep, ReplicaReason.Unchanged),
            new ReplicaDecision(4, "id-4", ReplicaAction.Recreate, ReplicaReason.ImageChanged),
            new ReplicaDecision(5, "id-5", ReplicaAction.Recreate, ReplicaReason.ConfigurationChanged),
            new ReplicaDecision(6, "id-6", ReplicaAction.Recreate, ReplicaReason.ConfigurationChanged),
            new ReplicaDecision(7, "id-7", ReplicaAction.Remove, ReplicaReason.ScaledDown),
            new ReplicaDecision(9, "id-9", ReplicaAction.Remove, ReplicaReason.ScaledDown)
        ], result);
    }

    [Fact]
    public void ScalingRespectsCustomNameOnlyAtOneReplica_AndNeedsNoImageAtZero()
    {
        var named = App with { ContainerName = "custom" };
        var first = Replica(1);
        first.Names = ["/custom"];
        var single = ServiceReconciliationPlanner.Plan("demo", _project, named, 1, ImageId, Key, [first]);
        Assert.Equal(ReplicaAction.Keep, Assert.Single(single).Action);
        var scaled = ServiceReconciliationPlanner.Plan("demo", _project, named, 2, ImageId, Key, [first]);
        Assert.Equal([ReplicaAction.Recreate, ReplicaAction.Create], scaled.Select(item => item.Action));
        var zero = ServiceReconciliationPlanner.Plan("demo", _project, named, 0, "", [], [first]);
        Assert.Equal(ReplicaAction.Remove, Assert.Single(zero).Action);
        Assert.Throws<ArgumentOutOfRangeException>(() => Plan(-1));
    }

    [Theory]
    [InlineData(ComposeConstants.ContainerNumberLabel, null)]
    [InlineData(ComposeConstants.ContainerNumberLabel, "0")]
    [InlineData(ComposeConstants.ContainerNumberLabel, "01")]
    [InlineData(ComposeConstants.ContainerNumberLabel, "2147483648")]
    [InlineData(ComposeConstants.OneOffLabel, null)]
    [InlineData(ComposeConstants.OneOffLabel, "example-placeholder")]
    public void InvalidIdentity_BlocksEvenScaleDownWithoutEchoingInput(string label, string? value)
    {
        var observed = Replica(3);
        if (value is null) observed.Labels.Remove(label);
        else observed.Labels[label] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Plan(0, observed));
        Assert.DoesNotContain("example-placeholder", error.ToString());
    }

    [Fact]
    public void AmbiguousReplicasAndUnsafeInputs_FailClosed()
    {
        var first = Replica(1);
        first.ID = "different";
        Assert.Throws<InvalidOperationException>(() => Plan(1, first, Replica(1)));
        first.ID = "id-2";
        Assert.Throws<InvalidOperationException>(() => Plan(2, first, Replica(2)));
        first.ID = "";
        Assert.Throws<InvalidOperationException>(() => Plan(1, first));
        Assert.Throws<ArgumentException>(() => ServiceFingerprint.Compute("demo", _project, App, ImageId, []));
        Assert.Throws<ArgumentException>(() => ServiceFingerprint.Compute("demo", _project, App, "mutable:tag", Key));
        var collision = App with
        {
            Labels = new Dictionary<string, string> { [ComposeConstants.ConfigHashLabel] = "example-placeholder" }
        };
        foreach (var count in new[] { 0, 1 })
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                ServiceReconciliationPlanner.Plan("demo", _project, collision, count, ImageId, Key, []));
            Assert.DoesNotContain("example-placeholder", error.ToString());
        }
    }
}
