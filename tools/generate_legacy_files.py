#!/usr/bin/env python3
"""Generate package.json legacyFiles from the Booth unitypackage layout.

Single source of truth: tools/unitypackage_layout.json + the VPM package folder, through
build_unitypackage.collect(). Everything the Booth unitypackage puts under Assets/ is
covered, so moving to VCC/ALCOM cleans it up:

  legacyFiles: every file the unitypackage ships, with its GUID, so copies that were
      moved out of the folder are found as well. Files listed in layout "legacyExtras"
      (removed from the current package but still in older Booth builds, e.g.
      AudioOutputTunnel, Animations, and the old Udon Graph) are always included.
      With --old, files that only exist in an older unitypackage are added too.
      The Assets folder itself is not listed as legacyFolders, so files the user put
      inside it are left in place.

Examples:
  python3 tools/generate_legacy_files.py                 # print JSON
  python3 tools/generate_legacy_files.py --write         # update package.json in place
  python3 tools/generate_legacy_files.py --old TopazPlayer_3.3.1.unitypackage --write
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build_unitypackage as bu  # noqa: E402


def win(p: str) -> str:
    return p.replace("/", "\\")


def generate(old: list[Path]) -> dict:
    layout = bu.load_layout()
    entries = bu.collect(layout, "assets")
    files: dict[str, str] = {}
    for e in entries:
        if e.asset is not None:
            files[win(e.pathname)] = e.guid
    for path, guid in layout.get("legacyExtras", {}).items():
        wp = win(path)
        if wp not in files:
            files[wp] = guid.lower()
    for o in old:
        for g, v in bu.read_unitypackage(o).items():
            if v["asset"] is not None and win(v["path"]) not in files:
                files[win(v["path"])] = g
    return dict(sorted(files.items(), key=lambda kv: kv[0].lower()))


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--old", type=Path, action="append", default=[], help="older Booth unitypackage(s)")
    ap.add_argument("--write", action="store_true", help="rewrite package.json legacyFiles (does not write legacyFolders)")
    a = ap.parse_args()
    files = generate(a.old)
    if a.write:
        pj_path = bu.REPO / "Packages" / bu.load_layout()["package"] / "package.json"
        pj = json.loads(pj_path.read_text(encoding="utf-8"))
        out = {}
        for k, v in pj.items():
            if k == "legacyFolders":
                continue
            if k == "legacyFiles":
                out["legacyFiles"] = files
            else:
                out[k] = v
        if "legacyFiles" not in out:
            out["legacyFiles"] = files
        pj_path.write_text(json.dumps(out, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"updated {pj_path}", file=sys.stderr)
    else:
        sys.stdout.write(json.dumps({"legacyFiles": files}, indent=2, ensure_ascii=False) + "\n")
    print(f"# {len(files)} files", file=sys.stderr)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
