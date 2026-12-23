using Atoll.Api.Services.Sync.Direct;

namespace Atoll.Api.Tests.Sync.Direct;

public class DirectSeedStatusStoreTests
{
    [Test]
    public async Task GetSnapshot_DisabledStore_KeepsEnabledFalseAndZeroCounters()
    {
        var store = new DirectSeedStatusStore(enabled: false);
        var snapshot = store.GetSnapshot();

        using (Assert.Multiple())
        {
            await Assert.That(snapshot.Enabled).IsFalse();
            await Assert.That(snapshot.CyclesStarted).IsEqualTo(0);
            await Assert.That(snapshot.CyclesCompleted).IsEqualTo(0);
            await Assert.That(snapshot.Candidates).IsEqualTo(0);
            await Assert.That(snapshot.Seeded).IsEqualTo(0);
            await Assert.That(snapshot.AlreadyPresent).IsEqualTo(0);
            await Assert.That(snapshot.Failed).IsEqualTo(0);
            await Assert.That(snapshot.LastStartedUtc).IsNull();
            await Assert.That(snapshot.LastFinishedUtc).IsNull();
        }
    }

    [Test]
    public async Task BeginCycle_RecordAndEndCycle_UpdatesCountersAndTimestamps()
    {
        var store = new DirectSeedStatusStore(enabled: true);

        store.BeginCycle(7);
        var started = store.GetSnapshot();

        store.RecordSeeded();
        store.RecordSeeded();
        store.RecordAlreadyPresent();
        store.RecordFailed();
        store.EndCycle();
        var finished = store.GetSnapshot();

        using (Assert.Multiple())
        {
            await Assert.That(started.Enabled).IsTrue();
            await Assert.That(started.CyclesStarted).IsEqualTo(1);
            await Assert.That(started.LastStartedUtc).IsNotNull();

            await Assert.That(finished.CyclesStarted).IsEqualTo(1);
            await Assert.That(finished.CyclesCompleted).IsEqualTo(1);
            await Assert.That(finished.Candidates).IsEqualTo(7);
            await Assert.That(finished.Seeded).IsEqualTo(2);
            await Assert.That(finished.AlreadyPresent).IsEqualTo(1);
            await Assert.That(finished.Failed).IsEqualTo(1);
            await Assert.That(finished.LastFinishedUtc).IsNotNull();
            await Assert.That(finished.LastFinishedUtc.Value >= started.LastStartedUtc.Value).IsTrue();
        }
    }

    [Test]
    public async Task RecordSeeded_ConcurrentUpdates_AreNotLost()
    {
        var store = new DirectSeedStatusStore(enabled: true);
        store.BeginCycle(1000);

        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++)
                store.RecordSeeded();
        }, TestContext.Current!.Execution.CancellationToken));

        await Task.WhenAll(tasks);
        store.EndCycle();

        var snapshot = store.GetSnapshot();

        using (Assert.Multiple())
        {
            await Assert.That(snapshot.Candidates).IsEqualTo(1000);
            await Assert.That(snapshot.Seeded).IsEqualTo(4000);
            await Assert.That(snapshot.CyclesCompleted).IsEqualTo(1);
        }
    }
}
