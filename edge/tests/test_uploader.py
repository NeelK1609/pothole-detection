import json

import requests

from pothole_edge.outbox import Outbox
from pothole_edge.uploader import Uploader


class FakeResponse:
    def __init__(self, status, body=None, headers=None):
        self.status_code = status
        self._body = body or {}
        self.headers = headers or {}
        self.text = json.dumps(self._body)

    def json(self):
        return self._body


class FakeSession:
    def __init__(self, responses):
        self.headers = {}
        self.responses = list(responses)
        self.calls = []

    def post(self, url, data=None, files=None, timeout=None):
        self.calls.append({"url": url, "data": data, "has_image": bool(files)})
        r = self.responses.pop(0)
        if isinstance(r, Exception):
            raise r
        return r


def make(tmp_path, responses):
    t = [0.0]
    ob = Outbox(str(tmp_path), clock=lambda: t[0])
    s = FakeSession(responses)
    return ob, s, Uploader(ob, "http://api/", "pk_test1234.secret", session=s), t


def test_success_acks_and_sends_key_and_image(tmp_path):
    ob, s, up, _ = make(tmp_path, [FakeResponse(201, {"potholeId": "p1", "potholeCreated": True})])
    ob.put("a", {"clientDetectionId": "a"}, b"\xff\xd8\xff")
    assert up.send(ob.due()[0])
    assert ob.size() == 0
    assert s.headers["X-Device-Key"] == "pk_test1234.secret"
    assert s.calls[0]["url"] == "http://api/api/v1/detections" and s.calls[0]["has_image"]


def test_network_error_retries_later(tmp_path):
    ob, _, up, t = make(tmp_path, [requests.ConnectionError("no signal")])
    ob.put("a", {}, None)
    assert not up.send(ob.due()[0])
    assert ob.size() == 1 and ob.due() == []
    t[0] += 10_000
    assert ob.due()[0].attempts == 1


def test_server_error_honours_retry_after(tmp_path):
    ob, _, up, t = make(tmp_path, [FakeResponse(429, headers={"Retry-After": "120"})])
    ob.put("a", {}, None)
    up.send(ob.due()[0])
    t[0] += 119
    assert ob.due() == []
    t[0] += 2
    assert len(ob.due()) == 1


def test_validation_error_goes_to_dead_letter(tmp_path):
    ob, _, up, _ = make(tmp_path, [FakeResponse(400, {"title": "bad"})])
    ob.put("a", {}, None)
    assert up.send(ob.due()[0])  # does not block the queue
    assert ob.size() == 0 and ob.dead_letter_count() == 1


def test_auth_failure_keeps_data(tmp_path):
    ob, _, up, _ = make(tmp_path, [FakeResponse(401)])
    ob.put("a", {}, None)
    assert not up.send(ob.due()[0])
    assert ob.size() == 1 and ob.dead_letter_count() == 0


def test_backoff_is_bounded():
    up = Uploader.__new__(Uploader)
    up._max_backoff = 600
    assert all(0 < up.backoff(n) <= 600 for n in range(0, 50))
