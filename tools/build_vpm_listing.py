#!/usr/bin/env python3
"""Build the VPM listing (index.json) from GitHub Release zips or local zip files.

The listing format follows https://vcc.docs.vrchat.com/vpm/repos :
name / id / url / author at the top, and each version under
packages.<name>.versions.<version> is that version's package.json plus
url (the Release zip) and zipSHA256.

Examples:
  python3 tools/build_vpm_listing.py -o index.json --from-github
  python3 tools/build_vpm_listing.py -o index.json --zip chat.topaz.player-3.4.0.zip
  python3 tools/build_vpm_listing.py -o index.json --zip chat.topaz.player-3.4.0.zip \
      --url https://github.com/.../chat.topaz.player-3.4.0.zip
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import tempfile
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
PACKAGE_JSON = REPO / "Packages" / "chat.topaz.player" / "package.json"

LISTING_NAME = "TopazChat Player Listing"
LISTING_ID = "chat.topaz.player.listing"
LISTING_URL = "https://topazchat.github.io/topazchat-player/index.json"
ZIP_NAME_RE = re.compile(r"^chat\.topaz\.player-.+\.zip$")


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def listing_author() -> str:
    if not PACKAGE_JSON.is_file():
        raise SystemExit(f"package.json が見つかりません: {PACKAGE_JSON}")
    manifest = json.loads(PACKAGE_JSON.read_text(encoding="utf-8"))
    try:
        name = manifest["author"]["name"]
    except (KeyError, TypeError) as exc:
        raise SystemExit("package.json の author.name がありません") from exc
    if not isinstance(name, str) or not name.strip():
        raise SystemExit("package.json の author.name が空です")
    return name


def read_package_json_from_zip(zip_path: Path) -> dict:
    with zipfile.ZipFile(zip_path) as archive:
        try:
            raw = archive.read("package.json")
        except KeyError as exc:
            raise SystemExit(f"{zip_path} のルートに package.json がありません") from exc
    try:
        manifest = json.loads(raw.decode("utf-8"))
    except json.JSONDecodeError as exc:
        raise SystemExit(f"{zip_path} の package.json を読めません: {exc}") from exc
    if not isinstance(manifest, dict):
        raise SystemExit(f"{zip_path} の package.json がオブジェクトではありません")
    for key in ("name", "version"):
        if key not in manifest:
            raise SystemExit(f"{zip_path} の package.json に {key} がありません")
    return manifest


def version_entry(manifest: dict, url: str, zip_sha256: str) -> dict:
    entry = dict(manifest)
    entry["url"] = url
    entry["zipSHA256"] = zip_sha256
    return entry


def add_entry(packages: dict, entry: dict, source: str) -> None:
    package_name = entry["name"]
    version = entry["version"]
    versions = packages.setdefault(package_name, {}).setdefault("versions", {})
    if version in versions:
        raise SystemExit(
            f"同じパッケージの同じバージョンが重複しています: {package_name} {version} ({source})"
        )
    versions[version] = entry


def build_listing(packages: dict, author: str) -> dict:
    return {
        "name": LISTING_NAME,
        "id": LISTING_ID,
        "url": LISTING_URL,
        "author": author,
        "packages": packages,
    }


def collect_from_zips(zip_paths: list[Path], urls: list[str] | None) -> dict:
    if urls and len(urls) != len(zip_paths):
        raise SystemExit("--url を付けるときは、--zip と同じ数だけ指定してください")
    packages: dict = {}
    for index, zip_path in enumerate(zip_paths):
        if not zip_path.is_file():
            raise SystemExit(f"zip が見つかりません: {zip_path}")
        manifest = read_package_json_from_zip(zip_path)
        if urls:
            url = urls[index]
        else:
            url = manifest.get("url")
            if not isinstance(url, str) or not url.strip():
                raise SystemExit(
                    f"{zip_path} の package.json に url がないので、--url を指定してください"
                )
        digest = sha256_bytes(zip_path.read_bytes())
        add_entry(packages, version_entry(manifest, url, digest), str(zip_path))
    return packages


def run_gh(args: list[str]) -> str:
    try:
        completed = subprocess.run(
            ["gh", *args],
            check=False,
            capture_output=True,
        )
    except FileNotFoundError as exc:
        raise SystemExit("gh が見つかりません。GitHub CLI をインストールしてください") from exc
    if completed.returncode != 0:
        err = completed.stderr.decode("utf-8", "replace").strip() or completed.stdout.decode("utf-8", "replace").strip()
        raise SystemExit(f"gh {' '.join(args)} が失敗しました (exit {completed.returncode}): {err}")
    return completed.stdout.decode("utf-8")


def flatten_release_pages(payload: object) -> list[dict]:
    if payload is None:
        return []
    if isinstance(payload, list):
        if not payload:
            return []
        if isinstance(payload[0], dict) and "tag_name" in payload[0]:
            return payload
        if isinstance(payload[0], list):
            releases: list[dict] = []
            for page in payload:
                if not isinstance(page, list):
                    raise SystemExit("GitHub Releases の応答の形が想定と違います")
                releases.extend(page)
            return releases
    raise SystemExit("GitHub Releases の応答の形が想定と違います")


def collect_from_github(repo: str) -> dict:
    raw = run_gh(["api", "--paginate", "--slurp", f"repos/{repo}/releases"])
    assert isinstance(raw, str)
    try:
        pages = json.loads(raw) if raw.strip() else []
    except json.JSONDecodeError as exc:
        raise SystemExit(f"GitHub Releases の JSON を読めません: {exc}") from exc
    releases = flatten_release_pages(pages)
    packages: dict = {}
    with tempfile.TemporaryDirectory(prefix="vpm-listing-") as tmp:
        tmp_dir = Path(tmp)
        for release in releases:
            if release.get("draft"):
                continue
            tag = release.get("tag_name") or ""
            assets = release.get("assets") or []
            for asset in assets:
                name = asset.get("name") or ""
                if not ZIP_NAME_RE.match(name):
                    continue
                url = asset.get("browser_download_url")
                if not url:
                    raise SystemExit(f"Release {tag} のアセット {name} に url がありません")
                dest = tmp_dir / name
                # 非公開リポジトリでも取れるよう、gh release download で落とす
                run_gh(
                    [
                        "release",
                        "download",
                        str(tag),
                        "-R",
                        repo,
                        "-p",
                        name,
                        "-D",
                        str(tmp_dir),
                        "--clobber",
                    ]
                )
                if not dest.is_file() or dest.stat().st_size == 0:
                    raise SystemExit(f"Release {tag} の {name} をダウンロードできませんでした")
                manifest = read_package_json_from_zip(dest)
                digest = sha256_bytes(dest.read_bytes())
                add_entry(
                    packages,
                    version_entry(manifest, url, digest),
                    f"{tag}/{name}",
                )
    return packages


def write_listing(path: Path, listing: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    text = json.dumps(listing, ensure_ascii=False, indent=2) + "\n"
    path.write_text(text, encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__,
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument("-o", "--output", type=Path, required=True, help="書き出す index.json")
    parser.add_argument(
        "--zip",
        type=Path,
        action="append",
        dest="zips",
        help="ローカルの chat.topaz.player-*.zip（複数回指定可）",
    )
    parser.add_argument(
        "--url",
        action="append",
        dest="urls",
        help="各 --zip に対応する Release の zip URL（省略時は package.json の url）",
    )
    parser.add_argument(
        "--from-github",
        action="store_true",
        help="リポジトリの全 Release から chat.topaz.player-*.zip を集めて作る",
    )
    parser.add_argument(
        "--repo",
        help="--from-github の対象（省略時は GITHUB_REPOSITORY / GH_REPO）",
    )
    args = parser.parse_args()

    if args.from_github and args.zips:
        raise SystemExit("--from-github と --zip は同時に指定できません")
    if not args.from_github and not args.zips:
        raise SystemExit("--from-github か --zip のどちらかを指定してください")
    if args.urls and not args.zips:
        raise SystemExit("--url は --zip と一緒に指定してください")

    author = listing_author()
    if args.from_github:
        repo = args.repo or os.environ.get("GITHUB_REPOSITORY") or os.environ.get("GH_REPO")
        if not repo:
            raise SystemExit("--repo か環境変数 GITHUB_REPOSITORY / GH_REPO を指定してください")
        packages = collect_from_github(repo)
    else:
        packages = collect_from_zips(args.zips, args.urls)

    listing = build_listing(packages, author)
    write_listing(args.output, listing)
    package_count = len(packages)
    version_count = sum(len(p.get("versions", {})) for p in packages.values())
    print(f"wrote {args.output} ({package_count} package(s), {version_count} version(s))")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
