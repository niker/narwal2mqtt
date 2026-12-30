# narwal2mqtt

Control your Narwal robot vacuum from any browser — and wire it straight into
Home Assistant. *(narwal2mqtt is an independent community project and is not
affiliated with Narwal.)* It's a self-hosted web app that talks to the Narwal cloud with
your existing account, so your robot keeps working with the official phone app
at the same time.

## What it can do

- **Full control from the web** — start/pause/stop cleaning, send the robot
  back to the dock, pick fan power and mop humidity, trigger mop washing/drying
  and dust collection.
- **Live map** — floor plan with room outlines, the robot's current position
  and heading, its cleaned path, and the dock — refreshed continuously.
- **Clean specific rooms** — tap the rooms you want done, or run a whole floor.
- **Quick-start profiles** — your custom profiles from the Narwal app (including
  rectangular zones like "clean under the table") appear automatically, can be
  launched with one click, edited, created and deleted — changes sync back to
  the official app and the cloud.
- **Multi-vacuum** — manage several Narwal robots from one install.
- **Sensors & info** — battery, cleaning progress, area/time, tank and
  consumable status, error states, cleaning history, schedules.
- **Home Assistant auto-discovery** — with an MQTT broker configured, the vacuum
  entity, room/mode selects, sensors, buttons and a live map image are added to
  Home Assistant automatically. Quiet by design: chatty entities stay disabled
  until you enable them.
- **Made for dashboards** — the whole UI can be embedded in an HA dashboard via
  an iframe card (token in the URL), and the map image is available as an HA
  camera-style entity.
- **REST API with OAuth tokens** — script it or build your own UI: obtain a
  bearer token, then drive everything programmatically. Long-lived API tokens
  can be created in the Admin tab.
- **User management** — login-protected UI (starts as `admin` / `admin`), with
  multiple users and roles.

## How it works

The server logs in to the Narwal cloud (EU or US) with your app account and
keeps a live connection for status and maps. Nothing is installed on the robot
and no local-network hacks are needed — the robot just needs its normal
internet connection, and you can still use the official app as usual.

## Quick start (Docker)

Requirements: Docker with Compose, a Narwal app account, internet access.

```bash
git clone https://github.com/<you>/narwal2mqtt.git
cd narwal2mqtt
cp .env.example .env      # then edit .env with your details
docker compose up -d --build
```

Open `http://<your-server>:5080` and log in with **admin / admin**
(change the password in the Admin tab right away).

### Container image (ghcr.io)

Images are built automatically by GitHub Actions (`.github/workflows/docker.yml`)
for `linux/amd64` + `linux/arm64` — no local Docker needed to publish:

```bash
git tag v1.0.0 && git push origin v1.0.0     # pushes :1.0.0 and :latest to ghcr.io
docker pull ghcr.io/<you>/narwal2mqtt:latest
```

To run without building from source, swap `build ./src` in your compose file for
`image: ghcr.io/<you>/narwal2mqtt:latest`.

Optional local build / Docker Hub mirror (`scripts/docker-publish.sh`) needs QEMU
registered on the build host (Ubuntu ≥26.04: `apt install qemu-user qemu-user-binfmt`;
older: `qemu-user-static binfmt-support`; package-free alt:
`docker run --privileged --rm tonistiigi/binfmt --install arm64`):

```bash
docker login -u <yourhubuser>
HUB=docker.io/<yourhubuser> TAG=1.0.0 LATEST=1 ./scripts/docker-publish.sh   # build + push
./scripts/docker-publish.sh --load                                          # local amd64 test only
```

## Home Assistant

1. Set up the MQTT integration/add-on in Home Assistant.
2. Put the broker address and credentials into `.env`
   (`NARWAL__HAMQTT__*`) and restart the container.
3. Devices appear automatically: a vacuum entity (start / pause / return to
   dock / fan speeds), selects for rooms, quick-start profiles and mop
   humidity, buttons for mop washing/drying and dust collection, battery and
   status sensors, and a map image entity that updates every second while
   cleaning.

Embed the full web UI in an HA dashboard card:

```yaml
type: iframe
url: http://<your-server>:5080/?access_token=<your-api-token>
aspect_ratio: 4:3
```

Create the API token in the Admin tab so the link never expires.

## API in short

```bash
# get a token
curl -X POST http://<server>:5080/api/oauth/token \
  -d 'grant_type=password&username=admin&password=<password>'
```

Then, with `Authorization: Bearer <token>`:

| Endpoint | What it does |
|---|---|
| `GET /api/devices` | list your vacuums |
| `GET /api/devices/{id}/state` | current state |
| `POST /api/devices/{id}/clean/start` | start cleaning (whole floor or rooms) |
| `POST /api/devices/{id}/quick-start` | run a quick-start profile |
| `POST /api/devices/{id}/return-dock` | send it home |
| `GET /api/devices/{id}/map.png` | rendered live map |
| `GET /api/devices/{id}/rooms` | room list |
| `GET/POST/DELETE /api/devices/{id}/custom-profiles` | manage profiles |

The web UI itself uses this same API — everything it shows you can script.

## Configuration

All settings come from environment variables (see `.env.example`):

| Variable | Meaning |
|---|---|
| `NARWAL__EMAIL` / `NARWAL__PASSWORD` | your Narwal app account |
| `NARWAL__REGION` | `eu` or `us` |
| `NARWAL__HAMQTT__ENABLED` | `true` to publish to Home Assistant |
| `NARWAL__HAMQTT__HOST` / `PORT` / `USER` / `PASSWORD` | your MQTT broker |

User accounts and tokens are stored in a small SQLite database on the
`narwal2mqtt-data` volume — back that volume up if you care about your users.

## Technology

- Backend: **.NET 10 ASP.NET Core** (REST API, OAuth2-style tokens, SignalR
  live updates, MQTT client for both the Narwal cloud and Home Assistant
  discovery)
- Frontend: **Vue 3 + TypeScript + Vite**
- Storage: SQLite
- The Narwal cloud protocol (REST + MQTT) was reverse-engineered from the
  official Android app; no vendor SDK.

## Notes

- narwal2mqtt is not affiliated with Narwal; it uses the public cloud
  endpoints, which may change.
- Deleting/editing profiles works against the cloud, so changes are visible in
  the official app within seconds.

## License

Apache License 2.0 — see [LICENSE](LICENSE).
