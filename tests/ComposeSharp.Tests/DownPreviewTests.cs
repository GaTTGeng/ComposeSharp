using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Loader;
using static ComposeSharp.Api.ComposeDownDisposition;

namespace ComposeSharp.Tests;

public sealed class DownPreviewTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("down-preview-").FullName;
    private readonly ComposeService _service = new();

    private ComposeProjectContext Context => new()
    {
        ProjectName = "shop",
        WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mounts"),
        ComposeFileName = "external.yaml",
        SocketPath = "unix:///unavailable-preview.sock"
    };

    private static readonly ComposeDownOptions WithVolumes = new() { RemoveVolumes = true };

    [Fact]
    public void FullPreviewOnlyIdentifiesManagedNamesWithExactOwnership()
    {
        var report = _service.PreviewDown(Context,
            [Container("shop_cache"), Container("orphan", service: "old"), Container("missing", service: null)],
            [Volume("shop_cache"), Volume("shop_implicit"), Volume("shop_unknown"),
                Volume("common.data"), Volume("RAW", owner: null), Volume("another-store", owner: "shop2"),
                Volume("shop_old", owner: null)], WithVolumes);

        Assert.False(report.LabelOnly);
        Assert.Equal([Candidate, RetainedUnselectedService, RetainedUnselectedService],
            report.Containers.Select(c => c.Disposition));
        Assert.Equal([Candidate, Candidate, Unknown, RetainedExternalVolume, RetainedExternalVolume,
            RetainedExternalVolume, SkippedOutsideProject], report.Volumes.Select(v => v.Disposition));
        Assert.Equal("shop_cache", report.Containers[0].Identifier);
        Assert.Equal("shop_cache", report.Volumes[0].Identifier);
    }

    [Theory]
    [InlineData("shop2")]
    [InlineData("Shop")]
    [InlineData(null)]
    public void SimilarNamesAndSummaryPropertiesAreNotOwnershipEvidence(string? owner)
    {
        var report = _service.PreviewDown(Context, [Container("shop_app_1", owner)],
            [Volume("shop_cache", owner)], WithVolumes);
        Assert.Equal(SkippedOutsideProject, Assert.Single(report.Containers).Disposition);
        Assert.Equal(SkippedOutsideProject, Assert.Single(report.Volumes).Disposition);
    }

    [Fact]
    public void SnapshotComparersCannotMakeIncorrectlyCasedKeysMatch()
    {
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ComposeConstants.ProjectLabel.ToUpperInvariant()] = "shop",
            [ComposeConstants.ServiceLabel] = "app"
        };
        var report = _service.PreviewDown(Context, [Container("one") with { Labels = labels }],
            [Volume("shop_cache") with { Labels = labels }], WithVolumes);
        Assert.Equal(SkippedOutsideProject, Assert.Single(report.Containers).Disposition);
        Assert.Equal(SkippedOutsideProject, Assert.Single(report.Volumes).Disposition);
    }

    [Fact]
    public void DefaultAndExplicitSelectionsRetainVolumesForDifferentReasons()
    {
        var volumes = new[] { Volume("shop_cache"), Volume("common.data") };
        var defaults = _service.PreviewDown(Context, [], volumes);
        var explicitAll = _service.PreviewDown(Context, [], volumes, WithVolumes with { Services = ["app"] });

        Assert.Equal([RetainedByVolumePolicy, RetainedExternalVolume], defaults.Volumes.Select(v => v.Disposition));
        Assert.Equal([RetainedPartialProject, RetainedExternalVolume], explicitAll.Volumes.Select(v => v.Disposition));
    }

    [Fact]
    public void ProfileAndExplicitSelectionMatchDownWithoutExpandingDependencies()
    {
        var context = Local("""
            services:
              app:
                image: example
              worker:
                image: example
                profiles: [batch]
                depends_on: [app]
            volumes:
              cache: {}
            """);
        var containers = new[] { Container("app"), Container("worker", service: "worker") };
        var normal = _service.PreviewDown(context, containers, [Volume("shop_cache")], WithVolumes);
        var explicitWorker = _service.PreviewDown(context, containers, [Volume("shop_cache")],
            WithVolumes with { Services = ["worker"] });
        var full = _service.PreviewDown(context with { Profiles = ["batch"] }, containers,
            [Volume("shop_cache")], WithVolumes);

        Assert.Equal([Candidate, RetainedUnselectedService], normal.Containers.Select(c => c.Disposition));
        Assert.Equal([RetainedUnselectedService, Candidate], explicitWorker.Containers.Select(c => c.Disposition));
        Assert.Equal(RetainedPartialProject, Assert.Single(normal.Volumes).Disposition);
        Assert.Equal(RetainedPartialProject, Assert.Single(explicitWorker.Volumes).Disposition);
        Assert.All(full.Containers, c => Assert.Equal(Candidate, c.Disposition));
        Assert.Equal(Candidate, Assert.Single(full.Volumes).Disposition);
    }

    [Fact]
    public void LabelOnlyFallbackCannotConfirmTheCurrentProjectOrExternalReservations()
    {
        var missing = Context with { WorkingDirectory = _directory };
        var report = _service.PreviewDown(missing, [Container("id"), Container("other", "shop2")],
            [Volume("shop_cache"), Volume("common.data")], WithVolumes);
        Assert.True(report.LabelOnly);
        Assert.Equal([Unknown, SkippedOutsideProject], report.Containers.Select(c => c.Disposition));
        Assert.All(report.Volumes, v => Assert.Equal(Unknown, v.Disposition));
        Assert.Throws<FileNotFoundException>(() =>
            _service.PreviewDown(missing with { Profiles = ["batch"] }, [], []));
    }

    [Fact]
    public void EmptySelectionPrecedesLoadingAndStrictValidationStillAppliesOtherwise()
    {
        var context = Local("services:\n  app:\n    image: example\n    unsupported: configured\n") with
        {
            ValidationMode = ComposeValidationMode.Strict
        };
        var preview = _service.PreviewDown(context, [Container("id")], [Volume("shop_cache")],
            WithVolumes with { Services = [] });
        Assert.Empty(preview.Containers);
        Assert.Empty(preview.Volumes);
        Assert.Throws<ComposeValidationException>(() => _service.PreviewDown(context, [], []));
    }

    [Fact]
    public void DuplicateIdentitiesFailAndMissingIdentitiesAreNotCandidates()
    {
        var report = _service.PreviewDown(Context, [Container("")], [Volume(" ")], WithVolumes);
        Assert.Equal(SkippedMissingIdentifier, Assert.Single(report.Containers).Disposition);
        Assert.Equal(SkippedMissingIdentifier, Assert.Single(report.Volumes).Disposition);
        var error = Assert.Throws<InvalidOperationException>(() =>
            _service.PreviewDown(Context, [Container("private-value"), Container("private-value")], []));
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public void ReportIsDetachedFromTheSourceAndOnlyExposesIdentitiesAndDispositions()
    {
        var labels = Labels("shop", "app");
        var snapshots = new List<ContainerSummary> { Container("sensitive-id") with { Labels = labels } };
        var report = _service.PreviewDown(Context, snapshots, [Volume("shop_cache")], WithVolumes);
        labels.Clear();
        snapshots.Clear();

        var item = Assert.Single(report.Containers);
        Assert.Equal(Candidate, item.Disposition);
        Assert.Equal("sensitive-id", item.Identifier);
        Assert.DoesNotContain("sensitive-id", item.ToString());
        Assert.DoesNotContain("private-value", System.Text.Json.JsonSerializer.Serialize(report));
        Assert.Throws<NotSupportedException>(() => ((IList<ComposeDownResourcePreview>)report.Containers).Clear());
    }

    private ComposeProjectContext Local(string yaml)
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"), yaml);
        return Context with { WorkingDirectory = _directory, ComposeFileName = "compose.yaml" };
    }

    private static Dictionary<string, string> Labels(string? owner, string? service = null)
    {
        var result = new Dictionary<string, string> { ["example.note"] = "private-value" };
        if (owner is not null) result[ComposeConstants.ProjectLabel] = owner;
        if (service is not null) result[ComposeConstants.ServiceLabel] = service;
        return result;
    }

    private static ContainerSummary Container(string id, string? owner = "shop", string? service = "app") => new()
    {
        ID = id, Name = "shop_app_1", Image = "example", Project = "shop", Service = "app",
        State = "running", Status = "running", Command = "private-value", Labels = Labels(owner, service)
    };

    private static VolumesSummary Volume(string name, string? owner = "shop") => new()
    {
        Name = name, Driver = "local", Labels = Labels(owner), Options = new Dictionary<string, string> { ["o"] = "private-value" }
    };

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
