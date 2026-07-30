using AspireDemo.AppHost.HealthChecksUI;

// Custom hosting integrations conventionally live in the `Aspire.Hosting` namespace so
// that `builder.AddHealthChecksUI(...)` is available with no extra using directive --
// the same trick the official Aspire.Hosting.* packages use.
namespace Aspire.Hosting;

// =============================================================================
//  AUTHORING A CUSTOM RESOURCE, PART 2 OF 2: the fluent API
// =============================================================================
//
//  Part 1 declared WHAT the resource is. This file declares HOW users configure it.
//  Every Aspire integration follows the same three-part shape:
//
//    Add<Thing>(builder, name)     -- create the resource and register it
//    With<Something>(resource, x)  -- refine one aspect of it
//    <Thing>Defaults               -- named constants instead of magic values
//
//  Two ideas here matter more than the HealthChecksUI specifics:
//
//  1. DEFERRED CONFIGURATION.
//     Endpoint URLs do not exist while this code runs. In run mode ports are assigned
//     later; in publish mode there is no port at all, only a placeholder for the
//     deployment tool to substitute. So you never read an address eagerly. Instead you
//     register a CALLBACK (WithEnvironment(c => ...)) that the orchestrator invokes once
//     addresses are known, and you compose values with ReferenceExpression, which is a
//     template resolved at that later point.
//
//     Getting this wrong is the most common custom-resource bug: reading
//     endpoint.Url directly gives you an exception or an empty string, because you
//     asked too early.
//
//  2. EVENTING.
//     The application model can be edited before startup via lifecycle events, which is
//     how an integration can add an endpoint to somebody else's resource.
// =============================================================================

/// <summary>
/// Extension methods for adding a HealthChecksUI dashboard to the application model.
/// </summary>
public static class HealthChecksUIExtensions
{
    /// <summary>
    /// Env var written into each monitored project telling it which hosts may request its
    /// detailed health payload. Read by MapDefaultEndpoints in ServiceDefaults.
    /// </summary>
    private const string HealthChecksUIUrls = "HEALTHCHECKSUI_URLS";

    /// <summary>
    /// Adds a HealthChecksUI container to the application model.
    /// </summary>
    /// <param name="builder">The distributed application builder.</param>
    /// <param name="name">The resource name, as shown in the Aspire dashboard.</param>
    /// <param name="port">
    /// Optional fixed host port. Leave null to let Aspire pick a free one, which is
    /// almost always what you want.
    /// </param>
    /// <returns>A builder for further configuration.</returns>
    public static IResourceBuilder<HealthChecksUIResource> AddHealthChecksUI(
        this IDistributedApplicationBuilder builder,
        string name,
        int? port = null)
    {
        var resource = new HealthChecksUIResource(name);

        return builder
            // AddResource puts our custom type into the application model. From this
            // point the resource is a peer of anything AddRedis or AddProject creates.
            .AddResource(resource)

            // The generic container builder methods now apply, because
            // HealthChecksUIResource derives from ContainerResource.
            .WithImage(HealthChecksUIDefaults.ContainerImageName, HealthChecksUIDefaults.ContainerImageTag)
            .WithImageRegistry(HealthChecksUIDefaults.ContainerRegistry)
            .WithEnvironment(HealthChecksUIResource.KnownEnvVars.UiPath, "/")

            // targetPort is the port INSIDE the container (fixed by the image author).
            // port is the port on YOUR machine (null => Aspire picks a free one).
            // Keeping these separate is what lets you run many containers that all
            // listen on :80 internally without collisions.
            .WithHttpEndpoint(port: port, targetPort: HealthChecksUIDefaults.ContainerPort);
    }

    /// <summary>
    /// Pins the host port the dashboard is exposed on.
    /// </summary>
    /// <param name="builder">The resource builder.</param>
    /// <param name="hostPort">The host port to bind.</param>
    /// <returns>The resource builder.</returns>
    /// <remarks>
    /// Reaches back into the endpoint created by <see cref="AddHealthChecksUI"/> and
    /// mutates it. Endpoints are addressed by name ("http" is the default assigned by
    /// WithHttpEndpoint), which is what makes later refinement like this possible.
    /// </remarks>
    public static IResourceBuilder<HealthChecksUIResource> WithHostPort(
        this IResourceBuilder<HealthChecksUIResource> builder,
        int hostPort)
    {
        return builder.WithEndpoint("http", endpoint => endpoint.Port = hostPort);
    }

    /// <summary>
    /// Registers a project for the dashboard to monitor.
    /// </summary>
    /// <param name="builder">The HealthChecksUI resource builder.</param>
    /// <param name="project">The project to monitor.</param>
    /// <param name="endpointName">
    /// The name of the HTTP endpoint the project serves detailed health data from. It is
    /// created automatically if the project does not already define it.
    /// </param>
    /// <param name="probePath">The request path serving detailed health data.</param>
    /// <returns>The resource builder, for chaining.</returns>
    /// <remarks>
    /// This single method does three separate jobs, and the split is the interesting part:
    /// it configures the container, it configures the project, and it edits the
    /// application model itself. A custom integration is allowed to wire both ends of a
    /// relationship, which is precisely why the call site in AppHost.cs is one line.
    /// </remarks>
    public static IResourceBuilder<HealthChecksUIResource> WithReference(
        this IResourceBuilder<HealthChecksUIResource> builder,
        IResourceBuilder<ProjectResource> project,
        string endpointName = HealthChecksUIDefaults.EndpointName,
        string probePath = HealthChecksUIDefaults.ProbePath)
    {
        // Claim an index now, at configuration time, so each referenced project gets a
        // distinct slot in the container's indexed env var list. The callbacks below
        // close over this local -- they must not re-read the mutable property later,
        // because by then it will have advanced past this project's slot.
        var index = builder.Resource.ProjectConfigIndex++;
        probePath = probePath.TrimStart('/');

        // --- JOB 1: tell the container where to poll -----------------------------
        // The callback form of WithEnvironment defers until the orchestrator has
        // resolved addresses. ReferenceExpression.Create builds an interpolated
        // template: in run mode it becomes a real localhost URL, in publish mode a
        // placeholder the deployment tool substitutes. Ordinary string interpolation
        // would bake in a value that does not exist yet.
        builder.WithEnvironment(context =>
        {
            var healthChecksEndpoint = project.GetEndpoint(endpointName);

            context.EnvironmentVariables[HealthChecksUIResource.KnownEnvVars.GetHealthCheckNameKey(index)]
                = project.Resource.Name;

            context.EnvironmentVariables[HealthChecksUIResource.KnownEnvVars.GetHealthCheckUriKey(index)]
                = ReferenceExpression.Create($"{healthChecksEndpoint}/{probePath}");
        });

        // --- JOB 2: make sure the endpoint being polled actually exists -----------
        // We are modifying a resource we do not own. BeforeStartEvent fires after the
        // whole AppHost file has executed but before anything launches, which is the
        // only safe window: doing it inline could run before the user's own
        // WithHttpEndpoint call, and we would add a duplicate.
        //
        // This is also why the check is `if (!...Exists)` -- the project is allowed to
        // declare the endpoint itself, and then we defer to it.
        builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((@event, cancellationToken) =>
        {
            if (!project.GetEndpoint(endpointName).Exists)
            {
                project.WithHttpEndpoint(
                    name: endpointName,
                    // Run mode: let Aspire pick a free host port. Publish mode: use a
                    // fixed container port, since inside a container network there is
                    // nothing to collide with.
                    targetPort: builder.ApplicationBuilder.ExecutionContext.IsRunMode ? null : 8081);
            }

            return Task.CompletedTask;
        });

        // --- JOB 3: tell the project who is allowed to ask -----------------------
        // The detailed payload lists every dependency by name, so it should not be
        // openly readable. We pass the project the exact address the dashboard will
        // call it on, and MapDefaultEndpoints turns that into a RequireHost constraint.
        //
        // Note the second argument to GetEndpoint: we want the address as seen from
        // INSIDE the container network, not from the developer's machine. The container
        // and the host reach the same service by different names, and asking for the
        // wrong one produces a host-restriction that never matches -- 404s that look
        // like a routing bug.
        project.WithEnvironment(context =>
        {
            var healthChecksEndpoint = project.GetEndpoint(
                endpointName,
                KnownNetworkIdentifiers.DefaultAspireContainerNetwork);

            context.EnvironmentVariables[HealthChecksUIUrls] =
                ReferenceExpression.Create($"{healthChecksEndpoint}/{probePath}");
        });

        return builder;
    }
}
