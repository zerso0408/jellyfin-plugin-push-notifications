"""Builds the plugin and releases its version if manifest.json lacks it.

    python build/release.py --build-only   build and pack into dist/, publish nothing
    python build/release.py                also create the GitHub release and update manifest.json

build/plugin.json says what to build; the plugin's meta.json holds the changelog, targetAbi and
version (or build/plugin.json names the AssemblyInfo.cs that has the version). The second form
runs in GitHub Actions; it needs `gh` and GITHUB_REPOSITORY.
"""
import argparse
import datetime
import hashlib
import json
import os
import pathlib
import re
import shutil
import subprocess
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
DIST = ROOT / "dist"
PUBLISH = ROOT / "artifacts" / "publish"
MANIFEST = ROOT / "manifest.json"


def run(*args):
    subprocess.run(args, check=True, cwd=ROOT)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def read_meta(plugin):
    meta = read_json(ROOT / plugin["meta"])
    if "assemblyInfo" in plugin:
        source = (ROOT / plugin["assemblyInfo"]).read_text(encoding="utf-8-sig")
        meta["version"] = re.search(r'AssemblyVersion\("([^"]+)"\)', source).group(1)
    if not re.fullmatch(r"\d+\.\d+\.\d+\.\d+", meta["version"]):
        raise SystemExit(f"version must have four numbers, not {meta['version']}")
    return meta


def build(plugin, meta):
    """Packs dist/<folder>_<version>/ and the ZIP of its contents; returns the ZIP."""
    version = meta["version"]
    stage = DIST / f"{plugin['folder']}_{version}"
    for folder in (PUBLISH, stage):
        shutil.rmtree(folder, ignore_errors=True)
    stage.mkdir(parents=True)
    run("dotnet", "publish", str(ROOT / plugin["project"]), "-c", "Release", "-o", str(PUBLISH),
        f"-p:Version={version}", f"-p:AssemblyVersion={version}", f"-p:FileVersion={version}",
        *(f"-p:{name}={value}" for name, value in plugin.get("properties", {}).items()))

    # Only these files ship: the server provides every other assembly.
    for name in plugin["files"]:
        shutil.copy(PUBLISH / name, stage)
    # Jellyfin keeps the package's own autoUpdate, and skips the plugin when it is false.
    packed_meta = {**meta, "timestamp": now(), "status": "Active", "autoUpdate": True}
    (stage / "meta.json").write_text(json.dumps(packed_meta, indent=2, ensure_ascii=False), encoding="utf-8")

    archive = DIST / f"{plugin['slug']}_{version}.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
        for file in sorted(stage.iterdir()):
            z.write(file, file.name)
    return archive


def now():
    return datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def release_exists(tag):
    return subprocess.run(["gh", "release", "view", tag], cwd=ROOT, capture_output=True).returncode == 0


def publish(plugin, meta):
    """Returns the tag and the ZIP as GitHub serves it, creating the release if there is none."""
    tag = f"v{meta['version']}"
    if release_exists(tag):
        # An earlier run released it but did not get to push the manifest. The checksum must be
        # that of the released file, so a new build is no use.
        DIST.mkdir(exist_ok=True)
        run("gh", "release", "download", tag, "--dir", str(DIST), "--clobber", "--pattern", "*.zip")
        return tag, DIST / f"{plugin['slug']}_{meta['version']}.zip"
    archive = build(plugin, meta)
    run("gh", "release", "create", tag, str(archive), "--title", f"{meta['name']} {meta['version']}",
        "--notes", meta.get("changelog") or meta["name"], "--target", "main")
    return tag, archive


def add_version(manifest, meta, url, checksum):
    entry = next((p for p in manifest if p["guid"] == meta["guid"]), None)
    if entry is None:
        entry = {"guid": meta["guid"], "versions": []}
        manifest.append(entry)
    for key in ("name", "description", "overview", "owner", "category"):
        entry[key] = meta[key]
    entry["versions"].insert(0, {
        "version": meta["version"],
        "changelog": meta.get("changelog", ""),
        "targetAbi": meta["targetAbi"],
        "sourceUrl": url,
        "checksum": checksum,
        "timestamp": now(),
    })


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--build-only", action="store_true")
    build_only = parser.parse_args().build_only

    plugin = read_json(ROOT / "build" / "plugin.json")
    meta = read_meta(plugin)
    if build_only:
        print(build(plugin, meta))
        return

    manifest = read_json(MANIFEST)
    if any(v["version"] == meta["version"] for p in manifest for v in p["versions"]):
        print(f"{meta['version']} is already released")
        return
    tag, archive = publish(plugin, meta)
    url = f"https://github.com/{os.environ['GITHUB_REPOSITORY']}/releases/download/{tag}/{archive.name}"
    # Jellyfin checks plugin downloads against an MD5.
    add_version(manifest, meta, url, hashlib.md5(archive.read_bytes()).hexdigest())
    MANIFEST.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
