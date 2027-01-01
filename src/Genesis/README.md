# SeliseBlocks.Genesis

The .NET service foundation for SELISE `<blocks />` microservices. One package wires up configuration and secrets, JWT authentication, multi-tenant request handling, MongoDB, Redis, Azure Service Bus and RabbitMQ messaging, gRPC, and observability (logs, metrics, traces).

Requires .NET 10 (`net10.0`). Full repository documentation: <https://github.com/SELISEdigitalplatforms/blocks-genesis-net>.

## Installation

```bash
dotnet add package SeliseBlocks.Genesis
```

## Quick start: API service

```csharp
using Blocks.Genesis;

const string serviceName = "MyBlocksApi";

// Configure secrets and logging first. Pass VaultType.Azure or VaultType.OnPrem,
// or let ResolveVaultType() read the BLOCKS_VAULT_TYPE environment variable.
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

## Quick start: worker service

Register one `IConsumer<T>` per message type; messages are routed to consumers by payload type name.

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
    AzureServiceBusConfiguration = new AzureServiceBusConfiguration
    {
        Queues = ["demo_queue"],
        Topics = ["demo_topic"],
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

## Notifications

```csharp
services.AddBlocksNotifications();   // after the genesis services (API or worker)

publisher.Publish(new NotificationRequest
{
    Name = "iam-user-updated",           // KV notification-config:<Name> in the tenant DB, else the root built-in
    NamedUserIds = [affectedUserId],
    OrganizationId = recordOrgId,        // used only when there is no user token
    Payload = new { Fields = changed },  // JSON, max 256 KB
});
```

- `Publish` returns at once and never throws. A background worker reads a 1000-item buffer (full: dropped and logged).
- The tenant configuration decides receivers (level, scope, filters), channels (inbox, live, push) and the rate limit.
- Live goes to `NotificationHub` groups over the Redis backplane; the hub itself is mapped by blocks-logic only.
- Push sends `PushRequested` to queue `blocks_notification_push_listener` (consumed by the logic worker).

## Actions

```csharp
// After a successful save. IActionPublisher is registered by ConfigureServices (API and worker).
await actionPublisher.PublishAsync("iam-user-created", new { userId, organizationId });
```

- Reads the tenant's entry of that one action, key `actions:<name>` in `KeyValueStores` (no cache, 2 s limit). Nothing is sent when there is no entry or all its targets are off. The root `actions` list is the catalog; Genesis does not read it.
- Keeps only the top-level data fields named in the action's `Payload` (case-sensitive, System.Text.Json default names); no data gives `{}`.
- Sends one `BlocksAction` per target that is on: `blocks_logic_action_workflow_listener`, `blocks_logic_action_function_listener`, `blocks_os_action_webhook_listener`. Tenant, user and trace travel in the message properties.
- `organizationId` null takes the organization from `BlocksContext`; empty means none.
- Best-effort: never throws; an envelope over 64 KB is dropped and logged; the data is never logged.

## Configuration

`ConfigureLogAndSecretsAsync` loads a `.env` file when one exists at or above the working directory, then resolves secrets from Azure Key Vault (`VaultType.Azure`) or environment variables (`VaultType.OnPrem`, prefixed with `BlocksSecret__`). `DatabaseConnectionString` and `CacheConnectionString` are required; startup fails with a descriptive error when they are missing.

### Log and trace forwarding (LMT)

By default, logs are written to the console and to MongoDB (`BlocksSecret__LogConnectionString`), and traces to MongoDB (`BlocksSecret__TraceConnectionString`). To forward logs and traces to the central LMT pipeline over a message bus instead, set:

```bash
# Environment variable (or .env entry)
ServiceBusConnectionString=<your-service-bus-connection-string>

# Optional retry tuning
MaxRetries=3
MaxFailedBatches=100
```

`MaxRetries` and `MaxFailedBatches` can also be set in `appsettings.json`:

```json
{
  "Lmt": {
    "MaxRetries": 3,
    "MaxFailedBatches": 100
  }
}
```

| Setting | Required | Source | Default |
|---------|----------|--------|---------|
| `ServiceBusConnectionString` | Optional | Environment variable | unset (logs and traces go to console and MongoDB) |
| `MaxRetries` | Optional | `appsettings.json` or environment | `3` |
| `MaxFailedBatches` | Optional | `appsettings.json` or environment | `100` |

**Important:** keep real connection strings out of source control. Add `.env` to your `.gitignore`:

```gitignore
.env
.env.local
.env.*.local
```

## Middleware pipeline (API)

`HSTS -> CORS -> Health endpoints (/ping, /health/live, /health/ready) -> Swagger (when configured) -> Routing -> TenantValidation -> GlobalExceptionHandler -> Authentication -> Authorization -> UserRateLimit -> OnboardingApiAccess -> RootTenantGuard -> MemberAccess (only when `MemberAccessMode` is `Audit` or `Enforce`) -> ApiVerification (only with `AddApiVerification`) -> Antiforgery -> Controllers`

## Root cross-tenant API access

`OnboardingApiAccess` applies only when a root-tenant token calls another tenant (its `tenant_id` is the root tenant and the request's tenant, from the `x-blocks-key` header or query, is a different one). Such a request may reach only the paths listed in the `AllowedApis` array of the root database's `IdentityConfigurations` document. A path matches when it equals an entry case-insensitively, ignoring leading and trailing `/`. Every other request passes through without reading that list.

- The list is read at most once per 5 minutes per service instance, including when it is missing or empty, so a change to `AllowedApis` applies within 5 minutes. Non-string and blank entries are ignored.
- A path not in the list gets `403` with `"Forbidden: Cross_Tenant_Access_Not_Allowed"`.
- If the read fails or takes more than 2 s, the last good list keeps being used and the read is retried after 30 s. If no list has loaded yet, the request gets **`503 Service Unavailable`** with `Retry-After: 30` and `"Service_Unavailable: Os_Allowed_Apis_Unavailable"` until a read succeeds; retries are again 30 s apart.

## Root tenant guard

Every console user signs in to the root tenant with every root permission, so a plain console token passed `[ProtectedEndPoint]` on the root tenant's own data (a penetration test finding). `RootTenantGuardMiddleware` now checks every endpoint: when the token's tenant (`tenant_id`) is the root tenant (`IsRootTenant`), only an impersonation into root whose request tenant (`x-blocks-key`) is root too may go on. A console user's own token, a root machine (`client_credentials`) token and a root token sent with another tenant's key are refused; so is a request whose tenant lookup throws or finds no tenant (the lookup answers "not found" when its database cannot be read and nothing is cached, so this fails closed). Tokens of every other tenant are not touched.

- Mode, from the `RootTenantGuardMode` environment variable: `Audit` (**default**, also for a missing or unknown value) lets the request through and logs one warning (event id `8201`, `Root tenant guard Audited: ...` with the route, endpoint, reason, tenant and user or client id); `Enforce` answers `403` with `"Forbidden: Root_Tenant_Token_Not_Allowed"`; `Off` does nothing.
- Skipped: requests without an endpoint, `[AllowAnonymous]` endpoints, unauthenticated requests, and endpoints marked `[RootConsoleApi]` (action or controller, inherited). Mark only endpoints the console calls with its own sign-in on purpose, and check in the endpoint what the caller may do.
- `[EnvironmentExitApi]` marks the endpoints an environment session needs to end itself (who am I, status, leave, sign out): an impersonation whose environment was deleted goes on there when the request tenant is found and is root, and the member access check below does not run, so a removed member can leave too. Plain root and machine tokens stay refused; such an endpoint must not touch the environment's data.
- It runs after `UseAuthorization()`, the rate limit and `OnboardingApiAccess`. A service with its own pipeline adds it with `app.UseRootTenantGuard()`.
- Rollout per service: `Audit` on dev, read the warnings, mark the console endpoints and fix machine callers, then `Enforce` on dev, stg and prod.

See the repository README for the rule table and the full rollout.

## Member access check for environment sessions

A project owner chooses, per environment, which console menus a member may use and which actions they may take. `MemberAccessMiddleware` applies that choice to every request made with an environment session (signed `impersonated` claim true; tenant = the environment, user = the console user). It runs after the root tenant guard and can only narrow the permission check.

- Setting: `MemberAccessMode` environment variable, read once at startup, case ignored. Missing, blank or `Off` (**default**): the middleware is not added and nothing is read. `Audit`: decide and log, never refuse. `Enforce`: refuse. Anything else: `Off` with one warning naming the variable.
- Document: one per service in the root key-value store, single-value key `project-feature-guards:{ServiceName}` (`ProjectFeatureGuards`: `service`, `features`, `endpoints`). `endpoints` maps a `[ProtectedEndPoint]` name or a route entry `METHOD /route` (`ANY` for an endpoint without method) to the operations that open it; any one is enough, `open` means every member. Look-up: `{method} /{route}`, then `ANY /{route}`, then the name. Read at startup, then every 5 minutes (30 s until the first success); a failed or unparsable read keeps the last good copy.
- Membership: root `ProjectPeoples` rows (`IsCreator`, `IsInvitationConfirmed`, `FeatureGrants`). Member = creator or confirmed; owner or `*` = full access. Cached 30 s per process (max 10,000, positive answers only).
- Not checked: endpoints that are neither controller actions nor under `api/` (page shell, static files, health), `[AllowAnonymous]`, `[EnvironmentExitApi]`, unauthenticated requests and non-environment sessions.
- `Enforce`: `403` `"Forbidden: Feature_Access_Denied"` (plus `RequiredAccess` when the member holds none of the listed operations; also for unlisted endpoints, non-members, or no document read yet), `503` `"Service_Unavailable: Member_Access_Unavailable"` when `ProjectPeoples` cannot be read. `Audit` lets these through with one warning (event id `8301`) or error (`8307`). Startup lines: `8302` mode, `8304` document found or missing with the key, `8305` each unlisted endpoint with the entry to add, `8306` each entry that matches no endpoint.
- In service code: `IMemberAccess.GetAsync(tenantId, userId, fresh)` (registered whatever the mode) and `HttpContext.GetMemberAccess()` after the check. A service with its own pipeline adds `app.UseMemberAccess()` after `app.UseRootTenantGuard()`.
- Rollout per service: store the document, upgrade (still `Off`), `Audit` on dev and fix the document from the startup and `8301` lines, then `Enforce` on dev, stg and prod.

See the repository README for the full contract.

## Captcha and MFA check for named APIs

A project decides which of its APIs need a captcha, an MFA code or both on every call. A service switches the check on with `services.AddApiVerification<MyCaptchaSecret>()` (`MyCaptchaSecret : IApiVerificationCaptchaSecret`, which gives the captcha secret by its ID, for example from Blocks Secrets); `ConfigureApiBranchMiddleware` then adds `UseApiVerification()` right after the member access check. Without the registration nothing is added and nothing is read.

- Checked: endpoints with a route name (`Name = "…"` on the route attribute) that have a rule for this service (`IBlocksSecret.ServiceName`) in the environment's `ApiVerificationRules` collection (`ApiVerificationRule`, written by blocks-os). Rules are cached 30 s per environment with shared reads; a failed read keeps the last good copy.
- Values: headers `X-Blocks-Captcha-Token`, `X-Blocks-Mfa-Id`, `X-Blocks-Mfa-Code`, or the top-level body fields `blocksCaptchaToken`, `blocksMfaId`, `blocksMfaCode` (JSON object or form without a file, at most 1 MB; the API still reads the whole body). The header wins.
- Order: public endpoints need the captcha from every caller; root impersonation tokens pass; tokens without a user pass only with `AllowUserless` (`user_required`); tokens with the signed `blocks_background` claim pass only with `AllowBackground` (`background_not_allowed`); then captcha (reCAPTCHA or hCaptcha `siteverify`), then MFA (`IApiVerificationMfa`; the default HTTP version calls blocks-iam at `BLOCKS_IAM_BASE_URL`, and a service's own registration wins). Outside identity provider tokens are never exempt.
- Refusals: `403` with `Code` `verification_required`, `captcha_invalid`, `mfa_invalid`, `mfa_setup_required`, `mfa_locked`, `user_required` or `background_not_allowed` and `RequiredChecks` (`captcha, mfa`); `503` `verification_unavailable` when the rules, the captcha or MFA cannot be used. Constants in `ApiVerificationConstants`.
- reCAPTCHA v3: the `captcha-v3` row of the environment's key/value store (`IsEnable`, `CaptchaKey`, `SecretId`, `Threshold` 0.0 to 1.0), read on every call whose rule requires the captcha. On: v3 only, no fallback; it passes with `success`, the action `ApiVerificationRule.CaptchaActionOf(apiName)` (letter case ignored) and a score at or above the threshold, otherwise `captcha_invalid`. Enabled but incomplete, damaged or unreadable settings: `503`, with or without a token. With v3 on, a 403 that lists `captcha` also has `CaptchaVersion` (`v3`), `CaptchaSiteKey` and `CaptchaAction`. Save v3 settings in an environment only after every service there that uses the check runs this version.
- Log lines `8401` (403), `8402` (503 with part and reason), `8403` (rules not read), `8404` (startup), `8405` (v3 check: result, reason, score). The values, the secret and the token are never logged and are `[REDACTED]` in traces.

See the repository README for the full contract.

## Rate limiting

Authorized and protected endpoints are rate limited per service and per authenticated subject (`user_id`, or `client_id` for `client_credentials` tokens), with counts shared through Redis under `ratelimit:{ServiceName}:{TenantId}:{user|client}:{id}`. The middleware never limits public endpoints. **Services can now return `429 Too Many Requests`** (gRPC: `RESOURCE_EXHAUSTED`).

- Limit (requests per second), resolved once at startup: `UserRateLimitPerSecond` env var, then the `UserRateLimitPerSecond` vault secret (`BlocksSecret__UserRateLimitPerSecond` on-prem), then `100`.
- Going over the limit blocks the subject for 30 s: `429`, `Retry-After: 30`, Problem Details body `"title":"Rate Limit Exceeded"`. Clients should wait for `Retry-After` before retrying.
- Allowed responses carry `RateLimit-Policy: "user";q=<limit>;w=1` and `RateLimit: "user";r=<remaining>;t=<reset>`.
- If Redis is slow (over 50 ms) or down, requests are allowed.
- An endpoint without authorization metadata that checks the caller itself can apply the same limit with `UserRateLimit.TryAcquireAsync(context)` and `UserRateLimit.WriteRejectionAsync(context)`. A request is counted once, also when the middleware already counted it. Callers with no user or client are not counted.
- `HttpService` no longer opens its circuit breaker on a downstream 429; it retries a 429 only when `Retry-After` fits in the request timeout.

See the repository README for the full contract.

## Local development

Start local infrastructure (MongoDB, Redis, RabbitMQ) from the repository root:

```bash
docker-compose up -d
```

Use `.env.example` as the baseline for environment variables.

## Migration notes

- `ConsumerMessage.ScheduledEnqueueTimeUtc` is the corrected property name; `SccheduledEnqueueTimeUtc` remains as an obsolete alias.
- `ConfigureAzureServiceBus` replaces `ConfigerAzureServiceBus`; the old name remains as an obsolete shim and will be removed in the next major version.
- `SecretEndPointAttribute` replaces the misspelled `SecretEnpPointAttribute`, which has been removed.
- `WorkflowEntity.Settings` changes from `Dictionary<string, string>` to `WorkflowSettings?`, which holds the per-workflow failure `Alert`. This is a deliberate breaking change with no `[Obsolete]` alias; blocks-logic adopts it in blocks-logic#380. No data migration is needed: a stored `Settings` that is missing, `null`, `{}` or holds unknown keys still loads, and a default workflow now writes `Settings: { Alert: null }` instead of `Settings: {}`.
- The one incompatible stored shape is a `Settings.Alert` that is neither a document nor null, e.g. `{ "Alert": "text" }`; reading it throws `FormatException`.
- Rules for adding workflow settings: every new property is nullable and null means "use the default"; only add properties, never rename or retype one; every class has `[BsonIgnoreExtraElements]`; enums are stored as numbers.
- `OnboardingApiAccessMiddleware` now reads the root `AllowedApis` only for root cross-tenant requests, caches it for 5 minutes (an empty or missing list included), and answers those requests with `503` and `Retry-After: 30` instead of a `500` when the list cannot be loaded and none has loaded before. A list that was already loaded is now refreshed every 5 minutes instead of only on restart. Its public constructor now throws `ArgumentNullException` for a null `blocksSecret`, and it creates its root MongoDB client when the pipeline is built, so an invalid `DatabaseConnectionString` fails at startup instead of at the first request.
- 4.6.2 removes the Blocks Event Trigger forwarder (breaking): `IBlocksEventTriggerForwarder`, `BlocksEventTriggerMessage`, `BlocksEventCatalogEntry`, `BlocksEventTriggerConstants` and the message clients' forwarder constructors are gone. Message clients no longer forward sends; publish an action with `IActionPublisher` instead.
- 4.6.3: the publisher reads the tenant entry `actions:<name>` (`ActionConstants.ActionKey`, one entry per switched-on action, written by OS) instead of the tenant `actions` list. A tenant `actions` list written by 4.6.2-era OS is ignored.
- The root tenant guard is new and runs in `Audit` unless `RootTenantGuardMode` says otherwise: nothing is refused on upgrade, but root tenant requests that `Enforce` would refuse now log a warning. Set `RootTenantGuardMode=Enforce` per service after marking its console endpoints `[RootConsoleApi]`. blocks-os's own `[RootTenantGuard]` attributes can be removed once it runs in `Enforce`.

## License

MIT. See the repository LICENSE file.
