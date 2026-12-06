# Operations runbook

## First deployment (personal Azure subscription)

```bash
az login                                    # personal account
az account set --subscription "Azure subscription 1"
az group create -n rg-pothole-dev -l canadacentral
az deployment group create -g rg-pothole-dev -f infra/main.bicep \
  -p environmentName=dev postgresAdminPassword='<strong-password>' adminApiKey="$(openssl rand -base64 32)"
```

Next, build and roll out the API image:

```bash
ACR=$(az acr list -g rg-pothole-dev --query "[0].loginServer" -o tsv)
az acr build -r "$ACR" -t pothole-api:v1 backend
az containerapp update -g rg-pothole-dev -n ca-pothole-api-dev --image "$ACR/pothole-api:v1"
```

After that, use the **Deploy** GitHub workflow. Its header comments list the one-time OIDC setup.

**Rough cost (dev):** about CAD $40–60 per month. The PostgreSQL B1ms server is most of it.
Container Apps at 1 replica, Basic ACR, Key Vault and a small amount of storage cost little.
Stop the PostgreSQL server when you aren't using it.

## Registering a vehicle

```bash
curl -X POST https://<api>/api/v1/devices -H "X-Admin-Key: $ADMIN_KEY" \
     -H "Content-Type: application/json" -d '{"name":"Truck 12","vehicleId":"MB-TRK-12"}'
```

Put the returned `apiKey` in `/etc/pothole-edge/env` on the unit. The API returns it only once.

## Health and monitoring

- `/health/live` checks that the process is up. `/health/ready` checks that the database is reachable.
- Application Insights collects request traces, failures and dependency calls (PostgreSQL, Blob).
- Edge agents log a `stats` line every 60 s with frames, detections, queued items, items skipped
  for no GPS fix, and outbox size. Ship those logs with journald or a fleet tool (Azure IoT Edge,
  Balena, Mender) to alert when a unit goes silent. `GET /api/v1/devices` shows `lastSeenAt`.

Suggested alerts:

| Signal | Likely cause |
|---|---|
| A device's `lastSeenAt` is more than 24 h old during service hours | Unit unpowered, no LTE, or revoked key |
| `no_fix` is high relative to `detections` | GNSS antenna placement or a cable fault |
| `outbox` keeps growing | No connectivity, or the API is rejecting the key (look for "Device key rejected" in the logs) |
| HTTP 5xx rate above 1% | Check App Insights failures and database CPU |

## Common tasks

- **Rotate a device key:** `POST /api/v1/devices/{id}/rotate-key`, then update the unit's env file.
  The old key stops working immediately, but the unit keeps its queue and uploads once updated.
- **False positives:** set the pothole to `Dismissed`. Later detections still merge into it, so it
  won't re-open. If one location keeps producing them, add those frames to the training set as
  negatives.
- **Schema change:** `dotnet ef migrations add <Name> -p src/Pothole.Api -o Data/Migrations` (from
  `backend/`). Migrations are applied at startup when `Database:MigrateOnStartup=true`.
- **Duplicate potholes on the map:** run `POST /api/v1/maintenance/consolidate` with the admin key,
  or wait for the hourly job. Merged records are hidden from lists unless you ask for `status=Merged`.
- **Tuning:** the `Ingest:*` settings control merge radius, confirmation threshold and GPS accuracy
  limit. The `Consolidation:*` settings control the job's interval, radius and per-run cap. Changing them takes only an environment variable change in Container Apps.
