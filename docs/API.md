# AuditNode Backend API Documentation

## Canonical contract (September 2026)

All routes below require a valid bearer access token unless marked anonymous. Authenticated catalog routes derive the actor from the validated token; the runtime does not accept `X-Workspace-Id` or expose a Workspace-selection endpoint. Inventory is partitioned by `owner_user_id`. Owners access their full catalog, while grantees receive Viewer or Editor capabilities only for resources selected by active Label Grants. Resource authorization failures use non-disclosing not-found responses where documented. Anonymous access is limited to resolving and browsing a valid, unexpired, unrevoked Viewer share token.

### Authentication gateway

| Method | Route | Access | Result |
|---|---|---|---|
| POST | `/api/v1/auth/login` | Anonymous, rate limited | Returns access-token metadata and sets the refresh cookie |
| POST | `/api/v1/auth/register` | Anonymous, rate limited | Creates the local identity user and returns 201 |
| POST | `/api/v1/auth/refresh` | Anonymous, rate limited | Uses the refresh cookie and rotates the session |
| POST | `/api/v1/auth/logout` | Authenticated | Clears the local cookie and returns 204 |
| GET | `/api/v1/auth/me` | Authenticated | Returns the authenticated user projection |

The cookie is named `auditnode.refresh_token`, is HttpOnly and Secure, uses `SameSite=None`, and is scoped to `/api/v1/auth`. Required configuration keys are `Identity:Issuer`, `Identity:Audience`, and `Identity:SigningKey` (at least 32 bytes). Optional first-run keys are `Identity:BootstrapAdmin:Username`, `Identity:BootstrapAdmin:Email`, and `Identity:BootstrapAdmin:Password`; this document intentionally contains no values.

### Servers

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/servers` | Owner/Label-Grant-filtered list; optional `labelKey`, `labelValue` and `labelIds` filters |
| GET | `/api/v1/servers/{id}` | Single server or 404 |
| POST | `/api/v1/servers` | Validates IPv4 and same-owner datacenter; returns 201 |
| PUT | `/api/v1/servers/{id}` | Updates metadata including IP address; returns 204 |
| DELETE | `/api/v1/servers/{id}` | Permanent purge; returns 204 |
| GET | `/api/v1/servers/export?ids={id}&ids={id}` | JSON export; de-duplicates IDs |

Duplicate IP addresses within one owner catalog produce 409. Server responses/export include datacenter data, labels, and application deployments. Each deployed application includes the real `portMappingId` plus application identity, port, and protocol.

### Applications, deployments, and labels

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/applications?labelKey={key}&labelValue={value}` | Owner/Label-Grant-filtered list and optional label filter (`labelKey`, `labelValue`, repeated `labelIds`) |
| GET | `/api/v1/applications/{id}` | Application, labels, and deployments |
| POST | `/api/v1/applications` | Creates metadata, labels, and an optional initial deployment atomically |
| PUT | `/api/v1/applications/{id}` | Updates metadata; omitted `labels` preserves labels, `[]` clears them |
| GET | `/api/v1/applications/export?ids={id}&ids={id}` | JSON export; de-duplicates IDs |
| PUT | `/api/v1/infrastructure/apps/migrate` | Requires `portMappingId`, `targetServerId`, and `newPortNumber` |
| GET | `/api/v1/infrastructure/servers/{id}/deployed-apps` | Every item exposes `portMappingId` |
| GET | `/api/v1/infrastructure/apps/{id}/dependencies-count` | Dependency count before purge |
| DELETE | `/api/v1/infrastructure/apps/{id}/purge` | Permanent purge |

Application codes are unique per owner catalog. Deployment server references must belong to the same owner catalog, ports must be 1–65535, and an owner/server/port collision returns 409. An application response exposes `labels` and `servers`; each server item contains `portMappingId`, server ID, hostname/IP, port, and protocol.

### Label Grants and anonymous share links

| Method | Route | Access |
|---|---|---|
| GET/POST | `/api/v1/labels/{labelId}/grants` | Label owner; lists or creates direct user grants |
| PUT/DELETE | `/api/v1/labels/{labelId}/grants/{grantId}` | Label owner; optimistic version conflicts return 409 |
| GET | `/api/v1/labels/{labelId}/share-options` | Label owner; rate-limited identity lookup |
| GET/POST | `/api/v1/labels/{labelId}/share-links` | Label owner; lists or creates Viewer share links |
| DELETE | `/api/v1/labels/{labelId}/share-links/{grantId}?version={version}` | Label owner; revokes a versioned link |
| POST | `/api/v1/share-links/resolve` | Anonymous; resolves token metadata without disclosing invalid-token details |
| POST | `/api/v1/share-links/browse` | Anonymous; browses the token-scoped catalog page |

Direct grants accept only Viewer or Editor permissions. Token-backed grants are constrained to Viewer, require expiry, store a token hash rather than the raw token, and can be revoked. Owner labels are protected and represent all resources in that owner's catalog; business labels scope access to their associated resources.

### External services

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/external-services` | Owner-scoped list; optional `search` and `kind` filters, combined with AND |
| GET | `/api/v1/external-services/{id}` | Single service or 404 |
| POST | `/api/v1/external-services` | Creates a third-party destination; name unique per owner; returns 201 |
| PUT | `/api/v1/external-services/{id}` | Updates metadata; returns 204 |
| DELETE | `/api/v1/external-services/{id}` | Permanent delete; cascades that service's dependencies; returns 204 |

An external service records a destination that lives outside this deployment: `Name`, `Kind`, `Endpoint`, `Provider`, `Protocol`, `Port`, `Environment`, and `Notes`. Names are unique per owner catalog, so two teams may both register "Stripe" as separate rows without seeing each other's entry. `Port`, when present, must be 1–65535.

The list filters both stay inside the caller's catalog and combine with AND. `search` matches anywhere in `Name`, `Kind` or `Provider`. `kind` matches the whole stored kind after trimming both sides and ignoring case, so `saas` selects `SaaS` while `API` does not select `REST API`; `%` and `_` in it are ordinary characters, not wildcards. A missing, empty or whitespace-only value means no filter.

### Topology and dependencies

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/topology/tree` | Supports datacenter, labels, `skip`, and `take`; invalid paging returns 400 |
| GET | `/api/v1/topology/map` | Owner/Label-Grant-scoped topology projection; optional `labelIds` filter selects servers |
| GET | `/api/v1/topology/status` | Owner/Label-Grant-scoped status summary |
| GET | `/api/v1/topology/state` | Loads canonical `{nodes, edges}` state |
| POST/PUT | `/api/v1/topology/state` | Validates and saves the complete state; returns 204 |
| PUT | `/api/v1/dependencies/sync` | Idempotently synchronizes dependency references |

Each `DependencyItemDto` carries **exactly one destination**: either `DestAppId` + `DestinationPortMappingId` (internal), or `ExternalServiceId` (third-party). Sending neither, or both, returns 400. The database enforces the same rule through `ck_app_dependencies_single_destination`, because the application layer is not the only possible writer.

Topology application nodes use `PortMappingId` as stable node identity and also expose typed `AppId`, `ServerId`, and `PortMappingId`. Server nodes expose `ServerId`. A connection retains `SourceAppId`, `TargetAppId`, `DestinationPortMappingId`, and `DestinationServerId`. State nodes preserve node/frame type, parent, position, size, label, and reference; edges preserve endpoints, handles, type, label, and reference. Validation rejects empty IDs, missing or cross-owner references, invalid parents, cycles, self-loops, duplicate identities, and destination mappings that do not belong to the destination application. Separate `/frames` and `/topology/sync` routes are not part of the canonical contract.

### Filtering lists, search and the map by label ids

`GET /api/v1/servers`, `GET /api/v1/applications`, `GET /api/v1/search` and `GET /api/v1/topology/map` accept a repeated `labelIds` query parameter, one label id from `GET /api/v1/labels` per value (`?labelIds={id}&labelIds={id}`). A row matches when it carries at least one of those labels, compared on the label identity, so `env: prod` and `tier: prod` remain two different filters. On the map the parameter selects servers, as the `labels` parameter does. `labelKey`, `labelValue` and `labels` keep working unchanged and combine with `labelIds` as AND: a row must match both kinds of filter.

At most 20 ids are accepted, and the limit counts the ids as sent, before repeated ones are removed. More than 20 ids, or an empty id (`labelIds=` or an all-zero GUID), returns 400 with Problem Details on all four routes. `labelIds` is part of the cursor's filter fingerprint, so a cursor is refused with 400 when the filter changes; the order and the repetition of the ids do not change the fingerprint, and a request without `labelIds` keeps the fingerprint it had before the filter existed, so cursors already handed out stay valid.

In the shared view only the labels granted to the caller take part: an id that was not granted and an id that does not exist both match no rows.

### Runtime probe status

| Method | Route | Access | Notes |
|---|---|---|---|
| GET | `/api/v1/probe-status` | Any signed-in user | Every port mapping the caller can read, with its latest status; `canEdit` says whether the caller may change its settings |
| GET | `/api/v1/probe-status/{portMappingId}/history` | Any signed-in user | Status transitions inside the retention window (`RuntimeProbe:HistoryHours`, default 24); 404 when the port mapping is not readable |
| PUT | `/api/v1/probe-status/{portMappingId}/settings` | Owner or editor | Enables probing and sets `kind` (`TCP` or `HTTP`) and, for HTTP, `httpPath` (must start with `/`, at most 500 characters; otherwise 400); 403 when the port mapping is readable but not editable |

Visibility follows the catalog: a port mapping is returned only when the caller can read both its application and its server (owner, or an owner or business label grant). A caller who cannot read the port mapping receives 404, so an identifier outside their catalog is not confirmed to exist. Probing only contacts addresses listed in `RuntimeProbe:AllowedRanges`; with no ranges nothing is probed.

A mapping that has never produced a check is returned with `status` `UNKNOWN` and a null `checkedAt`; `probeEnabled` says whether the prober will contact it at all.

### Live probe status (SignalR)

| Method | Route | Access | Notes |
|---|---|---|---|
| WebSocket / SSE / long polling | `/api/v1/probe-status/hub` | Any signed-in user | Push channel for probe status changes; same access token as the REST API |

The hub reads the access token from the `Authorization` header, or from the `access_token` query parameter when the transport is a WebSocket handshake, where a browser cannot set a header. A connection is refused without a valid token bound to a live session.

The connection is closed when the access token expires, so a session that is revoked after the channel opened keeps it only until then; the client reconnects with a fresh token. Label grants are not affected by this: they are re-read for every push.

Every transition is pushed to the permitted connections as `probeStatusChanged` with `{ portMappingId, oldStatus, newStatus, latencyMs, checkedAt, changedAt }`. The visibility rule is re-evaluated for each push rather than at connect time, so a user receives a change only while they can still read both the port mapping's application and its server; a grant revoked while the tab is open stops the pushes that follow. A round that finds the same status records no transition and pushes nothing.

### Administration console

| Method | Route | Access | Notes |
|---|---|---|---|
| GET | `/api/v1/admin/users` | SystemAdmin | Paged user list with `search` |
| POST | `/api/v1/admin/users` | SystemAdmin | Creates a managed identity; optional `systemAdmin` (default false) grants the `SystemAdmin` role in the same operation; returns 201 |
| PUT | `/api/v1/admin/users/{id}` | SystemAdmin | Changes `username` and `email` (both required): 400 per field, 404 for an unknown id, 409 when either is taken, 204 on success; the account keeps its session |
| PUT | `/api/v1/admin/users/{id}/status` | SystemAdmin | Locks or activates an account |
| PUT | `/api/v1/admin/users/{id}/roles` | SystemAdmin | Grants or revokes `SystemAdmin` |
| DELETE | `/api/v1/admin/users/{id}` | SystemAdmin | Deletes the identity; **refused with 409 while the account still owns catalog rows** |
| GET | `/api/v1/admin/users/{ownerUserId}/catalog` | SystemAdmin | **Read-only** snapshot of another user's servers, applications, external services, dependencies, and labels |
| GET/POST | `/api/v1/admin/users/{ownerUserId}/grants?labelId={labelId}` | SystemAdmin | Lists or creates Viewer/Editor grants on that user's behalf |
| PUT/DELETE | `/api/v1/admin/users/{ownerUserId}/grants/{grantId}?labelId={labelId}` | SystemAdmin | Changes or revokes a grant; optimistic version conflicts return 409 |
| GET | `/api/v1/admin/audit-log` | SystemAdmin | Newest-first administrative audit log; query `first` (default 0), `max` (default 50, 1 to 100), `action`, `user` |
| GET | `/api/v1/admin/overview` | SystemAdmin | Figures of the whole installation for the Overview page; counts only |

The catalog route declares **only `[HttpGet]`**. There is no write verb on it, and an integration test asserts that POST, PUT, and DELETE cannot change a single row. An administrator can therefore see what a user recorded and repair that user's sharing, without ever gaining a path to modify the user's catalog data. A non-administrator receives 403 on every route above.

#### Deleting an account: refuse, never cascade

`DELETE /api/v1/admin/users/{id}` deletes an identity but **refuses with 409 whenever that account still owns servers, applications, external services, or labels**. The message tells the administrator what to do instead: remove or transfer the catalog data first, or lock the account.

This is a deliberate policy, not an unfinished feature. Catalog rows carry `owner_user_id` with no foreign key to the identity table, so a cascade delete would either silently destroy infrastructure records nobody asked to lose, or leave rows pointing at an account that no longer exists. An alternative — reassigning every owned row to the acting administrator — shifts real ownership as a side effect of a cleanup action, which is its own kind of surprise. Refusing keeps the decision with the person who has the context, and dropping the ownership scope would be a schema change with its own migration, not a convenience flag.

A companion rule protects the system from locking itself out: the last enabled `SystemAdmin` cannot be deleted or demoted, and the emergency bootstrap account cannot be modified through AuditNode at all.

#### User administration rules

The rules are enforced on the server, whatever a client shows:

1. An administrator cannot lock, demote or delete the own account; the service refuses the change inside the administrator mutation lock, so it holds for any caller of the service and not only for the HTTP route. Unlocking an account and granting the role are not affected.
2. Administrators can lock, demote and delete each other, but one enabled administrator always remains. The check runs under the same lock, so two administrators acting on each other at the same time leave exactly one of them refused.
3. A new account is created with a role: `POST /api/v1/admin/users` takes an optional `systemAdmin` (default false, so existing clients keep creating normal users). The account and the role are written in one transaction, so they exist together or not at all: a failed role grant rolls the account back.
4. `PUT /api/v1/admin/users/{id}` edits `username` and `email`, both required. Validation and answers match create: 400 naming the field, 409 when the name or the address is taken, 404 for an unknown id, 204 on success. Nothing is stored when one of the two is refused. The account keeps its session: the security stamp is not rotated, so the refresh token stays valid and the next access token carries the new name and address. Editing the own account is allowed; no password changes through this route.

Every 409 from this controller carries a stable `code` beside the `error` sentence:

| `code` | Meaning |
|---|---|
| `self_action` | The acting administrator is the account being locked, demoted or deleted |
| `last_admin` | The change would leave no enabled administrator |
| `owns_catalog` | The account still owns catalog rows and cannot be deleted |
| `identity_exists` | The username or email address is already taken |
| `protected` | The emergency bootstrap account cannot be modified through AuditNode |

Edits and creates record the same audit scope as the other mutations (`ActorUserId`, `TargetUserId`, `Action`, `CorrelationId`); no log line carries a password or an email address.

#### Administrative audit log

Every change an administrator makes to an account or to another user's sharing leaves one entry in `admin_audit_entries`. `GET /api/v1/admin/audit-log` returns them newest first (`at`, then `id`) as an array of `{ id, at, actorUserId, actorUsername, action, targetUserId, targetUsername, details }`; `details` is `null` for an action that carries none. Query parameters: `first` (default 0), `max` (default 50, 1 to 100), `action` (one of the names below; anything else is 400) and `user` (a case-insensitive part of the actor's or the target's name, where `%` and `_` are ordinary characters). Out-of-range paging values answer 400, a user without the role answers 403, and a request without a token answers 401. The route declares only `[HttpGet]`, so POST, PUT, PATCH and DELETE change nothing.

| `action` | `details` |
|---|---|
| `user_created` | `role`: `user` or `admin` |
| `user_updated` | `usernameFrom` and `usernameTo` when the name changed; `emailChanged`: `true` when the address changed; the stored target name is the name held before the edit |
| `user_locked`, `user_unlocked`, `admin_granted`, `admin_revoked`, `user_deleted` | none |
| `grant_created`, `grant_updated`, `grant_revoked` | `label` (`key:value`), `grantee` (username), `permission` (`viewer` or `editor`); the target is the owner of the catalog |

The two user names are copies read from the identity store when the change is made, not claims from the token, and there is no foreign key to `app_users`: an entry stays readable after the account is renamed or deleted. An entry is written in the same transaction as the change it records, so both are stored or neither is. A refused change and a change without effect write no entry. Grants are recorded only when an administrator changes another user's sharing; an owner sharing the own label, registration, sign-in and the bootstrap account are not recorded. No entry stores a password, a token or an email address: an edited address is recorded as `emailChanged: true` only.

#### Installation overview

`GET /api/v1/admin/overview` gives the general figures of the installation in one answer: `{ users: { total, administrators, locked }, catalog: { datacenters, servers, applications, externalServices, dependencies }, ports: { total, monitored, up, down, unknown }, generatedAt }`.

Every figure covers all owners. `users.total` counts every account; `users.administrators` counts the holders of the `SystemAdmin` role, locked ones included; `users.locked` counts the accounts disabled by an administrator (failed sign-in throttling does not count). `catalog` counts the rows of each table. `ports.total` counts every port mapping; `ports.monitored` counts the ones with `probe_enabled`; `ports.up`, `ports.down` and `ports.unknown` split exactly those monitored ports by their latest probe result, and a monitored port without a result yet is `unknown`, so `up + down + unknown = monitored`. A port whose monitoring is switched off counts in `total` only, even when it carries an old result. `generatedAt` says when the answer was generated.

The answer carries figures only: no name, address, label or identifier of the rows counted. The figures are counted in the database with a fixed number of queries. The route declares only `[HttpGet]`, so POST, PUT, PATCH and DELETE change nothing; a user without the role answers 403, and a request without a token answers 401.

### Inventory import, export, and errors

| Method | Route | Notes |
|---|---|---|
| GET | `/api/v1/inventory/import-template` | Downloads the supported workbook template |
| POST | `/api/v1/inventory/import` | Accepts one `.xlsx` workbook up to 10 MB |
| POST | `/api/v1/inventory/scan/preview` | Plans a project scan against the caller's catalog and writes nothing |
| POST | `/api/v1/inventory/scan` | Applies the same scan in one transaction; 409 with the answer under `scan` when anything conflicts |

Imports validate OpenXML content, a worksheet, the exact eight headers (`Server Name`, `IP`, `Environment`, `App Code`, `App Name`, `Owner Team`, `Port`, `Protocol`), canonical IPv4, ports 1–65535, required fields, case-normalized application codes/protocols, case-insensitive duplicate rows/codes, existing conflicts, and owner-consistent datacenter/server references. Validation completes before a single transaction/save; failures roll back without partial commits.

#### Project scan

`POST /api/v1/inventory/scan/preview` and `POST /api/v1/inventory/scan` take the same body: `{ project, environment, ownerTeam, server: { hostname, ipAddress }, services: [{ name, ports: [{ number, protocol, probe, kind, httpPath }], dependsOn: [{ service, port }] }] }`. They answer `{ canApply, servers: [{ hostname, ipAddress, state }], applications: [{ appCode, appName, state }], ports: [{ portMappingId, appCode, ipAddress, number, protocol, state, probeEnabled, probeAllowed }], dependencies: [{ sourceAppCode, destAppCode, port, state }], missing: [{ appCode, ipAddress, number }] }`. `state` is `new`, `unchanged` or `conflict`; a conflict item carries a `message`, `portMappingId` is null in a preview for a new port, and `probeAllowed` says whether the port's address lies inside `RuntimeProbe:AllowedRanges`. A conflict on apply answers 409 as Problem Details with the scan answer under `scan`.

A scan only adds: it never deletes or changes an existing row. The application code is `<PROJECT>-<SERVICE>` in upper case and each scanned application carries the business label `project: <name>` (the server gets no label). A new application takes its service name as written in the scan as its `appName` (`api` for a service named `api`, code `SHOPDEMO-API`); an existing application keeps its stored name. The `project` label decides which catalog rows belong to the project; `missing` lists the project's ports on the scanned server that the scan did not list, and is information only. `probe` applies to new ports only: a rescan never changes the stored probe settings of a port that exists. Protocol is accepted in any case and stored and answered in upper case. An application with the same code and another `project` label is a conflict; one without a `project` label is taken over unchanged and receives the label on apply. A server with the same IP keeps its stored hostname and environment. A port held by another application, or by the same application with another protocol, is a conflict; two services on one port are a conflict, and repeated services or duplicate ports inside one service are a 400. A `dependsOn` naming an unknown service or a port that service does not list is a 400; the same dependency twice counts once and a service cannot depend on itself. Apply validates again inside one transaction after taking the owner lock; new dependencies raise the owner's topology version once. The limits of the import apply: signed-in user, its per-user rate limit, `FieldLimits`, and at most 5000 rows counted over services, ports and dependencies together before any database read. Both routes accept at most 2 MB of body (`RequestSizeLimit`); a scan of 5000 normal rows fits inside it, and a larger body answers 413 as Problem Details. The application code `<PROJECT>-<SERVICE>` cannot exceed 100 characters, and a longer code is a 400 that names the service. An owner without a datacenter receives a clear 400.

Server and application exports are access-filtered JSON. They include finalized datacenter, labels, deployments, and `PortMappingId` data; spreadsheet export generation is not a backend contract.

Unexpected failures use safe Problem Details responses. The response includes a `correlationId` extension and an `X-Correlation-ID` header; exception details are logged server-side and are never returned through `ex.Message`. Expected validation/not-found/conflict failures remain 400/404/409 rather than becoming 500.

---

## Legacy endpoint snapshot (superseded)

The material below is retained only as a historical snapshot. Its unversioned routes, hard-coded local identity settings, and older DTO shapes are not the current API contract; use the canonical section above.

## Base URL
- **HTTPS:** `https://localhost:5001`
- **HTTP:** `http://localhost:5000`

## Authentication & Security
The API is secured using **ASP.NET Core Identity** via **JWT Bearer Authentication**. Access tokens are signed by this API with a symmetric key; refresh tokens are opaque, stored hashed, and rotated on every use.
- **Issuer/Authority:** `http://localhost:8080/realms/AuditNode-Realm`
- **Mechanism:** Bearer Token in `Authorization` header.
- **Requirement:** ALL endpoints (except OpenApi/Scalar) require a valid JWT token issued by the AuditNode-Realm.

## CORS Policy
**Policy Name:** `AllowReact`
- **Allowed Origins:** `http://localhost:5173`, `http://localhost:3000`
- **Methods:** All (GET, POST, etc.)

---

## 1. Servers Endpoints

### GET `/api/servers`
Retrieves all servers with bound applications.

**Response (200 OK):**
```json
[
  {
    "id": "uuid",
    "datacenterId": "uuid",
    "ipAddress": "string",
    "hostname": "string",
    "osType": "string",
    "environment": "string",
    "status": "string",
    "applications": [
      {
        "id": "uuid",
        "appCode": "string",
        "appName": "string",
        "ownerTeam": "string",
        "portNumber": 0,
        "protocol": "string"
      }
    ]
  }
]
```

### POST `/api/servers`
Registers a new server.

**Request Body:**
```json
{
  "datacenterId": "uuid",
  "ipAddress": "string",
  "hostname": "string",
  "osType": "string",
  "environment": "string",
  "status": "string"
}
```

### GET `/api/servers/{id}`
Retrieves detailed information about a single server by its ID, including hosted applications.

**Response (200 OK):**
```json
{
  "id": "uuid",
  "datacenterId": "uuid",
  "datacenterName": "string",
  "ipAddress": "string",
  "hostname": "string",
  "osType": "string",
  "environment": "string",
  "status": "string",
  "applications": [
    {
      "id": "uuid",
      "appCode": "string",
      "appName": "string",
      "ownerTeam": "string",
      "portNumber": 0,
      "protocol": "string"
    }
  ]
}
```

### PUT `/api/servers/{id}`
Updates an existing server's metadata. `IpAddress` is immutable.

**Request Body (`UpdateServerDto`):**
```json
{
  "hostname": "string",
  "osType": "string",
  "environment": "string",
  "status": "string",
  "datacenterId": "uuid"
}
```

**Response:**
- `204 No Content`: Update successful.
- `404 Not Found`: Server not found.

---

## 2. Applications Endpoints

### GET `/api/applications`
Retrieves all registered applications with their associated servers.

**Response (200 OK):**
```json
[
  {
    "id": "uuid",
    "appCode": "string",
    "appName": "string",
    "ownerTeam": "string",
    "risk": "string",
    "icon": "string",
    "techStack": "string",
    "servers": [
      {
        "id": "uuid",
        "hostname": "string",
        "ipAddress": "string",
        "portNumber": 0,
        "protocol": "string"
      }
    ]
  }
]
```

### POST `/api/applications`
Registers or updates an application (Find or Create / Upsert). Applications are now created independently of servers.

**Request Body:**
```json
{
  "appCode": "string",
  "appName": "string",
  "ownerTeam": "string",
  "risk": "string",
  "icon": "string",
  "techStack": "string"
}
```

### PUT `/api/applications/{id}`
Updates an existing application's metadata and its network residency (server and port). The `id` is passed in the URL, and the fields to be updated are provided in the body. `AppCode` is immutable and cannot be updated.

**Request Body (`UpdateApplicationDto`):**
```json
{
  "appName": "string",
  "ownerTeam": "string",
  "risk": "string",
  "icon": "string",
  "techStack": "string",
  "serverId": "uuid",
  "portNumber": 8080
}
```

**Response:**
- `204 No Content`: Update successful.
- `400 Bad Request`: Validation failed.
- `404 Not Found`: Application with the given ID does not exist.

### POST `/api/v1/applications/deployments/move/preview`
Shows what moving several deployments to another server would do, without changing anything. Either every listed deployment can move or the conflicts name why the move would be refused.

**Request Body (both move endpoints):**
```json
{
  "targetServerId": "uuid",
  "items": [
    { "portMappingId": "uuid", "portNumber": 8081 }
  ]
}
```
- `items` holds 1 to 200 entries and no deployment may appear twice.
- `portNumber` is optional; left out, the deployment keeps the port it listens on today.
- `portNumber` outside `1..65535`, an empty `targetServerId`, no items, more than 200 items, or one deployment listed twice answer `400 Bad Request`.

**Response (200 OK, preview and move):**
```json
{
  "items": [
    {
      "portMappingId": "uuid",
      "applicationId": "uuid",
      "applicationName": "string",
      "currentServerId": "uuid",
      "currentServerHostname": "string",
      "currentPort": 8081,
      "targetPort": 9081,
      "conflict": null,
      "conflictApplicationName": null
    }
  ]
}
```
- `conflict` is `null`, `port_in_use` (another deployment holds `targetPort` on the target server; the holding application's name rides in `conflictApplicationName` when the caller can read it, otherwise `conflictApplicationName` is `null`), `duplicate_in_request` (two items ask for the same target port) or `already_on_target` (the deployment already listens on the target server).
- The preview answers `200 OK` with the item list even when items carry a conflict.
- Rights match moving one application: edit rights on the application, its present server and the target server, all in the same owner catalog. `403 Forbidden` when any of them is missing; an id the caller cannot see answers `404 Not Found` with the same body as an id that does not exist.

### POST `/api/v1/applications/deployments/move`
Moves every listed deployment to the target server in one transaction, or none of them. Port mappings keep their ids, so dependencies that point at them stay intact.

- `200 OK`: every deployment moved; the body is the item list above with `conflict` null.
- `409 Conflict`: any item carries a conflict (including `already_on_target`); the body is the same item list and nothing changed. A port taken by a concurrent move is caught by the unique index on the target server port and also answers `409` with the conflict in the item list, never `500`.
- `400 Bad Request`, `403 Forbidden`, `404 Not Found`, `500 Internal Server Error`: as on the preview.

**Saved graph after a move:** the move keeps the saved dependency graph valid in the same transaction. When the graph has a box for the target server, the application's node becomes a child of that box at a free place inside it (below the last child in steps of 60; the box grows so the new row fits inside it — its height covers the lowest child plus the header row, never less than 80 + 60 per child — and never shrinks). When the graph has no box for the target server, the node loses its parent and keeps its absolute place on the canvas. The topology version rises by one when a node changed, so the next save of the reloaded graph is accepted. The two coordinate systems the saved state uses: a node **with** a parent stores `x`/`y` relative to the parent's top-left corner (a child of a server box sits at `x` 40, `y` 60 + 60 per row); a node **without** a parent stores absolute canvas coordinates, and the absolute place of a nested node is the sum of its own position and every parent up the chain. The same adjustment applies to the single move in `PUT /api/applications/{id}`.

---

## 3. Datacenters Endpoints

### GET `/api/datacenters`
Retrieves a lightweight list of all datacenters (optimized for dropdowns).

**Response (200 OK):**
```json
[
  {
    "id": "uuid",
    "name": "string"
  }
]
```

### POST `/api/datacenters`
Registers a new datacenter.

**Request Body:**
```json
{
"name": "string",
"location": "string"
}
```

---

## 4. Dependencies Endpoints

### PUT `/api/dependencies/sync`
Declarative state synchronization for application dependencies. Calculates the delta (insertions/deletions) based on the provided list of edges.

**Request Body (`SyncDependenciesDto`):**
```json
{
  "dependencies": [
    {
      "sourceAppId": "uuid",
      "destAppId": "uuid"
    }
  ]
}
```

**Response (200 OK):**
```json
{
  "message": "Dependencies synchronized successfully."
}
```

---

## 5. Analytics Endpoints
### GET `/api/analytics/topology`
Retrieves topology data for tree view visualization. Joins servers, port mappings, and applications.

**Sample Response Item:**
```json
{
  "serverId": "uuid",
  "serverHostname": "string",
  "serverIp": "string",
  "appId": "uuid",
  "appName": "string",
  "appCode": "string",
  "portNumber": 80,
  "protocol": "HTTP",
  "environment": "Production"
}
```

### GET `/api/analytics/dependencies`
Retrieves application dependency data for graph visualization (React Flow).

**Sample Response Item:**
```json
{
  "sourceAppId": "uuid",
  "sourceAppName": "string",
  "sourceAppCode": "string",
  "destAppId": "uuid",
  "destAppName": "string",
  "destAppCode": "string",
  "destPortNumber": 443,
  "connectionType": "HTTPS",
  "destServerHostname": "string"
}
```

---

## 5. Inventory Import Endpoints

### GET `/api/inventory/import-template`
Downloads an Excel (.xlsx) template pre-configured for bulk inventory import. Includes data validation (dropdowns) for Environment and Protocol fields.

### POST `/api/inventory/import`
Processes a bulk import of servers and applications from an uploaded Excel file.

**Request:** `multipart/form-data` with a file field containing the `.xlsx` file.

**Response (200 OK):**
```json
{
  "totalProcessed": 10,
  "savedCount": 8,
  "errors": [
    {
      "row": 2,
      "type": "Validation",
      "message": "App Code is required."
    }
  ],
  "conflicts": [
    {
      "row": 5,
      "appCode": "APP01",
      "message": "AppCode APP01 already exists with a different name."
    }
  ]
}
```

---

## 6. Universal Search Endpoints

### GET `/api/search?keyword=...`
Performs a case-insensitive unified search across Servers (Hostname, IP) and Applications (AppCode, AppName).

**Query Parameters:**
- `keyword` (string, required): The search term. Must be at least 2 characters long.

**Response (200 OK):**
```json
[
  {
    "id": "uuid",
    "type": "SERVER",
    "title": "ProductionServer01",
    "subtitle": "IP: 10.0.0.1",
    "matchReason": "Matched by Server Hostname"
  },
  {
    "id": "uuid",
    "type": "APP",
    "title": "CustomerPortal",
    "subtitle": "On Server: Host01 (Port: 443)",
    "matchReason": "Matched by App Name"
  }
]
```

---

## 8. Infrastructure Endpoints

### GET `/api/infrastructure/apps/{id}/dependencies-count`
Retrieves the total count of inbound and outbound dependencies for a specific application. Useful for pre-check before deletion or migration.

**Response (200 OK):**
```json
5
```

### PUT `/api/infrastructure/apps/migrate`
Updates a port mapping, effectively migrating an application to a new target server or updating its port.

**Request Body (`MigrateAppDto`):**
```json
{
  "portMappingId": "uuid",
  "targetServerId": "uuid",
  "newPortNumber": 8080
}
```

**Response (200 OK):**
```json
{
  "message": "Migration successful"
}
```

### DELETE `/api/infrastructure/apps/{id}/purge`
Performs a safe, cascading hard delete of an application and all its associated dependencies and port mappings.

**Response (200 OK):**
```json
{
  "message": "Application and dependencies purged successfully"
}
```

---

## 9. Error Handling
Errors follow a consistent format:
```json
{
  "error": "Detailed error message"
}
```
