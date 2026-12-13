using System.Net;
using ComposeSharp.Api;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

internal enum TeardownResource { Container, Network, Volume }
internal enum RemovalStatus { Unconfirmed, Removed, AlreadyAbsent, Retained, Skipped, Failed, Canceled }
internal enum RemovalReason { None, MissingIdentifier, OutsideProject, UnselectedService, PartialProject, ExternalVolume, KeepVolumes }

internal sealed record RemovalOutcome(TeardownResource Resource, string? Identifier, RemovalStatus Status, RemovalReason Reason)
{
    internal Exception? Failure { get; init; }

    // Resource names and exception messages can contain interpolated values.
    public override string ToString() => $"{Resource}: {Status} ({Reason})";
}

internal sealed class TeardownReport
{
    internal required IReadOnlyList<RemovalOutcome> Resources { get; init; }
    internal required IReadOnlyList<Exception> Failures { get; init; }
    internal Exception? FirstFailure => Failures.FirstOrDefault();
}

/// <summary>
/// Single-writer accounting for observed project resources and removal results.
/// No daemon calls or cleanup decisions. Unconfirmed is not evidence of removal
/// or retention when an operation fails, is canceled, or loses its connection.
/// </summary>
internal sealed class TeardownJournal
{
    private readonly string _projectName;
    private readonly HashSet<string>? _selectedServices;
    private readonly bool _fullProject;
    private readonly bool _removeVolumes;
    private readonly HashSet<string> _externalVolumes;
    private readonly List<RemovalOutcome> _resources = [];
    private readonly Dictionary<(TeardownResource, string), int> _positions = [];
    private readonly List<Exception> _failures = [];

    // The selection is already resolved, including profiles. A null service set
    // means label-only lookup when the Compose file is unavailable.
    internal TeardownJournal(string projectName, ComposeProject? project, IEnumerable<string>? selectedServices,
        bool includesAllDefinedServices, bool removeVolumes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        _projectName = projectName;
        _selectedServices = selectedServices?.ToHashSet(StringComparer.Ordinal);
        _fullProject = includesAllDefinedServices;
        _removeVolumes = removeVolumes;
        _externalVolumes = ExternalVolumes.ReservedNames(project);
    }

    internal void Observe(ContainerListResponse container) => ObserveContainer(container.ID, container.Labels);

    internal void ObserveContainer(string? id, IDictionary<string, string>? labels)
    {
        var service = LabelHelper.GetServiceName(labels);
        var selected = _selectedServices is null || (service is not null && _selectedServices.Contains(service));
        Observe(TeardownResource.Container, id, labels,
            selected ? RemovalReason.None : RemovalReason.UnselectedService);
    }

    internal void Observe(NetworkResponse network) =>
        Observe(TeardownResource.Network, network.ID, network.Labels,
            _fullProject ? RemovalReason.None : RemovalReason.PartialProject);

    internal void Observe(VolumeResponse volume) => ObserveVolume(volume.Name, volume.Labels);

    internal void ObserveVolume(string? name, IDictionary<string, string>? labels)
    {
        var reason = name is not null && _externalVolumes.Contains(name) ? RemovalReason.ExternalVolume
            : !_fullProject ? RemovalReason.PartialProject
            : !_removeVolumes ? RemovalReason.KeepVolumes : RemovalReason.None;
        Observe(TeardownResource.Volume, name, labels, reason);
    }

    private void Observe(TeardownResource resource, string? id, IDictionary<string, string>? labels, RemovalReason reason)
    {
        if (string.IsNullOrWhiteSpace(id))
            reason = RemovalReason.MissingIdentifier;
        else if (!_positions.TryAdd((resource, id), _resources.Count))
            throw new InvalidOperationException("Duplicate resource identity in a teardown inventory.");
        // External reservations do not confer ownership, even with stale labels.
        else if (reason != RemovalReason.ExternalVolume &&
                 (labels?.TryGetValue(ComposeConstants.ProjectLabel, out var owner) != true || owner != _projectName))
            reason = RemovalReason.OutsideProject;

        var status = reason switch
        {
            RemovalReason.None => RemovalStatus.Unconfirmed,
            RemovalReason.MissingIdentifier or RemovalReason.OutsideProject => RemovalStatus.Skipped,
            _ => RemovalStatus.Retained
        };
        _resources.Add(new RemovalOutcome(resource, id, status, reason));
    }

    // A resource can receive one terminal observation. A result for an unknown,
    // protected or already completed identity cannot overwrite the inventory.
    internal bool TryRecordRemoval(TeardownResource resource, string id, Exception? error)
    {
        if (!_positions.TryGetValue((resource, id), out var index) ||
            _resources[index].Status != RemovalStatus.Unconfirmed)
            return false;

        var status = error switch
        {
            null => RemovalStatus.Removed,
            DockerApiException { StatusCode: HttpStatusCode.NotFound } => RemovalStatus.AlreadyAbsent,
            OperationCanceledException => RemovalStatus.Canceled,
            _ => RemovalStatus.Failed
        };
        var failure = status is RemovalStatus.Failed or RemovalStatus.Canceled ? error : null;
        if (failure is not null)
            RecordFailure(failure);
        _resources[index] = _resources[index] with { Status = status, Failure = failure };
        return true;
    }

    // Operation-level errors (e.g. listing resources) need no invented resource ID.
    internal void RecordFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        _failures.Add(error);
    }

    internal TeardownReport Snapshot() => new()
    {
        Resources = Array.AsReadOnly(_resources.ToArray()),
        Failures = Array.AsReadOnly(_failures.ToArray())
    };
}
