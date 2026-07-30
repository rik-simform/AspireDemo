using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AspireDemo.ApiService;

// =============================================================================
//  A CUSTOM HEALTH CHECK
// =============================================================================
//
//  IHealthCheck is plain ASP.NET Core, not Aspire. But it is where Aspire's
//  orchestration hooks in, so it is worth understanding what each result means to
//  everything downstream:
//
//    Healthy   -> resource is green; WaitFor(...) is satisfied and dependents start
//    Degraded  -> still serving, but something is wrong. Counts as PASSING for
//                 readiness (HTTP 200), so it will NOT block WaitFor or cause a
//                 platform restart. Use it for "slow but working".
//    Unhealthy -> readiness fails (HTTP 503). Dependents waiting on this resource
//                 stay blocked, and a deployment platform pulls it out of rotation.
//
//  The Degraded/Unhealthy distinction is the one people get wrong. Reporting
//  Unhealthy for a non-fatal problem (a slow cache, a warning threshold) causes real
//  outages, because the platform reacts by removing capacity you still needed.
// =============================================================================

/// <summary>
/// Reports on the catalog's backing store, and demonstrates all three health states.
/// </summary>
/// <param name="store">The store to interrogate.</param>
public sealed class CatalogStoreHealthCheck(CatalogStore store) : IHealthCheck
{
    /// <summary>Latency above which the store is considered degraded but usable.</summary>
    private static readonly TimeSpan DegradedLatencyThreshold = TimeSpan.FromMilliseconds(500);

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        // The data dictionary is surfaced in the HealthChecksUI dashboard and in the
        // detailed /healthz payload. This is the payload that must not be public: it
        // names your internal dependencies and their state, which is a useful map for
        // anyone probing the system. Hence the RequireHost restriction applied in
        // ServiceDefaults/Extensions.cs.
        var data = new Dictionary<string, object>
        {
            ["store"] = "in-memory",
            ["simulatedLatencyMs"] = store.SimulatedLatency.TotalMilliseconds,
        };

        if (!store.CanReach())
        {
            // Fault injection is active. Unhealthy is correct here: reads genuinely
            // throw, so the service cannot serve its purpose.
            return Task.FromResult(HealthCheckResult.Unhealthy(
                description: $"Catalog store unreachable: {store.ForcedFailure}",
                data: data));
        }

        if (store.SimulatedLatency > DegradedLatencyThreshold)
        {
            // Slow but functional. Degraded keeps the service in rotation (still HTTP
            // 200) while making the problem visible on the dashboards.
            return Task.FromResult(HealthCheckResult.Degraded(
                description: $"Catalog store is slow ({store.SimulatedLatency.TotalMilliseconds:N0} ms).",
                data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            description: "Catalog store responding normally.",
            data: data));
    }
}
