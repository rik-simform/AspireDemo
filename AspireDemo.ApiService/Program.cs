using System.Diagnostics.Metrics;
using AspireDemo.ApiService;
using Microsoft.Extensions.Diagnostics.HealthChecks;

// =============================================================================
//  THE CATALOG API -- "catalog" in AppHost.cs
// =============================================================================
//
//  An ordinary ASP.NET Core minimal API. The only Aspire-specific lines are
//  AddServiceDefaults() and MapDefaultEndpoints().
//
//  This service never learns its own URL, and never learns Redis's. The AppHost
//  injects addresses as environment variables; configuration binding does the rest.
// =============================================================================

var builder = WebApplication.CreateBuilder(args);

// One call wires up OpenTelemetry, health checks, service discovery, and HTTP
// resilience. See AspireDemo.ServiceDefaults/Extensions.cs -- it is ordinary code you
// own and are expected to edit, not a sealed framework call.
builder.AddServiceDefaults();

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

// Singleton so the fault-injection switch persists across requests.
builder.Services.AddSingleton<CatalogStore>();

// -----------------------------------------------------------------------------
// REGISTERING A HEALTH CHECK
// -----------------------------------------------------------------------------
// AddServiceDefaults already added a "self" check tagged "live". We add a second one
// for the backing store, and the TAGS decide which endpoint it appears on:
//
//   no "live" tag  -> included in /health (readiness) only
//   "live" tag     -> included in /alive (liveness) as well
//
// This check is deliberately NOT tagged "live". Liveness answers "is this process
// broken beyond recovery, restart it" -- and restarting the process would not fix an
// unreachable data store. Tagging a dependency check as "live" is how you get a
// crash-loop during a database blip.
builder.Services.AddHealthChecks()
    .AddCheck<CatalogStoreHealthCheck>(
        name: "catalog-store",
        failureStatus: HealthStatus.Unhealthy,
        tags: ["catalog", "data"]);

// -----------------------------------------------------------------------------
// A CUSTOM METRIC
// -----------------------------------------------------------------------------
// System.Diagnostics.Metrics is the standard .NET metrics API. Because ServiceDefaults
// turns on OpenTelemetry metrics export, anything counted here reaches the dashboard's
// Metrics tab with no exporter code of your own. Aspire is the destination, not the API.
var meter = new Meter("AspireDemo.Catalog");
var booksServed = meter.CreateCounter<long>(
    "catalog.books.served",
    unit: "{book}",
    description: "Number of book records returned to callers.");

var app = builder.Build();

app.UseExceptionHandler();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/", () => Results.Ok(new
{
    service = "AspireDemo Catalog API",
    endpoints = new[] { "/books", "/books/{id}", "/admin/fault", "/admin/latency", "/health", "/alive" },
}));

// -----------------------------------------------------------------------------
// THE ACTUAL API
// -----------------------------------------------------------------------------
app.MapGet("/books", async (CatalogStore store, ILogger<Program> logger, CancellationToken ct) =>
{
    var books = await store.GetBooksAsync(ct);

    // Structured logging, not string concatenation. The named {BookCount} placeholder is
    // captured as a queryable field, so the dashboard's Structured Logs tab can filter on
    // it. The entry is also stamped with the current trace id automatically, which is what
    // lets you jump from a log line to the distributed trace that produced it.
    logger.LogInformation("Served {BookCount} books from the catalog.", books.Count);

    booksServed.Add(books.Count);

    return Results.Ok(books);
})
.WithName("GetBooks");

app.MapGet("/books/{id:int}", async (int id, CatalogStore store, CancellationToken ct) =>
{
    var books = await store.GetBooksAsync(ct);
    var book = books.FirstOrDefault(b => b.Id == id);

    return book is null ? Results.NotFound() : Results.Ok(book);
})
.WithName("GetBookById");

// -----------------------------------------------------------------------------
// FAULT INJECTION -- the point of the demo
// -----------------------------------------------------------------------------
// These endpoints let you break the service on purpose and watch the consequences
// ripple outward. With the app running, and <port> taken from the `catalog` resource
// in the Aspire dashboard:
//
//   1. curl -X POST "http://localhost:<port>/admin/fault?reason=disk+full"
//        -> the catalog-store check reports Unhealthy
//        -> the Aspire dashboard turns the `catalog` resource red
//        -> HealthChecksUI (http://localhost:7230) shows the failure and its reason
//        -> the frontend's /catalog page degrades to an error message instead of
//           crashing, because ServiceDefaults gave its HttpClient a resilience handler
//
//   2. curl -X DELETE "http://localhost:<port>/admin/fault"       (recover)
//
//   3. curl -X POST "http://localhost:<port>/admin/latency?ms=800"
//        -> the check reports Degraded: amber, still serving traffic, WaitFor still
//           satisfied. Contrast that with step 1, where dependents would be blocked.
//
// Obviously do not ship unauthenticated admin endpoints. They exist here so the failure
// modes are reproducible on demand.
app.MapPost("/admin/fault", (CatalogStore store, ILogger<Program> logger, string? reason) =>
{
    store.ForcedFailure = string.IsNullOrWhiteSpace(reason) ? "injected fault" : reason;
    logger.LogWarning("Fault injected into catalog store: {Reason}", store.ForcedFailure);

    return Results.Ok(new { faulted = true, reason = store.ForcedFailure });
});

app.MapDelete("/admin/fault", (CatalogStore store, ILogger<Program> logger) =>
{
    store.ForcedFailure = null;
    logger.LogInformation("Catalog store fault cleared.");

    return Results.Ok(new { faulted = false });
});

app.MapPost("/admin/latency", (CatalogStore store, int ms) =>
{
    store.SimulatedLatency = TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, 5_000));

    return Results.Ok(new { simulatedLatencyMs = store.SimulatedLatency.TotalMilliseconds });
});

// Maps /health, /alive, and the host-restricted /healthz that HealthChecksUI polls.
// Call this AFTER your own routes so nothing can shadow it.
app.MapDefaultEndpoints();

app.Run();
