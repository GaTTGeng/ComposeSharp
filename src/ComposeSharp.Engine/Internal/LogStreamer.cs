// Rider inspection rationale: The current visibility is retained for existing helper and test interactions.
// ReSharper disable MemberCanBePrivate.Global
using System.Runtime.CompilerServices;
using System.Text;
using ComposeSharp.Api;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

/// <summary>
/// Reads and streams container logs for a project's services, either as plain text or
/// line-by-line through an <see cref="ILogConsumer"/>.
/// </summary>
internal sealed class LogStreamer
{
    public async Task LogsAsync(DockerClient client, string projectName, ComposeLogsOptions options, ILogConsumer? consumer, CancellationToken ct)
    {
        var containers = await GetLogContainersAsync(client, projectName, options.Services, ct);
        ct.ThrowIfCancellationRequested();

        if (consumer is null && !options.Follow)
        {
            // Keep snapshot console output grouped by container, stdout then stderr.
            foreach (var container in containers)
            {
                using var stream = await OpenLogsAsync(container.ID, ct);
                var (stdout, stderr) = await stream.ReadOutputToEndAsync(ct);
                ct.ThrowIfCancellationRequested();
                Console.Write(stdout + stderr);
            }
            return;
        }

        // Follow every selected container concurrently; a failed reader must not
        // leave the call waiting forever for another container's live stream.
        using var readers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await Task.WhenAll(containers.Select(StreamContainerAsync));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }

        Task<MultiplexedStream> OpenLogsAsync(string id, CancellationToken token) =>
            client.Containers.GetContainerLogsAsync(id, false, new ContainerLogsParameters
            {
                ShowStdout = true, ShowStderr = true, Follow = options.Follow, Tail = options.Tail
            }, token);

        async Task StreamContainerAsync(ContainerListResponse container)
        {
            var token = readers.Token;
            try
            {
                using var stream = await OpenLogsAsync(container.ID, token);
                var service = container.Labels != null && container.Labels.TryGetValue(ComposeConstants.ServiceLabel, out var name)
                    ? name : container.ID[..Math.Min(container.ID.Length, 12)];
                await foreach (var (line, isStdErr) in ReadLinesAsync(stream, token))
                {
                    token.ThrowIfCancellationRequested();
                    if (consumer is null) Console.WriteLine(line);
                    else consumer.OnLog(service, line, isStdErr);
                }
                token.ThrowIfCancellationRequested();
                consumer?.OnLogComplete(service);
            }
            catch
            {
                readers.Cancel();
                throw;
            }
        }
    }

    internal static async IAsyncEnumerable<(string Line, bool IsStdErr)> ReadLinesAsync(
        MultiplexedStream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[8192];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var pending = new[] { new StringBuilder(), new StringBuilder() };
        var decoders = new[] { Encoding.UTF8.GetDecoder(), Encoding.UTF8.GetDecoder() };
        while (true)
        {
            var result = await stream.ReadOutputAsync(buffer, 0, buffer.Length, ct);
            if (result.EOF) break;
            if (result.Count <= 0) continue;

            var index = result.Target == MultiplexedStream.TargetStream.StandardError ? 1 : 0;
            var count = decoders[index].GetChars(buffer, 0, result.Count, chars, 0, false);
            pending[index].Append(chars, 0, count);
            while (TryTakeLine(pending[index], out var line))
                yield return (line, index == 1);
        }

        for (var i = 0; i < pending.Length; i++)
        {
            var count = decoders[i].GetChars(Array.Empty<byte>(), 0, 0, chars, 0, true);
            pending[i].Append(chars, 0, count);
            if (pending[i].Length > 0) yield return (pending[i].ToString(), i == 1);
        }
    }

    private static async Task<IReadOnlyList<ContainerListResponse>> GetLogContainersAsync(
        DockerClient client, string projectName, IReadOnlyList<string>? services, CancellationToken ct)
    {
        if (services is not null)
        {
            // Named services are listed per service label; otherwise the whole project is included.
            var all = new List<ContainerListResponse>();
            foreach (var svc in services)
            {
                var containers = await client.Containers.ListContainersAsync(new ContainersListParameters
                {
                    All = true,
                    Filters = LabelHelper.ServiceLabelFilter(projectName, svc)
                }, ct);
                all.AddRange(containers);
            }
            return all;
        }

        return (await client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = LabelHelper.ProjectLabelFilter(projectName)
        }, ct)).ToList();
    }

    private static bool TryTakeLine(StringBuilder buffer, out string line)
    {
        // Find the next newline, stripping a preceding CR so CRLF and LF both yield clean lines.
        for (var i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\n') continue;
            var length = i > 0 && buffer[i - 1] == '\r' ? i - 1 : i;
            line = buffer.ToString(0, length);
            buffer.Remove(0, i + 1);
            return true;
        }
        line = string.Empty;
        return false;
    }
}
// ReSharper restore MemberCanBePrivate.Global
