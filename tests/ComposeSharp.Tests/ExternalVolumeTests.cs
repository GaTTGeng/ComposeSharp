using System.Net;
using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Tests;

public sealed class ExternalVolumeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("external-volume-").FullName;
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "mounts");
    private static ComposeProject Load() => new ComposeFileLoader().Load(Fixture, "external.yaml");

    [Fact]
    public async Task ExternalKeysResolveOnlyAtTheDockerBoundaryAndSurviveGeneration()
    {
        var project = Load();
        Assert.Empty(project.Diagnostics);
        var service = Assert.Single(project.Services);
        Assert.Equal("shared", service.Mounts[0].Source);
        Assert.True(project.VolumeDefinitions["shared"].External);
        Assert.Equal("common.data", project.VolumeDefinitions["shared"].ExternalName);
        Assert.Null(project.VolumeDefinitions["raw"].ExternalName);
        var request = ContainerLifecycle.BuildHostConfig("sample", project, service);
        Assert.Equal(["common.data", "common.data", "raw", "sample_cache", "sample_implicit", null],
            request.Mounts.Select(mount => mount.Source));
        Assert.True(request.Mounts[0].ReadOnly);
        Assert.True(request.Mounts[1].VolumeOptions.NoCopy);
        Assert.Throws<InvalidOperationException>(() =>
            NetworkManager.BuildVolumeCreateParameters("sample", project.VolumeDefinitions["shared"]));

        var snapshot = await new ComposeService().GenerateAsync(new ComposeProjectContext
        {
            WorkingDirectory = Fixture, ComposeFileName = "external.yaml", ProjectName = "sample",
            ValidationMode = ComposeValidationMode.Strict
        }, new ComposeGenerateOptions { IncludeRenderedYaml = true });
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"), snapshot.RenderedYaml);
        var reloaded = new ComposeFileLoader().Load(_directory, "compose.yaml");
        Assert.Equal(project.VolumeDefinitions["shared"], reloaded.VolumeDefinitions["shared"]);
        Assert.Equal(project.VolumeDefinitions["raw"], reloaded.VolumeDefinitions["raw"]);
        Assert.Equal(service.Mounts, Assert.Single(reloaded.Services).Mounts);
    }

    [Theory]
    [InlineData("driver: local", "driver")]
    [InlineData("driver_opts: {}", "driver_opts")]
    [InlineData("labels: {owner: private-value}", "labels")]
    [InlineData("name: ./private-value", "name")]
    [InlineData("name: [private-value]", "name")]
    [InlineData("name: null", "name")]
    [InlineData("name: ''", "name")]
    public void InvalidExternalOptionsAreRejectedAfterMergeWithoutValues(string option, string field)
    {
        File.WriteAllText(Path.Combine(_directory, "base.yaml"), "services: {}\nvolumes: {data: {external: true}}\n");
        var overlay = Path.Combine(_directory, "override.yaml");
        File.WriteAllText(overlay, $"volumes:\n  data:\n    {option}\n");
        var error = Assert.Throws<ComposeValidationException>(() =>
            new ComposeFileLoader().LoadMerged(_directory, ["base.yaml", "override.yaml"]));
        Assert.Equal("volumes.data." + field, error.PropertyPath);
        Assert.Equal(overlay, error.SourceFile);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public async Task InspectSelectedExternalVolumesOnceBeforeProvisioningOnlyManagedResources()
    {
        var project = Load();
        var docker = new VolumeRequests();
        await docker.EnsureAsync(project);

        Assert.Equal(["inspect common.data", "inspect raw", "network sample_default",
            "create sample_cache", "create sample_implicit"], docker.Requests);
        // A subsequent check must not reuse the first lookup after the owner removed a volume.
        docker.Inspect = _ => throw new DockerApiException(HttpStatusCode.NotFound, "private-value");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExternalVolumes.InspectAsync(docker, "sample", project, project.Services, default));
        Assert.Contains("does not exist", error.Message);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public async Task OverlayChangesExternalNameWithoutChangingTheServiceSourceOrAcquiringOwnership()
    {
        File.WriteAllText(Path.Combine(_directory, "base.yaml"),
            "services: {app: {image: example, volumes: ['shared:/data']}}\nvolumes: {shared: {external: true}}\n");
        File.WriteAllText(Path.Combine(_directory, "override.yaml"), "volumes: {shared: {name: borrowed}}\n");
        var project = new ComposeFileLoader().LoadMerged(_directory, ["base.yaml", "override.yaml"]);
        var service = Assert.Single(project.Services);
        Assert.Equal("shared", Assert.Single(service.Mounts).Source);
        Assert.Equal("borrowed", Assert.Single(ContainerLifecycle.BuildHostConfig("sample", project, service).Mounts).Source);

        var docker = new VolumeRequests { Inspect = name => Owned(name, "other") };
        await docker.EnsureAsync(project);
        Assert.Equal(["inspect borrowed", "network sample_default"], docker.Requests);
    }

    [Fact]
    public async Task UnselectedServiceDoesNotRequireItsExternalVolume()
    {
        var project = Load();
        var docker = new VolumeRequests();
        await NetworkManager.EnsureInfrastructureAsync(docker, "sample", project, [],
            (_, _) => Task.CompletedTask, default);
        // Existing provisioning still handles declared managed volumes, not implicit ones.
        Assert.Equal(["create sample_cache"], docker.Requests);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unavailable")]
    [InlineData("different-name")]
    [InlineData("project-owned")]
    public async Task InspectionFailurePrecedesAllCreatesAndDoesNotEchoDaemonValues(string failure)
    {
        var docker = new VolumeRequests
        {
            Inspect = name => failure switch
            {
                "missing" => throw new DockerApiException(HttpStatusCode.NotFound, "private-value"),
                "unavailable" => throw new DockerApiException(HttpStatusCode.InternalServerError, "private-value"),
                "different-name" => new VolumeResponse { Name = "private-value" },
                _ => Owned(name)
            }
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => docker.EnsureAsync(Load()));
        Assert.DoesNotContain("private-value", error.ToString());
        Assert.Equal(["inspect common.data"], docker.Requests);
    }

    [Theory]
    [InlineData("sample_cache")]
    [InlineData("SAMPLE_IMPLICIT")]
    public async Task ExternalAliasesCannotCollideWithManagedNamesEvenWhenNotSelected(string name)
    {
        var project = Load();
        var definitions = project.VolumeDefinitions.ToDictionary();
        definitions["unused"] = definitions["unused"] with { ExternalName = name };
        var docker = new VolumeRequests();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            docker.EnsureAsync(project with { VolumeDefinitions = definitions }));
        Assert.Empty(docker.Requests);
    }

    [Fact]
    public async Task InspectionCancellationIsNotConvertedToMissingOrFollowedByMutation()
    {
        using var cancellation = new CancellationTokenSource();
        var docker = new VolumeRequests
        {
            Inspect = name =>
            {
                cancellation.Cancel();
                return new VolumeResponse { Name = name };
            }
        };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            docker.EnsureAsync(Load(), cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(["inspect common.data"], docker.Requests);
    }

    [Fact]
    public async Task CleanupRetainsExternalNamesDespiteStaleProjectLabelsAndSkipsUnrelatedResources()
    {
        var docker = new VolumeRequests
        {
            Listed = [Owned("common.data"), Owned("raw"), Owned("another-store"),
                Owned("sample_cache"), Owned("sample_implicit"), Owned("other_cache", "other"),
                new VolumeResponse { Name = "sample_unowned" }]
        };
        await new NetworkManager().CleanupVolumesAsync(docker, "sample", Load(), default);
        Assert.Equal(["list", "remove sample_cache", "remove sample_implicit"], docker.Requests);
    }

    private static VolumeResponse Owned(string name, string owner = "sample") => new()
    {
        Name = name,
        Labels = new Dictionary<string, string> { [ComposeConstants.ProjectLabel] = owner }
    };

    // Exercise the actual provisioning and removal paths without a Docker client or socket.
    private sealed class VolumeRequests : IVolumeOperations
    {
        internal List<string> Requests { get; } = [];
        internal IList<VolumeResponse> Listed { get; init; } = [];
        internal Func<string, VolumeResponse> Inspect { get; set; } = name => new VolumeResponse { Name = name };

        internal Task EnsureAsync(ComposeProject project, CancellationToken ct = default) =>
            NetworkManager.EnsureInfrastructureAsync(this, "sample", project, project.Services, (name, _) =>
            {
                Requests.Add("network " + name);
                return Task.CompletedTask;
            }, ct);

        public Task<VolumeResponse> InspectAsync(string name, CancellationToken cancellationToken)
        {
            Requests.Add("inspect " + name);
            return Task.FromResult(Inspect(name));
        }

        public Task<VolumeResponse> CreateAsync(VolumesCreateParameters parameters, CancellationToken cancellationToken)
        {
            Requests.Add("create " + parameters.Name);
            return Task.FromResult(new VolumeResponse
            {
                Name = parameters.Name, Driver = parameters.Driver, Labels = parameters.Labels
            });
        }

        public Task<VolumesListResponse> ListAsync(VolumesListParameters parameters, CancellationToken cancellationToken)
        {
            Requests.Add("list");
            return Task.FromResult(new VolumesListResponse { Volumes = Listed });
        }

        public Task RemoveAsync(string name, bool? force, CancellationToken cancellationToken)
        {
            Requests.Add("remove " + name);
            return Task.CompletedTask;
        }

        public Task<VolumesListResponse> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<VolumesPruneResponse> PruneAsync(VolumesPruneParameters parameters,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
