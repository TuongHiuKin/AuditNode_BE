# AuditNode System Architecture

## Current backend architecture (September 2026)

The backend preserves Clean Architecture boundaries: domain entities and invariants do not depend on infrastructure; application DTOs/interfaces define use cases; infrastructure implements EF Core repositories and external identity services; API controllers and middleware translate HTTP/authentication concerns.

### Authentication and catalog boundary

The custom `/api/v1/auth` gateway lets the frontend keep its own login/register UI. Identity is now owned by the API itself (ASP.NET Core Identity): the gateway verifies credentials against the local user store, issues self-signed short-lived access tokens, and stores the refresh token only in the secure HttpOnly `auditnode.refresh_token` cookie. JWT bearer validation still protects application APIs. Configuration is supplied through the `Identity:*` keys; secrets are never documented or hard-coded.

After authentication, the `sub`/name-identifier claim selects the actor. Mutable inventory is partitioned by `owner_user_id`; the runtime has no `WorkspaceMiddleware`, `X-Workspace-Id`, or workspace-membership lookup. Owners can delegate labeled subsets through direct Viewer/Editor Label Grants. Anonymous share tokens are revocable Viewer-only capabilities and do not establish an authenticated owner context. Owner-consistent keys, foreign keys, queries, and service authorization form the persistence boundary.

The API persists its ASP.NET Core Data Protection key ring to a filesystem directory (`DataProtection:KeysPath`, defaults to the relative `data-protection-keys`; the container sets it to `/var/auditnode/keys`) and pins `DataProtection:ApplicationName` so every instance derives the same key scope. Catalog cursors are therefore portable across restarts and across instances that mount the same volume; a cursor issued by backend A is readable by backend B. Deployment must mount a persistent volume at `KeysPath` — without one the ring is recreated on every container start and previously issued cursors fail to decrypt. A payload produced under a different key ring is rejected rather than silently misread, which `KeyRingPersistenceTests` covers alongside restart and cross-instance round-trips.

## Deployment settings that will stop the process

These are checked at start-up rather than left to fail on the first request, so a misconfigured
deployment fails immediately and visibly instead of serving with a hole.

| Setting | Required when | Refused value | What to set |
|---|---|---|---|
| `AllowedHosts` | any environment other than Development | empty, `*`, or a list containing `*` | semicolon-separated host names, e.g. the public name plus whatever the health probe calls |
| `DataProtection:KeysPath` | always | empty, or a path the process cannot create | a writable directory; mount a persistent volume here |
| `DataProtection:ApplicationName` | always | empty | a fixed name, identical on every instance |
| `Identity:SigningKey` | always | shorter than 32 bytes, or an obvious placeholder | a random secret from the deployment's secret store |

`AllowedHosts` deserves emphasis: ASP.NET reads an **empty** value as "permit everything", and the
shipped `appsettings.json` carries `*`. Both are refused, because a host-header filter that is
quietly open looks exactly like one that works. If the health probe calls the container by IP or by
service name, those must be in the list too, or the probe gets 400 from a process that is otherwise
healthy.

`ReverseProxy:TrustedProxies` lists the peers whose `X-Forwarded-For` is believed. Each entry is
either a single address (`10.0.0.5`) or a CIDR network (`172.18.0.0/16`), which is what a container
orchestrator usually assigns to a proxy pool. Leave the list empty when nothing sits in front of the
API: no entry means forwarded headers are ignored, which is the correct behaviour for a directly
exposed service. Behind a load balancer, list the balancer's addresses — believing every caller
would let any client claim any address, which defeats the per-address rate limits and makes the
audit log lie. An entry that is neither an address nor a network stops startup with the offending
value in the message, so a typo is caught at startup.

### Running as a non-root account

The image runs as the built-in `$APP_UID` and owns `/var/auditnode`. A volume created by an earlier
root-running image is owned by `root` and the process cannot write its key ring into it. Re-own it
once:

```bash
docker run --rm -v auditnode-keys:/keys alpine chown -R 1654:1654 /keys
```

`1654` is `$APP_UID` in the .NET images. A fresh volume created by this image needs nothing.

The frontend image serves through nginx and reads `API_ORIGIN` at start-up; it must match the API's
public origin, or the Content-Security-Policy will block the app's own API calls.

### Canonical aggregate flows

- Server create/update validates canonical IPv4, same-owner datacenter references, and owner-unique IP addresses.
- Application create can persist metadata, labels, and an optional deployment atomically. Deployment updates/migrations target an explicit `PortMappingId`; they never select an arbitrary first mapping.
- Application labels use an `ApplicationLabel` join entity rather than reusing the server-label relationship.
- Topology state is loaded and saved as one `{nodes, edges}` contract. Application nodes are deployment-based and use `PortMappingId` as stable identity. Parent, reference, endpoint, owner, grant, and revision invariants are validated before persistence.
- Dependency synchronization retains the destination deployment mapping and is idempotent, so repeating the same state does not produce duplicate dependencies or new IDs.
- Inventory import validates the complete workbook before one database transaction/save. Any conflict or persistence failure leaves no partial import.

### Runtime probing and the live status channel

The runtime view answers one question without anything installed on the target: is this port
answering right now? A hosted service inside the API does the checking, the database keeps the
latest outcome and the transitions, and a SignalR hub pushes each transition to the tabs that may
see it.

**What is probed.** Only port mappings whose `ProbeEnabled` flag is set, and only through the
server's stored IP address — the host name is never resolved, so a mapping whose server has no IP
is skipped. A `TCP` check opens a connection and closes it; an `HTTP` check sends a `GET` to
`http://<server-ip>:<port><path>` (`/` when no path is stored) and counts any status below 500 as
answered. Redirects are not followed and no proxy is used, so the status describes the port itself
rather than whatever sits further along the chain. Each check is bounded by
`RuntimeProbe:TimeoutSeconds`; a refusal, a timeout or an unreadable response is recorded as
`DOWN`, not as an error, and only a successful check carries a latency.

**Allow-list.** `RuntimeProbe:AllowedRanges` holds single addresses and CIDR networks. An empty list
allows no address at all: it disables probing instead of permitting everything. The list is read
once at start-up, so changing it needs a restart; candidates are then filtered against it at the
start of every round, so a mapping whose server address moves out of range stops being contacted on
the next round. The list is validated at start-up: an entry that is neither an address nor a network,
or a non-positive number elsewhere in the section, stops the API with the offending key named.

**One round.** `RuntimeProbeRound` loads the enabled mappings, filters them through the allow-list,
and probes them in parallel up to `RuntimeProbe:MaxParallel` at a time, each with its own timeout.
`RuntimeProbeService` runs one round at start-up and then one per `RuntimeProbe:IntervalSeconds`,
each in a fresh DI scope, so a round that throws is logged and the next tick tries again instead of
stopping the API. With no ranges configured the service logs one line and exits.

**Storage and pruning.** The latest outcome lives in `probe_results`, one row per port mapping,
updated in place: `checked_at` moves on every attempt, `status` and `changed_at` only when the
outcome differs from the stored one. Every transition is appended to `probe_status_changes`, and
each round deletes history older than `RuntimeProbe:HistoryHours`, which is why the history route
returns the retained window rather than everything ever seen. A round that sees the same status
writes no transition. The table definitions are in [DATABASE.md](DATABASE.md).

**The live channel.** `/api/v1/probe-status/hub` requires the same access token as the REST API:
from the `Authorization` header, or from the `access_token` query parameter on a WebSocket
handshake, where a browser cannot set a header. A WebSocket connection validates the token when it
opens — together with the session and account checks every authenticated request performs — and is
refused for a revoked session, a disabled account or a stale security stamp. Because a WebSocket
connection outlives the request that opened it, the hub closes it when the access token expires
(15 minutes, fixed in `IdentityTokenIssuer`); the client reconnects with a fresh token.

**Visibility is per push, not per connection.** The publisher walks the connections the hub holds,
asks `IProbeStatusService.CanReadAsync` for each user and the port mapping in that change, and
sends only to the connections of users who may still read both the application and its server. A
grant revoked while a tab is open therefore stops the pushes that follow, without closing the
connection. A recipient that cannot be reached is logged and skipped so one failure does not
abandon the rest of the round.

**Traffic order.** A round commits its rows before it publishes, so a listener that reacts to a
push by reading the API sees the state the push describes. A round records nothing for a mapping
it did not contact: a mapping that is disabled, out of range or without a server address keeps its
last stored result and `checked_at`.

**Deployment shape.** The connection registry (`ProbeStatusConnections`) is in-process and SignalR
runs without a backplane, so a push reaches only the connections held by the instance that recorded
the change; the hosted service also runs on every instance, so two instances probe the same targets
twice per interval. Deployments that scale the API horizontally need a backplane and a single
probing instance. See [DEPLOYMENT.md](DEPLOYMENT.md) for the proxy and configuration side.

**Data flow.**

1. An owner or editor enables probing on a port mapping (`PUT /api/v1/probe-status/{id}/settings`),
   choosing `TCP` or `HTTP` and, for HTTP, a path that starts with `/`.
2. Each round picks the enabled mappings that pass the allow-list and probes them in parallel.
3. Outcomes are committed: the latest row per port, one history row per transition, expired
   history pruned in the same round.
4. The publisher pushes each transition as `probeStatusChanged` to the permitted connections.
5. The client contract: load the list over REST at start-up, apply a push to the row it names, and
   reload the list after every reconnect so a change made while the channel was down is not missed.

### Error boundary

The API uses Problem Details for unexpected errors and preserves explicit 400/404/409 responses for validation, absence, and conflict. A correlation ID is returned both as `X-Correlation-ID` and in the Problem Details extension. Detailed exceptions are logged without secrets; exception messages are not exposed to clients.

See [API.md](API.md) for routes/contracts and [DATABASE.md](DATABASE.md) for tenant schema and rollout requirements.

---

## Legacy architecture snapshot (superseded)

The sections below describe the earlier implementation and are retained for history. In particular, the old application “find or create/upsert” flow is not the canonical contract above.

## 1. Security Architecture
The system implements a centralized identity management strategy using **Keycloak** (OpenID Connect).

- **Authentication**: JWT Bearer tokens are used to secure API endpoints.
- **Authorization**: The `[Authorize]` attribute is enforced globally on all inventory-related controllers.
- **Token Validation**: The backend validates token signatures, issuer (`http://localhost:8080/realms/AuditNode-Realm`), and expiration.
- **User Context**: User identity is extracted from the `sub` (Subject) or `preferred_username` claims within the JWT for auditing purposes.

## 2. Backend Design Patterns

### Transaction-Based Upsert Pattern
To maintain data integrity and prevent duplicate infrastructure entries, the system employs a "Find or Create" (Upsert) pattern for Application registration.

- **Mechanism**: The `ApplicationRepository` wraps registration logic in a `IDbContextTransaction`.
- **Logic**:
    1. Check for existing `Application` by `AppCode` (Unique Constraint).
    2. If found: Update metadata (Name, OwnerTeam, etc.) and append a new `PortMapping` to the existing entity.
    3. If not found: Create a new `Application` and its initial `PortMapping`.
- **Benefits**: Ensures atomicity and prevents `UniqueConstraintViolation` exceptions while allowing applications to scale across multiple servers.

### Clean Architecture Layers
- **Domain**: Pure POCO entities and enums.
- **Application**: DTOs, Repository Interfaces, Services (Business Logic), and Validation logic (FluentValidation).
- **Infrastructure**: Data access implementation via EF Core and PostgreSQL.
- **API**: ASP.NET Core Controllers and Middleware.

---

## 2. Frontend Topology Design

### Static Resource Inventory Approach
The Topology Map (G1 Inventory) follows a static layout design where infrastructure components are organized hierarchically but represented as a flat searchable inventory.

### React Flow Implementation
The visualization uses **React Flow** with the following customizations:
- **Nested Nodes (Containers)**: Servers act as parent containers for Applications.
- **Grid Auto-layout**: Nodes are automatically positioned on a structured grid to ensure clarity.
- **Interactive Constraints**:
    - **Disabled Dragging**: The layout is fixed to maintain the "Static Inventory" feel.
    - **Z-Index Management**: Precise control over layering to ensure parent nodes (Servers) don't obscure child nodes (Applications).
- **On-Navigate State Synchronization**: When switching between Topology and other views, the application state is synchronized to ensure the view reflects the most current data without unnecessary re-fetches.

---

## 3. Data Flow & Integration
1. **Frontend** requests data from `/api/analytics/topology` or `/api/analytics/dependencies`.
2. **Backend** executes optimized queries against keyless **PostgreSQL Views** (`v_topology_map`, `v_dependency_graph`).
3. **Data** is mapped to DTOs in the Application layer.
4. **React Frontend** renders the infrastructure using React Flow (G3) or nested components (G1).

---

## 4. Quality & Testing Strategy
Regressible behavior is covered through focused tests using the existing xUnit stack. CI separates fast tests from PostgreSQL transaction/concurrency tests so relational checks cannot be silently skipped.

### Test Automation Stack
- **Unit Testing**: xUnit (Standard .NET test runner).
- **Mocking**: Moq (For isolating services and repositories).
- **Assertions**: FluentAssertions (For human-readable test results).
- **Validation Testing**: FluentValidation.TestHelper (For declarative DTO validation checks).
- **Fast Data Tests**: EF Core `InMemoryDatabase` supports quick service/repository feedback where relational semantics are not the subject.
- **PostgreSQL Integration**: Every test in `AuditNode.Database.IntegrationTests` carries `Category=PostgreSQL` and runs against a migrated disposable PostgreSQL 17 database in CI.

### Testing Layers
- **API Controllers**: Mock-based verification of HTTP responses, DTO mapping, and error handling.
- **Application Services**: Core business logic verification with fully mocked dependencies.
- **Infrastructure Repositories**: Fast LINQ/service tests use InMemory; advisory locks, optimistic concurrency, and topology/revoke serialization run in the PostgreSQL category.
- **Security Verification**: Reflection-based tests to ensure every controller is decorated with the `[Authorize]` attribute.
- **Data Validation**: Unit tests for every `AbstractValidator<T>`, ensuring strict adherence to schema constraints (e.g., regex-based IP validation).

### Required backend CI sequence

1. Restore `AuditNode.slnx` in locked mode and build Release binaries.
2. Run the fast suite with `Category!=PostgreSQL` and emit TRX.
3. Apply EF migrations to the disposable PostgreSQL service.
4. Run `Category=PostgreSQL`, emit TRX, and verify that total/executed are greater than zero, every selected test passed, and no test was skipped or not executed.
5. Check for pending EF Core model changes.
6. Publish test/build artifacts. The main-branch image job depends on all verification gates.

The `api-integration` job builds `AuditNode.API.IntegrationTests` once, then runs two gated suites against the same disposable PostgreSQL service: `Category=ApiIntegration` for the full HTTP pipeline and `Category=Contract` for the pinned JSON shapes of the responses a client reads. Each suite writes its own TRX (`api-integration.trx`, `contract.trx`) and is checked by `scripts/Verify-Trx.ps1`, so a zero-test, skipped or failing contract run fails the job.
