using Confluent.Kafka;
using Npgsql;
using StackExchange.Redis;
using TableBooking.Booking;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("Missing Postgres connection string.")));
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(
    builder.Configuration.GetConnectionString("Redis") ?? throw new InvalidOperationException("Missing Redis connection string.")));
builder.Services.AddSingleton<IProducer<string, string>>(_ => new ProducerBuilder<string, string>(new ProducerConfig
{
    BootstrapServers = builder.Configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Missing Kafka bootstrap servers."),
    EnableIdempotence = true,
    MessageTimeoutMs = 5000
}).Build());
builder.Services.AddSingleton<BookingStore>();
builder.Services.AddSingleton<TableCatalog>();
builder.Services.AddHostedService<OutboxPublisher>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapOpenApi();
app.MapGet("/health", async (NpgsqlDataSource database, CancellationToken ct) =>
{
    await using var command = database.CreateCommand("SELECT 1");
    await command.ExecuteScalarAsync(ct);
    return Results.Ok();
}).Produces(StatusCodes.Status200OK);
app.MapGet("/tables", async (TableCatalog catalog, HttpContext context, CancellationToken ct) =>
{
    var (tables, cacheHit) = await catalog.Get(ct);
    context.Response.Headers["X-Cache"] = cacheHit ? "HIT" : "MISS";
    return Results.Ok(tables);
}).Produces<RestaurantTable[]>();
app.MapGet("/tables/availability", async (DateTimeOffset startsAt, DateTimeOffset endsAt, int guests,
    BookingStore store, CancellationToken ct) =>
{
    var errors = BookingRequest.Validate(startsAt, endsAt, guests);
    if (errors.Count > 0)
        return Results.ValidationProblem(errors);

    return Results.Ok(await store.GetAvailableTables(startsAt, endsAt, guests, ct));
}).Produces<RestaurantTable[]>().ProducesValidationProblem();
app.MapGet("/reservations/{id:guid}", async (Guid id, BookingStore store, CancellationToken ct) =>
{
    var reservation = await store.Get(id, ct);
    return reservation is null ? Results.NotFound() : Results.Ok(reservation);
}).Produces<Reservation>().Produces(StatusCodes.Status404NotFound);
app.MapPut("/reservations/{id:guid}", async (Guid id, BookingRequest request, BookingStore store, CancellationToken ct) =>
{
    var errors = BookingRequest.Validate(request.StartsAt, request.EndsAt, request.Guests);
    if (id == Guid.Empty)
        errors["id"] = ["Supply a non-empty reservation ID."];
    if (request.TableId == Guid.Empty)
        errors["tableId"] = ["Supply a non-empty table ID."];
    if (errors.Count > 0)
        return Results.ValidationProblem(errors);

    var (outcome, reservation) = await store.Create(id, request, ct);
    return outcome switch
    {
        CreateOutcome.Created => Results.Created($"/reservations/{id}", reservation),
        CreateOutcome.Existing => Results.Ok(reservation),
        CreateOutcome.UnknownTable => Results.Problem(statusCode: 404, detail: "Table not found."),
        CreateOutcome.IdConflict => Results.Problem(statusCode: 409, detail: "Reservation ID already has a different request."),
        CreateOutcome.Overlap => Results.Problem(statusCode: 409, detail: "Table is already reserved during this interval."),
        CreateOutcome.Past => Results.ValidationProblem(new Dictionary<string, string[]> { ["startsAt"] = ["Start must be in the future."] }),
        CreateOutcome.Capacity => Results.ValidationProblem(new Dictionary<string, string[]> { ["guests"] = ["Guest count exceeds table capacity."] }),
        _ => throw new InvalidOperationException($"Unexpected outcome {outcome}.")
    };
}).Produces<Reservation>(StatusCodes.Status201Created).Produces<Reservation>().ProducesValidationProblem()
    .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
app.MapPost("/reservations/{id:guid}/cancel", async (Guid id, BookingStore store, CancellationToken ct) =>
{
    var reservation = await store.Cancel(id, ct);
    return reservation is null ? Results.NotFound() : Results.Ok(reservation);
}).Produces<Reservation>().Produces(StatusCodes.Status404NotFound);
app.Run();
