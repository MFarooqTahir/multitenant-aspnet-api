# Multitenant SaaS API

![.NET](https://img.shields.io/badge/.NET-11-512BD4)
![ASP.NET Core](https://img.shields.io/badge/ASP.NET%20Core-11-512BD4)
![PostgreSQL](https://img.shields.io/badge/PostgreSQL-18-336791)
![EF Core](https://img.shields.io/badge/EF%20Core-11-512BD4)
![Tests](https://img.shields.io/badge/tests-64%20unit%20%2B%20241%20integration-2ea44f)
![CI](https://github.com/MFarooqTahir/multitenant-aspnet-api/actions/workflows/ci.yml/badge.svg)
![Licence](https://img.shields.io/badge/licence-MIT-blue)

A multi-tenant SaaS backend on ASP.NET Core 11, EF Core 11 and PostgreSQL 18. Several
organisations share one deployment and one database, and the tests prove that one tenant can't
read, change or even detect another tenant's data. It also has JWT login with rotating refresh
tokens, three roles, tenant onboarding in a single transaction, rate limiting, health checks,
OpenAPI docs, structured logs, and an integration suite that runs against a real PostgreSQL.

The product is small on purpose: tenants, users, projects and tasks. What matters here is how
isolation is enforced, how login and sessions behave when roles change, and how all of it is
tested.

---

## Demo: two tenants, one project

![Globex receives a 404 for an Acme project](docs/images/isolation-demo.png)

| Request for the same project ID | Expected result |
| --- | --- |
| Acme owner reads the project | 200 OK |
| Globex owner tries GET, PUT and DELETE | 404 Not Found for each request |
| Acme owner reads it again | 200 OK with the original response body |

Start the [Compose demo](#one-command-demo) in another terminal. Run this in PowerShell 7
with the default Compose port (8080). For the local HTTP launch profile, use port 5270.

```powershell
$ErrorActionPreference = 'Stop'
$base = 'http://localhost:8080/api/v1'
function Get-DemoOwnerHeaders($slug) {
    $body = @{ tenantSlug = $slug; email = "owner@$slug.test"; password = 'Demo123!Passw0rd' }
    $login = Invoke-RestMethod "$base/auth/login" -Method Post -ContentType application/json -Body ($body | ConvertTo-Json)
    @{ Authorization = "Bearer $($login.accessToken)" }
}

$acme = Get-DemoOwnerHeaders acme
$globex = Get-DemoOwnerHeaders globex
$new = Invoke-RestMethod "$base/projects" -Headers $acme -Method Post -ContentType application/json -Body '{"name":"Acme Rocket","status":"Active"}' -StatusCodeVariable created
$url = "$base/projects/$($new.id)"
$before = Invoke-WebRequest $url -Headers $acme
"POST $created / $url / acme GET $($before.StatusCode)"
foreach ($method in 'GET','PUT','DELETE') {
    $options = @{}
    if ($method -eq 'PUT') {
        $options = @{ ContentType = 'application/json'; Body = '{"name":"Changed","status":"Archived"}' }
    }
    $response = Invoke-WebRequest $url -Method $method -Headers $globex -SkipHttpErrorCheck @options
    "globex $method $($response.StatusCode)"
    if ($response.StatusCode -ne 404) { throw "Unexpected $method result" }
}
$after = Invoke-WebRequest $url -Headers $acme
if ($before.Content -cne $after.Content) { throw 'Project changed' }
"acme GET $($after.StatusCode) / unchanged"
```

The API returns `404` so the caller cannot distinguish a missing project from one owned by
another tenant. EF Core query filters scope the lookup. A write interceptor checks ownership
and composite foreign keys enforce tenant boundaries for related records.
Run the project and task isolation tests with

```bash
dotnet test tests/Multitenant.IntegrationTests --filter "FullyQualifiedName~TenantIsolation"
```

---

## Contents

1. [Demo](#demo-two-tenants-one-project)
2. [What this project demonstrates](#what-this-project-demonstrates)
3. [Quick start](#quick-start)
4. [Security model](#security-model)
5. [Architecture](#architecture)
6. [API reference](#api-reference)
7. [Configuration](#configuration)
8. [Testing](#testing)
9. [Operations](#operations)
10. [Design decisions](#design-decisions)
11. [Repository layout](#repository-layout)
12. [Known limitations and roadmap](#known-limitations-and-roadmap)
13. [How this was built](#how-this-was-built)
14. [Licence](#licence)

---

## What this project demonstrates

| Capability | Where |
| --- | --- |
| Tenant isolation enforced at five layers, including the database | [Security model](#security-model), [ADR 0003](docs/adr/0003-tenant-isolation.md), `TenantIsolationTests` |
| ASP.NET Core Identity + custom JWT flow, live token invalidation | [ADR 0004](docs/adr/0004-identity-and-tokens.md), `AuthService` |
| Refresh-token rotation with theft (reuse) detection | `RefreshTokenManager`, `AuthLifecycleTests` |
| Atomic session transitions, proved by failure-injection rollback | `AuthService`, `LogoutAllRollsBackTheStampWhenRefreshTokenRevocationFails`, `FailedNewSessionIssuanceRollsBackOldSessionRevocation` |
| Bounded refresh-token retention with a resilient hosted job | [ADR 0015](docs/adr/0015-refresh-token-retention.md), `RefreshTokenCleanupTests` |
| Policy-based authorization with a three-role hierarchy | `Policies`, `AuthorizationRulesTests` |
| EF Core global query filters, composite keys, interceptors, `xmin` concurrency and migrations | `Persistence/` |
| RFC 7807 error modelling with stable machine codes | `GlobalExceptionHandler`, `ProblemDetailsStatusCodePages` |
| Per-tenant and per-IP rate limiting | [ADR 0006](docs/adr/0006-rate-limiting.md), `RateLimitingSetup` |
| Per-tenant feature flags with whitelisted keys | [ADR 0009](docs/adr/0009-per-tenant-feature-flags.md), `TenantFeatureTests` |
| Tenant rename with an immutable login slug | [ADR 0010](docs/adr/0010-tenant-lifecycle-scope.md), `TenantManagementTests` |
| FluentValidation, fail-closed at startup | `Validation/`, `ValidationFilterAssertion` |
| 305 tests: 64 unit + 241 integration, Testcontainers against real PostgreSQL | [Testing](#testing) |
| Clean layering, one-way dependencies, no business logic in controllers | [ADR 0002](docs/adr/0002-layered-solution.md) |
| Docker multi-stage image, compose stack, CI publishing to GHCR and coverage reporting | [Operations](#operations), `.github/workflows/ci.yml` |
| Correlation ids, Serilog JSON logging, optional App Insights | [ADR 0007](docs/adr/0007-observability.md) |

The code prefers plain, explicit implementations over clever abstractions. Each decision that
isn't obvious has an ADR.

---

## Quick start

### Prerequisites

- [.NET SDK 11.0.101](global.json) (`rollForward: latestPatch`)
- Docker Desktop (or any PostgreSQL 18 you own)
- Optional EF CLI: repository-local and pinned (`dotnet tool restore`)

### Run it locally (recommended)

```bash
# 1. One-time: create local configuration (both targets are git-ignored)
cp .env.example .env
cp src/Multitenant.Api/appsettings.Development.json.example \
   src/Multitenant.Api/appsettings.Development.json
openssl rand -base64 48          # paste into JWT_SIGNING_KEY for Docker
#   Windows alternative:
#   $b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
#   [Convert]::ToBase64String($b)

# 2. Start PostgreSQL only. It binds to loopback and keeps data in the postgres-data volume
docker compose up -d postgres

# 3. Run the API. It creates the database, applies migrations and seeds demo data
dotnet run --project src/Multitenant.Api --launch-profile http
```

`.env.example` and `appsettings.Development.json.example` use the same development database
password. If you change `POSTGRES_PASSWORD`, change the connection string to match, because the
API and the container have to agree. The template's signing key and demo password are for local
use only. Don't reuse them anywhere else.

Then open <http://localhost:5270/scalar> and log in as `owner@acme.test` / `Demo123!Passw0rd`.

What happens on first start:

- `src/Multitenant.Api/appsettings.Development.json` (git-ignored, see
  [Configuration](#configuration)) supplies the connection string. It uses the same credentials
  as the compose container, so Docker and `dotnet run` share one database.
- `Database:AutoMigrate=true` applies pending migrations, and creates the database if it
  doesn't exist.
- `Database:SeedDemoData=true` with `Demo:Password` inserts the demo tenants once. Later starts
  find the existing slugs and leave them alone.
- Later runs reuse the same database and data. Only `docker compose down -v` deletes it.

PostgreSQL 18 cannot reuse a PostgreSQL 16 data directory and now stores its cluster under a
major-version subdirectory of `/var/lib/postgresql`. For disposable local data, run
`docker compose down -v` before the first PostgreSQL 18 start. For any data you want to keep,
use `pg_dump`/`pg_restore` or `pg_upgrade` instead.

### Run everything in Docker

```bash
cp .env.example .env       # edit JWT_SIGNING_KEY and passwords
docker compose up --build
```

The API waits for PostgreSQL, then listens on <http://localhost:8080> (Scalar at
<http://localhost:8080/scalar>). The compose stack runs as `Production` by default, so a `500`
never includes exception detail and the console logs JSON. Set
`ASPNETCORE_ENVIRONMENT=Development` in `.env` for readable logs. Demo seeding is off by
default. To turn it on, set `SEED_DEMO_DATA=true` and `DEMO_PASSWORD=<your password>` in `.env`.
Without them the database starts empty, and you create the first tenant with
`POST /api/v1/tenants/onboard`.

### One-command demo

To see the isolation proof in about a minute, add the demo overlay. It seeds two tenants and
leaves the default setup unchanged:

```bash
cp .env.example .env
docker compose -f compose.yaml -f compose.demo.yaml up --build
```

Then log in as `acme`/`owner@acme.test` and `globex`/`owner@globex.test` with
`Demo123!Passw0rd`, create a project as one and request its id as the other. The overlay is for
local use only. Don't use it on a shared deployment.

### Demo accounts

These exist only when you turn demo seeding on. Startup fails if seeding is requested without a
password, and there is no built-in default, so a stack started without these settings has no
accounts with known credentials. Both tenants use the configured `Demo:Password`:

| Tenant | Email | Role |
| --- | --- | --- |
| `acme` | `owner@acme.test` | Owner |
| `acme` | `member@acme.test` | Member |
| `globex` | `owner@globex.test` | Owner |
| `globex` | `member@globex.test` | Member |

### Smoke test

```bash
# Log in
curl -s http://localhost:5270/api/v1/auth/login \
  -H "Content-Type: application/json" \
  -d '{"tenantSlug":"acme","email":"owner@acme.test","password":"Demo123!Passw0rd"}'

# Read the tenant resolved from the token
curl -s http://localhost:5270/api/v1/tenants/current \
  -H "Authorization: Bearer <access-token>"

# Onboard a brand-new tenant in one transaction
curl -s http://localhost:5270/api/v1/tenants/onboard \
  -H "Content-Type: application/json" \
  -d '{"slug":"initech","name":"Initech","ownerEmail":"owner@initech.test","ownerDisplayName":"Initech Owner","ownerPassword":"Password1!aaaa"}'
```

---

## Security model

### Tenant isolation, in depth

One database, many tenants. No single layer is trusted to be the only defence:

1. **The client never supplies the tenant on authenticated calls.** `JwtBearerConfiguration`
   reads `tenant_id` from the validated token and sets the tenant context before any
   tenant-filtered query or tracked write. Anonymous flows find the tenant from the slug, a
   globally unique user id, or the refresh token, never from a header the caller could forge.
   Refresh-token lookup and reuse revocation run before the tenant is known, against the
   unfiltered token table, and every set-based revocation carries an explicit `TenantId`
   predicate.
2. **Reads are filtered.** Once the tenant is set, `AppUser`, `Project`, `WorkItem` and
   `TenantFeature` have global EF Core query filters on `TenantId`. The filters read a property
   on the `DbContext` and never capture a service, because EF caches the model and a captured
   service would freeze the first request's tenant. `RefreshTokens` is deliberately unfiltered.
   Queries on it go by a unique hash or include `TenantId`.
3. **Tracked writes are guarded.** `TenantAuditingInterceptor` stamps the current tenant on
   inserts. It rejects any insert, update or delete aimed at a different tenant, and rejects
   any change to an existing row's `TenantId`. Set-based refresh-token operations skip this
   interceptor, so they carry explicit `TenantId` predicates. Retention is global on purpose.
4. **The database enforces it too.** Composite foreign keys on `(TenantId, Id)` cover projects,
   task assignees and refresh tokens. `CK_WorkItems_AssigneeTenant` requires both assignee
   columns to be set together and `AssigneeTenantId` to equal `TenantId`. This check is needed
   because a composite key with MATCH SIMPLE skips the reference check when any column is NULL.
   Cross-tenant links are impossible even through raw SQL.
5. **The API hides existence.** A cross-tenant id returns `404`, never `403`, so the response
   doesn't confirm that the resource exists.

Every `IgnoreQueryFilters()` call is deliberate, easy to grep for, and paired with an explicit
`TenantId` predicate wherever the tenant is known (login, refresh, security-stamp validation,
seeding). The one exception is `ConfirmEmailAsync`. It looks the user up by a globally unique id
because the tenant isn't known until the row is found, and it still requires a valid per-user
token.

### Authentication and sessions

| Token | Properties |
| --- | --- |
| Access | HMAC-SHA256 JWT, 15 minutes by default (`Jwt:AccessTokenMinutes`, 1–120), 30 s clock skew. Claims: `sub`, `tenant_id`, `tenant_slug`, `email`, `name`, `role`, `sstamp`, `jti`. |
| Refresh | 256 bits of CSPRNG, URL-safe, stored only as a SHA-256 hash, 30-day lifetime, belongs to a token *family*. |

- **Live invalidation.** Every authenticated request re-checks the user, compares the `sstamp`
  claim with the stored security stamp, and compares the `role` claim with the current role.
  Role changes, logout-everywhere and password resets apply immediately instead of at expiry.
- **Rotation with reuse detection.** Refreshing revokes the old token and issues a new one in
  the same family. Presenting an already-revoked token counts as theft, so the API revokes the
  whole family and rejects the request.
- **Atomic session changes.** Logout-all, refresh rotation and new-session issuance each change
  the security stamp, revoke refresh tokens and insert a token in one transaction. If the
  database fails partway, the whole change rolls back and no half-valid session is left behind.
- **One lockout for both factors.** The password check and the TOTP or recovery-code check share
  Identity's counters, so a locked account can't finish a 2FA challenge even with the right
  code. Logout only revokes a token the caller owns.
- **No caching of token responses.** Login, refresh, 2FA setup, 2FA enable and 2FA verify return
  `Cache-Control: no-store` and `Pragma: no-cache`.
- **Single session by default.** With `Auth:SingleSessionPerUser=true`, a login rotates the
  stamp and revokes every other refresh token, so only the newest session survives. Set it to
  `false` to allow several devices.
- **Per-tenant email addresses.** `RequireUniqueEmail=false`. The same email can exist in
  different tenants, and uniqueness is enforced on `(TenantId, NormalizedEmail)`.

### Identity feature flags

Both flows are fully implemented and off by default, so local development stays simple:

| Setting | Default | Effect when `true` |
| --- | --- | --- |
| `Identity:RequireConfirmedEmail` | `false` | Login and refresh require a confirmed email (`403 email_not_confirmed`) |
| `Identity:EnableTwoFactor` | `false` | Enable TOTP setup/enable/disable/verify and require a challenge at login; endpoints stay routed but return `404 feature_disabled` when false |

Two ordering details matter:

- The confirmation check runs after the password succeeds, and a login for an unknown account
  still computes a dummy password hash. Response codes and timing therefore don't reveal
  whether an address is unconfirmed or doesn't exist.
- Refresh applies the same check, so a session created while confirmation was optional can't
  outlive the flag being switched on.

Confirmation links work even with the flag off. The token travels in the URL fragment, and the
`/confirm-email` page strips the fragment and then POSTs `{ "userId", "token" }` in the request
body, never in a query string. Proxies and `Referer` headers never see the token. Resend always
returns `202`, so its status can't be used to find out which addresses exist. Email is sent
inline, so response time can still leak that information. An outbox is the planned fix.

### Authorization

| Role | Capabilities |
| --- | --- |
| `Owner` | Everything: manage Owners, users, projects, tasks; last-Owner protection |
| `Admin` | Manage users (except Owners), manage projects, delete tasks |
| `Member` | Read tenant data, create and update tasks |

- Policies live in `Policies` (`manage_tenant`, `owner_only`, `member`). Business rules such as
  "the last Owner can't be demoted or deleted" live in `UserService`, not in controllers.
- That last-Owner rule holds under concurrency. It runs in a transaction that holds a row lock
  on the tenant, so two simultaneous demotions can't both pass. User creation, registration,
  tenant rename and feature changes take the same lock and then re-read the caller's current
  role.
- `POST /auth/register` adds a `Member` to the caller's own tenant and requires Owner or
  Admin. Anonymous joining by slug isn't supported, because a slug is not a credential
  ([ADR 0008](docs/adr/0008-admin-only-registration.md)). If a product needs public sign-up,
  use signed invites or an email-domain allow-list.
- **Feature switches are per tenant.** An Owner can turn off a whitelisted capability for their
  tenant (`task_assignment` today). A disabled capability returns `404` with its own error
  code, and a tenant with no override keeps the default, which is enabled
  ([ADR 0009](docs/adr/0009-per-tenant-feature-flags.md)).

### Error contract

Every error is `application/problem+json` with a stable machine-readable `code`, plus `traceId`
and `correlationId`:

| Status | Codes (examples) | Meaning |
| --- | --- | --- |
| 400 | `validation_failed`, `invalid_confirmation_token`, `invalid_request` | Invalid body, query or credential token |
| 401 | `invalid_refresh_token`, `invalid_two_factor_challenge` | Bad or expired credentials |
| 403 | `email_not_confirmed`, `role_not_allowed`, `tenant_mismatch`, `self_role_change` | Authenticated but not allowed |
| 404 | `feature_disabled`, missing/foreign resource | Unknown or cross-tenant target |
| 409 | `email_taken`, `last_owner`, `slug_taken`, `concurrency_conflict` | Conflict with existing state or a stale write |
| 413 | `payload_too_large` | Request body exceeds the endpoint limit |
| 415 | `unsupported_media_type` | Unsupported request content type |
| 429 | `rate_limited` | Budget exhausted (`Retry-After` included) |

Stack traces are only returned in Development.

---

## Architecture

Four projects, one-way dependencies:

```mermaid
flowchart TD
    Api["Multitenant.Api<br/>HTTP · auth pipeline · OpenAPI"]
    Infra["Multitenant.Infrastructure<br/>EF Core · Identity · JWT · email"]
    App["Multitenant.Application<br/>contracts · abstractions · validation"]
    Domain["Multitenant.Domain<br/>entities · invariants"]
    Api --> Infra --> App --> Domain
```

- **Domain** holds entities, invariants, enums and domain errors. It depends on nothing except
  the Identity base classes used for persistence.
- **Application** defines what the system can do (`IAuthService`, `ITenantService` and so on),
  the shapes that cross the boundary, validators and options. It doesn't reference EF Core or
  ASP.NET Core.
- **Infrastructure** is the only project that knows about PostgreSQL, Npgsql, the Identity
  stores, SMTP and JWT signing.
- **Api** is a thin entry point. Controllers translate HTTP into calls on Application
  interfaces, the pipeline handles cross-cutting concerns, and controllers hold no business
  logic.

[docs/architecture.md](docs/architecture.md) has diagrams of the request pipeline, the login
and validation sequence, the refresh-token lifecycle, the isolation layers and the ER model
(including the check constraint).

There is one type per file, and namespaces mirror the folder tree. Mapping is hand-written, with
no AutoMapper. Each job has one implementation: one tenant context, one user-creation path
(`UserProvisioningService`), one password policy and one problem-details factory.

---

## API reference

Base path `/api/v1`. All timestamps are UTC. Versioned routes and an OpenAPI document per
version at `/openapi/v1.json`; interactive docs at `/scalar`.

![Scalar API reference showing the Tenants endpoints](docs/images/scalar-ui.png)

### Auth

| Method | Route | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/auth/login` | anonymous, IP-limited | Password login; returns tokens or a 2FA challenge |
| POST | `/auth/register` | Owner/Admin | Add a `Member` to your own tenant (`403 tenant_mismatch` otherwise) |
| POST | `/auth/refresh` | anonymous, global budget | Rotate the refresh token, issue a new pair |
| POST | `/auth/logout` | bearer | Revoke one refresh token |
| POST | `/auth/logout-all` | bearer | Revoke all sessions and access tokens |
| POST | `/auth/confirm-email` | anonymous | Complete confirmation (`{ userId, token }` body) |
| POST | `/auth/resend-confirmation` | anonymous, IP-limited | Re-send the confirmation email (always `202`) |
| POST | `/auth/2fa/setup` | bearer | Rotate and return a new authenticator key; rejects already-enrolled users |
| POST | `/auth/2fa/enable` | bearer | Verify the first TOTP code, return recovery codes |
| POST | `/auth/2fa/disable` | bearer | Verify a code, disable 2FA |
| POST | `/auth/2fa/verify` | anonymous, IP-limited | Complete a 2FA login |

### Tenants

| Method | Route | Auth | Purpose |
| --- | --- | --- | --- |
| POST | `/tenants/onboard` | anonymous, IP-limited | Provision tenant + owner + starter data in one transaction |
| GET | `/tenants/current` | member | The tenant resolved from the token |
| PUT | `/tenants/current` | Owner | Rename the current tenant (the slug is immutable) |
| GET | `/tenants/current/features` | member | Effective per-tenant feature switches |
| PUT | `/tenants/current/features/{key}` | Owner | Enable or disable a whitelisted feature for this tenant |
| GET | `/tenants/{id}` | member | Your own tenant by id (the onboarding `Location` target); other ids → `404` |

### Users

| Method | Route | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/users/me` | member | Current profile |
| GET | `/users` | Owner/Admin | Paged list (`page`, `pageSize`, `search`, `role`, `isActive`, `sort`) |
| GET | `/users/{id}` | Owner/Admin | One user in the current tenant |
| POST | `/users` | Owner/Admin | Create a user with a chosen role (only Owners may create Owners) |
| PATCH | `/users/{id}/role` | Owner/Admin | Change a role; invalidates existing access tokens immediately |
| DELETE | `/users/{id}` | Owner/Admin | Delete a user (last-Owner protection) |

### Projects and tasks

| Method | Route | Auth | Purpose |
| --- | --- | --- | --- |
| GET | `/projects` | member | Paged list (`search`, `status`, `sort`) |
| GET | `/projects/{id}` | member | One project |
| POST | `/projects` | Owner/Admin | Create |
| PUT | `/projects/{id}` | Owner/Admin | Update |
| DELETE | `/projects/{id}` | Owner/Admin | Delete (cascades to tasks) |
| GET | `/tasks` | member | Paged list (`search`, `status`, `priority`, `projectId`, `assigneeUserId`, `dueBefore`, `dueAfter`, `sort`) |
| GET | `/tasks/{id}` | member | One task |
| GET | `/projects/{projectId}/tasks` | member | Tasks of one project (unknown or cross-tenant id → `404`) |
| POST | `/projects/{projectId}/tasks` | member | Create a task (any member) |
| PUT | `/tasks/{id}` | member | Update a task |
| DELETE | `/tasks/{id}` | Owner/Admin | Delete a task |

### Platform

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/health`, `/health/live`, `/health/ready` | Anonymous health checks with a separate per-IP budget |
| GET | `/openapi/v1.json` | Versioned OpenAPI document |
| GET | `/scalar` | Interactive API docs |
| GET | `/confirm-email` | Page served for emailed confirmation links |

**Conventions.** Pagination uses `page` and `pageSize`. The page number is capped at 10,000 and
the page size at 100. Sorting uses `field` for ascending and `-field` for descending, limited to
a whitelist per resource. Search is case-insensitive (`ILIKE`) and treats `%`, `_` and `\` as
literal characters. Name, title, display-name and description lengths are checked after
trimming, while search and email limits apply to the raw input. Passwords must be 12 to 128
characters. JSON bodies are capped at 64 KiB, or 16 KiB on credential and onboarding
endpoints. A validation failure returns `400` with the code `validation_failed` and details per
field. Startup fails if any endpoint has no registered validator, so validation can't be
skipped by accident.

---

## Configuration

Configuration follows the usual ASP.NET Core order: `appsettings.json`, then the environment's
`appsettings*.json`, then environment variables, then user secrets in Development. No secret is
committed. `appsettings.Development.json` and `.env` are git-ignored, and `Jwt:SigningKey`,
`ConnectionStrings:Postgres` and `Demo:Password` ship empty. Startup fails with a clear error
if a required value is missing.

| Setting | Default | Notes |
| --- | --- | --- |
| `AllowedHosts` | `localhost` | Must be explicit outside Development; startup throws on `*` |
| `ConnectionStrings:Postgres` | empty | **Required** |
| `Jwt:Issuer` / `Jwt:Audience` | `multitenant-aspnet-api` | Validated on every token |
| `Jwt:SigningKey` | empty | **Required**, minimum 32 characters |
| `Jwt:AccessTokenMinutes` | `15` | 1–120 |
| `Auth:SingleSessionPerUser` | `true` | New login/refresh invalidates older sessions |
| `Auth:RefreshTokenDays` | `30` | Refresh-token lifetime |
| `Auth:RefreshTokenCleanup:Enabled` | `true` | Runs the in-process retention job; disabled in integration tests |
| `Auth:RefreshTokenCleanup:IntervalHours` | `24` | 1–168 hours between passes (plus one pass at startup) |
| `Auth:RefreshTokenCleanup:RetentionDays` | `30` | 1–365 days to keep expired/revoked rows for investigation |
| `Auth:RefreshTokenCleanup:BatchSize` | `1000` | 100–10,000 rows per delete statement |
| `Auth:RefreshTokenCleanup:MaxBatchesPerPass` | `100` | 1–100 batches per startup/scheduled pass |
| `Auth:PublicBaseUrl` | `http://localhost:8080` | Builds confirmation links; HTTPS required except on loopback |
| `Auth:TwoFactorChallengeMinutes` | `5` | Lifetime of a 2FA challenge token |
| `Identity:RequireConfirmedEmail` | `false` | Gate login/refresh on a confirmed email |
| `Identity:EnableTwoFactor` | `false` | Enable TOTP; endpoints return `404 feature_disabled` when disabled |
| `Email:Provider` | `Logging` | `Logging` or `Smtp` |
| `Email:FromAddress` / `FromName` | `no-reply@multitenant.local` / `Multitenant API` | Sender identity |
| `Email:Smtp:Host` | empty | Required when the provider is `Smtp` |
| `Email:Smtp:Port` / `UseStartTls` | `587` / `true` | Port 1–65535; non-Development requires TLS except for loopback SMTP |
| `Email:Smtp:Username` / `Password` | empty | Optional SMTP auth; username and password must be configured together |
| `RateLimiting:Tenant:PermitLimit` / `WindowSeconds` | `120` / `60` | Per-tenant budget |
| `RateLimiting:Auth:PermitLimit` / `WindowSeconds` | `10` / `60` | Per-IP budget on auth endpoints |
| `Database:AutoMigrate` | `false` | Apply migrations on startup (dev/demo) |
| `Database:SeedDemoData` | `false` | Seed the `acme`/`globex` demo tenants; roles are always ensured; requires `Demo:Password` |
| `Demo:Password` | empty | Password for seeded demo users |
| `Cors:AllowedOrigins` | `[]` | Empty disables CORS; explicit HTTPS origins (HTTP loopback allowed), credentials disabled |
| `ForwardedHeaders:Enabled` | `false` | Trust proxies/networks so rate limiting and logs see the real client IP |
| `ForwardedHeaders:ForwardLimit` | `1` | Number of proxies to walk, 1–20 |
| `Serilog:MinimumLevel:*` | `Information` | Standard Serilog overrides |
| `Serilog:AzureMonitor:ConnectionString` | empty | Also send logs to Application Insights outside Development |

For local `dotnet run`, copy the tracked sanitized template:

```bash
cp src/Multitenant.Api/appsettings.Development.json.example \
   src/Multitenant.Api/appsettings.Development.json
```

`Auth:PublicBaseUrl` must match the URL the API listens on, or confirmation links point at the
wrong port. Outside development it must be HTTPS, and plain HTTP is accepted only for loopback
hosts. The template values are for local development. In production, load them from a secret
store.

### Migrations

The schema starts from a squashed `InitialCreate` migration. After that, `TenantFeatures` adds
the feature table, `RefreshTokenIntegrityAndRetention` swaps the refresh-token foreign key for
the tenant-safe composite key and adds retention indexes, and `OptimisticConcurrencyTokens`
records a model change that needs no DDL. To change the schema, edit the model and add a
migration:

```bash
dotnet tool restore
dotnet tool run dotnet-ef migrations add <Name> \
  --project src/Multitenant.Infrastructure \
  --startup-project src/Multitenant.Infrastructure \
  --output-dir Persistence/Migrations

dotnet tool run dotnet-ef database update \
  --project src/Multitenant.Infrastructure \
  --startup-project src/Multitenant.Infrastructure
```

The design-time factory reads the API's `appsettings*.json` files and then applies environment
variables, so `ConnectionStrings__Postgres` wins over local JSON. It falls back to the documented
loopback Development connection string only when no value is configured.

---

## Testing

Run the tests with one command: `dotnet test multitenant-aspnet-api.slnx` (Docker required).

**305 tests: 64 unit and 241 integration.** The data layer is never mocked and there is no
in-memory database. Integration tests run against a real PostgreSQL 18 container through
Testcontainers.

```bash
dotnet test multitenant-aspnet-api.slnx          # everything (Docker required)
dotnet test tests/Multitenant.UnitTests           # milliseconds, no infrastructure

# The isolation proof: two tenants, then 404s across the boundary
dotnet test tests/Multitenant.IntegrationTests --filter "FullyQualifiedName~TenantIsolation"
```

**Unit tests** cover domain invariants (slug, password and feature rules), pagination/sorting,
literal search escaping, user-name generation, design-time configuration precedence, the tenant
write interceptor, claim/2FA-challenge generation and refresh-token hashing.

**Integration tests** boot the real API via `WebApplicationFactory` and cover:

- tenant isolation for projects, tasks and users, including cross-tenant writes and
  project-scoped task lists;
- database integrity for composite foreign keys, assignee constraints and refresh-token ownership;
- JWT live-validation negatives (claims, signature, algorithm, expiry, stamp, role, tenant and
  email-confirmation state);
- project/task CRUD, cascades and stale-write conflicts through PostgreSQL `xmin`;
- cross-tenant task-assignee rejection at the database level, including the NULL-column bypass;
- refresh rotation, reuse detection, family revocation, expiry and concurrent rotation;
- logout-all rollback when refresh-token revocation fails (failure injection with a Postgres trigger);
- new-session issuance rollback when the refresh-token insert fails;
- unknown tenant/user login responses stay identical;
- refresh-token retention deletes only expired/long-revoked rows and keeps fresh sessions;
- logout scoping (a caller cannot revoke another user's refresh token);
- the last-Owner guard under concurrent cross-demotions (one request wins, the other gets
  `409 last_owner` or `401`, and one Owner remains);
- single-session enforcement and the multi-device path (`SingleSessionPerUser=false`);
- role-change invalidation and refreshed role claims;
- logout, logout-all, and lockout after repeated bad passwords;
- registration (admin-only, cross-tenant slug rejection), duplicate emails, the role matrix;
- email confirmation end-to-end with a captured email sender, and resend behaviour;
- two-factor setup rotation, purpose/expiry/stamp binding, enable, login challenge, single-use
  recovery codes, disable and lockout;
- paging, sorting, search and status/priority/date filters;
- model-binding and FluentValidation failures sharing one `validation_failed` contract;
- per-tenant feature switches, including the assignment block and tenant-scoped overrides;
- tenant rename permissions and the immutable slug;
- per-IP, per-tenant and session-maintenance rate-limiting behaviour, including the
  separate health-check budget;
- startup configuration validation (JWT key, email provider/TLS, CORS, forwarded proxies, HTTPS
  public base URL and nested option bounds);
- health checks, OpenAPI 3.2 (including the bearer scheme), 404/405/413/415 handling, request-size
  limits, security headers/CORS exposure, correlation ids, query-string log redaction and the
  problem-details shape.

Docker must be running for the integration suite. One shared fixture starts a single container
per run, and each test onboards its own tenants with unique slugs, so tests don't collide. Once
the image is cached, the suite takes about a minute.

---

## Operations

### Docker

- The multi-stage `Dockerfile` runs as the non-root `$APP_UID` user on a digest-pinned
  `mcr.microsoft.com/dotnet/aspnet:11.0.1` image and serves plain HTTP on port 8080. Terminate
  TLS at your ingress and configure `ForwardedHeaders` so the app sees the original scheme and
  client IP. Without an HTTPS port, the built-in redirection middleware doesn't redirect.
- The pinned Ubuntu 26.04 runtime needs a glibc update for
  [CVE-2026-136270](https://ubuntu.com/security/CVE-2026-136270). The Dockerfile upgrades
  only the three installed glibc packages and checks the minimum patched version. When
  updating the base digest, remove this step once the base includes the fix and CI passes.
- `compose.yaml` binds both PostgreSQL and the API to `127.0.0.1` and keeps data in the
  `postgres-data` volume. The demo overlay seeds accounts with known passwords, so the loopback
  binding is what keeps it safe. The default database password is for development only.
  Override `POSTGRES_PASSWORD` for anything shared.
- Compose requires `JWT_SIGNING_KEY` for every command, because it validates the whole file even
  when you only start PostgreSQL. The example key is safe only because of the loopback binding.
  Generate a real key before putting the API behind a proxy.
- `compose.yaml` defaults `ASPNETCORE_ENVIRONMENT` to `Production`. `compose.demo.yaml` is a
  local overlay that turns on demo seeding with a known password.
- `.dockerignore` keeps `.env` and environment-specific settings out of the build context, so
  local credentials never end up in an image layer. The image makes `/app` read-only. The
  Compose service also uses a read-only root filesystem, drops all capabilities, sets
  `no-new-privileges` and mounts a persistent volume for the Data Protection keys.

### Production checklist

- `Database:AutoMigrate=false`; run migrations as an explicit release step.
- `Database:SeedDemoData=false`.
- `AllowedHosts` set to the public host names (startup fails on `*`).
- `ConnectionStrings__Postgres` and `Jwt__SigningKey` from the platform secret store.
- `Auth:PublicBaseUrl` set to the public HTTPS URL used in confirmation links.
- `Email:Provider=Smtp` with StartTLS (or an equivalent provider-specific `IEmailSender`).
- `Cors:AllowedOrigins` contains only the browser origins that need access; wildcard and
  non-loopback HTTP origins are rejected at startup.
- A shared Data Protection key ring (Redis, Key Vault or a persistent volume) when you run more
  than one replica, because confirmation tokens are signed with it.
- At least two replicas behind a load balancer. Rate-limiter state is per process, and Data
  Protection keys stay local until you configure a shared key ring.

### CI/CD

`.github/workflows/ci.yml`:

1. **build-test** does a locked restore with the NuGet cache, a Release build, the unit tests,
   the integration tests on GitHub-hosted Ubuntu runners (Docker is available for
   Testcontainers), and the coverage reports with an HTML and Cobertura summary. It then builds
   the container image and scans it with Trivy for HIGH and CRITICAL findings.
2. **security-scan** runs Gitleaks over the repository and its history. A separate check fails
   if the git-ignored Development settings file is ever tracked.
3. **publish-image** runs on pushes to `main` or `master` and on `v*.*.*` tags. It builds and
   pushes `ghcr.io/<owner>/<repo>` with branch, SHA and semver tags, plus `latest` for the
   default branch.

The latest release is **`v1.1.0`**, which produces the container tags `1.1.0` and `1.1`. The
tests need no repository secrets, and the image push uses the workflow's default `GITHUB_TOKEN`
with `packages: write`. Dependabot opens weekly PRs for GitHub Actions and Docker images. NuGet
updates are manual for now, because Dependabot doesn't reliably regenerate the lock files of
dependent projects. To update packages, bump `Directory.Packages.props`, run
`dotnet restore multitenant-aspnet-api.slnx --force-evaluate`, and commit every changed
`packages.lock.json`.

### Observability

- **Correlation.** Every request carries an `X-Correlation-Id`, either accepted from the caller
  or generated. It is limited to `[A-Za-z0-9._-]`, echoed on the response, added to the Serilog
  context, and included in problem details next to ASP.NET's `traceId`.
- **Tenant and user context.** After authentication, `TenantId` and `UserId` go into the
  Serilog context, so one query can pull out a single tenant's requests.
- **Request logging.** Each request logs the method, the path without the query string, the
  final status and the elapsed time. The logger wraps exception handling, so a handled `404`
  logs as a `404` warning instead of an intermediate `500` error. Responses with a `5xx` status
  log at Error.
- **Browser headers.** `nosniff`, `no-referrer` and frame denial apply to every response. The
  confirmation page also gets its own CSP.
- **Refresh-token retention.** The cleanup job logs how many rows it deleted. If a pass fails,
  it logs a warning and tries again next time, and the API keeps running.
- **Environments.** Development logs readable text to the console. Everywhere else the API
  writes compact JSON to stdout, which CloudWatch Logs and Azure Log Analytics ingest directly.
- **Application Insights.** Outside Development, set `Serilog:AzureMonitor:ConnectionString` and
  logs also go to Application Insights, where you can query them with KQL.
- **Errors.** Handled exceptions log at Warning and unhandled ones at Error. Clients never get a
  stack trace outside Development.

---

## Design decisions

| ADR | Decision |
| --- | --- |
| [0001](docs/adr/0001-record-architecture-decisions.md) | Record architecture decisions, kept current |
| [0002](docs/adr/0002-layered-solution.md) | Layered solution with a thin API |
| [0003](docs/adr/0003-tenant-isolation.md) | Tenant isolation in one database |
| [0004](docs/adr/0004-identity-and-tokens.md) | Identity with custom JWTs and rotating refresh tokens |
| [0005](docs/adr/0005-identity-feature-flags.md) | Email confirmation and 2FA are opt-in |
| [0006](docs/adr/0006-rate-limiting.md) | Per-tenant rate limiting with the built-in limiter |
| [0007](docs/adr/0007-observability.md) | Structured logging and RFC 7807 errors |
| [0008](docs/adr/0008-admin-only-registration.md) | Registration is a tenant-admin action |
| [0009](docs/adr/0009-per-tenant-feature-flags.md) | Per-tenant feature flags as kill switches |
| [0010](docs/adr/0010-tenant-lifecycle-scope.md) | Tenant lifecycle stays tenant-scoped |
| [0011](docs/adr/0011-central-package-management.md) | Central Package Management for NuGet versions |
| [0012](docs/adr/0012-dotnet-version-target.md) | Superseded: staying on .NET 10 LTS |
| [0013](docs/adr/0013-dotnet-11-with-ef-core-10.md) | Superseded data-stack pin; OpenAPI constraint remains |
| [0014](docs/adr/0014-dotnet-11-data-stack.md) | Complete the .NET 11 data-stack migration |
| [0015](docs/adr/0015-refresh-token-retention.md) | Bounded refresh-token retention with a hosted cleanup job |
| [0016](docs/adr/0016-optimistic-concurrency.md) | Optimistic concurrency for projects and tasks via PostgreSQL `xmin` |
| [0017](docs/adr/0017-openapi-3-and-postgresql-18.md) | OpenAPI 3.2 and PostgreSQL 18 migration |

### Toolchain: .NET 11 servicing release, stable packages only

The application, the ASP.NET Core packages, the data stack, the OpenAPI generator and the API
documentation UI all use stable releases that support .NET 11. Nothing is a preview, RC or
beta. `Asp.Versioning.Mvc` and `Asp.Versioning.ApiExplorer` stay on their latest stable line,
10.2.1, for URL-segment versioning. I removed the `Asp.Versioning.OpenApi` bridge because it is
incompatible.

| Dependency | Version | Why |
| --- | --- | --- |
| SDK / TFM | `11.0.101` / `net11.0` | .NET 11 servicing release |
| ASP.NET Core packages (`JwtBearer`, `Mvc.Testing`) | `11.0.1` | .NET 11 servicing release |
| EF Core + Identity/health-check integrations | `11.0.1` | Stable Npgsql 11 provider is available |
| `Npgsql.EntityFrameworkCore.PostgreSQL` | `11.0.0` | Supports PostgreSQL 18 |
| `Microsoft.AspNetCore.OpenApi` | `11.0.1` | Built-in OpenAPI 3.2 generator |
| `Asp.Versioning.Mvc` / `.ApiExplorer` | `10.2.1` / `10.2.1` | Stable URL-segment versioning and route substitution |
| `Scalar.AspNetCore` | `3.5.0` | Stable .NET 10+ API reference UI |
| `MailKit` | `5.1.0` | Stable request-based SMTP API |

Other dependencies stay on their current stable majors (`Serilog.AspNetCore` 11.0.1,
`Testcontainers` 4.17.0). [ADR 0014](docs/adr/0014-dotnet-11-data-stack.md) records the
data-stack move, and [ADR 0017](docs/adr/0017-openapi-3-and-postgresql-18.md) records the move
to OpenAPI 3.2 and PostgreSQL 18.

### What changes at 10x scale

Today the design runs on one node with one database. At ten times the load I would change this:

- **Rate limiting** would move to a Redis-backed limiter so replicas share one budget.
- **Tenant data** would stay in one database until contention shows up. I would add read
  replicas and per-tenant statement timeouts first, and move the largest tenants to their own
  schemas only if a few of them dominate. The Application contracts wouldn't change.
- **The per-request stamp and role lookup**, one indexed read today, would get a short-lived
  cache keyed by user and stamp, cleared on role change and logout.
- **Email and other side effects** would go through an outbox and a background worker.
- **Refresh-token cleanup** would move from the in-process daily timer to an external scheduler
  or a PostgreSQL advisory lock, once duplicate passes across replicas become wasteful.
- **Observability** would add service-level objectives and sampling to the optional OpenTelemetry export.

---

## Repository layout

```text
.
├── .github/workflows/ci.yml           build, test, build image, publish to GHCR
├── .config/dotnet-tools.json           pinned local EF CLI
├── .dockerignore                      keeps local secrets out of the image
├── .env.example                       compose environment template
├── README.md                          product, API and setup guide
├── AGENTS.md                          agent rules: invariants, migrations, provisioning
├── compose.yaml                       PostgreSQL + API for local runs
├── compose.demo.yaml                  local-only demo overlay (seeds acme/globex)
├── Directory.Packages.props           central NuGet versions (CPM)
├── Directory.Build.props              shared compiler/analyser settings
├── global.json                        SDK pin
├── multitenant-aspnet-api.slnx
├── docs/
│   ├── architecture.md                diagrams: context, pipeline, ER, refresh states
│   ├── images/                        demo screenshots used by this README
│   └── adr/                           architecture decision records
├── src/
│   ├── Multitenant.Api/               controllers, endpoints, middleware, filters, rate limiting, Program
│   ├── Multitenant.Application/
│   │   ├── Abstractions/              one interface per file (Identity, Messaging, Tenancy)
│   │   ├── Common/                    paging, sorting, password policy, claim names
│   │   ├── Configuration/             one options class per file, grouped by section
│   │   ├── Contracts/                 one DTO per file, grouped by feature
│   │   ├── Errors/                    AppException + one file per exception
│   │   └── Validation/                one validator per file, grouped by feature
│   ├── Multitenant.Domain/            entities and invariants (one type per file)
│   └── Multitenant.Infrastructure/
│       ├── Email/                     logging + SMTP senders
│       ├── Identity/                  AuthService, token manager, retention, provisioning, JWT setup
│       ├── Persistence/               DbContext, interceptor, initializer, migrations
│       ├── Services/                  tenant, user, project and task services
│       └── Tenancy/                   TenantContext
└── tests/
    ├── Multitenant.UnitTests/         fast domain/unit coverage
    └── Multitenant.IntegrationTests/  WebApplicationFactory + Testcontainers
```

**Conventions.** Each public type has its own file, folders group by concern, and namespaces
mirror the folder tree. Interfaces live in `Application/Abstractions` and implementations in
`Infrastructure`. NuGet versions are set once in `Directory.Packages.props`, so a package
reference never carries a `Version` attribute, and committed `packages.lock.json` files pin the
full dependency graph. The build treats warnings as errors with
`AnalysisLevel=latest-recommended`, so it must be warning-free, and
`dotnet format --verify-no-changes` must pass.

---

## Known limitations and roadmap

These are scope cuts I chose, not things I missed:

- **No public sign-up.** `POST /auth/register` is admin-only. If you need public sign-up, add
  an invite or email-domain allow-list flow.
- **Refresh-token retention runs in-process.** The job deletes expired rows daily by default.
  It is safe across replicas, but replicas may repeat the same pass. At larger scale, move the
  schedule to an external job or add a PostgreSQL advisory lock
  ([ADR 0015](docs/adr/0015-refresh-token-retention.md)).
- **Rate limiting is in-process.** Limits apply per replica until a shared Redis limiter
  replaces it.
- **Upstream test-host leak.** ASP.NET Core 11's `RateLimitingMiddleware` doesn't dispose its
  partitioned limiters yet (`dotnet/aspnetcore#66434`, `#69509`). Production runs one host, but
  repeated `WebApplicationFactory` hosts can stay in memory during a test run.
- **Permissions are role-based, not per resource.** Project-level membership would be a natural
  next step.
- **No audit table.** Security events are logged but not stored as domain records.
- **Email templates are inline strings,** not a templating system.
- **No ETags or `If-Match`.** Project and task writes use PostgreSQL `xmin` for optimistic
  concurrency and return `409 concurrency_conflict` on a stale write. Clients can't send an
  expected version yet ([ADR 0016](docs/adr/0016-optimistic-concurrency.md)).
- **Email is sent inline.** A slow SMTP server holds the request open. An outbox with a
  background worker is the next reliability fix.
- **2FA challenges are bound to the security stamp but aren't one-time.** With
  `SingleSessionPerUser=false`, a challenge and a valid code can be reused during the
  challenge's short lifetime.
- **Public onboarding is limited per IP and per process.** Before exposing it to untrusted
  traffic, add distributed limits, invite proof or a CAPTCHA.
- **An old development key is in Git history.** It has been rotated. Removing it needs a
  coordinated history rewrite. CI secret scanning now prevents new leaks.
- **Tenant lifecycle is tenant-scoped on purpose.** Owners can rename their tenant, but there is
  no tenant list and no self-service deactivation. The API has no platform administrator, a
  list would reveal which other tenants exist, and an irreversible lockout needs an operator
  model first ([ADR 0010](docs/adr/0010-tenant-lifecycle-scope.md)). Anonymous onboarding is the
  one exception. A duplicate slug returns `409 slug_taken` so the caller can pick another name,
  and no tenant data is disclosed.

---

## How this was built

I built this with an AI coding assistant. It helped with scaffolding, first drafts of code,
tests and documentation, and code review. I set the requirements, made the architecture
decisions, reviewed what it wrote, and ran the tests. The ADRs record the reasoning behind
those decisions.

You can check the result without trusting that account. Read the ADRs, run the tests, and look
at the code.

---

## Licence

[MIT](LICENSE)

## Optional local OpenTelemetry

The tenant-api service emits HTTP duration by status class and PostgreSQL command duration. Existing Serilog request events carry trace context. Keep AllowedHosts restricted to the hostname used by the client.

Set OTEL_EXPORTER_OTLP_ENDPOINT to http://127.0.0.1:14317 and OTEL_EXPORTER_OTLP_PROTOCOL to grpc in the application process to use the [local observability lab](https://github.com/MFarooqTahir/azure-terraform-dotnet). Leave the endpoint unset for standalone operation. Only send synthetic traffic to the local collector. The SDK exports traces and metrics. Driver statements, parameters and exception messages are omitted. The lab checks the HTTP response with the collector offline.
