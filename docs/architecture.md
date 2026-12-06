# Architecture and design decisions

## Data flow

1. **Capture.** The edge agent reads frames from the camera and runs YOLO on every Nth frame.
2. **Filter.** It drops boxes below the confidence threshold. It also drops detections without a
   fresh GPS fix (under 3 s old and accurate to 20 m or better), because a pothole without a
   trustworthy location is useless to a road crew.
3. **Locate.** The camera sees the pothole about 4–30 m ahead of the GPS antenna. A flat-road
   camera model (`CameraCalibration`) estimates that distance from the box's position in the frame,
   and the agent shifts the coordinates along the vehicle heading. Without this correction, every
   pothole would be logged several metres short, and reports from opposite travel directions would
   not merge.
4. **Severity.** The apparent box area is normalised by distance squared, then bucketed into
   Low / Medium / High.
5. **Local dedup.** At 15–30 fps the same pothole appears in dozens of frames. The agent reports
   each location only once per 60 s.
6. **Durable outbox.** Reports go to SQLite (WAL mode) and a JPEG file before any network call.
   Cellular dead zones, reboots and API outages therefore lose nothing. When the outbox is full,
   the oldest items are dropped.
7. **Upload.** A background worker posts multipart requests (`metadata` JSON plus `image`):
   - On network errors or 5xx/429 responses it retries with exponential backoff and jitter, and
     honours `Retry-After`.
   - On 401/403 it keeps the data and retries slowly.
   - Other 4xx responses go to a dead-letter table for diagnosis.
8. **Ingest (API).**
   - The request is validated and the image's magic bytes are checked.
   - The image is stored, then a transaction runs:
     1. Idempotency check on `(deviceId, clientDetectionId)`.
     2. Area advisory lock.
     3. Nearest non-repaired pothole within 8 m (`ST_DWithin` on `geography`, GiST index).
     4. Merge into it, or create a new pothole.
9. **Workflow.** Reported → (auto after 3 detections) Confirmed → RepairScheduled → Repaired.
   Dismissed marks false positives. Every change is written to `status_changes`.

10. **Consolidation job.** A background service (hourly by default, or on demand with
    `POST /api/v1/maintenance/consolidate`) finds open potholes within 12 m of each other. These are
    records that GPS noise split at ingest. It merges each pair:
    - **Which record survives:** the one with more detections, then the one furthest along the
      workflow, then the oldest.
    - **The survivor's data:** its position becomes the detection-weighted centroid. It takes the
      highest severity, the full time range, the best image, and the furthest workflow status
      (so a scheduled work order is never lost).
    - **The duplicate:** its detections move to the survivor, and it becomes a `Merged` tombstone
      with `mergedIntoId`, so old links still resolve.
    - **Safety:** a session advisory lock lets only one replica run the job. Each merge takes the
      same area locks as ingest and re-checks both records under the lock.

## Why these choices

| Decision | Reason |
|---|---|
| Inference on the vehicle, not in the cloud | Streaming video over LTE from a fleet is expensive and fragile. Sending only detections uses about 100 KB per pothole. |
| PostGIS `geography` columns | Distances are in metres on the ellipsoid, and radius search uses the GiST index. It also lets GIS teams read the data directly. |
| Merge by radius plus a running-mean position | GPS noise (±3–5 m) averages out as more passes come in. The mean's weight is capped so the position can still be corrected later. |
| Advisory locks per ~1 km grid cell, covering every cell the merge radius touches | Two vehicles reporting the same pothole at the same moment cannot create duplicates. Areas far apart still ingest in parallel. Locks are taken in sorted order, so they cannot deadlock. |
| A repaired pothole is never reused | If a pothole reappears after repair, it becomes a new record, so repair-quality problems stay visible. |
| A dismissed pothole is still a merge target | A known false positive, such as a manhole cover, does not re-open every time a vehicle passes it. |
| Client-generated idempotency keys | Retries after a lost response are safe because the same detection is never counted twice. |
| Per-device API keys (hashed, with a lookup prefix) | Each vehicle can be revoked on its own, and a stolen key affects only one unit. |
| Store-and-forward with a dead-letter table | Network loss never loses data, and a malformed payload never blocks the queue. |

## Scaling notes

- Ingest is stateless, and Container Apps scales it out on concurrent requests.
  PostgreSQL becomes the bottleneck long before the API does.
- For very large fleets (thousands of vehicles), put Azure Event Hubs or Service Bus between the
  API and the merge step. The API then only validates and enqueues, and a worker merges. The
  `IngestService` boundary is already shaped for this.
- Partition `detections` by month once it passes tens of millions of rows. `potholes` stays small.

## Known limitations and next steps

- **The model is the product.** The pipeline is complete, but detection quality depends entirely
  on the trained model. Budget time for collecting and labelling local footage, including winter
  conditions, wet roads and night driving.
- **Consolidation radius trade-off.** Two real potholes closer than `Consolidation:RadiusMeters`
  (12 m) are merged into one record. For a road crew this is usually fine, because they repair
  both on one visit. Lower the radius if your roads need finer separation.
- **Road matching.** Potholes on either side of a divided road can be closer than 8 m. Snapping
  to an OSM road segment and its direction would separate them.
- **Image privacy.** Frames can contain faces and licence plates. Blur them on the device before
  upload (see security.md).
- **Integrations.** The GeoJSON endpoint feeds ArcGIS and QGIS. Work-order integration with your
  maintenance system (Dynamics 365 Field Service, Cityworks) would connect to the `RepairScheduled` status.
