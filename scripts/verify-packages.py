"""Validate and stage exactly the public package set. No network or credentials."""
from hashlib import sha256
from pathlib import Path
import os
import re
import shutil
import xml.etree.ElementTree as ET
import zipfile

root = Path(__file__).resolve().parents[1]
packages = root / "artifacts/packages"
props = ET.parse(root / "Directory.Build.props")
version = props.findtext("./PropertyGroup/VersionPrefix", "")
suffix = props.findtext("./PropertyGroup/VersionSuffix", "")
if suffix:
    version += "-" + suffix
if not version or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?", version):
    raise SystemExit("Invalid release version")
if os.getenv("GITHUB_EVENT_NAME") == "release" and os.getenv("GITHUB_REF") != "refs/tags/v" + version:
    raise SystemExit("Release tag must be v" + version)
identifiers = (root / "scripts/packages.txt").read_text().splitlines()
if len(set(identifiers)) != len(identifiers) or not all(re.fullmatch(r"QuartzSupervisor(?:\.[A-Za-z0-9]+)*", p) for p in identifiers):
    raise SystemExit("Invalid package allowlist")
icon = (root / "Libraries/QuartzSupervisor.Dashboard/icon.png").read_bytes()
license_file = (root / "LICENSE").read_bytes()
paths = []
for package in identifiers:
    name = f"{package}.{version}"
    path = packages / (name + ".nupkg")
    with zipfile.ZipFile(path) as archive:
        manifest = ET.fromstring(archive.read(package + ".nuspec")).find("{*}metadata")
        repository = manifest.find("{*}repository")
        if (manifest.findtext("{*}id") != package or manifest.findtext("{*}version") != version
                or manifest.findtext("{*}icon") != "icon.png" or archive.read("icon.png") != icon
                or archive.read("LICENSE") != license_file or not archive.read("README.md").startswith(b"# Quartz Supervisor")
                or repository is None or repository.get("url") != "https://github.com/nathan5580/QuartzSupervisor"
                or os.getenv("GITHUB_SHA") and repository.get("commit") != os.getenv("GITHUB_SHA")):
            raise SystemExit("Metadata mismatch for " + name)
        if package == "QuartzSupervisor.Tool":
            prefix = "tools/net11.0/any/"
            settings = ET.fromstring(archive.read(prefix + "DotnetToolSettings.xml")).find(".//Command")
            if settings is None or settings.get("Name") != "quartz-supervisor" or settings.get("EntryPoint") != "QuartzSupervisor.Tool.dll":
                raise SystemExit("Incorrect tool entry point")
            for asset in ["QuartzSupervisor.Tool.dll", "QuartzSupervisor.dll", "wwwroot/_framework/blazor.web.js",
                          "wwwroot/_content/QuartzSupervisor/dashboard.css", "wwwroot/_content/QuartzSupervisor/dashboard-details.css",
                          "wwwroot/_content/QuartzSupervisor/quartz-mark.svg"]:
                if not archive.getinfo(prefix + asset).file_size:
                    raise SystemExit("Missing tool asset " + asset)
        if archive.testzip() is not None:
            raise SystemExit("Invalid archive " + name)
    paths.append(path)
    if package != "QuartzSupervisor.Tool":
        symbols = packages / (name + ".snupkg")
        with zipfile.ZipFile(symbols) as archive:
            if not any(n.endswith(".pdb") for n in archive.namelist()) or archive.testzip() is not None:
                raise SystemExit("No portable symbols for " + name)
        paths.append(symbols)

# Keep old local feed contents and unrelated files out of the signed-off artifact.
target = root / "artifacts/release"
target.mkdir(exist_ok=True)
if any(item.name not in {p.name for p in paths} | {"SHA256SUMS", "publish-order.txt"} for item in target.iterdir()):
    raise SystemExit("Use a fresh artifacts/release directory")
for path in paths:
    shutil.copyfile(path, target / path.name)
order = target / "publish-order.txt"
order.write_text("".join(p.name + "\n" for p in paths if p.suffix == ".nupkg"))
(target / "SHA256SUMS").write_text("".join(f"{sha256(p.read_bytes()).hexdigest()}  {p.name}\n" for p in paths + [order]))
print(f"Verified {len(identifiers)} packages for v{version} in dependency order")
