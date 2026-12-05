#!/usr/bin/env python3
"""Build the .unitypackage (Booth and GitHub Release) and the VPM zip from Packages/<name>.

Layout (decided 2026-11-30, same approach as lilToon 1.7.3): the files and GUIDs are
the VPM package's, but every path is mapped back to the 3.3.1 Assets layout, so an
existing 3.3.1 project updates by a plain overwrite import, and moving to VCC is left
to package.json legacyFiles. The mapping lives in
tools/unitypackage_layout.json:

  Packages/chat.topaz.player/<f>            -> Assets/TopazChat Player VRCSDK3/<f>
  Packages/chat.topaz.player/Runtime/<f>    -> Assets/TopazChat Player VRCSDK3/<f>
  Packages/chat.topaz.player/Runtime (dir)  -> Assets/TopazChat Player VRCSDK3 (dir),
                                               written with the 3.3.1 root folder GUID

Format: gzip'd tar, one directory per GUID holding asset / asset.meta / pathname
(same as Unity's exporter and pCYSl5EDgo/create-unitypackage).

Examples:
  python3 tools/build_unitypackage.py -o TopazPlayer_3.4.0.unitypackage \
      --zip chat.topaz.player-3.4.0.zip --verify \
      --old TopazPlayer_3.3.1.unitypackage
  python3 tools/build_unitypackage.py --layout vpm -o vpm-layout.unitypackage
  python3 tools/build_unitypackage.py --list some.unitypackage
"""
from __future__ import annotations

import argparse
import gzip
import io
import json
import re
import os
import tarfile
import zipfile
from dataclasses import dataclass
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
LAYOUT_FILE = Path(__file__).resolve().parent / "unitypackage_layout.json"
GUID_RE = re.compile(r"^guid:\s*([0-9a-fA-F]{32})\s*$", re.M)
FOLDER_META = (
    "fileFormatVersion: 2\nguid: {guid}\nfolderAsset: yes\nDefaultImporter:\n"
    "  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n"
)


@dataclass
class Entry:
    guid: str
    pathname: str          # path inside the unitypackage
    src_rel: str           # path relative to the VPM package folder ("" for none)
    asset: bytes | None    # None for folders
    meta: bytes


def load_layout() -> dict:
    return json.loads(LAYOUT_FILE.read_text(encoding="utf-8"))


def map_path(rel: str, layout: dict, mode: str) -> tuple[str, bool]:
    """Return (pathname, is_flattened_root) for a path relative to the package folder."""
    if mode == "vpm":
        return f"Packages/{layout['package']}/{rel}", False
    root = layout["assetsRoot"]
    for flat in layout.get("flatten", []):
        if rel == flat:
            return root, True
        if rel.startswith(flat + "/"):
            return f"{root}/{rel[len(flat) + 1:]}", False
    return f"{root}/{rel}", False


def collect(layout: dict, mode: str = "assets", repo: Path = REPO) -> list[Entry]:
    pkg_dir = repo / "Packages" / layout["package"]
    entries: list[Entry] = []
    by_guid: dict[str, str] = {}
    by_path: dict[str, str] = {}
    for f in sorted(pkg_dir.rglob("*")):
        if not f.name.endswith(".meta") and not Path(str(f) + ".meta").exists():
            raise SystemExit(f"missing .meta for {f.relative_to(repo)}")
    for meta in sorted(pkg_dir.rglob("*.meta")):
        target = meta.with_suffix("")
        if not target.exists():
            raise SystemExit(f"orphan .meta (no asset): {meta}")
        rel = target.relative_to(pkg_dir).as_posix()
        meta_bytes = meta.read_bytes()
        m = GUID_RE.search(meta_bytes.decode("utf-8", "replace"))
        if not m:
            raise SystemExit(f"no guid in {meta}")
        guid = m.group(1).lower()
        pathname, is_root = map_path(rel, layout, mode)
        if is_root:
            # the flattened folder becomes the Assets root: keep the 3.3.1 root GUID
            guid = layout["assetsRootGuid"].lower()
            meta_bytes = FOLDER_META.format(guid=guid).encode("utf-8")
        for key, table, val in ((guid, by_guid, pathname), (pathname, by_path, rel)):
            if key in table:
                raise SystemExit(f"collision on {key}: {table[key]} / {val}")
            table[key] = val
        entries.append(Entry(guid, pathname, rel,
                             target.read_bytes() if target.is_file() else None, meta_bytes))
    if mode == "assets" and layout["assetsRoot"] not in by_path:
        g = layout["assetsRootGuid"].lower()
        entries.append(Entry(g, layout["assetsRoot"], "", None, FOLDER_META.format(guid=g).encode()))
    return entries


def source_date() -> int:
    """Timestamp written into the archives. Fixed (or SOURCE_DATE_EPOCH) so that the same
    package files always give byte-identical output, whichever commit or machine builds it."""
    try:
        return int(os.environ.get("SOURCE_DATE_EPOCH", "0"))
    except ValueError:
        return 0


def _add(tar: tarfile.TarFile, name: str, data: bytes, mtime: int) -> None:
    ti = tarfile.TarInfo(name)
    ti.size, ti.mtime, ti.mode = len(data), mtime, 0o644
    tar.addfile(ti, io.BytesIO(data))


def write_unitypackage(entries: list[Entry], out: Path, mtime: int) -> None:
    raw = io.BytesIO()
    with tarfile.open(fileobj=raw, mode="w", format=tarfile.GNU_FORMAT) as tar:
        for e in sorted(entries, key=lambda e: e.guid):
            d = tarfile.TarInfo(e.guid)
            d.type, d.mode, d.mtime = tarfile.DIRTYPE, 0o755, mtime
            tar.addfile(d)
            if e.asset is not None:
                _add(tar, f"{e.guid}/asset", e.asset, mtime)
            _add(tar, f"{e.guid}/asset.meta", e.meta, mtime)
            _add(tar, f"{e.guid}/pathname", e.pathname.encode("utf-8"), mtime)
    out.parent.mkdir(parents=True, exist_ok=True)
    with open(out, "wb") as f, gzip.GzipFile(filename="", mode="wb", fileobj=f, mtime=mtime) as gz:
        gz.write(raw.getvalue())


def build_zip(pkg_dir: Path, out: Path) -> None:
    """The VPM zip: every file and folder of Packages/<name> (like `zip -r out.zip .` run there),
    with fixed timestamps and permissions so the output is reproducible."""
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
        for f in sorted(pkg_dir.rglob("*")):
            name = f.relative_to(pkg_dir).as_posix() + ("/" if f.is_dir() else "")
            info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            if f.is_dir():
                info.external_attr = (0o40755 << 16) | 0x10
                z.writestr(info, b"")
            else:
                info.external_attr = 0o100644 << 16
                info.compress_type = zipfile.ZIP_DEFLATED
                z.writestr(info, f.read_bytes())


def read_unitypackage(path: Path) -> dict[str, dict]:
    raw: dict[str, dict] = {}
    with tarfile.open(path, "r:gz") as tar:
        for m in tar.getmembers():
            parts = m.name.strip("./").split("/")
            if len(parts) == 2 and m.isfile():
                raw.setdefault(parts[0], {})[parts[1]] = tar.extractfile(m).read()
    out = {}
    for guid, e in raw.items():
        if "pathname" in e:
            out[guid.lower()] = {"path": e["pathname"].decode("utf-8").splitlines()[0].strip(),
                                 "asset": e.get("asset"), "meta": e.get("asset.meta")}
    return out


def verify(up_path: Path, entries: list[Entry], zip_path: Path | None, old: Path | None,
           layout: dict, mode: str) -> bool:
    ok = True
    up = read_unitypackage(up_path)
    prefix = layout["assetsRoot"] if mode == "assets" else f"Packages/{layout['package']}"
    bad = [v["path"] for v in up.values() if not (v["path"] == prefix or v["path"].startswith(prefix + "/"))]
    print(("NG: outside " + prefix + ": " + repr(bad[:5])) if bad else
          f"OK: all {len(up)} pathnames are {prefix} or under it")
    ok &= not bad
    for g, v in up.items():
        m = GUID_RE.search((v["meta"] or b"").decode("utf-8", "replace"))
        if not m or m.group(1).lower() != g:
            ok = False
            print("NG: guid mismatch", g, v["path"])
    if zip_path:
        with zipfile.ZipFile(zip_path) as z:
            zf = {n: z.read(n) for n in z.namelist() if not n.endswith("/")}
        upf: dict[str, bytes] = {}
        for e in entries:
            if not e.src_rel:
                continue
            if e.asset is not None:
                upf[e.src_rel] = up[e.guid]["asset"]
            if e.pathname != layout["assetsRoot"]:      # root folder meta is rewritten on purpose
                upf[e.src_rel + ".meta"] = up[e.guid]["meta"]
        expected_missing = {f"{f}.meta" for f in layout.get("flatten", [])} if mode == "assets" else set()
        only_zip = sorted(set(zf) - set(upf) - expected_missing)
        only_up = sorted(set(upf) - set(zf))
        diff = sorted(n for n in set(zf) & set(upf) if zf[n] != upf[n])
        if only_zip or only_up or diff:
            ok = False
            print("NG zip: only in zip", only_zip, "only in unitypackage", only_up, "differ", diff)
        else:
            note = f" (except {', '.join(sorted(expected_missing))}: the root folder keeps the 3.3.1 GUID)" if expected_missing else ""
            print(f"OK: same files and bytes as the VPM zip ({len(zf)} files in zip){note}")
    if old:
        o = read_unitypackage(old)
        same = sorted(g for g in o if g in up and o[g]["path"] == up[g]["path"])
        moved = sorted(g for g in o if g in up and o[g]["path"] != up[g]["path"])
        gone = sorted(g for g in o if g not in up)
        path_new = {v["path"]: g for g, v in up.items()}
        clash = sorted((o[g]["path"], g, path_new[o[g]["path"]]) for g in o
                       if o[g]["path"] in path_new and path_new[o[g]["path"]] != g)
        new = sorted(up[g]["path"] for g in up if g not in o)
        print(f"old {old.name}: {len(o)} entries; same GUID at same path: {len(same)}")
        for g in moved:
            ok = False
            print(f"  NG moved: {g} {o[g]['path']} -> {up[g]['path']}")
        for p, g_old, g_new in clash:
            ok = False
            print(f"  NG same path, different GUID: {p} old {g_old} new {g_new}")
        for g in gone:
            print(f"  not in new package (stays in old projects after overwrite import): {o[g]['path']} {g}")
        print(f"  new entries ({len(new)}):")
        for p in new:
            print("   +", p)
    root_readme = REPO / "README.md"
    package_readme = REPO / "Packages" / layout["package"] / "README.md"
    if root_readme.read_bytes() == package_readme.read_bytes():
        print("OK: README.md is the same as the package README")
    else:
        ok = False
        print(f"NG: README.md differs from {package_readme.relative_to(REPO)} (copy it to the root)")
    return ok


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--layout", choices=["assets", "vpm"], default="assets",
                    help="assets: 3.3.1 Assets layout (Booth, default); vpm: Packages/<name> layout")
    ap.add_argument("-o", "--output", type=Path, help="default: TopazPlayer_<version>.unitypackage")
    ap.add_argument("--zip", type=Path, help="also write the VPM zip")
    ap.add_argument("--old", type=Path, help="3.3.1 unitypackage to check overwrite-compatibility against")
    ap.add_argument("--verify", action="store_true")
    ap.add_argument("--list", type=Path, metavar="UNITYPACKAGE", help="print guid / kind / pathname and exit")
    a = ap.parse_args()
    if a.list:
        for g, v in sorted(read_unitypackage(a.list).items(), key=lambda x: x[1]["path"]):
            print(g, "file  " if v["asset"] is not None else "folder", v["path"])
        return 0
    layout = load_layout()
    pkg_dir = REPO / "Packages" / layout["package"]
    version = json.loads((pkg_dir / "package.json").read_text(encoding="utf-8"))["version"]
    out = a.output or REPO / f"TopazPlayer_{version}.unitypackage"
    entries = collect(layout, a.layout)
    write_unitypackage(entries, out, source_date())
    print(f"wrote {out} ({len(entries)} entries, version {version}, layout {a.layout})")
    if a.zip:
        build_zip(pkg_dir, a.zip)
        print(f"wrote {a.zip}")
    if a.verify:
        return 0 if verify(out, entries, a.zip, a.old, layout, a.layout) else 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
