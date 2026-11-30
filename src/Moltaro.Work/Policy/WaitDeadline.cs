namespace Moltaro.Work.Policy;

// The deadline of a worker's wait: the instant, by the client's clock, at which the wait ends unless a signal or the
// end of an attempt comes first, and what the worker does then.
internal readonly record struct WaitDeadline(DateTimeOffset At, WaitDeadlineEnum Kind);
