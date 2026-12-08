using System.Diagnostics.Metrics;

namespace Moltaro.Work;

/// <summary>
/// The meter through which the workers report their measurements, with <c>System.Diagnostics.Metrics</c>.
/// </summary>
/// <remarks>
/// <para>
/// A collector listens to the meter by its name, <see cref="MeterName"/>: OpenTelemetry with
/// <c>AddMeter(WorkMetrics.MeterName)</c>, or a <c>System.Diagnostics.Metrics.MeterListener</c>. The library takes no
/// dependency on a collector.
/// </para>
/// <para>
/// Its instruments are created once, for the whole process. Every measurement is tagged <c>moltaro.work.queue</c> with
/// the name of the worker's queue, and is taken on the worker's loop; a worker sends no statement for it.
/// </para>
/// <list type="table">
/// <listheader>
/// <term>Instrument</term>
/// <description>What it measures</description>
/// </listheader>
/// <item>
/// <term><c>moltaro.work.claims</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>The items of each claim that took any.</description>
/// </item>
/// <item>
/// <term><c>moltaro.work.completions</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>Each attempt that the worker reports as <see cref="WorkAttemptOutcomeEnum.Completed"/>.</description>
/// </item>
/// <item>
/// <term><c>moltaro.work.retries</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>Each attempt that the worker reports as <see cref="WorkAttemptOutcomeEnum.Retried"/>.</description>
/// </item>
/// <item>
/// <term><c>moltaro.work.dead</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>Each attempt that the worker reports as <see cref="WorkAttemptOutcomeEnum.Dead"/>.</description>
/// </item>
/// <item>
/// <term><c>moltaro.work.deferrals</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>
/// Each attempt that the worker reports as <see cref="WorkAttemptOutcomeEnum.Deferred"/>: a defer that the store
/// wrote, not one that the fence refused. A deferral is not a retry: <c>moltaro.work.retries</c> does not count it.
/// </description>
/// </item>
/// <item>
/// <term><c>moltaro.work.idle_claims</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>
/// The items of a claim at once after a look at the worker's <see cref="WorkWorkerOptions.IdleBound"/> that found an
/// item claimable now: items that no signal brought to the worker. A rising count says that wakes are missing or
/// late, or that the signal host is out of reach. It also counts an item whose holder died, and an item that a
/// transaction kept locked when the end of that transaction woke no worker, as a rollback does not. A signal that
/// comes while the worker looks at its idle bound is not told apart: the claim after that look counts its items too.
/// </description>
/// </item>
/// <item>
/// <term><c>moltaro.work.depth</c>, a <c>Gauge&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>The number of the queue's waiting items, due or not, at each look of the worker.</description>
/// </item>
/// <item>
/// <term><c>moltaro.work.oldest_due_age</c>, a <c>Gauge&lt;double&gt;</c> in <c>s</c></term>
/// <description>
/// The time since the due time of the queue's earliest waiting item that is due, by the database's clock, in seconds;
/// 0 when no waiting item is due. Taken at each look of the worker. It includes a due item behind a held scope, so it
/// rises while a long item holds its scope, which is the scope's serialization, not a backlog.
/// </description>
/// </item>
/// <item>
/// <term><c>moltaro.work.dead_items</c>, a <c>Gauge&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>
/// The number of the queue's dead items, at each look of the worker: each one the queue keeps, however long ago it
/// died, until a requeue, or an enqueue that revives a coalescing one, makes it wait again, or retention deletes it
/// after the queue's <see cref="WorkQueue.DeadRetention"/>. It is exact up to 10,000; 10,001,
/// <see cref="WorkNextDue.MaxDeadItems"/>, means more than 10,000. <c>moltaro.work.dead</c> counts the items as they
/// die; this gauge shows those still kept, also one that died before the worker started.
/// </description>
/// </item>
/// </list>
/// <para>
/// A look is the worker's question to the database of when the queue next has an item to claim, a report to take or
/// an item to delete, as <see cref="IWorkStore.GetNextDueAsync"/> answers it, which also returns the values of the
/// gauges. Each process therefore reports what its workers' last look found: the workers of one queue in one process
/// write one series, and the processes of a deployment one each. When a worker looks, the remarks of
/// <see cref="WorkWorker.RunAsync"/> say.
/// </para>
/// </remarks>
public static class WorkMetrics
{
    /// <summary>
    /// The name of the meter, <c>Moltaro.Work</c>.
    /// </summary>
    public const string MeterName = "Moltaro.Work";

    // The meter of every worker of the process, which lives as long as the process; it is declared before the
    // instruments, whose initializers use it.
    private static readonly Meter Meter = new(MeterName);

    // The instruments of the remarks, each measured on a worker's loop with the tag of Tag.
    internal static readonly Counter<long> Claims = Meter.CreateCounter<long>(
        "moltaro.work.claims",
        "{item}",
        "The items of each claim that took any.");

    internal static readonly Counter<long> Completions = Meter.CreateCounter<long>(
        "moltaro.work.completions",
        "{item}",
        "The attempts reported as Completed.");

    internal static readonly Counter<long> Retries = Meter.CreateCounter<long>(
        "moltaro.work.retries",
        "{item}",
        "The attempts reported as Retried.");

    internal static readonly Counter<long> Dead = Meter.CreateCounter<long>(
        "moltaro.work.dead",
        "{item}",
        "The attempts reported as Dead.");

    internal static readonly Counter<long> Deferrals = Meter.CreateCounter<long>(
        "moltaro.work.deferrals",
        "{item}",
        "The attempts reported as Deferred.");

    internal static readonly Counter<long> IdleClaims = Meter.CreateCounter<long>(
        "moltaro.work.idle_claims",
        "{item}",
        "The items of a claim at once after a look at the idle bound that found an item claimable now.");

    internal static readonly Gauge<long> Depth = Meter.CreateGauge<long>(
        "moltaro.work.depth",
        "{item}",
        "The number of the queue's waiting items, due or not, at a worker's look.");

    internal static readonly Gauge<double> OldestDueAge = Meter.CreateGauge<double>(
        "moltaro.work.oldest_due_age",
        "s",
        "The time since the due time of the queue's earliest due waiting item, 0 when none is due, at a worker's look.");

    internal static readonly Gauge<long> DeadItems = Meter.CreateGauge<long>(
        "moltaro.work.dead_items",
        "{item}",
        "The number of the queue's dead items, at a worker's look.");

    // The tag of every measurement of a worker of the queue.
    internal static KeyValuePair<string, object?> Tag(WorkQueue queue)
    {
        return new KeyValuePair<string, object?>("moltaro.work.queue", queue.Name);
    }
}
