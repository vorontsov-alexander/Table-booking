using Confluent.Kafka;
using Npgsql;
using TableBooking.Contracts;

namespace TableBooking.Booking;

internal sealed class OutboxPublisher(NpgsqlDataSource database, IProducer<string, string> producer,
    ILogger<OutboxPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(1);
            try
            {
                if (await PublishNext(stoppingToken))
                    continue;
            }
            catch (Exception exception) when (exception is NpgsqlException or KafkaException or TimeoutException)
            {
                logger.LogWarning(exception, "Outbox publish failed. Retrying.");
                delay = TimeSpan.FromSeconds(3);
            }

            await Task.Delay(delay, stoppingToken);
        }
    }

    private async Task<bool> PublishNext(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var relayLock = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(2, 1)", connection, transaction);
        if (await relayLock.ExecuteScalarAsync(ct) is not true)
            return false;

        await using var select = new NpgsqlCommand("""
            SELECT sequence, reservation_id, payload FROM outbox
            WHERE published_at IS NULL ORDER BY sequence LIMIT 1
            """, connection, transaction);
        await using var reader = await select.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return false;

        var sequence = reader.GetInt64(0);
        var message = new Message<string, string> { Key = reader.GetGuid(1).ToString(), Value = reader.GetString(2) };
        await reader.DisposeAsync();

        await producer.ProduceAsync(ReservationEvent.Topic, message, ct);
        await using var update = new NpgsqlCommand(
            "UPDATE outbox SET published_at = clock_timestamp() WHERE sequence = @sequence", connection, transaction);
        update.Parameters.AddWithValue("sequence", sequence);
        await update.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
