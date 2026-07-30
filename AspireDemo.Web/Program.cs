using AspireDemo.Web;
using AspireDemo.Web.Components;

// =============================================================================
//  THE FRONTEND -- "webfrontend" in AppHost.cs
// =============================================================================
//
//  Watch for what is missing: not one hostname, port, or connection string appears in
//  this file. Every address arrives as configuration injected by the AppHost, which
//  means the same binary runs locally, in CI, and in production unchanged.
// =============================================================================

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// -----------------------------------------------------------------------------
// DISTRIBUTED OUTPUT CACHING VIA REDIS
// -----------------------------------------------------------------------------
// "cache" is the resource name from AppHost.cs -- the whole contract between the two
// files. This call looks up ConnectionStrings__cache (injected by .WithReference(cache)),
// connects, and registers Redis as the output cache store.
//
// It also registers a Redis health check, OpenTelemetry instrumentation for Redis
// commands, and connection retry policies. That is the value of a client integration
// over calling ConnectionMultiplexer.Connect yourself.
//
// Why distributed rather than in-memory: with .WithReplicas(3) on this frontend, an
// in-memory cache would give each replica its own copy and a user's cache hit rate
// would depend on which instance they landed on. Redis makes the cache shared.
builder.AddRedisOutputCache("cache");

// -----------------------------------------------------------------------------
// A TYPED HttpClient THAT USES SERVICE DISCOVERY
// -----------------------------------------------------------------------------
// "https+http://catalog" is not a real URL. "catalog" is the resource name from
// AppHost.cs, and the service discovery resolver registered in ServiceDefaults rewrites
// it at request time using the services__catalog__* configuration the AppHost injected.
//
// The "https+http" scheme means "prefer HTTPS, fall back to HTTP" -- one address that
// works locally with dev certs and in a deployed environment where TLS terminates at the
// ingress.
//
// This client also inherits the standard resilience handler from ServiceDefaults, so
// transient catalog failures are retried and a sustained outage opens a circuit breaker
// rather than queueing doomed requests.
builder.Services.AddHttpClient<CatalogApiClient>(client =>
{
    client.BaseAddress = new("https+http://catalog");
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();

app.UseAntiforgery();

// Order matters: the output cache middleware must run before endpoint execution to be
// able to short-circuit a request and serve a cached response.
app.UseOutputCache();

app.MapStaticAssets();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Maps /health, /alive, and the host-restricted /healthz.
app.MapDefaultEndpoints();

app.Run();
