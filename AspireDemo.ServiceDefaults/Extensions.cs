using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

// Extending the framework's own namespace so `builder.AddServiceDefaults()` needs no
// using directive in any service. Same convention the Aspire packages use.
namespace Microsoft.Extensions.Hosting;

// =============================================================================
//  SERVICE DEFAULTS -- the cross-cutting concerns every service shares
// =============================================================================
//
//  The AppHost describes the topology. This project describes what every service does
//  on the inside: emit telemetry, expose health, discover peers, retry failed calls.
//
//  Two calls make up the contract, and services use both:
//
//    builder.AddServiceDefaults()   -- before Build(), registers services
//    app.MapDefaultEndpoints()      -- after Build(), maps /health, /alive, /healthz
//
//  This is generated source in YOUR solution, not a NuGet package. Edit it freely.
//
//  See https://aka.ms/aspire/service-defaults
// =============================================================================

/// <summary>
/// Shared configuration applied by every service in the solution.
/// </summary>
public static class Extensions
{
    /// <summary>Readiness path: are all dependencies usable?</summary>
    private const string HealthEndpointPath = "/health";

    /// <summary>Liveness path: is this process responsive at all?</summary>
    private const string AlivenessEndpointPath = "/alive";

    /// <summary>
    /// Tag marking a health check as safe for the liveness endpoint. Only checks with no
    /// external dependencies belong here -- see the remarks on
    /// <see cref="MapDefaultEndpoints"/>.
    /// </summary>
    private const string LivenessTag = "live";

    /// <summary>
    /// Registers telemetry, health checks, service discovery, and HTTP resilience.
    /// Call before <c>builder.Build()</c>.
    /// </summary>
    public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)
    {
        builder.ConfigureOpenTelemetry();

        builder.AddDefaultHealthChecks();

        // --- SERVICE DISCOVERY ---------------------------------------------------
        // Teaches the HTTP stack to resolve logical names into real addresses. The
        // AppHost's .WithReference(catalog) writes config like
        //     services__catalog__https__0 = https://localhost:7123
        // and this resolver turns a request for "https+http://catalog" into that URL.
        //
        // The "https+http://" scheme means "prefer HTTPS, accept HTTP" -- one address
        // that works both in local development and in a deployed environment where TLS
        // may terminate at the ingress.
        builder.Services.AddServiceDiscovery();

        // --- DEFAULTS FOR EVERY HttpClient --------------------------------------
        // ConfigureHttpClientDefaults applies to every named and typed client, so you
        // cannot forget it on the one client that later causes an incident.
        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Retries with exponential backoff and jitter, a circuit breaker, and both
            // per-attempt and total timeouts. This is why the frontend survives the
            // catalog being restarted, and why the fault-injection demo degrades
            // gracefully instead of throwing.
            //
            // Retries assume idempotency. For non-idempotent POSTs, configure a narrower
            // policy per client rather than relying on this blanket default.
            http.AddStandardResilienceHandler();

            // Lets every client use logical service names as above.
            http.AddServiceDiscovery();
        });

        return builder;
    }

    /// <summary>
    /// Configures OpenTelemetry logging, metrics, and tracing.
    /// </summary>
    public static IHostApplicationBuilder ConfigureOpenTelemetry(this IHostApplicationBuilder builder)
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            // Ship the rendered message as well as the structured fields, so the
            // dashboard can show a readable line and still let you filter on properties.
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation()  // request rate, duration, status codes
                       .AddHttpClientInstrumentation()  // outbound call timings
                       .AddRuntimeInstrumentation()     // GC, thread pool, exceptions

                       // Our own meter from AspireDemo.ApiService/Program.cs. A meter must
                       // be named explicitly or its measurements are silently dropped --
                       // a common and confusing source of "my custom metric is missing".
                       .AddMeter("AspireDemo.Catalog");
            })
            .WithTracing(tracing =>
            {
                if (builder.Environment.IsDevelopment())
                {
                    // Sample everything locally. Production defaults to a lower rate for
                    // cost reasons, but while debugging, a missing trace is worse than an
                    // expensive one.
                    tracing.SetSampler(new AlwaysOnSampler());
                }

                tracing
                    .AddSource(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation(options =>
                        // Health endpoints are polled every few seconds by Aspire, by the
                        // HealthChecksUI container, and by the platform's probes. Left
                        // unfiltered they dominate the trace list and bury real requests.
                        options.Filter = httpContext =>
                            !(httpContext.Request.Path.StartsWithSegments(HealthEndpointPath)
                              || httpContext.Request.Path.StartsWithSegments(AlivenessEndpointPath)))

                    // Instrumenting the client side is what makes traces DISTRIBUTED:
                    // the W3C traceparent header is propagated automatically, so the
                    // frontend's span and the catalog's span join into one trace you can
                    // read end to end in the dashboard.
                    .AddHttpClientInstrumentation();
            });

        builder.AddOpenTelemetryExporters();

        return builder;
    }

    /// <summary>
    /// Enables the OTLP exporter when the AppHost has told us where to send telemetry.
    /// </summary>
    /// <remarks>
    /// The guard is what lets a service run standalone. The AppHost injects
    /// OTEL_EXPORTER_OTLP_ENDPOINT pointing at the dashboard; with no AppHost the
    /// variable is absent, so instrumentation stays on but export is skipped rather than
    /// failing against a dead collector.
    /// </remarks>
    private static IHostApplicationBuilder AddOpenTelemetryExporters(this IHostApplicationBuilder builder)
    {
        var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        if (useOtlpExporter)
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>
    /// Adds the baseline health check plus the timeout and caching policies that protect
    /// the health endpoints from their own polling load.
    /// </summary>
    public static IHostApplicationBuilder AddDefaultHealthChecks(this IHostApplicationBuilder builder)
    {
        var healthChecksConfiguration = builder.Configuration.GetSection("HealthChecks");

        // A health check that hangs is worse than one that fails: pollers pile up waiting.
        // The timeout converts a hang into a fast, actionable failure.
        var healthChecksRequestTimeout =
            healthChecksConfiguration.GetValue<TimeSpan?>("RequestTimeout") ?? TimeSpan.FromSeconds(5);
        builder.Services.AddRequestTimeouts(timeouts =>
            timeouts.AddPolicy("HealthChecks", healthChecksRequestTimeout));

        // Three independent pollers (Aspire, HealthChecksUI, the platform probe) hit these
        // endpoints continuously. Caching briefly means the underlying checks run once per
        // window instead of once per poller, so observability does not become the load.
        var healthChecksExpireAfter =
            healthChecksConfiguration.GetValue<TimeSpan?>("ExpireAfter") ?? TimeSpan.FromSeconds(10);
        builder.Services.AddOutputCache(caching =>
            caching.AddPolicy("HealthChecks", policy => policy.Expire(healthChecksExpireAfter)));

        builder.Services.AddHealthChecks()
            // The baseline liveness check. It reports Healthy unconditionally, which is
            // the point: if the pipeline can execute this delegate and return, the process
            // is alive. Tagged "live" so it appears on /alive as well as /health.
            .AddCheck("self", () => HealthCheckResult.Healthy(), [LivenessTag]);

        return builder;
    }

    /// <summary>
    /// Maps the health endpoints. Call after <c>builder.Build()</c>, and after your own
    /// routes so nothing shadows them.
    /// </summary>
    /// <remarks>
    /// Three endpoints, three audiences:
    ///
    ///   /health  -> readiness. ALL checks must pass. Consumed by Aspire's
    ///               WithHttpHealthCheck and by a platform readiness probe. Failing here
    ///               means "do not send me traffic yet".
    ///
    ///   /alive   -> liveness. Only checks tagged "live" run. Consumed by a platform
    ///               liveness probe. Failing here means "restart me", so it must never
    ///               depend on an external system: a database outage would otherwise
    ///               trigger a restart loop that cannot possibly fix anything.
    ///
    ///   /healthz -> the detailed JSON payload for the HealthChecksUI container. Host
    ///               restricted, because it enumerates internal dependencies by name.
    /// </remarks>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // A route group so the timeout and cache policies are declared once and inherited
        // by every endpoint below.
        var healthChecks = app.MapGroup("");

        healthChecks
            .CacheOutput(policyName: "HealthChecks")
            .WithRequestTimeout(policyName: "HealthChecks");

        // Readiness: every registered check must pass.
        healthChecks.MapHealthChecks(HealthEndpointPath);

        // Liveness: only checks tagged "live".
        healthChecks.MapHealthChecks(AlivenessEndpointPath, new()
        {
            Predicate = registration => registration.Tags.Contains(LivenessTag),
        });

        // --- THE HEALTHCHECKSUI ENDPOINT ----------------------------------------
        // HEALTHCHECKSUI_URLS is injected by our custom hosting integration (see
        // AspireDemo.AppHost/HealthChecksUI/HealthChecksUIExtensions.cs, job 3). Its
        // value is the exact address the dashboard container will call us on.
        //
        // No variable means no dashboard is watching, so we map nothing. The detailed
        // endpoint exists only when something is actually configured to consume it --
        // attack surface that appears on demand rather than by default.
        var healthChecksUrls = app.Configuration["HEALTHCHECKSUI_URLS"];

        if (!string.IsNullOrWhiteSpace(healthChecksUrls))
        {
            var pathToHostsMap = GetPathToHostsMap(healthChecksUrls);

            foreach (var path in pathToHostsMap.Keys)
            {
                healthChecks.MapHealthChecks(path, new()
                {
                    // The richer JSON payload: per-check status, description, duration,
                    // and the data dictionary from CatalogStoreHealthCheck.
                    ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse,
                })
                // Defence in depth. Routing itself rejects requests whose Host header is
                // not one of the addresses we were told about, so the detailed payload is
                // unreachable from a browser on the host even though the port is open.
                // See https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks
                .RequireHost(pathToHostsMap[path]);
            }
        }

        return app;
    }

    /// <summary>
    /// Groups a semicolon-separated list of health check URLs by path, collecting the
    /// authorities allowed to request each one.
    /// </summary>
    /// <remarks>
    /// Given "localhost:12345/healthz;host.docker.internal:12345/healthz" this returns
    /// { "/healthz": ["localhost:12345", "host.docker.internal:12345"] }.
    ///
    /// Multiple authorities for one path is the normal case, not an edge case: the
    /// container and the host machine reach the same service under different names, and
    /// both must be permitted or the dashboard sees 404s.
    /// </remarks>
    private static Dictionary<string, string[]> GetPathToHostsMap(string healthChecksUrls)
    {
        return healthChecksUrls
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(url => new Uri(url, UriKind.Absolute))
            .GroupBy(uri => uri.AbsolutePath, uri => uri.Authority)
            .ToDictionary(group => group.Key, group => group.ToArray());
    }
}
