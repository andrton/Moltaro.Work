namespace Moltaro.Work;

/// <summary>
/// The data of <see cref="WorkWorker.Failed"/>: a statement of the worker that failed, or a report of a dead item that
/// failed.
/// </summary>
public sealed class WorkWorkerFailedEventArgs : EventArgs
{
    internal WorkWorkerFailedEventArgs(Exception exception, WorkItem? item = null)
    {
        Exception = exception;
        Item = item;
    }

    /// <summary>
    /// The exception of the statement that failed, such as the driver's <see cref="System.Data.Common.DbException"/>
    /// when the database is unreachable; or that of the report that failed: the exception that
    /// <see cref="IWorkHandler.HandleDeadAsync"/> threw, or an <see cref="InvalidOperationException"/> saying that it
    /// returned no task.
    /// </summary>
    public Exception Exception { get; }

    /// <summary>
    /// The dead item whose report failed: its <see cref="IWorkHandler.HandleDeadAsync"/> threw or returned a
    /// <see langword="null"/> task, and the report is taken again after its lease. <see langword="null"/> when a
    /// statement failed.
    /// </summary>
    public WorkItem? Item { get; }
}
