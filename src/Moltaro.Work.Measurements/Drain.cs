namespace Moltaro.Work.Measurements;

// What a drain took: its time, the items it drained, and whether it stopped at its limit before the last of them.
internal readonly record struct Drain(TimeSpan Elapsed, int Drained, bool Stopped);
