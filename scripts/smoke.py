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
    print("HTTP smoke test passed. Provider offline, lost reply, restart, one receipt.")


if __name__ == "__main__":
    main()
