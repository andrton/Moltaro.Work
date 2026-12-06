using Microsoft.EntityFrameworkCore;

namespace Moltaro.Work.Samples.HandlerTransaction;

// The handler of customer totals, in a queue whose HandleInTransaction is on: the key names a customer, and the handler
// recomputes the customer's total of orders through EF Core, in the transaction of its attempt. The worker writes the
// item's outcome as the last statement of that transaction and commits it, so the total and the item's completion
// commit together. Recomputing does no harm when it runs twice. To show the rollback, the first attempt of an item
// throws after its write, as a failure after a write would.
internal sealed class CustomerTotalHandler : IWorkHandler
{
    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        string customer = item.Key!;
        WorkTransaction transaction = item.Transaction!;

        // EF Core joins the attempt's transaction before its first use: over its connection, which the DbContext does
        // not own, and then the transaction itself. It has no retrying execution strategy: the worker retries the
        // attempt. The handler never commits, rolls back or disposes the transaction; the worker does.
        DbContextOptions<TotalsContext> options = new DbContextOptionsBuilder<TotalsContext>()
            .UseNpgsql(transaction.Connection)
            .Options;

        await using var totals = new TotalsContext(options);
        await totals.Database.UseTransactionAsync(transaction.DbTransaction, cancellationToken);

        decimal total = await totals.Orders
            .Where(order => order.Customer == customer)
            .SumAsync(order => order.Amount, cancellationToken);

        CustomerTotal? row = await totals.CustomerTotals.FindAsync([customer], cancellationToken);

        if (row is null)
        {
            totals.CustomerTotals.Add(new CustomerTotal { Customer = customer, Total = total });
        }
        else
        {
            row.Total = total;
        }

        await totals.SaveChangesAsync(cancellationToken);

        Console.WriteLine($"Wrote the total of {customer}, {total}, in the transaction of attempt {item.Attempt}.");

        if (item.Attempt == 1)
        {
            throw new InvalidOperationException("The first attempt fails after its write.");
        }

        return WorkHandlerResult.Completed;
    }
}
