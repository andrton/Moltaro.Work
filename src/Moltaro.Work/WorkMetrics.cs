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
/// <term><c>moltaro.work.idle_claims</c>, a <c>Counter&lt;long&gt;</c> in <c>{item}</c></term>
/// <description>
/// The items of a claim at once after a look at the worker's <see cref="WorkWorkerOptions.IdleBound"/> that found an
/// item claimable now: items that no signal brought to the worker. A rising count says that wakes are missing or
/// late, or that the signal host is out of reach. It also counts an item whose holder died, and an item that a
/// transaction kept locked when the end of that transaction woke no worker, as a rollback does not.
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
/// 0 when no waiting item is due. Taken at each look of the worker.
/// </description>
/// </item>
/// </list>
/// <para>
/// A look is the worker's question to the database of when the queue next has an item to claim or to delete, as
/// <see cref="IWorkStore.GetNextDueAsync"/> answers it, which also returns the values of the gauges. The gauges
/// therefore report the queue as one worker saw it at its last look; while several workers of a queue run, each
/// reports its own. When a worker looks, the remarks of <see cref="WorkWorker.RunAsync"/> say.
/// </para>
/// <para>
/// Not implemented yet: the instruments, so a worker takes no measurement.
/// </para>
/// </remarks>
public static class WorkMetrics
{
    /// <summary>
    /// The name of the meter, <c>Moltaro.Work</c>.
    /// </summary>
    public const string MeterName = "Moltaro.Work";
}
