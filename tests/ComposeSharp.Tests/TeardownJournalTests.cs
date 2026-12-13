using System.Net;
using ComposeSharp.Api;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Tests;

public sealed class TeardownJournalTests
{
    [Fact]
    public void OriginalErrorSurvivesCleanupErrorsAndEarlierSnapshotsDoNotChange()
    {
        var journal = Journal();
        journal.Observe(Container("id", "app"));
        journal.Observe(Network("id"));
        journal.Observe(Volume("id"));
        journal.Observe(Volume("later"));
        var original = new IOException("operation disconnected");
        var cleanup = new DockerApiException(HttpStatusCode.Conflict, "private-value");
        var canceled = new OperationCanceledException(new CancellationToken(canceled: true));

        Assert.True(journal.TryRecordRemoval(TeardownResource.Container, "id", null));
        journal.RecordFailure(original);
        var before = journal.Snapshot();
        Assert.True(journal.TryRecordRemoval(TeardownResource.Network, "id", cleanup));
        Assert.True(journal.TryRecordRemoval(TeardownResource.Volume, "id", canceled));
        var report = journal.Snapshot();

        Assert.Same(original, Assert.Single(before.Failures));
        Assert.Equal(RemovalStatus.Unconfirmed, before.Resources[1].Status);
        Assert.Same(original, report.FirstFailure);
        Assert.Equal(new Exception[] { original, cleanup, canceled }, report.Failures);
        Assert.Equal([RemovalStatus.Removed, RemovalStatus.Failed, RemovalStatus.Canceled, RemovalStatus.Unconfirmed],
            report.Resources.Select(item => item.Status));
        Assert.Same(cleanup, report.Resources[1].Failure);
        Assert.Same(canceled, report.Resources[2].Failure);
        Assert.DoesNotContain("private-value", report.Resources[1].ToString());
        Assert.Equal("later", report.Resources[3].Identifier);
    }

    [Fact]
    public void CancellationKeepsCompletedAndRetainedResourcesWithoutGuessingRemainingResults()
    {
        var journal = Journal(removeVolumes: false);
        journal.Observe(Container("app-id", "app"));
        journal.Observe(Container("orphan", "old"));
        journal.Observe(Network("first"));
        journal.Observe(Network("second"));
        journal.Observe(Volume("data"));
        var canceled = new OperationCanceledException(new CancellationToken(canceled: true));
        Assert.True(journal.TryRecordRemoval(TeardownResource.Container, "app-id", null));
        Assert.True(journal.TryRecordRemoval(TeardownResource.Network, "first", canceled));
        journal.RecordFailure(new IOException("connection lost"));

        var report = journal.Snapshot();
        Assert.Same(canceled, report.FirstFailure);
        Assert.Equal([RemovalStatus.Removed, RemovalStatus.Retained, RemovalStatus.Canceled,
            RemovalStatus.Unconfirmed, RemovalStatus.Retained], report.Resources.Select(item => item.Status));
        Assert.Equal(RemovalReason.UnselectedService, report.Resources[1].Reason);
        Assert.Equal(RemovalReason.KeepVolumes, report.Resources[4].Reason);
    }

    [Theory]
    [InlineData("shop2")]
    [InlineData("Shop")]
    [InlineData(null)]
    public void MatchingNamesNeverSubstituteForExactOwnership(string? owner)
    {
        var journal = Journal();
        journal.Observe(Container("shop_app_1", "app", owner));
        journal.Observe(Network("shop_default", owner));
        journal.Observe(Volume("shop_cache", owner));
        foreach (var item in journal.Snapshot().Resources)
        {
            Assert.Equal(RemovalStatus.Skipped, item.Status);
            Assert.Equal(RemovalReason.OutsideProject, item.Reason);
            Assert.False(journal.TryRecordRemoval(item.Resource, item.Identifier!, null));
        }
    }

    [Fact]
    public void PartialSelectionRetainsInfrastructureEvenWhenVolumeRemovalWasRequested()
    {
        var journal = Journal(fullProject: false);
        journal.Observe(Container("first", "app"));
        journal.Observe(Container("second", "APP"));
        journal.Observe(Container("third", null));
        journal.Observe(Network("network-id"));
        journal.Observe(Volume("shop_data"));

        Assert.True(journal.TryRecordRemoval(TeardownResource.Container, "first", null));
        Assert.False(journal.TryRecordRemoval(TeardownResource.Volume, "shop_data", null));
        Assert.Equal([RemovalReason.None, RemovalReason.UnselectedService, RemovalReason.UnselectedService,
            RemovalReason.PartialProject, RemovalReason.PartialProject], journal.Snapshot().Resources.Select(item => item.Reason));
    }

    [Fact]
    public void ExternalNamesRemainReservedWithStaleMissingOrForeignLabels()
    {
        var journal = Journal();
        journal.Observe(Volume("COMMON.DATA"));
        journal.Observe(Volume("raw", null));
        journal.Observe(Volume("another-store", "other"));
        journal.Observe(Volume("shop_cache"));
        Assert.False(journal.TryRecordRemoval(TeardownResource.Volume, "COMMON.DATA", null));
        Assert.True(journal.TryRecordRemoval(TeardownResource.Volume, "shop_cache", null));

        var results = journal.Snapshot().Resources;
        Assert.All(results.Take(3), item =>
        {
            Assert.Equal(RemovalReason.ExternalVolume, item.Reason);
            Assert.Equal(RemovalStatus.Retained, item.Status);
        });
        Assert.Equal(RemovalStatus.Removed, results[3].Status);
    }

    [Fact]
    public void LabelOnlyModeAndRemovalNotFoundDoNotInventErrorsOrSuccessfulDeletes()
    {
        var journal = new TeardownJournal("shop", null, null, includesAllDefinedServices: true, removeVolumes: true);
        journal.Observe(Container("id", null));
        journal.Observe(Network("id"));
        journal.Observe(Volume("id"));
        foreach (var kind in Enum.GetValues<TeardownResource>())
            Assert.True(journal.TryRecordRemoval(kind, "id", new DockerApiException(HttpStatusCode.NotFound, "gone")));

        var report = journal.Snapshot();
        Assert.Empty(report.Failures);
        Assert.Null(report.FirstFailure);
        Assert.All(report.Resources, item =>
        {
            Assert.Equal(RemovalStatus.AlreadyAbsent, item.Status);
            Assert.Null(item.Failure);
        });
    }

    [Fact]
    public void MissingAmbiguousAndRepeatedIdentitiesCannotOverwriteTheFirstObservation()
    {
        var journal = Journal();
        journal.Observe(Volume(""));
        journal.Observe(Volume("user-name"));
        Assert.Throws<InvalidOperationException>(() => journal.Observe(Volume("user-name", "other")));
        Assert.False(journal.TryRecordRemoval(TeardownResource.Volume, "", null));
        Assert.False(journal.TryRecordRemoval(TeardownResource.Volume, "USER-NAME", null));
        var failure = new IOException("disconnected");
        Assert.True(journal.TryRecordRemoval(TeardownResource.Volume, "user-name", failure));
        Assert.False(journal.TryRecordRemoval(TeardownResource.Volume, "user-name", null));
        var report = journal.Snapshot();
        Assert.Equal(RemovalReason.MissingIdentifier, report.Resources[0].Reason);
        Assert.Equal(RemovalStatus.Failed, report.Resources[1].Status);
        Assert.Same(failure, report.FirstFailure);
    }

    private static TeardownJournal Journal(bool fullProject = true, bool removeVolumes = true)
    {
        var project = new ComposeFileLoader().Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mounts"), "external.yaml");
        return new TeardownJournal("shop", project, ["app"], fullProject, removeVolumes);
    }

    private static Dictionary<string, string> Labels(string? owner) =>
        owner is null ? [] : new() { [ComposeConstants.ProjectLabel] = owner };

    private static ContainerListResponse Container(string id, string? service, string? owner = "shop")
    {
        var labels = Labels(owner);
        if (service is not null) labels[ComposeConstants.ServiceLabel] = service;
        return new ContainerListResponse { ID = id, Labels = labels };
    }

    private static NetworkResponse Network(string id, string? owner = "shop") => new() { ID = id, Labels = Labels(owner) };
    private static VolumeResponse Volume(string name, string? owner = "shop") => new() { Name = name, Labels = Labels(owner) };
}
