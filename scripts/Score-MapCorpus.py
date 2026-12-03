"""Score a full cold replay against the pinned episode corpus and frozen baseline."""
import argparse
import json
import math
from collections import defaultdict
from pathlib import Path


FIXTURES = Path(__file__).resolve().parents[1] / "tests/GuideMate.Vision.Specs/Fixtures"


def read_rows(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]


def percentile(values, fraction=.95):
    ordered = sorted(values)
    return round(ordered[math.ceil(fraction * len(ordered)) - 1], 2) if ordered else None


def has_fix(row):
    return row.get("map") is not None and row.get("position") is not None and not row["expired"]


def summarize(files, truth, results):
    positives = [k for k in files if truth[k]]
    negatives = [k for k in files if truth[k] == ""]
    candidates = [k for k in positives if results[k].get("candidate")]
    hits = [k for k in positives if has_fix(results[k]) and results[k]["map"] == truth[k]]
    return dict(inputs=len(files), positives=len(positives), hits=len(hits),
                wrongFloor=sum(has_fix(results[k]) and results[k]["map"] != truth[k] for k in positives),
                negatives=len(negatives), falseOutput=sum(has_fix(results[k]) for k in negatives),
                unscored=len(files)-len(positives)-len(negatives), expired=sum(results[k]["expired"] for k in files),
                positiveWithCandidate=len(candidates), hitsWithCandidate=len(set(candidates).intersection(hits)),
                p95Ms=percentile(results[k]["ms"] for k in files))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("single", type=Path)
    parser.add_argument("--dual", type=Path, nargs="+")
    args = parser.parse_args()
    catalog = json.loads((FIXTURES / "map-corpus-v1.json").read_text(encoding="utf-8"))
    baseline = json.loads((FIXTURES / "map-corpus-v1-baseline.json").read_text(encoding="utf-8"))["frames"]
    truth = {}
    splits, groups = defaultdict(list), defaultdict(list)
    for clip in catalog["clips"]:
        for frame in clip["frames"]:
            key = f"{clip['id']}/{frame['ms']:07d}.png"
            truth[key] = frame.get("expected")
            splits[clip["split"]].append(key)
            groups[clip["id"]].append(key)

    rows = read_rows(args.single)
    current = {r["File"]: r for r in rows}
    if len(rows) != len(current) or current.keys() != truth.keys() or baseline.keys() != truth.keys():
        raise ValueError("The replay must contain each pinned still exactly once.")
    report = {name: {version: summarize(keys, truth, data) for version, data in
                     [("baseline", baseline), ("current", current)]} for name, keys in splits.items()}
    report["byEpisode"] = {group: summarize(keys, truth, current) for group, keys in groups.items()}
    was_right = {k for k in truth if truth[k] and has_fix(baseline[k]) and baseline[k]["map"] == truth[k]}
    now_right = {k for k in truth if truth[k] and has_fix(current[k]) and current[k]["map"] == truth[k]}
    report["regressions"] = sorted(was_right - now_right)
    report["recoveries"] = sorted(now_right - was_right)
    for field in ("worldPixelError", "headingError"):
        values = [current[k][field] for k in now_right if current[k].get(field) is not None]
        report[field] = dict(count=len(values), median=percentile(values, .5), p95=percentile(values))
    if args.dual:
        reference = splits["reference"]
        keys = [reference[i * len(reference) // 36] for i in range(36)]
        lanes = defaultdict(list)
        for path in args.dual:
            pair = read_rows(path)
            for lane in ("guide", "game"):
                batch = [r for r in pair if r["lane"] == lane]
                if [r["File"] for r in batch] != keys:
                    raise ValueError(f"Incomplete or reordered {lane} run in {path}")
                lanes[lane].extend(batch)
        report["dual"] = {lane: dict(inputs=len(batch), p95Ms=percentile(r["ms"] for r in batch),
                                     expired=sum(r["expired"] for r in batch),
                                     absent=sum(not r["map"] for r in batch),
                                     correctFreshFix=sum(has_fix(r) and r["map"] == truth[r["File"]] for r in batch),
                                     withinDisplayAge=sum(has_fix(r) and r["map"] == truth[r["File"]]
                                                          and r["ms"] <= (500 if lane == "game" else 1000)
                                                          for r in batch))
                          for lane, batch in lanes.items()}
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
