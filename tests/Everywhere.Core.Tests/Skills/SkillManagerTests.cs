using System.Collections.Concurrent;
using Everywhere.Configuration;
using Everywhere.Skills;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Everywhere.Core.Tests.Skills;

public class SkillManagerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task RefreshAsync_SerializesConcurrentRequests()
    {
        var provider = new ControlledRootProvider();
        var firstDiscovery = provider.BlockNextRefresh();
        var followUpDiscovery = provider.BlockNextRefresh();
        using var source = CreateSource(provider);
        var manager = CreateManager(source);
        var refreshNotifications = 0;
        manager.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SkillManager.IsRefreshing)) refreshNotifications++;
        };

        var firstRefresh = manager.RefreshAsync();
        await firstDiscovery.Started.Task.WaitAsync(Timeout);

        var secondRefresh = manager.RefreshAsync();
        Assert.That(secondRefresh, Is.Not.SameAs(firstRefresh));

        await Task.Delay(50);
        Assert.That(followUpDiscovery.Started.Task.IsCompleted, Is.False);

        firstDiscovery.Continue.Set();
        await followUpDiscovery.Started.Task.WaitAsync(Timeout);
        Assert.That(manager.IsRefreshing, Is.True);

        followUpDiscovery.Continue.Set();
        await Task.WhenAll(firstRefresh, secondRefresh).WaitAsync(Timeout);

        Assert.Multiple(() =>
        {
            Assert.That(provider.InvocationCount, Is.EqualTo(2));
            Assert.That(refreshNotifications, Is.EqualTo(2));
            Assert.That(manager.IsRefreshing, Is.False);
        });
    }

    [Test]
    public async Task RefreshAsync_CancellingQueuedRequestDoesNotCancelActiveRefresh()
    {
        var provider = new ControlledRootProvider();
        var firstDiscovery = provider.BlockNextRefresh();
        using var source = CreateSource(provider);
        var manager = CreateManager(source);

        var sharedRefresh = manager.RefreshAsync();
        await firstDiscovery.Started.Task.WaitAsync(Timeout);

        using var cancellation = new CancellationTokenSource();
        var cancelledWait = manager.RefreshAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await cancelledWait);

        firstDiscovery.Continue.Set();
        await sharedRefresh.WaitAsync(Timeout);

        Assert.Multiple(() =>
        {
            Assert.That(provider.InvocationCount, Is.EqualTo(1));
            Assert.That(manager.IsRefreshing, Is.False);
        });
    }

    [Test]
    public async Task RefreshAsync_CanRetryAfterDiscoveryFailure()
    {
        var provider = new ControlledRootProvider();
        provider.FailNextRefresh();
        using var source = CreateSource(provider);
        var manager = CreateManager(source);

        var failedRefresh = manager.RefreshAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await failedRefresh);
        Assert.That(manager.IsRefreshing, Is.False);

        await manager.RefreshAsync().WaitAsync(Timeout);

        Assert.Multiple(() =>
        {
            Assert.That(provider.InvocationCount, Is.EqualTo(2));
            Assert.That(manager.IsRefreshing, Is.False);
        });
    }

    private static SkillSource CreateSource(ControlledRootProvider provider) =>
        new(Substitute.For<ILogger<SkillSource>>(), provider.GetRoots);

    private static SkillManager CreateManager(SkillSource source) =>
        new(
            new PersistentState(new InMemoryKeyValueStorage()),
            source,
            Substitute.For<ILogger<SkillManager>>());

    private sealed class ControlledRootProvider
    {
        private readonly ConcurrentQueue<RefreshControl> _refreshControls = new();
        private int _invocationCount;
        private int _failNextRefresh;
        private int _initialized;

        public int InvocationCount => Volatile.Read(ref _invocationCount);

        public RefreshControl BlockNextRefresh()
        {
            var control = new RefreshControl();
            _refreshControls.Enqueue(control);
            return control;
        }

        public void FailNextRefresh() => Interlocked.Exchange(ref _failNextRefresh, 1);

        public IEnumerable<SkillRoot> GetRoots()
        {
            // SkillSource constructor invokes GetRoots once synchronously to attach FileSystemWatchers.
            if (Interlocked.Exchange(ref _initialized, 1) == 0) return [];

            Interlocked.Increment(ref _invocationCount);
            if (Interlocked.Exchange(ref _failNextRefresh, 0) != 0)
            {
                throw new InvalidOperationException("Simulated skill discovery failure.");
            }

            if (!_refreshControls.TryDequeue(out var control)) return [];

            control.Started.TrySetResult(true);
            if (!control.Continue.Wait(Timeout))
            {
                throw new AssertionException("Timed out waiting for test skill discovery release signal.");
            }

            return [];
        }
    }

    private sealed class RefreshControl
    {
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Continue { get; } = new(false);
    }
}
