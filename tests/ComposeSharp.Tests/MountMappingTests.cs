using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using Docker.DotNet.Models;

namespace ComposeSharp.Tests;

public sealed class MountMappingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("mounts-").FullName;

    private ComposeProjectContext Context => new()
    {
        WorkingDirectory = _directory,
        ComposeFileName = "compose.yaml",
        ProjectName = "sample",
        SocketPath = "unix:///missing-compose-test.sock"
    };

    [Theory]
    [InlineData("/data", "ro", true)]
    [InlineData("/data", "rw", false)]
    [InlineData(@"C:\data", "ro", true)]
    [InlineData(@"C:\data", "rw", false)]
    public void Load_AnonymousVolumeWithAccessModeKeepsNullSource(string target, string mode, bool readOnly)
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"),
            $"services:\n  app:\n    image: app\n    volumes: ['{target}:{mode}']\n");
        var project = new ComposeFileLoader().Load(_directory, "compose.yaml");
        var service = Assert.Single(project.Services);
        var mount = Assert.Single(ContainerLifecycle.BuildHostConfig("sample", project, service).Mounts);
        Assert.Equal("volume", mount.Type);
        Assert.Null(mount.Source);
        Assert.Equal(target, mount.Target);
        Assert.Equal(readOnly, mount.ReadOnly);
        Assert.Empty(NetworkManager.ProjectVolumes(project, project.Services));
    }

    [Theory]
    [InlineData("old:/data", "/data:ro", true)]
    [InlineData("/data:ro", "/data:rw", false)]
    public void LoadMerged_AnonymousVolumeModeIsNotPartOfTheTarget(string original, string replacement, bool readOnly)
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"),
            $"services:\n  app:\n    image: app\n    volumes: ['{original}']\n");
        File.WriteAllText(Path.Combine(_directory, "override.yaml"),
            $"services:\n  app:\n    volumes: ['{replacement}']\n");
        var project = new ComposeFileLoader().LoadMerged(_directory, ["compose.yaml", "override.yaml"]);
        var mount = Assert.Single(Assert.Single(project.Services).Mounts);
        Assert.Null(mount.Source);
        Assert.Equal("/data", mount.Target);
        Assert.Equal(readOnly, mount.ReadOnly);
    }

    [Fact]
    public void LoadMerged_MapsMountsAndVolumeOptionsToExactDockerRequests()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mounts");
        var project = new ComposeFileLoader().LoadMerged(fixture, ["compose.yaml", "overlays/dev.yaml"]);
        Assert.Empty(project.Diagnostics);
        var service = Assert.Single(project.Services);
        var host = ContainerLifecycle.BuildHostConfig("sample", project, service);
        Assert.Null(host.Binds);
        var mounts = host.Mounts;
        Assert.Equal(["bind", "volume", "volume", "tmpfs", "bind", "volume", "bind"], mounts.Select(m => m.Type));
        Assert.Equal(["/config", "/data", "/anonymous", "/scratch", @"D:\input", "/logs", "/public"],
            mounts.Select(m => m.Target));
        Assert.Equal([Path.Combine(fixture, "current"), "sample_database", null, null, @"C:\shared",
            "sample_logs", Path.Combine(fixture, "public")], mounts.Select(m => m.Source));
        Assert.Equal([true, false, false, false, true, false, true], mounts.Select(m => m.ReadOnly));
        Assert.Equal("rprivate", mounts[0].BindOptions.Propagation);
        Assert.True(mounts[1].VolumeOptions.NoCopy);
        Assert.Null(mounts[2].VolumeOptions);
        Assert.Equal(4096, mounts[3].TmpfsOptions.SizeBytes);
        Assert.Null(mounts[4].BindOptions);

        var volume = NetworkManager.BuildVolumeCreateParameters("sample", project.VolumeDefinitions["database"]);
        Assert.Equal("sample_database", volume.Name);
        Assert.Equal("local", volume.Driver);
        Assert.Equal("tmpfs", volume.DriverOpts["type"]);
        Assert.Equal("tmpfs", volume.DriverOpts["device"]);
        Assert.Equal("size=1m", volume.DriverOpts["o"]);
        Assert.Equal("sample", volume.Labels[ComposeConstants.ProjectLabel]);
        Assert.Equal("app", volume.Labels["example.owner"]);
    }

    [Fact]
    public void ProjectVolumes_LabelsImplicitVolumesAndRefusesUnrelatedOrIncompatibleResources()
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"), """
            services:
              app:
                image: app
                volumes: ['shared:/one', 'shared:/two', '/anonymous']
            """);
        var project = new ComposeFileLoader().Load(_directory, "compose.yaml");
        Assert.Empty(NetworkManager.ProjectVolumes(project, []));
        var volume = Assert.Single(NetworkManager.ProjectVolumes(project, project.Services));
        var request = NetworkManager.BuildVolumeCreateParameters("sample", volume);
        Assert.Equal("sample_shared", request.Name);
        Assert.Equal("sample", request.Labels[ComposeConstants.ProjectLabel]);
        var existing = new VolumeResponse
        {
            Name = "sample_shared",
            Labels = new Dictionary<string, string> { [ComposeConstants.ProjectLabel] = "unrelated" }
        };
        Assert.Throws<InvalidOperationException>(() => NetworkManager.ValidateProjectVolume(request, existing));
        existing.Labels[ComposeConstants.ProjectLabel] = "sample";
        NetworkManager.ValidateProjectVolume(request, existing);
        request.DriverOpts = new Dictionary<string, string> { ["o"] = "private-value" };
        var error = Assert.Throws<InvalidOperationException>(() => NetworkManager.ValidateProjectVolume(request, existing));
        Assert.DoesNotContain("private-value", error.Message);
    }

    [Theory]
    [InlineData("['/data', 'named:/data']", null, "volumes[1].target")]
    [InlineData("['named:/data']", "/data:rw", "tmpfs")]
    public void Load_DuplicateTargetsFailBeforeCreatingResources(string volumes, string? tmpfs, string suffix)
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"),
            $"services:\n  app:\n    image: app\n    volumes: {volumes}\n    tmpfs: {tmpfs}\n");
        var error = Assert.Throws<ComposeValidationException>(() => new ComposeService().LoadProject(Context));
        Assert.Equal("services.app." + suffix, error.PropertyPath);
    }

    [Theory]
    [InlineData("'data:relative:ro'", ".target")]
    [InlineData("'data:/'", ".target")]
    [InlineData("{type: bind, source: ./data, target: /data, bind: {create_host_path: true}}", ".bind.create_host_path")]
    [InlineData("'data:/data:private-value'", "")]
    [InlineData("{type: bind, target: /config}", ".source")]
    [InlineData("{type: volume, source: ./private-value, target: /data}", ".source")]
    [InlineData("{type: tmpfs, source: private-value, target: /tmp}", ".source")]
    [InlineData("{type: image, source: private-value, target: /image}", ".type")]
    [InlineData("{type: volume, target: /data, bind: {propagation: private-value}}", ".bind")]
    [InlineData("{type: volume, target: /data, volume: {subpath: private-value}}", ".volume.subpath")]
    [InlineData("{type: bind, source: ./data, target: /data, bind: {propagation: private-value}}", ".bind.propagation")]
    [InlineData("{type: volume, target: /data, volume: private-value}", ".volume")]
    [InlineData("{type: tmpfs, target: /data, tmpfs: {size: private-value}}", ".tmpfs.size")]
    public async Task Up_RejectsUnsupportedMountsBeforeDockerAccess(string entry, string suffix)
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"), $"services:\n  app:\n    image: app\n    volumes: [{entry}]\n");
        var error = await Assert.ThrowsAsync<ComposeValidationException>(() => new ComposeService().UpAsync(Context));
        Assert.Equal("services.app.volumes[0]" + suffix, error.PropertyPath);
        Assert.Equal("app", error.ServiceName);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Theory]
    [InlineData("driver_opts: private-value", "driver_opts")]
    [InlineData("external: null", "external")]
    [InlineData("name: private-value", "name")]
    [InlineData("driver_opts: {password: [private-value]}", "driver_opts.password")]
    [InlineData("labels: {com.docker.compose.project: private-value}", "labels")]
    public void Load_RejectsUnsupportedVolumeDefinitions(string option, string property)
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"), $"services: {{}}\nvolumes:\n  data:\n    {option}\n");
        var error = Assert.Throws<ComposeValidationException>(() => new ComposeService().LoadProject(Context));
        Assert.Equal("volumes.data." + property, error.PropertyPath);
        Assert.Null(error.ServiceName);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public void LoadMerged_InvalidReplacementUsesOverlaySourceAndMergedIndex()
    {
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"),
            "services:\n  app:\n    image: app\n    volumes: ['/one', 'data:/two']\n");
        var overlay = Path.Combine(_directory, "overlay.yaml");
        File.WriteAllText(overlay,
            "services:\n  app:\n    volumes: [{type: volume, target: /two, volume: {nocopy: private-value}}]\n");
        var error = Assert.Throws<ComposeValidationException>(() =>
            new ComposeFileLoader().LoadMerged(_directory, ["compose.yaml", "overlay.yaml"]));
        Assert.Equal("services.app.volumes[1].volume.nocopy", error.PropertyPath);
        Assert.Equal(overlay, error.SourceFile);
        Assert.DoesNotContain("private-value", error.ToString());
    }

    [Fact]
    public async Task Generate_PreservesTypedMountsAndVolumeOptionsOnReload()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mounts");
        var loader = new ComposeFileLoader();
        var original = loader.Load(fixture, "compose.yaml");
        var rendered = await new ComposeService().GenerateAsync(Context with { WorkingDirectory = fixture },
            new ComposeGenerateOptions { IncludeRenderedYaml = true });
        File.WriteAllText(Path.Combine(_directory, "compose.yaml"), rendered.RenderedYaml);
        var reloaded = loader.Load(_directory, "compose.yaml");
        Assert.Equal(original.Services[0].Mounts, reloaded.Services[0].Mounts);
        Assert.Equal("size=1m", reloaded.VolumeDefinitions["database"].DriverOpts!["o"]);
        Assert.Equal("app", reloaded.VolumeDefinitions["database"].Labels!["example.owner"]);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
