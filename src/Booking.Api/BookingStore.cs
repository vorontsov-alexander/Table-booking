using System.Text.Json;
using Npgsql;
using TableBooking.Contracts;

namespace TableBooking.Booking;

internal sealed class BookingStore(NpgsqlDataSource database)
{
    private const string ReservationColumns = "id, table_id, starts_at, ends_at, guests, cancelled_at";

    public async Task<RestaurantTable[]> GetTables(CancellationToken ct)
    {
        await using var command = database.CreateCommand("SELECT id, number, capacity FROM restaurant_tables ORDER BY number");
        return await ReadTables(command, ct);
    }

    public async Task<RestaurantTable[]> GetAvailableTables(DateTimeOffset startsAt, DateTimeOffset endsAt, int guests, CancellationToken ct)
    {
        await using var command = database.CreateCommand("""
            SELECT t.id, t.number, t.capacity
            FROM restaurant_tables t
            WHERE t.capacity >= @guests AND NOT EXISTS (
                SELECT 1 FROM reservations r
                WHERE r.table_id = t.id AND r.cancelled_at IS NULL
                  AND tstzrange(r.starts_at, r.ends_at, '[)') && tstzrange(@starts, @ends, '[)')
            )
            ORDER BY t.number
            """);
        command.Parameters.AddWithValue("guests", guests);
        command.Parameters.AddWithValue("starts", startsAt.ToUniversalTime());
        command.Parameters.AddWithValue("ends", endsAt.ToUniversalTime());
        return await ReadTables(command, ct);
    }

    private static async Task<RestaurantTable[]> ReadTables(NpgsqlCommand command, CancellationToken ct)
    {
        var tables = new List<RestaurantTable>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            tables.Add(new RestaurantTable(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2)));
        return tables.ToArray();
    }

    public async Task<Reservation?> Get(Guid id, CancellationToken ct)
    {
        await using var command = database.CreateCommand($"SELECT {ReservationColumns} FROM reservations WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await ReadReservation(command, ct);
    }

    public async Task<(CreateOutcome, Reservation?)> Create(Guid id, BookingRequest request, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using var lockId = new NpgsqlCommand("SELECT pg_advisory_xact_lock(1, hashtext(CAST(@id AS text)))", connection, transaction);
        lockId.Parameters.AddWithValue("id", id);
        await lockId.ExecuteNonQueryAsync(ct);

        await using var lookup = new NpgsqlCommand($"SELECT {ReservationColumns} FROM reservations WHERE id = @id", connection, transaction);
        lookup.Parameters.AddWithValue("id", id);
        var existing = await ReadReservation(lookup, ct);
        if (existing is not null)
        {
            var same = existing.TableId == request.TableId && existing.StartsAt == request.StartsAt
                && existing.EndsAt == request.EndsAt && existing.Guests == request.Guests;
            return same ? (CreateOutcome.Existing, existing) : (CreateOutcome.IdConflict, null);
        }

        await using var table = new NpgsqlCommand("SELECT capacity FROM restaurant_tables WHERE id = @id", connection, transaction);
        table.Parameters.AddWithValue("id", request.TableId);
        if (await table.ExecuteScalarAsync(ct) is not int capacity)
            return (CreateOutcome.UnknownTable, null);
        if (request.Guests > capacity)
            return (CreateOutcome.Capacity, null);

        await using var lockTable = new NpgsqlCommand("SELECT pg_advisory_xact_lock(3, hashtext(CAST(@table AS text)))", connection, transaction);
        lockTable.Parameters.AddWithValue("table", request.TableId);
        await lockTable.ExecuteNonQueryAsync(ct);

        if (request.StartsAt <= DateTimeOffset.UtcNow)
            return (CreateOutcome.Past, null);

        var reservation = new Reservation(id, request.TableId, request.StartsAt.ToUniversalTime(),
            request.EndsAt.ToUniversalTime(), request.Guests, null);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO reservations (id, table_id, starts_at, ends_at, guests)
            VALUES (@id, @table, @starts, @ends, @guests)
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", reservation.Id);
        insert.Parameters.AddWithValue("table", reservation.TableId);
        insert.Parameters.AddWithValue("starts", reservation.StartsAt);
        insert.Parameters.AddWithValue("ends", reservation.EndsAt);
        insert.Parameters.AddWithValue("guests", reservation.Guests);
        try
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException exception) when (exception.ConstraintName == "reservations_no_overlap")
        {
            return (CreateOutcome.Overlap, null);
        }

        await Enqueue(connection, transaction, reservation, ReservationEvent.Created, DateTimeOffset.UtcNow, ct);
        await transaction.CommitAsync(ct);
        return (CreateOutcome.Created, reservation);
    }

    public async Task<Reservation?> Cancel(Guid id, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var update = new NpgsqlCommand($"""
            UPDATE reservations SET cancelled_at = clock_timestamp()
            WHERE id = @id AND cancelled_at IS NULL
            RETURNING {ReservationColumns}
            """, connection, transaction);
        update.Parameters.AddWithValue("id", id);
        var reservation = await ReadReservation(update, ct);
        if (reservation is null)
        {
            await using var lookup = new NpgsqlCommand($"SELECT {ReservationColumns} FROM reservations WHERE id = @id", connection, transaction);
            lookup.Parameters.AddWithValue("id", id);
            return await ReadReservation(lookup, ct);
        }

        await Enqueue(connection, transaction, reservation, ReservationEvent.Cancelled, reservation.CancelledAt!.Value, ct);
        await transaction.CommitAsync(ct);
        return reservation;
    }

    private static async Task Enqueue(NpgsqlConnection connection, NpgsqlTransaction transaction, Reservation reservation,
        string type, DateTimeOffset occurredAt, CancellationToken ct)
    {
        var entry = new ReservationEvent(Guid.NewGuid(), type, reservation.Id, reservation.TableId, reservation.StartsAt,
            reservation.EndsAt, occurredAt);
        await using var command = new NpgsqlCommand(
            "INSERT INTO outbox (reservation_id, payload) VALUES (@id, @payload)", connection, transaction);
        command.Parameters.AddWithValue("id", reservation.Id);
        command.Parameters.AddWithValue("payload", JsonSerializer.Serialize(entry, ReservationEvent.Json));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Reservation?> ReadReservation(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new Reservation(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetFieldValue<DateTimeOffset>(3), reader.GetInt32(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5));
    }
}
