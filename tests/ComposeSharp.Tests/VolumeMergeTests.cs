using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;

namespace ComposeSharp.Tests;

public sealed class VolumeMergeTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("volume-merge-").FullName;
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "volume-merge");

    // Projected from Docker Compose v5.8.1 config --format json (see docs/merge-semantics.md).
    [Fact]
    public void BaseDuplicatesKeepLastMountAtFirstPositionAndAppendNewTargets()
    {
        var project = new ComposeFileLoader().LoadMerged(Fixture, ["base.yaml", "overlays/dev.yaml"]);
        var app = project.Services.Single(service => service.Name == "app");
        Assert.Equal([
            new ComposeMount(ComposeMountType.Volume, "current", "/data", false, VolumeNoCopy: true),
            new ComposeMount(ComposeMountType.Volume, "logs", "/logs", false),
            new ComposeMount(ComposeMountType.Volume, null, "/anonymous", false)
        ], app.Mounts);
        Assert.Equal(["logs:/logs", "/anonymous"], app.Volumes);
        Assert.Equal(["old", "logs", "current"], project.Volumes);
    }

    [Fact]
    public void FirstListInOverlayCanReplaceAMountWithAnotherType()
    {
        File.WriteAllText(Path.Combine(_directory, "base.yaml"),
            "services:\n  worker:\n    image: example\n  app:\n    image: example\n");
        var project = new ComposeFileLoader().LoadMerged(_directory,
            ["base.yaml", Path.Combine(Fixture, "overlays", "dev.yaml")]);
        var worker = project.Services.Single(service => service.Name == "worker");
        Assert.Equal([
            new ComposeMount(ComposeMountType.Tmpfs, null, "/cache", false, TmpfsSizeBytes: 4096),
            new ComposeMount(ComposeMountType.Volume, "logs", "/logs", true)
        ], worker.Mounts);
        Assert.Equal(["logs:/logs:ro"], worker.Volumes);
    }

    [Fact]
    public void LaterFilesReplaceWholeMountAndPreserveEarlierOrder()
    {
        var project = new ComposeFileMerger().Merge(Fixture, ["base.yaml", "overlays/dev.yaml", "last.yaml"]);
        var app = project.Services.Single(service => service.Name == "app");
        Assert.Equal(new ComposeMount(ComposeMountType.Volume, "logs", "/data", true), app.Mounts[0]);
        Assert.Equal(["/data", "/logs", "/anonymous"], app.Mounts.Select(mount => mount.Target));
        var worker = project.Services.Single(service => service.Name == "worker");
        Assert.Equal(["/cache", "/logs", "/extra"], worker.Mounts.Select(mount => mount.Target));
        Assert.Equal(ComposeMountType.Tmpfs, worker.Mounts[0].Type);
    }

    [Fact]
    public void SingleFileStillRejectsDuplicateTargets()
    {
        var loader = new ComposeFileLoader();
        var direct = Assert.Throws<ComposeValidationException>(() => loader.Load(Fixture, "base.yaml"));
        var single = Assert.Throws<ComposeValidationException>(() => loader.LoadMerged(Fixture, ["base.yaml"]));
        Assert.Equal("services.app.volumes[2].target", direct.PropertyPath);
        Assert.Equal(direct.PropertyPath, single.PropertyPath);
        Assert.Equal(Path.Combine(Fixture, "base.yaml"), single.SourceFile);
    }

    [Fact]
    public void RelativeBindInNewListStillUsesTheFirstFileDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "nested"));
        File.WriteAllText(Path.Combine(_directory, "base.yaml"), "services:\n  app:\n    image: example\n");
        File.WriteAllText(Path.Combine(_directory, "nested", "dev.yaml"),
            "services:\n  app:\n    volumes: ['logs:/data', './fixture-only:/data:ro']\n");
        var project = new ComposeFileLoader().LoadMerged(_directory, ["base.yaml", "nested/dev.yaml"]);
        var mount = Assert.Single(Assert.Single(project.Services).Mounts);
        Assert.Equal(new ComposeMount(ComposeMountType.Bind, Path.Combine(_directory, "fixture-only"), "/data", true), mount);
    }

    [Fact]
    public void InvalidOverlayKeepsItsSourceAndMergedIndexAfterBaseDeduplication()
    {
        var bad = Path.Combine(_directory, "bad.yaml");
        File.WriteAllText(bad, """
            services:
              app:
                volumes:
                  - {type: volume, target: /anonymous, volume: {nocopy: private-value}}
            """);
        var error = Assert.Throws<ComposeValidationException>(() =>
            new ComposeFileLoader().LoadMerged(Fixture, ["base.yaml", "overlays/dev.yaml", bad]));
        Assert.Equal(bad, error.SourceFile);
        Assert.Equal("services.app.volumes[2].volume.nocopy", error.PropertyPath);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Theory]
    [InlineData("{type: image, source: private-value, target: /data}", ".type")]
    [InlineData("'old:/data:private-value'", "")]
    [InlineData("{type: volume, target: /data, volume: {nocopy: private-value}}", ".volume.nocopy")]
    public void InvalidEntryInNewListCannotDisappearBehindAValidTarget(string invalid, string suffix)
    {
        File.WriteAllText(Path.Combine(_directory, "base.yaml"), "services:\n  app:\n    image: example\n");
        var bad = Path.Combine(_directory, "bad.yaml");
        File.WriteAllText(bad, $"services:\n  app:\n    volumes: [{invalid}, 'current:/data']\n");
        var error = Assert.Throws<ComposeValidationException>(() =>
            new ComposeFileLoader().LoadMerged(_directory, ["base.yaml", "bad.yaml"]));
        Assert.Equal(bad, error.SourceFile);
        Assert.Equal("services.app.volumes[0]" + suffix, error.PropertyPath);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public void ExistingListStillAppliesOverlayReplacementsInDeclarationOrder()
    {
        File.WriteAllText(Path.Combine(_directory, "base.yaml"),
            "services:\n  app:\n    image: example\n    volumes: ['old:/data']\n");
        File.WriteAllText(Path.Combine(_directory, "dev.yaml"), """
            services:
              app:
                volumes:
                  - logs:/data
                  - {type: volume, target: /data, volume: {nocopy: invalid}}
                  - current:/data:ro
            """);
        var project = new ComposeFileLoader().LoadMerged(_directory, ["base.yaml", "dev.yaml"]);
        var mount = Assert.Single(Assert.Single(project.Services).Mounts);
        Assert.Equal(new ComposeMount(ComposeMountType.Volume, "current", "/data", true), mount);
    }

    [Fact]
    public void SeparateTmpfsShorthandStillConflictsWithAServiceMount()
    {
        var overlay = Path.Combine(_directory, "dev.yaml");
        File.WriteAllText(overlay, "services:\n  app:\n    tmpfs: /data\n");
        var error = Assert.Throws<ComposeValidationException>(() =>
            new ComposeFileLoader().LoadMerged(Fixture, ["base.yaml", overlay]));
        Assert.Equal(overlay, error.SourceFile);
        Assert.Equal("services.app.tmpfs", error.PropertyPath);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
