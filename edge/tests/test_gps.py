from functools import reduce

import pytest

from pothole_edge.gps import GpsdGps, NmeaState, SimulatedGps


def nmea(body: str) -> str:
    cs = reduce(lambda a, c: a ^ ord(c), body, 0)
    return f"${body}*{cs:02X}"


def test_rmc_with_gga_gives_fix_with_accuracy():
    s = NmeaState()
    s.feed(nmea("GPGGA,123519,4953.724,N,09708.310,W,1,08,1.2,232.0,M,-27.0,M,,"))
    fix = s.feed(nmea("GPRMC,123519.50,A,4953.724,N,09708.310,W,21.6,84.4,060626,,,A"))
    assert fix is not None
    assert fix.latitude == pytest.approx(49.8954, abs=1e-4)
    assert fix.longitude == pytest.approx(-97.1385, abs=1e-4)
    assert fix.speed_kmh == pytest.approx(40.0, abs=0.1)
    assert fix.heading_deg == pytest.approx(84.4)
    assert fix.accuracy_m == pytest.approx(3.6)
    assert fix.timestamp.year == 2026 and fix.timestamp.hour == 12


def test_void_rmc_clears_fix():
    s = NmeaState()
    s.feed(nmea("GNRMC,123519,A,4953.724,N,09708.310,W,0.0,0.0,060626,,,A"))
    assert s.fix is not None
    assert s.feed(nmea("GNRMC,123520,V,,,,,,,060626,,,N")) is None
    assert s.fix is None


def test_bad_checksum_is_ignored():
    s = NmeaState()
    good = nmea("GPRMC,123519,A,4953.724,N,09708.310,W,0.0,0.0,060626,,,A")
    assert s.feed(good[:-2] + "00") is None
    assert s.fix is None


def test_garbage_does_not_raise():
    s = NmeaState()
    for line in ["", "hello", "$GPRMC", nmea("GPRMC,xx,A,bad,N,bad,W,,,,,,")]:
        s.feed(line)


def test_gpsd_tpv_parsing():
    fix = GpsdGps.parse_tpv({"class": "TPV", "mode": 3, "lat": 49.9, "lon": -97.1,
                             "time": "2026-06-06T12:00:00.000Z", "eph": 4.5, "speed": 10.0, "track": 90.0})
    assert fix.accuracy_m == 4.5
    assert fix.speed_kmh == pytest.approx(36.0)
    assert GpsdGps.parse_tpv({"class": "TPV", "mode": 1}) is None
    assert GpsdGps.parse_tpv({"class": "SKY"}) is None


def test_simulator_moves_along_route():
    t = [0.0]
    sim = SimulatedGps(speed_kmh=36, noise_m=0, clock=lambda: t[0])
    start = sim.true_position()
    t[0] = 10  # 100 m later
    later = sim.true_position()
    assert start != later
    fix = sim.latest()
    assert fix.speed_kmh == 36 and fix.heading_deg is not None
