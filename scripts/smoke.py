"""Exercise a real lab host and provider restart using only the Python standard library."""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from contextlib import contextmanager

ROOT = Path(__file__).resolve().parents[1]
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def request(url, data=None, expected=200):
    payload = None if data is None else json.dumps(data).encode()
    req = urllib.request.Request(url, data=payload, headers={"Content-Type": "application/json"})
    try:
        response = HTTP.open(req, timeout=5)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        body = response.read().decode()
        assert response.status == expected, (url, response.status, body)
        if "application/json" in response.headers.get("Content-Type", ""):
            return json.loads(body)
        return body


@contextmanager
def host(dll, role, port, *options):
    url = f"http://127.0.0.1:{port}"
    with subprocess.Popen(["dotnet", dll, role, "--port", str(port), *options],
                          stdout=subprocess.DEVNULL) as process:
        try:
            deadline = time.monotonic() + 15
            while True:
                if process.poll() is not None or time.monotonic() > deadline:
                    raise RuntimeError(f"{role} startup failed on {url}")
                try:
                    if request(url + "/health")["role"] == ("lab" if role == "serve" else role):
                        break
                except (urllib.error.URLError, ConnectionError):
                    pass
                time.sleep(0.1)
            yield url
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()


def exhaust(payout, fault):
    """G-01 fails at ticks 0, 1 and 3. A second eligible transfer can run at tick 0."""
    dispatch = {"op": "dispatch", "fault": fault}
    assert request(payout, dispatch)["delivery"] == "Retry"
    if fault == "offlineFirst":
        paid = request(payout, dispatch)
        assert paid["head"]["paid"] == 40 and paid["tick"] == 0
    assert request(payout, dispatch)["delivery"] == "Deferred"
    request(payout, {"op": "advance"})
    assert request(payout, dispatch)["outbox"][0]["nextTick"] == 3
    request(payout, {"op": "advance"})
    request(payout, {"op": "advance"})
    review = request(payout, dispatch)
    assert review["delivery"] == "Review" and review["tick"] == 3
    assert review["head"]["reserved"] == 60 and review["outbox"][0]["attempts"] == 3
    return review["outbox"][0]["transfer"]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--base-port", type=int, default=15960)
    args = parser.parse_args()
    dll = ROOT / "src/Lab/bin" / args.configuration / "net10.0/Lab.dll"
    if not dll.is_file():
        parser.error(f"Build the solution first in {args.configuration} mode")
    port = args.base_port
    provider_url = f"http://127.0.0.1:{port + 1}"
    with tempfile.TemporaryDirectory() as folder, host(
        dll, "serve", port, "--provider", provider_url
    ) as url:
        assert "Architecture Lab" in request(url + "/")
        events = url + "/api/events"
        result = request(events, {"op": "read"})
        assert result["view"]["available"] == 100 and result["head"]["available"] == 40
        vote = {"op": "vote", "id": "G-02", "member": "Deni", "yes": True}
        assert request(events, vote, 409)["error"] == "insufficient_credits"
        assert request(events, {"op": "project"})["view"]["available"] == 40
        assert request(events, {"op": "reset"})["cursor"] == 4

        payout = url + "/api/modular"
        dispatch = {"op": "dispatch"}
        reset = {"op": "reset", "policy": "scheduled"}
        reconcile = {"op": "reconcile", "id": "G-01"}
        assert request(payout, dispatch)["delivery"] == "Retry"
        with host(dll, "provider", port + 1, "--data", folder):
            broken = request(payout, {**dispatch, "fault": "lostReply"})
            assert broken["head"]["reserved"] == 60
            assert request(provider_url + "/receipts/count")["count"] == 1
        with host(dll, "provider", port + 1, "--data", folder):
            paid = request(payout, dispatch)
            assert paid["head"]["paid"] == 60 and paid["outbox"][0]["attempts"] == 3
            assert request(provider_url + "/receipts/count")["count"] == 1
            assert request(payout, dispatch)["delivery"] == "Empty"

            # The provider keeps its ledger across workbench resets. Check only this fund's keys.
            request(payout, reset)
            transfer = exhaust(payout, "missingDecision")
            receipt_url = provider_url + "/receipts/" + transfer["key"]
            assert request(receipt_url) == {"transfer": transfer, "paid": True}
            assert request(provider_url + "/receipts/count")["count"] == 2

        offline = request(payout, reconcile)
        assert offline["delivery"] == "Unresolved" and offline["outbox"][0]["review"]
        assert offline["head"]["reserved"] == 60
        with host(dll, "provider", port + 1, "--data", folder):
            for _ in range(2):
                settled = request(payout, reconcile)
                assert settled["delivery"] == "Paid" and settled["head"]["paid"] == 60
                assert settled["outbox"][0]["done"] and settled["outbox"][0]["attempts"] == 3
            assert request(provider_url + "/receipts/count")["count"] == 2

            request(payout, {**reset, "amount": 40})
            transfer = exhaust(payout, "offlineFirst")
            request(provider_url + "/receipts/" + transfer["key"], expected=404)
            missing = request(payout, reconcile)
            assert missing["delivery"] == "Unresolved" and missing["head"]["reserved"] == 60
            assert request(provider_url + "/receipts/count")["count"] == 3
            resumed = request(payout, {"op": "resume", "id": "G-01"})
            assert resumed["outbox"][0]["transfer"] == transfer
            done = request(payout, dispatch)
            assert [e["attempts"] for e in done["outbox"]] == [4, 1]
            assert done["head"]["paid"] == 100 and done["queueState"] == "Empty"
            for row in done["outbox"]:
                receipt = request(provider_url + "/receipts/" + row["transfer"]["key"])
                assert receipt == {"transfer": row["transfer"], "paid": True}
            assert request(provider_url + "/receipts/count")["count"] == 4
    print("HTTP smoke test passed. Offline provider, restart, receipt lookup and resumed delivery.")


if __name__ == "__main__":
    main()
