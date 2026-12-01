using System.Text.Json;
using Confluent.Kafka;
using Npgsql;
using TableBooking.Contracts;

namespace TableBooking.Notifications;

internal sealed class ReservationConsumer(IConfiguration configuration, NotificationStore store,
    ILogger<ReservationConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Missing Kafka bootstrap servers."),
            GroupId = "notifications-v1",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(ReservationEvent.Topic);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string> message;
                try
                {
                    message = consumer.Consume(stoppingToken);
                }
                catch (ConsumeException exception) when (!exception.Error.IsFatal)
                {
                    logger.LogWarning(exception, "Kafka consume failed. Retrying.");
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }

                var entry = JsonSerializer.Deserialize<ReservationEvent>(message.Message.Value, ReservationEvent.Json)
                    ?? throw new JsonException($"Empty reservation event at {message.TopicPartitionOffset}.");
                await RecordWithRetry(entry, stoppingToken);

                try
                {
                    consumer.Commit(message);
                }
                catch (KafkaException exception) when (!exception.Error.IsFatal)
                {
                    logger.LogWarning(exception, "Commit failed at {Position}. Event is already stored.", message.TopicPartitionOffset);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            consumer.Close();
        }
    }

    private async Task RecordWithRetry(ReservationEvent entry, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await store.Record(entry, ct);
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException { IsTransient: true } or TimeoutException)
            {
                logger.LogWarning(exception, "Storing event {EventId} failed. Retrying.", entry.EventId);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }
}
