namespace AspireDemo.ApiService;

/// <summary>A book in the catalog.</summary>
public record Book(int Id, string Title, string Author, int Year, decimal Price, string Genre);

/// <summary>
/// A stand-in for a real data store, backed by an in-memory list.
/// </summary>
/// <remarks>
/// Deliberately fake. Swapping this for Postgres would mean adding
/// <c>builder.AddPostgres("db")</c> in the AppHost and <c>builder.AddNpgsqlDbContext</c>
/// here -- but that would put EF Core plumbing between you and the Aspire concepts this
/// demo is about. The interesting part is <see cref="SimulatedLatency"/> and
/// <see cref="ForcedFailure"/> below.
/// </remarks>
public sealed class CatalogStore
{
    private static readonly Book[] Books =
    [
        new(1, "The Pragmatic Programmer",           "Hunt & Thomas",       1999, 42.50m, "Craft"),
        new(2, "Designing Data-Intensive Applications", "Martin Kleppmann", 2017, 55.00m, "Distributed Systems"),
        new(3, "Release It!",                        "Michael Nygard",      2018, 39.95m, "Operations"),
        new(4, "Domain-Driven Design",               "Eric Evans",          2003, 61.00m, "Architecture"),
        new(5, "Site Reliability Engineering",       "Beyer et al.",        2016, 48.75m, "Operations"),
        new(6, "Accelerate",                         "Forsgren et al.",     2018, 31.20m, "Delivery"),
        new(7, "The Phoenix Project",                "Kim et al.",          2013, 27.99m, "Delivery"),
        new(8, "Building Microservices",             "Sam Newman",          2021, 52.40m, "Architecture"),
    ];

    /// <summary>
    /// Artificial delay applied to every read, so the OpenTelemetry traces in the Aspire
    /// dashboard have a visible duration instead of collapsing to 0 ms.
    /// </summary>
    public TimeSpan SimulatedLatency { get; set; } = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// When set, reads throw and the store's health check reports Unhealthy.
    /// </summary>
    /// <remarks>
    /// This is the demo's fault-injection switch, toggled through the /admin endpoints in
    /// Program.cs. Flipping it is how you watch a failure propagate through the Aspire
    /// dashboard, the HealthChecksUI dashboard, and the frontend all at once.
    /// </remarks>
    public string? ForcedFailure { get; set; }

    /// <summary>Reads the catalog, honouring the simulated latency and failure switch.</summary>
    /// <exception cref="InvalidOperationException">Thrown when <see cref="ForcedFailure"/> is set.</exception>
    public async Task<IReadOnlyList<Book>> GetBooksAsync(CancellationToken cancellationToken = default)
    {
        await Task.Delay(SimulatedLatency, cancellationToken);

        if (ForcedFailure is { } reason)
        {
            throw new InvalidOperationException($"Catalog store is unavailable: {reason}");
        }

        return Books;
    }

    /// <summary>
    /// A cheap connectivity check for the health endpoint -- it must not do real work.
    /// </summary>
    /// <remarks>
    /// Health checks are polled every few seconds by Aspire, by the HealthChecksUI
    /// container, and (once deployed) by the platform's readiness probe. A health check
    /// that runs an expensive query becomes its own source of load, and under stress the
    /// check times out, the service is marked unhealthy, and traffic shifts elsewhere --
    /// a self-inflicted outage. Check reachability, not correctness.
    /// </remarks>
    public bool CanReach() => ForcedFailure is null;
}
