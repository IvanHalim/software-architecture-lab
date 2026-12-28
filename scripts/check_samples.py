"""End-to-end assertions about every example and the CSV contract. Run after a Release build."""
import csv
import json
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "src/Lab/bin/Release/net10.0/Lab.dll"
DESIGNS = ["script", "layered", "hexagonal", "modular", "events"]


def run(*args):
    return subprocess.run(["dotnet", DLL, *args], check=True, text=True, capture_output=True).stdout


def example(design, name):
    path = ROOT / "samples" / f"{name}.jsonl"
    lines = run("run", "--design", design, "--file", path).splitlines()
    results = [json.loads(line) for line in lines]
    assert len(results) == len(path.read_text().splitlines())
    assert [i for i, row in enumerate(results) if row["error"]] == [5]
    assert results[5]["error"] == "insufficient_credits"
    for row in results:
        for book in (row["head"], row["view"]):
            assert book["available"] + book["reserved"] + book["paid"] == 100
            assert book["available"] >= 0
    return results


def main():
    outcomes = [example(d, "competition")[-1]["head"] for d in DESIGNS]
    assert all(book == outcomes[0] for book in outcomes)
    replay = example("events", "replay")
    assert [r["historical"]["available"] for r in replay if r["historical"]] == [100, 40]
    assert replay[-1]["view"] == outcomes[0]
    failed = example("modular", "lost-reply")
    assert [r["delivery"] for r in failed[-4:]] == ["Retry", "Interrupted", "Paid", "Empty"]
    assert failed[-1]["receipts"] == 1
    declined = example("modular", "compensation")
    assert declined[-1]["head"]["paid"] == 50 and declined[-1]["head"]["available"] == 50
    with tempfile.TemporaryDirectory() as folder:
        target = Path(folder) / "raw.csv"
        run("bench", "--rounds", "2", "--csv", target)
        with target.open() as file:
            rows = list(csv.DictReader(file))
        assert len(rows) == 10
        for design in DESIGNS:
            assert {row["round"] for row in rows if row["design"] == design} == {"1", "2"}
        for row in rows:
            stages = sum(float(row[k]) for k in ("write_30_ms", "project_ms", "read_20_ms"))
            assert abs(stages - float(row["total_ms"])) < 0.001
    print("Sample traces and benchmark CSV passed.")


if __name__ == "__main__":
    main()
