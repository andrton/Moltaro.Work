namespace Moltaro.Work;

/// <summary>
/// The fenced writes and the queue's next work as seen by the outcome command.
/// A concurrent writer may change the queue immediately afterwards.
/// </summary>
/// <param name="Written">One flag per input, in order. A false flag means the fence refused that write.</param>
/// <param name="UntilDue">
/// Time on the database clock until the earliest waiting item outside a held scope, rounded up.
/// Zero means due now. Null means none. Includes items this command released or made waiting again.
/// </param>
/// <param name="ReportDue">Whether a pending report is due, including a report this command created.</param>
public readonly record struct WorkOutcomeResult(IReadOnlyList<bool> Written, TimeSpan? UntilDue, bool ReportDue);
