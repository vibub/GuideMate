"""Score a full cold replay against the pinned episode corpus and frozen baseline."""
import argparse
import itertools
import json
import math
from collections import Counter, defaultdict
from pathlib import Path


FIXTURES = Path(__file__).resolve().parents[1] / "tests/GuideMate.Vision.Specs/Fixtures"


def read_rows(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]


def percentile(values, fraction=.95):
    ordered = sorted(values)
    return round(ordered[math.ceil(fraction * len(ordered)) - 1], 2) if ordered else None


def has_fix(row):
    return row.get("map") is not None and row.get("position") is not None and not row["expired"]


def check_observation(row, key):
    # 回放程序只有交付坐标时才允许报告楼层。避免仅有待确认 ID 的结果被计为成功。
    position = row["position"]
    if bool(row["map"]) != (position is not None):
        raise ValueError(f"Inconsistent map and position at {key}")
    if position is not None and (not isinstance(position, dict) or any(
            type(position.get(k)) not in (int, float) or not math.isfinite(position[k]) for k in ("X", "Y"))):
        raise ValueError(f"Invalid position at {key}")


def check_still(row):
    key = row["File"]
    check_observation(row, key)
    if (type(row["ms"]) not in (int, float) or not math.isfinite(row["ms"]) or row["ms"] < 0
            or type(row["expired"]) is not bool or row["ms"] >= 1200 and not row["expired"]):
        raise ValueError(f"Invalid timing or expiration flag at {key}")


def summarize(files, truth, results):
    positives = [k for k in files if truth[k]]
    negatives = [k for k in files if truth[k] == ""]
    candidates = [k for k in positives if results[k].get("candidate")]
    hits = [k for k in positives if has_fix(results[k]) and results[k]["map"] == truth[k]]
    return dict(inputs=len(files), positives=len(positives), hits=len(hits),
                wrongFloor=sum(has_fix(results[k]) and results[k]["map"] != truth[k] for k in positives),
                negatives=len(negatives), falseOutput=sum(has_fix(results[k]) for k in negatives),
                unscored=len(files)-len(positives)-len(negatives), expired=sum(results[k]["expired"] for k in files),
                unscoredOutputs=sum(truth[k] is None and has_fix(results[k]) for k in files),
                positiveExpired=sum(results[k]["expired"] for k in positives),
                positiveWithCandidate=len(candidates), hitsWithCandidate=len(set(candidates).intersection(hits)),
                p50Ms=percentile((results[k]["ms"] for k in files), .5),
                p95Ms=percentile(results[k]["ms"] for k in files))


def score_sequences(path, clips):
    frames = {}
    for clip in clips:
        if not (sequence := clip.get("sequence")):
            continue
        start = sequence["startMs"]
        for t in range(start, sequence["endMs"] + 1, sequence["stepMs"]):
            labels = [r["expected"] for r in sequence.get("expectedRanges", []) if r["startMs"] <= t <= r["endMs"]]
            if len(labels) > 1:
                raise ValueError(f"Overlapping floor labels: {clip['id']} {t}")
            label = labels[0] if labels else None
            for black in (False, True):
                key = (clip["bvid"], clip["part"], t, black)
                frames[key] = (clip["id"], "" if black and t == start + 1000 else label)

    batches = defaultdict(list)
    for row in read_rows(path):
        key = (row["Bvid"], row["Part"], row["Ms"], row["black"])
        if key not in frames:
            raise ValueError(f"Unexpected or duplicate sample in {path}: {key}")
        check_observation(row, key)
        name, expected = frames.pop(key)
        mode = "insertedBlack" if row["black"] else "original"
        batches[mode].append((name, row["Ms"], expected, row["map"], row.get("state")))
    if frames or not batches:
        raise ValueError(f"Incomplete replay in {path}.")

    def summary(batch):
        missed = [r for r in batch if r[2] and not r[3]]
        return dict(inputs=len(batch), outputs=sum(bool(r[3]) for r in batch),
                    positives=sum(bool(r[2]) for r in batch),
                    hits=sum(bool(r[2]) and r[2] == r[3] for r in batch),
                    negatives=sum(r[2] == "" for r in batch),
                    unscored=sum(r[2] is None for r in batch),
                    wrongFloor=sum(bool(r[2]) and bool(r[3]) and r[2] != r[3] for r in batch),
                    falseOutput=sum(r[2] == "" and bool(r[3]) for r in batch),
                    wrong=[r[:4] for r in batch if r[2] is not None and r[3] and r[2] != r[3]],
                    missed=[f"{r[0]}/{r[1]}" for r in missed],
                    missedStates=Counter(r[4] or "unknown" for r in missed))

    report = {}
    for mode, batch in batches.items():
        episodes = defaultdict(list)
        for row in batch:
            episodes[row[0]].append(row)
        report[mode] = summary(batch)
        report[mode]["byEpisode"] = {name: summary(rows) for name, rows in episodes.items()}
    return report


def teleport_pairs(catalog, moving=False):
    probes = catalog["teleportProbes"]
    frames = {f"{c['id']}/{f['ms']:07d}.png": f for c in catalog["clips"] for f in c["frames"]}
    if len(probes) < 2 or len(set(probes)) != len(probes):
        raise ValueError("Invalid teleport probe list.")
    samples = []
    for file in probes:
        f = frames[file]
        if not f.get("expected") or len(f["world"]) != 2 or not 0 < f["referenceScale"] <= 16:
            raise ValueError(f"Missing teleport reference for {file}")
        sample = dict(file=file, layer=f["expected"], world=f["world"], scale=f["referenceScale"])
        if moving:
            motion = {0: dict(terrainShift=[0, 0], pngSha256=f["pngSha256"])}
            for dt in (100, 200, 300, 1000):
                step = catalog["teleportMotion"][file][str(dt)]
                shift = step["terrainShift"]
                if len(shift) != 2 or not all(math.isfinite(x) for x in shift):
                    raise ValueError(f"Invalid terrain displacement for {file} at {dt}")
                motion[dt] = step
            if len({item["pngSha256"] for item in motion.values()}) != len(motion):
                raise ValueError(f"Repeated motion frame for {file}")
            sample["motion"] = motion
        samples.append(sample)
    return [dict(a=a, b=b) for a, b in itertools.combinations(samples, 2)]


def score_switches(path, pairs, prefix="switch"):
    # 直接用固定的层号和回放时钟评分，旧版回放没有 expected 字段也可复算。
    rows = {}
    for row in read_rows(path):
        key = row["Bvid"], row["Part"], row["Ms"], row["black"]
        if key in rows:
            raise ValueError(f"Duplicate switch sample: {key}")
        check_observation(row, key)
        rows[key] = row
    timed = any(row.get("gameAgeMs") is not None for row in rows.values())
    moving = prefix == "moving"
    times = (0, 100, 1000, 1100, 1200, 1300, 1400)
    if moving:
        times += (2100,)
    report = {}
    for black in (False, True):
        ages, confirmations = [], []
        final_errors, moved_errors = [], []
        results = dict(attempts=0, startLocked=0, confirmedAtEnd=0, firstConfirmedMs=defaultdict(int),
                       wrongFrames=0, wrongMapFrames=0, wrongPositionFrames=0, earlyStartFrames=0, earlyTargetFrames=0,
                       wrongRoutes=[], unlocked=[], unconfirmed=[])
        for i, pair in enumerate(pairs):
            for part, (source, target) in enumerate([("a", "b"), ("b", "a")], 1):
                route = f"{prefix}-{i}"
                key = " -> ".join(pair[k].get("file", pair[k]["layer"]) for k in (source, target))
                first = None
                next_sample = target_start = 0
                wrong = False
                early = False
                locked = False
                settled = False
                for ms in times:
                    sample = (route, part, ms, black)
                    row = rows.pop(sample, None)
                    if row is None:
                        raise ValueError(f"Missing switch sample in {path}: {sample}")
                    if timed:
                        age, stamp = row.get("gameAgeMs"), row.get("sampleMs")
                        if (type(age) is not int or type(stamp) is not int or age < 0
                                or stamp < max(next_sample, ms) or row["map"] and age > 500):
                            raise ValueError(f"Invalid game sample time or stale position: {sample}")
                        next_sample = stamp + max(80, age)
                        ages.append(age)
                        if ms == 1100:
                            target_start = stamp
                    destination = pair[source if ms <= 1000 else target]
                    expected = destination["layer"]
                    world = destination.get("world")
                    if moving:
                        # 读取独立标注的原片位移。地形向右移动时，固定箭心代表的底图坐标向左移动。
                        dt = ms if ms <= 1000 else ms - 1100
                        reference = destination["motion"][dt]
                        if row.get("Sha256") != reference["pngSha256"]:
                            raise ValueError(f"Different moving frame: {sample}")
                        shift = reference["terrainShift"]
                        world = [x - dx * destination["scale"] for x, dx in zip(world, shift)]
                    if black and ms == 1000:
                        expected = ""
                    located = row["map"] == expected and bool(row["position"])
                    # 同属提瓦特地表时，仅比较 ID 会把传送前的旧坐标也算成命中。
                    if located and world is not None:
                        q = row["position"]
                        error = math.dist((q["X"], q["Y"]), world) / destination["scale"]
                        if moving and ms == 2100:
                            final_errors.append(error)
                            if math.hypot(*shift) > 8:
                                moved_errors.append(error)
                        if error > 8:
                            located = False
                            results["wrongPositionFrames"] += 1
                    if row["map"] and not located:
                        wrong = True
                        results["wrongFrames"] += 1
                        results["wrongMapFrames"] += int(row["map"] != expected)
                    if ms == 100:
                        locked = located
                    if ms == 1400:
                        settled = located
                    if ms in (0, 1100) and located:
                        # 起点和落点即使猜对，首帧也尚未完成两次确认。不能报作零延迟成功。
                        results["earlyStartFrames" if ms == 0 else "earlyTargetFrames"] += 1
                        early = True
                    if ms >= 1100 and located and first is None and not early:
                        first = ms - 1100
                        if timed and locked and not wrong:
                            # 从实际送入第一张目标截图，到首次正确位置交付，含后续帧处理时间。
                            confirmations.append(stamp + age - target_start)
                results["attempts"] += 1
                if wrong:
                    results["wrongRoutes"].append(key)
                if not locked:
                    results["unlocked"].append(key)
                    continue
                results["startLocked"] += 1
                if first is not None:
                    results["firstConfirmedMs"][first] += 1
                if settled and located and not wrong and not early:
                    results["confirmedAtEnd"] += 1
                else:
                    results["unconfirmed"].append(key)
        if moving:
            results["afterOneSecond"] = dict(sameLayer=len(final_errors), p95Pixels=percentile(final_errors),
                                             movedSameLayer=len(moved_errors), movedP95Pixels=percentile(moved_errors))
        if timed:
            results["gameTiming"] = dict(inputs=len(ages), late=sum(t > 500 for t in ages),
                                         p50Ms=percentile(ages, .5), p95Ms=percentile(ages),
                                         firstFixes=len(confirmations), firstFixP50Ms=percentile(confirmations, .5),
                                         firstFixP95Ms=percentile(confirmations))
        report["insertedBlack" if black else "original"] = results
    if rows or not pairs:
        raise ValueError(f"Unexpected switch samples in {path}")
    return report


def score_overlap(path, catalog):
    # 原片尚未能确认绝对楼层，仅核对画面间的实际位移。漏掉的裁切也要计入分母。
    hashes = {f"{clip['id']}/{f['ms']:07d}.png": f["pngSha256"]
              for clip in catalog["clips"] for f in clip["frames"]}
    probes = {probe["file"]: probe for probe in catalog["overlapProbes"]}
    records = {}
    for row in read_rows(path):
        name, delay = row["File"], row["delay"]
        key = name, delay
        if key in records or name not in hashes:
            raise ValueError(f"Unexpected or duplicate overlap result: {key}")
        if name in probes:
            if delay not in (0, probes[name]["delayMs"]):
                raise ValueError(f"Unexpected overlap time: {key}")
            expected = hashes[name] if not delay else probes[name]["laterSha256"]
            if row["sha256"].lower() != expected:
                raise ValueError(f"Different overlap image: {key}")
            if "overlapHud" in catalog and [row[k] for k in ("X", "Y", "Width", "Height")] != catalog["overlapHud"]:
                raise ValueError(f"Different manual overlap crop at {key}. Prepare the local corpus again.")
        records[key] = row
    report = {}
    for mode, field in (("automatic", "automaticDelta"), ("manual", "delta")):
        for delayed in (False, True):
            errors, missed = [], []
            for name, probe in probes.items():
                delay = probe["delayMs"] if delayed else 0
                point = records.get((name, delay), {}).get(field)
                if point is None:
                    missed.append(name)
                    continue
                truth = probe["offset"] if delayed else (0, 0)
                error = math.dist(truth, (point["X"], point["Y"]))
                if not math.isfinite(error):
                    raise ValueError(f"Invalid overlap displacement: {name} {delay}")
                errors.append(error)
            report[mode + ("Delayed" if delayed else "Same")] = dict(
                pairs=len(probes), aligned=len(errors), missed=missed,
                medianPixels=percentile(errors, .5), p95Pixels=percentile(errors))
    return report


def score_overlap_replay(paths, catalog):
    probes = [p["file"] for p in catalog["overlapProbes"]]
    order = [(name, step) for name in probes for step in range(5)]
    batches = defaultdict(list)
    first_visible = Counter()
    for path in paths:
        rows = read_rows(path)
        if [(r["File"], r["step"]) for r in rows] != order:
            raise ValueError(f"Incomplete or reordered overlap replay: {path}")
        first = dict.fromkeys(probes, "hidden")
        for row in rows:
            if (type(row["age"]) is not int or row["age"] < 0
                    or type(row["elapsed"]) not in (float, int) or not math.isfinite(row["elapsed"]) or row["elapsed"] < 0
                    or any(type(row[k]) is not bool for k in ("paired", "projected", "visible"))):
                raise ValueError(f"Invalid overlap timing: {row['File']}")
            if row["projected"] and (not row.get("guideSample", True) or not row.get("gameSample", True)):
                raise ValueError(f"Missing overlap sample: {row['File']}")
            if row["visible"] and (not row["paired"] or not row["projected"] or row["age"] > 500
                                   or row["step"] in (0, 4)):
                raise ValueError(f"Invalid overlap confirmation: {row['File']}")
            if row["visible"] and first[row["File"]] == "hidden":
                first[row["File"]] = str(row["step"])
            batches[row["step"]].append(row)
        first_visible.update(first.values())

    def summary(batch):
        result = dict(inputs=len(batch), confirmed=sum(r["visible"] for r in batch),
                      p50Ms=percentile((r["elapsed"] for r in batch), .5),
                      p95Ms=percentile(r["elapsed"] for r in batch))
        for side in ("guide", "game"):
            field = side + "Ms"
            if batch and all(field in r for r in batch):
                times = [r[field] for r in batch]
                if any(not math.isfinite(t) or t < 0 or t > row["elapsed"] for t, row in zip(times, batch)):
                    raise ValueError(f"Invalid {side} latency")
                result[side] = dict(p50Ms=percentile(times, .5), p95Ms=percentile(times))
        return result

    result = {step: summary(batch) for step, batch in batches.items()}
    result["firstVisibleStep"] = first_visible
    result["bothTracked"] = summary([row for batch in batches.values() for row in batch
                                     if row["guide"] == row["game"] == "map_overlap_tracked"])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("single", type=Path)
    parser.add_argument("--manifest", type=Path, default=FIXTURES / "map-corpus-v1.json")
    parser.add_argument("--compare", type=Path, help="Replay JSONL from another build on the same manifest")
    parser.add_argument("--probes", nargs="?", const="fixed", choices=["fixed", "offsets", "insets"],
                        help="Use the synthetic layer probe centers instead of video stills")
    parser.add_argument("--dual", type=Path, nargs="+")
    parser.add_argument("--sequences", type=Path, help="Check original and black-frame continuous replay JSONL")
    parser.add_argument("--switches", type=Path, help="Check both directions of every same-position layer switch")
    parser.add_argument("--teleports", type=Path, help="Check every pair of video locations, including same-map jumps")
    parser.add_argument("--moving-teleports", type=Path, help="Check different original frames before and after landing")
    parser.add_argument("--overlap", type=Path, help="Check relative displacements against independent image patches")
    parser.add_argument("--overlap-replay", type=Path, nargs="+", help="Check dual-lane relative position sequences")
    args = parser.parse_args()
    catalog = json.loads(args.manifest.read_text(encoding="utf-8"))
    truth = {}
    excluded = {}
    splits, groups = defaultdict(list), defaultdict(list)
    if args.probes == "insets":
        for size in (142, 130, 118, 112, 106, 100):
            for i, pair in enumerate(catalog["switchProbes"]):
                for part, side in enumerate(("a", "b"), 1):
                    key = f"{size}:switch-{i}/{part}"
                    truth[key] = pair[side]["layer"]
                    splits[str(size)].append(key)
    elif args.probes:
        for map_id in catalog["probeCenters"]:
            for suffix in (["-0", "-1"] if args.probes == "offsets" else [""]):
                key = map_id.split("/")[-1] + suffix + ".png"
                truth[key] = map_id
                splits["offsets" if suffix else "atlas"].append(key)
    else:
        for clip in catalog["clips"]:
            for frame in clip["frames"]:
                key = f"{clip['id']}/{frame['ms']:07d}.png"
                truth[key] = frame.get("expected")
                if "excludedMaps" in frame:
                    excluded[key] = frame["excludedMaps"]
                splits[clip["split"]].append(key)
                groups[clip["id"]].append(key)

    def replay(path):
        rows = read_rows(path)
        for row in rows:
            check_still(row)
        if args.probes == "insets":
            index = {f"{r['Group']}:{r['Split']}": r for r in rows}
        else:
            index = {r["File"]: r for r in rows}
        if len(rows) != len(index) or index.keys() != truth.keys():
            raise ValueError(f"{path} must contain each pinned still exactly once.")
        return index

    current = replay(args.single)
    versions = {}
    if args.compare:
        versions["baseline"] = replay(args.compare)
    elif args.manifest.name == "map-corpus-v1.json":
        frozen = json.loads((FIXTURES / "map-corpus-v1-baseline.json").read_text(encoding="utf-8"))["frames"]
        if frozen.keys() != truth.keys():
            raise ValueError("The frozen baseline does not match the manifest.")
        versions["baseline"] = frozen
    versions["current"] = current
    report = {name: {version: summarize(keys, truth, data) for version, data in versions.items()}
              for name, keys in splits.items()}
    if len(splits) > 1:
        report["overall"] = {version: summarize(truth, truth, data) for version, data in versions.items()}
    if args.sequences:
        report["sequences"] = score_sequences(args.sequences, catalog["clips"])
    if args.switches:
        report["switches"] = score_switches(args.switches, catalog["switchProbes"])
    if args.teleports:
        report["teleports"] = score_switches(args.teleports, teleport_pairs(catalog), "teleport")
    if args.moving_teleports:
        report["movingTeleports"] = score_switches(args.moving_teleports, teleport_pairs(catalog, moving=True), "moving")
    if args.overlap:
        report["overlap"] = score_overlap(args.overlap, catalog)
    if args.overlap_replay:
        report["overlapReplay"] = score_overlap_replay(args.overlap_replay, catalog)
    report["byEpisode"] = {group: summarize(keys, truth, current) for group, keys in groups.items()}
    now_right = {k for k in truth if truth[k] and has_fix(current[k]) and current[k]["map"] == truth[k]}
    report["misses"] = sorted(k for k in truth if truth[k] and not has_fix(current[k]))
    report["unexpectedOutputs"] = {k: current[k]["map"] for k in truth
                                   if truth[k] is not None and has_fix(current[k]) and current[k]["map"] != truth[k]}
    # 部分位置无法独立确认唯一楼层，仍可排除已核实的异地误判。它们不进入正例分母。
    if excluded:
        report["excludedMapErrors"] = {k: current[k]["map"] for k, ids in excluded.items()
                                       if has_fix(current[k]) and current[k]["map"] in ids}
    if "baseline" in versions:
        baseline = versions["baseline"]
        was_right = {k for k in truth if truth[k] and has_fix(baseline[k]) and baseline[k]["map"] == truth[k]}
        report["regressions"] = sorted(was_right - now_right)
        report["recoveries"] = sorted(now_right - was_right)
    for field in ("worldPixelError", "headingError"):
        values = [current[k][field] for k in now_right if current[k].get(field) is not None]
        report[field] = dict(count=len(values), median=percentile(values, .5), p95=percentile(values))
    if args.dual:
        reference = splits.get("reference") or list(truth)
        count = min(36, len(reference))
        keys = [reference[i * len(reference) // count] for i in range(count)]
        lanes = defaultdict(list)
        for path in args.dual:
            pair = read_rows(path)
            if len(pair) != 2 * count:
                raise ValueError(f"Unexpected number of samples in {path}")
            for row in pair:
                check_still(row)
            for lane in ("guide", "game"):
                batch = [r for r in pair if r["lane"] == lane]
                if [r["File"] for r in batch] != keys:
                    raise ValueError(f"Incomplete or reordered {lane} run in {path}")
                lanes[lane].extend(batch)
        report["dual"] = {}
        for lane, batch in lanes.items():
            positives = [r for r in batch if truth[r["File"]]]
            valid = [r for r in positives if has_fix(r) and r["map"] == truth[r["File"]]]
            report["dual"][lane] = dict(
                inputs=len(batch), positives=len(positives),
                p50Ms=percentile((r["ms"] for r in batch), .5), p95Ms=percentile(r["ms"] for r in batch),
                positiveP95Ms=percentile(r["ms"] for r in positives),
                expired=sum(r["expired"] for r in batch), absent=sum(not r["map"] for r in batch),
                wrongFloor=sum(has_fix(r) and r["map"] != truth[r["File"]] for r in positives),
                falseOutput=sum(has_fix(r) and truth[r["File"]] == "" for r in batch),
                correctFreshFix=len(valid),
                withinDisplayAge=sum(r["ms"] <= (500 if lane == "game" else 1000) for r in valid))
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
