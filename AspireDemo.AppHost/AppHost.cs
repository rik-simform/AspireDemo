// =============================================================================
//  THE APP HOST -- the single source of truth for your distributed application
// =============================================================================
//
//  Read this file top to bottom and you know the entire topology of the system:
//  what runs, what it depends on, what order things start in, and what "healthy"
//  means for each piece.
//
//  This file is a C# program, not a YAML manifest. That is the central idea of
//  .NET Aspire: your topology is code, so it is refactorable and type-checked.
//
//  The AppHost has two execution modes, and the same code drives both:
//
//    RUN MODE      (`aspire run` / F5)  -> starts everything locally, launches the
//                                          dashboard, injects config into services
//    PUBLISH MODE  (`aspire publish`)   -> emits deployment assets (docker-compose,
//                                          Bicep, Kubernetes) and starts nothing
//
//  Check `builder.ExecutionContext.IsRunMode` / `IsPublishMode` when the two need
//  to differ. There is an example at the bottom of this file.
// =============================================================================

// For Configuration.GetValue<T>() further down. The AppHost's implicit usings cover the
// Aspire.Hosting namespaces but not the configuration binder extensions.
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// -----------------------------------------------------------------------------
// 0. DEPLOYMENT TARGET (publish mode only)
// -----------------------------------------------------------------------------
// Declaring an environment tells `aspire publish` what to generate. With the
// Aspire.Hosting.Docker package referenced, this line makes
//     aspire publish -o ./artifacts
// write a docker-compose.yaml describing every resource below.
//
// Swap this for AddAzureContainerAppEnvironment / AddKubernetesEnvironment to
// target those platforms instead -- nothing else in this file changes. That
// decoupling of "what my app is" from "where it runs" is the point.
builder.AddDockerComposeEnvironment("compose");

// -----------------------------------------------------------------------------
// 1. A CONTAINER DEPENDENCY -- Redis
// -----------------------------------------------------------------------------
// AddRedis does a surprising amount of work for one line. In run mode it:
//   * pulls and starts a Redis container on a free random host port
//   * builds a connection string for it
//   * publishes that connection string to any resource that later says
//     .WithReference(cache), as the env var ConnectionStrings__cache
//   * wires the container's lifecycle, logs, and health into the dashboard
//
// You never hard-code a Redis port or hostname anywhere in this solution. The
// name "cache" is the only contract, and it is the key the client integration
// looks up. Compare AspireDemo.Web/Program.cs: AddRedisOutputCache("cache").
var cache = builder.AddRedis("cache")

    // Dev-time companion tooling. Some hosting integrations can start a management
    // UI next to the resource -- here RedisInsight, so you can browse cached keys
    // straight from the dashboard. Purely a run-mode convenience.
    .WithRedisInsight()

    // Without a volume the container is discarded on shutdown and the cache starts
    // cold every time. A named volume makes the data outlive restarts. This is also
    // how you keep a database's data between debugging sessions.
    .WithDataVolume(name: "aspiredemo-cache-data");

// -----------------------------------------------------------------------------
// 2. THE BACKEND SERVICE -- our book catalog API
// -----------------------------------------------------------------------------
// AddProject<T> registers a .NET project as a resource. `Projects.AspireDemo_ApiService`
// is generated at build time by the Aspire AppHost SDK (see the .csproj comments),
// so a typo here is a compile error rather than a runtime surprise.
//
// "catalog" is the resource name and therefore its service-discovery identity. Any
// other resource can now reach it at the logical address "https+http://catalog".
var catalog = builder.AddProject<Projects.AspireDemo_ApiService>("catalog")

    // HEALTH CHECK vs PROBE -- two different mechanisms, and the distinction is the
    // most confusing thing about health in Aspire.
    //
    // WithHttpHealthCheck is for ASPIRE. It tells the orchestrator to poll this path
    // and use the result to drive the resource's state in the dashboard and,
    // crucially, to decide when a dependent's WaitFor(...) is satisfied.
    .WithHttpHealthCheck("/health")

    // WithHttpProbe is for the DEPLOYMENT PLATFORM. It records a liveness probe in
    // the published manifest, so Kubernetes/ACA get a real livenessProbe instead of
    // you re-declaring it by hand in YAML. It does nothing in run mode.
    //
    //   /alive  -> "is this process responsive at all?"  (cheap, no dependencies)
    //   /health -> "is this ready to serve traffic?"     (checks dependencies too)
    //
    // A liveness probe must never check dependencies. If it did, a blip in Redis
    // would make the platform kill an otherwise healthy process, turning a partial
    // outage into a restart storm. See AspireDemo.ServiceDefaults/Extensions.cs for
    // how the two endpoints are kept separate via health check tags.
    .WithHttpProbe(ProbeType.Liveness, "/alive");

// Scaling note: adding .WithReplicas(3) here would start three instances and hand
// all three addresses to callers for client-side load balancing. It is left off
// because the HealthChecksUI resource below references one endpoint per service.

// -----------------------------------------------------------------------------
// 3. THE FRONTEND SERVICE
// -----------------------------------------------------------------------------
var webFrontend = builder.AddProject<Projects.AspireDemo_Web>("webfrontend")

    // WithReference is the injection half of service discovery. It does NOT open a
    // connection -- it writes configuration into the referencing service:
    //   .WithReference(cache)   -> ConnectionStrings__cache=localhost:54321
    //   .WithReference(catalog) -> services__catalog__https__0=https://localhost:7123
    // The consuming service reads those keys through Aspire's client integrations
    // and never sees a literal address in its own source.
    .WithReference(cache)
    .WithReference(catalog)

    // WaitFor is orchestration ordering, and it is stricter than "has started".
    // The frontend is held back until each dependency reports HEALTHY -- which for
    // `catalog` means the /health endpoint above actually returned 200. This removes
    // the classic startup race where the web app boots first and greets you with
    // connection-refused.
    //
    // Use WaitForCompletion instead for run-to-finish resources such as a database
    // migration job, where you need the process to exit successfully, not stay up.
    .WaitFor(cache)
    .WaitFor(catalog)

    .WithHttpHealthCheck("/health")
    .WithHttpProbe(ProbeType.Liveness, "/alive")

    // By default a resource is only reachable inside the app's private network.
    // This opts the frontend into external ingress when deployed. Note that
    // `catalog` deliberately does NOT get this -- it stays internal, reachable only
    // via service discovery. Your topology encodes your exposure policy.
    .WithExternalHttpEndpoints();

// -----------------------------------------------------------------------------
// 4. A CUSTOM RESOURCE -- the HealthChecksUI dashboard
// -----------------------------------------------------------------------------
// Aspire ships integrations for the common things, but the model is open: anything
// you can express as a container, executable, or project can become a first-class
// resource with its own fluent API.
//
// AddHealthChecksUI is NOT part of Aspire. It is defined in this project, in
// HealthChecksUI/HealthChecksUIResource.cs and HealthChecksUI/HealthChecksUIExtensions.cs.
// Read those two files to learn how to author your own integration -- it is the
// most transferable lesson in this repo.
//
// It runs the community `xabarilcoding/healthchecksui` image, which polls health
// endpoints and renders a dashboard with history. Our custom WithReference overload
// discovers each project's health endpoint and configures the container to watch it,
// with no manual URL wiring on either side.
var healthChecksUI = builder.AddHealthChecksUI("healthchecksui")
    .WithReference(catalog)
    .WithReference(webFrontend)

    // The container serves its dashboard at "/", so that is what we probe.
    .WithHttpProbe(ProbeType.Liveness, "/")

    // Reachable from outside when deployed. In a real system, put authentication in
    // front of this: the detailed health payload enumerates your internal
    // dependencies, which is useful reconnaissance for an attacker.
    .WithExternalHttpEndpoints();

// -----------------------------------------------------------------------------
// 5. RUN MODE vs PUBLISH MODE, AND THE HAZARD OF PINNING A PORT
// -----------------------------------------------------------------------------
// Aspire assigns random free host ports in run mode, and its allocator already skips
// ports the OS has reserved. A dashboard you bookmark is nicer on a stable port, so we
// pin this one -- but pinning opts you out of that protection, and it is the single most
// common reason an Aspire resource silently never starts.
//
// On Windows, Docker Desktop and Hyper-V reserve large TCP blocks. Binding one fails with
// "An attempt was made to access a socket in a way forbidden by its access permissions",
// the resource stays stuck in Starting, and the dashboard just looks empty. Check yours:
//     netsh int ipv4 show excludedportrange protocol=tcp
//
// So the port comes from configuration (AppHost/appsettings.json) rather than a literal.
// A collision is then a config edit, not a code change -- and setting it to 0 or removing
// it hands the choice back to Aspire, which is the safest option of all.
//
// In publish mode the platform's ingress assigns ports, so forcing one there would be wrong.
if (builder.ExecutionContext.IsRunMode)
{
    var dashboardPort = builder.Configuration.GetValue<int?>("HealthChecksUI:HostPort");

    if (dashboardPort is > 0)
    {
        healthChecksUI.WithHostPort(dashboardPort.Value);
    }
}

// Nothing above actually started anything. The fluent calls only built an immutable
// application model. Build() validates that model and Run() executes it -- starting
// resources in run mode, writing deployment artifacts in publish mode.
builder.Build().Run();
