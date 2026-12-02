# TAB service

The backend for **live trip sharing** from the TAB Android app (`tab_mobile`).

While the phone shares a trip, it streams the trip's **raw** GPS samples here. The service stores them in TimescaleDB and pushes them to viewers who hold the share link. Nothing is filtered or smoothed on the server, so any UI can derive the same route and statistics as the phone.

Stack: ASP.NET Core (.NET 10) minimal API, SignalR, Npgsql, PostgreSQL 17 + TimescaleDB (`timescale/timescaledb:latest-pg17`), Docker Compose.

## Layout

| Path | Contents |
| --- | --- |
| `src/TabService/Program.cs` | Configuration, rate limits, CORS and every HTTP endpoint |
| `src/TabService/Contracts.cs` | Request/response records (`SampleDto`, `Snapshot`, admin and analytics shapes), close reasons |
| `src/TabService/Hubs/TripHub.cs` | SignalR hub `/hubs/trip` and its event names |
| `src/TabService/Live/` | `SessionService` (create, open, pause, close, delete), `SampleIngest` (validate, store, broadcast), `ConnectionTracker` (viewer connections) |
| `src/TabService/Data/` | `schema.sql`, `Database` (applies the schema and retention policy), `SessionStore`, `SampleStore` |
| `src/TabService/RetentionService.cs` | Hourly expiry and cleanup job |
| `src/TabService/Security/Tokens.cs` | Token generation, validation and hashing |
| `src/TabService/AppVersion.cs`, `Options.cs` | Build version; `Tab` settings |

## Run

```bash
cp .env.example .env      # set POSTGRES_PASSWORD and TAB_API_KEY (e.g. `openssl rand -hex 24`)
docker compose up -d --build
curl http://localhost:8080/health        # {"status":"ok","version":"dev"}
```

The schema and the retention policy are applied automatically at startup (`src/TabService/Data/schema.sql`; the API retries for about a minute while Postgres starts).

To compile without Docker: `dotnet build TabService.slnx`. Running it locally needs a TimescaleDB instance plus the settings `ConnectionStrings__Db` and `Tab__ApiKey` as environment variables.

Postgres has no published port. To inspect the data:

```bash
docker compose exec db psql -U tab -d tab
```

| Env var | Default | Meaning |
| --- | --- | --- |
| `POSTGRES_PASSWORD` | (required) | Database password. Letters and digits only. |
| `TAB_API_KEY` | (required, ≥ 16 chars) | Key the phone must send to create a session. Same value as `EXPO_PUBLIC_TAB_API_KEY` in the app. |
| `TAB_ADMIN_KEY` | empty (admin off) | Unlocks the admin endpoints (`GET`/`DELETE /api/admin/sessions`, `GET /api/admin/analytics/*`) and the hub's `AdminJoin`. At least 32 characters if set (the service refuses to start otherwise). Keep it different from `TAB_API_KEY` (not enforced). |
| `TAB_PUBLIC_VIEWER_URL` | `https://tab.aabder.xyz/view` | Base of the share link. The viewer token is appended as `#fragment`. |
| `TAB_ALLOWED_ORIGINS` | empty | Comma-separated CORS origins, only needed if the viewer is served from another origin. |
| `TAB_RETENTION_DAYS` | `60` | Samples older than this are deleted (and rejected on upload), and sessions without activity for this long. |
| `TAB_HTTP_PORT` | `8080` | Host port of the API (the container listens on 8080). |

Compose maps these to the ASP.NET settings `ConnectionStrings__Db`, `Tab__ApiKey`, `Tab__AdminKey`, `Tab__PublicViewerUrl`, `Tab__AllowedOrigins` and `Tab__RetentionDays`. Three more settings have defaults in `appsettings.json` and are not exposed in `.env`: `Tab__StaleSessionHours` (12), `Tab__MaxBatchSize` (500) and `Tab__PathBase` (empty; a path prefix if the API is not served from the domain root).

### Version

A version is a UTC date plus a 2-second tick (seconds since UTC midnight / 2), e.g. `2026.12.01-35122`. The deploy script computes it once and exports these variables before `docker compose build`:

| Variable | Example | Default | Used for |
| --- | --- | --- | --- |
| `TAB_VERSION` | `2026.12.01-35122` | `dev` | Image tag (`tab_service-api:<version>`), `/health`, startup log, image label |
| `NET_VERSION` | `2026.1201.35122` | `0.0.0` | Assembly and file version |
| `GIT_SHA` | `abc1234` | `unknown` | Commit in the startup log and the image label |

```bash
TAB_VERSION=2026.12.01-35122 NET_VERSION=2026.1201.35122 GIT_SHA=abc1234 docker compose build api
```

Without them, `docker compose up -d --build` makes a `dev` build. The service logs its version at startup, before it connects to the database:

```
TAB service 2026.12.01-35122 starting (assembly 2026.1201.35122.0, commit abc1234)
```

Docker Compose picks the image tag from `TAB_VERSION`, so set the same value for `docker compose up`.

## Nginx Proxy Manager

Create a **Proxy Host**:

- **Domain:** `tab.aabder.xyz`
- **Scheme / Forward host / port:** `http` / the server's LAN IP (or the container name if NPM shares a Docker network with it) / `8080`
- **Websockets Support: ON.** This is required: SignalR uses WebSockets, and the toggle adds the `Upgrade`/`Connection` headers.
- **SSL tab:** your certificate, plus *Force SSL*, *HTTP/2* and *HSTS*.
- **Custom Locations** `/view` and `/admin` forward to the web app's container (see the web repository's README). Everything else goes to this API.

You don't need NPM's **Streams**. Streams forward raw TCP/UDP ports, and all of this service's traffic is HTTPS on 443.

Only NPM should be able to reach port 8080. The service trusts the `X-Forwarded-*` headers it gets, so don't forward 8080 on your router.

## Data flow

```
phone ── PUT /api/sessions/{id} (X-Api-Key) ──────────► session created or opened again
phone ── SignalR /hubs/trip: Resume, PublishSamples ──► TimescaleDB ──► Samples event ──► viewers
viewer ─ SignalR /hubs/trip: Join(viewerToken) ───────► snapshot, then live Samples events
phone ── POST /api/sessions/{id}/pause (Bearer owner) ► link kept, viewers told
phone ── POST /api/sessions/{id}/close (Bearer owner) ► link dead, viewers disconnected
phone ── POST /api/sessions/{id}/samples (Bearer ...) ► late upload, also after closing
```

## API

### `PUT /api/sessions/{id}`

Header: `X-Api-Key: <TAB_API_KEY>`. The phone makes the id (a GUID) and both tokens itself (base64url, 43 to 128 characters) and keeps them with the trip, so a trip always has one session and one link. Calling it again is harmless.

```json
{ "ownerToken": "…", "viewerToken": "…", "clientTripId": "42", "startedAtUtc": "2026-12-01T10:00:00Z",
  "locationSource": "fused high-accuracy 1000ms", "open": true }
```

- Unknown id (also after retention deleted it): the session is created, open or, with `open: false`, closed with reason `uploaded`.
- Known id with the right owner token: with `open: true` a closed, expired or paused session is opened again, **its link works again** and viewers receive `SessionResumed`. With `open: false` nothing changes.
- Returns `{ "sessionId", "viewerUrl", "lastSequence" }`. `lastSequence` is the highest sequence acknowledged so far (-1 if none).

Errors: `400` malformed token or empty id, `401` wrong key, `409` wrong owner token or a viewer token that belongs to another session, `429` when rate limited (30/min per IP).

### `POST /api/sessions/{id}/samples`

Header: `Authorization: Bearer <ownerToken>`. Body: a JSON array of 1 to 500 `SampleDto` (otherwise `400`). Also accepts **closed** sessions and never opens one (nor ends a pause), so a trip can be completed after it ended.

Returns `{ "received", "inserted", "rejected", "lastSequence" }`. `rejected` samples are invalid (see `SampleDto` below); samples already stored count as neither inserted nor rejected. New samples are also pushed to live viewers. `401` for an unknown session or wrong token. Limit: 240/min per IP.

### `POST /api/sessions/{id}/pause`

Header: `Authorization: Bearer <ownerToken>`. Returns `204` (also when the session is closed or already paused; then nothing changes), `401` for an unknown session or wrong token. The link keeps working and viewers receive `SessionPaused`. The pause ends with `PUT` (`open: true`) or the next non-empty `PublishSamples`; viewers then receive `SessionResumed`.

### `POST /api/sessions`

Legacy: used by app versions before 2026.12.01-37739 (the current app uses `PUT`). The server makes the id and tokens; the session is created open.

Header: `X-Api-Key: <TAB_API_KEY>`.

Request (optional; every field may be missing):

```json
{ "clientTripId": "42", "startedAtUtc": "2026-11-06T10:00:00Z", "locationSource": "fused high-accuracy 1000ms" }
```

Response:

```json
{ "sessionId": "…", "ownerToken": "…", "viewerUrl": "https://tab.aabder.xyz/view#<viewerToken>" }
```

Errors: `401` for a wrong key, `429` when rate limited (10/min per IP).

### `POST /api/sessions/{id}/close`

Header: `Authorization: Bearer <ownerToken>`.

Request: `{ "reason": "ended" | "revoked" }`. A missing body or any other reason counts as `revoked`.

- Returns `204` (also if it was already closed), `401` for an unknown session or wrong token.
- The link stops working immediately. Viewers receive `SessionClosed(reason)` and are disconnected.

### `GET /api/view`

Header: `X-Viewer-Token: <token from the link fragment>`.

- Returns the snapshot `{ session, samples[] }` with all raw samples, ordered by `sequence`. `session` is `{ sessionId, startedAtUtc, locationSource, createdAt, lastSeenAt, lastSequence, closedAt, closeReason, pausedAt }`.
- A paused session is still served. Returns `404` if the header is missing, the token is unknown or the session is closed. Limit: 60/min per IP.

### `GET /api/admin/sessions`

Header: `X-Admin-Key: <TAB_ADMIN_KEY>`.

- Returns every stored session, open or closed, latest trip first (by `startedAtUtc`). Each entry has `sessionId`, `clientTripId`, `startedAtUtc`, `locationSource`, `createdAt`, `lastSeenAt`, `closedAt`, `closeReason`, `sampleCount`, `firstSampleUtc`, `lastSampleUtc` and `pausedAt`.
- Returns `401` for a wrong key, or when the admin key is not configured. All admin endpoints are limited to 120/min per IP.

### `DELETE /api/admin/sessions/{id}`

Header: `X-Admin-Key: <TAB_ADMIN_KEY>`. Permanently deletes one session and all its samples, for example a duplicate journey.

- If the session is still open, it is closed first with reason `revoked`: viewers get `SessionClosed("revoked")` and are disconnected. Admins watching it via `AdminJoin` get the same event.
- The session row and its samples are deleted in one transaction.
- Returns `204` once deleted, `404` if the session does not exist, `401` as above.
- Nothing remembers the deleted id: if the phone later sends `PUT /api/sessions/{id}` with the same id, the session is created again (samples uploaded to it without a `PUT` first are rejected with `401`).

### `GET /api/admin/analytics/samples?from=<ISO>&to=<ISO>`

Header: `X-Admin-Key: <TAB_ADMIN_KEY>`. `from` and `to` are optional ISO 8601 times (missing = unbounded; URL-encode a `+` offset, or use `Z`). Invalid times return `400`.

- Returns every session with at least one sample whose `time` is in `[from, to)`, oldest trip first, with only those samples, ordered by `sequence`:

  ```json
  { "sessions": [ { "session": { ... }, "samples": { "seq": [], "seg": [], "t": [], "rx": [], "lat": [], "lon": [],
      "spd": [], "spdAcc": [], "acc": [], "alt": [], "head": [], "brgAcc": [], "satU": [], "satV": [], "prov": [] } } ] }
  ```

- `session` has the shape of one `GET /api/admin/sessions` entry; its `sampleCount`, `firstSampleUtc` and `lastSampleUtc` cover all of the session's samples, not only the range.
- `samples` holds parallel arrays of equal length, one entry per sample: `seq` sequence, `seg` segment, `t` sample time and `rx` received time (Unix ms), `lat`/`lon`, then the optional fields (`null` where the phone sent none): `spd` speed m/s, `spdAcc` speed accuracy m/s, `acc` accuracy m, `alt` altitude m, `head` heading, `brgAcc` bearing accuracy deg, `satU`/`satV` satellites used/in view, `prov` provider.
- The response is gzip/Brotli-compressed when the client accepts it (only the analytics endpoints compress).
- Returns `401` as above.

### `GET /api/admin/analytics/pipeline?from=<ISO>&to=<ISO>&bucketMinutes=<int>`

Header: `X-Admin-Key: <TAB_ADMIN_KEY>`. The range `[from, to)` applies to `received_at` (both optional, as above); `bucketMinutes` defaults to 60 and is clamped to 1-1440.

```json
{
  "ingest": [ { "bucketStart": "2026-12-01T10:00:00+00:00", "samples": 123, "sessions": 2 } ],
  "latency": {
    "overall":  { "count": 0, "p50Ms": null, "p95Ms": null, "maxMs": null },
    "live":     { "count": 0, "p50Ms": null, "p95Ms": null, "maxMs": null },
    "uploaded": { "count": 0, "p50Ms": null, "p95Ms": null, "maxMs": null }
  }
}
```

- `ingest`: samples and distinct sessions per `time_bucket` of `received_at`, oldest first; empty buckets are omitted.
- `latency`: `received_at - time` in ms (`percentile_cont` for p50/p95). `live` covers sessions whose `closeReason` is not `uploaded` (open ones included), `uploaded` the ones uploaded after the trip. With `count` 0 the ms fields are `null`. Values can be negative if the phone's clock runs ahead.
- Returns `401` as above.

The admin dashboard (part of the web app) is at `https://tab.aabder.xyz/admin`, where the admin key is typed into a login screen. The API itself redirects the domain root (`/`) to `/view/`.

### `GET /health`

Checks the database connection (an error status if it is down). No authentication, no rate limit. Returns:

```json
{ "status": "ok", "version": "2026.12.01-35122" }
```

`version` is `dev` in local builds. The commit hash is never exposed over HTTP.

### SignalR hub `/hubs/trip`

JSON protocol only. Clients may use WebSockets only (`skipNegotiation: true`). Server keep-alive is 15 s, the client timeout 30 s, and one message may be at most 512 KB. Hub requests (negotiate and connect) are limited to 120/min per IP.

| Caller | Method | Returns |
| --- | --- | --- |
| phone | `Resume(sessionId, ownerToken)` | the highest acknowledged sequence (-1 if none). Call it after every (re)connect. |
| phone | `PublishSamples(sessionId, ownerToken, SampleDto[] ≤ 500)` | the highest acknowledged sequence. Duplicate sequences are ignored; a non-empty batch ends a pause. |
| viewer | `Join(viewerToken)` | `Snapshot { session, samples[] }`, the same shape as `GET /api/view` |
| admin | `AdminJoin(adminKey, sessionId)` | `Snapshot` of any session, open or closed. If it is open, live events follow as for a viewer, but closing does not disconnect the admin. |

`Resume` and `PublishSamples` only work on open sessions. The acknowledged sequence is the highest sequence ever sent, invalid samples included, so the phone does not resend them.

Events from server to viewer:

- `Samples(SampleDto[])`: newly stored samples only.
- `SessionClosed(reason)`: `ended`, `revoked` or `expired`.
- `SessionPaused()` and `SessionResumed()`: the phone paused the trip or goes on (`SessionResumed` is also sent when a closed session is opened again).

A sample can show up both in the snapshot and in a `Samples` event, so viewers should de-duplicate by `sequence`.

Hub errors are `HubException` messages: `unauthorized` (wrong owner token or admin key, or unknown session for the phone), `session-closed` (phone methods on a closed session), `not-found` (`Join` with an unknown token or closed session, `AdminJoin` with an unknown id), `batch-too-large:N`.

`SampleDto` is the phone's raw fix (camelCase JSON):

```json
{ "sequence": 0, "segment": 0, "timestampUtc": "2026-11-06T10:00:01Z", "latitude": 47.47, "longitude": 19.05,
  "speedMps": 12.3, "accuracyMeters": 4.2, "altitudeMeters": 110.0, "heading": 87.0, "provider": "fused",
  "satellitesUsed": 14, "satellitesInView": 27, "speedAccuracyMps": 0.4, "bearingAccuracyDeg": 3.1 }
```

`sequence`, `timestampUtc`, `latitude` and `longitude` are required; the rest may be `null` or missing. `segment` is the part of the trip, one more after each pause; 0 if missing. A sample is dropped (counted as `rejected`) if its sequence or segment is negative, its coordinates are out of range, or its timestamp is older than `TAB_RETENTION_DAYS` or more than 1 h in the future. Dropped samples are still acknowledged. A sequence is stored once per session; a resent one is ignored even if its other fields differ.

## Database

- **`share_sessions`:** one row per share (primary key `id` uuid). It holds `client_trip_id`, `started_at_utc`, `location_source`, the SHA-256 token hashes `owner_token_hash` / `viewer_token_hash` (unique; never the tokens), `created_at`, `last_seen_at`, `closed_at` / `close_reason` (`ended`, `revoked`, `expired` or `uploaded`), `paused_at` and `last_sequence`.
- **`gps_samples`:** a Timescale hypertable on `time` (1-day chunks), one row per raw fix: `session_id`, `sequence`, `segment`, `time`, `received_at` (server time, used by the pipeline analytics), `latitude`, `longitude` and the optional fields of `SampleDto`. A unique index on `(session_id, sequence, time)` plus an insert check keep one row per `(session_id, sequence)`. There is no foreign key to `share_sessions`.

The schema is idempotent (`CREATE ... IF NOT EXISTS`, `ADD COLUMN IF NOT EXISTS`) and runs on every startup.

Retention works in two ways:

- A Timescale policy drops sample chunks older than `TAB_RETENTION_DAYS`. It is re-created at every startup, so a changed value takes effect on restart.
- A job that runs at startup and then hourly deletes sessions whose `created_at` and `last_seen_at` are both older than that, together with their samples. The same job closes open sessions without activity (uploads, pause, reopen) for 12 h (`expired`), for example when the phone died mid-trip, and disconnects their viewers.

## Security notes

- **Tokens:** the owner and viewer tokens are random values of at least 256 bits (made by the phone, or by the server for the legacy `POST /api/sessions`). Only their SHA-256 hashes are stored, and keys and tokens are compared in constant time.
- **The viewer token is in the URL fragment** (`#…`). Browsers never send the fragment in requests, so it never appears in NPM or server logs. Clients pass it in a header or a hub argument. The phone's owner token travels in hub arguments for the same reason.
- **API key:** `TAB_API_KEY` protects session creation. It is built into the app, so anyone with the APK can extract it. That is acceptable for a single owner. If it leaks, rotate it in `.env` and in the app's `.env.local`.
- **Admin key:** `TAB_ADMIN_KEY` reveals every stored trip, so keep it out of the app and long (e.g. `openssl rand -hex 32`). The dashboard at `/admin` asks for it on a login screen and keeps it in the tab's session storage; it is sent in the `X-Admin-Key` header or as an `AdminJoin` argument, never in a URL. Admin requests are limited to 120/min per IP; the key length is what makes guessing hopeless.
- **Revocation:** closing a share stops serving both new and old data and disconnects viewers. Sharing the same trip again makes the same link work again, for everyone who has it. A viewer can still keep whatever they already saw.
- **Location privacy:** a shared trip reveals where it starts and ends, which may be your home. Consider starting to share after leaving, or a future privacy-zone trim.
- **Rate limits:** fixed one-minute windows per client IP (taken from `X-Forwarded-For`): 10/min for `POST /api/sessions`, 30/min for `PUT`, pause and close, 240/min for sample uploads, 60/min for `GET /api/view`, 120/min for the hub and 120/min for admin endpoints. Rejections return `429`.
- **CORS:** off unless `TAB_ALLOWED_ORIGINS` is set; then those origins may call the API and hub with credentials.
- **Network:** the database is only reachable inside the Compose network.
