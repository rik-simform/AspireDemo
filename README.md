# .NET Aspire concepts demo

A hands-on demo built to teach the concepts behind a .NET Aspire project, modelled on the
official [health-checks-ui sample](https://github.com/microsoft/aspire-samples/tree/main/samples/health-checks-ui).

The code is the documentation. Every file carries comments explaining not just *what* a
line does but *why* Aspire works that way and what breaks when you get it wrong. Read the
files in the order given under [Reading order](#reading-order).

Built against **.NET 10** and **Aspire 13.4.6**.

---

## What it is

A book catalog: a Blazor frontend, a minimal-API backend, Redis, and a health dashboard.
The domain is deliberately trivial so nothing distracts from the orchestration.

```
                    ┌─────────────────────────────┐
                    │   AppHost (orchestrator)    │
                    │  declares the topology,     │
                    │  injects all configuration  │
                    └─────────────────────────────┘
                                  │
        ┌──────────────────┬──────┴───────┬───────────────────┐
        ▼                  ▼              ▼                   ▼
  ┌───────────┐     ┌────────────┐  ┌──────────┐    ┌──────────────────┐
  │   cache   │◀────│webfrontend │─▶│ catalog  │◀───│  healthchecksui  │
  │  (Redis)  │     │  (Blazor)  │  │  (API)   │    │ (custom resource)│
  └───────────┘     └────────────┘  └──────────┘    └──────────────────┘
   output cache      service discovery   health      polls /healthz on
                     + resilience        checks      both .NET services
```

| Resource | Kind | Concepts it demonstrates |
|---|---|---|
| `cache` | Redis container | Hosting integration, connection-string injection, data volumes, dev-time tooling (RedisInsight) |
| `catalog` | .NET project | Custom health checks, the three health states, fault injection, custom metrics |
| `webfrontend` | .NET project | Service discovery, typed `HttpClient`, resilience, distributed output caching |
| `healthchecksui` | Custom container | Authoring your own hosting integration from scratch |

---

## Prerequisites

- **.NET 10 SDK** — `dotnet --version` should report 10.x
- **A container runtime** — Docker Desktop or Podman, and it must be *running*.
  `cache`, `healthchecksui`, and RedisInsight are containers.
- **The Aspire CLI** (optional but recommended):

```bash
dotnet tool install --global Aspire.Cli --version 13.4.6
```

---

## Running it

Start Docker Desktop, then:

```bash
dotnet run --project AspireDemo.AppHost
```

The **Aspire dashboard** opens at <http://localhost:15251>. That dashboard is the payoff —
logs, distributed traces, and metrics across every resource with no per-service setup.
The console prints a login URL with a token; use that link.

| What | Where |
|---|---|
| Aspire dashboard | <http://localhost:15251> (login URL with token printed on startup) |
| Frontend | <http://localhost:15420> |
| Catalog API | <http://localhost:15410/books> |
| HealthChecksUI | <http://localhost:17430> |

First run pulls the Redis, RedisInsight, and HealthChecksUI images, so give it a few
minutes. `webfrontend` comes up **last** by design — see
[Be patient on first run](#be-patient-on-first-run).

### Why the default profile is HTTP

The `http` launch profile is deliberately first, so `dotnet run` works with no setup.

The `https` profile requires a **trusted** ASP.NET Core developer certificate, because the
dashboard reaches its resource service over gRPC/TLS and validates the chain. When that
fails, `DashboardClient.ConnectAndWatchAsync` throws and takes the whole page down: the URL
loads but renders **completely blank**. That is a confusing failure to debug, so it is not
the out-of-the-box experience here.

To use HTTPS, fix the certificate once and then pass the profile:

```bash
dotnet dev-certs https --clean
```

```bash
dotnet dev-certs https --trust
```

```bash
dotnet run --project AspireDemo.AppHost --launch-profile https
```

`--clean` first matters: with several stale `localhost` certs, Kestrel can bind an
untrusted one even though a trusted one also exists. Verify with
`dotnet dev-certs https --check --trust`.

### Using the Aspire CLI

`aspire run` picks the first launch profile, so it also uses HTTP by default:

```bash
aspire run
```

---

## Things to try

These are the exercises that make the concepts stick. Take `<port>` for the `catalog`
resource from the Aspire dashboard.

### 1. See a distributed trace assemble itself

Open the frontend's **Catalog** page, then the dashboard's **Traces** tab. One trace spans
both services, with a `webfrontend` span and a nested `catalog` span.

Nobody wrote correlation code. The W3C `traceparent` header was propagated by the
`HttpClient` instrumentation that `ServiceDefaults` switched on.

### 2. Watch a distributed cache work

Reload the Catalog page within 10 seconds. The rendered-at timestamp does not move and no
new trace appears — the response came from Redis, not from the catalog API.

### 3. Break a service and watch it propagate

```bash
curl -X POST "http://localhost:<port>/admin/fault?reason=disk+full"
```

Four things happen at once:

- the `catalog-store` health check reports **Unhealthy**
- the Aspire dashboard turns the `catalog` resource red
- HealthChecksUI at <http://localhost:7230> shows the failure *and its reason*
- the Catalog page degrades to an error message instead of throwing, because
  `ServiceDefaults` gave its `HttpClient` a resilience pipeline

Recover:

```bash
curl -X DELETE "http://localhost:<port>/admin/fault"
```

### 4. The distinction that prevents outages

Make the service *slow* rather than *broken*:

```bash
curl -X POST "http://localhost:<port>/admin/latency?ms=800"
```

Now the check reports **Degraded** — amber, still returning HTTP 200, still serving
traffic, and `WaitFor` is still satisfied.

That difference is the single most consequential thing in this repo. Reporting `Unhealthy`
for a non-fatal problem tells your platform to pull capacity or restart processes, turning
a partial degradation into a real outage. `AspireDemo.Tests` pins this behaviour down so
it cannot regress.

### 5. Publish deployment assets

```bash
aspire publish -o ./artifacts
```

Writes a `docker-compose.yaml` from the same `AppHost.cs` that runs locally. Swap
`AddDockerComposeEnvironment` for `AddAzureContainerAppEnvironment` or
`AddKubernetesEnvironment` and you target those instead, without touching a service.

---

## Reading order

The files are written to be read in this sequence.

| # | File | What you learn |
|---|---|---|
| 1 | [`AspireDemo.AppHost/AppHost.cs`](AspireDemo.AppHost/AppHost.cs) | The whole topology in one file. Health checks vs probes, `WithReference` vs `WaitFor`, run vs publish mode. **Start here.** |
| 2 | [`AspireDemo.ServiceDefaults/Extensions.cs`](AspireDemo.ServiceDefaults/Extensions.cs) | What every service gets for free: OpenTelemetry, service discovery, resilience, the three health endpoints. |
| 3 | [`AspireDemo.ApiService/Program.cs`](AspireDemo.ApiService/Program.cs) | A service from the inside. Health check tags and why they matter. |
| 4 | [`AspireDemo.ApiService/CatalogStoreHealthCheck.cs`](AspireDemo.ApiService/CatalogStoreHealthCheck.cs) | Healthy / Degraded / Unhealthy, and the consequences of each. |
| 5 | [`AspireDemo.Web/Program.cs`](AspireDemo.Web/Program.cs) | Consuming a service by logical name; Redis output caching. |
| 6 | [`AspireDemo.AppHost/HealthChecksUI/`](AspireDemo.AppHost/HealthChecksUI/) | **Authoring your own integration** — deferred configuration, `ReferenceExpression`, lifecycle events. The most transferable file pair here. |
| 7 | [`AspireDemo.Tests/CatalogAppHostTests.cs`](AspireDemo.Tests/CatalogAppHostTests.cs) | Integration-testing a real topology, containers and all. |

---

## The ideas worth taking away

**Topology is code.** `AppHost.cs` is the only place the shape of the system is
described. It is type-checked, refactorable, and diffable — not YAML that drifts.

**Configuration flows one way.** The AppHost knows about services; services never know
about the AppHost. Addresses and connection strings arrive as environment variables, so
services stay ordinary ASP.NET Core apps that also run standalone. That is what keeps
Aspire from being a framework you get locked into.

**Names are the contract.** `"cache"` and `"catalog"` are the entire interface between the
AppHost and the services. No ports, no hostnames, no connection strings in any service.

**Hosting vs client integrations.** `Aspire.Hosting.Redis` *starts* Redis in the AppHost;
`Aspire.StackExchange.Redis.OutputCaching` *connects* to it from a service. Both are
needed, at opposite ends of the wire.

**Aspire is not a runtime dependency.** Services emit standard OTLP telemetry and standard
ASP.NET Core health endpoints. The dashboard is just an OTLP receiver. Point
`OTEL_EXPORTER_OTLP_ENDPOINT` at Grafana or Datadog in production and nothing else changes.

**Health has three states and two audiences.** `/health` is readiness ("send me traffic")
and `/alive` is liveness ("restart me"). Liveness must never check a dependency —
restarting your process cannot fix someone else's database.

---

## Differences from the official sample

This is not a copy. Notable changes, and why:

- **Book catalog instead of weather**, so the demo has a shape of its own.
- **Fault injection** (`/admin/fault`, `/admin/latency`). The official sample shows a
  healthy system; a health dashboard is only interesting when something is broken, so
  failure is reproducible on demand here.
- **Degraded demonstrated, not just described** — `CatalogStoreHealthCheck` returns all
  three states depending on the injected fault.
- **An integration test project** asserting the readiness/liveness split. Not in the
  original.
- **A custom metric** (`catalog.books.served`) showing how `System.Diagnostics.Metrics`
  reaches the dashboard.
- **Simplified dashboard URL polish.** The official sample uses C# 14 extension members
  for `WithFriendlyUrls`; that is cosmetic, so it is omitted to keep the focus on concepts.

---

## Troubleshooting

Both problems below were hit and fixed on this machine. They are the two things most
likely to make an Aspire app "start successfully" while showing you nothing.

### The dashboard URL loads but the page is completely blank

Cause: the ASP.NET Core developer certificate is not trusted, so the dashboard's gRPC
channel to the resource service fails and the page cannot render. The AppHost log fills
with:

```
Grpc.Core.RpcException: ... AuthenticationException: The remote certificate is invalid
because of errors in the certificate chain: UntrustedRoot
```

and the browser console shows the same exception thrown from
`Aspire.Dashboard.Components.ApplicationName.OnInitializedAsync`.

This only affects the `https` profile. The default `http` profile avoids it entirely. To
fix HTTPS, see [Why the default profile is HTTP](#why-the-default-profile-is-http).

Check how many dev certs you have — more than one is the usual reason a "trusted"
certificate still fails, because Kestrel may bind a different, untrusted one:

```bash
dotnet dev-certs https --check --trust
```

### A resource never starts and its URL hangs

Cause: its port is inside a range Windows will not let you bind. Docker Desktop and
Hyper-V reserve large TCP blocks, and a pinned port inside one fails with:

```
could not start the proxy for the service: listen tcp [::1]:7230: bind:
An attempt was made to access a socket in a way forbidden by its access permissions
```

The resource then stays in `Starting` and the dashboard simply looks empty. Inspect your
machine:

```bash
netsh int ipv4 show dynamicport tcp
netsh int ipv4 show excludedportrange protocol=tcp
```

Every fixed port in this repo is above 15000 for exactly this reason — the default
template ports (`7528` for the API, and an earlier pinned `7230` for HealthChecksUI) both
landed inside reserved blocks here. Aspire's own dynamic allocation avoids reserved
ranges, so **not pinning is the safest option**: set `HealthChecksUI:HostPort` to `0` in
`AspireDemo.AppHost/appsettings.json` and read the URL from the dashboard instead.

### Be patient on first run

`webfrontend` starts last by design — `WaitFor(cache)` and `WaitFor(catalog)` hold it
until both report healthy, and the first run also pulls three container images. Its URL
legitimately refuses connections for a minute or two. That is the ordering guarantee
working, not a failure.

---

## Notes on this repo

### `nuget.config`

This machine's global NuGet config enables `packageSourceMapping` with an allow-list that
does not include `Aspire.*`, `OpenTelemetry.*`, or `AspNetCore.HealthChecks.*`. Under
source mapping, unmatched packages are refused from *every* source, so restore fails with
`NU1100` rather than falling back to nuget.org.

The solution-local [`nuget.config`](nuget.config) clears the inherited settings and maps
everything to nuget.org. It affects this folder only; the global config is untouched.

### `ASPIREPROBES001`

`AppHost.csproj` suppresses this diagnostic. Aspire gates unstable APIs behind
`[Experimental]`, which the compiler reports as an **error** so you cannot depend on one
by accident. `WithHttpProbe` / `ProbeType` are still evolving; suppressing the ID is the
documented way to opt in knowingly.

### Tests and Docker

`AspireDemo.Tests` starts real containers, so the tests **skip** rather than fail when no
container runtime is reachable — see
[`RequiresDockerFactAttribute.cs`](AspireDemo.Tests/RequiresDockerFactAttribute.cs).
Start Docker Desktop and re-run to actually exercise them:

```bash
dotnet test
```

---

## Further reading

- [.NET Aspire documentation](https://learn.microsoft.com/dotnet/aspire/)
- [Official Aspire samples](https://github.com/microsoft/aspire-samples)
- [The health-checks-ui sample this is modelled on](https://github.com/microsoft/aspire-samples/tree/main/samples/health-checks-ui)
- [ASP.NET Core health checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks)
- [Service discovery schemes](https://aka.ms/dotnet/sdschemes)
