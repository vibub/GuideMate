"""Recreate GuideMate's versioned Bilibili video-frame corpus using ffmpeg."""
import argparse
import concurrent.futures
import hashlib
import itertools
import json
import shutil
import subprocess
import tempfile
import urllib.request
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "tests/GuideMate.Vision.Specs/Fixtures/map-corpus-v1.json"


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def public_video(clip, media):
    destination = media / (clip["id"] + ".mp4")
    if destination.is_file() and digest(destination) == clip["sha256"]:
        return destination
    ref = f"https://www.bilibili.com/video/{clip['bvid']}/?p={clip['part']}"
    headers = {"Referer": ref, "User-Agent": "Mozilla/5.0", "Accept-Encoding": "identity"}

    def request(url):
        return urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=60)

    def api(path):
        with request("https://api.bilibili.com" + path) as stream:
            result = json.load(stream)
        if result["code"] != 0:
            raise RuntimeError(f"{ref}: {result['message']}")
        return result["data"]

    info = api("/x/web-interface/view?bvid=" + clip["bvid"])
    if info["owner"]["mid"] != clip["uploaderId"]:
        raise ValueError(f"Unexpected uploader for {ref}")
    cid = info["pages"][clip["part"] - 1]["cid"]
    if cid != clip["cid"]:
        raise ValueError(f"Episode changed for {ref}")
    for options in ("qn=80&fnval=1&fnver=0&platform=html5&high_quality=1", "qn=80&fnval=0&fnver=0&fourk=0"):
        data = api(f"/x/player/playurl?bvid={clip['bvid']}&cid={cid}&{options}")
        if len(data.get("durl", [])) != 1:
            continue
        with tempfile.NamedTemporaryFile(dir=media, delete=False) as stream:
            pending = Path(stream.name)
        try:
            with request(data["durl"][0]["url"]) as body, pending.open("wb") as stream:
                shutil.copyfileobj(body, stream)
            if digest(pending) == clip["sha256"]:
                pending.replace(destination)
                return destination
        finally:
            pending.unlink(missing_ok=True)
    raise ValueError(f"Public encoding changed for {ref}. Supply the pinned original in {destination}.")


def prepare(clip, media, output, fetch):
    src = media / (clip["id"] + ".mp4")
    if fetch:
        src = public_video(clip, media)
    elif not src.is_file() or digest(src) != clip["sha256"]:
        raise ValueError(f"Missing or different original: {src}")
    entries = []
    frames = list(clip["frames"]) + [dict(frame, checkOnly=True) for frame in clip.get("followUps", [])]
    sequence = clip.get("sequence")
    if sequence:
        times = range(sequence["startMs"], sequence["endMs"] + 1, sequence["stepMs"])
        for t, h in zip(times, sequence["pngSha256"], strict=True):
            # 只核对已确认的画面区间，切层淡入淡出期间不推断标签。
            truth = [r["expected"] for r in sequence.get("expectedRanges", []) if r["startMs"] <= t <= r["endMs"]]
            if len(truth) > 1:
                raise ValueError(f"Overlapping floor labels: {clip['id']} {t}")
            frames.append(dict(ms=t, sequence=True, pngSha256=h, expected=truth[0] if truth else None))
    for frame in frames:
        relative = Path(clip["id"]) / f"{frame['ms']:07d}.png"
        path = output / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        if path.is_file() and frame.get("pngSha256") == digest(path):
            entries.append(dict(frame, file=relative.as_posix(), group=clip["region"], split=clip["split"],
                                bvid=clip["bvid"], part=clip["part"], sha256=frame["pngSha256"]))
            continue
        # A partially written frame never becomes part of an accepted corpus.
        with tempfile.NamedTemporaryFile(dir=path.parent, suffix=".png", delete=False) as f:
            pending = Path(f.name)
        try:
            subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-threads", "1", "-ss",
                            f"{frame['ms'] / 1000:.3f}", "-i", str(src), "-an", "-sn", "-frames:v", "1",
                            "-threads", "1", "-y", str(pending)], check=True)
            if pending.stat().st_size < 32:
                raise ValueError(f"No decoded frame at {clip['id']} {frame['ms']}")
            if frame.get("pngSha256") and digest(pending) != frame["pngSha256"]:
                raise ValueError(f"Decoded pixels/PNG differ for {relative}. Check the pinned ffmpeg version.")
            pending.replace(path)
        finally:
            pending.unlink(missing_ok=True)
        entries.append(dict(frame, file=relative.as_posix(), group=clip["region"], split=clip["split"],
                            bvid=clip["bvid"], part=clip["part"], sha256=digest(path)))
    return entries


def add_zoom_targets(spec):
    # 原尺寸时刻在本版，剪辑放大的时刻复用 v1。两组必须来自同一批原片。
    targets = {large for small, large in spec["zoomPairs"]}
    clips = {c["id"]: c for c in spec["clips"]}
    for source in json.loads(MANIFEST.read_text(encoding="utf-8"))["clips"]:
        for frame in source["frames"]:
            file = f"{source['id']}/{frame['ms']:07d}.png"
            if file not in targets:
                continue
            clip = clips[source["id"]]
            if clip["sha256"] != source["sha256"] or not frame.get("expected"):
                raise ValueError(f"Invalid magnified clip: {file}")
            clip.setdefault("followUps", []).append(frame)
            targets.remove(file)
    if targets:
        raise ValueError(f"Missing magnified frames: {targets}")


def motion_clips(spec):
    # 本组只需每个落点的五张原片。允许把它们生成在独立目录，避免再复制完整语料。
    motion = spec["teleportMotion"]
    # 部分原片在静帧后立即打开菜单或放大地图，移动回放只选比例保持稳定的片段。
    if set(motion) != set(spec.get("movingTeleportProbes", spec["teleportProbes"])):
        raise ValueError("Motion samples must cover each pinned teleport location.")
    for clip in spec["clips"]:
        frames = []
        for frame in clip["frames"]:
            file = f"{clip['id']}/{frame['ms']:07d}.png"
            if file not in motion:
                continue
            frames.append(frame)
            for dt in (100, 200, 300, 1000):
                frames.append(dict(ms=frame["ms"] + dt, pngSha256=motion[file][str(dt)]["pngSha256"]))
        if frames:
            yield dict(clip, frames=frames, sequence=None, followUps=[])


def teleport_frames(probes, hashes, moving=False):
    # 输入只携带图片、摘要和送帧时间。评分单独从原片清单读取地图及位置。
    if len(probes) < 2 or len(set(probes)) != len(probes):
        raise ValueError("Teleport probes must contain distinct source images.")
    times = (0, 100, 1000, 1100, 1200, 1300, 1400)
    if moving:
        times += (2100,)
    for i, (a, b) in enumerate(itertools.combinations(probes, 2)):
        for part, (start, end) in enumerate(((a, b), (b, a)), 1):
            for ms in times:
                file = start if ms <= 1000 else end
                if moving:
                    clip, filename = file.split("/")
                    offset = ms if ms <= 1000 else ms - 1100
                    file = f"{clip}/{int(Path(filename).stem) + offset:07d}.png"
                prefix = "moving" if moving else "teleport"
                yield dict(file=file, sha256=hashes[file], bvid=f"{prefix}-{i}", part=part, ms=ms)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--media", type=Path, nargs="+", required=True,
                        help="Search local video folders in order. Download missing clips to the first folder.")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--manifest", type=Path, default=MANIFEST)
    parser.add_argument("--fetch", action="store_true", help="Download hash-checked public source videos")
    parser.add_argument("--moving-teleports", action="store_true", help="Prepare just the time-varying teleport replay")
    args = parser.parse_args()
    args.media[0].mkdir(parents=True, exist_ok=True)
    args.output.mkdir(parents=True, exist_ok=True)
    spec = json.loads(args.manifest.read_text(encoding="utf-8"))
    def prepare_clip(clip):
        # 跨清单留验复用原片，无需把各版的媒体复制到同一个文件夹。
        first = args.media[0]
        if not (first / (clip["id"] + ".mp4")).exists():
            for media in args.media[1:]:
                if (media / (clip["id"] + ".mp4")).is_file():
                    return prepare(clip, media, args.output, False)
        return prepare(clip, first, args.output, args.fetch)

    if "zoomPairs" in spec and not args.moving_teleports:
        add_zoom_targets(spec)
    clips = motion_clips(spec) if args.moving_teleports else spec["clips"]
    with concurrent.futures.ThreadPoolExecutor(3) as pool:
        batches = list(pool.map(prepare_clip, clips))
    rows = [row for batch in batches for row in batch]
    hashes = {row["file"]: row["sha256"] for row in rows}
    if args.moving_teleports:
        probes = spec.get("movingTeleportProbes", spec["teleportProbes"])
        routes = list(teleport_frames(probes, hashes, moving=True))
        (args.output / "teleports-moving.json").write_text(json.dumps(routes, indent=2), encoding="utf-8")
        print(f"moving teleports: {len(routes)} from {len(hashes)} original frames")
        return
    stills = [r for r in rows if not r.get("sequence") and not r.get("checkOnly")]
    reference = [r for r in stills if r["split"] == "reference"] or stills
    # 同顺序的 36 个分层采样点，每轮分别报告两路尾延迟。
    count = min(36, len(reference))
    paired = [reference[i * len(reference) // count] for i in range(count)]
    # 拼接传送场景时，回放时钟与原片时间分开，不能把跨分集的剪接当成自然移动。
    cases = []
    if "zoomPairs" in spec:
        routes = []
        for i, pair in enumerate(spec["zoomPairs"]):
            for part, (start, target) in enumerate((pair, pair[::-1]), 1):
                for ms in (0, 100, 200, 1000, *range(1100, 3000, 100)):
                    file = start if ms <= 1000 else target
                    routes.append(dict(file=file, sha256=hashes[file], bvid=f"resize-{i}", part=part, ms=ms))
        (args.output / "zoom.json").write_text(json.dumps(routes, indent=2), encoding="utf-8")
        print(f"zoom: {len(routes)}")
    if "teleportProbes" in spec:
        routes = list(teleport_frames(spec["teleportProbes"], hashes))
        (args.output / "teleports.json").write_text(json.dumps(routes, indent=2), encoding="utf-8")
        print(f"teleports: {len(routes)}")
    probes = spec.get("overlapProbes", [])
    if probes:
        overlap = [dict(probe, sha256=hashes[probe["file"]]) for probe in probes]
        # 固定框沿用独立图块标注的原片范围。自动裁切的变化不能改变手动配准的输入。
        probe_files = {p["file"] for p in probes}
        if "overlapHud" in spec:
            for frame in stills:
                if frame["file"] in probe_files:
                    frame["overlapHud"] = spec["overlapHud"]
        (args.output / "overlap.json").write_text(json.dumps(overlap, indent=2), encoding="utf-8")
        print(f"overlap: {len(overlap)}")
    for case in spec.get("freshnessCases", []):
        steps = []
        for step in case["steps"]:
            clip = step.get("clip") or case["clip"]
            file = f"{clip}/{step.get('sampleMs', step['ms']):07d}.png"
            steps.append(dict(step, file=file, sha256=hashes[file]))
        cases.append(dict(name=case["name"], steps=steps))
    for name, data in [("freshness", cases), ("frames", stills), ("challenge", [r for r in stills if r["split"] == "challenge"]), ("diagnose", [r for r in stills if "hud" in r]), ("dual", paired),
                       ("sequences", [r for r in rows if r.get("sequence")])]:
        (args.output / (name + ".json")).write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"{name}: {len(data)}")


if __name__ == "__main__":
    main()
