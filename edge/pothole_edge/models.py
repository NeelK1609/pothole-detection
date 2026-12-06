from __future__ import annotations

import enum
from dataclasses import dataclass, field
from datetime import datetime, timezone
from typing import Optional


class Severity(str, enum.Enum):
    LOW = "Low"
    MEDIUM = "Medium"
    HIGH = "High"


@dataclass(frozen=True)
class GpsFix:
    latitude: float
    longitude: float
    timestamp: datetime
    accuracy_m: Optional[float] = None
    speed_kmh: Optional[float] = None
    heading_deg: Optional[float] = None

    def age_seconds(self, now: Optional[datetime] = None) -> float:
        now = now or datetime.now(timezone.utc)
        return (now - self.timestamp).total_seconds()


@dataclass(frozen=True)
class BoundingBox:
    """Pixel coordinates in the source frame."""

    x1: float
    y1: float
    x2: float
    y2: float
    confidence: float
    label: str = "pothole"

    @property
    def area(self) -> float:
        return max(0.0, self.x2 - self.x1) * max(0.0, self.y2 - self.y1)


@dataclass
class PotholeReport:
    """A detection ready to be queued and sent to the backend."""

    client_detection_id: str
    captured_at: datetime
    fix: GpsFix
    confidence: float
    severity: Severity
    bbox_area_ratio: float
    model_version: str
    image_jpeg: Optional[bytes] = field(default=None, repr=False)

    def to_metadata(self) -> dict:
        return {
            "clientDetectionId": self.client_detection_id,
            "capturedAt": self.captured_at.astimezone(timezone.utc).isoformat(),
            "latitude": round(self.fix.latitude, 7),
            "longitude": round(self.fix.longitude, 7),
            "gpsAccuracyMeters": _round(self.fix.accuracy_m, 1),
            "headingDegrees": _round(self.fix.heading_deg, 1),
            "speedKmh": _round(self.fix.speed_kmh, 1),
            "confidence": round(self.confidence, 4),
            "severity": self.severity.value,
            "bboxAreaRatio": round(self.bbox_area_ratio, 5),
            "modelVersion": self.model_version,
        }


def _round(v: Optional[float], digits: int) -> Optional[float]:
    return None if v is None else round(v, digits)
