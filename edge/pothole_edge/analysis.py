"""Turns raw bounding boxes into severity and ground-distance estimates."""
from __future__ import annotations

from dataclasses import dataclass

from .models import BoundingBox, Severity


@dataclass(frozen=True)
class CameraCalibration:
    """
    Simple flat-road model for a forward-facing dash camera.

    ``horizon_ratio`` is where the horizon sits as a fraction of frame height (0 = top).
    ``near_m`` is the road distance visible at the bottom edge of the frame and
    ``far_m`` the distance at ``far_ratio`` (a row just below the horizon).
    Measure these once per vehicle mount; defaults suit a windscreen camera at ~1.3 m.
    """

    horizon_ratio: float = 0.45
    near_m: float = 4.0
    far_ratio: float = 0.5
    far_m: float = 30.0

    def ground_distance_m(self, y_ratio: float) -> float:
        """Distance ahead of the camera of a road point at vertical position ``y_ratio``."""
        y = min(max(y_ratio, self.far_ratio), 1.0)
        # Perspective: distance is inversely proportional to the pixel offset below the horizon.
        k_near = 1.0 - self.horizon_ratio
        k_far = self.far_ratio - self.horizon_ratio
        # Fit d = a / (y - horizon) + b through the two calibration points.
        a = (self.far_m - self.near_m) / (1.0 / k_far - 1.0 / k_near)
        b = self.near_m - a / k_near
        return a / (y - self.horizon_ratio) + b

    def y_ratio_for_distance(self, distance_m: float) -> float:
        """Inverse of :meth:`ground_distance_m` (used by the simulator)."""
        k_near = 1.0 - self.horizon_ratio
        k_far = self.far_ratio - self.horizon_ratio
        a = (self.far_m - self.near_m) / (1.0 / k_far - 1.0 / k_near)
        b = self.near_m - a / k_near
        d = min(max(distance_m, self.near_m), self.far_m)
        return self.horizon_ratio + a / (d - b)


def bbox_area_ratio(box: BoundingBox, frame_w: int, frame_h: int) -> float:
    return min(1.0, box.area / float(max(frame_w * frame_h, 1)))


def estimate_severity(box: BoundingBox, frame_w: int, frame_h: int, calib: CameraCalibration) -> Severity:
    """
    Severity from the pothole's apparent size, corrected for distance: a box far up the
    frame represents a much larger real pothole than the same-sized box near the bottom.
    """
    ratio = bbox_area_ratio(box, frame_w, frame_h)
    distance = calib.ground_distance_m(box.y2 / float(frame_h))
    # Apparent area falls with the square of distance; normalise to a 10 m reference.
    normalised = ratio * (distance / 10.0) ** 2
    if normalised >= 0.02 or (normalised >= 0.012 and box.confidence >= 0.8):
        return Severity.HIGH
    if normalised >= 0.005:
        return Severity.MEDIUM
    return Severity.LOW
