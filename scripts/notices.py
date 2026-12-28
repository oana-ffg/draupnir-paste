"""Generate THIRD_PARTY_NOTICES.txt from the third-party code that ships in the apps.

Sources, all pinned by the repository:
- Rust standard library notices from the pinned toolchain (rust-toolchain.toml).
- Rust crates compiled into the core and CLI for the shipped targets (Cargo.lock).
- NuGet packages of the Windows app (its restore), and the SDK packs its publish output includes:
  the apphost and the Windows SDK projection. global.json pins the SDK, and so their versions.
- Velopack's Setup, Update and stub programs, which vpk copies into every Windows release: the
  crates of Velopack's lock file at the commit the restored Velopack package names, and the
  WebView2 loader they link statically.
- Sparkle as extracted by mac/sparkle.sh.

Licence texts come from the packages. UPSTREAM lists the few packages that ship none, with the
file from their source repository at the packaged commit, checked by SHA-256.

Install rust-src and the targets in TARGETS, then run mac/sparkle.sh. Needs cargo, git, the .NET SDK and network access.

--check-publish runs after windows/pack.ps1 and needs none of that. It checks that the committed
notices cover every file of the publish folder and every crate visible in Velopack's programs.
"""

import argparse
import difflib
import hashlib
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import tomllib
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from dataclasses import dataclass, field
from html.parser import HTMLParser
from pathlib import Path

NOTICES = Path("THIRD_PARTY_NOTICES.txt")
WINDOWS = "Windows"
TARGETS = {
    "aarch64-apple-darwin": "macOS",
    "aarch64-apple-ios": "iOS",
    "x86_64-pc-windows-msvc": WINDOWS,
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
    "zstd-sys": ["zstd/LICENSE"],
}
VELOPACK_REPOSITORY = "https://github.com/velopack/velopack"
VELOPACK_COMMIT = "92d6a1c91716729d449034df5c50307dcce39493"
# The programs vpk copies into a win-x64 release: Setup.exe, Update.exe and the execution stub.
VELOPACK_PROGRAMS = ("setup_x64.exe", "update_x64.exe", "stub_x64.exe")
DOTNET = "https://raw.githubusercontent.com/dotnet/dotnet/d203efbcc95e6e682202de9bfe890a1bfd20a3f9/LICENSE.TXT"
DOTNET_SHA256 = "ae48df11a335dc1a615f4f938b69cba73bcf4485c4f97af49b38efb0f216353b"
VELOPACK = f"https://raw.githubusercontent.com/velopack/velopack/{VELOPACK_COMMIT}/LICENSE"
VELOPACK_SHA256 = "91845db83551c877ebbb1118e0fb92e4e527290d23b995c55dcd438b3293943f"
TESSDATA = "https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/87416418657359cb625c412a48b6e1d6d41c29bd/LICENSE"
APACHE = "https://www.apache.org/licenses/LICENSE-2.0.txt"
APACHE_SHA256 = "cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30"
FLUENT_LANGNEG = "https://raw.githubusercontent.com/projectfluent/fluent-langneg-rs"
PLURALRULES = "https://raw.githubusercontent.com/zbraniecki/pluralrules/d0715d5b7cca72e228d6e6c4de154bd30dfdd06a/intl_pluralrules"
MIT_FLUENT_SHA256 = "016fcc02048817d628b04b140c54db290fd9d29a5e8a55b77871194e810716ac"
# Packages and crates without a licence text of their own: (name, version) -> [(url, sha256)].
UPSTREAM = {
    ("Microsoft.Extensions.DependencyInjection.Abstractions", "11.0.1"): [(DOTNET, DOTNET_SHA256)],
    ("Microsoft.Extensions.Logging.Abstractions", "11.0.1"): [(DOTNET, DOTNET_SHA256)],
    ("Microsoft.Extensions.ObjectPool", "11.0.1"): [(DOTNET, DOTNET_SHA256)],
    ("System.Diagnostics.DiagnosticSource", "11.0.1"): [(DOTNET, DOTNET_SHA256)],
    ("Velopack", "1.2.161"): [(VELOPACK, VELOPACK_SHA256)],
    ("vpk", "1.2.161"): [(VELOPACK, VELOPACK_SHA256)],
    ("TesseractOCR.Languages.Danish", "1.0.0"): [(TESSDATA, APACHE_SHA256)],
    ("TesseractOCR.Languages.English", "1.0.0"): [(TESSDATA, APACHE_SHA256)],
    ("fluent-langneg", "0.13.1"): [
        (
            f"{FLUENT_LANGNEG}/7fdc590466ea63ca2367ac10fb1b881fe561f1a8/LICENSE-APACHE",
            "b40930bbcf80744c86c46a12bc9da056641d722716c378f5659b9e555ef833e1",
        ),
        (
            f"{FLUENT_LANGNEG}/7fdc590466ea63ca2367ac10fb1b881fe561f1a8/LICENSE-MIT",
            MIT_FLUENT_SHA256,
        ),
    ],
    ("fluent-langneg", "0.14.2"): [
        (
            f"{FLUENT_LANGNEG}/a161fed4c028436d5584ccadf77c799a65c16232/LICENSE-APACHE",
            "5db2b182453ff32ed40f7da63589c9667a3f8bd8b16b1471b152caae56f77e45",
        ),
        (
            f"{FLUENT_LANGNEG}/a161fed4c028436d5584ccadf77c799a65c16232/LICENSE-MIT",
            MIT_FLUENT_SHA256,
        ),
    ],
    ("intl_pluralrules", "7.0.2"): [
        (
            f"{PLURALRULES}/LICENSE-APACHE",
            "62c7a1e35f56406896d7aa7ca52d0cc0d272ac022b5d2796e7d6905db8a3636a",
        ),
        (
            f"{PLURALRULES}/LICENSE-MIT",
            "23f18e03dc49df91622fe2a76176497404e46ced8a715d9d2b67a7446571cca3",
        ),
    ],
    ("webview2-com-sys", "0.39.1"): [
        (
            "https://raw.githubusercontent.com/wravery/webview2-rs/edc2caf886175ccaebe86078c9cfe1ae2a187328/LICENSE",
            "0dcf41516e608bbcb6cdc5229feb7b86fe4a643b85e7df251133c93408fdac73",
        ),
    ],
    # Apache-2.0 by its Cargo.toml; its repository has no licence file at the packaged commit.
    ("fs_at", "0.2.1"): [(APACHE, APACHE_SHA256)],
}
# Licence texts committed to this repository: (name, version) -> file.
# The Windows SDK licence that Microsoft.Windows.SDK.NET.Ref names (https://aka.ms/WinSDKLicenseURL)
# is published only as RTF: https://download.microsoft.com/download/0/F/F/0FF2B061-47DD-4F55-89B6-FD1D8C44F14D/sdk_license.rtf
# (SHA-256 dd07eb178e00c6bba4148457fc00ff77cd4887eb521d504186fe59c9ec8bbe62), converted with
# `textutil -convert txt`.
LOCAL = {
    ("Microsoft.Windows.SDK.NET.Ref", "10.0.19041.57"): Path("scripts/licenses/windows-sdk.txt"),
}
# The SDK packs whose files the framework-dependent publish includes: the apphost becomes
# Draupnir.Paste.exe, and the Windows SDK projection ships Microsoft.Windows.SDK.NET.dll and
# WinRT.Runtime.dll. Their versions follow the SDK that global.json pins.
SHIPPED_PACKS = ("Microsoft.NETCore.App.Host.win-x64", "Microsoft.Windows.SDK.NET.Ref")
# The Microsoft WebView2 SDK release whose WebView2LoaderStatic.lib a webview2-com-sys version
# links into Velopack's programs (crates/update-bindings at the crate's commit), as a NuGet package
# with the same library: crate version -> (SDK version, package URL, SHA-256).
WEBVIEW2 = {
    "0.39.1": (
        "1.0.3800.47",
        "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/1.0.3800.47/microsoft.web.webview2.1.0.3800.47.nupkg",
        "56c9f26bdd07916a2d1949fb58a5c7e434dfa1173577dca879206050c4e718db",
    ),
}
# Files in the Windows publish folder that deps.json does not list, with the component each comes
# from, or None for this project's own files. The Rust DLL and CLI are covered by their crates.
PUBLISH_FILES = {
    "Draupnir.Paste.deps.json": None,
    "Draupnir.Paste.runtimeconfig.json": None,
    "Draupnir.Paste.exe": "Microsoft.NETCore.App.Host.win-x64",
    "draupnir.exe": None,
    "draupnir_paste_core.dll": None,
    "LICENSE": None,
    "THIRD_PARTY_NOTICES.txt": None,
    "licenses/OCR-NOTICES.md": None,
    "licenses/leptonica.txt": "TesseractOCR",
    "licenses/tesseract.txt": "TesseractOCR",
    "tessdata/dan.traineddata": "TesseractOCR.Languages.Danish",
    "tessdata/eng.traineddata": "TesseractOCR.Languages.English",
    # Only in builds with a package identity (windows/pack.ps1).
    "AppIcon.png": None,
    "Draupnir.Identity.msix": None,
}
# A crate's source path in a binary's panic and debug strings.
CRATE_PATH = re.compile(
    rb"index\.crates\.io-[0-9a-f]+[\\/]+([A-Za-z0-9_-]+?)-([0-9]+\.[0-9]+\.[0-9]+[A-Za-z0-9.+-]*)[\\/]"
)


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


def download(url, digest):
    with urllib.request.urlopen(url, timeout=60) as reply:
        data = reply.read()
    if hashlib.sha256(data).hexdigest() != digest:
        fail(f"{url} changed; review the new content and update its SHA-256")
    return data


def recorded_texts(name, version):
    """The UPSTREAM and LOCAL licence texts of a package or crate."""
    texts = [(url, normalize(download(url, digest))) for url, digest in UPSTREAM.get((name, version), [])]
    if (name, version) in LOCAL:
        path = LOCAL[(name, version)]
        texts.append((path.name, normalize(path.read_bytes())))
    return texts


def cargo_packages(*arguments):
    """The non-workspace packages of a cargo metadata run, by (name, version)."""
    metadata = json.loads(
        subprocess.check_output(
            ["cargo", "metadata", "--locked", "--format-version", "1", *arguments], text=True
        )
    )
    workspace = set(metadata["workspace_members"])
    return {(p["name"], p["version"]): p for p in metadata["packages"] if p["id"] not in workspace}


def add_crates(components, packages, platform, *tree):
    """Add the crates cargo tree lists for a platform; workspace members are skipped."""
    # cargo tree applies the feature resolver per target, unlike cargo metadata. Build
    # dependencies are included because some carry C sources that get linked.
    output = subprocess.check_output(
        ["cargo", "tree", "--locked", *tree]
        + ["--edges", "normal,build", "--prefix", "none", "--format", "{p}"],
        text=True,
    )
    for name, version in set(re.findall(r"^(\S+) v(\S+)", output, re.MULTILINE)):
        package = packages.get((name, version))
        if package is None:
            continue  # a workspace member
        if (name, version) not in components:
            root = Path(package["manifest_path"]).parent
            texts = read_texts(root, license_names(root) + BUNDLED.get(name, []))
            texts += recorded_texts(name, version)
            if not texts:
                fail(f"crate {name} {version} ships no licence file; add it to UPSTREAM")
            components[(name, version)] = Component(
                name, version, package["license"] or "", texts=texts
            )
        components[(name, version)].platforms.add(platform)


def velopack_source():
    """Velopack's Rust workspace at VELOPACK_COMMIT, sparsely checked out under target/."""
    directory = Path("target/notices/velopack") / VELOPACK_COMMIT
    if directory.is_dir():
        return directory
    directory.parent.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(dir=directory.parent))
    git = ["git", "-C", str(work)]
    for command in (
        ["init", "--quiet"],
        ["remote", "add", "origin", VELOPACK_REPOSITORY],
        ["sparse-checkout", "set", "--no-cone", "/Cargo.toml", "/Cargo.lock"],
        ["fetch", "--quiet", "--depth", "1", "--filter", "blob:none", "origin", VELOPACK_COMMIT],
        ["checkout", "--quiet", "FETCH_HEAD"],
    ):
        subprocess.run(git + command, check=True)
    members = tomllib.loads((work / "Cargo.toml").read_text())["workspace"]["members"]
    subprocess.run(git + ["sparse-checkout", "add", *(f"/{m}/" for m in members)], check=True)
    # Renamed only when complete, so an interrupted checkout is never reused.
    work.rename(directory)
    return directory


def velopack_crates(components):
    """Add the crates of Velopack's Windows programs."""
    manifest = ["--manifest-path", str(velopack_source() / "Cargo.toml")]
    packages = cargo_packages(*manifest, "--filter-platform", "x86_64-pc-windows-msvc")
    tree = ["--package", "velopack_bins", "--features", "velopack_bins/windows"]
    add_crates(components, packages, WINDOWS, *manifest, *tree, "--target", "x86_64-pc-windows-msvc")


def webview2(components):
    """The WebView2 loader that webview2-com-sys links into Velopack's programs."""
    versions = [c.version for c in components if c.name == "webview2-com-sys"]
    if len(versions) != 1 or versions[0] not in WEBVIEW2:
        fail(f"webview2-com-sys {versions} has no WEBVIEW2 entry; add the SDK release it links")
    version, url, digest = WEBVIEW2[versions[0]]
    with zipfile.ZipFile(io.BytesIO(download(url, digest))) as package:
        texts = [(name, normalize(package.read(name))) for name in ("LICENSE.txt", "NOTICE.txt")]
    return Component("Microsoft.Web.WebView2", version, "", {WINDOWS}, texts)


def crates():
    components = {}
    packages = cargo_packages()
    for target, platform in TARGETS.items():
        add_crates(components, packages, platform, "--workspace", "--target", target)
    velopack_crates(components)
    rust_library(components)
    velopack_standard_library(components)
    components = list(components.values())
    return components + [webview2(components)]


def nuspec(directory):
    """The id, licence expression and source commit of an extracted NuGet package."""
    (path,) = directory.glob("*.nuspec")
    root = ET.parse(path).getroot()
    namespace = root.tag.partition("}")[0] + "}"
    metadata = root.find(namespace + "metadata")
    repository = metadata.find(namespace + "repository")
    commit = repository.get("commit") if repository is not None else None
    return metadata.findtext(namespace + "id"), metadata.findtext(namespace + "license") or "", commit


def nuget_component(name, version, license, directory):
    texts = []
    if directory:
        texts = read_texts(directory, license_names(directory))
        native = directory / "native-licenses"
        if native.is_dir():
            texts += read_texts(native, sorted(p.name for p in native.iterdir()))
    texts += recorded_texts(name, version)
    # A third-party notices file lists what a package bundles, not the package's own licence.
    if all(THIRD_PARTY.search(name) for name, _ in texts):
        fail(f"NuGet package {name} {version} has no licence text; add it to UPSTREAM or LOCAL")
    return Component(name, version, license, {WINDOWS}, texts)


def vpk_version():
    tool = re.search(
        r"dotnet tool install vpk --version (\S+)", Path("windows/pack.ps1").read_text()
    )
    if not tool:
        fail("windows/pack.ps1 must install vpk with an exact --version")
    return tool[1]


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
        name, license, commit = nuspec(directory)
        version = library["path"].split("/")[1]
        if name == "Velopack" and commit != VELOPACK_COMMIT:
            fail(f"Velopack {version} was built from {commit}; set VELOPACK_COMMIT to it")
        components.append(nuget_component(name, version, license, directory))
    (framework,) = assets["project"]["frameworks"].values()
    downloads = {d["name"]: d["version"] for d in framework.get("downloadDependencies", [])}
    for name in SHIPPED_PACKS:
        version = re.fullmatch(r"\[([^,\]]+), \1\]", downloads.get(name, ""))
        if not version:
            fail(f"the restore has no exact version of {name}; it must restore for win-x64")
        directory = Path(folder) / name.lower() / version[1]
        if not directory.is_dir():
            fail(f"{name} {version[1]} is not in the NuGet folder; run a win-x64 publish once")
        _, license, _ = nuspec(directory)
        components.append(nuget_component(name, version[1], license, directory))
    velopack = [c.version for c in components if c.name == "Velopack"]
    tool = vpk_version()
    if [tool] != velopack:
        fail("windows/pack.ps1 must install the vpk version that matches the Velopack package")
    # vpk is not restored with the app; it supplies the shipped Setup.exe and Update.exe.
    components.append(nuget_component("vpk", tool, "MIT", None))
    return components


class LibraryNotices(HTMLParser):
    """Preserve text, including collapsed licences and external link destinations."""

    def __init__(self):
        super().__init__()
        self.parts = []
        self.href = None

    def handle_starttag(self, tag, attrs):
        if tag == "a":
            self.href = dict(attrs).get("href")
        elif tag in {"p", "h1", "h2", "h3", "pre", "summary", "li", "br"}:
            self.parts.append("\n")

    def handle_data(self, data):
        self.parts.append(data)

    def handle_endtag(self, tag):
        if tag == "a" and self.href and not self.href.startswith("#") and self.parts[-1] != self.href:
            self.parts.append(f" ({self.href})")

    def text(self):
        return re.sub(r"\n{3,}", "\n\n", normalize("".join(self.parts).encode()))


def standard_dependencies(root, library, components):
    """Match installed target rlibs to the compiler's vendored, locked sources."""
    packages = tomllib.loads((library / "Cargo.lock").read_text())["package"]
    index = {}
    for package in packages:
        index.setdefault(package["name"].replace("-", "_"), []).append(package)
    for target, platform in TARGETS.items():
        binaries = root / "lib/rustlib" / target / "lib"
        names = {path.name[3:].split("-")[0] for path in binaries.glob("lib*.rlib")}
        if "std" not in names:
            fail(f"install the pinned standard library with rustup target add {target}")
        for crate in sorted(names):
            if len(index.get(crate, [])) != 1:
                fail(f"no unique Rust library lock entry for {crate} on {target}")
            package = index[crate][0]
            if "source" not in package:
                continue  # Rust workspace code covered by the in-tree notices
            key = name, version = package["name"], package["version"]
            if key not in components:
                directory = library / "vendor" / f"{name}-{version}"
                meta = tomllib.loads((directory / "Cargo.toml").read_text())["package"]
                texts = read_texts(directory, license_names(directory))
                if not texts or (meta["name"], meta["version"]) != key:
                    fail(f"missing licence or incorrect source for {name} {version}")
                components[key] = Component(name, version, meta.get("license", ""), texts=texts)
            components[key].platforms.add(platform)


def rust_library(components):
    version = tomllib.loads(Path("rust-toolchain.toml").read_text())["toolchain"]["channel"]
    actual = subprocess.check_output(["rustc", "--version"], text=True).split()[1]
    if actual != version:
        fail(f"Rust {actual} is active, expected {version} for standard library notices")
    root = Path(subprocess.check_output(["rustc", "--print", "sysroot"], text=True).strip())
    library = root / "lib/rustlib/src/rust/library"
    if not (library / "Cargo.lock").is_file():
        fail("install the pinned Rust sources with rustup component add rust-src")
    standard_dependencies(root, library, components)
    docs = root / "share/doc/rust"
    source = docs / "COPYRIGHT-library.html"
    # The HTML dependency list includes tools and misses linked crates. Use
    # only its in-tree section, with the actual dependencies collected above.
    html = source.read_text("utf-8")
    start = html.index('<h2 id="short-version">')
    end = html.index('<h2 id="out-of-tree-dependencies">', start)
    parser = LibraryNotices()
    parser.feed(html[start:end])
    parser.close()
    texts = [(source.name, parser.text())]
    texts += read_texts(docs / "licenses", ["MIT.txt", "Apache-2.0.txt", "Unicode-3.0.txt", "BSD-2-Clause.txt"])
    texts += read_texts(library / "backtrace", license_names(library / "backtrace"))
    components["rust-std", version] = Component("rust-std", version, "", set(TARGETS.values()), texts)
    builtins = library / "compiler-builtins"
    for folder, directory in [("compiler-builtins", builtins), ("libm", builtins / "libm")]:
        meta = tomllib.loads((builtins / folder / "Cargo.toml").read_text())["package"]
        key = meta["name"], meta["version"]
        components[key] = Component(*key, meta["license"], set(TARGETS.values()), read_texts(directory, ["LICENSE.txt"]))


# vpk builds its own std. Its binaries can contain different versions from
# both the Velopack lock file and our toolchain. Pin the fallback licence sources.
VELOPACK_STD = {
    "1.2.161": {
        ("rustc-demangle", "0.1.28"): (
            "1fd8a3e2a25e6cb5a75cf7806dc0c421cfd94465",
            "378f5840b258e2779c39418f3f2d7b2ba96f1c7917dd6be0713f88305dbda397",
        ),
        ("hashbrown", "0.17.1"): (
            "c62a63a61b7caf2de8f9ecb7b06a66b0ab6bdf3d",
            "ff8f68cb076caf8cefe7a6430d4ac086ce6af2ca8ce2c4e5a2004d4552ef52a2",
        ),
    },
}


def velopack_standard_library(components):
    version = vpk_version()
    if version not in VELOPACK_STD:
        fail(f"review the standard library crates in Velopack {version}")
    for key, (commit, mit_digest) in VELOPACK_STD[version].items():
        if key not in components:
            url = f"https://raw.githubusercontent.com/rust-lang/{key[0]}/{commit}/"
            apache_digest = "a60eea817514531668d7e00765731449fe14d059d3249e0bc93b36de45f759f2"
            texts = [
                ("LICENSE-APACHE", normalize(download(url + "LICENSE-APACHE", apache_digest))),
                ("LICENSE-MIT", normalize(download(url + "LICENSE-MIT", mit_digest))),
            ]
            components[key] = Component(*key, "MIT OR Apache-2.0", texts=texts)
        components[key].platforms.add(WINDOWS)


def sparkle():
    version = re.search(r"Sparkle-(\d+\.\d+\.\d+)\.zip", Path("mac/sparkle.sh").read_text())
    text = Path("mac/build/Sparkle/LICENSE")
    if not version or not text.is_file():
        fail("run mac/sparkle.sh first")
    return Component("Sparkle", version[1], "MIT", {"macOS"}, read_texts(text.parent, ["LICENSE"]))


INDEX = "Components:"
LABEL = re.compile(r"(\S+) (\S+) \((.*); ([A-Za-z]+(?:, [A-Za-z]+)*)\)")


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
        "",
        # Ends at the first blank line, before any licence text, so scripts can read it.
        INDEX,
        *sorted({c.label() for c in components}, key=str.lower),
    ]
    order = sorted(groups.items(), key=lambda item: (min(u.lower() for u in item[1]), item[0]))
    for text, users in order:
        lines += ["", "=" * 80, *sorted(users, key=str.lower), "-" * 80, text]
    return "\n".join(lines) + "\n"


def listed_components(notices):
    """(name, version) of every component in the index of rendered notices that ships on Windows."""
    lines = notices.splitlines()
    if INDEX not in lines:
        fail(f"the notices have no {INDEX!r} index")
    start = lines.index(INDEX) + 1
    end = lines.index("", start) if "" in lines[start:] else len(lines)
    listed = set()
    for line in lines[start:end]:
        match = LABEL.fullmatch(line)
        if not match:
            fail(f"cannot read the notices index line {line!r}")
        if WINDOWS in match[4].split(", "):
            listed.add((match[1], match[2]))
    return listed


def deps_assets(deps):
    """Publish path -> (library, version, type) for every file a deps.json places."""
    assets = {}
    for library, groups in deps["targets"][deps["runtimeTarget"]["name"]].items():
        kind = deps["libraries"][library]["type"]
        name, version = library.split("/")
        source = (name.removeprefix("runtimepack."), version, kind)
        for group in ("runtime", "native"):
            for path in groups.get(group, {}):
                assets[path.rsplit("/", 1)[-1]] = source
        for path, resource in groups.get("resources", {}).items():
            assets[f"{resource['locale']}/{path.rsplit('/', 1)[-1]}"] = source
    return assets


def publish_problems(publish, vendor, notices):
    """What the notices do not cover in a Windows publish folder and Velopack's programs."""
    listed = listed_components(notices)
    names = {name for name, _ in listed}
    assets = deps_assets(json.loads((publish / "Draupnir.Paste.deps.json").read_text("utf-8")))
    problems = []
    for path in sorted(p for p in publish.rglob("*") if p.is_file()):
        relative = path.relative_to(publish).as_posix()
        if relative in assets:
            name, version, kind = assets[relative]
            if kind != "project" and (name, version) not in listed:
                problems.append(f"{relative} comes from {name} {version}, which is not listed")
        elif relative in PUBLISH_FILES:
            source = PUBLISH_FILES[relative]
            if source is not None and source not in names:
                problems.append(f"{relative} comes from {source}, which is not listed")
        else:
            problems.append(f"{relative} has no known source; add it to PUBLISH_FILES")
    for program in VELOPACK_PROGRAMS:
        path = vendor / program
        if not path.is_file():
            problems.append(f"Velopack program {path} is missing")
            continue
        for name, version in sorted(set(CRATE_PATH.findall(path.read_bytes()))):
            crate = (name.decode(), version.decode())
            if crate not in listed:
                problems.append(f"Velopack's {program} contains crate {crate[0]} {crate[1]}, which is not listed")
    return problems


def check_publish():
    version = vpk_version()
    vendor = Path("windows/bin/tools/.store/vpk") / version / "vpk" / version / "vendor"
    problems = publish_problems(Path("windows/bin/publish"), vendor, NOTICES.read_text("utf-8"))
    if problems:
        fail(f"{NOTICES} does not cover the Windows release:\n" + "\n".join(problems))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", action="store_true", help="fail if the committed file is stale")
    mode.add_argument(
        "--check-publish",
        action="store_true",
        help="fail if the committed file misses something windows/pack.ps1 shipped",
    )
    args = parser.parse_args()
    if args.check_publish:
        check_publish()
        return
    notices = render(crates() + nuget() + [sparkle()])
    if not args.check:
        NOTICES.write_text(notices, "utf-8")
        return
    current = NOTICES.read_text("utf-8") if NOTICES.is_file() else ""
    if current != notices:
        diff = difflib.unified_diff(current.splitlines(), notices.splitlines(), lineterm="", n=0)
        print("\n".join(list(diff)[:60]), file=sys.stderr)
        fail(f"{NOTICES} is stale; run python3 scripts/notices.py and commit the result")


if __name__ == "__main__":
    os.chdir(Path(__file__).resolve().parents[1])
    main()
