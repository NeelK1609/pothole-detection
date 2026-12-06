"""Pothole detectors: a YOLO model for real use and a mock for pipeline testing."""
from __future__ import annotations

import logging
import random
from typing import List, Optional, Sequence, Tuple

import numpy as np

from .analysis import CameraCalibration
from .geo import bearing_deg, haversine_m
from .gps import GpsProvider
from .models import BoundingBox

log = logging.getLogger(__name__)


class Detector:
    model_version: str = "unknown"

    def detect(self, frame: np.ndarray) -> List[BoundingBox]:
        raise NotImplementedError


class YoloDetector(Detector):
    """
    Ultralytics YOLO model trained on potholes (see training/). On Jetson, export the model
    to TensorRT (``.engine``) for ~3-5x faster inference; Ultralytics loads it transparently.
    """

    def __init__(self, model_path: str, conf_threshold: float = 0.45, image_size: int = 640,
                 class_names: Sequence[str] = ("pothole",), device: Optional[str] = None) -> None:
        from ultralytics import YOLO  # optional dependency, heavy import

        self._model = YOLO(model_path, task="detect")
        self._conf = conf_threshold
        self._imgsz = image_size
        self._classes = {c.lower() for c in class_names}
        self._device = device
        self.model_version = model_path.rsplit("/", 1)[-1]
        log.info("Loaded YOLO model %s", self.model_version)

    def detect(self, frame: np.ndarray) -> List[BoundingBox]:
        results = self._model.predict(frame, conf=self._conf, imgsz=self._imgsz,
                                      device=self._device, verbose=False)
        boxes: List[BoundingBox] = []
        for r in results:
            names = r.names
            for xyxy, conf, cls in zip(r.boxes.xyxy.tolist(), r.boxes.conf.tolist(), r.boxes.cls.tolist()):
                label = str(names.get(int(cls), cls)).lower()
                if label in self._classes:
                    boxes.append(BoundingBox(*xyxy, confidence=float(conf), label=label))
        return boxes


class MockDetector(Detector):
    """
    Simulation detector: places virtual potholes along the simulated route and "sees" one when
    it is in the camera's field of view (ahead of the vehicle, within ``view_range_m``). The box
    is drawn at the pixel row that corresponds to the real distance, so the rest of the pipeline
    (distance projection, severity, dedup) behaves exactly as with a real camera. Lets you test
    GPS, queueing, upload, server-side merging and the dashboard without a camera or model.
    """

    model_version = "mock-1.0"

    def __init__(self, gps: GpsProvider, potholes: Sequence[Tuple[float, float]],
                 calibration: Optional[CameraCalibration] = None, view_range_m: Tuple[float, float] = (5.0, 15.0),
                 half_fov_deg: float = 25.0, miss_rate: float = 0.2, seed: Optional[int] = None) -> None:
        self._gps = gps
        self.potholes = list(potholes)
        self._calib = calibration or CameraCalibration()
        self._range = view_range_m
        self._half_fov = half_fov_deg
        self._miss = miss_rate
        self._rng = random.Random(seed)

    @staticmethod
    def scatter_along_route(route: Sequence[Tuple[float, float]], count: int, seed: Optional[int] = None):
        rng = random.Random(seed)
        points = []
        for _ in range(count):
            i = rng.randrange(len(route) - 1)
            f = rng.random()
            a, b = route[i], route[i + 1]
            points.append((a[0] + (b[0] - a[0]) * f, a[1] + (b[1] - a[1]) * f))
        return points

    def detect(self, frame: np.ndarray) -> List[BoundingBox]:
        true_pos = getattr(self._gps, "true_position", None)
        if true_pos is None:
            return []
        lat, lon, heading = true_pos()
        h, w = frame.shape[:2]
        for i, (plat, plon) in enumerate(self.potholes):
            d = haversine_m(lat, lon, plat, plon)
            if not (self._range[0] <= d <= self._range[1]):
                continue
            off_axis = (bearing_deg(lat, lon, plat, plon) - heading + 540) % 360 - 180
            if abs(off_axis) > self._half_fov or self._rng.random() < self._miss:
                continue
            # Real size varies per pothole; apparent size shrinks with distance squared.
            real = 0.6 + 0.4 * (i % 4)                      # metres across
            half_w = w * min(0.4, 0.5 * real / d)
            half_h = half_w * 0.35
            bottom = h * self._calib.y_ratio_for_distance(d)
            cx = w / 2 + (off_axis / self._half_fov) * w * 0.3
            return [BoundingBox(cx - half_w, bottom - 2 * half_h, cx + half_w, bottom,
                                confidence=self._rng.uniform(0.55, 0.97))]
        return []
