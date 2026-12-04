using System;
using System.Threading;
using System.Threading.Tasks;
using Foundatio.Jobs;
using Foundatio.Messaging;
using Foundatio.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Foundatio.SqlServer.Sample;

/// <summary>
/// Jobs and messages on SQL Server, enqueued and published in the same transaction as the app's own write.
/// <c>dotnet run --project samples/Foundatio.SqlServer.Sample -- "Server=127.0.0.1,1433;Database=foundatio_sample;User Id=sa;Password=Foundatio!Test123;TrustServerCertificate=true"</c>
/// against the <c>sqlserver</c> service of the repo's docker-compose.yml; the database must exist.
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        string connectionString = args.Length > 0 ? args[0] : "Server=127.0.0.1,1433;Database=foundatio_sample;User Id=sa;Password=Foundatio!Test123;TrustServerCertificate=true";
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning).AddFilter("Foundatio.SqlServer.Sample", LogLevel.Information);
        builder.Services.AddFoundatioJobs(j => j.UseSqlServer(connectionString).AddJob<GenerateInvoiceJob>());
        builder.Services.AddFoundatioMessaging(m => m
            .UseSqlServer(connectionString)
            .UseServiceName("billing")
            .AddSubscriber<OrderPlacedHandler>());

        using var host = builder.Build();
        await host.StartAsync();
        var messages = host.Services.GetRequiredService<IMessageClient>();
        var jobs = host.Services.GetRequiredService<IJobClient>();

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "IF OBJECT_ID(N'dbo.orders', N'U') IS NULL CREATE TABLE dbo.orders (id int NOT NULL PRIMARY KEY, placed_at datetime2 NOT NULL)";
            await create.ExecuteNonQueryAsync();
        }

        int orderId = Random.Shared.Next();
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO dbo.orders (id, placed_at) VALUES (@id, SYSUTCDATETIME())";
            insert.Parameters.AddWithValue("@id", orderId);
            await insert.ExecuteNonQueryAsync();

            // The event and the job are stored with the order, and exist only if it commits.
            using (new SqlServerTransactionScope(transaction))
            {
                await messages.PublishAsync(new OrderPlaced(orderId));
                await jobs.EnqueueAsync(new GenerateInvoice(orderId));
            }

            await transaction.CommitAsync();
        }

        Console.WriteLine($"Placed order {orderId}; press Enter to stop.");
        Console.ReadLine();
        await host.StopAsync();
    }
}

[Message("orders.placed", Kind = MessageKind.Event)]
public sealed record OrderPlaced(int OrderId);

[Job(Name = "invoices.generate")]
public sealed record GenerateInvoice(int OrderId);

public sealed class OrderPlacedHandler(ILogger<OrderPlacedHandler> logger) : IMessageHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced message, IMessageContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Order {OrderId} was placed", message.OrderId);
        return Task.CompletedTask;
    }
}

public sealed class GenerateInvoiceJob(ILogger<GenerateInvoiceJob> logger) : IJobHandler<GenerateInvoice>
{
    public Task HandleAsync(GenerateInvoice arguments, IJobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Generated the invoice of order {OrderId}", arguments.OrderId);
        return Task.CompletedTask;
    }
}
