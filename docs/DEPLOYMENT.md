# Deployment guide

What a deployment has to supply beyond the image itself. Routes are in [API.md](API.md), the schema
in [DATABASE.md](DATABASE.md), and the design in [ARCHITECTURE.md](ARCHITECTURE.md), which also
holds the table of settings that stop the process when they are wrong.

## Before the first start

- **Configuration comes from the environment or a secret store**, never from the tracked
  `appsettings*.json`. `appsettings.example.json` lists the keys without values.
- **`AllowedHosts`** must name the public host and anything the health probes call by address or
  service name; an empty value or `*` is refused outside Development.
- **`DataProtection:KeysPath` and `DataProtection:ApplicationName`** must be set, and the path must
  sit on a volume that survives a restart, or previously issued cursors stop decrypting.
- **`Identity:SigningKey`** must be a real random secret of at least 32 bytes; the template value
  and single-character repeats are refused.
- **`Cors:AllowedOrigins`** must list the frontend origin(s). When the key is absent the API falls
  back to `http://localhost:5173` and `http://localhost:3000`, so a production browser origin is
  refused until it is added.
- **The schema must already match the code.** Migrations are a manual step
  (`dotnet AuditNode.API.dll --migrate-only`); the API refuses to start when the database is behind.
- **Health probes**: `/health/live` and `/health/ready` are anonymous and are what a container
  orchestrator should call.

## Runtime probing

Probing ships **off**: there is no `RuntimeProbe` section in `appsettings.json`, the section may
stay empty, and every value has a code default.

| Key | Default | Meaning |
|---|---|---|
| `AllowedRanges` | empty | Addresses or CIDR networks the prober may contact. Empty disables probing entirely. |
| `IntervalSeconds` | 30 | Seconds between two probe rounds. |
| `TimeoutSeconds` | 3 | Seconds a single TCP connect or HTTP request may take. |
| `MaxParallel` | 20 | Targets one round may check at the same time. |
| `HistoryHours` | 24 | How long status transitions are kept before the prober deletes them. |

The five defaults are **provisional**: the interval, timeout, concurrency and retention are still
awaiting confirmation, so treat them as the current behaviour rather than a settled policy. They are
configuration, not code — changing one is a configuration change plus a restart, and no redeploy of
the image is needed.

### Turning probing on and off

- **On**: set `RuntimeProbe:AllowedRanges` to the addresses or networks this deployment owns and
  restart. Without at least one range the hosted service logs `Runtime probing is off` once and
  exits; nothing is contacted and no status changes.
- **Off**: empty the list (or remove the section) and restart. Per-port probing can also be switched
  off from the UI by an owner or editor, which stops that mapping being checked while the service keeps
  running for the others.
- **A restart is required** for any change to the section: the options and the derived allow-list are
  bound once at start-up, and the background service reads the interval once when it starts.

### Allowed ranges

- An entry is either a single address (`10.0.0.5`) or a CIDR network (`10.0.0.0/24`).
- An **empty list means nothing is probed**, not everything. This is deliberate: a prober that
  defaults to the whole network would scan whatever the inventory happens to contain.
- A range written with host bits set is read as its network (`10.1.0.1/24` becomes `10.1.0.0/24`).
  A `/16` covers all 65 536 addresses in it; keep entries as narrow as the estate allows.
- An entry that is neither an address nor a network stops the API at start-up with the offending
  value in the message, so a typo is caught before any traffic is sent.
- Only the **server's stored IP address** is used. Host names are not resolved, so a server recorded
  without an IP is never contacted. Update the server's address when it moves.

### What is probed

- Only port mappings with probing enabled, and only ports whose server address is inside the allowed
  ranges. A mapping that falls outside a range is not contacted and keeps its last stored status and
  `checked_at`.
- `TCP` opens a connection and closes it. `HTTP` sends a `GET` to `http://<ip>:<port><path>` (`/`
  when no path is stored) and treats any status below 500 as answered; redirects are not followed
  and no proxy is used.
- A refusal, a timeout or an unreadable response is stored as `DOWN`. Latency is recorded only for a
  successful check.

## Reverse proxy and the live status channel

Browsers reach the hub at `/api/v1/probe-status/hub` on the API origin. Two things are easy to
break silently behind a proxy:

1. **WebSocket upgrades must pass through.** The hub prefers WebSocket; a proxy that drops the
   upgrade headers pushes the client to long polling, and one that buffers responses can stall it.
   With nginx:

   ```nginx
   location /api/v1/probe-status/hub {
       proxy_pass http://api:8080;
       proxy_http_version 1.1;
       proxy_set_header Upgrade $http_upgrade;
       proxy_set_header Connection "upgrade";
       proxy_set_header Host $host;
       # Above the hub's keep-alive interval so an idle connection is not cut.
       proxy_read_timeout 120s;
   }
   ```

2. **The query string must survive.** A WebSocket handshake cannot carry an `Authorization`
   header, so the client presents the access token as `access_token` in the query. A proxy that
   rewrites or strips query parameters refuses every connection.

3. **The query string must stay out of the access log.** The same token is part of the request
   line, and the default `combined` format logs `$request`, which includes it. Log this location
   with `$uri` (the path without arguments) instead:

   ```nginx
   # http block
   log_format hub_no_query '$remote_addr - $remote_user [$time_local] '
                           '"$request_method $uri $server_protocol" $status $body_bytes_sent '
                           '"$http_referer" "$http_user_agent"';

   # server block, inside the hub location
   location /api/v1/probe-status/hub {
       # ...
       access_log /var/log/nginx/auditnode-hub.log hub_no_query;
   }
   ```

   `access_log off;` in that location is the other correct choice when hub traffic does not need
   to be counted. Any other proxy needs the same rule: keep query strings out of the log line for
   this location, or do not log it at all.

   The API never writes that request line, whatever the log level: a logging filter in
   `Program.cs` caps the hosting request-log category at `Warning` after configuration is read, and
   drops any rule configured for it, so raising host logging for troubleshooting cannot bring the
   token back.

The channel is also a normal CORS caller during negotiation, so the frontend origin must be in
`Cors:AllowedOrigins`. Expect a reconnect about every 15 minutes: the API closes the connection when
its access token expires (the token lifetime is fixed in `IdentityTokenIssuer`), and the client
reconnects with a fresh token and reloads the REST snapshot.

## Scaling the API horizontally

The hub keeps its connections in process memory and SignalR runs without a backplane, so a status
change is pushed only to the connections held by the instance that recorded it.

Run the prober on **one instance only**: set `RuntimeProbe:RunProber` to `false` on every other
instance. The default is `true`, which is what a single-instance deployment needs and what keeps an
existing deployment unchanged. Every instance still serves REST and the hub; only the instance with
`RunProber=true` contacts the targets, so each port mapping is checked once per interval instead of
once per instance.

Browsers connected to an instance that does not probe see a status change after they reload the REST
snapshot, not when it happens, because there is no cross-instance push. A SignalR backplane is not
implemented; sticky sessions alone do not fix that.
