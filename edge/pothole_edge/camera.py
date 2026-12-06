"""Frame sources: USB/CSI cameras, RTSP dashcams, video files, or synthetic frames."""
from __future__ import annotations

import logging
import time
from typing import Iterator, Optional, Tuple

import numpy as np

log = logging.getLogger(__name__)


def jetson_csi_pipeline(width: int = 1280, height: int = 720, fps: int = 30, flip: int = 0) -> str:
    """GStreamer pipeline for a CSI camera (e.g. IMX219) on Jetson, hardware-accelerated."""
    return (
        f"nvarguscamerasrc ! video/x-raw(memory:NVMM), width={width}, height={height}, "
        f"framerate={fps}/1, format=NV12 ! nvvidconv flip-method={flip} ! "
        f"video/x-raw, format=BGRx ! videoconvert ! video/x-raw, format=BGR ! appsink drop=1 max-buffers=1"
    )


class FrameSource:
    def frames(self) -> Iterator[np.ndarray]:
        raise NotImplementedError

    def close(self) -> None:
        pass


class OpenCvSource(FrameSource):
    """
    ``source`` may be a device index ("0"), a file path, an RTSP/HTTP URL, "csi" for a Jetson
    CSI camera, or a raw GStreamer pipeline. Live sources reconnect automatically.
    """

    def __init__(self, source: str, size: Optional[Tuple[int, int]] = None, loop_files: bool = False) -> None:
        import cv2

        self._cv2 = cv2
        self._source = source
        self._size = size
        self._loop = loop_files
        self._is_file = not (source.isdigit() or source == "csi" or "://" in source or "!" in source)
        self._cap = None

    def _open(self):
        cv2 = self._cv2
        if self._source == "csi":
            w, h = self._size or (1280, 720)
            cap = cv2.VideoCapture(jetson_csi_pipeline(w, h), cv2.CAP_GSTREAMER)
        elif "!" in self._source:
            cap = cv2.VideoCapture(self._source, cv2.CAP_GSTREAMER)
        elif self._source.isdigit():
            cap = cv2.VideoCapture(int(self._source))
            if self._size:
                cap.set(cv2.CAP_PROP_FRAME_WIDTH, self._size[0])
                cap.set(cv2.CAP_PROP_FRAME_HEIGHT, self._size[1])
        else:
            cap = cv2.VideoCapture(self._source)
        if not cap.isOpened():
            raise RuntimeError(f"Cannot open camera source {self._source!r}")
        return cap

    def frames(self) -> Iterator[np.ndarray]:
        while True:
            try:
                self._cap = self._open()
            except RuntimeError as e:
                if self._is_file:
                    raise
                log.warning("%s; retrying in 3s", e)
                time.sleep(3)
                continue
            while True:
                ok, frame = self._cap.read()
                if not ok:
                    break
                yield frame
            self._cap.release()
            if self._is_file and not self._loop:
                return
            if not self._is_file:
                log.warning("Camera stream ended; reconnecting")
                time.sleep(1)

    def close(self) -> None:
        if self._cap is not None:
            self._cap.release()


class SyntheticSource(FrameSource):
    """Grey 'road' frames at a fixed rate, for the simulator. Needs no camera or OpenCV."""

    def __init__(self, width: int = 1280, height: int = 720, fps: float = 10.0) -> None:
        self._shape = (height, width, 3)
        self._interval = 1.0 / fps

    def frames(self) -> Iterator[np.ndarray]:
        base = np.full(self._shape, 90, dtype=np.uint8)
        base[: int(self._shape[0] * 0.45)] = (200, 170, 120)  # sky (BGR)
        while True:
            time.sleep(self._interval)
            yield base.copy()


def encode_jpeg(frame: np.ndarray, quality: int = 80, max_width: int = 1280) -> Optional[bytes]:
    try:
        import cv2
    except ImportError:
        return None
    h, w = frame.shape[:2]
    if w > max_width:
        frame = cv2.resize(frame, (max_width, int(h * max_width / w)))
    ok, buf = cv2.imencode(".jpg", frame, [cv2.IMWRITE_JPEG_QUALITY, quality])
    return buf.tobytes() if ok else None


def annotate(frame: np.ndarray, boxes) -> np.ndarray:
    """Draw detections on a copy of the frame (evidence image for road crews)."""
    try:
        import cv2
    except ImportError:
        return frame
    out = frame.copy()
    for b in boxes:
        p1, p2 = (int(b.x1), int(b.y1)), (int(b.x2), int(b.y2))
        cv2.rectangle(out, p1, p2, (0, 0, 255), 3)
        cv2.putText(out, f"pothole {b.confidence:.0%}", (p1[0], max(p1[1] - 8, 20)),
                    cv2.FONT_HERSHEY_SIMPLEX, 0.8, (0, 0, 255), 2)
    return out
