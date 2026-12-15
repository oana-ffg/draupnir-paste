"""Generate THIRD_PARTY_NOTICES.txt from the third-party code that ships in the apps.

Sources, all pinned by the repository:
- Rust crates compiled into the core and CLI for the shipped targets (Cargo.lock).
- NuGet packages of the Windows app (its restore) and Velopack's installer tools.
- Sparkle as extracted by mac/sparkle.sh.

Licence texts come from the packages. UPSTREAM lists the few packages that ship none, with the
file from their source repository at the packaged commit, checked by SHA-256.

Run mac/sparkle.sh first. Needs cargo, the .NET SDK and network access.
"""

import argparse
import difflib
import hashlib
import json
import os
import re
import subprocess
import sys
import urllib.request
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from pathlib import Path

NOTICES = Path("THIRD_PARTY_NOTICES.txt")
TARGETS = {
    "aarch64-apple-darwin": "macOS",
    "aarch64-apple-ios": "iOS",
    "x86_64-pc-windows-msvc": "Windows",
}
LICENSE_FILE = re.compile(
    r"(licen[cs]e|copying|copyright|notice|unlicense|third[-_]party[-_]notices)", re.IGNORECASE
)
THIRD_PARTY = re.compile(r"third[-_]party", re.IGNORECASE)
# Licences of C sources vendored inside a crate, relative to the crate root.
BUNDLED = {
    "aws-lc-sys": ["aws-lc/LICENSE"],
    "openssl-src": ["openssl/LICENSE.txt"],
    "sqlcipher-src": ["sqlcipher/LICENSE-sqlcipher", "sqlcipher/LICENSE-libtomcrypt"],
}
DOTNET = "https://raw.githubusercontent.com/dotnet/dotnet/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/LICENSE.TXT"
VELOPACK = "https://raw.githubusercontent.com/velopack/velopack/92d6a1c91716729d449034df5c50307dcce39493/LICENSE"
TESSDATA = "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/87416418657359cb625c412a48b6e1d6d41c29bd/LICENSE"
# NuGet packages without a licence text of their own: (id, version) -> (url, sha256).
UPSTREAM = {
    ("Microsoft.Extensions.DependencyInjection.Abstractions", "11.0.1"): (
        DOTNET,
        "ae48df11a335dc1a615f4f938b69cba73bcf4485c4f97af49b38efb0f216353b",
    ),
    ("Microsoft.Extensions.Logging.Abstractions", "11.0.1"): (
        DOTNET,
        "ae48df11a335dc1a615f4f938b69cba73bcf4485c4f97af49b38efb0f216353b",
    ),
    ("Microsoft.Extensions.ObjectPool", "11.0.1"): (
        DOTNET,
        "ae48df11a335dc1a615f4f938b69cba73bcf4485c4f97af49b38efb0f216353b",
    ),
    ("System.Diagnostics.DiagnosticSource", "11.0.1"): (
        DOTNET,
        "ae48df11a335dc1a615f4f938b69cba73bcf4485c4f97af49b38efb0f216353b",
    ),
    ("Velopack", "1.2.161"): (
        VELOPACK,
        "91845db83551c877ebbb1118e0fb92e4e527290d23b995c55dcd438b3293943f",
    ),
    ("vpk", "1.2.161"): (
        VELOPACK,
        "91845db83551c877ebbb1118e0fb92e4e527290d23b995c55dcd438b3293943f",
    ),
    ("TesseractOCR.Languages.Danish", "1.0.0"): (
        TESSDATA,
        "cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30",
    ),
    ("TesseractOCR.Languages.English", "1.0.0"): (
        TESSDATA,
        "cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30",
    ),
}


@dataclass
class Component:
    name: str
    version: str
    license: str
    platforms: set = field(default_factory=set)
    texts: list = field(default_factory=list)  # (file name, normalized text)

    def label(self):
        platforms = ", ".join(p for p in TARGETS.values() if p in self.platforms)
        return f"{self.name} {self.version} ({self.license or 'see text'}; {platforms})"


def fail(message):
    raise SystemExit(f"notices: {message}")


def normalize(data):
    text = data.decode("utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")
    return "\n".join(line.rstrip() for line in text.split("\n")).strip("\n")


def read_texts(directory, names):
    return [(name, normalize((directory / name).read_bytes())) for name in names]


def license_names(directory):
    return sorted(p.name for p in directory.iterdir() if p.is_file() and LICENSE_FILE.match(p.name))


def fetch(url, digest):
    with urllib.request.urlopen(url, timeout=30) as reply:
        data = reply.read()
    if hashlib.sha256(data).hexdigest() != digest:
        fail(f"{url} changed; review the new text and update its SHA-256")
    return normalize(data)


def crates():
    metadata = json.loads(
        subprocess.check_output(
            ["cargo", "metadata", "--locked", "--format-version", "1"], text=True
        )
    )
    workspace = set(metadata["workspace_members"])
    packages = {
        (p["name"], p["version"]): p for p in metadata["packages"] if p["id"] not in workspace
    }
    components = {}
    for target, platform in TARGETS.items():
        # cargo tree applies the feature resolver per target, unlike cargo metadata. Build
        # dependencies are included because some carry C sources that get linked.
        tree = subprocess.check_output(
            ["cargo", "tree", "--locked", "--workspace", "--target", target]
            + ["--edges", "normal,build", "--prefix", "none", "--format", "{p}"],
            text=True,
        )
        for name, version in set(re.findall(r"^(\S+) v(\S+)", tree, re.MULTILINE)):
            package = packages.get((name, version))
            if package is None:
                continue  # a workspace member
            if (name, version) not in components:
                root = Path(package["manifest_path"]).parent
                names = license_names(root) + BUNDLED.get(name, [])
                if not names:
                    fail(f"crate {name} {version} ships no licence file")
                components[(name, version)] = Component(
                    name, version, package["license"] or "", texts=read_texts(root, names)
                )
            components[(name, version)].platforms.add(platform)
    return sorted(components.values(), key=lambda c: (c.name.lower(), c.version))


def nuspec(directory):
    (path,) = directory.glob("*.nuspec")
    root = ET.parse(path).getroot()
    namespace = root.tag.partition("}")[0] + "}"
    metadata = root.find(namespace + "metadata")
    return metadata.findtext(namespace + "id"), metadata.findtext(namespace + "license") or ""


def nuget_component(name, version, license, directory):
    texts = []
    if directory:
        texts = read_texts(directory, license_names(directory))
        native = directory / "native-licenses"
        if native.is_dir():
            texts += read_texts(native, sorted(p.name for p in native.iterdir()))
    if (name, version) in UPSTREAM:
        url, digest = UPSTREAM[(name, version)]
        texts.append((url, fetch(url, digest)))
    # A third-party notices file lists what a package bundles, not the package's own licence.
    if all(THIRD_PARTY.search(name) for name, _ in texts):
        fail(f"NuGet package {name} {version} has no licence text; add it to UPSTREAM")
    return Component(name, version, license, {"Windows"}, texts)


def nuget():
    subprocess.run(
        ["dotnet", "restore", "windows/Draupnir.Paste.csproj", "--verbosity", "quiet"], check=True
    )
    assets = json.loads(Path("windows/obj/project.assets.json").read_text())
    (folder,) = assets["packageFolders"]
    components = []
    for library in assets["libraries"].values():
        if library["type"] != "package":
            continue
        directory = Path(folder) / library["path"]
        name, license = nuspec(directory)
        version = library["path"].split("/")[1]
        components.append(nuget_component(name, version, license, directory))
    velopack = [c.version for c in components if c.name == "Velopack"]
    tool = re.search(
        r"dotnet tool install vpk --version (\S+)", Path("windows/pack.ps1").read_text()
    )
    if not tool or [tool[1]] != velopack:
        fail("windows/pack.ps1 must install the vpk version that matches the Velopack package")
    # vpk is not restored with the app; it supplies the shipped Setup.exe and Update.exe.
    components.append(nuget_component("vpk", tool[1], "MIT", None))
    return sorted(components, key=lambda c: (c.name.lower(), c.version))


def sparkle():
    version = re.search(r"Sparkle-(\d+\.\d+\.\d+)\.zip", Path("mac/sparkle.sh").read_text())
    text = Path("mac/build/Sparkle/LICENSE")
    if not version or not text.is_file():
        fail("run mac/sparkle.sh first")
    return Component("Sparkle", version[1], "MIT", {"macOS"}, read_texts(text.parent, ["LICENSE"]))


def render(components):
    groups = {}
    for component in components:
        for name, text in component.texts:
            group = groups.setdefault(text, [])
            group.append(f"{component.label()}: {name.rsplit('/', 1)[-1]}")
    lines = [
        "THIRD-PARTY NOTICES",
        "",
        "Draupnir Paste Manager includes the third-party components below. Each licence or",
        "notice text follows the list of components it comes from.",
        "",
        "Generated by scripts/notices.py. Do not edit by hand.",
    ]
    order = sorted(groups.items(), key=lambda item: (min(u.lower() for u in item[1]), item[0]))
    for text, users in order:
        lines += ["", "=" * 80, *sorted(users, key=str.lower), "-" * 80, text]
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="fail if the committed file is stale")
    args = parser.parse_args()
    notices = render(crates() + nuget() + [sparkle()])
    if not args.check:
        NOTICES.write_text(notices)
        return
    current = NOTICES.read_text() if NOTICES.is_file() else ""
    if current != notices:
        diff = difflib.unified_diff(current.splitlines(), notices.splitlines(), lineterm="", n=0)
        print("\n".join(list(diff)[:60]), file=sys.stderr)
        fail(f"{NOTICES} is stale; run python3 scripts/notices.py and commit the result")


if __name__ == "__main__":
    os.chdir(Path(__file__).resolve().parents[1])
    main()
