namespace Moltaro.Work.Samples.Start;

// Declaring queues and a handler, as a feature of an application does. An application declares each queue once, as a
// static field that the code that enqueues and the worker share: the samples declare all of theirs in the class Queues,
// among them one queue of each shape, printed here. A queue is a declaration: nothing here touches a database.
internal static class DeclaringQueues
{
    public static void Run()
    {
        Print(Queues.InvoiceTotals);
        Print(Queues.MailOut);
        Print(Queues.Imports);

        IWorkHandler handler = new InvoiceTotalsHandler();

        Console.WriteLine($"The handler of {Queues.InvoiceTotals.Name} is {handler.GetType().Name}.");

        // A declaration with a wrong name is refused at once, when the application starts.
        try
        {
            _ = new WorkQueue("mail.out", WorkShapeEnum.Log);
        }
        catch (ArgumentException exception)
        {
            Console.WriteLine($"A wrong name is refused: {exception.Message}");
        }
    }

    private static void Print(WorkQueue queue)
    {
        Console.WriteLine(
            $"{queue.Name}: {queue.Shape}, at most {queue.AttemptLimit} attempts, retry after {queue.RetryDelay} "
            + $"up to {queue.MaxRetryDelay}, finished runs kept for {queue.FinishedRetention}, dead items for "
            + $"{queue.DeadRetention}, scoped: {queue.Scoped}.");
    }
}
