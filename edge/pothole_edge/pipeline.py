"""The main in-vehicle loop: frame -> detect -> geotag -> dedup -> durable queue."""
from __future__ import annotations

import logging
import time
import uuid
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Optional

from .analysis import CameraCalibration, bbox_area_ratio, estimate_severity
from .camera import FrameSource, annotate, encode_jpeg
from .dedup import LocalDeduplicator
from .detector import Detector
from .geo import project_ahead
from .gps import GpsProvider
from .models import PotholeReport
from .outbox import Outbox

log = logging.getLogger(__name__)


@dataclass
class PipelineSettings:
    process_every_n_frames: int = 2
    max_fix_age_s: float = 3.0
    max_gps_accuracy_m: float = 20.0
    min_speed_kmh: float = 0.0
    min_confidence: float = 0.5
    send_images: bool = True


class Pipeline:
    def __init__(self, source: FrameSource, detector: Detector, gps: GpsProvider, outbox: Outbox,
                 dedup: LocalDeduplicator, calibration: CameraCalibration, settings: PipelineSettings) -> None:
        self.source, self.detector, self.gps, self.outbox = source, detector, gps, outbox
        self.dedup, self.calib, self.s = dedup, calibration, settings
        self.frames = self.detections = self.queued = self.skipped_no_fix = 0
        self._running = True

    def stop(self) -> None:
        self._running = False

    def run(self) -> None:
        last_stats = time.monotonic()
        for frame in self.source.frames():
            if not self._running:
                break
            self.frames += 1
            if self.frames % self.s.process_every_n_frames:
                continue
            self.process(frame)
            if time.monotonic() - last_stats > 60:
                last_stats = time.monotonic()
                log.info("stats frames=%d detections=%d queued=%d no_fix=%d outbox=%d",
                         self.frames, self.detections, self.queued, self.skipped_no_fix, self.outbox.size())

    def process(self, frame) -> Optional[PotholeReport]:
        boxes = [b for b in self.detector.detect(frame) if b.confidence >= self.s.min_confidence]
        if not boxes:
            return None
        self.detections += 1

        fix = self.gps.latest()
        if fix is None or fix.age_seconds() > self.s.max_fix_age_s or \
                (fix.accuracy_m is not None and fix.accuracy_m > self.s.max_gps_accuracy_m):
            self.skipped_no_fix += 1
            log.debug("Detection skipped: no usable GPS fix")
            return None
        if fix.speed_kmh is not None and fix.speed_kmh < self.s.min_speed_kmh:
            return None

        h, w = frame.shape[:2]
        best = max(boxes, key=lambda b: b.confidence)

        # The pothole is ahead of the GPS antenna; correct for that using the camera model.
        lat, lon = fix.latitude, fix.longitude
        if fix.heading_deg is not None and (fix.speed_kmh or 0) > 3:
            distance = self.calib.ground_distance_m(best.y2 / float(h))
            lat, lon = project_ahead(lat, lon, fix.heading_deg, distance)

        if not self.dedup.should_report(lat, lon):
            return None

        located = type(fix)(lat, lon, fix.timestamp, fix.accuracy_m, fix.speed_kmh, fix.heading_deg)
        report = PotholeReport(
            client_detection_id=str(uuid.uuid4()),
            captured_at=datetime.now(timezone.utc),
            fix=located,
            confidence=best.confidence,
            severity=estimate_severity(best, w, h, self.calib),
            bbox_area_ratio=bbox_area_ratio(best, w, h),
            model_version=self.detector.model_version,
            image_jpeg=encode_jpeg(annotate(frame, boxes)) if self.s.send_images else None,
        )
        self.outbox.put(report.client_detection_id, report.to_metadata(), report.image_jpeg)
        self.queued += 1
        log.info("Pothole queued: %.6f,%.6f %s conf=%.2f", lat, lon, report.severity.value, report.confidence)
        return report
