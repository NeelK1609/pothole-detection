"""Background worker that drains the outbox to the backend API with retries."""
from __future__ import annotations

import json
import logging
import random
import threading
from typing import Optional

import requests

from .outbox import Outbox, OutboxItem

log = logging.getLogger(__name__)


class Uploader:
    def __init__(self, outbox: Outbox, api_url: str, device_key: str, session: Optional[requests.Session] = None,
                 timeout_s: float = 15.0, poll_interval_s: float = 2.0, max_backoff_s: float = 600.0) -> None:
        self._outbox = outbox
        self._url = api_url.rstrip("/") + "/api/v1/detections"
        self._session = session or requests.Session()
        self._session.headers["X-Device-Key"] = device_key
        self._timeout = timeout_s
        self._poll = poll_interval_s
        self._max_backoff = max_backoff_s
        self._stop = threading.Event()
        self._thread: Optional[threading.Thread] = None
        self.sent = 0

    def start(self) -> None:
        self._thread = threading.Thread(target=self._run, name="uploader", daemon=True)
        self._thread.start()

    def stop(self, drain_timeout_s: float = 5.0) -> None:
        self._stop.set()
        if self._thread:
            self._thread.join(drain_timeout_s)

    def backoff(self, attempts: int) -> float:
        base = min(self._max_backoff, 2.0 * (2 ** min(attempts, 12)))
        return base * random.uniform(0.5, 1.0)  # jitter so a fleet doesn't retry in lockstep

    def _run(self) -> None:
        while not self._stop.is_set():
            try:
                items = self._outbox.due()
                for item in items:
                    if self._stop.is_set():
                        break
                    if not self.send(item):
                        break  # server/network trouble: stop this batch, wait for backoff
            except Exception:
                log.exception("Uploader loop error")
            self._stop.wait(self._poll)

    def send(self, item: OutboxItem) -> bool:
        """Returns False when the failure is likely to affect subsequent items (network/server)."""
        files = None
        fh = None
        try:
            data = {"metadata": json.dumps(item.metadata)}
            if item.image_path:
                try:
                    fh = open(item.image_path, "rb")
                    files = {"image": ("frame.jpg", fh, "image/jpeg")}
                except FileNotFoundError:
                    log.warning("Image for %s missing; sending metadata only", item.id)
            resp = self._session.post(self._url, data=data, files=files, timeout=self._timeout)
        except requests.RequestException as e:
            self._outbox.retry_later(item.id, self.backoff(item.attempts), str(e))
            log.info("Upload deferred (network): %s", e)
            return False
        finally:
            if fh:
                fh.close()

        if resp.status_code in (200, 201):
            self._outbox.ack(item.id)
            self.sent += 1
            body = _json(resp)
            log.info("Uploaded %s -> pothole %s%s", item.id, body.get("potholeId"),
                     " (new)" if body.get("potholeCreated") else "")
            return True
        if resp.status_code == 401 or resp.status_code == 403:
            # Bad/revoked key: keep data, retry slowly; an operator must fix the config.
            self._outbox.retry_later(item.id, self._max_backoff, f"HTTP {resp.status_code}")
            log.error("Device key rejected (HTTP %s). Check POTHOLE_DEVICE_KEY.", resp.status_code)
            return False
        if resp.status_code == 429 or resp.status_code >= 500:
            delay = _retry_after(resp) or self.backoff(item.attempts)
            self._outbox.retry_later(item.id, delay, f"HTTP {resp.status_code}")
            return False
        # Other 4xx: the payload itself is bad and will never succeed.
        self._outbox.dead_letter(item.id, f"HTTP {resp.status_code}: {resp.text[:300]}")
        log.error("Detection %s rejected permanently: HTTP %s %s", item.id, resp.status_code, resp.text[:300])
        return True


def _json(resp) -> dict:
    try:
        return resp.json()
    except ValueError:
        return {}


def _retry_after(resp) -> Optional[float]:
    try:
        return float(resp.headers.get("Retry-After", ""))
    except ValueError:
        return None
