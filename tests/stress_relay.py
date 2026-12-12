"""From the repository root run python -B tests/stress_relay.py using synthetic data only."""
import base64
import os
from pathlib import Path
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from test_relay import RelayTests

def main():
    fixture = RelayTests()
    try:
        fixture.setUp()
        sender, recipient = fixture.pair()
        after = 0
        timings = []
        for i in range(1000):
            sender, recipient = recipient, sender
            body = dict(id=f"{i:032x}", sentAt=time.time_ns() // 1_000_000,
                        envelope=base64.b64encode(os.urandom(96)).decode("ascii"))
            start = time.monotonic()
            fixture.assertEqual(fixture.call("PUT", "/v2/clip", sender, body)[0], 204)
            status, data = fixture.call("GET", f"/v2/clip?after={after}", recipient)
            fixture.assertEqual(status, 200)
            for key, value in body.items():
                fixture.assertEqual(data[key], value)
            fixture.assertGreater(data["revision"], after)
            after = data["revision"]
            timings.append((time.monotonic() - start) * 1000)
        print(len(timings), "sequential relay calls p95 ms", round(sorted(timings)[949], 3))
    finally:
        fixture.doCleanups()

if __name__ == "__main__":
    main()
