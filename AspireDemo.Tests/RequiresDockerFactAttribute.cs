using System.Diagnostics;

namespace AspireDemo.Tests;

/// <summary>
/// A <see cref="FactAttribute"/> that skips the test when no container runtime is
/// reachable.
/// </summary>
/// <remarks>
/// Aspire integration tests start real containers (here Redis and the HealthChecksUI
/// image), so they cannot pass without a container runtime. Skipping is better than
/// either failing (a red suite that says nothing about your code) or returning early
/// inside the test body (a green suite that silently verified nothing).
///
/// xUnit v2 has no runtime <c>Assert.Skip</c>. The supported way to skip conditionally is
/// to set <see cref="FactAttribute.Skip"/> from a derived attribute's constructor, which
/// is what this does. xUnit v3 adds <c>Assert.Skip</c> if you upgrade.
/// </remarks>
public sealed class RequiresDockerFactAttribute : FactAttribute
{
    /// <summary>
    /// Cached probe result. <see cref="Lazy{T}"/> because attributes are constructed once
    /// per test method and shelling out per test would add seconds to the run.
    /// </summary>
    private static readonly Lazy<bool> ContainerRuntimeAvailable = new(DetectContainerRuntime);

    /// <summary>
    /// Initialises the attribute, marking the test skipped if no runtime is available.
    /// </summary>
    public RequiresDockerFactAttribute()
    {
        if (!ContainerRuntimeAvailable.Value)
        {
            Skip = "Requires a running container runtime (start Docker Desktop or Podman).";
        }
    }

    /// <summary>
    /// Probes for a container runtime whose daemon is actually running.
    /// </summary>
    /// <remarks>
    /// Uses `docker info` rather than `docker --version`: the version command succeeds
    /// even when Docker Desktop is installed but stopped, which would let the test proceed
    /// and then fail confusingly on container startup.
    /// </remarks>
    private static bool DetectContainerRuntime()
    {
        foreach (var executable in (string[])["docker", "podman"])
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(executable, "info")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });

                if (process is null)
                {
                    continue;
                }

                if (process.WaitForExit(TimeSpan.FromSeconds(20)) && process.ExitCode == 0)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Executable not on PATH. Try the next candidate.
            }
        }

        return false;
    }
}
