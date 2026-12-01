using Npgsql;
using TableBooking.Contracts;

namespace TableBooking.Notifications;

public sealed record Notification(Guid EventId, string Type, DateTimeOffset OccurredAt, DateTimeOffset RecordedAt);

internal sealed class NotificationStore(NpgsqlDataSource database)
{
    public async Task Record(ReservationEvent entry, CancellationToken ct)
    {
        await using var command = database.CreateCommand("""
            INSERT INTO notifications (event_id, reservation_id, type, occurred_at)
            VALUES (@event, @reservation, @type, @occurred)
            ON CONFLICT (event_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("event", entry.EventId);
        command.Parameters.AddWithValue("reservation", entry.ReservationId);
        command.Parameters.AddWithValue("type", entry.Type);
        command.Parameters.AddWithValue("occurred", entry.OccurredAt.ToUniversalTime());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<Notification[]> GetByReservation(Guid id, CancellationToken ct)
    {
        await using var command = database.CreateCommand("""
            SELECT event_id, type, occurred_at, recorded_at FROM notifications
            WHERE reservation_id = @id ORDER BY occurred_at, recorded_at, event_id
            """);
        command.Parameters.AddWithValue("id", id);

        var notifications = new List<Notification>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            notifications.Add(new Notification(reader.GetGuid(0), reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2), reader.GetFieldValue<DateTimeOffset>(3)));
        return notifications.ToArray();
    }
}
