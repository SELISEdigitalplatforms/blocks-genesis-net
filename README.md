# Blocks Genesis for .NET

SELISE `<blocks />` Genesis is the .NET service foundation used by Blocks microservices. It packages application bootstrap, configuration and secrets loading, JWT authentication, multi-tenant request handling, MongoDB access, Redis caching, Azure Service Bus and RabbitMQ messaging, gRPC plumbing, and observability (logs, metrics, traces) behind a small set of entry points.

## Packages

| Package | Project | Description |
|---|---|---|
| `SeliseBlocks.Genesis` | `src/Genesis` | The core service foundation described in this document |
| `SeliseBlocks.LMT.Client` | `src/Blocks.LMT.Client` | Standalone logging and tracing client with Azure Service Bus and RabbitMQ transports, consumed by Genesis and usable on its own |

Package documentation lives next to each project: [src/Genesis/README.md](./src/Genesis/README.md) and the `SeliseBlocks.LMT.Client` README in `src/Blocks.LMT.Client`.

## Requirements

- .NET SDK 10.0 or later (both packages target `net10.0`)
- For local integration runs: MongoDB, Redis, and a message broker (Azure Service Bus or RabbitMQ). A `docker-compose.yml` at the repository root starts MongoDB, Redis, and RabbitMQ.

## Installation

```sh
dotnet add package SeliseBlocks.Genesis
```

To use the logging and tracing client without the full foundation:

```sh
dotnet add package SeliseBlocks.LMT.Client
```

## Quickstart: API service

`ApplicationConfigurations` is the single entry point. Configure secrets and logging first, then services, then the middleware pipeline.

```csharp
using Blocks.Genesis;

const string serviceName = "MyBlocksApi";

// Loads .env if present, resolves secrets from the configured vault,
// and initializes Serilog with console and MongoDB sinks.
await ApplicationConfigurations.ConfigureLogAndSecretsAsync(
    serviceName, ApplicationConfigurations.ResolveVaultType());

var builder = WebApplication.CreateBuilder(args);
ApplicationConfigurations.ConfigureApiEnv(builder, args);
ApplicationConfigurations.ConfigureKestrel(builder);

var services = builder.Services;
ApplicationConfigurations.ConfigureServices(services, new MessageConfiguration
{
    ServiceName = serviceName,
    AzureServiceBusConfiguration = new AzureServiceBusConfiguration
    {
        Queues = ["demo_queue"],
        Topics = ["demo_topic"],
    },
});
ApplicationConfigurations.ConfigureApi(services, serviceName);

var app = builder.Build();
ApplicationConfigurations.ConfigureMiddleware(app);

await app.RunAsync();
```

`ConfigureApi` requires the service name and optionally takes an API route prefix (default `api`, pass `"off"` to disable) and a service access resource name. Controllers are routed as `/{prefix}/[controller]/[action]`.

## Quickstart: worker service

Consumers implement `IConsumer<T>` and are discovered from the service collection. Messages are routed to a consumer by the payload type name.

```csharp
using Blocks.Genesis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

const string serviceName = "MyBlocksWorker";

await ApplicationConfigurations.ConfigureLogAndSecretsAsync(
    serviceName, ApplicationConfigurations.ResolveVaultType());

var messageConfiguration = new MessageConfiguration
{
    ServiceName = serviceName,
    RabbitMqConfiguration = new RabbitMqConfiguration
    {
        ConsumerSubscriptions =
        [
            ConsumerSubscription.BindToQueue("demo_queue"),
        ],
    },
};

var host = Host.CreateDefaultBuilder(args)
    .ConfigureServices(services =>
    {
        services.AddSingleton<IConsumer<DemoMessage>, DemoMessageConsumer>();
        ApplicationConfigurations.ConfigureWorker(services, messageConfiguration);
    })
    .Build();

await host.RunAsync();

public sealed record DemoMessage(string Text);

public sealed class DemoMessageConsumer : IConsumer<DemoMessage>
{
    public Task Consume(DemoMessage context)
    {
        Console.WriteLine($"Received: {context.Text}");
        return Task.CompletedTask;
    }
}
```

## Sending messages

Inject `IMessageClient` (registered by `ConfigureServices`) and wrap the payload in a `ConsumerMessage<T>`:

```csharp
using Blocks.Genesis;

public sealed class DemoPublisher
{
    private readonly IMessageClient _messageClient;

    public DemoPublisher(IMessageClient messageClient)
    {
        _messageClient = messageClient;
    }

    public Task PublishAsync(DemoMessage message) =>
        _messageClient.SendToConsumerAsync(new ConsumerMessage<DemoMessage>
        {
            ConsumerName = "demo_queue",
            Payload = message,
        });
}
```

## Delegated access: calling another service as the originating user

A worker has identity but no credential — `BlocksContext` arrives over the bus with `OAuthToken`
blanked. Delegated access closes that gap without passing a token through the message.

At send time, while a validated user token is still in scope, the message client writes a short
**delegation grant** to Redis and puts its opaque id in the `DelegationGrant` header. The worker
redeems that id at IAM (RFC 8693 token exchange) for a normal, ~5-minute Blocks access token
carrying the original user's tenant, organization, roles and permissions. A long job can redeem as
often as it needs; nothing rotates, so retries are safe.

**Sending is automatic.** Any `SendToConsumerAsync` / `SendToMassConsumerAsync` made inside an
authenticated request creates the grant for you. With no authenticated user, no grant is created and
the header is omitted — it fails closed.

```csharp
// Optional: cap the grant's lifetime. Defaults to 2 days.
await _messageClient.SendToConsumerAsync(new ConsumerMessage<EmailRequested>
{
    ConsumerName = "email_queue",
    Payload = payload,
    DelegationTtl = TimeSpan.FromHours(6),
});
```

**Using the token is explicit, per call.** Ask for the headers and pass them to `IHttpService`, so
the call is still traced:

```csharp
public sealed class SendEmailConsumer : IConsumer<EmailRequested>
{
    private readonly IHttpService _httpService;
    private readonly IDelegatedTokenProvider _delegatedToken;

    public SendEmailConsumer(IHttpService httpService, IDelegatedTokenProvider delegatedToken)
    {
        _httpService = httpService;
        _delegatedToken = delegatedToken;
    }

    public async Task Consume(EmailRequested message)
    {
        // Adds Authorization: Bearer <token> and x-blocks-key. Merges with headers you pass in;
        // your own Authorization always wins.
        var headers = await _delegatedToken.GetAuthorizationHeadersAsync();

        var (result, error) = await _httpService.Post<SendResult>(
            message, "http://blocks-logic:8080/api/email/send", headers: headers);
    }
}
```

Nothing is attached implicitly, by design: a worker calling a third party must not hand it a Blocks
credential. Call without these headers and no credential is sent.

The token is cached per grant and single-flighted, so fifty concurrent calls cost one exchange, and a
four-hour job costs one exchange per token lifetime rather than one per call.

**Outside a worker** — in an API request — there is no grant, and
`GetAuthorizationHeadersAsync()` returns your headers unchanged. Delegation solves the worker
problem specifically.

### Required configuration

Genesis resolves IAM's token endpoint by OIDC discovery and **never hardcodes the path**, because
`ApiRouting:Prefix` can rewrite it. Set at least one of these, or **the host fails to start**:

| Setting | Meaning |
|---|---|
| `BLOCKS_IAM_BASE_URL` | Preferred. Used for `GET {base}/{tenantId}/.well-known/openid-configuration`. |
| `BLOCKS_IAM_TOKEN_ENDPOINT` | Fallback: the **complete** endpoint URL, e.g. `http://blocks-iam:8080/api/oidc/token`. Not a base, not a template. |

Both resolve in this order: **environment variable → `FrontendRuntime` section → configuration root.**
`FrontendRuntime` is checked before the root because that is where Blocks services keep runtime
settings, so this is the normal place to put them in `appsettings.json`:

```json
{
  "FrontendRuntime": {
    "BLOCKS_IAM_BASE_URL": "http://blocks-iam:8080"
  }
}
```

A bare root-level `"BLOCKS_IAM_BASE_URL"` also works. **Point them at IAM's internal address, never
the public host** — that is what keeps the exchange off public ingress.

### Operational notes

- The grant id is a bearer credential. It is never logged, tagged on an `Activity`, or put in
  Baggage — keep it that way, and audit dead-letter tooling that captures message headers.
- Restrict Redis writes to `delegation:*` to the Genesis delegation component; write access there is
  impersonation authority.
- The exchange signature has a ±60s clock window, so **NTP must be correct** on worker and IAM nodes.
- A grant is deleted only after a successful settle (business op → ACK → DEL). A failed run keeps its
  grant so the redelivery still works; the absolute TTL is the backstop.

## Public API surface

All types below live in the `Blocks.Genesis` namespace.

| Area | Types |
|---|---|
| Bootstrap | `ApplicationConfigurations` (`ConfigureLogAndSecretsAsync`, `ResolveVaultType`, `ConfigureKestrel`, `ConfigureApiEnv`, `ConfigureWorkerEnv`, `ConfigureServices`, `ConfigureApi`, `ConfigureWorker`, `ConfigureMiddleware`, `ConfigureMicroserviceMiddleware`, `ConfigureApiBranchMiddleware`) |
| Request context | `BlocksContext` (tenant, user, roles, permissions of the current request), `TokenHelper` |
| Authorization | `ProtectedEndPointAttribute` (resource-based access check), `SecretEndPointAttribute` (HMAC shared-secret check via the `Secret` header), `RootConsoleApiAttribute` (lets a root tenant token without impersonation call the endpoint; see [Root tenant guard](#root-tenant-guard)), `EnvironmentExitApiAttribute` (keeps the endpoint reachable for an environment session whose environment or membership is gone; same section) |
| Messaging | `IMessageClient`, `IConsumer<T>`, `ConsumerMessage<T>`, `MessageConfiguration`, `AzureServiceBusConfiguration`, `RabbitMqConfiguration`, `ConsumerSubscription`, `RoutingTable` |
| Data | `IDbContextProvider` (MongoDB collections per tenant), `ICacheClient` (Redis strings, hashes, pub/sub) |
| Tenancy | `ITenants`, `Tenant`, `TenantValidationMiddleware` |
| HTTP and gRPC | `IHttpService` (typed HTTP calls with header propagation), `IGrpcClientFactory`, `GrpcClientInterceptor`, `GrpcServerInterceptor` |
| Delegated access | `IDelegatedTokenProvider` (`GetAuthorizationHeadersAsync`, `GetTokenAsync`), `DelegatedTokenContext`, `IDelegationGrantStore`, `IDelegationGrantFactory`, `IDelegationTokenEndpointResolver`, `DelegationSignature`, `DelegationConstants`, `DelegationGrantRecord` |
| Utilities | `ICryptoService` (SHA-256 hash, HMAC-SHA256, constant-time comparison), `IVault`, `VaultType` |
| Middleware | `GlobalExceptionHandlerMiddleware`, `RequestMetricsMiddleware`, `TenantValidationMiddleware`, `RootTenantGuardMiddleware`, `RootTenantGuardExtensions.UseRootTenantGuard`, `RootTenantGuardSettings`, `RootTenantGuardMode`, `MemberAccessExtensions.UseMemberAccess`, `MemberAccessSettings`, `MemberAccessMode` |
| Member access | `IMemberAccess`, `MemberAccess`, `HttpContext.GetMemberAccess()`, `ProjectFeatureGuards`, `ProjectFeature`, `ProjectFeatureOperation` |
| API docs | `BlocksApiDocExtensions.AddBlocksSwagger`, `BlocksSwaggerOptions` |
| Exceptions | `BlocksException`, `BlocksValidationException`, `BlocksAuthenticationException`, `BlocksNotFoundException`, `BlocksRateLimitException` |

## Configuration

Secrets are resolved by `ConfigureLogAndSecretsAsync` from Azure Key Vault (`VaultType.Azure`) or from environment variables (`VaultType.OnPrem`). `ResolveVaultType()` reads the `BLOCKS_VAULT_TYPE` environment variable (`Azure` or `OnPrem`) and falls back to the given default. A `.env` file at or above the working directory is loaded automatically.

### Core secrets (OnPrem: environment variables with the `BlocksSecret__` prefix)

- `BlocksSecret__DatabaseConnectionString` (required)
- `BlocksSecret__CacheConnectionString` (required)
- `BlocksSecret__MessageConnectionString`
- `BlocksSecret__LogConnectionString`
- `BlocksSecret__MetricConnectionString`
- `BlocksSecret__TraceConnectionString`
- `BlocksSecret__LogDatabaseName`
- `BlocksSecret__MetricDatabaseName`
- `BlocksSecret__TraceDatabaseName`
- `BlocksSecret__RootDatabaseName`
- `BlocksSecret__EnableHsts`
- `BlocksSecret__AllowedCorsOrigins` (comma-separated absolute origins for credentialed CORS)
- `BlocksSecret__UserRateLimitPerSecond` (per-subject requests per second; see [Rate limiting](#rate-limiting-per-user-and-per-oauth-client))

With Azure Key Vault the same names are used without the `BlocksSecret__` prefix (for example `DatabaseConnectionString`).

### Runtime settings (environment variables)

| Variable | Default | Purpose |
|---|---|---|
| `BLOCKS_VAULT_TYPE` | none | Overrides the vault type passed to `ResolveVaultType` |
| `UserRateLimitPerSecond` | none | Per-subject rate limit for this service; overrides the vault value (default `100`) |
| `RootTenantGuardMode` | `Audit` | `Off`, `Audit` or `Enforce`: what the [root tenant guard](#root-tenant-guard) does with a root tenant request it would refuse. Missing or unknown means `Audit` |
| `MemberAccessMode` | `Off` | `Off`, `Audit` or `Enforce`: whether the [member access check](#member-access-check-for-environment-sessions) runs and what it does with an environment session request it would refuse. Missing, blank or unknown means `Off` (unknown also logs one warning) |
| `HTTP1_PORT` | `5000` | Kestrel HTTP/1.1 listener (REST) |
| `HTTP2_PORT` | `5001` | Kestrel HTTP/2 listener (gRPC) |
| `ServiceBusConnectionString` | none | When set, logs and traces are forwarded to the LMT pipeline over the message bus instead of being written directly to MongoDB |
| `MaxRetries` | `3` | LMT send retry attempts (also settable as `Lmt:MaxRetries` in `appsettings.json`) |
| `MaxFailedBatches` | `100` | LMT failed-batch queue size (also settable as `Lmt:MaxFailedBatches`) |
| `BLOCKS_IAM_BASE_URL` | none | IAM's **internal** base URL, used to discover the token endpoint for delegated access. Required unless `BLOCKS_IAM_TOKEN_ENDPOINT` is set — **the host will not start without one of the two** |
| `BLOCKS_IAM_TOKEN_ENDPOINT` | none | Fallback for the above: the complete token endpoint URL, e.g. `http://blocks-iam:8080/api/oidc/token` |

`src/Genesis/setup_env.sh` exports placeholder values for all core secrets for a local session (`source setup_env.sh`), and `.env.example` at the repository root shows a working local configuration for the docker-compose services.

## Built-in endpoints and pipeline

Every API service exposes health endpoints: `/ping` (all checks), `/health/live` (liveness), and `/health/ready` (MongoDB and Redis readiness).

Middleware order set up by `ConfigureMiddleware`:

`HSTS -> CORS -> Health endpoints -> Swagger (when configured) -> Routing -> TenantValidation -> GlobalExceptionHandler -> Authentication -> Authorization -> UserRateLimit -> OnboardingApiAccess -> RootTenantGuard -> MemberAccess (only when `MemberAccessMode` is `Audit` or `Enforce`) -> Antiforgery -> Controllers`

## Rate limiting per user and per OAuth client

Every Genesis API service limits each authenticated subject on its authorized and protected endpoints. No code change is needed in the service: `ConfigureServices` registers the limiter and `ConfigureApiBranchMiddleware` (and so `ConfigureMiddleware`) runs it right after `UseAuthorization()`. **Services built on this version can return `429 Too Many Requests`.**

**Scope.** A request is counted only when the endpoint has authorization metadata (`[Authorize]`, `[ProtectedEndPoint]`, `[SecretEndPoint]`) and no `[AllowAnonymous]`, the request is authenticated, and the token has a `user_id` or a `client_id`. Public endpoints, unauthenticated requests and principals without either claim (for example a `[SecretEndPoint]` call authenticated only by its secret header) are not counted and cause no Redis call. Internal gRPC methods without authorization metadata are not limited.

**Subject and key.** A token with `user_id` counts as a user, even when it also has `client_id`. A `client_credentials` token (`client_id`, no `user_id`) counts as a client. Counts live in Redis, shared by all pods, under `ratelimit:{ServiceName}:{TenantId}:{user|client}:{id}` (an empty tenant is `-`). Each service has its own counts. Request headers such as `X-User-Id` or `X-Forwarded-For` are never used.

**Limit.** Requests per second per subject, resolved once at startup:

1. the `UserRateLimitPerSecond` environment variable (including `.env`), so one service can be tuned on its own;
2. the `UserRateLimitPerSecond` vault secret (`BlocksSecret__UserRateLimitPerSecond` on-prem);
3. otherwise `100`.

A value must be an integer greater than 0. Other values are skipped with one startup warning naming the source. One information line logs the service name, limit, window (1 s) and source.

**Algorithm.** A sliding window counter over 1 s windows, evaluated atomically by a Lua script that reads Redis `TIME` (pod clocks do not matter). Going over the limit starts a 30 s cooldown for that subject on that service. The Redis check is bounded to 50 ms and wrapped in a circuit breaker; on a timeout, a Redis error or an open breaker the request is allowed (fail-open) without rate-limit headers.

**HTTP responses.** Allowed requests get:

```
RateLimit-Policy: "user";q=<limit>;w=1
RateLimit: "user";r=<remaining>;t=<seconds-to-reset>
```

(`"client"` for client subjects; format from `draft-ietf-httpapi-ratelimit-headers`). A rejected request does not reach the endpoint and gets:

```
HTTP/1.1 429 Too Many Requests
Content-Type: application/problem+json
Retry-After: 30
RateLimit: "user";r=0;t=<seconds-left-in-cooldown>

{"type":"https://httpstatuses.com/429","title":"Rate Limit Exceeded","status":429,
 "detail":"Rate limit exceeded. Retry after 30 seconds.","instance":"<trace id>"}
```

Rejections are written directly and are not logged. `BlocksRateLimitException` thrown by service code still maps to 429 through `GlobalExceptionHandlerMiddleware`, unchanged.

**gRPC responses.** A rejected gRPC call (`Content-Type: application/grpc*`) ends with `grpc-status: 8` (`RESOURCE_EXHAUSTED`), `grpc-message: Rate limit exceeded` and `retry-after: 30`.

**Endpoints without authorization metadata.** An endpoint that is open on purpose and checks the caller itself is not counted by the middleware. It can apply the same limit with a call, once per request, after the caller is authenticated:

```csharp
if (!await UserRateLimit.TryAcquireAsync(context, new AnonymousRateLimit(tenantId, "gateway", PermitLimit: 6000)))
{
    await UserRateLimit.WriteRejectionAsync(context); // or write your own 429; the headers are already set
    return;
}
```

- A user or client in `context.User` is counted exactly as by the middleware: same key, limit, cooldown and headers. Its count is shared with the service's other endpoints.
- Other callers are counted only when an `AnonymousRateLimit` is given. They share one count per tenant and scope, under `ratelimit:{ServiceName}:{TenantId}:anonymous:{Scope}`, with `"anonymous"` as the name in the headers. The window is 60 s unless `WindowSeconds` says otherwise; a `PermitLimit` of 0 or less means no limit.
- The anonymous limit has no cooldown. It uses fixed windows: over the limit, requests are refused until the window ends, `Retry-After` is the seconds left until then, and the next window starts with the full limit.
- `TryAcquireAsync` only sets headers. It allows the request when Redis cannot answer or the limiter is not registered.
- Do not call it on an endpoint the middleware already limits: the request would be counted twice.
- A custom `IUserRateLimiter` must implement the overload that takes a `RateLimitRule` to support the anonymous limit; the default implementation allows every request.

**Client guidance.** Honor `Retry-After`: wait that long before retrying a 429 (30 s for users and clients). Retrying during the cooldown does not extend it, but every such retry is rejected.

**`HttpService` and downstream 429.** A 429 no longer counts toward `HttpService`'s circuit breaker. It is retried only when it has a `Retry-After` (seconds or HTTP-date) shorter than the time left in the request timeout; otherwise the 429 is returned to the caller at once. With Genesis's own `Retry-After: 30` and the default 30 s timeout, an internal 429 is returned without retrying. 5xx, timeout and connection-failure handling is unchanged.

## Root tenant guard

**Why.** A penetration test found that the root tenant's own data could be reached with an ordinary console sign-in. Every console user signs in to the root tenant, and that sign-in holds every root permission, because an impersonated token's permissions are checked in the root tenant and a project member's role has to find them there. A plain console token therefore passes `[ProtectedEndPoint]` on the root tenant's own data. blocks-os closed the reported endpoints with its own `[RootTenantGuard]` attribute; `RootTenantGuardMiddleware` applies the same rule to every endpoint of every Genesis service, so an endpoint nobody has reviewed yet is covered too.

**Rule.** Decided on the token's tenant (`tenant_id`, the tenant a request reads and writes). The root tenant is the tenant flagged `IsRootTenant`; no tenant id or role name is in code.

| Token's tenant | Token | Request tenant (`x-blocks-key`) | Result | `Reason` in the log |
|---|---|---|---|---|
| not root | any | any | not touched | |
| root | impersonation (`impersonated` claim) | root | allowed | |
| root | impersonation | missing or not root | refused | `RequestTenantNotRoot` |
| root | not an impersonation: a console user's own token, or a machine (`client_credentials`) token | missing or root | refused | `PlainRootToken` |
| root | not an impersonation | another tenant | refused | `CrossTenantRootToken` |
| the tenant lookup throws | | | refused (fail closed) | `TenantLookupFailed` |
| the tenant lookup finds no tenant | | | refused (fail closed) | `TenantNotFound` |

A signed-in token always belongs to a tenant that exists, and the tenant lookup answers "not found", not an error, when its database cannot be read and the tenant is not cached (a pod that has just started while the database is down). So a tenant it does not find counts as a refusal too; a disabled or deleted tenant's token is refused the same way, except on endpoints marked `[EnvironmentExitApi]` (below). Never checked: requests that match no endpoint, endpoints with `[AllowAnonymous]`, unauthenticated requests, and endpoints marked `[RootConsoleApi]`.

**Modes.** "Refused" above depends on the service's `RootTenantGuardMode` environment variable (including `.env`), read once at startup:

| Mode | A request the rule refuses |
|---|---|
| `Audit` (**default**: also when the variable is missing or not one of the three values) | goes on to the endpoint; one warning is logged |
| `Enforce` | gets `403` with `{"Errors":{"Message":"Forbidden: Root_Tenant_Token_Not_Allowed"},"IsSuccess":false}` and does not reach the endpoint; one warning is logged |
| `Off` | goes on; nothing is logged |

Values are matched without case. An unknown value logs one startup warning, and one information line logs the mode and its source (`environment` or `default`). Upgrading Genesis therefore refuses nothing: it only adds warnings.

**Log line.** One warning per refused request, event id `8201`, for example:

```
Root tenant guard Audited: GET api/Secrets/Gets (Identifier.Api.SecretsController.Gets (Identifier.Api)). Reason=PlainRootToken TenantId=<root tenant id> SubjectType=user SubjectId=<user id> Impersonated=False
```

`Audited` becomes `Refused` in `Enforce`. The route is the endpoint's route template, not the request path. `SubjectType` is `user` (`user_id`) or `client` (`client_id` of a machine token). Tokens, headers, query strings and bodies are never logged.

**Marking console endpoints.** An endpoint the console calls on purpose with its own sign-in (for example listing the caller's projects) gets `[RootConsoleApi]`: on the action, or on the controller when every action of it is such an endpoint (the attribute is inherited by derived controllers). A minimal API uses `.WithMetadata(new RootConsoleApiAttribute())`. Use it sparingly: such an endpoint must check itself what the caller may do, for example by scoping the data to `BlocksContext.UserId`, because every console user holds every root permission and `[ProtectedEndPoint]` alone does not keep one console user away from another's data.

**Leaving an environment that is gone.** A console user can be inside an environment when it is deleted, or when they are removed from it. Mark the endpoints such a session needs to end itself (who am I, the session's status, leave the environment, sign out) with `[EnvironmentExitApi]`, on the action or the controller. It works for environment sessions (`impersonated` claim) only:

| The session's environment | Check | On a marked endpoint |
|---|---|---|
| is not found (deleted or disabled) | this guard | goes on when the request tenant is found and is root; every other row of the table above is unchanged |
| no longer has the person as a member | member access check (next section) | is not checked |

The attribute does not let a console user's own root token or a machine token in: an endpoint the console also calls outside an environment needs `[RootConsoleApi]` too. A marked endpoint must not read or change the environment's data, because nobody has checked that the caller still belongs to it.

**Machine tokens.** A `client_credentials` token of the root tenant is refused like a console token. A caller that uses one on another service, such as blocks-agents' root admin token, has to move to the project's own credential or an impersonation, or the endpoint it calls has to be marked `[RootConsoleApi]`.

**Root tokens sent to another tenant.** A root token sent with another tenant's `x-blocks-key` still acts on the root tenant's data (the data layer follows the token's tenant), so it is refused as `CrossTenantRootToken`, also on paths that `OnboardingApiAccess`'s `AllowedApis` list lets through. Check these in the audit warnings before enforcing.

**Pipeline position.** `ConfigureApiBranchMiddleware` (and so `ConfigureMiddleware`) adds the guard after `UseAuthentication()`, `UseAuthorization()`, `UserRateLimit` and `OnboardingApiAccess`, and before the `afterAuthorization` hook and the endpoints. After authentication, so the token's claims are known; after the permission check, the rate limit and the onboarding list, so the audit warnings list exactly the requests `Enforce` would newly refuse and none that are refused anyway (a refused request still counts toward the rate limit). A service that builds its own pipeline adds it with `app.UseRootTenantGuard()` after `UseAuthentication()` and `UseAuthorization()`.

**Rollout, per service.**

1. Upgrade Genesis. The service runs in `Audit` on every environment.
2. On dev, use the console and the service's callers, then read the warnings (event id `8201`, `Root tenant guard Audited`), grouped by endpoint and `Reason`.
3. Mark the endpoints the console must reach with its own sign-in `[RootConsoleApi]`, with their own check of what the caller may do. Fix machine callers, or mark the endpoints they call. Every other warning is a request the guard is meant to stop.
4. Set `RootTenantGuardMode=Enforce` on dev and check the console flows again.
5. Then `Enforce` on stg, then on prod.
6. Once `Enforce` is live for blocks-os, its own `[RootTenantGuard]` attributes (the `RootTenantGuard` policy) can be removed: the middleware applies the same rule.

## Member access check for environment sessions

**Why.** A project owner chooses, per environment, which console menus a member may use and which actions they may take there. Hiding a menu is not a protection on its own, so every service applies that choice to every request made with an environment session (a token whose signed `impersonated` claim is true; its tenant is the environment and its user is the console user). The permission check (`[ProtectedEndPoint]`) and the root tenant guard stay as they are; this check runs after them and can only narrow.

**Setting.** `MemberAccessMode` environment variable (including `.env`), read once when the pipeline is built, case ignored:

| Value | Effect |
|---|---|
| missing, blank or `Off` (**default**) | the middleware is not added; no document is read and no timer runs. Upgrading Genesis changes nothing |
| `Audit` | decide and log one warning per request `Enforce` would refuse; never refuse |
| `Enforce` | refuse |
| anything else | `Off`, with one warning that names the variable (not the value) |

**The list document.** One document per service in the root key-value store, single-value key `project-feature-guards:{ServiceName}` (`IBlocksSecret.ServiceName`). It is data, loaded by the service's author; Genesis has no list in code.

```json
{
  "service": "example-service",
  "features": [
    { "id": "secrets", "label": "Secret", "group": "Secrets & Configs",
      "operations": [
        { "id": "view", "label": "View secrets" },
        { "id": "reveal", "label": "Reveal value", "warn": "Shows the secret in plain text" } ] }
  ],
  "endpoints": {
    "example::secret::gets": ["secrets::view"],
    "example::secret::get-value": ["secrets::reveal"],
    "POST /api/os/Webhooks/Save": ["webhooks::manage"],
    "ANY /api/data/gateway": ["data-gateway::read-records", "data-gateway::change-records"],
    "GET /api/iam/me": ["open"]
  }
}
```

- `features` describes what can be granted (`id`, `label`, `group`, `operations`, optional `order`, `note`, `rootOnly` and, per operation, `warn`). Genesis offers it (`ProjectFeatureGuards`) to the services that show it and does not decide on it.
- `endpoints` says which operations open an endpoint; **any one** is enough, and `open` means every member of the environment. A key is the name in `[ProtectedEndPoint("…")]`, or a route entry `METHOD /route` with the endpoint's route pattern text (for example `GET /api/data/gateway/{entity:schemaName}/{itemId}`); `ANY` stands for an endpoint that declares no method.
- Look-up order: `{request method} /{route}`, then `ANY /{route}`, then the `[ProtectedEndPoint]` name. The first match wins. Routes and methods ignore case; names and operations do not. Unknown fields are ignored; an entry with an empty list counts as not listed.
- Read when the application has started, then every 5 minutes (every 30 seconds until the first success). A successful read replaces the list as a whole; a read that fails, does not parse or finds no document keeps the last good copy. Do not load it through `AddKeyValueConfiguration`: that flattens keys on `:`, and operation names contain `::`.

**Membership.** Read from the root collection `ProjectPeoples` (written by blocks-os): a member has a row for the user and environment with `IsCreator` or `IsInvitationConfirmed`; an owner is a member with `IsCreator`; full access is an owner, or `FeatureGrants` holding `*`. Several member rows add up. Member answers are cached for 30 seconds per process (at most 10,000, oldest dropped first; parallel cold requests share one read). "No row" and "not accepted" are never cached, so a removed action can work for up to 30 seconds more, and a person who accepts is admitted on the next request.

**Decision**, for a request with a matched endpoint:

1. Not covered (not a controller action and not a route under `api/`: a page shell, static files, health, discovery) → not checked.
2. Anonymous endpoint, endpoint marked `[EnvironmentExitApi]` (see the root tenant guard: a removed member must still be able to leave and sign out), unauthenticated request, or not an environment session → not checked. Headers, cookies and query values never decide this.
3. Not a member, or the session has no user id or tenant id → refused, `NotMember`.
4. Full access → allowed.
5. Endpoint not in the list, or no list read yet → refused, `NotListed` or `ListNotLoaded`.
6. `open`, or the member holds any listed operation → allowed; otherwise refused, `NotGranted`.

| Case | `Enforce` | `Audit` |
|---|---|---|
| refused, `NotGranted` | `403` `{"IsSuccess":false,"Errors":{"Message":"Forbidden: Feature_Access_Denied","RequiredAccess":"secrets::reveal"}}` (`RequiredAccess` joins the listed operations with `, `) | passes, one warning |
| refused, other reason | `403` with the same `Message`, without `RequiredAccess` | passes, one warning |
| `ProjectPeoples` cannot be read | `503` `{"IsSuccess":false,"Errors":{"Message":"Service_Unavailable: Member_Access_Unavailable"}}`, one error line | passes, one error line |

**Using the answer in a service.** `IMemberAccess` is registered for every service, whatever the mode: `GetAsync(tenantId, userId, fresh: false)` answers `IsMember`, `IsOwner`, `IsFull`, `Operations` and `Has("secrets::reveal")`; `fresh: true` reads the row again. After the check, `HttpContext.GetMemberAccess()` returns the member's access for the request without a second read (null when the check did not apply).

**Log lines** (never a token, query string, email or body):

| Event id | Level | When |
|---|---|---|
| `8301` | Warning | refused or audited request: outcome (`Refused`/`Audited`), method, route pattern, endpoint, `Reason`, `RequiredAccess`, tenant id, user id |
| `8302` | Information | mode and source at startup |
| `8303` | Warning | invalid `MemberAccessMode` |
| `8304` | Information / Warning | document found, or missing, with the exact key looked for |
| `8305` | Warning | after the first read: each checked endpoint the document does not list, with the exact entry to add |
| `8306` | Information | after the first read: each document entry that matches no endpoint |
| `8307` | Error | `ProjectPeoples` could not be read |
| `8308` | Warning | the document could not be read or parsed (last good copy kept) |

**Pipeline position.** `ConfigureApiBranchMiddleware` adds the check right after the root tenant guard and before the `afterAuthorization` hook. A service that builds its own pipeline adds `app.UseMemberAccess()` after `app.UseRootTenantGuard()`.

**Rollout, per service.**

1. Store the service's document under `project-feature-guards:{ServiceName}` and upgrade Genesis (still `Off`).
2. Set `MemberAccessMode=Audit` on dev. Read the startup lines (`8304`, `8305`, `8306`) and fix the document; then use the console as members with limited grants and read the `8301` warnings.
3. Set `MemberAccessMode=Enforce` on dev, then stg, then prod. To switch back quickly, set `Audit` or `Off` and restart.

## Repository layout

```text
.
├── src
│   ├── Genesis                # SeliseBlocks.Genesis package source
│   ├── Blocks.LMT.Client      # SeliseBlocks.LMT.Client package source
│   ├── TestDriver             # Internal gRPC sample client, not published
│   ├── XUnitTest              # Unit test suite (xUnit + Moq)
│   └── blocks-genesis-net.sln
├── docker-compose.yml         # Local MongoDB, Redis, RabbitMQ
└── .env.example               # Sample local configuration
```

## Building and testing

From the repository root:

```sh
dotnet restore src/blocks-genesis-net.sln
dotnet build src/blocks-genesis-net.sln
dotnet test src/XUnitTest/XUnitTest.csproj
```

Start local infrastructure for integration scenarios:

```sh
docker-compose up -d
```

## Versioning and compatibility

- The package major version tracks the target framework: `SeliseBlocks.Genesis` 10.x targets `net10.0`.
- Every public type and member is a compatibility contract. This package is consumed by the full set of Blocks services, so any change to a public signature, default value, or behavior is a breaking change for all of them and is only made deliberately with a version bump.
- Superseded members are kept with `[Obsolete]` markers for at least one release before removal (see the migration notes in [src/Genesis/README.md](./src/Genesis/README.md)).

## Contributing and security

- Contribution workflow, branch model, and coding guidelines: [CONTRIBUTING.md](./CONTRIBUTING.md)
- Vulnerability reporting: [SECURITY.md](./SECURITY.md)
- Community standards: [CODE_OF_CONDUCT.md](./CODE_OF_CONDUCT.md)

## License

Distributed under the [MIT License](./LICENSE).
