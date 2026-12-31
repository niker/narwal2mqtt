# narwal2mqtt

Control your Narwal robot vacuum from any browser — and wire it straight into
Home Assistant. Self-hosted, one Docker container, no firmware mods.

> **Unofficial community project.** narwal2mqtt is not affiliated with,
> endorsed by, or sponsored by Narwal. It works with your robot through the
> Narwal cloud: you need a Narwal app account and an internet connection, and
> your official phone app keeps working in parallel.

## What you can do

- Start / pause / stop cleaning, send the robot back to the dock
- Watch a **live map**: rooms, robot position, cleaned path, dock
- Clean specific rooms or whole floors with one tap
- Launch, create and edit **quick-start profiles** (including rectangular
  zones) — they stay in sync with the official app
- Set fan power and mop humidity; trigger mop washing/drying and dust collection
- Battery, cleaning progress, tanks, consumables, errors, history, schedules
- Several robots in one install
- **Home Assistant**: a vacuum entity, room/quick-clean/mop selects, buttons,
  sensors and a live map image appear automatically via MQTT auto-discovery
- Embed the whole UI in an HA dashboard with an iframe card
- REST API with OAuth tokens for your own scripts and automations

Web UI:

<img width="1049" height="937" alt="obrazek" src="https://github.com/user-attachments/assets/7e7e1f9e-006b-4f9e-aa6a-37fdc931f184" />

Home Assistant:

<img width="247" height="660" alt="obrazek" src="https://github.com/user-attachments/assets/5553ff42-4b6a-49a5-b701-702bf4f73dd1" />


## Get running in ~15 minutes

Requirements: Docker with Compose, a Narwal app account, internet access.

```bash
git clone https://github.com/niker/narwal2mqtt.git
cd narwal2mqtt
cp .env.example .env
nano .env 
```

Add your Narwal account + MQTT broker details, then CTRL+X -> Y -> ENTER to save. The MQTT part is optional if you only want the webui without HA integration.

Then start the app:
```bash
docker compose up -d
```

Open `http://<your-server>:5080` and log in with **admin / admin** — change
the password in the Admin tab right away.

## Home Assistant integration

Entities over MQTT:

1. Set up an MQTT broker in Home Assistant if you haven't already and put the address and login to narwal2mqtt `.env` file.
2. Devices appear on their own as a MQTT device: a vacuum entity, selects for rooms, quick
   profiles and mop humidity, buttons for mop washing/drying and dust
   collection, battery & status sensors, and a map image that refreshes while
   cleaning. Chatty sensors arrive disabled — switch on what you want.

Embed the full UI in an HA dashboard card:

```yaml
type: iframe
url: http://<your-server>:5080/?access_token=<api-token>
aspect_ratio: 4:3
```

Create a non-expiring API token in the Admin tab so the link never dies.

## Advanced

- REST / OAuth API reference: [docs/API.md](docs/API.md)
- Live update feed for your own frontend: SignalR hub at `/hubs/narwal`
- Users, tokens and settings live in a small SQLite database under `./data` —
  back that folder up.

## Trademark

narwal2mqtt is an independent community project. It is not affiliated with,
endorsed by, or sponsored by Narwal or its affiliates. All Narwal trademarks
and product names are the property of Narwal and are mentioned here only to
describe what this software works with.

## License

Apache License 2.0 — see [LICENSE](LICENSE).
