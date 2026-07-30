namespace AspireDemo.AppHost.HealthChecksUI;

// =============================================================================
//  AUTHORING A CUSTOM RESOURCE, PART 1 OF 2: the resource type
// =============================================================================
//
//  A "resource" is Aspire's word for one thing in your application model. Aspire
//  ships a handful of base types you derive from:
//
//    ContainerResource   -- runs a container image        (this file)
//    ProjectResource     -- runs a .NET project           (AddProject<T>)
//    ExecutableResource  -- runs an arbitrary process     (e.g. npm, a Python script)
//    ParameterResource   -- a config value or secret
//
//  On top of the base type you opt into capabilities via marker interfaces. The
//  orchestrator inspects those interfaces to decide what wiring a resource gets:
//
//    IResourceWithServiceDiscovery  -- other resources may .WithReference(this)
//    IResourceWithConnectionString  -- this resource hands out a connection string
//    IResourceWithEnvironment       -- environment variables can be injected
//    IResourceWithArgs              -- command-line arguments can be injected
//
//  That is the whole extensibility contract. A custom resource is a plain class,
//  not a plugin: no registration, no attributes, no manifest to update.
// =============================================================================

/// <summary>
/// A container resource for the community HealthChecksUI dashboard image, which polls
/// health endpoints and renders their status and history.
/// See https://github.com/Xabaril/AspNetCore.Diagnostics.HealthChecks
/// </summary>
/// <param name="name">
/// The resource name. This becomes the identity shown in the Aspire dashboard and the
/// name other resources use for service discovery.
/// </param>
public class HealthChecksUIResource(string name)
    : ContainerResource(name), IResourceWithServiceDiscovery
{
    /// <summary>
    /// Tracks how many projects have been registered so far, because the container is
    /// configured through a numerically indexed list of environment variables rather
    /// than a single value. Each call to WithReference(project) consumes the next index.
    /// </summary>
    /// <remarks>
    /// State lives on the resource rather than in the extension method because the
    /// application model is built up across many separate fluent calls, and each of
    /// those calls needs to agree on where the previous one left off.
    /// </remarks>
    internal int ProjectConfigIndex { get; set; }

    /// <summary>
    /// The environment variables the HealthChecksUI container understands.
    /// </summary>
    /// <remarks>
    /// This is the awkward but unavoidable part of wrapping someone else's container:
    /// you have to encode their configuration contract. Doing it once here, in named
    /// constants, is what lets AppHost.cs stay declarative -- the ugliness is contained
    /// rather than smeared across every consumer.
    ///
    /// Keys are from
    /// https://github.com/Xabaril/AspNetCore.Diagnostics.HealthChecks/blob/master/doc/ui-docker.md
    /// </remarks>
    public static class KnownEnvVars
    {
        /// <summary>The base path the dashboard is served from.</summary>
        public const string UiPath = "ui_path";

        /// <summary>
        /// The config section listing the endpoints to poll. The double underscore is
        /// .NET's convention for nesting in environment variables, so this maps to the
        /// JSON path HealthChecksUI:HealthChecks.
        /// </summary>
        public const string HealthChecksConfigSection = "HealthChecksUI__HealthChecks";

        /// <summary>The display name of a monitored endpoint.</summary>
        public const string HealthCheckName = "Name";

        /// <summary>The absolute URI of a monitored endpoint.</summary>
        public const string HealthCheckUri = "Uri";

        /// <summary>
        /// Builds the env var name that sets the display name of the check at
        /// <paramref name="index"/>, e.g. HealthChecksUI__HealthChecks__0__Name.
        /// </summary>
        internal static string GetHealthCheckNameKey(int index) =>
            $"{HealthChecksConfigSection}__{index}__{HealthCheckName}";

        /// <summary>
        /// Builds the env var name that sets the URI of the check at
        /// <paramref name="index"/>, e.g. HealthChecksUI__HealthChecks__0__Uri.
        /// </summary>
        internal static string GetHealthCheckUriKey(int index) =>
            $"{HealthChecksConfigSection}__{index}__{HealthCheckUri}";
    }
}

/// <summary>
/// Default values for <see cref="HealthChecksUIResource"/>.
/// </summary>
/// <remarks>
/// Pinning the image tag rather than using "latest" is deliberate: an orchestration
/// file that silently changes behaviour when a remote tag moves is not reproducible.
/// </remarks>
public static class HealthChecksUIDefaults
{
    /// <summary>The registry to pull the dashboard image from.</summary>
    public const string ContainerRegistry = "docker.io";

    /// <summary>The dashboard image name.</summary>
    public const string ContainerImageName = "xabarilcoding/healthchecksui";

    /// <summary>The pinned image tag.</summary>
    public const string ContainerImageTag = "5.0.0";

    /// <summary>The port the dashboard listens on inside the container.</summary>
    public const int ContainerPort = 80;

    /// <summary>
    /// The request path monitored projects serve detailed health JSON from.
    /// </summary>
    /// <remarks>
    /// Deliberately not "/health". The dashboard needs a richer payload than the plain
    /// text "Healthy" that /health returns, so services expose a third endpoint just
    /// for it -- one whose response enumerates every dependency by name and is
    /// therefore host-restricted. See AspireDemo.ServiceDefaults/Extensions.cs.
    /// </remarks>
    public const string ProbePath = "/healthz";

    /// <summary>
    /// The name of the dedicated HTTP endpoint added to monitored projects.
    /// </summary>
    /// <remarks>
    /// A separate named endpoint, not the project's main one. That is what makes it
    /// possible to keep detailed health data off the public interface entirely.
    /// </remarks>
    public const string EndpointName = "healthchecks";
}
