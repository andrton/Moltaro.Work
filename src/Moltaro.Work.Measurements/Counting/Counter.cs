namespace Moltaro.Work.Measurements.Counting;

// A count that the worker's lanes, its loop and the drivers' hooks add to at once, on any thread, and that the
// measurement reads once the worker has stopped.
internal sealed class Counter
{
    private long _value;

    public long Value => Interlocked.Read(ref _value);

    public void Add()
    {
        Interlocked.Increment(ref _value);
    }
}
