using System.Globalization;
using Moltaro.Work.Samples.Worker;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace Moltaro.Work.Samples.Metrics;

// The metrics of the workers, collected with OpenTelemetry as an application collects them: its meter provider adds the
// meter of Moltaro.Work by its name, WorkMetrics.MeterName, and an exporter sends what the workers measured. Here the
// exporter is OpenTelemetry's in-memory one, which only the samples reference, so that the sample prints what an
// application's exporter, such as Prometheus's or OTLP's, would send. In the frame of 03 the worker handles three items,
// one of which asks for a retry once.
internal static class CollectingMetrics
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        // What the exporter received: a snapshot of each metric at each export.
        var exported = new List<MetricSnapshot>();

        // The application's meter provider, built once at its start. In a generic host, AddOpenTelemetry of the package
        // OpenTelemetry.Extensions.Hosting registers it, with WithMetrics(metrics => metrics.AddMeter(...)).
        using MeterProvider meters = Sdk.CreateMeterProviderBuilder()
            .AddMeter(WorkMetrics.MeterName)
            .AddInMemoryExporter(exported)
            .Build();

        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(connectionString);

        await WorkerWithoutHost.RunWorkerAsync(
            dataSource,
            Queues.ProductSearch,
            _ => new SearchEntryHandler(),
            options: null,
            SendAndWaitAsync,
            cancellationToken);

        // An exporter sends on a schedule of its own; the sample asks for an export now that the worker has stopped. The
        // snapshot of each metric holds its totals so far.
        meters.ForceFlush();

        Console.WriteLine("The metrics of the worker:");

        foreach (MetricSnapshot metric in exported.GroupBy(snapshot => snapshot.Name).Select(snapshots => snapshots.Last()))
        {
            foreach (MetricPoint point in metric.MetricPoints)
            {
                Console.WriteLine($"  {metric.Name} {ValueOf(metric.MetricType, point)} {metric.Unit}, {TagsOf(point)}");
            }
        }

        Console.WriteLine("The counters count what the worker did; the gauges hold what its last look found.");

        // While the worker runs: a commit sends three items, and the sample waits until the worker completed all three.
        async Task SendAndWaitAsync(WorkClient client, WorkWorker worker, CancellationToken token)
        {
            var allCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int completed = 0;

            // Raised on the worker's loop, one attempt after the other.
            worker.AttemptEnded += (_, ended) =>
            {
                if (ended.Outcome == WorkAttemptOutcomeEnum.Completed && ++completed == 3)
                {
                    allCompleted.TrySetResult();
                }
            };

            await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(token);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);
            WorkTransaction work = client.Join(transaction);

            for (int product = 1; product <= 3; product++)
            {
                await work.EnqueueAsync(Queues.ProductSearch, key: $"product-{product}", cancellationToken: token);
            }

            await transaction.CommitAsync(token);
            await work.WakeAsync(token);

            Console.WriteLine("Committed the search entries of products 1 to 3.");

            await allCompleted.Task.WaitAsync(token);
        }
    }

    // The value of a point: the total of a counter, the last value of a gauge.
    private static string ValueOf(MetricType type, MetricPoint point)
    {
        return type switch
        {
            MetricType.LongSum => point.GetSumLong().ToString(CultureInfo.InvariantCulture),
            MetricType.LongGauge => point.GetGaugeLastValueLong().ToString(CultureInfo.InvariantCulture),
            MetricType.DoubleGauge => point.GetGaugeLastValueDouble().ToString("0.###", CultureInfo.InvariantCulture),
            _ => type.ToString(),
        };
    }

    private static string TagsOf(MetricPoint point)
    {
        var tags = new List<string>();

        foreach (KeyValuePair<string, object?> tag in point.Tags)
        {
            tags.Add($"{tag.Key}={tag.Value}");
        }

        return string.Join(", ", tags);
    }
}
