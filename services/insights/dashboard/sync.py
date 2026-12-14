"""Refresh public repository statistics outside the private Docker network."""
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
traffic["releases"] = [{"tag": r["tag_name"], "date": r["published_at"][:10]}
                       for r in releases if r.get("published_at")]
tmp = cache / "github.tmp"
tmp.write_text(json.dumps(traffic), encoding="utf-8")
os.replace(tmp, cache / "github.json")
