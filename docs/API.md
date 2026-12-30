# API reference

For advanced users and integrators. The web UI itself is a pure client of this
API — everything it shows or does can be scripted.

Base URL: `http://<server>:5080`. Every endpoint below requires
`Authorization: Bearer <token>` unless marked public. JSON in, JSON out.

## Authentication

```bash
curl -X POST http://<server>:5080/api/oauth/token \
  -d 'grant_type=password&username=admin&password=<password>'
# → { "access_token": "...", "token_type": "Bearer", "expires_in": ... }
```

- OAuth2-style **password grant**; the token is a bearer JWT.
- Long-lived **API tokens** can be created in the Admin tab. They work as
  bearer tokens and as `?access_token=` query parameter (used by the iframe
  embed and the SignalR hub).
- Public endpoints: `GET /api/health`, `POST /api/oauth/token`.

### Sessions

| Method & path | Purpose |
|---|---|
| `GET /api/auth/me` | current user |
| `GET` / `PUT /api/auth/prefs` | per-user UI preferences |

### Admin (role `admin`)

| Method & path | Purpose |
|---|---|
| `GET /api/admin/users` · `POST /api/admin/users` | list / create users |
| `PUT` / `DELETE /api/admin/users/{id}` | update / delete a user |
| `GET /api/admin/tokens` · `POST /api/admin/tokens` | list / create API tokens |
| `DELETE /api/admin/tokens/{id}` | revoke an API token |

## Devices

| Method & path | Purpose |
|---|---|
| `GET /api/devices` | list your vacuums (`id`, name, model) |
| `GET /api/devices/{id}/state` | full current state (battery, mode, position, tanks, errors…) |
| `GET /api/devices/{id}/stats` | lifetime / session counters |
| `GET /api/devices/{id}/history` | cleaning history |
| `GET /api/devices/{id}/consumables` | consumable wear levels |
| `GET /api/devices/{id}/settings` | device settings |

## Cleaning commands

| Method & path | Body | Purpose |
|---|---|---|
| `POST /api/devices/{id}/clean/start` | see below | start cleaning |
| `POST /api/devices/{id}/pause` | – | pause |
| `POST /api/devices/{id}/resume` | – | resume |
| `POST /api/devices/{id}/stop` | – | stop and stop dock routines |
| `POST /api/devices/{id}/return-dock` | – | send robot home |
| `POST /api/devices/{id}/wash-mop` | – | wash the mop now |
| `POST /api/devices/{id}/wash-dry-mop` | – | wash & dry the mop now |
| `POST /api/devices/{id}/dry-mop` | – | dry mop now |
| `POST /api/devices/{id}/dust-gather` | – | empty robot into dock |
| `PUT /api/devices/{id}/fan-level` | `{ "level": "Mute\|Normal\|Strong\|Deep\|Super" }` | fan power |
| `PUT /api/devices/{id}/mop-humidity` | `{ "level": "Dry\|Normal\|Wet" }` | mop humidity |

`clean/start` body (all fields optional, defaults shown):

```json
{
  "mode": "Smart",        // Smart | Sweep | Mop | Sync | SweepThenMop
  "whole": true,          // true = whole floor; false = use "rooms"
  "rooms": [1, 4],        // ordered room ids (GET /api/devices/{id}/rooms)
  "fanLevel": "Normal",
  "mopHumidity": "Normal",
  "times": 1              // passes
}
```

## Rooms, profiles, schedules

| Method & path | Purpose |
|---|---|
| `GET /api/devices/{id}/rooms` | room list (ids used by `clean/start`) |
| `GET /api/devices/{id}/quick-profiles` | cloud quick-start schemes |
| `POST /api/devices/{id}/quick-start` | run one: `{ "profile": "name" }` or `{ "schemeId": "..." }` |
| `GET` / `POST /api/devices/{id}/custom-profiles` | list / create custom profiles (zones) |
| `GET` / `PUT` / `DELETE /api/devices/{id}/custom-profiles/{pid}` | read / edit / delete one |
| `GET /api/devices/{id}/schedules` | cloud schedules (incl. next run time) |
| `POST /api/devices/{id}/schedules/{uuid}/toggle` | enable/disable a schedule |
| `POST /api/devices/{id}/schedules/{uuid}/run-now` | fire a schedule immediately |

Custom-profile create/edit body carries the zone rectangles, mode, fan level,
humidity and passes — inspect what `GET /custom-profiles` returns and mirror it.

## Map

| Method & path | Purpose |
|---|---|
| `GET /api/devices/{id}/map.png` | rendered live map (transparent PNG; add `?scale=2` for crisp HA display) |
| `GET /api/devices/{id}/map/meta` | map geometry: pixel size, origin, resolution, rooms, dock pose |
| `GET /api/devices/{id}/map` | current pose + cleaned path points |
| `GET /api/devices/{id}/map/raw` | raw map layers (advanced rendering) |

## Live feed & escape hatch

- **SignalR hub** `/hubs/narwal` (authorize with bearer or `?access_token=`):
  pushes state, map and profile changes as they happen — this is what the web
  UI consumes.
- `POST /api/devices/{id}/raw-cmd` `{ "cmd": "...", "hexBody": "...", "timeoutS": 10 }`
  sends a raw cloud command (for experimenting; use at your own risk).
