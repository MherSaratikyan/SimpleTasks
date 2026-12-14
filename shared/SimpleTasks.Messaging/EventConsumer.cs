using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SimpleTasks.Contracts;

namespace SimpleTasks.Messaging;

public interface IEventHandler<in TEvent> where TEvent : IIntegrationEvent
{
    /// <summary>Change the DbContext only; the consumer saves it together with the inbox row.</summary>
    Task HandleAsync(TEvent message, CancellationToken ct);
}

/// <summary>Scoped work to run once a handler's changes are committed, such as a live push.</summary>
public interface IAfterCommit
{
    Task RunAsync(CancellationToken ct);
}

/// <summary>Decides what happens to a failed message, so one bad message can never block the topic behind it.</summary>
public static class RetryPolicy
{
    public static bool ShouldRetry(Exception exception, int attempts) =>
        exception is not (JsonException or FormatException or ArgumentNullException) && attempts < Topology.DeliveryLimit;
}

internal sealed record HandlerRegistration(string EventType, Func<IServiceProvider, string, CancellationToken, Task> Invoke);

/// <summary>
/// The consumer: reads this service's topics as one consumer group, one message at a time.
/// The offset is committed only after the handler's changes and the inbox row are saved,
/// so a crash re-reads the message and the inbox skips it if it was already handled.
/// </summary>
internal sealed class EventConsumer<TDb>(
    string group,
    IEnumerable<HandlerRegistration> registrations,
    IServiceScopeFactory scopes,
    KafkaClient kafka,
    ILogger<EventConsumer<TDb>> logger) : BackgroundService
    where TDb : DbContext, IMessagingDbContext
{
    private readonly Dictionary<string, HandlerRegistration> _handlers =
        registrations.ToDictionary(registration => registration.EventType);

    // Consume blocks its thread, so it gets one of its own.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => ConsumeAsync(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task ConsumeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await kafka.EnsureTopicsAsync(ct);
                using var consumer = new ConsumerBuilder<string?, string>(new ConsumerConfig
                {
                    BootstrapServers = kafka.BootstrapServers,
                    GroupId = group,
                    EnableAutoCommit = false,
                    // A new group starts from the oldest message, so nothing published before it joined is missed.
                    AutoOffsetReset = AutoOffsetReset.Earliest
                }).Build();
                consumer.Subscribe(Topology.Subscriptions[group].Select(Topology.TopicFor));
                try
                {
                    while (true)
                    {
                        var result = consumer.Consume(ct);
                        await HandleWithRetriesAsync(result, ct);
                        consumer.Commit(result);
                    }
                }
                finally
                {
                    consumer.Close();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Consumer group {Group} stopped; restarting.", group);
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task HandleWithRetriesAsync(ConsumeResult<string?, string> result, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ProcessAsync(result, ct);
                return;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                var retry = RetryPolicy.ShouldRetry(exception, attempt);
                logger.LogError(exception, "Failed to handle {Topic} at offset {Offset} on attempt {Attempt}; {Outcome}.",
                    result.Topic, result.Offset.Value, attempt, retry ? "retrying" : "dead-lettering");
                if (!retry)
                {
                    await DeadLetterAsync(result, exception, ct);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt, 5)), ct);
            }
        }
    }

    private Task DeadLetterAsync(ConsumeResult<string?, string> result, Exception exception, CancellationToken ct)
    {
        var headers = result.Message.Headers ?? new Headers();
        headers.Add(Topology.SourceTopicHeader, Encoding.UTF8.GetBytes(result.Topic));
        headers.Add(Topology.ErrorHeader, Encoding.UTF8.GetBytes($"{exception.GetType().Name}: {exception.Message}"));
        return kafka.Producer.ProduceAsync(Topology.DeadLetterTopic,
            new Message<string?, string> { Key = result.Message.Key, Value = result.Message.Value, Headers = headers }, ct);
    }

    private async Task ProcessAsync(ConsumeResult<string?, string> result, CancellationToken ct)
    {
        var eventType = Topology.EventTypeOf(result.Topic);
        if (!_handlers.TryGetValue(eventType, out var handler))
        {
            logger.LogWarning("No handler for {EventType}; skipping.", eventType);
            return;
        }

        var messageId = result.Message.Headers?.TryGetLastBytes(Topology.MessageIdHeader, out var idBytes) == true
            ? Guid.Parse(Encoding.UTF8.GetString(idBytes))
            : throw new FormatException("The message has no message-id header.");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TDb>();

        if (await db.InboxMessages.AnyAsync(message => message.MessageId == messageId, ct))
        {
            return;
        }

        await handler.Invoke(scope.ServiceProvider, result.Message.Value, ct);
        db.InboxMessages.Add(new InboxMessage { MessageId = messageId, ProcessedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(ct);

        foreach (var afterCommit in scope.ServiceProvider.GetServices<IAfterCommit>())
        {
            try
            {
                await afterCommit.RunAsync(ct);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "After-commit step failed for {MessageId}.", messageId);
            }
        }
    }
}

public sealed class MessagingBuilder<TDb>(IServiceCollection services, string group)
    where TDb : DbContext, IMessagingDbContext
{
    public MessagingBuilder<TDb> Handle<TEvent, THandler>()
        where TEvent : IIntegrationEvent
        where THandler : class, IEventHandler<TEvent>
    {
        services.AddScoped<THandler>();
        services.AddSingleton(new HandlerRegistration(typeof(TEvent).Name, (provider, json, ct) =>
        {
            var message = JsonSerializer.Deserialize<TEvent>(json)
                ?? throw new InvalidOperationException($"Empty {typeof(TEvent).Name} payload.");
            return provider.GetRequiredService<THandler>().HandleAsync(message, ct);
        }));
        return this;
    }

    internal void AddConsumer() =>
        services.AddSingleton<IHostedService>(provider => ActivatorUtilities.CreateInstance<EventConsumer<TDb>>(provider, group));
}

public static class MessagingServiceCollectionExtensions
{
    /// <param name="group">The service's consumer group, also the key into <see cref="Topology.Subscriptions"/>.</param>
    public static IServiceCollection AddMessaging<TDb>(
        this IServiceCollection services, string group, Action<MessagingBuilder<TDb>> configure)
        where TDb : DbContext, IMessagingDbContext
    {
        services.AddSingleton<KafkaClient>();
        services.AddHostedService<OutboxPublisher<TDb>>();
        var builder = new MessagingBuilder<TDb>(services, group);
        configure(builder);
        builder.AddConsumer();
        return services;
    }
}
