using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moltaro.Signals.Hosting;
using Moltaro.Work.Hosting;
using Moltaro.Work.PostgreSql;
using Npgsql;

namespace Moltaro.Work.Samples.DeadItems;

// Telling the application of every dead item, in the frame of 04: the handler of a run queue keeps a run record in the
// application's table, and its HandleDeadAsync makes the record failed, with the reason, for every run that becomes
// dead. The application starts two exports in one transaction; the handler gives up one and fails the other until the
// queue's attempt limit. The report of each makes its record failed, and the sample prints both records.
internal static class ReportingDeadItems
{
    public static async Task RunAsync(string connectionString, CancellationToken cancellationToken)
    {
        using IHost app = CreateApplication(connectionString);

        await app.Services.GetRequiredService<IWorkStore>().ApplySchemaAsync(cancellationToken);

        // Until the report of dead items is implemented, no worker calls HandleDeadAsync: the run records of the dead
        // exports would stay running, and no report would stop the application.
        Console.WriteLine("Stops here: the report of dead items is not implemented yet.");
    }

    // The application of 04, with a worker of partner exports. The queue's attempt limit is 2, so the export that keeps
    // failing is dead after its second attempt.
    private static IHost CreateApplication(string connectionString)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();

        builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
        builder.Services.AddSignalHost(options =>
        {
            options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
            options.Token = RandomNumberGenerator.GetHexString(32);
        });
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        builder.Services.AddWork(services => new PostgreSqlWorkStore(services.GetRequiredService<NpgsqlDataSource>()));

        // The handler gets the attempts of the queue's items and the reports of its dead items; AddWorkWorker needs
        // nothing more for the reports.
        builder.Services.AddWorkWorker<PartnerExportHandler>(Queues.PartnerExports);

        return builder.Build();
    }
}
