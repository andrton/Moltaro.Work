using System.Data.Common;

namespace Moltaro.Work.TestSupport.Doubles;

// The provider of the tests that need no database: the tests of the worker in the core and of the hosting package. It
// records the transactions of its enqueues and each fenced write, and hands out the claims a test gave it, each once;
// every fenced write succeeds, every heartbeat renews, and nothing falls due later. A give-up makes its item dead and
// adds the item's pending report, due at the now of Clock, as a real give-up does; AddReport adds one as a give-up of
// another process would. A claim says a report is due when one is due by the now of Clock, as a look's UntilReport of
// zero does. A take returns the due reports, the earliest first, and moves each one's due time to the now of Clock plus
// its lease; a completion deletes the report while it has the report's fence. A begin returns a FakeDbTransaction over
// a FakeDbConnection of its own, and Steps lists, in order, each begin, each fenced write, and each commit and dispose
// of a begun transaction and of its connection, beside the steps that a test adds. A test changes that with the
// properties below, each standing for what a real database does: ClaimException, CompleteException, HeartbeatException
// and BeginException make that operation fail, as on an unreachable database; EnqueueException makes an enqueue fail,
// as one that the database ended; GiveUpException has a give-up commit and then fail, as one whose result was lost, and
// CommitException has each begun transaction do so at its commit; TransactionWriteException makes a fenced write in a
// begun transaction fail and write nothing, as one whose session left the transaction, and DisposeException has each
// begun transaction's dispose fail, as FakeDbTransaction says; CompleteReportException has a completion of a report
// fail and write nothing; OutcomesException has the outcome command of a batch fail and write nothing, as one that the
// database ended; RefusesWrites refuses every fenced write, as for a holder whose lease was reclaimed, and Refuse does so
// for the claims of one item, its heartbeats included, as when another worker claimed that item again; Lock has every
// heartbeat neither renew nor refuse the claims of one item, as when another transaction locks its row;
// HangNextHeartbeat has the next heartbeat wait until its token is cancelled, as one that waits for a connection or a
// lock.
//
// The outcome command of a batch records each of its outcomes as the single write of its kind, in Writes and Steps,
// with the refusals of the single writes and the report of a give-up, and counts itself in OutcomeCommands.
//
// UntilDue is what each claim says of the next due time, none by default; DuringClaim runs inside each claim before
// its answer, as time passes while the claim's round trip is in flight.
public sealed class HandOutWorkStore : IWorkStore
{
    // Guards _claims, _enqueues, _writes, _begun, _steps, _locked, _refused, _reports and _hangsNext, which the lanes of
    // a worker and the test reach at once.
    private readonly Lock _lock = new();

    private readonly Queue<WorkClaim> _claims = new();

    private readonly List<DbTransaction> _enqueues = [];

    private readonly List<FencedWrite> _writes = [];

    private readonly List<FakeDbTransaction> _begun = [];

    private readonly List<string> _steps = [];

    // The items whose rows another transaction locks, which every heartbeat skips.
    private readonly HashSet<long> _locked = [];

    // The items that another worker claimed again, whose claims every heartbeat and fenced write refuses.
    private readonly HashSet<long> _refused = [];

    // The pending reports of dead items, by item id, each with its due time by Clock.
    private readonly Dictionary<long, (WorkDeadReport Report, DateTimeOffset DueAt)> _reports = [];

    // Whether the next heartbeat hangs, which that heartbeat's call consumes.
    private bool _hangsNext;

    // Changed only by Interlocked, from the loop of a worker.
    private int _takes;

    // Changed only by Interlocked, from the lanes of a worker.
    private int _outcomeCommands;

    // The clock of the due times of the reports, which a test of the worker shares with the worker's client.
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public Exception? ClaimException { get; set; }

    public Exception? CompleteException { get; set; }

    public Exception? GiveUpException { get; set; }

    public Exception? CompleteReportException { get; set; }

    public Exception? HeartbeatException { get; set; }

    public Exception? BeginException { get; set; }

    public Exception? EnqueueException { get; set; }

    public Exception? CommitException { get; set; }

    public Exception? TransactionWriteException { get; set; }

    public Exception? DisposeException { get; set; }

    public Exception? OutcomesException { get; set; }

    public bool RefusesWrites { get; set; }

    // The time that each claim says until the queue's next waiting item falls due, from the claim's now by Clock; none
    // by default, as nothing falls due later.
    public TimeSpan? UntilDue { get; set; }

    // Runs inside each claim after it read its now by Clock and before its answer, as time passes while a claim is in
    // flight: a test advances its clock in it.
    public Action? DuringClaim { get; set; }

    // The transactions of the enqueues so far, in order.
    public IReadOnlyList<DbTransaction> Enqueues
    {
        get
        {
            lock (_lock)
            {
                return [.. _enqueues];
            }
        }
    }

    // The fenced writes asked for so far, in order, also those that failed or were refused.
    public IReadOnlyList<FencedWrite> Writes
    {
        get
        {
            lock (_lock)
            {
                return [.. _writes];
            }
        }
    }

    // The transactions begun so far, in order.
    public IReadOnlyList<FakeDbTransaction> Begun
    {
        get
        {
            lock (_lock)
            {
                return [.. _begun];
            }
        }
    }

    // The steps so far, in order: "begin" for each begin, also one that failed; "commit" and "dispose" of a begun
    // transaction and "dispose connection" of its connection; and each fenced write by its name, as FencedWrite names
    // it, followed by " in the transaction" for a write in a begun transaction. A test adds steps of its own with
    // AddStep.
    public IReadOnlyList<string> Steps
    {
        get
        {
            lock (_lock)
            {
                return [.. _steps];
            }
        }
    }

    // The takes of reports asked for so far, also those that returned nothing.
    public int Takes => Volatile.Read(ref _takes);

    // The outcome commands of batches asked for so far, also those that failed.
    public int OutcomeCommands => Volatile.Read(ref _outcomeCommands);

    // The ids of the items whose reports are pending, in order.
    public IReadOnlyList<long> PendingReports
    {
        get
        {
            lock (_lock)
            {
                return [.. _reports.Keys.Order()];
            }
        }
    }

    // The next heartbeat waits until its token is cancelled; the call of that heartbeat consumes it, so that a test that
    // asks for it before the heartbeat starts cannot take it back too early.
    public void HangNextHeartbeat()
    {
        lock (_lock)
        {
            _hangsNext = true;
        }
    }

    // From now on every heartbeat neither renews nor refuses the claims of the item with id itemId.
    public void Lock(long itemId)
    {
        lock (_lock)
        {
            _locked.Add(itemId);
        }
    }

    // From now on every heartbeat and every fenced write refuses the claims of the item with id itemId.
    public void Refuse(long itemId)
    {
        lock (_lock)
        {
            _refused.Add(itemId);
        }
    }

    // Adds the pending report of a dead item of queue with id itemId, given up at its first attempt with reason and
    // fence 1, due at the now of Clock, as a give-up of another process that no worker reported yet.
    public void AddReport(WorkQueue queue, long itemId, string reason)
    {
        var item = new WorkItem(queue, itemId, key: null, scope: null, payload: null, attempt: 1);

        AddReport(new WorkDeadReport(item, reason, fence: 1));
    }

    // Adds a step of the test to Steps.
    public void AddStep(string step)
    {
        lock (_lock)
        {
            _steps.Add(step);
        }
    }

    // Gives the next claims an item of queue with id itemId, at its first attempt, or at attempt.
    public void HandOut(WorkQueue queue, long itemId, int attempt = 1)
    {
        var item = new WorkItem(queue, itemId, key: null, scope: null, payload: null, attempt);

        lock (_lock)
        {
            _claims.Enqueue(new WorkClaim(item, fence: 1));
        }
    }

    public Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task CheckDatabaseAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task<WorkEnqueueResult> EnqueueAsync(
        DbTransaction transaction,
        WorkQueue queue,
        string? key,
        string? scope,
        string? payload,
        TimeSpan? delay,
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _enqueues.Add(transaction);

            if (EnqueueException is not null)
            {
                return Task.FromException<WorkEnqueueResult>(EnqueueException);
            }

            return Task.FromResult(new WorkEnqueueResult(WorkEnqueueStatusEnum.Added, _enqueues.Count));
        }
    }

    // No test of a worker or of the hosting package enqueues a batch.
    public Task<IReadOnlyList<WorkEnqueueResult>> EnqueueManyAsync(
        DbTransaction transaction,
        IReadOnlyList<WorkEnqueueRequest> requests,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException("No test of a worker enqueues a batch.");
    }

    // More is claimable while claims are left to hand out, which a claim leaves only when it took its count. The next
    // due time is UntilDue, and a report is due once its due time is reached by the now of Clock.
    public Task<WorkClaimResult> ClaimAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (ClaimException is not null)
        {
            return Task.FromException<WorkClaimResult>(ClaimException);
        }

        var claims = new List<WorkClaim>();
        DateTimeOffset now = Clock.GetUtcNow();
        WorkClaimResult result;

        lock (_lock)
        {
            while (claims.Count < count && _claims.TryDequeue(out WorkClaim? claim))
            {
                claims.Add(claim);
            }

            result = new WorkClaimResult(
                claims,
                MoreClaimable: _claims.Count > 0,
                UntilDue,
                UntilReport: _reports.Values.Any(pending => pending.DueAt <= now) ? TimeSpan.Zero : null);
        }

        // Outside the lock: a test's clock fires the timers that fall due as it advances.
        DuringClaim?.Invoke();

        return Task.FromResult(result);
    }

    public Task<WorkHeartbeatResult> HeartbeatAsync(
        IReadOnlyList<WorkClaim> claims,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        if (HeartbeatException is not null)
        {
            return Task.FromException<WorkHeartbeatResult>(HeartbeatException);
        }

        bool hangs;

        lock (_lock)
        {
            hangs = _hangsNext;
            _hangsNext = false;
        }

        if (hangs)
        {
            // A task that nothing completes: it ends only when its token is cancelled.
            return new TaskCompletionSource<WorkHeartbeatResult>().Task.WaitAsync(cancellationToken);
        }

        WorkHeartbeatResult result;

        if (RefusesWrites)
        {
            result = new WorkHeartbeatResult(Renewed: [], Refused: claims);
        }
        else
        {
            lock (_lock)
            {
                result = new WorkHeartbeatResult(
                    Renewed: [.. claims.Where(claim => !_locked.Contains(claim.Item.Id) && !_refused.Contains(claim.Item.Id))],
                    Refused: [.. claims.Where(claim => _refused.Contains(claim.Item.Id))]);
            }
        }

        return Task.FromResult(result);
    }

    // A transaction over a connection of its own, which reports its commit and its dispose, and the connection's
    // dispose, to Steps.
    public Task<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        AddStep("begin");

        if (BeginException is not null)
        {
            return Task.FromException<DbTransaction>(BeginException);
        }

        var connection = new FakeDbConnection();
        connection.Disposed += (_, _) => AddStep("dispose connection");
        var transaction = new FakeDbTransaction(connection)
        {
            Steps = AddStep,
            CommitException = CommitException,
            DisposeException = DisposeException,
        };

        lock (_lock)
        {
            _begun.Add(transaction);
        }

        return Task.FromResult<DbTransaction>(transaction);
    }

    public Task<bool> CompleteAsync(DbTransaction? transaction, WorkClaim claim, CancellationToken cancellationToken)
    {
        if (!AddWrite(new FencedWrite("complete", claim.Item.Id, claim.Fence, Delay: null, Reason: null, transaction)))
        {
            return Task.FromException<bool>(TransactionWriteException!);
        }

        if (CompleteException is not null)
        {
            return Task.FromException<bool>(CompleteException);
        }

        return Task.FromResult(!IsRefused(claim));
    }

    public Task<bool> RetryAsync(
        DbTransaction? transaction,
        WorkClaim claim,
        TimeSpan delay,
        string reason,
        CancellationToken cancellationToken)
    {
        if (!AddWrite(new FencedWrite("retry", claim.Item.Id, claim.Fence, delay, reason, transaction)))
        {
            return Task.FromException<bool>(TransactionWriteException!);
        }

        return Task.FromResult(!IsRefused(claim));
    }

    // The item becomes dead, so its report is pending; a give-up whose result is lost has committed that first.
    public Task<bool> GiveUpAsync(DbTransaction? transaction, WorkClaim claim, string reason, CancellationToken cancellationToken)
    {
        if (!AddWrite(new FencedWrite("give-up", claim.Item.Id, claim.Fence, Delay: null, reason, transaction)))
        {
            return Task.FromException<bool>(TransactionWriteException!);
        }

        if (IsRefused(claim))
        {
            return Task.FromResult(false);
        }

        AddReport(new WorkDeadReport(claim.Item, reason, claim.Fence));

        if (GiveUpException is not null)
        {
            return Task.FromException<bool>(GiveUpException);
        }

        return Task.FromResult(true);
    }

    public Task<bool> ReleaseAsync(DbTransaction? transaction, WorkClaim claim, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (!AddWrite(new FencedWrite("release", claim.Item.Id, claim.Fence, delay, Reason: null, transaction)))
        {
            return Task.FromException<bool>(TransactionWriteException!);
        }

        return Task.FromResult(!IsRefused(claim));
    }

    // Each outcome as its single write in a transaction of the store's own, refused as that write is, with the report of
    // a give-up; a command that OutcomesException fails writes nothing.
    public Task<WorkOutcomeResult> WriteOutcomesAsync(IReadOnlyList<WorkOutcome> outcomes, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _outcomeCommands);

        if (OutcomesException is not null)
        {
            return Task.FromException<WorkOutcomeResult>(OutcomesException);
        }

        var written = new bool[outcomes.Count];

        for (int index = 0; index < outcomes.Count; index++)
        {
            WorkOutcome outcome = outcomes[index];
            WorkClaim claim = outcome.Claim;
            (string name, TimeSpan? delay) = outcome.Kind switch
            {
                WorkOutcomeKindEnum.Complete => ("complete", (TimeSpan?)null),
                WorkOutcomeKindEnum.Retry => ("retry", outcome.Delay),
                WorkOutcomeKindEnum.GiveUp => ("give-up", null),
                _ => ("release", outcome.Delay),
            };

            AddWrite(new FencedWrite(name, claim.Item.Id, claim.Fence, delay, outcome.Reason, Transaction: null));
            written[index] = !IsRefused(claim);

            if (written[index] && outcome.Kind == WorkOutcomeKindEnum.GiveUp)
            {
                AddReport(new WorkDeadReport(claim.Item, outcome.Reason!, claim.Fence));
            }
        }

        if (outcomes.Count == 1)
        {
            if (outcomes[0].Kind == WorkOutcomeKindEnum.Complete && CompleteException is not null)
            {
                return Task.FromException<WorkOutcomeResult>(CompleteException);
            }

            if (outcomes[0].Kind == WorkOutcomeKindEnum.GiveUp && GiveUpException is not null)
            {
                return Task.FromException<WorkOutcomeResult>(GiveUpException);
            }
        }

        return Task.FromResult(new WorkOutcomeResult(written, null, false));
    }

    public Task<WorkRequeueStatusEnum> RequeueAsync(WorkQueue queue, long itemId, CancellationToken cancellationToken)
    {
        return Task.FromResult(WorkRequeueStatusEnum.NotDead);
    }

    // Claimable at once while claims are left to hand out, each a waiting item due now; otherwise nothing is claimable.
    // The next report is the one due first, zero once it is due. No dead item is counted: no test of this store reads
    // the gauge.
    public Task<WorkNextDue> GetNextDueAsync(WorkQueue queue, CancellationToken cancellationToken)
    {
        DateTimeOffset now = Clock.GetUtcNow();

        lock (_lock)
        {
            TimeSpan? untilClaimable = _claims.Count > 0 ? TimeSpan.Zero : null;
            TimeSpan? untilReport = null;

            if (_reports.Count > 0)
            {
                DateTimeOffset reportAt = _reports.Values.Min(pending => pending.DueAt);
                untilReport = reportAt > now ? reportAt - now : TimeSpan.Zero;
            }

            return Task.FromResult(new WorkNextDue(
                untilClaimable,
                UntilExpired: null,
                untilReport,
                Depth: _claims.Count,
                OldestDueAge: untilClaimable,
                DeadItems: 0));
        }
    }

    public Task<int> DeleteExpiredAsync(WorkQueue queue, int count, CancellationToken cancellationToken)
    {
        return Task.FromResult(0);
    }

    // The due reports, the earliest first, each leased until the now of Clock plus lease.
    public Task<IReadOnlyList<WorkDeadReport>> TakeReportsAsync(
        WorkQueue queue,
        int count,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _takes);
        DateTimeOffset now = Clock.GetUtcNow();

        lock (_lock)
        {
            List<WorkDeadReport> taken = [.. _reports.Values
                .Where(pending => pending.DueAt <= now)
                .OrderBy(pending => pending.DueAt)
                .ThenBy(pending => pending.Report.Item.Id)
                .Take(count)
                .Select(pending => pending.Report)];

            foreach (WorkDeadReport report in taken)
            {
                _reports[report.Item.Id] = (report, now + lease);
            }

            return Task.FromResult<IReadOnlyList<WorkDeadReport>>(taken);
        }
    }

    // Deletes the report while it has the report's fence; a completion that fails writes nothing.
    public Task<bool> CompleteReportAsync(WorkDeadReport report, CancellationToken cancellationToken)
    {
        if (CompleteReportException is not null)
        {
            return Task.FromException<bool>(CompleteReportException);
        }

        lock (_lock)
        {
            if (_reports.TryGetValue(report.Item.Id, out (WorkDeadReport Report, DateTimeOffset DueAt) pending)
                && pending.Report.Fence == report.Fence)
            {
                _reports.Remove(report.Item.Id);

                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    // Whether a fenced write of the claim is refused: every one under RefusesWrites, and those of an item that Refuse
    // named.
    private bool IsRefused(WorkClaim claim)
    {
        lock (_lock)
        {
            return RefusesWrites || _refused.Contains(claim.Item.Id);
        }
    }

    // The report is pending, due now; it replaces the report of an earlier death of the item.
    private void AddReport(WorkDeadReport report)
    {
        DateTimeOffset now = Clock.GetUtcNow();

        lock (_lock)
        {
            _reports[report.Item.Id] = (report, now);
        }
    }

    // Records the write and its step; false when it is a write in a begun transaction that TransactionWriteException
    // fails, which writes nothing.
    private bool AddWrite(FencedWrite write)
    {
        lock (_lock)
        {
            _writes.Add(write);
            _steps.Add(write.Transaction is null ? write.Name : write.Name + " in the transaction");

            return write.Transaction is null || TransactionWriteException is null;
        }
    }
}
