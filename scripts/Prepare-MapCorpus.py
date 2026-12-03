"""Recreate GuideMate's versioned Bilibili video-frame corpus using ffmpeg."""
import argparse
import concurrent.futures
import hashlib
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
    frames = list(clip["frames"])
    sequence = clip.get("sequence")
    if sequence:
        times = range(sequence["startMs"], sequence["endMs"] + 1, sequence["stepMs"])
        frames += [dict(ms=t, sequence=True, pngSha256=h) for t, h in zip(times, sequence["pngSha256"], strict=True)]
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


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--media", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--fetch", action="store_true", help="Download hash-checked public source videos")
    args = parser.parse_args()
    args.media.mkdir(parents=True, exist_ok=True)
    args.output.mkdir(parents=True, exist_ok=True)
    spec = json.loads(MANIFEST.read_text(encoding="utf-8"))
    with concurrent.futures.ThreadPoolExecutor(3) as pool:
        batches = list(pool.map(lambda clip: prepare(clip, args.media, args.output, args.fetch), spec["clips"]))
    rows = [row for batch in batches for row in batch]
    stills = [r for r in rows if not r.get("sequence")]
    reference = [r for r in stills if r["split"] == "reference"]
    # 同顺序的 36 个分层采样点，每轮分别报告两路尾延迟。
    paired = [reference[i * len(reference) // 36] for i in range(36)]
    cases = [dict(name=case["name"], steps=[dict(step, file=f"{case['clip']}/{step['ms']:07d}.png")
                                             for step in case["steps"]]) for case in spec["freshnessCases"]]
    for name, data in [("freshness", cases), ("frames", stills), ("challenge", [r for r in stills if r["split"] == "challenge"]), ("diagnose", [r for r in stills if "hud" in r]), ("dual", paired),
                       ("sequences", [r for r in rows if r.get("sequence")])]:
        (args.output / (name + ".json")).write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"{name}: {len(data)}")


if __name__ == "__main__":
    main()
