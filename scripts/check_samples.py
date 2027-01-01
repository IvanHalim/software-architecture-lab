"""End-to-end assertions about every example and the CSV contract. Run after a Release build."""
import csv
import json
import sqlite3
from contextlib import closing
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "src/Lab/bin/Release/net10.0/Lab.dll"
DESIGNS = ["script", "layered", "hexagonal", "modular", "events"]


def run(*args, trace=None):
    return subprocess.run(["dotnet", DLL, *args], input=trace, check=True, text=True,
                          capture_output=True).stdout


def check_ledger(folder, row):
    """Compare the two sides only when the lab process has exited."""
    book = row["head"]
    grants = {g["id"]: g for g in book["grants"]}
    url = (Path(folder) / "provider.db").as_uri() + "?mode=ro"
    with closing(sqlite3.connect(url, uri=True)) as db:
        receipts = {key: (grant, member, amount, paid) for key, grant, member, amount, paid
                    in db.execute("SELECT delivery_key, grant_id, member, amount, paid FROM receipts")}
    assert row["receipts"] == len(receipts)
    # Every run gets a private provider database, so even an orphaned receipt is an error.
    assert receipts.keys() <= {entry["transfer"]["key"] for entry in row["outbox"]}
    assert {entry["transfer"]["grantId"] for entry in row["outbox"]} == {
        g["id"] for g in grants.values() if g["stage"] in ("Reserved", "Paid", "Released")}
    paid_total = 0
    for entry in row["outbox"]:
        transfer = entry["transfer"]
        grant = grants[transfer["grantId"]]
        assert (transfer["member"], transfer["amount"]) == (grant["member"], grant["amount"])
        receipt = receipts.get(transfer["key"])
        if receipt:
            assert receipt[:3] == (grant["id"], grant["member"], grant["amount"])
            if receipt[3]:
                paid_total += grant["amount"]
        if entry["done"]:
            assert receipt and grant["stage"] == ("Paid" if receipt[3] else "Released")
        else:
            assert grant["stage"] == "Reserved"
    assert book["paid"] <= paid_total <= book["paid"] + book["reserved"] <= 100


def example(design, name, *, blocked=(5,), restart_after=None):
    path = ROOT / "samples" / f"{name}.jsonl"
    lines = path.read_text().splitlines(keepends=True)
    results = []
    with tempfile.TemporaryDirectory() as folder:
        chunks = [None] if not restart_after else [
            "".join(lines[:restart_after]), "".join(lines[restart_after:])]
        for chunk in chunks:
            output = run("run", "--design", design, "--data", folder,
                         "--file", path if chunk is None else "-", trace=chunk)
            results.extend(json.loads(line) for line in output.splitlines())
            if design == "modular":
                check_ledger(folder, results[-1])
    assert len(results) == len(lines)
    assert [(i, row["error"]) for i, row in enumerate(results) if row["error"]] == [
        (i, "insufficient_credits") for i in blocked]
    for row in results:
        for book in (row["head"], row["view"]):
            assert book["available"] + book["reserved"] + book["paid"] == 100
            assert book["available"] >= 0
    return results


def recovery():
    trace = example("modular", "missing-decision", blocked=(5, 7), restart_after=7)
    unknown, vote, paid = trace[-3:]
    assert unknown["delivery"] == "Retry" and unknown["reason"]
    assert unknown["head"]["available"] == 40 and unknown["head"]["reserved"] == 60
    assert unknown["head"] == vote["head"] and unknown["outbox"] == vote["outbox"]
    assert unknown["outbox"][0]["transfer"] == paid["outbox"][0]["transfer"]
    assert paid["delivery"] == "Paid" and paid["outbox"][0]["attempts"] == 2
    assert paid["head"]["available"] == 40 and paid["head"]["paid"] == 60
    assert unknown["receipts"] == paid["receipts"] == 1

    immediate = example("modular", "immediate", blocked=(), restart_after=10)
    assert all(row["delivery"] == "Retry" for row in immediate[-8:])
    assert immediate[-1]["policy"] == "Immediate" and immediate[-1]["receipts"] == 0
    assert [e["attempts"] for e in immediate[-1]["outbox"]] == [8, 0]

    scheduled = example("modular", "scheduled", blocked=(), restart_after=9)
    dispatches = [row for row in scheduled if row["op"] == "dispatch"]
    assert [(r["tick"], r["delivery"]) for r in dispatches] == [
        (0, "Retry"), (0, "Paid"), (0, "Deferred"), (1, "Retry"),
        (2, "Deferred"), (3, "Review"), (3, "Paid")]
    assert [r["outbox"][0]["nextTick"] for r in dispatches[:6]] == [1, 1, 1, 3, 3, None]
    assert dispatches[0]["nextId"] == "G-02" and dispatches[1]["head"]["paid"] == 40
    assert dispatches[2]["policy"] == "Scheduled" and dispatches[2]["queueState"] == "Deferred"
    review, missing, resumed, done = scheduled[-4:]
    assert review["queueState"] == "Review" and review["outbox"][0]["lastFailure"]
    assert [e["attempts"] for e in review["outbox"]] == [3, 1]
    assert missing["delivery"] == "Unresolved" and missing["reason"]
    assert missing["outbox"][0]["review"] and missing["head"]["reserved"] == 60
    assert {"reconcile", "resume"} <= set(missing["outbox"][0]["actions"])
    assert resumed["delivery"] == "Resumed" and resumed["outbox"][0]["cycleAttempts"] == 0
    assert [e["attempts"] for e in done["outbox"]] == [4, 1]
    assert [e["transfer"] for e in review["outbox"]] == [e["transfer"] for e in done["outbox"]]
    assert done["head"]["paid"] == 100 and done["receipts"] == 2 and done["queueState"] == "Empty"

    review, first, again = example("modular", "reconcile", restart_after=13)[-3:]
    assert review["delivery"] == "Review" and review["head"]["reserved"] == 60
    assert first["delivery"] == again["delivery"] == "Paid"
    assert first["head"] == again["head"] and first["head"]["paid"] == 60
    assert first["outbox"] == again["outbox"] and first["outbox"][0]["attempts"] == 3
    assert review["receipts"] == first["receipts"] == again["receipts"] == 1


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
    recovery()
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
