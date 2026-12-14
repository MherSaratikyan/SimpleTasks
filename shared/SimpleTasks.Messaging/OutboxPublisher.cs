using System.Text;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SimpleTasks.Messaging;

/// <summary>
/// The producer: writes saved outbox rows to their Kafka topics in order.
/// A crash can repeat a message but cannot lose one.
/// </summary>
internal sealed class OutboxPublisher<TDb>(
    IServiceScopeFactory scopes,
    KafkaClient kafka,
    ILogger<OutboxPublisher<TDb>> logger) : BackgroundService
    where TDb : DbContext, IMessagingDbContext
{
    private const int BatchSize = 50;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await kafka.EnsureTopicsAsync(stoppingToken);
                var published = await PublishBatchAsync(stoppingToken);
                if (published < BatchSize)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Outbox publish failed; retrying.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task<int> PublishBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();

        var batch = await db.OutboxMessages
            .Where(message => message.PublishedAt == null)
            .OrderBy(message => message.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var message in batch)
        {
            // Awaiting the send means the broker has stored it before the row is marked published.
            await kafka.Producer.ProduceAsync(Topology.TopicFor(message.Type), new Message<string?, string>
            {
                Key = Topology.KeyFor(message.Payload),
                Value = message.Payload,
                Headers = new Headers { { Topology.MessageIdHeader, Encoding.UTF8.GetBytes(message.MessageId.ToString()) } }
            }, ct);
            message.PublishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (batch.Count > 0)
        {
            var cutoff = DateTime.UtcNow - Retention;
            await db.OutboxMessages.Where(message => message.PublishedAt < cutoff).ExecuteDeleteAsync(ct);
        }
        return batch.Count;
    }
}
