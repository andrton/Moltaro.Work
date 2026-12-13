namespace Moltaro.Work.TestSupport.Conformance;

// The statements that one store sent: a provider's test project adds one for each command or batch that its driver
// traces for the store's data source, and for no other. A statement is a command or a batch that the store executes;
// BEGIN and COMMIT, which each driver sends its own way, count as none, so that the figures of the providers compare.
// Added to by the store's connections and read by the case while the store runs, so both may happen on any thread. A
// case waits for a count with WaitForAsync; it never polls.
public sealed class StatementCount
{
    // Guards _value and _waits.
    private readonly Lock _lock = new();

    private readonly List<(int Value, TaskCompletionSource Reached)> _waits = [];

    private int _value;

    // Driver transaction control sent separately from the counted commands. A SQL batch
    // containing its own BEGIN and COMMIT is one request. Pool resets are outside this count.
    private int _transactionRequests;

    public int Requests => Value + Volatile.Read(ref _transactionRequests);

    public void AddTransactionRequests(int count)
    {
        Interlocked.Add(ref _transactionRequests, count);
    }

    public int Value
    {
        get
        {
            lock (_lock)
            {
                return _value;
            }
        }
    }

    public void Add()
    {
        lock (_lock)
        {
            _value++;

            for (int index = _waits.Count - 1; index >= 0; index--)
            {
                if (_waits[index].Value <= _value)
                {
                    _waits[index].Reached.SetResult();
                    _waits.RemoveAt(index);
                }
            }
        }
    }

    // Completes once Value has reached value; at once if it already has.
    public Task WaitForAsync(int value, CancellationToken cancellationToken)
    {
        // Continuations run asynchronously, so that a case never goes on inside the driver's call that counted.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_lock)
        {
            if (_value >= value)
            {
                return Task.CompletedTask;
            }

            _waits.Add((value, reached));
        }

        return reached.Task.WaitAsync(cancellationToken);
    }
}
