using Npgsql;
using TableBooking.Notifications;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("Missing Postgres connection string.")));
builder.Services.AddSingleton<NotificationStore>();
builder.Services.AddHostedService<ReservationConsumer>();

var app = builder.Build();
app.MapOpenApi();
app.MapGet("/health", async (NpgsqlDataSource database, CancellationToken ct) =>
{
    await using var command = database.CreateCommand("SELECT 1");
    await command.ExecuteScalarAsync(ct);
    return Results.Ok();
}).Produces(StatusCodes.Status200OK);
app.MapGet("/reservations/{id:guid}/notifications", async (Guid id, NotificationStore store, CancellationToken ct) =>
    Results.Ok(await store.GetByReservation(id, ct))).Produces<Notification[]>();
app.Run();
