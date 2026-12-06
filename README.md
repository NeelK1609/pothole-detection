# Pothole Detection Platform

Vehicles with a camera and GPS detect potholes as they drive. Each pothole gets a precise
location and a photo, and appears on a map that road crews work from. When several vehicles
pass the same pothole, the platform merges their reports into a single pothole record.
That record is confirmed automatically, then tracked through repair.

```
 ┌──────────── Vehicle (Jetson / Raspberry Pi) ────────────┐            ┌──────────── Azure ─────────────────────────┐
 │ Camera ─▶ YOLO detector ─▶ severity + distance estimate │            │  Container Apps: Pothole.Api (.NET 8)       │
 │ GPS (gpsd/NMEA) ─▶ geotag (projected ahead of vehicle)  │  HTTPS     │   • device auth, idempotent ingest          │
 │      ─▶ local dedup ─▶ SQLite outbox (offline-safe)     │──────────▶ │   • geo-merge within 8 m (PostGIS)          │
 │      ─▶ uploader (retry, backoff, dead-letter)          │ multipart  │   • status workflow + audit trail           │
 └─────────────────────────────────────────────────────────┘            │  PostgreSQL + PostGIS │ Blob Storage (img)  │
                                                                        │  Key Vault │ App Insights │ ACR             │
                                    Dashboard (Leaflet map) ◀───────────│  REST + GeoJSON (ArcGIS / QGIS)             │
                                                                        └─────────────────────────────────────────────┘
```

## Repository layout

| Path | What it is |
|---|---|
| [backend/](backend/) | ASP.NET Core 8 minimal API, EF Core + PostGIS, xUnit tests, Dockerfile |
| [backend/src/Pothole.Api/wwwroot/](backend/src/Pothole.Api/wwwroot/) | Operations dashboard (map, filters, status updates) |
| [edge/](edge/) | Python agent for the in-vehicle unit, with tests and Docker images (generic + Jetson) |
| [edge/training/](edge/training/) | Script to fine-tune and export the YOLO pothole model |
| [infra/main.bicep](infra/main.bicep) | Azure infrastructure as code |
| [.github/workflows/](.github/workflows/) | CI (build, test, lint IaC, images) and a manual OIDC deploy |
| [docs/](docs/) | Architecture decisions, security, and operations runbook |

## Quick start (no hardware needed)

```bash
docker compose --profile sim up --build
```

Open http://localhost:8080 to see the dashboard, or http://localhost:8080/swagger for the API.
A simulated vehicle loops through downtown Winnipeg at 60 km/h and reports 25 virtual potholes.
Each loop adds detections to the same potholes, and after 3 detections a pothole becomes **Confirmed**.
To change a status in the dashboard, click **Admin key** and enter `dev-admin-key-change-me`.

Without Docker:

```bash
docker compose up db -d
cd backend && dotnet run --project src/Pothole.Api            # http://localhost:5xxx
cd edge && python3 -m venv .venv && .venv/bin/pip install -e ".[dev,camera]"
.venv/bin/python -m pothole_edge --camera synthetic --detector mock --gps sim \
    --api-url http://localhost:<port> --device-key pk_devsim01.local-dev-secret-change-me --data-dir ./data
```

## Tests

```bash
cd backend && dotnet test        # ingest/merge logic, idempotency, validation, API keys, geo locking
cd edge && .venv/bin/pytest      # NMEA/gpsd parsing, severity, dedup, outbox durability, uploader retries
```

## Putting it in a real vehicle

1. **Train the model.** See [edge/training/train.py](edge/training/train.py). Public pothole datasets
   are enough to start. Accuracy on your roads depends on adding footage from your own cameras.
2. **Hardware:** a Jetson Orin Nano (recommended) or a Raspberry Pi 5 with a Hailo or Coral accelerator,
   a USB or CSI camera mounted behind the windscreen, a u-blox GNSS receiver, LTE, and 12 V power
   through an ignition-sensing supply.
3. **Register the vehicle:** `POST /api/v1/devices` with the admin key. The response contains the
   device API key, which is shown only once.
4. **Install** with either [edge/Dockerfile.jetson](edge/Dockerfile.jetson) or the systemd unit in
   [edge/deploy/](edge/deploy/). Configure it through `/etc/pothole-edge/env`
   (see [env.example](edge/deploy/env.example)).
5. **Calibrate** `CameraCalibration` in [analysis.py](edge/pothole_edge/analysis.py) for the camera mount.
   Location accuracy and severity estimates depend on it.

## Deploying to Azure

See [docs/operations.md](docs/operations.md). In short, run the **Deploy** GitHub workflow. It
provisions [infra/main.bicep](infra/main.bicep), builds the image in ACR, and rolls out a new
Container Apps revision. It signs in with OIDC, so no Azure credentials are stored in GitHub.
