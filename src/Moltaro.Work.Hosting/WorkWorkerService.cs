using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Moltaro.Work.Hosting;

// The hosted service of one worker that AddWorkWorker registers: it runs the worker from the start of the application
// until it stops, and writes the worker's log lines from AttemptEnded and Failed, as the remarks of
// WorkServiceCollectionExtensions name them. The events are raised on the worker's loop, so the lines of one worker are
// written one at a time.
internal sealed class WorkWorkerService : BackgroundService
{
    // The category of the log lines, part of the contract of the hosting package.
    private const string Category = "Moltaro.Work.WorkWorker";

    private static readonly Action<ILogger, int, long, string, Exception?> RetriedAttempt = LoggerMessage.Define<int, long, string>(
        LogLevel.Warning,
        new EventId(1, "RetriedAttempt"),
        "Attempt {Attempt} of item {ItemId} of the queue {Queue} failed, and the item is retried.");

    private static readonly Action<ILogger, long, string, int, string?, Exception?> DeadItem = LoggerMessage.Define<long, string, int, string?>(
        LogLevel.Error,
        new EventId(2, "DeadItem"),
        "Item {ItemId} of the queue {Queue} is dead after attempt {Attempt}: {Reason}");

    private static readonly Action<ILogger, int, long, string, Exception?> RefusedWrite = LoggerMessage.Define<int, long, string>(
        LogLevel.Warning,
        new EventId(3, "RefusedWrite"),
        "The fence refused the write of attempt {Attempt} of item {ItemId} of the queue {Queue}: its lease was lost, and the item has a new holder.");

    private static readonly Action<ILogger, string, Exception?> FailedWorker = LoggerMessage.Define<string>(
        LogLevel.Error,
        new EventId(4, "FailedWorker"),
        "The worker of the queue {Queue} failed.");

    private static readonly Action<ILogger, long, string, Exception?> FailedReport = LoggerMessage.Define<long, string>(
        LogLevel.Warning,
        new EventId(5, "FailedReport"),
        "The report of the dead item {ItemId} of the queue {Queue} failed, and it is taken again after its lease.");

    private readonly WorkWorker _worker;

    private readonly ILogger _logger;

    public WorkWorkerService(WorkWorker worker, ILoggerFactory loggerFactory)
    {
        _worker = worker;
        _logger = loggerFactory.CreateLogger(Category);

        worker.AttemptEnded += WriteAttemptEnded;
        worker.Failed += WriteFailed;
    }

    // The host cancels stoppingToken when the application stops, and waits for the run at most its shutdown timeout.
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return _worker.RunAsync(stoppingToken);
    }

    // A completed attempt, a released one, a deferred one and a retry that the handler asked for write nothing.
    private void WriteAttemptEnded(object? sender, WorkAttemptEndedEventArgs ended)
    {
        WorkItem item = ended.Item;

        switch (ended.Outcome)
        {
            case WorkAttemptOutcomeEnum.Retried when ended.Exception is not null:
                RetriedAttempt(_logger, item.Attempt, item.Id, item.Queue.Name, ended.Exception);
                break;

            case WorkAttemptOutcomeEnum.Dead:
                DeadItem(_logger, item.Id, item.Queue.Name, item.Attempt, ended.Reason, ended.Exception);
                break;

            case WorkAttemptOutcomeEnum.Refused:
                RefusedWrite(_logger, item.Attempt, item.Id, item.Queue.Name, ended.Exception);
                break;
        }
    }

    // A failure with an item is that of a report of a dead item; one without an item, that of a statement.
    private void WriteFailed(object? sender, WorkWorkerFailedEventArgs failed)
    {
        if (failed.Item is null)
        {
            FailedWorker(_logger, _worker.Queue.Name, failed.Exception);
        }
        else
        {
            FailedReport(_logger, failed.Item.Id, failed.Item.Queue.Name, failed.Exception);
        }
    }
}
