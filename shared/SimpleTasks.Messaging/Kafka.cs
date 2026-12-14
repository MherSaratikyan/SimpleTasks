using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Configuration;
using SimpleTasks.Contracts;

namespace SimpleTasks.Messaging;

/// <summary>
/// One topic per event type; each service reads the topics it handles as its own consumer group.
/// Every service creates all topics at startup, so an event published before its consumer has
/// started is still waiting for it.
/// </summary>
public static class Topology
{
    public const string TopicPrefix = "simpletasks.";
    public const string DeadLetterTopic = "simpletasks.dead";
    public const int DeliveryLimit = 10;
    public const string MessageIdHeader = "message-id";
    public const string ErrorHeader = "error";
    public const string SourceTopicHeader = "source-topic";

    public static readonly IReadOnlyDictionary<string, string[]> Subscriptions = new Dictionary<string, string[]>
    {
        ["identity"] = [nameof(ProjectInviteRequested), nameof(ProjectDeleted)],
        ["work"] = [nameof(UserChanged), nameof(UserDeleted), nameof(ProjectMembershipGranted)],
        ["notifications"] =
        [
            nameof(UserChanged), nameof(UserDeleted), nameof(InviteCreated), nameof(PasswordResetRequested), nameof(TicketChanged), nameof(TicketAssigned),
            nameof(CommentAdded), nameof(EstimateChanged), nameof(EstimateThresholdCrossed),
            nameof(TicketReadyForReview), nameof(ProjectDeleted)
        ]
    };

    public static string TopicFor(string eventType) => TopicPrefix + eventType;

    public static string EventTypeOf(string topic) => topic[TopicPrefix.Length..];

    /// <summary>
    /// Messages about the same ticket, project or user share a key, so they stay in order
    /// on one partition however many partitions a topic gets later.
    /// </summary>
    public static string? KeyFor(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        foreach (var name in (string[])["TicketId", "ProjectId", "UserId", "Email"])
        {
            if (json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        return null;
    }
}

/// <summary>The broker address plus one shared producer, used for outbox events and dead letters alike.</summary>
public sealed class KafkaClient(IConfiguration configuration) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _topicsReady;

    public string BootstrapServers { get; } = Bootstrap(configuration);

    private static string Bootstrap(IConfiguration configuration) => configuration.GetConnectionString("messaging")
        ?? throw new InvalidOperationException("The messaging connection string is missing.");

    // Acks from every in-sync replica, and idempotence so a retried send is never written twice.
    private readonly Lazy<IProducer<string?, string>> _producer = new(() => new ProducerBuilder<string?, string>(
        new ProducerConfig { BootstrapServers = Bootstrap(configuration), Acks = Acks.All, EnableIdempotence = true }).Build());

    public IProducer<string?, string> Producer => _producer.Value;

    public async Task EnsureTopicsAsync(CancellationToken ct)
    {
        if (_topicsReady)
        {
            return;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_topicsReady)
            {
                return;
            }

            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
            var topics = Topology.Subscriptions.Values.SelectMany(types => types).Distinct().Select(Topology.TopicFor)
                .Append(Topology.DeadLetterTopic)
                .Select(name => new TopicSpecification { Name = name, NumPartitions = 1, ReplicationFactor = 1 })
                .ToList();
            try
            {
                await admin.CreateTopicsAsync(topics);
            }
            catch (CreateTopicsException exception)
                when (exception.Results.All(result => result.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
            {
                // Another service created them first.
            }
            _topicsReady = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_producer.IsValueCreated)
        {
            _producer.Value.Flush(TimeSpan.FromSeconds(5));
            _producer.Value.Dispose();
        }
    }
}
