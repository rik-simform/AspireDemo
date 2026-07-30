using System.Diagnostics;
using System.Net.Http.Json;
using Aspire.Hosting;
using Microsoft.Extensions.Logging;

namespace AspireDemo.Tests;

// =============================================================================
//  INTEGRATION TESTING A DISTRIBUTED APPLICATION
// =============================================================================
//
//  DistributedApplicationTestingBuilder starts the real AppHost -- real Redis container,
//  real service discovery, real health checks -- and hands back a handle for talking to
//  any resource by name.
//
//  This is a different kind of test from a unit test with mocks. Mocking your way around
//  a distributed system verifies your assumptions about the wiring; this verifies the
//  wiring itself. The bugs that cause real incidents live in that gap: a missing
//  WithReference, a health check that never goes healthy, a startup order that only
//  works on a fast machine.
//
//  Cost: these are slow (containers must start and become healthy) and they need Docker,
//  hence [RequiresDockerFact]. Keep a handful covering the wiring and unit-test business
//  logic separately.
// =============================================================================

/// <summary>
/// End-to-end tests that start the whole application model.
/// </summary>
public class CatalogAppHostTests
{
    /// <summary>
    /// Generous timeout. Pulling images, starting containers, waiting for health checks,
    /// and cold-start JIT all add up, and CI machines are slower than they look.
    /// </summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The frontend serves its home page only after the catalog API reports healthy,
    /// because of WaitFor(catalog) in AppHost.cs. A 200 here proves the whole startup
    /// chain worked: Redis started, the catalog became healthy, then the frontend booted.
    /// </summary>
    [RequiresDockerFact]
    public async Task WebFrontendServesHomePage()
    {
        await using var app = await StartAppAsync();

        // CreateHttpClient resolves the resource by the name used in AppHost.cs. The test
        // never needs to know which random port was assigned.
        using var httpClient = app.CreateHttpClient("webfrontend");

        // Always wait for healthy before asserting. Without this the test races the app's
        // startup and fails intermittently -- the classic flaky integration test.
        await app.ResourceNotifications
            .WaitForResourceHealthyAsync("webfrontend", CancellationToken.None)
            .WaitAsync(DefaultTimeout);

        using var response = await httpClient.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// The catalog API returns books. Exercises the API in its real configured state
    /// rather than through a test host with substituted services.
    /// </summary>
    [RequiresDockerFact]
    public async Task CatalogApiReturnsBooks()
    {
        await using var app = await StartAppAsync();

        using var httpClient = app.CreateHttpClient("catalog");

        await app.ResourceNotifications
            .WaitForResourceHealthyAsync("catalog", CancellationToken.None)
            .WaitAsync(DefaultTimeout);

        var books = await httpClient.GetFromJsonAsync<BookDto[]>("/books");

        Assert.NotNull(books);
        Assert.NotEmpty(books);
        Assert.Contains(books, book => book.Title == "Release It!");
    }

    /// <summary>
    /// Injecting a fault drives the readiness endpoint to 503 while liveness stays 200.
    /// </summary>
    /// <remarks>
    /// This is the assertion worth copying into your own projects. It pins down the
    /// distinction the rest of this demo argues for: a broken dependency must fail
    /// readiness (stop sending me traffic) without failing liveness (do not restart me,
    /// because restarting cannot fix a dependency).
    ///
    /// Get this wrong and a database blip becomes a cluster-wide restart storm. A test
    /// like this is how you stop it regressing after someone adds a health check with a
    /// convenient-looking "live" tag.
    /// </remarks>
    [RequiresDockerFact]
    public async Task InjectedFaultFailsReadinessButNotLiveness()
    {
        await using var app = await StartAppAsync();

        using var httpClient = app.CreateHttpClient("catalog");

        await app.ResourceNotifications
            .WaitForResourceHealthyAsync("catalog", CancellationToken.None)
            .WaitAsync(DefaultTimeout);

        // Baseline: both endpoints healthy.
        using (var baselineHealth = await httpClient.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.OK, baselineHealth.StatusCode);
        }

        using (var baselineAlive = await httpClient.GetAsync("/alive"))
        {
            Assert.Equal(HttpStatusCode.OK, baselineAlive.StatusCode);
        }

        // Break the backing store.
        using (var faultResponse = await httpClient.PostAsync("/admin/fault?reason=integration+test", null))
        {
            Assert.Equal(HttpStatusCode.OK, faultResponse.StatusCode);
        }

        // ServiceDefaults caches health responses for 10 seconds, so poll rather than
        // asserting immediately -- otherwise we would read the pre-fault cached result.
        // Cached health is a deliberate trade-off (see AddDefaultHealthChecks in
        // ServiceDefaults), and tests have to account for it.
        var readiness = await PollUntilAsync(
            () => httpClient.GetAsync("/health"),
            response => response.StatusCode == HttpStatusCode.ServiceUnavailable,
            timeout: TimeSpan.FromSeconds(45));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness);

        // Liveness must still pass: the process is fine, only its dependency is not.
        // This is what stops a deployment platform from restarting a healthy process.
        using (var alive = await httpClient.GetAsync("/alive"))
        {
            Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        }

        // Clear the fault and confirm recovery, so the assertion is not one-way.
        using (var clearResponse = await httpClient.DeleteAsync("/admin/fault"))
        {
            Assert.Equal(HttpStatusCode.OK, clearResponse.StatusCode);
        }

        var recovered = await PollUntilAsync(
            () => httpClient.GetAsync("/health"),
            response => response.StatusCode == HttpStatusCode.OK,
            timeout: TimeSpan.FromSeconds(45));

        Assert.Equal(HttpStatusCode.OK, recovered);
    }

    /// <summary>
    /// Builds and starts the AppHost defined by <c>Projects.AspireDemo_AppHost</c>.
    /// </summary>
    /// <remarks>
    /// This uses the same generated <c>Projects</c> type the AppHost itself uses, which is
    /// why the test cannot drift out of sync with the real topology: adding a resource to
    /// AppHost.cs changes what this method starts.
    /// </remarks>
    private static async Task<DistributedApplication> StartAppAsync()
    {
        var appHost = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.AspireDemo_AppHost>();

        appHost.Services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Debug);
            logging.AddFilter(appHost.Environment.ApplicationName, LogLevel.Debug);
            logging.AddFilter("Aspire.", LogLevel.Debug);
        });

        appHost.Services.ConfigureHttpClientDefaults(clientBuilder =>
        {
            // Test clients get resilience too, so a container that is briefly slow to
            // accept connections does not fail the run.
            clientBuilder.AddStandardResilienceHandler();
        });

        var app = await appHost.BuildAsync().WaitAsync(DefaultTimeout);
        await app.StartAsync().WaitAsync(DefaultTimeout);

        return app;
    }

    /// <summary>
    /// Repeatedly issues a request until the response satisfies <paramref name="predicate"/>
    /// or the timeout elapses.
    /// </summary>
    /// <returns>The status code of the final response.</returns>
    private static async Task<HttpStatusCode> PollUntilAsync(
        Func<Task<HttpResponseMessage>> request,
        Func<HttpResponseMessage, bool> predicate,
        TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            using var response = await request();

            if (predicate(response) || stopwatch.Elapsed > timeout)
            {
                return response.StatusCode;
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>Mirrors the API's book shape for deserialisation.</summary>
    private record BookDto(int Id, string Title, string Author, int Year, decimal Price, string Genre);
}
