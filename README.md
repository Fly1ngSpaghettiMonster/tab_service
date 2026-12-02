# TAB service

The backend for **live trip sharing** from the TAB Android app (`tab_mobile`).

While the phone shares a trip, it streams the trip's **raw** GPS samples here. The service stores them in TimescaleDB and pushes them to viewers who hold the share link. Nothing is filtered or smoothed on the server, so any UI can derive the same route and statistics as the phone.

Stack: ASP.NET Core (.NET 10) minimal API, SignalR, PostgreSQL + TimescaleDB, Docker Compose.

## Run

```bash
cp .env.example .env      # set POSTGRES_PASSWORD and TAB_API_KEY (e.g. `openssl rand -hex 24`)
docker compose up -d --build
curl http://localhost:8080/health        # {"status":"ok","version":"dev"}
```

The schema and the retention policy are applied automatically at startup (`src/TabService/Data/schema.sql`).

Postgres has no published port. To inspect the data:

```bash
docker compose exec db psql -U tab -d tab
```

| Env var | Default | Meaning |
| --- | --- | --- |
| `POSTGRES_PASSWORD` | (required) | Database password. Letters and digits only. |
| `TAB_API_KEY` | (required, ≥ 16 chars) | Key the phone must send to create a session. Same value as `EXPO_PUBLIC_TAB_API_KEY` in the app. |
| `TAB_ADMIN_KEY` | empty (admin off) | Unlocks the admin dashboard, `GET`/`DELETE /api/admin/sessions` and `GET /api/admin/analytics/*`. At least 32 characters. Must differ from `TAB_API_KEY`. |
| `TAB_PUBLIC_VIEWER_URL` | `https://tab.aabder.xyz/view` | Base of the share link. The viewer token is appended as `#fragment`. |
| `TAB_ALLOWED_ORIGINS` | empty | Comma-separated CORS origins, only needed if the viewer is served from another origin. |
| `TAB_RETENTION_DAYS` | `60` | Samples older than this are deleted, and sessions without activity for this long. |
| `TAB_HTTP_PORT` | `8080` | Host port of the API. |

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

Header: `X-Api-Key: <TAB_API_KEY>`. The phone makes the id and both tokens itself (base64url, at least 43 characters) and keeps them with the trip, so a trip always has one session and one link. Calling it again is harmless.

```json
{ "ownerToken": "…", "viewerToken": "…", "clientTripId": "42", "startedAtUtc": "2026-12-01T10:00:00Z",
  "locationSource": "fused high-accuracy 1000ms", "open": true }
```

- Unknown id (also after retention deleted it): the session is created, open or, with `open: false`, closed with reason `uploaded`.
- Known id with the right owner token: with `open: true` a closed, expired or paused session is opened again and **its link works again**. With `open: false` nothing changes.
- Returns `{ "sessionId", "viewerUrl", "lastSequence" }`.

Errors: `400` malformed token, `401` wrong key, `409` wrong owner token or link of another session.

### `POST /api/sessions/{id}/samples`

Header: `Authorization: Bearer <ownerToken>`. Body: 1 to 500 `SampleDto`. Also accepts **closed** sessions and never opens one, so a trip can be completed after it ended.

Returns `{ "received", "inserted", "rejected", "lastSequence" }`. `rejected` samples are invalid or older than the retention period. Limit: 240/min per IP.

### `POST /api/sessions/{id}/pause`

Header: `Authorization: Bearer <ownerToken>`. Returns `204`. The link keeps working and viewers receive `SessionPaused`. The pause ends with `PUT` (`open: true`) or the next `PublishSamples`.

### `POST /api/sessions`

Used by app versions before 2026.12.02; the server makes the id and tokens.

Header: `X-Api-Key: <TAB_API_KEY>`.

Request:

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

Request: `{ "reason": "ended" | "revoked" }`.

- Returns `204`.
- The link stops working immediately. Viewers receive `SessionClosed(reason)` and are disconnected.

### `GET /api/view`

Header: `X-Viewer-Token: <token from the link fragment>`.

- Returns the snapshot `{ session, samples[] }` with all raw samples, ordered by `sequence`.
- Returns `404` if the token is unknown or the session is closed.

### `GET /api/admin/sessions`

Header: `X-Admin-Key: <TAB_ADMIN_KEY>`.

- Returns every stored session, open or closed, latest trip first. Each entry has `sessionId`, `clientTripId`, `startedAtUtc`, `closedAt`, `closeReason`, `pausedAt`, `sampleCount`, `firstSampleUtc` and `lastSampleUtc`.
- Returns `401` for a wrong key, or when the admin key is not configured.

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

Header: `X-Admin-Key: <TAB_ADMIN_KEY>`. The range applies to `received_at`; `bucketMinutes` defaults to 60 and is clamped to 1-1440.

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

The web dashboard opens at `https://tab.aabder.xyz/view#<TAB_ADMIN_KEY>`. The domain root (`/`) redirects to `/view/`.

### `GET /health`

Checks the database connection. Returns:

```json
{ "status": "ok", "version": "2026.12.01-35122" }
```

`version` is `dev` in local builds. The commit hash is never exposed over HTTP.

### SignalR hub `/hubs/trip`

Use JSON protocol. Clients may use WebSockets only (`skipNegotiation: true`).

| Caller | Method | Returns |
| --- | --- | --- |
| phone | `Resume(sessionId, ownerToken)` | the highest stored sequence (-1 if none). Call it after every (re)connect. |
| phone | `PublishSamples(sessionId, ownerToken, SampleDto[] ≤ 500)` | the highest stored sequence. Duplicate sequences are ignored. |
| viewer | `Join(viewerToken)` | `Snapshot { session, samples[] }` |
| admin | `AdminJoin(adminKey, sessionId)` | `Snapshot` of any session. While it is open, live events follow as for a viewer. |

Events from server to viewer:

- `Samples(SampleDto[])`: newly stored samples only.
- `SessionClosed(reason)`: `ended`, `revoked` or `expired`.
- `SessionPaused()` and `SessionResumed()`: the phone paused the trip or goes on.

A sample can show up both in the snapshot and in a `Samples` event, so viewers should de-duplicate by `sequence`.

Hub errors are `HubException` messages: `unauthorized`, `session-closed`, `not-found`, `batch-too-large:N`.

`SampleDto` is the phone's raw fix (camelCase JSON):

```json
{ "sequence": 0, "segment": 0, "timestampUtc": "2026-11-06T10:00:01Z", "latitude": 47.47, "longitude": 19.05,
  "speedMps": 12.3, "accuracyMeters": 4.2, "altitudeMeters": 110.0, "heading": 87.0, "provider": "fused",
  "satellitesUsed": 14, "satellitesInView": 27, "speedAccuracyMps": 0.4, "bearingAccuracyDeg": 3.1 }
```

`segment` is the part of the trip, one more after each pause; 0 if missing. The phone sends only valid coordinates and timestamps. Samples with out-of-range coordinates or implausible timestamps are dropped, but they are still acknowledged.

## Database

- **`share_sessions`:** one row per share. It holds token hashes (never the tokens), `closed_at` / `close_reason`, `paused_at`, `last_seen_at` and `last_sequence`.
- **`gps_samples`:** a Timescale hypertable on `time`, one row per raw fix, keyed by `(session_id, sequence)`.

Retention works in two ways:

- A Timescale policy drops sample chunks older than `TAB_RETENTION_DAYS`.
- An hourly job deletes sessions without activity for that long, together with their samples. The same job closes sessions that have had no uploads for 12 h (`expired`), for example when the phone died mid-trip.

## Security notes

- **Tokens:** the owner and viewer tokens are 256-bit random values. Only their SHA-256 hashes are stored.
- **The viewer token is in the URL fragment** (`#…`). Browsers never send the fragment in requests, so it never appears in NPM or server logs. Clients pass it in a header or a hub argument. The phone's owner token travels in hub arguments for the same reason.
- **API key:** `TAB_API_KEY` protects session creation. It is built into the app, so anyone with the APK can extract it. That is acceptable for a single owner. If it leaks, rotate it in `.env` and in the app's `.env.local`.
- **Admin key:** `TAB_ADMIN_KEY` reveals every stored trip, so keep it out of the app and long (e.g. `openssl rand -hex 32`). The dashboard reads it from the link fragment, moves it into the tab's session storage and removes it from the address bar. Admin requests are limited to 120/min per IP; the key length is what makes guessing hopeless.
- **Revocation:** closing a share stops serving both new and old data and disconnects viewers. Sharing the same trip again makes the same link work again, for everyone who has it. A viewer can still keep whatever they already saw.
- **Location privacy:** a shared trip reveals where it starts and ends, which may be your home. Consider starting to share after leaving, or a future privacy-zone trim.
- **Rate limits:** per IP, 10/min for creating sessions, 30/min for opening, pausing and closing, 240/min for uploads, 60/min for snapshots and 120/min for hub connections.
- **Network:** the database is only reachable inside the Compose network.
