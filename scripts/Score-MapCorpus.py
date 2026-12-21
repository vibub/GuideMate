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
    if (row["map"] is not None and (not isinstance(row["map"], str) or not row["map"].strip())
            or bool(row["map"]) != (position is not None)):
        raise ValueError(f"Inconsistent map and position at {key}")
    if position is not None and (not isinstance(position, dict) or any(
            type(position.get(k)) not in (int, float) or not math.isfinite(position[k]) for k in ("X", "Y"))):
        raise ValueError(f"Invalid position at {key}")


def check_still(row):
    key = row["File"]
    check_observation(row, key)
    height = row.get("hudHeight")
    if row.get("lane", "guide") not in ("guide", "game"):
        raise ValueError(f"Invalid replay lane at {key}")
    if height is not None and (type(height) is not int or height not in (720, 1080, 1440) or row.get("lane") != "game"):
        raise ValueError(f"Invalid simulated HUD at {key}")
    if (type(row["ms"]) not in (int, float) or not math.isfinite(row["ms"]) or row["ms"] < 0
            or type(row["expired"]) is not bool or row["ms"] >= 1200 and not row["expired"]):
        raise ValueError(f"Invalid timing or expiration flag at {key}")
    angle = row.get("headingError")
    if angle is not None and (type(angle) not in (float, int) or not 0 <= angle <= 180):
        raise ValueError(f"Invalid heading error at {key}")


def sequence_key(row, hud_height):
    key = row["Bvid"], row["Part"], row["Ms"], row["black"]
    if (not isinstance(key[0], str) or type(key[1]) is not int or type(key[2]) is not int
            or type(key[3]) is not bool):
        raise ValueError(f"Invalid sequence key: {key}")
    height = row.get("hudHeight")
    if height != hud_height or height is not None and type(height) is not int:
        raise ValueError(f"Sequence does not match the HUD mode at {key}")
    age = row.get("gameAgeMs")
    if (height is not None or age is not None) and (
            type(age) is not int or age < 0 or row["map"] and age > 500):
        raise ValueError(f"Invalid game sample age or stale position at {key}")
    check_observation(row, key)
    return key


def score_hud(catalog, results, height, accepted=None):
    # 原片按实际像素计，模拟画面按缩放后的像素计。从固定清单重算，忽略日志中的误差和 correct。
    age_limit = 500 if next(iter(results.values())).get("lane") == "game" else 1000
    samples = {f"{c['id']}/{f['ms']:07d}.png": (c, f) for c in catalog["clips"] for f in c["frames"]
               if f.get("expected")}
    hits = {k for k, (_, f) in samples.items() if has_fix(results[k]) and results[k]["map"] == f["expected"]}
    errors = {}
    for k in sorted(hits):
        clip, frame = samples[k]
        if not frame.get("world"):
            continue
        pos = results[k]["position"]
        if (type(frame.get("referenceScale")) not in (int, float) or not math.isfinite(frame["referenceScale"])
                or frame["referenceScale"] <= 0 or type(clip["height"]) is not int or clip["height"] <= 0):
            raise ValueError(f"Invalid HUD reference scale: {k}")
        distance = math.dist(frame["world"], (pos["X"], pos["Y"]))
        factor = height * .4 / clip["height"] if height else 1
        errors[k] = distance / frame["referenceScale"] * factor
    late = {k for k in hits if results[k]["ms"] > age_limit}
    outliers = {k: round(d, 2) for k, d in errors.items() if d > 8}
    if accepted is not None:
        accepted["position"] = errors.keys() - outliers.keys()
        accepted["freshPosition"] = accepted["position"] - late
    return dict(positives=len(samples), floorHits=len(hits), displayAgeMs=age_limit,
                withinDisplayAge=len(hits - late), late=sorted(late),
                referencePositions=sum(bool(f.get("world")) for _, f in samples.values()),
                scoredPositions=len(errors), withinEightPixels=len(errors) - len(outliers),
                withinEightPixelsAndDisplayAge=len(errors.keys() - outliers.keys() - late),
                medianPixels=percentile(errors.values(), .5), p95Pixels=percentile(errors.values()),
                maxPixels=round(max(errors.values()), 2) if errors else None, outliers=outliers)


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


def score_continuity(batch):
    # 按片源顺序计帧。新片段、换层、插黑及无标签时重新等首次确认，不能把它们算成跟踪中断。
    active = None
    waiting = gaps = lost = run = longest = 0
    for name, _, expected, observed, *_ in sorted(batch, key=lambda r: (r[0], r[1])):
        key = (name, expected)
        if not expected or key != active:
            active = None
            run = 0
        if not expected:
            continue
        if observed == expected:
            active = key
            run = 0
        elif active is None:
            waiting += 1
        else:
            if run == 0:
                gaps += 1
            run += 1
            lost += 1
            longest = max(longest, run)
    return dict(waitingFrames=waiting, gaps=gaps, lostFrames=lost, longestFrames=longest)


def score_sequences(path, clips, hud_height=None):
    frames = {}
    for clip in clips:
        if not (sequence := clip.get("sequence")):
            continue
        start = sequence["startMs"]
        times = range(start, sequence["endMs"] + 1, sequence["stepMs"])
        for t, digest in zip(times, sequence["pngSha256"], strict=True):
            labels = [r["expected"] for r in sequence.get("expectedRanges", []) if r["startMs"] <= t <= r["endMs"]]
            if len(labels) > 1:
                raise ValueError(f"Overlapping floor labels: {clip['id']} {t}")
            label = labels[0] if labels else None
            pose = sequence.get("referencePoses", {}).get(str(t))
            if "referencePoses" in sequence and label and (not pose or len(pose) != 3
                    or not all(type(x) in (int, float) and math.isfinite(x) for x in pose) or pose[2] <= 0):
                raise ValueError(f"Invalid reference pose: {clip['id']} {t}")
            for black in (False, True):
                key = (clip["bvid"], clip["part"], t, black)
                frames[key] = (clip["id"], "" if black and t == start + 1000 else label, digest,
                               pose, "referencePoses" in sequence, t - start)

    batches = defaultdict(list)
    scales = {clip["id"]: hud_height * .4 / clip["height"] for clip in clips} if hud_height else {}
    timed = None
    next_capture = {}
    for row in read_rows(path):
        key = sequence_key(row, hud_height)
        if key not in frames:
            raise ValueError(f"Unexpected or duplicate sample in {path}: {key}")
        name, expected, digest, pose, pinned, offset = frames.pop(key)
        if (pinned or row.get("Sha256") is not None) and row.get("Sha256") != digest:
            raise ValueError(f"Different sequence frame: {key}")
        has_age = row.get("gameAgeMs") is not None
        if timed is not None and has_age != timed:
            raise ValueError(f"Mixed timed and untimed sequences in {path}")
        timed = has_age
        if timed:
            stream = name, row["black"]
            stamp = row.get("sampleMs")
            if type(stamp) is not int or stamp < max(offset, next_capture.get(stream, 0)):
                raise ValueError(f"Invalid game sample time: {key}")
            next_capture[stream] = stamp + max(80, row["gameAgeMs"])
        if row.get("resized", False) is not False:
            raise ValueError(f"Unexpected window reset in a single clip: {key}")
        error = None
        if pose and expected and expected == row["map"]:
            error = math.dist(pose[:2], (row["position"]["X"], row["position"]["Y"])) / pose[2]
        mode = "insertedBlack" if row["black"] else "original"
        elapsed = row.get("visionMs")
        if elapsed is not None and (type(elapsed) not in (int, float) or not math.isfinite(elapsed) or elapsed < 0):
            raise ValueError(f"Invalid sequence duration: {key}")
        batches[mode].append((name, row["Ms"], expected, row["map"], row.get("state"), error,
                              row.get("sampleMs"), row.get("gameAgeMs"), elapsed))
    if frames or not batches:
        raise ValueError(f"Incomplete replay in {path}.")

    def summary(batch):
        missed = [r for r in batch if r[2] and not r[3]]
        result = dict(inputs=len(batch), outputs=sum(bool(r[3]) for r in batch),
                    positives=sum(bool(r[2]) for r in batch),
                    hits=sum(bool(r[2]) and r[2] == r[3] for r in batch),
                    negatives=sum(r[2] == "" for r in batch),
                    unscored=sum(r[2] is None for r in batch),
                    wrongFloor=sum(bool(r[2]) and bool(r[3]) and r[2] != r[3] for r in batch),
                    falseOutput=sum(r[2] == "" and bool(r[3]) for r in batch),
                    wrong=[r[:4] for r in batch if r[2] is not None and r[3] and r[2] != r[3]],
                    missed=[f"{r[0]}/{r[1]}" for r in missed],
                    missedStates=Counter(r[4] or "unknown" for r in missed))
        if result["positives"]:
            result["continuity"] = score_continuity(batch)
        # 保留旧版按原片像素计量的 positions。缩窗时另列实际显示尺寸，便于和冷定位比较。
        for field, factors in (("positions", {}), ("hudPositions", scales)):
            if field == "hudPositions" and not factors:
                continue
            errors = {f"{r[0]}/{r[1]}": r[5] * factors.get(r[0], 1) for r in batch if r[5] is not None}
            if errors:
                result[field] = dict(scored=len(errors), withinEightPixels=sum(d <= 8 for d in errors.values()),
                                     medianPixels=percentile(errors.values(), .5), p95Pixels=percentile(errors.values()),
                                     maxPixels=round(max(errors.values()), 2),
                                     outliers=[key for key, d in errors.items() if d > 8])

        # 首次交付包含两帧确认和等待。连续跟踪只计已标注、落在正确地图的地形位移帧。
        first, fixes, tracked = {}, {}, []
        for name, _, expected, observed, state, _, stamp, age, elapsed in batch:
            if not expected:
                continue
            if timed:
                first.setdefault(name, stamp)
                if observed == expected:
                    fixes.setdefault(name, stamp + age - first[name])
            if observed == expected and state == "terrain_tracked" and elapsed is not None:
                tracked.append(elapsed)
        if first:
            result["firstFix"] = dict(episodes=len(first), confirmed=len(fixes), missing=sorted(first.keys() - fixes.keys()),
                                      p50Ms=percentile(fixes.values(), .5), p95Ms=percentile(fixes.values()))
        if tracked:
            result["tracking"] = dict(frames=len(tracked), p50Ms=percentile(tracked, .5), p95Ms=percentile(tracked))
        return result

    report = {}
    for mode, batch in batches.items():
        episodes = defaultdict(list)
        for row in batch:
            episodes[row[0]].append(row)
        report[mode] = summary(batch)
        report[mode]["byEpisode"] = {name: summary(rows) for name, rows in episodes.items()}
    return report


def score_zoom(path, catalog):
    # 即使同一层前后两张图很像，也要锁定正确大小的新选区才能计作恢复。
    original = json.loads((FIXTURES / "map-corpus-v1.json").read_text(encoding="utf-8"))
    sources = [{f"{c['id']}/{f['ms']:07d}.png": (c["height"], f)
                for c in spec["clips"] for f in c["frames"]} for spec in (catalog, original)]
    rows = {}
    for row in read_rows(path):
        key = sequence_key(row, None)
        if key in rows or row.get("gameAgeMs") is not None or row.get("resized", False) is not False:
            raise ValueError(f"Duplicate or non-guide resize frame: {key}")
        rows[key] = row
    report = {}
    for black in (False, True):
        delays, failed = [], []
        wrong = 0
        for i, (small, large) in enumerate(catalog["zoomPairs"]):
            if sources[0][small][0] != sources[1][large][0]:
                raise ValueError("Zoom replays must preserve the video dimensions.")
            for part in (1, 2):
                first = None
                locked = error = False
                for ms in (0, 100, 200, 1000, *range(1100, 3000, 100)):
                    key = (f"resize-{i}", part, ms, black)
                    row = rows.pop(key, None)
                    expanded = (part == 1) == (ms >= 1100)
                    file = large if expanded else small
                    height, ref = sources[int(expanded)][file]
                    if (not row or type(row.get("sampleMs")) is not int or row["Ms"] != row["sampleMs"] or row["File"] != file
                            or row["Sha256"] != ref["pngSha256"] or not ref.get("expected")):
                        raise ValueError(f"Missing or different zoom frame: {key}")
                    width = row.get("regionWidth")
                    if row["map"] and (type(width) is not int or not 0 < width <= height):
                        raise ValueError(f"Missing zoom crop: {key}")
                    valid = (row["map"] == ref["expected"] and (width > height * .30) == expanded
                             and not (black and ms == 1000))
                    if row["map"] and (not valid or ms in (0, 1100)):
                        wrong += 1
                        error = True
                    if ms == 200:
                        locked = valid
                    if ms >= 1100 and valid and first is None:
                        first = ms - 1100
                if locked and valid and first is not None and not error:
                    delays.append(first)
                else:
                    failed.append(f"resize-{i}/{part}")
        report["insertedBlack" if black else "original"] = dict(
            recovered=len(delays), wrongFrames=wrong, failed=failed,
            firstFrameP50Ms=percentile(delays, .5), firstFrameP95Ms=percentile(delays))
    if rows or not catalog["zoomPairs"]:
        raise ValueError(f"Unexpected zoom samples in {path}")
    return report


def teleport_pairs(catalog, moving=False):
    probes = catalog["teleportProbes"]
    if moving:
        probes = catalog.get("movingTeleportProbes", probes)
        if set(catalog["teleportMotion"]) != set(probes):
            raise ValueError("Motion samples must cover each pinned teleport location.")
    frames = {f"{c['id']}/{f['ms']:07d}.png": (c, f) for c in catalog["clips"] for f in c["frames"]}
    if len(probes) < 2 or len(set(probes)) != len(probes):
        raise ValueError("Invalid teleport probe list.")
    samples = []
    for file in probes:
        clip, f = frames[file]
        if not f.get("expected") or len(f["world"]) != 2 or not 0 < f["referenceScale"] <= 16:
            raise ValueError(f"Missing teleport reference for {file}")
        sample = dict(file=file, layer=f["expected"], world=f["world"], scale=f["referenceScale"],
                      size=(clip["width"], clip["height"]), sha256=f["pngSha256"])
        if moving:
            motion = {0: dict(terrainShift=[0, 0], pngSha256=f["pngSha256"])}
            for dt in (100, 200, 300, 1000):
                step = catalog["teleportMotion"][file][str(dt)]
                shift = step["terrainShift"]
                if len(shift) != 2 or not all(type(x) in (int, float) and math.isfinite(x) for x in shift):
                    raise ValueError(f"Invalid terrain displacement for {file} at {dt}")
                motion[dt] = step
            if len({item["pngSha256"] for item in motion.values()}) != len(motion):
                raise ValueError(f"Repeated motion frame for {file}")
            sample["motion"] = motion
        samples.append(sample)
    return [dict(a=a, b=b) for a, b in itertools.combinations(samples, 2)]


def score_switches(path, pairs, prefix="switch", hud_height=None):
    # 直接用固定的层号和回放时钟评分，旧版回放没有 expected 字段也可复算。
    rows = {}
    for row in read_rows(path):
        key = sequence_key(row, hud_height)
        if key in rows:
            raise ValueError(f"Duplicate switch sample: {key}")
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
                resize = timed and hud_height is None and pair[source].get("size") != pair[target].get("size")
                for ms in times:
                    sample = (route, part, ms, black)
                    row = rows.pop(sample, None)
                    if row is None:
                        raise ValueError(f"Missing switch sample in {path}: {sample}")
                    if timed:
                        age, stamp = row.get("gameAgeMs"), row.get("sampleMs")
                        if type(age) is not int or type(stamp) is not int or stamp < max(next_sample, ms):
                            raise ValueError(f"Invalid game sample time or stale position: {sample}")
                        next_sample = stamp + max(80, age)
                        ages.append(age)
                        if ms == 1100:
                            target_start = stamp
                    destination = pair[source if ms <= 1000 else target]
                    # 老版本没有 resized 字段，只有确实应当重置的跨分辨率落点必须显式报告。
                    reset = row.get("resized", False)
                    if type(reset) is not bool or reset != (resize and ms == 1100):
                        raise ValueError(f"Unexpected window reset: {sample}")
                    if not moving and destination.get("sha256") and row.get("Sha256") != destination["sha256"]:
                        raise ValueError(f"Different teleport frame: {sample}")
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
                if resize:
                    results["resizedRoutes"] = results.get("resizedRoutes", 0) + 1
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
    dual = parser.add_mutually_exclusive_group()
    dual.add_argument("--dual", type=Path, nargs="+", help="Paired reference sample runs")
    dual.add_argument("--dual-all", type=Path, nargs="+", help="Paired runs of the complete video manifest")
    parser.add_argument("--sequences", type=Path, help="Check original and black-frame continuous replay JSONL")
    parser.add_argument("--zoom", type=Path, help="Check guide transitions between native and magnified minimaps")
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
        if len({(r.get("hudHeight"), r.get("lane", "guide")) for r in rows}) != 1:
            raise ValueError(f"Mixed or missing replay lanes or HUD heights in {path}")
        if args.probes == "insets":
            index = {f"{r['Group']}:{r['Split']}": r for r in rows}
        else:
            index = {r["File"]: r for r in rows}
        if len(rows) != len(index) or index.keys() != truth.keys():
            raise ValueError(f"{path} must contain each pinned still exactly once.")
        return index

    current = replay(args.single)
    height = next(iter(current.values())).get("hudHeight")
    if height and (args.probes == "insets" or args.overlap or args.overlap_replay or args.zoom):
        raise ValueError("Inset probes, overlap and zoom use separate replays with their own image scales.")
    versions = {}
    if args.compare:
        versions["baseline"] = replay(args.compare)
        baseline_row = next(iter(versions["baseline"].values()))
        if baseline_row.get("hudHeight") != height:
            raise ValueError("Replay and baseline must use the same simulated HUD height or both use original frames.")
    elif not height and args.manifest.name == "map-corpus-v1.json":
        frozen = json.loads((FIXTURES / "map-corpus-v1-baseline.json").read_text(encoding="utf-8"))["frames"]
        if frozen.keys() != truth.keys():
            raise ValueError("The frozen baseline does not match the manifest.")
        versions["baseline"] = frozen
    versions["current"] = current
    report = {name: {version: summarize(keys, truth, data) for version, data in versions.items()}
              for name, keys in splits.items()}
    if len(splits) > 1:
        report["overall"] = {version: summarize(truth, truth, data) for version, data in versions.items()}
    if args.compare:
        # 支持已有的同一原片攻略入口与游戏入口对照，单个日志内不能混用。
        report["lanes"] = {name: next(iter(data.values())).get("lane", "guide") for name, data in versions.items()}
    if height:
        report["hudHeight"] = height
    summary_key = "hud" if height else next(
        (name for split, name in (("native", "nativeHud"), ("transfer", "transferHud"),
                                  ("independent", "independentHud")) if split in splits), None)
    if not args.probes and (summary_key or args.compare):
        # 总命中数相同也可能有逐帧退化。落点精度和机器负载影响的图龄分开比较。
        accepted = {name: {} for name in versions}
        report[summary_key or "originalHud"] = {
            name: score_hud(catalog, data, height, accepted[name]) for name, data in versions.items()}
        if args.compare:
            for field in ("position", "freshPosition"):
                report[field + "Regressions"] = sorted(accepted["baseline"][field] - accepted["current"][field])
    if args.sequences:
        report["sequences"] = score_sequences(args.sequences, catalog["clips"], height)
    if args.zoom:
        report["zoom"] = score_zoom(args.zoom, catalog)
    if args.switches:
        report["switches"] = score_switches(args.switches, catalog["switchProbes"], hud_height=height)
    if args.teleports:
        report["teleports"] = score_switches(args.teleports, teleport_pairs(catalog), "teleport", height)
    if args.moving_teleports:
        report["movingTeleports"] = score_switches(args.moving_teleports, teleport_pairs(catalog, moving=True), "moving", height)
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
        if args.compare:
            report["changedUnscoredOutputs"] = {
                k: [baseline[k]["map"], current[k]["map"]] for k in truth
                if truth[k] is None and current[k]["map"] != baseline[k]["map"]}
    for field in ("worldPixelError", "headingError"):
        values = [current[k][field] for k in now_right if current[k].get(field) is not None]
        report[field] = dict(count=len(values), median=percentile(values, .5), p95=percentile(values))
    if not args.probes:
        annotated = {f"{clip['id']}/{f['ms']:07d}.png" for clip in catalog["clips"]
                     for f in clip["frames"] if f.get("heading") is not None and f.get("expected")}
        if annotated:
            # 方向须同时有位置、可信箭身和独立标注。缺失的方向不能当作零误差。
            measured = {k for k in annotated & now_right if current[k].get("headingError") is not None}
            accurate = {k for k in measured if current[k]["headingError"] <= 15}
            report["headingError"].update(annotated=len(annotated), measured=len(measured),
                                           within15Degrees=len(accurate))
            if args.compare:
                old_accurate = {k for k in annotated & was_right if baseline[k].get("headingError") is not None
                                and baseline[k]["headingError"] <= 15}
                report["headingError"]["regressions"] = sorted(old_accurate - accurate)
    if args.dual or args.dual_all:
        if args.probes:
            raise ValueError("Use a video manifest for dual-lane runs.")
        if args.dual_all:
            keys = list(truth)
        else:
            reference = splits.get("reference") or list(truth)
            count = min(36, len(reference))
            keys = [reference[i * len(reference) // count] for i in range(count)]
        lanes = defaultdict(list)
        for path in args.dual or args.dual_all:
            pair = read_rows(path)
            if len(pair) != 2 * len(keys):
                raise ValueError(f"Unexpected number of samples in {path}")
            for row in pair:
                check_still(row)
                if row.get("hudHeight") != (height if row["lane"] == "game" else None):
                    raise ValueError(f"Dual replay does not match the single-lane HUD height in {path}")
            for lane in ("guide", "game"):
                batch = [r for r in pair if r["lane"] == lane]
                if [r["File"] for r in batch] != keys:
                    raise ValueError(f"Incomplete or reordered {lane} run in {path}")
                lanes[lane].extend(batch)
        report["dual"] = {}
        for lane, batch in lanes.items():
            positives = [r for r in batch if truth[r["File"]]]
            valid = [r for r in positives if has_fix(r) and r["map"] == truth[r["File"]]]
            # 保留合并分布，同时给出每一轮的尾部延迟，不能将合并 P95 当作三轮 P95 的中位数。
            rounds = [percentile(r["ms"] for r in batch[start:start + len(keys)])
                      for start in range(0, len(batch), len(keys))]
            report["dual"][lane] = dict(
                inputs=len(batch), positives=len(positives), roundP95Ms=rounds,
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
