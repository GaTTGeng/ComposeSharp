using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ComposeSharp.Api;

namespace ComposeSharp.Engine.Internal;

/// <summary>Observes selected build directories once per context or continuously.</summary>
internal static class BuildContextWatcher
{
    internal sealed record Registration(string ServiceName, string Directory);

    internal static async IAsyncEnumerable<WatchEvent> ObserveAsync(
        IReadOnlyList<Registration> registrations,
        bool continuous,
        Action? onReady = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        cancellationToken.ThrowIfCancellationRequested();

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var contexts = new Dictionary<string, List<string>>(comparer);
        foreach (var registration in registrations)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(registration.ServiceName);
            ArgumentException.ThrowIfNullOrWhiteSpace(registration.Directory);
            string directory;
            try
            {
                directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(registration.Directory));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException(
                    $"Invalid build context for service '{registration.ServiceName}': '{registration.Directory}'.",
                    nameof(registrations), exception);
            }

            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"Build context for service '{registration.ServiceName}' does not exist: '{directory}'.");

            if (!contexts.TryGetValue(directory, out var services))
                contexts.Add(directory, services = []);
            if (!services.Contains(registration.ServiceName, StringComparer.Ordinal))
                services.Add(registration.ServiceName);
        }

        foreach (var services in contexts.Values)
            services.Sort(StringComparer.Ordinal);

        if (contexts.Count == 0)
            yield break;

        // A single change can notify every service sharing a directory. In first-change mode
        // there can never be more notifications than registrations, even for a slow reader.
        var remaining = contexts.Count;
        var channel = Channel.CreateBounded<WatchEvent>(new BoundedChannelOptions(continuous ? 1024 : registrations.Count)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        var watchers = new List<FileSystemWatcher>(contexts.Count);
        try
        {
            foreach (var (directory, services) in contexts)
            {
                var reportGate = new object();
                var reported = false;
                var watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                };

                void Report(string path)
                {
                    lock (reportGate)
                    {
                        if (cancellationToken.IsCancellationRequested || reported) return;
                        reported = !continuous;
                        foreach (var service in services)
                        {
                            if (!channel.Writer.TryWrite(new WatchEvent
                                { ServiceName = service, Action = "rebuild", Path = continuous ? path : directory }))
                            {
                                channel.Writer.TryComplete(new IOException(
                                    $"Build context watcher event buffer overflowed for '{directory}'."));
                                return;
                            }
                        }

                        // Only the last context to finish its whole fan-out closes the stream.
                        if (!continuous && Interlocked.Decrement(ref remaining) == 0)
                            channel.Writer.TryComplete();
                    }
                }

                watcher.Changed += (_, args) => Report(args.FullPath);
                watcher.Created += (_, args) => Report(args.FullPath);
                watcher.Deleted += (_, args) => Report(args.FullPath);
                watcher.Renamed += (_, args) => Report(args.FullPath);
                watcher.Error += (_, args) =>
                {
                    lock (reportGate)
                    {
                        if (!reported) channel.Writer.TryComplete(args.GetException());
                    }
                };
                watchers.Add(watcher);
            }

            // Attach every handler before enabling any watcher so all contexts are active together.
            foreach (var watcher in watchers)
                watcher.EnableRaisingEvents = true;
            onReady?.Invoke();

            await foreach (var change in channel.Reader.ReadAllAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return change;
            }
        }
        finally
        {
            foreach (var watcher in watchers)
                watcher.Dispose();
        }
    }
}
