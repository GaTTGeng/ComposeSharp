// Rider inspection rationale: This synchronous path is intentionally used here; switching overloads changes fixture or call sequencing.
// ReSharper disable MethodHasAsyncOverload
using System.Globalization;
using System.Text.Json;
using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Loader;

namespace ComposeSharp.Tests;

public sealed class GenerateConfigurationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "compose-generate-tests", Guid.NewGuid().ToString("N"));

    public GenerateConfigurationTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task Generate_DefaultSummaryOmitsResolvedValuesEvenWhenSerialized()
    {
        File.WriteAllText(Path.Combine(_directory, "worker.env"), "COLOR=fixture-file-value");
        File.WriteAllText(Path.Combine(_directory, "docker-compose.yml"), """
            services:
              worker:
                image: example
                env_file: [worker.env]
                environment: [MODE=fixture-inline-value]
                extra_setting: fixture-diagnostic-value
            volumes:
              data:
                driver: local
                driver_opts:
                  sample: fixture-volume-value
            """);

        IComposeService service = new ComposeService();
        var context = Context() with { WorkingDirectory = Path.Combine(_directory, ".") };
        var expected = service.LoadProject(context);
        Assert.NotEmpty(expected.Diagnostics);
        var summaries = new[]
        {
            await service.GenerateAsync(context),
            await service.GenerateAsync(context, new ComposeGenerateOptions()),
            await service.GenerateAsync(context, new ComposeGenerateOptions { Containers = ["legacy-id"] })
        };
        foreach (var summary in summaries)
        {
            Assert.Null(summary.RenderedYaml);
            Assert.Empty(summary.Environment);
            Assert.Equal(["worker"], summary.Services);
            Assert.Equal(["data"], summary.Volumes);
            var serialized = JsonSerializer.Serialize(summary);
            Assert.Equal(JsonSerializer.Serialize(expected), serialized);
            foreach (var value in new[] { "fixture-file-value", "fixture-inline-value", "fixture-volume-value", "fixture-diagnostic-value" })
            {
                Assert.DoesNotContain(value, serialized);
                Assert.DoesNotContain(value, summary.ToString());
            }
        }

        var rendered = await service.GenerateAsync(context, new ComposeGenerateOptions { IncludeRenderedYaml = true });
        Assert.Equal(Path.GetFullPath(_directory), rendered.WorkingDirectory);
        Assert.Contains("fixture-file-value", rendered.RenderedYaml);
        Assert.Contains("fixture-inline-value", rendered.RenderedYaml);
        Assert.Contains("fixture-volume-value", rendered.RenderedYaml);
        Assert.DoesNotContain("fixture-diagnostic-value", rendered.RenderedYaml);
        Assert.Null((await service.GenerateAsync(context)).RenderedYaml);
    }

    [Fact]
    public async Task Generate_RendersRetainedConfigurationThatLoadsAgain()
    {
        File.WriteAllText(Path.Combine(_directory, "worker.env"), "FROM_FILE=present\nOVERRIDE=file\n");
        File.WriteAllText(Path.Combine(_directory, "docker-compose.yml"), """
            services:
              worker:
                image: "example/worker:latest"
                build:
                  context_directory: ./ctx
                command: ["echo", "a: b # c"]
                env_file: [worker.env]
                environment:
                  - "TOKEN=$$CASH"
                  - "OVERRIDE=inline"
                ports:
                  - "[::1]:5353:53/udp"
                  - target: 54
                    host_ip: 127.0.0.1
                    name: "cost$$port"
                restart: "on-failure:3"
                labels:
                  "cost$$code": "charge"
                healthcheck:
                  test: ["CMD-SHELL", "echo ready"]
                  interval: 1500ms
                deploy:
                  replicas: 2
                  restart_policy:
                    max_retries: 4
                  resources:
                    limits:
                      nano_cpus: "250000000"
            networks:
              private:
                driver: bridge
            volumes:
              state:
            """);

        var context = Context();
        var generated = await new ComposeService().GenerateAsync(context,
            new ComposeGenerateOptions { IncludeRenderedYaml = true });

        Assert.Equal("sample", generated.Name);
        Assert.Equal(["worker"], generated.Services);
        Assert.Contains("services:", generated.RenderedYaml);
        Assert.Contains("networks:", generated.RenderedYaml);
        Assert.Contains("volumes:", generated.RenderedYaml);
        Assert.Contains("$$CASH", generated.RenderedYaml);
        Assert.Contains("context_directory: ./ctx", generated.RenderedYaml);
        Assert.Contains("cost$$code", generated.RenderedYaml);
        Assert.DoesNotContain("env_file", generated.RenderedYaml);
        Assert.DoesNotContain("driver: bridge", generated.RenderedYaml);
        Assert.Null(new ComposeService().LoadProject(context).RenderedYaml);

        File.WriteAllText(Path.Combine(_directory, "generated.yml"), generated.RenderedYaml);
        var reloaded = new ComposeFileLoader().Load(_directory, "generated.yml");
        var service = Assert.Single(reloaded.Services);
        Assert.Equal(["echo", "a: b # c"], service.Command);
        Assert.Equal(["FROM_FILE=present", "OVERRIDE=file", "TOKEN=$CASH", "OVERRIDE=inline"], service.Environment);
        Assert.Equal("::1", service.Ports[0].HostIp);
        Assert.Equal("5353", service.Ports[0].HostPort);
        Assert.Equal("53/udp", service.Ports[0].ContainerPort);
        Assert.Equal("127.0.0.1", service.Ports[1].HostIp);
        Assert.Null(service.Ports[1].HostPort);
        Assert.Equal("cost$port", service.Ports[1].Name);
        Assert.Equal("on-failure:3", service.Restart);
        Assert.Equal("./ctx", service.Build?.ContextDirectory);
        Assert.Equal("charge", service.Labels["cost$code"]);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), service.Healthcheck?.Interval);
        Assert.Equal(2, service.Deploy?.Replicas);
        Assert.Equal(4, service.Deploy?.RestartPolicy?.MaxRetries);
        Assert.Equal("250000000", service.Deploy?.Resources?.Limits?.NanoCpus);
    }

    [Fact]
    public async Task Generate_ServiceSelectionAndLegacyContainerOptionAreExplicit()
    {
        File.WriteAllText(Path.Combine(_directory, "docker-compose.yml"), """
            services:
              default:
                image: busybox
              gated:
                image: alpine
                profiles: [extra]
            """);
        var service = new ComposeService();
        var context = Context();

        var defaultResult = await service.GenerateAsync(context);
        Assert.Equal(["default"], defaultResult.Services);
        var activeProfile = await service.GenerateAsync(context with { Profiles = ["extra"] });
        Assert.Equal(["default", "gated"], activeProfile.Services);

        var empty = await service.GenerateAsync(context, new ComposeGenerateOptions { Services = [], IncludeRenderedYaml = true });
        Assert.Empty(empty.Services);
        Assert.DoesNotContain("default:", empty.RenderedYaml);

        var selection = new ComposeGenerateOptions { ProjectName = "renamed", Services = ["gated"] };
        var summary = await service.GenerateAsync(context, selection);
        Assert.Equal("renamed", summary.Name);
        Assert.Equal(["gated"], summary.Services);
        Assert.Null(summary.RenderedYaml);

        var selected = await service.GenerateAsync(context, selection with { IncludeRenderedYaml = true });
        Assert.Equal("renamed", selected.Name);
        Assert.Equal(["gated"], selected.Services);
        Assert.Contains("name: renamed", selected.RenderedYaml);
        Assert.DoesNotContain("default:", selected.RenderedYaml);

        Assert.Throws<ArgumentException>(() => service.GenerateAsync(context,
            new ComposeGenerateOptions { Services = ["missing"] }).GetAwaiter().GetResult());
        Assert.Throws<NotSupportedException>(() => service.GenerateAsync(context,
            new ComposeGenerateOptions { Containers = ["container-id"], IncludeRenderedYaml = true }).GetAwaiter().GetResult());
        Assert.Throws<ArgumentException>(() => service.GenerateAsync(context,
            new ComposeGenerateOptions { ProjectName = " " }).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task Generate_IsCultureIndependentAndHonorsCancellation()
    {
        File.WriteAllText(Path.Combine(_directory, "docker-compose.yml"), """
            services:
              web:
                image: nginx
                healthcheck:
                  test: ["CMD", "true"]
                  interval: 1250ms
            """);
        var service = new ComposeService();
        var context = Context();
        var render = new ComposeGenerateOptions { IncludeRenderedYaml = true };
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var french = (await service.GenerateAsync(context, render)).RenderedYaml;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var english = (await service.GenerateAsync(context, render)).RenderedYaml;
            Assert.Equal(english, french);
            Assert.Contains("1250ms", french);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GenerateAsync(context,
            cancellationToken: canceled.Token));
    }

    private ComposeProjectContext Context() => new()
    {
        ProjectName = "sample",
        WorkingDirectory = _directory,
        ComposeFileName = "docker-compose.yml"
    };

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
// ReSharper restore MethodHasAsyncOverload
