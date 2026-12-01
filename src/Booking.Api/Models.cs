namespace TableBooking.Booking;

public sealed record RestaurantTable(Guid Id, int Number, int Capacity);

public sealed record BookingRequest(Guid TableId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, int Guests)
{
    internal static Dictionary<string, string[]> Validate(DateTimeOffset startsAt, DateTimeOffset endsAt, int guests)
    {
        var errors = new Dictionary<string, string[]>();
        if (guests < 1)
            errors["guests"] = ["Guest count must be positive."];
        if (startsAt.UtcTicks % TimeSpan.TicksPerMinute != 0 || endsAt.UtcTicks % TimeSpan.TicksPerMinute != 0)
            errors["interval"] = ["Use whole minutes."];
        if (endsAt <= startsAt || endsAt - startsAt > TimeSpan.FromHours(6))
            errors["endsAt"] = ["Duration must be between one minute and six hours."];
        return errors;
    }
}

public sealed record Reservation(Guid Id, Guid TableId, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    int Guests, DateTimeOffset? CancelledAt);

internal enum CreateOutcome { Created, Existing, UnknownTable, IdConflict, Overlap, Past, Capacity }
