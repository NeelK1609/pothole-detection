"""
Entry point. Configuration comes from environment variables (12-factor, works with systemd
and Docker) and can be overridden by CLI flags. Run ``pothole-edge --help`` for details.
"""
from __future__ import annotations

import argparse
import json
import logging
import os
import signal
import sys
from datetime import datetime, timezone

from .analysis import CameraCalibration
from .dedup import LocalDeduplicator
from .outbox import Outbox
from .pipeline import Pipeline, PipelineSettings
from .uploader import Uploader


class JsonFormatter(logging.Formatter):
    def format(self, record: logging.LogRecord) -> str:
        payload = {
            "ts": datetime.fromtimestamp(record.created, timezone.utc).isoformat(),
            "level": record.levelname,
            "logger": record.name,
            "msg": record.getMessage(),
        }
        if record.exc_info:
            payload["exc"] = self.formatException(record.exc_info)
        return json.dumps(payload)


def env(name: str, default=None):
    return os.environ.get("POTHOLE_" + name, default)


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="pothole-edge", description="In-vehicle pothole detection agent")
    p.add_argument("--api-url", default=env("API_URL", "http://localhost:8080"))
    p.add_argument("--device-key", default=env("DEVICE_KEY"), help="Device API key (POTHOLE_DEVICE_KEY)")
    p.add_argument("--camera", default=env("CAMERA", "0"),
                   help="Device index, video file, RTSP URL, 'csi' (Jetson), GStreamer pipeline, or 'synthetic'")
    p.add_argument("--detector", choices=["yolo", "mock"], default=env("DETECTOR", "yolo"))
    p.add_argument("--model", default=env("MODEL", "models/pothole.pt"), help=".pt, .onnx or TensorRT .engine")
    p.add_argument("--conf", type=float, default=float(env("CONF", "0.5")))
    p.add_argument("--gps", choices=["gpsd", "serial", "sim"], default=env("GPS", "gpsd"))
    p.add_argument("--gps-port", default=env("GPS_PORT", "/dev/ttyACM0"))
    p.add_argument("--gps-baud", type=int, default=int(env("GPS_BAUD", "9600")))
    p.add_argument("--sim-speed", type=float, default=float(env("SIM_SPEED_KMH", "40")))
    p.add_argument("--sim-potholes", type=int, default=int(env("SIM_POTHOLES", "25")))
    p.add_argument("--data-dir", default=env("DATA_DIR", "/var/lib/pothole-edge"))
    p.add_argument("--every-n", type=int, default=int(env("EVERY_N_FRAMES", "2")))
    p.add_argument("--no-images", action="store_true", default=env("NO_IMAGES", "") == "1")
    p.add_argument("--offline", action="store_true", help="Queue only, do not upload")
    p.add_argument("--log-json", action="store_true", default=env("LOG_JSON", "") == "1")
    p.add_argument("--log-level", default=env("LOG_LEVEL", "INFO"))
    return p


def main(argv=None) -> int:
    args = build_parser().parse_args(argv)

    handler = logging.StreamHandler(sys.stdout)
    handler.setFormatter(JsonFormatter() if args.log_json else
                         logging.Formatter("%(asctime)s %(levelname)s %(name)s: %(message)s"))
    logging.basicConfig(level=args.log_level.upper(), handlers=[handler])
    log = logging.getLogger("pothole_edge")

    if not args.offline and not args.device_key:
        log.error("POTHOLE_DEVICE_KEY is required (or use --offline)")
        return 2

    # GPS
    if args.gps == "sim":
        from .gps import SimulatedGps
        gps = SimulatedGps(speed_kmh=args.sim_speed)
    elif args.gps == "serial":
        from .gps import NmeaSerialGps
        gps = NmeaSerialGps(args.gps_port, args.gps_baud)
    else:
        from .gps import GpsdGps
        gps = GpsdGps()
    gps.start()

    # Detector
    if args.detector == "mock":
        from .detector import MockDetector
        route = getattr(gps, "route", None)
        if route is None:
            log.error("--detector mock requires --gps sim")
            return 2
        detector = MockDetector(gps, MockDetector.scatter_along_route(route, args.sim_potholes, seed=42), seed=7)
    else:
        from .detector import YoloDetector
        detector = YoloDetector(args.model, conf_threshold=args.conf)

    # Camera
    if args.camera == "synthetic":
        from .camera import SyntheticSource
        source = SyntheticSource()
    else:
        from .camera import OpenCvSource
        source = OpenCvSource(args.camera)

    outbox = Outbox(args.data_dir)
    uploader = None if args.offline else Uploader(outbox, args.api_url, args.device_key)
    pipeline = Pipeline(source, detector, gps, outbox, LocalDeduplicator(), CameraCalibration(),
                        PipelineSettings(process_every_n_frames=max(1, args.every_n), min_confidence=args.conf,
                                         send_images=not args.no_images))

    def shutdown(signum, _frame):
        log.info("Signal %s received, shutting down", signum)
        pipeline.stop()

    signal.signal(signal.SIGTERM, shutdown)
    signal.signal(signal.SIGINT, shutdown)

    if uploader:
        uploader.start()
    log.info("Pothole edge agent started (camera=%s detector=%s gps=%s api=%s)",
             args.camera, args.detector, args.gps, args.api_url)
    try:
        pipeline.run()
    finally:
        if uploader:
            uploader.stop()
        gps.stop()
        source.close()
        pending = outbox.size()
        outbox.close()
        log.info("Stopped. %d detections still queued; they upload on next start.", pending)
    return 0


if __name__ == "__main__":
    sys.exit(main())
