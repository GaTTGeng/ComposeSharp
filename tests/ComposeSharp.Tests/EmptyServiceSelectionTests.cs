using ComposeSharp.Api;
using ComposeSharp.Engine;

namespace ComposeSharp.Tests;

public sealed class EmptyServiceSelectionTests
{
    [Theory]
    [InlineData("compose.yaml", false)]
    [InlineData("compose.yaml", true)]
    [InlineData("missing.yaml", false)]
    public async Task ExplicitEmptyOperationsDoNotOpenDocker(string fileName, bool enableProfile)
    {
        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "empty-selection",
            WorkingDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dependencies"),
            ComposeFileName = fileName,
            Profiles = enableProfile ? ["extra"] : null,
            // A malformed URI ensures the test fails before any connection attempt if a client is created.
            SocketPath = "unix://[not-a-daemon"
        };

        await service.BuildAsync(context, new ComposeBuildOptions { Services = [] });
        await service.PullAsync(context, new ComposePullOptions { Services = [] });
        await service.PushAsync(context, new ComposePushOptions { Services = [] });
        await service.StopAsync(context, new ComposeStopOptions { Services = [] });
        await service.KillAsync(context, new ComposeKillOptions { Services = [] });
        await service.RemoveAsync(context, new ComposeRemoveOptions { Services = [], Stop = true });
        await service.PauseAsync(context, new ComposePauseOptions { Services = [] });
        await service.UnPauseAsync(context, new ComposePauseOptions { Services = [] });
        await service.LogsAsync(context, new ComposeLogsOptions { Services = [] });

        Assert.Empty(await service.PsAsync(context, new ComposePsOptions { Services = [] }));
        Assert.Empty(await service.ImagesAsync(context, new ComposeImagesOptions { Services = [] }));
        var wait = await service.WaitAsync(context, new ComposeWaitOptions { Services = [] });
        Assert.Empty(wait.ExitCodes);
        Assert.Equal(0, wait.Code);
    }
}
