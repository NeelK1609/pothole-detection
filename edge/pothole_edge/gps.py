"""GPS providers: NMEA over serial, gpsd, and a route simulator for testing without hardware."""
from __future__ import annotations

import json
import logging
import random
import socket
import threading
import time
from datetime import datetime, timezone
from typing import List, Optional, Sequence, Tuple

from .geo import bearing_deg, haversine_m, offset
from .models import GpsFix

log = logging.getLogger(__name__)

KNOTS_TO_KMH = 1.852
# Rough conversion from HDOP to horizontal accuracy (metres) for consumer GNSS receivers.
HDOP_TO_METERS = 3.0


class GpsProvider:
    """Thread-safe source of the latest GPS fix."""

    def start(self) -> None:  # pragma: no cover - trivial
        pass

    def stop(self) -> None:  # pragma: no cover - trivial
        pass

    def latest(self) -> Optional[GpsFix]:
        raise NotImplementedError


# --------------------------------------------------------------------------- NMEA


def _checksum_ok(sentence: str) -> bool:
    if "*" not in sentence:
        return False
    body, _, given = sentence[1:].partition("*")
    calc = 0
    for ch in body:
        calc ^= ord(ch)
    try:
        return calc == int(given[:2], 16)
    except ValueError:
        return False


def _coord(value: str, hemi: str) -> Optional[float]:
    if not value or not hemi:
        return None
    dot = value.index(".") if "." in value else len(value)
    degrees = float(value[: dot - 2])
    minutes = float(value[dot - 2 :])
    result = degrees + minutes / 60.0
    return -result if hemi in ("S", "W") else result


class NmeaState:
    """Combines RMC (position/speed/course) and GGA (fix quality/HDOP) sentences into fixes."""

    def __init__(self) -> None:
        self.hdop: Optional[float] = None
        self.fix: Optional[GpsFix] = None

    def feed(self, sentence: str) -> Optional[GpsFix]:
        sentence = sentence.strip()
        if not sentence.startswith("$") or not _checksum_ok(sentence):
            return None
        fields = sentence[1:].split("*")[0].split(",")
        kind = fields[0][2:]  # strip talker id: GP, GN, GL, ...
        try:
            if kind == "GGA" and len(fields) > 8:
                quality = int(fields[6] or 0)
                self.hdop = float(fields[8]) if fields[8] else None
                if quality == 0:
                    self.fix = None
            elif kind == "RMC" and len(fields) > 9:
                if fields[2] != "A":  # V = void / no fix
                    self.fix = None
                    return None
                lat = _coord(fields[3], fields[4])
                lon = _coord(fields[5], fields[6])
                if lat is None or lon is None:
                    return None
                ts = _rmc_time(fields[1], fields[9])
                speed = float(fields[7]) * KNOTS_TO_KMH if fields[7] else None
                heading = float(fields[8]) if fields[8] else None
                acc = self.hdop * HDOP_TO_METERS if self.hdop is not None else None
                self.fix = GpsFix(lat, lon, ts, acc, speed, heading)
                return self.fix
        except (ValueError, IndexError):
            log.debug("Unparseable NMEA sentence: %s", sentence)
        return None


def _rmc_time(hhmmss: str, ddmmyy: str) -> datetime:
    try:
        h, m, s = int(hhmmss[0:2]), int(hhmmss[2:4]), float(hhmmss[4:])
        d, mo, y = int(ddmmyy[0:2]), int(ddmmyy[2:4]), 2000 + int(ddmmyy[4:6])
        sec = int(s)
        return datetime(y, mo, d, h, m, sec, int((s - sec) * 1_000_000), tzinfo=timezone.utc)
    except (ValueError, IndexError):
        return datetime.now(timezone.utc)


class NmeaSerialGps(GpsProvider):
    """Reads NMEA sentences from a USB/UART GNSS receiver (e.g. u-blox on /dev/ttyACM0)."""

    def __init__(self, port: str, baud: int = 9600) -> None:
        self._port, self._baud = port, baud
        self._state = NmeaState()
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._thread: Optional[threading.Thread] = None

    def start(self) -> None:
        self._thread = threading.Thread(target=self._run, name="gps-serial", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()

    def latest(self) -> Optional[GpsFix]:
        with self._lock:
            return self._state.fix

    def _run(self) -> None:
        import serial  # pyserial, optional dependency

        while not self._stop.is_set():
            try:
                with serial.Serial(self._port, self._baud, timeout=1) as ser:
                    log.info("GPS connected on %s", self._port)
                    while not self._stop.is_set():
                        line = ser.readline().decode("ascii", errors="ignore")
                        if line:
                            with self._lock:
                                self._state.feed(line)
            except Exception as e:  # serial errors, unplugged receiver, etc.
                log.warning("GPS serial error (%s); retrying in 3s", e)
                with self._lock:
                    self._state.fix = None
                time.sleep(3)


class GpsdGps(GpsProvider):
    """Reads TPV reports from a local gpsd daemon (the standard on Linux/Jetson)."""

    def __init__(self, host: str = "127.0.0.1", port: int = 2947) -> None:
        self._addr = (host, port)
        self._fix: Optional[GpsFix] = None
        self._lock = threading.Lock()
        self._stop = threading.Event()

    def start(self) -> None:
        threading.Thread(target=self._run, name="gps-gpsd", daemon=True).start()

    def stop(self) -> None:
        self._stop.set()

    def latest(self) -> Optional[GpsFix]:
        with self._lock:
            return self._fix

    @staticmethod
    def parse_tpv(msg: dict) -> Optional[GpsFix]:
        if msg.get("class") != "TPV" or msg.get("mode", 0) < 2:
            return None
        if "lat" not in msg or "lon" not in msg:
            return None
        ts = msg.get("time")
        when = (
            datetime.fromisoformat(ts.replace("Z", "+00:00")) if ts else datetime.now(timezone.utc)
        )
        acc = None
        if "eph" in msg:
            acc = float(msg["eph"])
        elif "epx" in msg and "epy" in msg:
            acc = max(float(msg["epx"]), float(msg["epy"]))
        speed = float(msg["speed"]) * 3.6 if "speed" in msg else None  # m/s -> km/h
        return GpsFix(float(msg["lat"]), float(msg["lon"]), when, acc, speed, msg.get("track"))

    def _run(self) -> None:
        while not self._stop.is_set():
            try:
                with socket.create_connection(self._addr, timeout=5) as s:
                    s.sendall(b'?WATCH={"enable":true,"json":true};\n')
                    buf = b""
                    while not self._stop.is_set():
                        chunk = s.recv(4096)
                        if not chunk:
                            raise ConnectionError("gpsd closed connection")
                        buf += chunk
                        while b"\n" in buf:
                            line, buf = buf.split(b"\n", 1)
                            try:
                                fix = self.parse_tpv(json.loads(line))
                            except (ValueError, TypeError):
                                continue
                            if fix:
                                with self._lock:
                                    self._fix = fix
            except Exception as e:
                log.warning("gpsd error (%s); retrying in 3s", e)
                with self._lock:
                    self._fix = None
                time.sleep(3)


# --------------------------------------------------------------------------- Simulator

# A loop through downtown Winnipeg: Portage Ave -> Main St -> Broadway -> Memorial Blvd.
DEFAULT_ROUTE: List[Tuple[float, float]] = [
    (49.89070, -97.15330),
    (49.89490, -97.14600),
    (49.89560, -97.13850),
    (49.89060, -97.13460),
    (49.88620, -97.13800),
    (49.88550, -97.14700),
    (49.88780, -97.15200),
    (49.89070, -97.15330),
]


class SimulatedGps(GpsProvider):
    """Drives a virtual vehicle along a route at constant speed, adding realistic GPS noise."""

    def __init__(
        self,
        route: Sequence[Tuple[float, float]] = DEFAULT_ROUTE,
        speed_kmh: float = 40.0,
        noise_m: float = 2.0,
        seed: Optional[int] = None,
        clock=time.monotonic,
    ) -> None:
        if len(route) < 2:
            raise ValueError("route needs at least two points")
        self.route = list(route)
        self.speed_kmh = speed_kmh
        self.noise_m = noise_m
        self._rng = random.Random(seed)
        self._clock = clock
        self._t0 = clock()
        self._legs = [haversine_m(*a, *b) for a, b in zip(self.route, self.route[1:])]
        self.route_length_m = sum(self._legs)

    def true_position(self) -> Tuple[float, float, float]:
        """Noise-free (lat, lon, heading) of the vehicle right now."""
        travelled = ((self._clock() - self._t0) * self.speed_kmh / 3.6) % self.route_length_m
        for (a, b), leg in zip(zip(self.route, self.route[1:]), self._legs):
            if travelled <= leg or leg == 0:
                f = travelled / leg if leg else 0.0
                lat = a[0] + (b[0] - a[0]) * f
                lon = a[1] + (b[1] - a[1]) * f
                return lat, lon, bearing_deg(*a, *b)
            travelled -= leg
        last = self.route[-1]
        return last[0], last[1], 0.0

    def latest(self) -> Optional[GpsFix]:
        lat, lon, heading = self.true_position()
        lat, lon = offset(lat, lon, self._rng.gauss(0, self.noise_m), self._rng.gauss(0, self.noise_m))
        return GpsFix(
            lat, lon, datetime.now(timezone.utc),
            accuracy_m=max(self.noise_m * 1.5, 1.0), speed_kmh=self.speed_kmh, heading_deg=heading,
        )
