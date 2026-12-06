from datetime import datetime, timezone

import numpy as np
import pytest

from pothole_edge.analysis import CameraCalibration, estimate_severity
from pothole_edge.dedup import LocalDeduplicator
from pothole_edge.detector import Detector
from pothole_edge.geo import haversine_m, offset, project_ahead
from pothole_edge.gps import GpsProvider
from pothole_edge.models import BoundingBox, GpsFix, Severity
from pothole_edge.outbox import Outbox
from pothole_edge.pipeline import Pipeline, PipelineSettings

W, H = 1280, 720


def test_calibration_hits_reference_points():
    c = CameraCalibration()
    assert c.ground_distance_m(1.0) == pytest.approx(c.near_m)
    assert c.ground_distance_m(c.far_ratio) == pytest.approx(c.far_m)
    assert c.ground_distance_m(0.7) > c.ground_distance_m(0.9)


def test_same_box_further_away_is_more_severe():
    c = CameraCalibration()
    near = BoundingBox(500, 600, 700, 700, 0.7)  # bottom of frame
    far = BoundingBox(500, 380, 700, 480, 0.7)   # higher up = further away
    order = [Severity.LOW, Severity.MEDIUM, Severity.HIGH]
    assert order.index(estimate_severity(far, W, H, c)) >= order.index(estimate_severity(near, W, H, c))


def test_project_ahead_moves_expected_distance():
    lat, lon = project_ahead(49.9, -97.1, 90.0, 10.0)
    assert haversine_m(49.9, -97.1, lat, lon) == pytest.approx(10.0, rel=0.01)
    assert lat == pytest.approx(49.9, abs=1e-6) and lon > -97.1


def test_dedup_suppresses_same_spot_within_window():
    t = [0.0]
    d = LocalDeduplicator(radius_m=10, window_s=60, clock=lambda: t[0])
    assert d.should_report(49.9, -97.1)
    near = offset(49.9, -97.1, 5, 0)
    assert not d.should_report(*near)
    far = offset(49.9, -97.1, 50, 0)
    assert d.should_report(*far)
    t[0] = 61
    assert d.should_report(*near)


def test_outbox_survives_reopen_and_respects_backoff(tmp_path):
    t = [1000.0]
    ob = Outbox(str(tmp_path), clock=lambda: t[0])
    ob.put("a", {"x": 1}, b"\xff\xd8\xffjpeg")
    ob.put("b", {"x": 2}, None)
    ob.retry_later("a", 30, "net down")
    assert [i.id for i in ob.due()] == ["b"]
    ob.close()

    ob = Outbox(str(tmp_path), clock=lambda: t[0])
    t[0] += 31
    items = {i.id: i for i in ob.due()}
    assert set(items) == {"a", "b"} and items["a"].attempts == 1
    ob.ack("a")
    ob.dead_letter("b", "HTTP 400")
    assert ob.size() == 0 and ob.dead_letter_count() == 1
    assert not (tmp_path / "images" / "a.jpg").exists()


def test_outbox_drops_oldest_when_full(tmp_path):
    t = [0.0]
    ob = Outbox(str(tmp_path), max_items=3, clock=lambda: t[0])
    for i in range(5):
        t[0] += 1
        ob.put(str(i), {}, None)
    assert [i.id for i in ob.due()] == ["2", "3", "4"]


class FixedGps(GpsProvider):
    def __init__(self, fix):
        self.fix = fix

    def latest(self):
        return self.fix


class AlwaysDetects(Detector):
    model_version = "test"

    def detect(self, frame):
        return [BoundingBox(500, 550, 780, 680, 0.9)]


def _pipeline(tmp_path, fix):
    return Pipeline(source=None, detector=AlwaysDetects(), gps=FixedGps(fix), outbox=Outbox(str(tmp_path)),
                    dedup=LocalDeduplicator(), calibration=CameraCalibration(),
                    settings=PipelineSettings(send_images=False))


def test_pipeline_queues_one_report_per_pothole(tmp_path):
    fix = GpsFix(49.9, -97.1, datetime.now(timezone.utc), 3.0, 40.0, 0.0)
    p = _pipeline(tmp_path, fix)
    frame = np.zeros((H, W, 3), np.uint8)

    report = p.process(frame)
    assert report is not None
    assert p.process(frame) is None  # same pothole on the next frame is suppressed
    assert p.outbox.size() == 1
    # Heading north at speed -> reported position is a few metres ahead of the antenna.
    assert report.fix.latitude > 49.9
    meta = report.to_metadata()
    assert meta["severity"] in ("Low", "Medium", "High") and meta["modelVersion"] == "test"


def test_pipeline_skips_without_good_gps(tmp_path):
    frame = np.zeros((H, W, 3), np.uint8)
    assert _pipeline(tmp_path, None).process(frame) is None
    stale = GpsFix(49.9, -97.1, datetime(2020, 1, 1, tzinfo=timezone.utc), 3.0)
    assert _pipeline(tmp_path / "s", stale).process(frame) is None
    inaccurate = GpsFix(49.9, -97.1, datetime.now(timezone.utc), 60.0)
    assert _pipeline(tmp_path / "i", inaccurate).process(frame) is None


def test_calibration_inverse_round_trips():
    c = CameraCalibration()
    for d in (5.0, 8.0, 12.0, 20.0):
        assert c.ground_distance_m(c.y_ratio_for_distance(d)) == pytest.approx(d)


def test_mock_detector_only_sees_potholes_ahead():
    from pothole_edge.detector import MockDetector
    from pothole_edge.gps import SimulatedGps

    route = [(49.90, -97.10), (49.91, -97.10)]  # due north
    t = [0.0]
    gps = SimulatedGps(route=route, speed_kmh=36, noise_m=0, clock=lambda: t[0])
    ahead = offset(49.90, -97.10, 110, 0)  # vehicle reaches 100 m at t=10 s -> pothole 10 m ahead
    det = MockDetector(gps, [ahead], miss_rate=0.0, seed=1)
    frame = np.zeros((H, W, 3), np.uint8)
    t[0] = 10
    boxes = det.detect(frame)
    assert len(boxes) == 1
    # The pipeline's distance estimate from the box matches the true 10 m.
    assert CameraCalibration().ground_distance_m(boxes[0].y2 / H) == pytest.approx(10, abs=0.3)
    t[0] = 12  # vehicle is now 10 m PAST the pothole -> not visible
    assert det.detect(frame) == []
