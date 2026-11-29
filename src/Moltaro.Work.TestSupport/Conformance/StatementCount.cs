namespace Moltaro.Work.TestSupport.Conformance;

// The statements that one store sent: a provider's test project adds one for each command or batch that its driver
// traces for the store's data source, and for no other. A statement is a command or a batch that the store executes;
// BEGIN and COMMIT, which each driver sends its own way, count as none, so that the figures of the providers compare.
// Added to by the store's connections and read by the case while the store runs, so both may happen on any thread.
public sealed class StatementCount
{
    private int _value;

    public int Value => Volatile.Read(ref _value);

    public void Add()
    {
        Interlocked.Increment(ref _value);
    }
}
