"""Durable store-and-forward queue so detections survive network dead zones and reboots."""
from __future__ import annotations

import json
import logging
import os
import sqlite3
import threading
import time
from dataclasses import dataclass
from typing import List, Optional

log = logging.getLogger(__name__)

SCHEMA = """
CREATE TABLE IF NOT EXISTS outbox (
    id              TEXT PRIMARY KEY,
    metadata        TEXT NOT NULL,
    image_path      TEXT,
    attempts        INTEGER NOT NULL DEFAULT 0,
    next_attempt_at REAL NOT NULL,
    created_at      REAL NOT NULL,
    last_error      TEXT
);
CREATE INDEX IF NOT EXISTS ix_outbox_next ON outbox(next_attempt_at);
CREATE TABLE IF NOT EXISTS dead_letter (
    id TEXT PRIMARY KEY, metadata TEXT NOT NULL, image_path TEXT,
    attempts INTEGER NOT NULL, failed_at REAL NOT NULL, error TEXT
);
"""


@dataclass
class OutboxItem:
    id: str
    metadata: dict
    image_path: Optional[str]
    attempts: int


class Outbox:
    def __init__(self, directory: str, max_items: int = 50_000, clock=time.time) -> None:
        os.makedirs(os.path.join(directory, "images"), exist_ok=True)
        self._dir = directory
        self._max = max_items
        self._clock = clock
        self._lock = threading.Lock()
        self._db = sqlite3.connect(os.path.join(directory, "outbox.db"), check_same_thread=False,
                                   isolation_level=None)
        self._db.execute("PRAGMA journal_mode=WAL")
        self._db.execute("PRAGMA synchronous=NORMAL")  # survives app crashes; fine for power loss with WAL
        self._db.executescript(SCHEMA)

    def put(self, item_id: str, metadata: dict, image_jpeg: Optional[bytes]) -> None:
        image_path = None
        if image_jpeg:
            image_path = os.path.join(self._dir, "images", item_id + ".jpg")
            tmp = image_path + ".tmp"
            with open(tmp, "wb") as f:
                f.write(image_jpeg)
                f.flush()
                os.fsync(f.fileno())
            os.replace(tmp, image_path)  # atomic
        now = self._clock()
        with self._lock:
            self._db.execute(
                "INSERT OR IGNORE INTO outbox(id, metadata, image_path, next_attempt_at, created_at) VALUES (?,?,?,?,?)",
                (item_id, json.dumps(metadata), image_path, now, now),
            )
            self._enforce_capacity()

    def due(self, limit: int = 20) -> List[OutboxItem]:
        with self._lock:
            rows = self._db.execute(
                "SELECT id, metadata, image_path, attempts FROM outbox WHERE next_attempt_at <= ? "
                "ORDER BY created_at LIMIT ?", (self._clock(), limit),
            ).fetchall()
        return [OutboxItem(r[0], json.loads(r[1]), r[2], r[3]) for r in rows]

    def ack(self, item_id: str) -> None:
        with self._lock:
            row = self._db.execute("SELECT image_path FROM outbox WHERE id=?", (item_id,)).fetchone()
            self._db.execute("DELETE FROM outbox WHERE id=?", (item_id,))
        if row:
            self._remove_file(row[0])

    def retry_later(self, item_id: str, delay_s: float, error: str) -> None:
        with self._lock:
            self._db.execute(
                "UPDATE outbox SET attempts = attempts + 1, next_attempt_at = ?, last_error = ? WHERE id = ?",
                (self._clock() + delay_s, error[:500], item_id),
            )

    def dead_letter(self, item_id: str, error: str) -> None:
        """Permanently rejected by the server (e.g. validation error). Kept for diagnostics."""
        with self._lock:
            self._db.execute(
                "INSERT OR REPLACE INTO dead_letter SELECT id, metadata, image_path, attempts + 1, ?, ? "
                "FROM outbox WHERE id = ?", (self._clock(), error[:500], item_id),
            )
            self._db.execute("DELETE FROM outbox WHERE id=?", (item_id,))

    def size(self) -> int:
        with self._lock:
            return self._db.execute("SELECT COUNT(*) FROM outbox").fetchone()[0]

    def dead_letter_count(self) -> int:
        with self._lock:
            return self._db.execute("SELECT COUNT(*) FROM dead_letter").fetchone()[0]

    def close(self) -> None:
        with self._lock:
            self._db.close()

    def _enforce_capacity(self) -> None:
        excess = self._db.execute("SELECT COUNT(*) FROM outbox").fetchone()[0] - self._max
        if excess <= 0:
            return
        rows = self._db.execute("SELECT id, image_path FROM outbox ORDER BY created_at LIMIT ?", (excess,)).fetchall()
        for item_id, path in rows:
            self._db.execute("DELETE FROM outbox WHERE id=?", (item_id,))
            self._remove_file(path)
        log.warning("Outbox full; dropped %d oldest detections", len(rows))

    @staticmethod
    def _remove_file(path: Optional[str]) -> None:
        if path:
            try:
                os.remove(path)
            except FileNotFoundError:
                pass
