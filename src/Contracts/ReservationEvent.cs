using System.Text.Json;

namespace TableBooking.Contracts;

public sealed record ReservationEvent(Guid EventId, string Type, Guid ReservationId, Guid TableId,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, DateTimeOffset OccurredAt)
{
    public const string Topic = "reservation-events.v1";
    public const string Created = "reservation.created.v1";
    public const string Cancelled = "reservation.cancelled.v1";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}
