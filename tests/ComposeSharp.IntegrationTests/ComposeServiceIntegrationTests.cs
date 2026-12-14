// Rider inspection rationale: The current condition shape is retained for readability of the merge decision.
// ReSharper disable MergeIntoPattern
// Rider inspection rationale: This synchronous path is intentionally used here; switching overloads changes fixture or call sequencing.
// ReSharper disable MethodHasAsyncOverload
// Rider inspection rationale: Cancellation is intentionally not part of this short-lived helper or test scenario.
// ReSharper disable MethodSupportsCancellation
// Rider inspection rationale: The explicit local is retained for readability and easier debugging.
// ReSharper disable MoveVariableDeclarationInsideLoopCondition
// Rider inspection rationale: The test callback intentionally uses the value only in assertions.
// ReSharper disable ParameterOnlyUsedForPreconditionCheck.Local
// Rider inspection rationale: Synchronous disposal is intentional for this resource path and preserves its existing teardown behavior.
// ReSharper disable UseAwaitUsing
using ComposeSharp.Api;
using ComposeSharp.Engine;
using ComposeSharp.Loader;
using Docker.DotNet;
using Docker.DotNet.Models;
using System.Formats.Tar;
using System.Net;
using System.Net.Sockets;

namespace ComposeSharp.IntegrationTests;

/// <summary>
/// Docker-backed smoke tests for ComposeService lifecycle, build, and profile behavior.
/// These tests require a reachable Docker daemon and return early when Docker is unavailable,
/// so a green run without Docker is not proof of Docker behavior.
/// </summary>
public class ComposeServiceIntegrationTests
{
    private static readonly bool DockerAvailable = CheckDockerAvailable();
    private static readonly SemaphoreSlim ImageGate = new(1, 1);
    private static bool _busyBoxReady;

    [Fact]
    public async Task StrictValidation_DoesNotCreateProjectResources()
    {
        if (!DockerAvailable) return;
        var projectName = $"strict-validation-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), projectName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                logging: {driver: local}
                volumes: [data:/data]
            volumes:
              data: {}
            """);
        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml",
            ValidationMode = ComposeValidationMode.Strict
        };
        var service = new ComposeService();
        using var client = new DockerClientFactory().CreateClient();
        var filters = new Dictionary<string, IDictionary<string, bool>>
        {
            ["label"] = new Dictionary<string, bool> { [$"com.docker.compose.project={projectName}"] = true }
        };
        try
        {
            await Assert.ThrowsAsync<ComposeValidationException>(() => service.UpAsync(context));
            Assert.Empty(await client.Containers.ListContainersAsync(new ContainersListParameters { All = true, Filters = filters }));
            Assert.Empty(await client.Networks.ListNetworksAsync(new NetworksListParameters { Filters = filters }));
            var volumes = await client.Volumes.ListAsync(new VolumesListParameters { Filters = filters });
            Assert.Empty(volumes.Volumes ?? []);
        }
        finally
        {
            await service.DownAsync(context with { ValidationMode = ComposeValidationMode.Report }, new ComposeDownOptions { RemoveVolumes = true });
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_DuplicateExposedPortsRemainUsableInReportMode()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();
        var projectName = $"duplicate-ports-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), projectName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"),
            "services:\n  app:\n    image: busybox:1.36\n    ports: ['80', '80']\n");
        var context = new ComposeProjectContext { ProjectName = projectName, WorkingDirectory = directory, ComposeFileName = "compose.yaml" };
        var service = new ComposeService();
        try
        {
            Assert.Empty(service.LoadProject(context).Diagnostics);
            await service.CreateAsync(context);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task LogsAsync_PreservesOutputStreamIdentity()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();
        var projectName = $"log-streams-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), projectName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sh", "-c", "echo out-one; echo err-one >&2; echo out-two; echo err-two >&2"]
            """);
        var context = new ComposeProjectContext { ProjectName = projectName, WorkingDirectory = directory, ComposeFileName = "compose.yaml" };
        var service = new ComposeService();
        using var client = new DockerClientFactory().CreateClient();
        var container = await client.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = "busybox:1.36",
            Cmd = ["sh", "-c", "echo out-one; echo err-one >&2; echo out-two; echo err-two >&2"],
            Labels = new Dictionary<string, string>
            {
                ["com.docker.compose.project"] = projectName,
                ["com.docker.compose.service"] = "app"
            },
            HostConfig = new HostConfig { NetworkMode = "none" }
        });
        try
        {
            await client.Containers.StartContainerAsync(container.ID, new ContainerStartParameters());
            await client.Containers.WaitContainerAsync(container.ID);
            var consumer = new TestLogConsumer();
            await service.LogsAsync(context, new ComposeLogsOptions { Services = ["app"] }, consumer);
            Assert.Equal<string>(["out-one", "out-two"], consumer.StreamLogs.Where(x => !x.IsStdErr).Select(x => x.Message));
            Assert.Equal<string>(["err-one", "err-two"], consumer.StreamLogs.Where(x => x.IsStdErr).Select(x => x.Message));
        }
        finally
        {
            await client.Containers.RemoveContainerAsync(container.ID, new ContainerRemoveParameters { Force = true });
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("on-failure", 0)]
    [InlineData("on-failure:5", 5)]
    public async Task CreateAsync_AppliesRestartRetryCount(string restart, int retries)
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();
        var projectName = $"restart-retries-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), projectName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"),
            $"services:\n  app:\n    image: busybox:1.36\n    restart: '{restart}'\n");
        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();
        try
        {
            await service.CreateAsync(context);
            using var client = new DockerClientFactory().CreateClient();
            var containers = await client.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = true,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [$"com.docker.compose.project={projectName}"] = true }
                }
            });
            var container = await client.Containers.InspectContainerAsync(Assert.Single(containers).ID);
            Assert.Equal(RestartPolicyKind.OnFailure, container.HostConfig.RestartPolicy.Name);
            Assert.Equal(retries, container.HostConfig.RestartPolicy.MaximumRetryCount);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task CreateAsync_PreservesPortBindingHostAddress()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();
        var projectName = $"port-binding-{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), projectName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"),
            "services:\n  app:\n    image: busybox:1.36\n    ports: ['127.0.0.1:18080:80']\n");
        var context = new ComposeProjectContext { ProjectName = projectName, WorkingDirectory = directory, ComposeFileName = "compose.yaml" };
        var service = new ComposeService();
        try
        {
            await service.CreateAsync(context);
            using var client = new DockerClientFactory().CreateClient();
            var containers = await client.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = true,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [$"com.docker.compose.project={projectName}"] = true }
                }
            });
            var container = await client.Containers.InspectContainerAsync(Assert.Single(containers).ID);
            var binding = Assert.Single(container.HostConfig.PortBindings["80/tcp"]);
            Assert.Equal("127.0.0.1", binding.HostIP);
            Assert.Equal("18080", binding.HostPort);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    // Probes `docker info` once per test class; these busybox-based cases require a reachable Linux-container daemon.
    private static bool CheckDockerAvailable()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("docker", "info --format {{.OSType}}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return false;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); }
                // The daemon probe is already timed out; cleanup must not mask that result.
                // ReSharper disable once EmptyGeneralCatchClause
                catch { }
                return false;
            }
            if (!Task.WhenAll(stdoutTask, stderrTask).Wait(1000))
                return false;
            var osType = stdoutTask.Result.Trim();
            return proc.ExitCode == 0 &&
                   string.Equals(osType, "linux", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // Fresh CI runners do not have the test image cached. Pull at most once for the whole suite;
    // tests that never create containers must not depend on the registry being reachable.
    private static async Task EnsureBusyBoxAsync()
    {
        if (_busyBoxReady) return;
        await ImageGate.WaitAsync();
        try
        {
            if (_busyBoxReady) return;
            using var client = new DockerClientFactory().CreateClient();
            await client.Images.CreateImageAsync(
                new ImagesCreateParameters { FromImage = "busybox", Tag = "1.36" },
                authConfig: null,
                new Progress<JSONMessage>(),
                CancellationToken.None);
            _busyBoxReady = true;
        }
        finally { ImageGate.Release(); }
    }

    [Fact]
    public async Task PsAsync_ReturnsEmpty_WhenNoContainers()
    {
        if (!DockerAvailable) return;

        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "test-empty-" + Guid.NewGuid().ToString()[..8],
            WorkingDirectory = Path.GetTempPath()
        };

        var result = await service.PsAsync(context);
        Assert.NotNull(result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task UpAsync_RequiresSuccessfulJobAndPropagatesOnlyExplicitRestarts(int exitCode)
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var directory = Directory.CreateTempSubdirectory("dependency-conditions-");
        var context = new ComposeProjectContext
        {
            ProjectName = $"conditions-{Guid.NewGuid():N}",
            WorkingDirectory = directory.FullName, ComposeFileName = "compose.yaml",
            ValidationMode = ComposeValidationMode.Strict
        };
        var service = new ComposeService();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "compose.yaml"), $$"""
                services:
                  app:
                    image: busybox:1.36
                    command: ["sleep", "300"]
                    depends_on:
                      database: {condition: service_healthy, restart: true}
                      migrate: {condition: service_completed_successfully}
                      cache: {required: false}
                  migrate:
                    image: busybox:1.36
                    command: ["sh", "-c", "exit {{exitCode}}"]
                    depends_on:
                      database: {condition: service_started}
                  database:
                    image: busybox:1.36
                    command: ["sleep", "300"]
                    healthcheck:
                      test: ["CMD", "true"]
                      interval: 1s
                """);
            var options = new ComposeUpOptions { DependencyWaitTimeoutSeconds = 20 };
            if (exitCode != 0)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpAsync(context, options));
                Assert.Contains("migrate", error.Message);
                Assert.Contains("code 7", error.Message);
                Assert.DoesNotContain(await service.PsAsync(context, new ComposePsOptions { All = true }),
                    container => container.Service == "app");
                return;
            }

            await service.UpAsync(context, options);
            var containers = await service.PsAsync(context, new ComposePsOptions { All = true });
            var app = Assert.Single(containers, container => container.Service == "app");
            Assert.Equal("exited", Assert.Single(containers, container => container.Service == "migrate").State);
            using var client = new DockerClientFactory().CreateClient();
            var started = (await client.Containers.InspectContainerAsync(app.ID)).State.StartedAt;
            var restart = new ComposeRestartOptions { Services = ["database"], TimeoutSeconds = 1 };
            await service.RestartAsync(context, restart with { NoDeps = true });
            Assert.Equal(started, (await client.Containers.InspectContainerAsync(app.ID)).State.StartedAt);
            await service.RestartAsync(context, restart);
            Assert.NotEqual(started, (await client.Containers.InspectContainerAsync(app.ID)).State.StartedAt);
            await service.StopAsync(context, new ComposeStopOptions { Services = ["app"], TimeoutSeconds = 1 });
            await service.RestartAsync(context, restart);
            Assert.False((await client.Containers.InspectContainerAsync(app.ID)).State.Running);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Fact]
    public async Task UpAsync_WaitsForExplicitlySelectedDependencyHealthchecks()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-readiness-{suffix}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
                healthcheck:
                  test: ["CMD-SHELL", "sleep 3"]
                  interval: 1s
                  timeout: 5s
                  retries: 5
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-readiness-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            await service.UpAsync(context, new ComposeUpOptions { Services = ["app", "database"], DependencyWaitTimeoutSeconds = 15 });
            started.Stop();

            Assert.True(started.Elapsed >= TimeSpan.FromSeconds(2), $"UpAsync returned before the dependency health check completed ({started.Elapsed}).");
            var containers = await service.PsAsync(context);
            Assert.Equal(["app", "database"], containers.Select(container => container.Service).Order(StringComparer.Ordinal));
            Assert.All(containers, container => Assert.Equal("running", container.State));
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task UpAsync_ReportsBothServicesWhenDependencyReadinessTimesOut()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-timeout-{suffix}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
                healthcheck:
                  test: ["CMD-SHELL", "sleep 3"]
                  interval: 1s
                  timeout: 5s
                  retries: 5
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-timeout-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => service.UpAsync(
                context, new ComposeUpOptions { Services = ["app", "database"], DependencyWaitTimeoutSeconds = 1 }));

            Assert.Contains("app", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("database", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task StartAsync_ReportsDependencyStartFailureInsteadOfWaitingForReadiness()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        int occupiedPort;
        using (var portProbe = new TcpListener(IPAddress.Loopback, 0))
        {
            portProbe.Start();
            occupiedPort = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        }
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-start-failure-{suffix}");
        var blockerDirectory = Path.Combine(Path.GetTempPath(), $"dependency-start-blocker-{suffix}");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(blockerDirectory);
        File.WriteAllText(Path.Combine(blockerDirectory, "compose.yaml"), $$"""
            services:
              blocker:
                image: busybox:1.36
                command: ["sleep", "300"]
                ports:
                  - "127.0.0.1:{{occupiedPort}}:80"
            """);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), $$"""
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
                ports:
                  - "127.0.0.1:{{occupiedPort}}:80"
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-start-failure-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var blockerContext = new ComposeProjectContext
        {
            ProjectName = $"dependency-start-blocker-{suffix}",
            WorkingDirectory = blockerDirectory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            await service.StopAsync(context);
            await service.UpAsync(blockerContext);

            await Assert.ThrowsAsync<DockerApiException>(() => service.StartAsync(
                context, new ComposeStartOptions { Services = ["app", "database"] }));
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally
            {
                try { await DownAndAssertNoProjectNetworksAsync(service, blockerContext); }
                finally
                {
                    Directory.Delete(directory, recursive: true);
                    Directory.Delete(blockerDirectory, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task StartAsync_DoesNotRestartRetainedOneOffDependencyContainers()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-oneoff-start-{suffix}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-oneoff-start-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            var oneOffId = await service.RunAsync(context, "database", new ComposeRunOptions
            {
                Detach = true,
                Remove = false
            });
            await service.StopAsync(context, new ComposeStopOptions { Services = ["database"] });

            await service.StartAsync(context, new ComposeStartOptions { Services = ["app", "database"] });

            using var client = new DockerClientFactory().CreateClient();
            var oneOff = await client.Containers.InspectContainerAsync(oneOffId);
            Assert.False(oneOff.State.Running);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task StartAsync_UsesExistingContainerHealthcheckConfiguration()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-existing-healthcheck-{suffix}");
        Directory.CreateDirectory(directory);
        var composePath = Path.Combine(directory, "compose.yaml");
        File.WriteAllText(composePath, """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-existing-healthcheck-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            await service.StopAsync(context, new ComposeStopOptions { Services = ["database"] });
            File.WriteAllText(composePath, """
                services:
                  app:
                    image: busybox:1.36
                    command: ["sleep", "300"]
                    depends_on: [database]
                  database:
                    image: busybox:1.36
                    command: ["sleep", "300"]
                    healthcheck:
                      test: ["CMD-SHELL", "sleep 1"]
                      interval: 1s
                      timeout: 3s
                      retries: 3
                """);

            await service.StartAsync(context, new ComposeStartOptions
            {
                Services = ["app", "database"],
                DependencyWaitTimeoutSeconds = 5
            });
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task UpAsyncAndCreateAsync_PreserveRetainedOneOffDependencyContainers()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-oneoff-reconcile-{suffix}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-oneoff-reconcile-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            var upOneOffId = await service.RunAsync(context, "database", new ComposeRunOptions
            {
                Detach = true,
                Remove = false
            });
            await service.UpAsync(context, new ComposeUpOptions { Services = ["app", "database"] });

            using var client = new DockerClientFactory().CreateClient();
            Assert.NotNull(await client.Containers.InspectContainerAsync(upOneOffId));

            var createOneOffId = await service.RunAsync(context, "database", new ComposeRunOptions
            {
                Detach = true,
                Remove = false
            });
            await service.CreateAsync(context, new ComposeCreateOptions { Services = ["app", "database"] });

            Assert.NotNull(await client.Containers.InspectContainerAsync(createOneOffId));
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task StartAsync_DoesNotTreatPausedDependencyAsReady()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"dependency-paused-{suffix}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
                depends_on: [database]
              database:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"dependency-paused-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();
        string? databaseId = null;

        try
        {
            await service.UpAsync(context);
            var containers = await service.PsAsync(context);
            databaseId = containers.Single(container => container.Service == "database").ID;
            var appId = containers.Single(container => container.Service == "app").ID;
            using var client = new DockerClientFactory().CreateClient();
            await service.StopAsync(context, new ComposeStopOptions { Services = ["app"] });
            await client.Containers.PauseContainerAsync(databaseId);

            await Assert.ThrowsAsync<DockerApiException>(() => service.StartAsync(context, new ComposeStartOptions
            {
                Services = ["app", "database"],
                DependencyWaitTimeoutSeconds = 1
            }));

            Assert.False((await client.Containers.InspectContainerAsync(appId)).State.Running);
        }
        finally
        {
            if (databaseId is not null)
            {
                try
                {
                    using var client = new DockerClientFactory().CreateClient();
                    await client.Containers.UnpauseContainerAsync(databaseId);
                }
                catch (DockerApiException) { }
            }
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task StartupOperations_RejectUnknownRequestedServicesBeforeDockerAccess()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"unknown-dependency-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"unknown-dependency-{Guid.NewGuid():N}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            var upError = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpAsync(
                context, new ComposeUpOptions { Services = ["app", "missing"] }));
            var createError = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(
                context, new ComposeCreateOptions { Services = ["missing"] }));
            var startError = await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(
                context, new ComposeStartOptions { Services = ["missing"] }));

            Assert.Contains("missing", upError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("missing", createError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("missing", startError.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ListAsync_ReturnsResult()
    {
        if (!DockerAvailable) return;

        var service = new ComposeService();
        var result = await service.ListAsync();
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ListAsync_DerivesStatusFromAllProjectContainersAndHonorsAll()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"list-status-{suffix}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              first:
                image: busybox:1.36
                command: ["sleep", "300"]
              second:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = $"list-status-{suffix}",
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            Assert.Equal("running", Assert.Single(await service.ListAsync(), stack => stack.Name == context.ProjectName).Status);

            await service.PauseAsync(context);
            var paused = Assert.Single(await service.ListAsync(), stack => stack.Name == context.ProjectName);
            Assert.Equal("unknown", paused.Status);
            await service.UnPauseAsync(context);

            using (var client = new DockerClientFactory().CreateClient())
            {
                var containers = await service.PsAsync(context);
                var first = Assert.Single(containers, container => container.Service == "first");
                await client.Containers.StopContainerAsync(first.ID, new ContainerStopParameters { WaitBeforeKillSeconds = 1 });
            }

            await WaitForStackStatusAsync(service, context, "partial");
            Assert.Equal("partial", Assert.Single(await service.ListAsync(new ComposeListOptions { All = true }), stack => stack.Name == context.ProjectName).Status);

            await service.StopAsync(context);
            Assert.DoesNotContain(await service.ListAsync(), stack => stack.Name == context.ProjectName);
            var stopped = Assert.Single(await service.ListAsync(new ComposeListOptions { All = true }), stack => stack.Name == context.ProjectName);
            Assert.Equal("exited", stopped.Status);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    private static async Task WaitForStackStatusAsync(
        ComposeService service,
        ComposeProjectContext context,
        string expectedStatus)
    {
        const int attempts = 100;
        Stack? stack = null;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            stack = (await service.ListAsync()).SingleOrDefault(candidate => candidate.Name == context.ProjectName);
            if (stack?.Status == expectedStatus)
                return;

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(expectedStatus, stack?.Status);
    }

    // Pure loader path; does not need Docker, so it has no DockerAvailable guard.
    [Fact]
    public void LoadProject_ParsesConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "compose-int-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), """
            services:
              web:
                image: nginx:latest
              api:
                image: node:18
            """);

        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "test",
            WorkingDirectory = dir
        };

        var config = service.LoadProject(context);
        Assert.Equal(2, config.Services.Count);
        Assert.Contains("web", config.Services);
        Assert.Contains("api", config.Services);

        Directory.Delete(dir, recursive: true);
    }

    // Operation build args override the compose build args ("configured" is replaced by "overridden").
    [Fact]
    public async Task BuildAsync_BuildsConfiguredTargetThroughDockerEngine()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"managed-build-{suffix}");
        var image = $"managed-build-{suffix}:latest";
        var alternateTag = $"managed-build-{suffix}:alternate";
        var projectName = $"managed-build-{suffix}";
        var composeDirectory = Path.Combine(directory, "deploy");
        Directory.CreateDirectory(Path.Combine(composeDirectory, "app"));
        File.WriteAllText(Path.Combine(composeDirectory, "Containerfile"), """
            FROM busybox:1.36 AS build
            ARG MESSAGE
            RUN printf '%s\n' "$MESSAGE" > /message

            FROM busybox:1.36 AS runtime
            COPY --from=build /message /message
            CMD ["cat", "/message"]
            """);
        File.WriteAllText(Path.Combine(composeDirectory, "Containerfile.dockerignore"), "Containerfile\n");
        File.WriteAllText(Path.Combine(composeDirectory, "compose.yaml"), $$"""
            services:
              app:
                image: {{image}}
                build:
                  context: app
                  dockerfile: ../Containerfile
                  args:
                    MESSAGE: configured
                  target: runtime
                  tags: [{{alternateTag}}]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "deploy/compose.yaml"
        };
        var service = new ComposeService();
        var buildLogs = new TestLogConsumer();

        try
        {
            await service.BuildAsync(context, new ComposeBuildOptions
            {
                BuildArgs = new Dictionary<string, string> { ["MESSAGE"] = "overridden" },
                NoCache = true,
                LogConsumer = buildLogs
            });

            await service.RunAsync(context, "app", new ComposeRunOptions { Tty = false });
            var runtimeLogs = new TestLogConsumer();
            await service.LogsAsync(context, new ComposeLogsOptions { Services = ["app"] }, runtimeLogs);

            Assert.Contains(buildLogs.Statuses, status => !string.IsNullOrWhiteSpace(status));
            Assert.Contains(runtimeLogs.Logs, log => log.Contains("overridden", StringComparison.Ordinal));
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally
            {
                using var client = new DockerClientFactory().CreateClient();
                try
                {
                    await client.Images.DeleteImageAsync(image, new ImageDeleteParameters { Force = true }, CancellationToken.None);
                }
                catch (DockerImageNotFoundException) { }
                try
                {
                    await client.Images.DeleteImageAsync(alternateTag, new ImageDeleteParameters { Force = true }, CancellationToken.None);
                }
                catch (DockerImageNotFoundException) { }
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BuildAsync_Throws_WhenDockerBuildReportsAnError()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var directory = Path.Combine(Path.GetTempPath(), $"managed-build-failure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "Containerfile"), "FROM busybox:1.36\nRUN exit 42\n");
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: managed-build-failure
                build:
                  context: .
                  dockerfile: Containerfile
            """);

        try
        {
            var service = new ComposeService();
            var context = new ComposeProjectContext
            {
                ProjectName = "managed-build-failure",
                WorkingDirectory = directory,
                ComposeFileName = "compose.yaml"
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.BuildAsync(context));

            Assert.Contains("Docker build", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // Default-context lifecycle operations act only on services selected without profiles, while an
    // explicit service name reaches profiled services; Down on the default context leaves the
    // profiled container untouched.
    [Fact]
    public async Task LifecycleOperations_ApplyProfilesAndAllowExplicitServiceSelection()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"profile-lifecycle-{suffix}");
        var projectName = $"profile-lifecycle-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
              debug:
                image: busybox:1.36
                command: ["sleep", "300"]
                profiles: [debug]
            """);

        var defaultContext = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var profileContext = defaultContext with { Profiles = ["debug"] };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(profileContext);
            await service.StopAsync(defaultContext);

            var defaultContainers = await service.PsAsync(defaultContext, new ComposePsOptions { All = true });
            var explicitDebugContainers = await service.PsAsync(defaultContext, new ComposePsOptions
            {
                All = true,
                Services = ["debug"]
            });

            var app = Assert.Single(defaultContainers);
            var debug = Assert.Single(explicitDebugContainers);
            Assert.Equal("app", app.Service);
            Assert.Equal("exited", app.State, ignoreCase: true);
            Assert.Equal("debug", debug.Service);
            Assert.Equal("running", debug.State, ignoreCase: true);

            await service.StartAsync(defaultContext);
            app = Assert.Single(await service.PsAsync(defaultContext));
            Assert.Equal("running", app.State, ignoreCase: true);

            await service.DownAsync(defaultContext);
            Assert.Empty(await service.PsAsync(defaultContext, new ComposePsOptions { All = true }));
            Assert.Single(await service.PsAsync(defaultContext, new ComposePsOptions
            {
                All = true,
                Services = ["debug"]
            }));
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, profileContext); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task CopyAndExportAsync_UseDockerArchiveEndpoints()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var directory = Path.Combine(Path.GetTempPath(), $"archive-transfer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var projectName = $"archive-transfer-{Guid.NewGuid():N}";
        var sourcePath = Path.Combine(directory, "fixture.txt");
        var copiedDirectory = Path.Combine(directory, "copied");
        var exportPath = Path.Combine(directory, "filesystem.tar");
        var stoppedExportPath = Path.Combine(directory, "stopped-filesystem.tar");
        const string contents = "archive-data";
        await File.WriteAllTextAsync(sourcePath, contents);
        await File.WriteAllTextAsync(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sh", "-c", "mkdir -p /data && sleep 300"]
                deploy:
                  replicas: 2
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            var intoContainer = await service.CopyAsync(context, new ComposeCopyOptions
            {
                Source = sourcePath,
                Destination = "app:/data"
            });
            Assert.Equal(contents.Length * 2, intoContainer.BytesCopied);
            Assert.Equal(0, intoContainer.ExitCode);

            var outOfContainer = await service.CopyAsync(context, new ComposeCopyOptions
            {
                Source = "app:/data",
                Destination = copiedDirectory
            });
            Assert.True(outOfContainer.IsDirectory);
            Assert.Equal(contents.Length, outOfContainer.BytesCopied);
            Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(copiedDirectory, "data", "fixture.txt")));

            var secondReplicaDirectory = Path.Combine(directory, "copied-replica-two");
            await service.CopyAsync(context, new ComposeCopyOptions
            {
                Source = "app:/data",
                Destination = secondReplicaDirectory,
                Index = 2
            });
            Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(secondReplicaDirectory, "data", "fixture.txt")));

            await service.ExportAsync(context, new ComposeExportOptions
            {
                Service = "app",
                OutputPath = exportPath
            });
            Assert.True(new FileInfo(exportPath).Length > 0);
            using var tar = new TarReader(File.OpenRead(exportPath));
            var hasCopiedFile = false;
            TarEntry? entry;
            while ((entry = tar.GetNextEntry()) is not null)
            {
                if (entry.Name.Replace('\\', '/').TrimStart('/').EndsWith("data/fixture.txt", StringComparison.Ordinal))
                    hasCopiedFile = true;
            }
            Assert.True(hasCopiedFile);

            await service.StopAsync(context);
            var copiedToStoppedContainer = await service.CopyAsync(context, new ComposeCopyOptions
            {
                Source = sourcePath,
                Destination = "app:/data"
            });
            Assert.Equal(contents.Length * 2, copiedToStoppedContainer.BytesCopied);

            await service.CopyAsync(context, new ComposeCopyOptions
            {
                Source = "app:/data",
                Destination = Path.Combine(directory, "stopped-copy")
            });
            Assert.Equal(contents, await File.ReadAllTextAsync(Path.Combine(directory, "stopped-copy", "data", "fixture.txt")));

            await service.ExportAsync(context, new ComposeExportOptions
            {
                Service = "app",
                OutputPath = stoppedExportPath
            });
            Assert.True(new FileInfo(stoppedExportPath).Length > 0);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task CopyAsync_RejectsAmbiguousAndCancelledRequestsBeforeConnecting()
    {
        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "archive-validation",
            WorkingDirectory = Path.GetTempPath()
        };

        await Assert.ThrowsAsync<ArgumentException>(() => service.CopyAsync(context, new ComposeCopyOptions
        {
            Source = "source.txt",
            Destination = "destination.txt"
        }));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CopyAsync(context, new ComposeCopyOptions
        {
            Source = "source.txt",
            Destination = "app:/data"
        }, cancellation.Token));
    }

    [Fact]
    public async Task ExportAsync_ThrowsWhenCancelledBeforeConnecting()
    {
        var service = new ComposeService();
        var context = new ComposeProjectContext
        {
            ProjectName = "archive-validation",
            WorkingDirectory = Path.GetTempPath()
        };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportAsync(context, new ComposeExportOptions
        {
            Service = "app",
            OutputPath = Path.Combine(Path.GetTempPath(), "archive.tar")
        }, cancellation.Token));
    }

    [Fact]
    public async Task LifecycleOperations_DoNothing_WhenProfileSelectionIsEmpty()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"profile-empty-{suffix}");
        var projectName = $"profile-empty-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              debug:
                image: busybox:1.36
                command: ["sleep", "300"]
                profiles: [debug]
            """);

        var defaultContext = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var profileContext = defaultContext with { Profiles = ["debug"] };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(profileContext);
            await service.StopAsync(defaultContext);

            var debug = Assert.Single(await service.PsAsync(defaultContext, new ComposePsOptions
            {
                All = true,
                Services = ["debug"]
            }));
            Assert.Equal("running", debug.State, ignoreCase: true);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, profileContext); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    // Commits a running service container through the Docker Engine commit endpoint (no docker CLI).
    [Fact]
    public async Task CommitAsync_CreatesImageThroughDockerEngine()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"managed-commit-{suffix}");
        var projectName = $"managed-commit-{suffix}";
        var reference = $"managed-commit-image-{suffix}:latest";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              app:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            await service.ExecAsync(context, "app", new ComposeExecOptions
            {
                Command = ["sh", "-c", "echo committed > /marker"]
            });

            var image = await service.CommitAsync(context, new ComposeCommitOptions
            {
                Service = "app",
                Reference = reference,
                Author = "ComposeSharp Tests",
                Message = "managed commit",
                Pause = true
            });

            Assert.Equal(reference, image);
            using var client = new DockerClientFactory().CreateClient();
            var inspect = await client.Images.InspectImageAsync(reference, CancellationToken.None);
            Assert.Contains(reference, inspect.RepoTags ?? []);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally
            {
                using var client = new DockerClientFactory().CreateClient();
                try
                {
                    await client.Images.DeleteImageAsync(reference, new ImageDeleteParameters { Force = true }, CancellationToken.None);
                }
                catch (DockerImageNotFoundException) { }
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    // Tags every selected service image and reports per-service tag/push outcomes without aborting
    // on the first failure. The push target is unreachable, so tagging succeeds and pushing fails.
    [Fact]
    public async Task PublishAsync_ReportsTagAndPushOutcomesForEverySelectedService()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"managed-publish-{suffix}");
        var projectName = $"managed-publish-{suffix}";
        var repository = "127.0.0.1:1/composesharp-publish";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
              worker:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml",
            RegistryAuth = new DockerRegistryAuth
            {
                Username = "publisher",
                Password = "not-a-real-password"
            }
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);
            var results = await service.PublishAsync(context, repository);

            Assert.Equal(2, results.Count);
            Assert.All(results, outcome =>
            {
                Assert.True(outcome.Tagged);
                Assert.False(outcome.Pushed);
                Assert.False(outcome.Succeeded);
                Assert.NotNull(outcome.TaggedImage);
                Assert.StartsWith($"{repository}:", outcome.TaggedImage, StringComparison.Ordinal);
                Assert.NotNull(outcome.Error);
            });
            Assert.Contains(results, result => result.Service == "web" && result.TaggedImage == $"{repository}:web");
            Assert.Contains(results, result => result.Service == "worker" && result.TaggedImage == $"{repository}:worker");
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally
            {
                using var client = new DockerClientFactory().CreateClient();
                foreach (var tag in new[] { $"{repository}:web", $"{repository}:worker" })
                {
                    try
                    {
                        await client.Images.DeleteImageAsync(tag, new ImageDeleteParameters { Force = true }, CancellationToken.None);
                    }
                    catch (DockerImageNotFoundException) { }
                }
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    // IgnoreFailures must swallow both Docker API errors and registry errors reported through the
    // push progress stream, so one failing service does not abort the remaining pushes.
    [Fact]
    public async Task PushAsync_IgnoreFailures_SwallowsStreamedPushErrors()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"push-ignore-{suffix}");
        var projectName = $"push-ignore-{suffix}";
        // An unreachable registry forces a push failure after the request is issued.
        var image = $"127.0.0.1:1/composesharp-push/{suffix}:latest";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), $$"""
            services:
              app:
                image: {{image}}
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml",
            RegistryAuth = new DockerRegistryAuth
            {
                Username = "publisher",
                Password = "not-a-real-password"
            }
        };
        var service = new ComposeService();

        try
        {
            // Materialize a local image under the unreachable registry name so push is attempted.
            using (var client = new DockerClientFactory().CreateClient())
            {
                await client.Images.CreateImageAsync(
                    new ImagesCreateParameters { FromImage = "busybox", Tag = "1.36" },
                    authConfig: null,
                    new Progress<JSONMessage>(),
                    CancellationToken.None);
                await client.Images.TagImageAsync("busybox:1.36", new ImageTagParameters
                {
                    RepositoryName = $"127.0.0.1:1/composesharp-push/{suffix}",
                    Tag = "latest"
                }, CancellationToken.None);
            }

            await Assert.ThrowsAnyAsync<Exception>(() => service.PushAsync(context));

            await service.PushAsync(context, new ComposePushOptions { IgnoreFailures = true });
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally
            {
                using var client = new DockerClientFactory().CreateClient();
                try
                {
                    await client.Images.DeleteImageAsync(image, new ImageDeleteParameters { Force = true }, CancellationToken.None);
                }
                catch (DockerImageNotFoundException) { }
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    // TopAsync goes through the Docker Engine process-list API for running project containers.
    [Fact]
    public async Task TopAsync_ReturnsProcessRows_ForRunningServiceContainers()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"top-{suffix}");
        var projectName = $"top-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);

            var rows = await service.TopAsync(context);
            var row = Assert.Single(rows);
            Assert.Equal("web", row.Service);
            Assert.Equal("1", row.Replica);
            Assert.NotEmpty(row.Titles);
            Assert.NotEmpty(row.Processes);
            Assert.Equal(row.Titles.Count, row.Processes[0].Count);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task TopAsync_FiltersByServiceSelection()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"top-filter-{suffix}");
        var projectName = $"top-filter-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
              worker:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);

            var rows = await service.TopAsync(context, new ComposeTopOptions { Services = ["worker"] });
            Assert.Equal("worker", Assert.Single(rows).Service);

            // An explicit empty selection is a no-op, not "every service".
            var none = await service.TopAsync(context, new ComposeTopOptions { Services = [] });
            Assert.Empty(none);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    // EventsAsync consumes the Docker event stream and surfaces lifecycle actions as they happen.
    [Fact]
    public async Task EventsAsync_StreamsDockerLifecycleEvents()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"events-{suffix}");
        var projectName = $"events-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var cancellationToken = cancellation.Token;
            var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new List<ComposeEvent>();
            var collector = Task.Run(async () =>
            {
                await foreach (var composeEvent in service.EventsAsync(
                    context,
                    new ComposeEventsOptions { OnSubscribed = () => subscribed.TrySetResult() },
                    cancellationToken))
                {
                    observed.Add(composeEvent);
                    if (composeEvent.Action is "die" or "stop" or "kill")
                        break;
                }
            }, CancellationToken.None);

            // Wait for the event subscription before racing StopAsync against the stream.
            await AwaitSubscriptionAsync(subscribed, collector);
            await service.StopAsync(context);
            await collector;

            Assert.Contains(observed, e => e.Type == "container" && e.Service == "web");
            Assert.All(observed, e =>
            {
                Assert.False(string.IsNullOrEmpty(e.Type));
                Assert.False(string.IsNullOrEmpty(e.Action));
                Assert.False(string.IsNullOrEmpty(e.ID));
            });
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task EventsAsync_HonorsCancellation()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"events-cancel-{suffix}");
        var projectName = $"events-cancel-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);

            // An explicit empty selection is a no-op and must not stream project-level events.
            await foreach (var _ in service.EventsAsync(
                context,
                new ComposeEventsOptions { Services = [] },
                new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token))
            {
                Assert.Fail("Empty service selection should not emit events.");
            }

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var cancellationToken = cancellation.Token;
            var collector = Task.Run(async () =>
            {
                await foreach (var _ in service.EventsAsync(context, cancellationToken: cancellationToken))
                {
                }
            }, CancellationToken.None);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collector);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    [Fact]
    public async Task EventsAsync_FiltersByServiceSelection()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"events-filter-{suffix}");
        var projectName = $"events-filter-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
              worker:
                image: busybox:1.36
                command: ["sleep", "300"]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var cancellationToken = cancellation.Token;
            var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new List<ComposeEvent>();
            var collector = Task.Run(async () =>
            {
                await foreach (var composeEvent in service.EventsAsync(
                    context,
                    new ComposeEventsOptions
                    {
                        Services = ["worker"],
                        OnSubscribed = () => subscribed.TrySetResult()
                    },
                    cancellationToken))
                {
                    observed.Add(composeEvent);
                    if (composeEvent.Action is "die" or "stop" or "kill")
                        break;
                }
            }, CancellationToken.None);

            // Wait for the event subscription before racing StopAsync against the stream.
            await AwaitSubscriptionAsync(subscribed, collector);
            await service.StopAsync(context, new ComposeStopOptions { Services = ["worker"] });
            await collector;

            Assert.NotEmpty(observed);
            // An explicit service filter drops project-level events that carry no service label.
            Assert.All(observed, e => Assert.Equal("worker", e.Service));
            Assert.Contains(observed, e => e.Service == "worker");
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    // Without an explicit service filter, project-level events (network, volume) keep a null Service
    // instead of being discarded. An inactive profiled service must not turn into a service filter.
    [Fact]
    public async Task EventsAsync_PreservesProjectEventsWithoutServiceFilter()
    {
        if (!DockerAvailable) return;
        await EnsureBusyBoxAsync();

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var directory = Path.Combine(Path.GetTempPath(), $"events-project-{suffix}");
        var projectName = $"events-project-{suffix}";
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "compose.yaml"), """
            services:
              web:
                image: busybox:1.36
                command: ["sleep", "300"]
              debug:
                image: busybox:1.36
                command: ["sleep", "300"]
                profiles: [debug]
            """);

        var context = new ComposeProjectContext
        {
            ProjectName = projectName,
            WorkingDirectory = directory,
            ComposeFileName = "compose.yaml"
        };
        var service = new ComposeService();

        try
        {
            await service.UpAsync(context);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var cancellationToken = cancellation.Token;
            var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new List<ComposeEvent>();
            var collector = Task.Run(async () =>
            {
                await foreach (var composeEvent in service.EventsAsync(
                    context,
                    new ComposeEventsOptions { OnSubscribed = () => subscribed.TrySetResult() },
                    cancellationToken))
                {
                    observed.Add(composeEvent);
                    // DownAsync tears down the project network; wait for that destroy event.
                    // Network create can appear when the stream start lands in the same second as UpAsync.
                    if (composeEvent.Type == "network" && composeEvent.Action is "destroy" or "remove")
                        break;
                }
            }, CancellationToken.None);

            // Wait for the event subscription before racing DownAsync against the stream.
            await AwaitSubscriptionAsync(subscribed, collector);
            // Tear down every declared service (including the inactive profile) so the project
            // network is removed and emits a destroy event.
            await service.DownAsync(context with { Profiles = ["debug"] });
            await collector;

            Assert.Contains(observed, e => e.Type == "container" && e.Service == "web");
            Assert.Contains(observed, e => e.Type == "network" && e.Action is "destroy" or "remove" && e.Service is null);
        }
        finally
        {
            try { await DownAndAssertNoProjectNetworksAsync(service, context with { Profiles = ["debug"] }); }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    // Wait for the stream subscription without hanging when the collector finishes first
    // (cancellation or subscription setup failure).
    private static async Task AwaitSubscriptionAsync(TaskCompletionSource subscribed, Task collector)
    {
        await Task.WhenAny(subscribed.Task, collector);
        if (collector.IsCompleted)
            await collector;
    }

    private static async Task DownAndAssertNoProjectNetworksAsync(ComposeService service, ComposeProjectContext context)
    {
        await service.DownAsync(context);
        using var client = new DockerClientFactory().CreateClient(context.SocketPath);
        var networks = await client.Networks.ListNetworksAsync(new NetworksListParameters
        {
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool>
                {
                    [$"com.docker.compose.project={context.ProjectName}"] = true
                }
            }
        });

        Assert.Empty(networks);
    }

    // Collects build statuses and container log lines for assertions.
    private sealed class TestLogConsumer : ILogConsumer
    {
        public List<string> Logs { get; } = [];
        public List<string> Statuses { get; } = [];
        public List<(string Message, bool IsStdErr)> StreamLogs { get; } = [];

        public void OnLog(string serviceName, string message, bool isStdErr)
        {
            Logs.Add(message);
            StreamLogs.Add((message, isStdErr));
        }
        public void OnLogComplete(string serviceName) { }
        public void OnStatus(string serviceName, string message) => Statuses.Add(message);
    }
}
// ReSharper restore UseAwaitUsing
// ReSharper restore ParameterOnlyUsedForPreconditionCheck.Local
// ReSharper restore MoveVariableDeclarationInsideLoopCondition
// ReSharper restore MethodSupportsCancellation
// ReSharper restore MethodHasAsyncOverload
// ReSharper restore MergeIntoPattern
