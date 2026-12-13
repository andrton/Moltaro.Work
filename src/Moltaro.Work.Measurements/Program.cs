using Moltaro.Work.Measurements;
using Moltaro.Work.Measurements.Databases;

// "dotnet run -c Release" measures the times of concept section 9, the cost of the handler's transaction, and what a
// batch handler saves, on each provider whose variable names a server: on a database of its own there, which it drops
// at the end, also after a failure or Ctrl+C. A provider without its variable is named and left out. Each block is
// plain text. Most of the run is the backlogs, and the drains where they run, whose time follows the time each
// database takes to commit.
if (args is not ([] or ["--single"]))
{
    Console.Error.WriteLine("Usage: dotnet run -c Release [-- --single]");

    return 1;
}

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, pressed) =>
{
    pressed.Cancel = true;
    cancellation.Cancel();
};

(string Provider, string Variable, Func<string, CancellationToken, Task<MeasuredDatabase>> Create)[] providers =
[
    ("PostgreSQL", "MOLTARO_WORK_POSTGRESQL", PostgreSqlDatabase.CreateAsync),
    ("SQL Server", "MOLTARO_WORK_SQLSERVER", SqlServerDatabase.CreateAsync),
    ("MySQL", "MOLTARO_WORK_MYSQL", MySqlDatabase.CreateAsync),
];

int failed = 0;

foreach ((string provider, string variable, Func<string, CancellationToken, Task<MeasuredDatabase>> create) in providers)
{
    string? serverConnectionString = Environment.GetEnvironmentVariable(variable);

    if (string.IsNullOrEmpty(serverConnectionString))
    {
        Console.WriteLine($"{variable} is not set, so {provider} is not measured.");
        Console.WriteLine();

        continue;
    }

    try
    {
        await using MeasuredDatabase database = await create(serverConnectionString, cancellation.Token);
        await ProviderMeasurement.RunAsync(provider, database, args.Length > 0, cancellation.Token);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        Console.WriteLine("Stopped by Ctrl+C.");

        return 1;
    }
    catch (Exception exception)
    {
        Console.WriteLine($"  The measurement of {provider} failed: {exception}");
        Console.WriteLine();
        failed++;
    }
}

return failed == 0 ? 0 : 1;
