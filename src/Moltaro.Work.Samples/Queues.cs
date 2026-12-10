namespace Moltaro.Work.Samples;

// Every queue of the samples, declared once, as an application declares its queues: a static field that the code that
// enqueues and the worker that handles the items share, so that both use one name, one shape and one set of options.
// The samples share one database across runs, so each sample has queue names of its own.
internal static class Queues
{
    // 01 and 02: one item per invoice, however often its lines change; the handler reads the invoice itself.
    public static readonly WorkQueue InvoiceTotals = new("invoice-totals", WorkShapeEnum.Coalescing);

    // 01: one item per mail to send, with the mail as its payload; deleted once sent.
    public static readonly WorkQueue MailOut = new(
        "mail-out",
        WorkShapeEnum.Log,
        new WorkQueueOptions { AttemptLimit = 5, RetryDelay = TimeSpan.FromSeconds(30) });

    // 01: one run per import, kept for a month once finished so that its history can be shown; one import per customer
    // at a time.
    public static readonly WorkQueue Imports = new(
        "imports",
        WorkShapeEnum.Run,
        new WorkQueueOptions { FinishedRetention = TimeSpan.FromDays(30), Scoped = true });

    // 03: one item per product, however often its stock changes; the handler reads the product's current stock.
    public static readonly WorkQueue StockLevels = new("stock-levels", WorkShapeEnum.Coalescing);

    // 04: one item per price list, however often its prices change; the handler reads the list's current prices.
    public static readonly WorkQueue PriceLists = new("price-lists", WorkShapeEnum.Coalescing);

    // 05: one item per invoice to export; a retry waits 200 milliseconds, then twice as long after each failure, up to a
    // second.
    public static readonly WorkQueue InvoiceExports = new(
        "invoice-exports",
        WorkShapeEnum.Coalescing,
        new WorkQueueOptions { RetryDelay = TimeSpan.FromMilliseconds(200), MaxRetryDelay = TimeSpan.FromSeconds(1) });

    // 05: one item per order whose state a partner's webhook receives, dead after three failed attempts. Coalescing
    // fits a webhook that gets the current state; one that must get each event is a log queue.
    public static readonly WorkQueue WebhookDeliveries = new(
        "webhook-deliveries",
        WorkShapeEnum.Coalescing,
        new WorkQueueOptions
        {
            AttemptLimit = 3,
            RetryDelay = TimeSpan.FromMilliseconds(200),
            MaxRetryDelay = TimeSpan.FromSeconds(1),
        });

    // 06: every mail is its own item.
    public static readonly WorkQueue OrderMails = new("order-mails", WorkShapeEnum.Log);

    // 06: every import is a run whose history is shown for a month.
    public static readonly WorkQueue NightlyImports = new(
        "nightly-imports",
        WorkShapeEnum.Run,
        new WorkQueueOptions { FinishedRetention = TimeSpan.FromDays(30) });

    // 07: one run per file a customer sends; the scope is the customer, so one import per customer runs at a time.
    public static readonly WorkQueue CustomerImports = new(
        "customer-imports",
        WorkShapeEnum.Run,
        new WorkQueueOptions { Scoped = true });

    // 08: one item per order whose shipping label the worker service prints.
    public static readonly WorkQueue ShippingLabels = new("shipping-labels", WorkShapeEnum.Coalescing);

    // 09: one item per order whose totals are recomputed.
    public static readonly WorkQueue OrderTotals = new("order-totals", WorkShapeEnum.Coalescing);

    // 10: one item per report, which its handler schedules again after every run.
    public static readonly WorkQueue DailyReports = new("daily-reports", WorkShapeEnum.Coalescing);

    // 11: one item per product whose search entry is rebuilt; a retry waits 200 milliseconds.
    public static readonly WorkQueue ProductSearch = new(
        "product-search",
        WorkShapeEnum.Coalescing,
        new WorkQueueOptions { RetryDelay = TimeSpan.FromMilliseconds(200) });

    // 12: one run per build of an application, which waits while an apply of the same application runs.
    public static readonly WorkQueue Builds = new("builds", WorkShapeEnum.Run);

    // 13: one run per export to a partner, whose run record the application keeps; dead after two failed attempts.
    public static readonly WorkQueue PartnerExports = new(
        "partner-exports",
        WorkShapeEnum.Run,
        new WorkQueueOptions { AttemptLimit = 2, RetryDelay = TimeSpan.FromMilliseconds(200) });

    // 14: one item per customer whose total of orders the handler recomputes in the transaction of its attempt, which
    // the worker commits with the item's outcome; a retry waits three seconds.
    public static readonly WorkQueue CustomerTotals = new(
        "customer-totals",
        WorkShapeEnum.Coalescing,
        new WorkQueueOptions { HandleInTransaction = true, RetryDelay = TimeSpan.FromSeconds(3) });

    // 15: one run per job that an administrator starts with a command-line tool.
    public static readonly WorkQueue AdminJobs = new("admin-jobs", WorkShapeEnum.Run);

    // 16: one item per change of an order line, with the change as its payload; a batch handler applies many at a time.
    public static readonly WorkQueue OrderLineChanges = new("order-line-changes", WorkShapeEnum.Log);

    // 17: one item per order whose summary is rebuilt, however often the order changes.
    public static readonly WorkQueue OrderSummaries = new("order-summaries", WorkShapeEnum.Coalescing);

    // 17: one item per notice of a change of an order, with the notice as its payload.
    public static readonly WorkQueue OrderNotices = new("order-notices", WorkShapeEnum.Log);
}
