using Npgsql;

namespace Moltaro.Work.Samples.Defer;

// The handler of builds: the payload names the application to build. A build must not run while an apply of the same
// application runs, which the application's table sample_apply says. While one runs, the build cannot run yet: the
// handler defers it for a second, so that the worker claims it again then, at the same attempt, and never gives it up
// for waiting.
internal sealed class BuildHandler(NpgsqlDataSource dataSource) : IWorkHandler
{
    public async Task<WorkHandlerResult> HandleAsync(WorkItem item, CancellationToken cancellationToken)
    {
        string application = item.Payload!;

        await using NpgsqlCommand read = dataSource.CreateCommand(
            "SELECT running FROM sample_apply WHERE application = @application");
        read.Parameters.AddWithValue("application", application);

        bool applyRuns = await read.ExecuteScalarAsync(cancellationToken) is true;

        if (applyRuns)
        {
            Console.WriteLine($"An apply of {application} runs: the build, attempt {item.Attempt}, waits a second.");

            return WorkHandlerResult.Defer(TimeSpan.FromSeconds(1));
        }

        Console.WriteLine($"Building {application}, attempt {item.Attempt}.");

        return WorkHandlerResult.Completed;
    }
}
