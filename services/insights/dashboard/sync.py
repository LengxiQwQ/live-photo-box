"""Refresh public repository statistics outside the private Docker network."""
import datetime as dt
import json
import os
from pathlib import Path
from urllib.request import urlopen, Request

cache = Path(__file__).resolve().parent / "cache"
repo = "LengxiQwQ/live-photo-box"


def fetch(url):
    with urlopen(Request(url, headers={"User-Agent": "LivePhotoBox-dashboard"}), timeout=30) as response:
        return json.load(response)


traffic = fetch(f"https://raw.githubusercontent.com/{repo}/master/insights/traffic.json")
releases = fetch(f"https://api.github.com/repos/{repo}/releases?per_page=100")
if not isinstance(traffic["views"], dict) or not isinstance(releases, list):
    raise ValueError("Invalid response")

traffic["releases"] = [
    {"tag": r["tag_name"], "date": r["published_at"][:10]}
    for r in releases
    if r.get("published_at")
]

now_iso = dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
today_utc = now_iso[:10]
by_release = {}
grand_total = 0
for r in releases:
    tag = r.get("tag_name")
    if not tag:
        continue
    assets_map = {}
    rel_total = 0
    for asset in r.get("assets") or []:
        name = asset.get("name")
        count = int(asset.get("download_count") or 0)
        if name:
            assets_map[name] = count
            rel_total += count
    by_release[tag] = {"total": rel_total, "assets": assets_map}
    grand_total += rel_total

snapshot = {"fetched_at": now_iso, "total": grand_total, "by_release": by_release}
cache.mkdir(parents=True, exist_ok=True)
target = cache / "github.json"
snapshots = []
if target.exists():
    try:
        prev = json.loads(target.read_text(encoding="utf-8"))
        if isinstance(prev.get("release_downloads_snapshots"), list):
            snapshots = prev["release_downloads_snapshots"]
    except Exception:
        snapshots = []

if snapshots and str(snapshots[-1].get("fetched_at", ""))[:10] == today_utc:
    snapshots[-1] = snapshot
else:
    snapshots.append(snapshot)

traffic["release_downloads"] = snapshot
traffic["release_downloads_snapshots"] = snapshots

tmp = cache / "github.tmp"
tmp.write_text(json.dumps(traffic), encoding="utf-8")
os.replace(tmp, target)
