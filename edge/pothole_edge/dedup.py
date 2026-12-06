from __future__ import annotations

import time
from collections import deque
from typing import Deque, Tuple

from .geo import haversine_m


class LocalDeduplicator:
    """
    A camera at 15-30 fps sees the same pothole in many consecutive frames. This suppresses
    repeats on the device so we send one report per pass, saving bandwidth. Cross-vehicle
    and cross-day merging happens on the server.
    """

    def __init__(self, radius_m: float = 10.0, window_s: float = 60.0, clock=time.monotonic) -> None:
        self.radius_m = radius_m
        self.window_s = window_s
        self._clock = clock
        self._recent: Deque[Tuple[float, float, float]] = deque()

    def should_report(self, lat: float, lon: float) -> bool:
        now = self._clock()
        while self._recent and now - self._recent[0][0] > self.window_s:
            self._recent.popleft()
        for _, rlat, rlon in self._recent:
            if haversine_m(lat, lon, rlat, rlon) <= self.radius_m:
                return False
        self._recent.append((now, lat, lon))
        return True
