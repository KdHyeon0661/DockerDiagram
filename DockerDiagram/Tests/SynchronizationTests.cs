using Docker.DotNet.Models;
using System.Windows;
using System.Windows.Controls;
using DockerDiagram.ApplicationServices;
using DockerDiagram.Contracts;
using DockerDiagram.Infrastructure;
using DockerDiagram.Models;
using DockerDiagram.ViewModels;

namespace DockerDiagram.Tests;

public sealed class SynchronizationTests
{
    [Fact]
    public async Task ExcludedSheetIsNeverProbedForPlanningAsync()
    {
        using var context = new TestSheet();
        context.Sheet.SyncParticipation = SheetSyncParticipation.Excluded;
        var plan = await new DiagramSynchronizationPlanner().BuildPlanAsync(context.Sheet);
        Assert.False(plan.CanApply);
        Assert.Empty(plan.Items);
    }

    [Fact]
    public async Task PlannerReportsUnreachableEngineWithoutAttemptingMutationAsync()
    {
        var calls = new List<string>();
        using var context = new TestSheet(engine: (method, _) =>
        {
            calls.Add(method.Name);
            return method.Name == nameof(ISystemService.PingAsync)
                ? Task.FromResult(false)
                : throw new InvalidOperationException($"Unexpected engine call {method.Name}");
        });
        var plan = await new DiagramSynchronizationPlanner().BuildPlanAsync(context.Sheet);
        Assert.False(plan.IsConnectionAvailable);
        Assert.False(plan.CanApply);
        Assert.Equal(nameof(ISystemService.PingAsync), Assert.Single(calls));
    }

    [Fact]
    public async Task SuccessfulInventoryDoesNotQueryUnrequestedSectionsAsync()
    {
        var network = new DockerNetworkGroup { Id = "network-12", Name = "checked" };
        var engine = TestDouble.Create<IDockerService>((method, _) => method.Name == nameof(INetworkService.GetNetworksAsync)
            ? Task.FromResult(new List<DockerNetworkGroup> { network })
            : throw new InvalidOperationException($"Unexpected inventory query {method.Name}"));
        var snapshot = await DockerRuntimeInventory.ReadAsync(engine, false, DockerInventorySections.Networks, default);
        Assert.Same(network, Assert.Single(snapshot.Networks!));
        Assert.Null(snapshot.Containers);
        Assert.Equal(DockerInventorySections.None, snapshot.GetFailedSections(DockerInventorySections.Networks));
    }

    [Fact]
    public async Task FailedInventorySectionKeepsLastObservedResourcesAsync()
    {
        var engine = TestDouble.Create<IDockerService>((method, _) => method.Name switch
        {
            nameof(INetworkService.GetNetworksAsync) => Task.FromException<List<DockerNetworkGroup>>(new IOException("planned failure")),
            nameof(IVolumeService.GetVolumesAsync) => Task.FromResult(new List<DockerVolume>()),
            _ => throw new InvalidOperationException(method.Name)
        });
        var forecast = new DockerRuntimeInventory
        {
            Networks = [new() { Id = "network-before" }],
            Volumes = [new() { Name = "stale-volume" }]
        };
        var requested = DockerInventorySections.Networks | DockerInventorySections.Volumes;
        var latest = await DockerRuntimeInventory.ReadAsync(engine, false, requested, default);
        var combined = latest.RetainFailedSections(forecast);
        Assert.Equal(DockerInventorySections.Networks, latest.GetFailedSections(requested));
        Assert.Equal("network-before", Assert.Single(combined.Networks!).Id);
        Assert.Empty(combined.Volumes!);
    }

    [Fact]
    public void IdentityMatchingPrefersAnExistingIdAndRejectsAmbiguousFallback()
    {
        var actual = new DockerContainer { Id = "bound-id", Name = "new name" };
        var fakeMatch = new DockerContainer { Id = "new-id", Name = "old name" };
        var result = SwarmRuntimeIdentityMatcher.Match([actual, fakeMatch], "bound-id", "old name", r => r.Id, r => r.Name);
        Assert.Same(actual, result.Resource);
        Assert.False(result.ReboundByName);
        DockerContainer[] choices = [new() { Id = "fresh-1", Name = "api" }, new() { Id = "fresh-2", Name = "api" }];
        var match = SwarmRuntimeIdentityMatcher.Match(choices, "lost-id", "api", x => x.Id, x => x.Name);
        Assert.Null(match.Resource);
        Assert.False(match.ReboundByName);
    }

    [Fact]
    public void ExplicitClaimRejectsReplacementWithAnotherRuntimeId()
    {
        var binding = new DiagramResourceBinding
        {
            RuntimeResourceId = "managed",
            OwnershipLabel = DiagramSynchronizationOwnership.CreateExplicitClaim("managed")
        };
        Assert.True(DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, "managed"));
        Assert.False(DiagramSynchronizationOwnership.IsExplicitlyClaimed(binding, "replacement"));
    }

    [Fact]
    public void ManagedLabelRequiresBothSheetAndBindingIdentity()
    {
        var labels = new Dictionary<string, string>
        {
            ["com.dockerdiagram.sheet"] = "sheet-1",
            ["com.dockerdiagram.binding"] = "binding-1"
        };
        Assert.True(DiagramSynchronizationOwnership.HasManagedIdentity(labels, "sheet-1", "binding-1"));
        Assert.False(DiagramSynchronizationOwnership.HasManagedIdentity(labels, "sheet-2", "binding-1"));
        Assert.False(DiagramSynchronizationOwnership.HasManagedIdentity(labels, "sheet-1", "binding-2"));
    }

    [Fact]
    public async Task SameNamedVolumeWithNewIdentityCannotBeMutatedAsync()
    {
        const string old = "2026-01-01T10:00:00Z";
        const string replacement = "2026-01-01T12:00:00Z";
        var previousVersion = DiagramSynchronizationOwnership.CreateVolumeVersion(old, null);
        string observed = old;
        var engine = TestDouble.Create<IVolumeService>((method, args) => method.Name == nameof(IVolumeService.InspectVolumeAsync)
            ? Task.FromResult(new VolumeResponse { Name = (string)args[0]!, CreatedAt = observed })
            : throw new InvalidOperationException(method.Name));
        await DiagramSynchronizationOwnership.RequireVolumeVersionAsync(engine, "same-name", previousVersion);
        observed = replacement;
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DiagramSynchronizationOwnership.RequireVolumeVersionAsync(engine, "same-name", previousVersion));
        Assert.Contains("교체", conflict.Message);
    }

    [Fact]
    public async Task NewVolumeRequiresAnOwnershipMarkerFromTheSameOperationAsync()
    {
        var engine = TestDouble.Create<IVolumeService>((method, args) => method.Name == nameof(IVolumeService.InspectVolumeAsync)
            ? Task.FromResult(new VolumeResponse
            {
                Name = (string)args[0]!, Labels = new Dictionary<string, string>
                    { [ResidualCleanupOwnership.OperationLabelKey] = "some-other-operation" }
            })
            : throw new InvalidOperationException(method.Name));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DiagramSynchronizationOwnership.ReadCreatedVolumeVersionAsync(engine, "app-data", "approved-operation"));
    }

    [Fact]
    public async Task ApplyRejectsWrongSheetOrStaleApprovalBeforeCallingEngineAsync()
    {
        var calls = new List<string>();
        using var context = new TestSheet(engine: (method, _) =>
        {
            calls.Add(method.Name);
            throw new InvalidOperationException(method.Name);
        });
        var executor = Executor();
        context.Sheet.DesiredRevision = 2;
        var wrongSheet = await executor.ApplyAsync(context.Sheet, new DiagramSyncPlan
            { SheetId = "wrong-sheet", DesiredRevision = 2, IsConnectionAvailable = true });
        Assert.Equal(DiagramSyncExecutionStatus.Rejected, Assert.Single(wrongSheet.Items).Status);
        Assert.Contains("다른 시트", wrongSheet.SummaryMessage);
        var stale = await executor.ApplyAsync(context.Sheet, new DiagramSyncPlan
            { SheetId = context.Sheet.SheetId, DesiredRevision = 1, IsConnectionAvailable = true });
        Assert.Equal(DiagramSyncExecutionStatus.Rejected, Assert.Single(stale.Items).Status);
        Assert.Contains("변경", stale.SummaryMessage);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task ApplyRevalidatesConnectionAfterApprovalAsync()
    {
        using var context = new TestSheet(engine: (method, _) => method.Name == nameof(ISystemService.PingAsync)
            ? Task.FromResult(false)
            : throw new InvalidOperationException(method.Name));
        var result = await Executor().ApplyAsync(context.Sheet, new DiagramSyncPlan
            { SheetId = context.Sheet.SheetId, IsConnectionAvailable = true });
        Assert.False(result.IsSuccessful);
        Assert.Contains("연결", result.SummaryMessage);
    }

    [Fact]
    public Task SheetDeletionMenusPreserveResourcesOutsideTheApprovedScopeAsync() => TestAccess.OnStaAsync(async () =>
    {
        const string managed = "owned-state";
        const string external = "shared-state";
        const string draft = "future-state";
        const string originalVersion = "2026-01-01T10:00:00Z";
        const string replacementVersion = "2026-01-01T12:00:00Z";
        string managedOwner = string.Empty;
        string managedVersion = originalVersion;
        bool replaceAfterConfirmation = false;
        bool replaceAfterPreflight = false;
        bool changeOwnerOnReplacement = false;
        bool ownedByAnotherSheet = false;
        bool ownedExists = true;
        var calls = new List<string>();
        var changes = new List<(string Method, string Resource)>();
        var errors = new List<string>();
        var dialogs = TestDouble.Create<IDialogService>((method, args) =>
        {
            if (method.Name == nameof(IDialogService.ShowConfirm))
            {
                if (replaceAfterConfirmation)
                {
                    managedVersion = replacementVersion;
                    ownedByAnotherSheet = changeOwnerOnReplacement;
                }
                return true;
            }
            if (method.Name == nameof(IDialogService.ShowError))
            {
                errors.Add(Assert.IsType<string>(args[0]));
            }
            return null;
        });
        var engine = TestDouble.Create<IDockerService>((method, args) =>
        {
            calls.Add(method.Name);
            switch (method.Name)
            {
                case nameof(ISystemService.PingAsync):
                    return Task.FromResult(true);
                case nameof(IVolumeService.GetVolumesAsync):
                    var volumes = new List<DockerVolume> { new() { Id = external, Name = external } };
                    if (ownedExists)
                    {
                        var labels = Ownership();
                        volumes.Add(new DockerVolume { Id = managed, Name = managed, Labels = labels,
                            RuntimeVersion = DiagramSynchronizationOwnership.CreateVolumeVersion(managedVersion, labels) });
                    }
                    return Task.FromResult(volumes);
                case nameof(IVolumeService.InspectVolumeAsync):
                    string inspected = (string)args[0]!;
                    return Task.FromResult(new VolumeResponse { Name = inspected, Driver = "local",
                        CreatedAt = managedVersion, Labels = inspected == managed ? Ownership() : [] });
                case nameof(IVolumeService.GetVolumeUsageDetailsAsync):
                    if (replaceAfterPreflight)
                        managedVersion = replacementVersion;
                    return Task.FromResult(new List<VolumeUsageInfo>());
                case nameof(IVolumeService.RemoveVolumeAsync):
                    string removed = (string)args[0]!;
                    changes.Add((method.Name, removed));
                    if (removed == managed)
                        ownedExists = false;
                    return Task.CompletedTask;
                case nameof(IVolumeService.CreateVolumeAsync):
                    changes.Add((method.Name, Assert.IsType<VolumeCreateOptions>(args[0]).Name));
                    return Task.CompletedTask;
                default:
                    throw new InvalidOperationException(method.Name);
            }
        });

        using var project = new TestProject(engine, dialogs);
        var manager = project.Editor.SheetManager;
        manager.AddSheet();
        var localOnly = project.ActiveSheet;
        localOnly.ResourceBindings.Add(Binding(managed, DiagramResourceOwnership.Managed, applied: true));
        var window = new MainWindow(project.Editor, dialogs);
        try
        {
            calls.Clear();
            TestAccess.Call<object?>(typeof(MainWindow), "DeleteSheet_Click", window,
                new MenuItem { DataContext = localOnly }, new RoutedEventArgs());
            Assert.DoesNotContain(localOnly, manager.Sheets);
            Assert.Empty(calls);

            manager.AddSheet();
            var withResources = project.ActiveSheet;
            managedOwner = withResources.SheetId;
            var ownedBinding = Binding(managed, DiagramResourceOwnership.Managed, applied: true);
            withResources.ResourceBindings.Add(ownedBinding);
            withResources.ResourceBindings.Add(Binding(external, DiagramResourceOwnership.ExternalReference, applied: true));
            withResources.ResourceBindings.Add(Binding(draft, DiagramResourceOwnership.Managed, applied: false));

            replaceAfterConfirmation = true;
            changeOwnerOnReplacement = true;
            await AssertDeletionStoppedAsync("적용 직전");
            Assert.Equal(DiagramResourceSyncState.Synchronized, ownedBinding.SyncState);

            changeOwnerOnReplacement = false;
            await AssertDeletionStoppedAsync("계획 확인 후");
            Assert.Equal(DiagramResourceSyncState.Synchronized, ownedBinding.SyncState);

            replaceAfterConfirmation = false;
            replaceAfterPreflight = true;
            await AssertDeletionStoppedAsync("교체");

            replaceAfterPreflight = false;
            calls.Clear();
            Assert.True(await window.DeleteSheetAndResourcesAsync(withResources), string.Join("\n", errors));
            Assert.DoesNotContain(withResources, manager.Sheets);
            Assert.Equal((nameof(IVolumeService.RemoveVolumeAsync), managed), Assert.Single(changes));
            Assert.False(ownedExists);

            async Task AssertDeletionStoppedAsync(string reason)
            {
                ownedByAnotherSheet = false;
                managedVersion = originalVersion;
                errors.Clear();
                Assert.False(await window.DeleteSheetAndResourcesAsync(withResources));
                Assert.Contains(reason, Assert.Single(errors));
                Assert.Contains(withResources, manager.Sheets);
                Assert.True(ownedExists);
                Assert.Empty(changes);
            }
        }
        finally
        {
            project.Editor.IsModified = false;
            window.Close();
        }

        Dictionary<string, string> Ownership() => new()
        {
            ["com.dockerdiagram.sheet"] = ownedByAnotherSheet ? "another-sheet" : managedOwner,
            ["com.dockerdiagram.binding"] = managed
        };

        static DiagramResourceBinding Binding(string name, DiagramResourceOwnership ownership, bool applied) => new()
        {
            BindingId = name, LocalResourceId = name, ResourceKind = RuntimeResourceKind.DockerVolume,
            Ownership = ownership, HasEverApplied = applied, RuntimeResourceName = name,
            RuntimeResourceId = applied ? name : string.Empty,
            SyncState = applied ? DiagramResourceSyncState.Synchronized : DiagramResourceSyncState.CreatePending
        };
    });

    [Fact]
    public async Task CanceledPlanPropagatesCancellationInsteadOfGoingOfflineAsync()
    {
        using var context = new TestSheet(engine: (method, args) => method.Name == nameof(ISystemService.PingAsync)
            ? Task.FromCanceled<bool>((CancellationToken)args[0]!)
            : throw new InvalidOperationException(method.Name));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DiagramSynchronizationPlanner().BuildPlanAsync(context.Sheet, new CancellationToken(true)));
    }

    [Fact]
    public async Task RetryCannotTargetAnUnrelatedDockerEngineAsync()
    {
        using var cleanup = new ResidualResourceCleanupService();
        var origin = new ConnectionProfile { Type = EndpointType.DockerContext, DockerEndpoint = "tcp://node-a.example:2375" };
        var operation = new ResidualCleanupOperation
        {
            ConnectionType = origin.Type, ConnectionProfileId = origin.ProfileId,
            ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(origin),
            Targets = [new() { ResourceName = "volume-a", ResourceKind = ResidualCleanupResourceKind.Volume }]
        };
        cleanup.Register(operation);
        var alternate = origin.CopyForRuntime("other", RuntimeKind.DockerEngine);
        alternate.DockerEndpoint = "tcp://node-b.example:2375";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cleanup.RetryAsync(operation.OperationId, null, alternate, TestDouble.Create<IDockerService>()));
    }

    [Fact]
    public async Task InterruptedCleanupRetriesOnlyUnresolvedTargetsAfterReopeningAsync()
    {
        const string expectedCreationTime = "2026-01-01T10:00:00Z";
        string creationTime = "2026-01-01T12:00:00Z";
        var labels = new Dictionary<string, string> { ["com.dockerdiagram.binding"] = "owned-state" };
        using var disk = new ScenarioDirectory();
        var store = new JsonResidualResourceCleanupStore(disk.PathFor("cleanup.json"));
        var profile = new ConnectionProfile { Name = "fixture", Type = EndpointType.DockerContext,
            DockerEndpoint = "tcp://fixture.example:2375" };
        var operation = new ResidualCleanupOperation
        {
            ConnectionType = profile.Type, ConnectionProfileId = profile.ProfileId,
            ConnectionIdentity = ResidualCleanupConnectionIdentity.Create(profile),
            Targets =
            [
                new() { ResourceKind = ResidualCleanupResourceKind.Container, ResourceId = "leftover", State = ResidualCleanupState.Cleaning },
                new() { ResourceKind = ResidualCleanupResourceKind.Container, ResourceId = "gone", State = ResidualCleanupState.Removed },
                new() { ResourceKind = ResidualCleanupResourceKind.Volume, ResourceId = "owned-state",
                    OwnershipLabelKey = "com.dockerdiagram.binding", OwnershipLabelValue = "owned-state",
                    RequiresOwnershipVerification = true,
                    VolumeRuntimeVersion = DiagramSynchronizationOwnership.CreateVolumeVersion(expectedCreationTime, labels) }
            ]
        };
        store.Save([operation]);
        using var cleanup = new ResidualResourceCleanupService(store);
        var targets = Assert.Single(cleanup.GetOperations()).Targets;
        Assert.DoesNotContain(targets, candidate => candidate.ResourceId == "gone");
        var target = Assert.Single(targets, candidate => candidate.ResourceId == "leftover");
        Assert.Equal(ResidualCleanupState.Pending, target.State);
        Assert.True(target.CanRetry);
        var removed = new List<string>();
        var engine = TestDouble.Create<IDockerService>((method, args) => method.Name switch
        {
            nameof(ISystemService.PingAsync) => Task.FromResult(true),
            nameof(IContainerService.InspectContainerAsync) =>
                Task.FromResult(new ContainerInspectResponse { ID = (string)args[0]! }),
            nameof(IContainerService.RemoveContainerAsync) => Remove((string)args[0]!),
            nameof(IVolumeService.GetVolumesAsync) => Task.FromResult(new List<DockerVolume>
                { new() { Name = "owned-state", Id = "owned-state", Labels = labels } }),
            nameof(IVolumeService.GetContainersUsingVolumeAsync) => Task.FromResult(new List<string>()),
            nameof(IVolumeService.InspectVolumeAsync) => Task.FromResult(new VolumeResponse
                { Name = (string)args[0]!, CreatedAt = creationTime, Labels = labels }),
            nameof(IVolumeService.RemoveVolumeAsync) => Remove((string)args[0]!),
            _ => throw new InvalidOperationException(method.Name)
        });
        var attempt = await cleanup.RetryAsync(operation.OperationId, null, profile, engine);
        Assert.False(attempt.AllResolved);
        Assert.Equal("leftover", Assert.Single(removed));
        var blocked = Assert.Single(Assert.Single(store.Load()).Targets);
        Assert.Equal(ResidualCleanupState.Blocked, blocked.State);
        Assert.Contains("교체", blocked.LastError);

        creationTime = expectedCreationTime;
        Assert.True((await cleanup.RetryAsync(operation.OperationId, null, profile, engine)).AllResolved);
        Assert.Equal(new[] { "leftover", "owned-state" }, removed);
        Assert.Empty(store.Load());

        Task Remove(string id)
        {
            removed.Add(id);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void CorruptCleanupHistoryRemainsAvailableForDiagnosis()
    {
        using var disk = new ScenarioDirectory();
        const string damaged = "{not JSON";
        string path = disk.Write("cleanup.json", damaged);
        var store = new JsonResidualResourceCleanupStore(path);
        Assert.Empty(store.Load());
        Assert.NotNull(store.ErrorMessage);
        Assert.Equal(damaged, File.ReadAllText(path));
    }

    [Fact]
    public async Task RequestsQueuedDuringARefreshCoalesceIntoOneSubsequentRefreshAsync()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int passes = 0;
        using var pump = new CoalescingAsyncRequestPump(async () =>
        {
            if (Interlocked.Increment(ref passes) == 1)
            {
                started.SetResult();
                await unblock.Task;
            }
        });
        Task first = pump.RequestAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Task[] pending = [pump.RequestAsync(), pump.RequestAsync(), pump.RequestAsync()];
        Assert.All(pending, t => Assert.False(t.IsCompleted));
        unblock.SetResult();
        await Task.WhenAll(pending.Append(first)).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, passes);
    }


    private static DiagramSynchronizationExecutor Executor() => new(new DiagramSynchronizationPlanner());
}
