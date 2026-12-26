"""Packs a release: the plugin DLL as a zip, and the manifest Jellyfin installs it from.

Run after `dotnet publish Jellyfin.Plugin.JellyExport -c Release -o artifacts/publish`.
"""
import argparse
import datetime
import hashlib
import json
import pathlib
import re
import sys
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
DOWNLOADS = "https://github.com/MCmoderSD/JellyExport/releases/download"

parser = argparse.ArgumentParser()
parser.add_argument("tag", help="release tag, e.g. v0.1.0")
parser.add_argument("--base-url", default=DOWNLOADS, help="where <tag>/<zip> can be downloaded")
args = parser.parse_args()

# build.yaml holds one quoted value per line; its version and targetAbi are checked by the unit tests.
meta = dict(re.findall(r'^(\w+): "(.*)"$', (ROOT / "build.yaml").read_text("utf-8"), re.MULTILINE))
version = meta["version"]
if args.tag not in (f"v{version}", f"v{version.removesuffix('.0')}"):
    sys.exit(f"Tag {args.tag} does not match version {version} in build.yaml")

out = ROOT / "artifacts" / "release"
out.mkdir(parents=True, exist_ok=True)
for old in out.iterdir():
    old.unlink()

dll = ROOT / "artifacts" / "publish" / "Jellyfin.Plugin.JellyExport.dll"
package = out / f"JellyExport_{version}.zip"
with zipfile.ZipFile(package, "w", zipfile.ZIP_DEFLATED) as archive:
    archive.write(dll, dll.name)
    archive.write(ROOT / "LICENSE", "LICENSE")  # the GPL wants a copy to travel with the binary

# shortcut: lists only this version. Merge the previous manifest when an older Jellyfin still needs updates.
manifest = [{key: meta[key] for key in ("guid", "name", "overview", "description", "owner", "category")}]
manifest[0]["versions"] = [{
    "version": version,
    "changelog": meta["changelog"],
    "targetAbi": meta["targetAbi"],
    "sourceUrl": f"{args.base_url}/{args.tag}/{package.name}",
    "checksum": hashlib.md5(package.read_bytes()).hexdigest().upper(),  # Jellyfin verifies MD5
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}]
(out / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", "utf-8")
(ROOT / "artifacts" / "release-notes.md").write_text(meta["changelog"] + "\n", "utf-8")
print(*sorted(p.name for p in out.iterdir()), sep="\n")
