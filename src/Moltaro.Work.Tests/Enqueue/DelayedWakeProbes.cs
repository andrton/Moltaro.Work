using Moltaro.Signals;
using Moltaro.Work.Tests.Doubles;
using Moltaro.Work.TestSupport.Conformance;
using Moltaro.Work.TestSupport.Doubles;

namespace Moltaro.Work.Tests.Enqueue;

public sealed class DelayedWakeProbes
{
    private static readonly WorkQueue Mail = new("mail", WorkShapeEnum.Log);

    [Fact]
    public async Task The_first_due_time_wins_even_when_a_later_enqueue_has_a_shorter_delay()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(new RecordingWorkStore(), signals, clock);
        await using var transaction = new FakeDbTransaction(new FakeDbConnection());
        WorkTransaction work = client.Join(transaction);

        await work.EnqueueAsync(Mail, payload: "first", delay: TimeSpan.FromSeconds(10), cancellationToken: token);
        clock.Advance(TimeSpan.FromSeconds(7));
        await work.EnqueueAsync([new(Mail, Payload: "second", Delay: TimeSpan.FromSeconds(5))], token);
        await transaction.CommitAsync(token);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        await work.WakeAsync(request.Token);
        await request.CancelAsync();

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, sets.Value);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, sets.Value);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, sets.Value);
    }

    [Fact]
    public async Task Separate_commits_share_one_timer_per_queue_name_and_a_commit_after_it_fires_arms_another()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        var clock = new FakeClock();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        using var sets = new SignalSetCount(signals);
        var client = new WorkClient(new RecordingWorkStore(), signals, clock);
        TimeSpan delay = TimeSpan.FromSeconds(5);

        await CommitAsync(delay * 2, token);
        await CommitAsync(delay, token);
        await CommitAsync(delay, token);
        Assert.True(clock.IsTimerDueBy(clock.GetUtcNow() + delay));
        Assert.False(clock.WaitForTimersDueByAsync(2, clock.GetUtcNow() + delay * 2, token).IsCompleted);

        clock.Advance(delay);
        Assert.Equal(1, sets.Value);
        await CommitAsync(delay * 2, token);
        clock.Advance(delay);
        Assert.Equal(1, sets.Value);
        clock.Advance(delay);
        Assert.Equal(2, sets.Value);

        async Task CommitAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            var queue = new WorkQueue(Mail.Name, Mail.Shape);
            await using var transaction = new FakeDbTransaction(new FakeDbConnection());
            WorkTransaction work = client.Join(transaction);
            await work.EnqueueAsync(queue, payload: "message", delay: wait, cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await work.WakeAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task A_claim_in_flight_cannot_cancel_the_wake_of_a_commit_it_did_not_see()
    {
        using CancellationTokenSource deadline = ConformanceDatabase.StartDeadline(TestContext.Current.CancellationToken);
        CancellationToken token = deadline.Token;
        var clock = new FakeClock();
        DateTimeOffset start = clock.GetUtcNow();
        await using SignalHost signals = LoopbackSignalHost.Create(clock);
        var store = new HandOutWorkStore { Clock = clock };
        var client = new WorkClient(store, signals, clock);
        var handler = new DelegateHandler((_, _) => Task.FromResult(WorkHandlerResult.Completed));
        var options = new WorkWorkerOptions { IdleBound = TimeSpan.FromMinutes(1) };
        await using var worker = ConformanceWorker.Start(client, Mail, handler, options);
        await clock.WaitForTimersAsync(1, start + options.IdleBound, token);

        await using var transaction = new FakeDbTransaction(new FakeDbConnection());
        WorkTransaction work = client.Join(transaction);
        TimeSpan delay = TimeSpan.FromSeconds(5);
        WorkEnqueueResult item = await work.EnqueueAsync(Mail, payload: "message", delay: delay, cancellationToken: token);

        // The claim has read a later deadline. Commit after its snapshot and before its answer.
        Task? wake = null;
        store.UntilDue = delay * 2;
        store.DuringClaim = () =>
        {
            store.DuringClaim = null;
            transaction.Commit();
            wake = work.WakeAsync(token);
        };
        await client.WakeAsync(Mail, token);
        await clock.WaitForTimersAsync(1, start + delay * 2, token);
        Assert.NotNull(wake);
        await wake;

        Assert.True(clock.IsTimerDueBy(start + delay));
        store.HandOut(Mail, item.ItemId);
        clock.Advance(delay);
        Assert.Equal(WorkAttemptOutcomeEnum.Completed, (await worker.NextAttemptEndedAsync(token)).Outcome);
    }
}
