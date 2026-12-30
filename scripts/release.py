"""Package a local test build, check versions, or prepare an explicitly reviewed desktop draft."""

import argparse
import base64
import binascii
import fnmatch
import hashlib
import json
import os
import plistlib
import re
import select
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import tomllib
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

from windows_payload import BRIDGE, DEPS, projection_problems

BUILD = Path("mac/build")
APP = BUILD / "Build/Products/Release/Draupnir.app"
# Each desktop platform has its own update signing key, so a leaked or lost key affects one
# platform only. These are the default Keychain accounts on the signing Mac.
ACCOUNTS = {"mac": "draupnir-paste-mac", "windows": "draupnir-paste-windows"}
APP_NAME = "Draupnir Paste"
MANIFEST = "release-manifest.json"
NOTICES = "THIRD_PARTY_NOTICES.txt"
# Texts every distributed app carries byte for byte as committed.
SHIPPED_TEXTS = (NOTICES, "LICENSE")
PACKAGE_ID = "Draupnir.Paste"
WINDOWS_CHANNEL = "win"
WINDOWS_FEED = f"releases.{WINDOWS_CHANNEL}.json"
# vpk also writes its build cache and a legacy Squirrel feed. Releases publish neither.
WINDOWS_UNPUBLISHED = {f"assets.{WINDOWS_CHANNEL}.json", "RELEASES"}
# Files the Windows package must contain under lib/app, besides the shipped texts.
WINDOWS_APP_FILES = (
    f"{PACKAGE_ID}.exe",
    f"{PACKAGE_ID}.dll",
    "draupnir.exe",
    "draupnir_paste_core.dll",
    BRIDGE,
    DEPS,
)
# The Windows client refuses larger packages too.
MAX_PACKAGE_SIZE = 512 * 1024**2
NUSPEC = "{http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd}"
# Velopack's updater and launcher inside lib/app, which the portable layout moves to the root.
UPDATER = "Squirrel.exe"
STUB_SUFFIX = "_ExecutionStub.exe"
# Velopack's SetupBundle marker: the package offset and length (two little-endian int64)
# precede it, and the package is appended to the end of Setup.exe.
SETUP_BUNDLE_SIGNATURE = bytes.fromhex(
    "94f0b17b6893e02937eb34ef53aae7d42b54f5707ef5d6f57854983e5e94ed7d"
)
SPARKLE = "{http://www.andymatuschak.org/xml-namespaces/sparkle}"
# DER prefix of an Ed25519 SubjectPublicKeyInfo. The raw 32-byte key follows it.
ED25519_SPKI = bytes.fromhex("302a300506032b6570032100")
# DER prefix of an Ed25519 PKCS #8 private key. The raw 32-byte seed follows it.
ED25519_PKCS8 = bytes.fromhex("302e020100300506032b657004220420")


def run(*args):
    subprocess.run(args, check=True)


def output(*args):
    return subprocess.check_output(args, text=True).strip()


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def build_number(version):
    """Derive CFBundleVersion from the version so every release raises it: 1.2.3 -> 10203."""
    match = re.fullmatch(r"(\d+)\.(\d+)\.(\d+)", version)
    require(match, f"Expected a three-part release version, not {version!r}")
    major, minor, patch = (int(part) for part in match.groups())
    require(minor < 100 and patch < 100, "Keep minor and patch versions below 100")
    return major * 10000 + minor * 100 + patch


def project_setting(path, name):
    values = re.findall(rf'^\s*{name}:\s*"?([^"\s]+)"?\s*$', path.read_text(), re.MULTILINE)
    require(len(values) == 1, f"Expected exactly one {name} in {path}")
    return values[0]


def check_versions(root=Path(".")):
    """Return the workspace version after checking that every copy of it agrees."""
    cargo = tomllib.loads((root / "Cargo.toml").read_text())
    version = cargo["workspace"]["package"]["version"]
    build = str(build_number(version))
    for crate in ("core", "cli"):
        package = tomllib.loads((root / crate / "Cargo.toml").read_text())["package"]
        require(
            package["version"] == {"workspace": True},
            f"{crate}/Cargo.toml must use version.workspace = true",
        )
    for project in ("mac/project.yml", "ios/project.yml"):
        require(
            project_setting(root / project, "MARKETING_VERSION") == version,
            f"{project}: set MARKETING_VERSION to {version}",
        )
        require(
            project_setting(root / project, "CURRENT_PROJECT_VERSION") == build,
            f"{project}: set CURRENT_PROJECT_VERSION to {build}",
        )
    return version


def decode(value, size, what):
    try:
        raw = base64.b64decode(value, validate=True)
    except binascii.Error:
        raw = b""
    require(len(raw) == size, f"Expected {what} as standard Base64 of {size} bytes")
    return raw


def update_key_path(platform):
    return Path(f"assets/update-public-key-{platform}.txt")


def update_key(platform, root=Path(".")):
    """The committed Ed25519 public key that the platform's app trusts for updates."""
    path = root / update_key_path(platform)
    require(
        path.is_file(),
        f"Commit the {platform} update public key to {update_key_path(platform)} (docs/releases.md)",
    )
    key = path.read_text().strip()
    decode(key, 32, "the update public key")
    return key


def openssl():
    """OpenSSL 3 or newer. The LibreSSL that ships with macOS cannot verify Ed25519."""
    path = shutil.which("openssl")
    match = path and re.match(r"OpenSSL (\d+)\.", output(path, "version"))
    require(match and int(match[1]) >= 3, "Put OpenSSL 3 or newer first on PATH")
    return path


def check_key_backup(platform, backup, root=Path(".")):
    """Check that a backed-up private key belongs to the committed public key.

    backup is what Sparkle stores in the Keychain: standard Base64 of the 32-byte seed. The seed
    reaches OpenSSL through a pipe only, and nothing derived from it but the public key is shown.
    """
    committed = update_key(platform, root)
    seed = decode(backup.strip(), 32, f"the {platform} key backup")
    der = subprocess.run(
        [openssl(), "pkey", "-inform", "DER", "-pubout", "-outform", "DER"],
        input=ED25519_PKCS8 + seed,
        capture_output=True,
        check=True,
    ).stdout
    require(der[: len(ED25519_SPKI)] == ED25519_SPKI, "OpenSSL returned an unexpected public key")
    derived = base64.b64encode(der[len(ED25519_SPKI) :]).decode()
    require(
        derived == committed,
        f"The backup's public key {derived} does not match {update_key_path(platform)}",
    )
    print(f"The {platform} key backup matches {update_key_path(platform)}")


def verify_signature(key, path, signature):
    """Check a Base64 Ed25519 signature over the exact bytes of path, as the apps do."""
    der = ED25519_SPKI + decode(key, 32, "the update public key")
    pem = (
        f"-----BEGIN PUBLIC KEY-----\n{base64.b64encode(der).decode()}\n-----END PUBLIC KEY-----\n"
    )
    with tempfile.TemporaryDirectory() as temp:
        key_file = Path(temp) / "update.pem"
        key_file.write_text(pem)
        signature_file = Path(temp) / "signature"
        signature_file.write_bytes(decode(signature, 64, f"the signature of {path.name}"))
        command = ["pkeyutl", "-verify", "-pubin", "-inkey", key_file, "-rawin", "-in", path]
        result = subprocess.run(
            [openssl(), *command, "-sigfile", signature_file],
            check=False,
            capture_output=True,
            text=True,
        )
    require(result.returncode == 0, f"{path.name} does not verify against the update key")


def signature_path(path):
    return path.with_name(path.name + ".sig")


def sign_updates(files, signer):
    """Write each file's Base64 Ed25519 signature to <file>.sig and return those paths."""
    signatures = []
    for path in files:
        with signature_path(path).open("x") as out:
            out.write(signer(path) + "\n")
        signatures.append(signature_path(path))
    return signatures


def verify_updates(files, key):
    for path in files:
        require(signature_path(path).is_file(), f"Missing signature for {path.name}")
        verify_signature(key, path, signature_path(path).read_text().strip())


def windows_asset_names(version):
    """The files a Windows release publishes, by role, as vpk names them."""
    return {
        "feed": WINDOWS_FEED,
        "package": f"{PACKAGE_ID}-{version}-full.nupkg",
        "setup": f"{PACKAGE_ID}-{WINDOWS_CHANNEL}-Setup.exe",
        "portable": f"{PACKAGE_ID}-{WINDOWS_CHANNEL}-Portable.zip",
    }


def windows_candidate(directory, version):
    """Return the CI Windows output's published files by role, after checking the file set."""
    names = windows_asset_names(version)
    present = {path.name for path in directory.iterdir()}
    missing = set(names.values()) - present
    require(not missing, f"The Windows candidate lacks {sorted(missing)}")
    unexpected = present - set(names.values()) - WINDOWS_UNPUBLISHED
    require(not unexpected, f"Unexpected files in the Windows candidate: {sorted(unexpected)}")
    files = {role: directory / name for role, name in names.items()}
    check_windows_feed(files["feed"], files["package"], version)
    return files


def strict_json(data, what):
    """Parse JSON, refusing duplicate keys, which parsers resolve differently."""

    def unique(pairs):
        keys = [key for key, _ in pairs]
        require(len(keys) == len(set(keys)), f"{what} repeats a key")
        return dict(pairs)

    try:
        return json.loads(data, object_pairs_hook=unique)
    except (json.JSONDecodeError, UnicodeDecodeError):
        raise SystemExit(f"{what} is not valid JSON") from None


def check_windows_feed(feed, package, version):
    """The feed must describe exactly the one full package, as vpk writes it."""
    assets = strict_json(feed.read_bytes(), WINDOWS_FEED)
    require(
        isinstance(assets, dict)
        and list(assets) == ["Assets"]
        and isinstance(assets["Assets"], list)
        and len(assets["Assets"]) == 1,
        f"{WINDOWS_FEED} must list exactly one package",
    )
    (asset,) = assets["Assets"]
    data = package.read_bytes()
    require(0 < len(data) <= MAX_PACKAGE_SIZE, f"{package.name} has an implausible size")
    expected = {
        "PackageId": PACKAGE_ID,
        "Version": version,
        "Type": "Full",
        "FileName": package.name,
        "SHA1": hashlib.sha1(data).hexdigest().upper(),
        "SHA256": hashlib.sha256(data).hexdigest().upper(),
        "Size": len(data),
    }
    require(
        isinstance(asset, dict) and asset == expected and type(asset["Size"]) is int,
        f"{WINDOWS_FEED} does not describe {package.name} exactly: expected {expected}, found {asset}",
    )


def safe_entry(name):
    """A relative zip entry name that cannot escape the folder it is extracted to."""
    parts = name.removesuffix("/").split("/")
    return not (
        name.startswith("/") or "\\" in name or ":" in name or any(p in ("", ".", "..") for p in parts)
    )


def check_nuspec(data, version):
    """The package manifest Velopack installs from must name this app and version."""
    try:
        root = ET.fromstring(data)
    except ET.ParseError:
        raise SystemExit("The Windows package manifest is not valid XML") from None
    require(root.tag == NUSPEC + "package", "Unexpected Windows package manifest")
    metadata = root.findall(NUSPEC + "metadata")
    require(len(metadata) == 1, "The Windows package manifest needs exactly one metadata element")
    expected = {
        "id": PACKAGE_ID,
        "version": version,
        "channel": WINDOWS_CHANNEL,
        "mainExe": f"{PACKAGE_ID}.exe",
        "os": "win",
        "rid": "win-x64",
    }
    for name, value in expected.items():
        found = [element.text for element in metadata[0].findall(NUSPEC + name)]
        require(found == [value], f"The Windows package manifest has {name} {found}, not {value!r}")


def update_key_attribute(key):
    """AssemblyMetadata("UpdatePublicKey", key) as an ECMA-335 custom attribute blob: prolog,
    two length-prefixed UTF-8 strings, no named arguments."""
    name, value = b"UpdatePublicKey", key.encode()
    return b"\x01\x00" + bytes([len(name)]) + name + bytes([len(value)]) + value + b"\x00\x00"


def check_windows_package(package, version, key, root=Path(".")):
    """Check the signed package's structure, identity, key and bundled texts."""
    with zipfile.ZipFile(package) as bundle:
        entries = bundle.namelist()
        require(
            len({name.lower() for name in entries}) == len(entries),
            "The Windows package repeats an entry",
        )
        require(all(map(safe_entry, entries)), "The Windows package has an unsafe entry name")
        # Velopack reads the first entry that ends in .nuspec; there must be no choice.
        manifests = [name for name in entries if name.lower().endswith(".nuspec")]
        require(
            manifests == [f"{PACKAGE_ID}.nuspec"],
            f"Expected exactly the manifest {PACKAGE_ID}.nuspec, found {manifests}",
        )
        app = {name.removeprefix("lib/app/") for name in entries if name.startswith("lib/app/")}
        missing = {*WINDOWS_APP_FILES, "sq.version", *SHIPPED_TEXTS} - app
        require(not missing, f"The Windows package lacks {sorted(missing)}")
        problems = projection_problems(entries, json.loads(bundle.read(f"lib/app/{DEPS}")))
        require(not problems, ", ".join(problems))
        nuspec = bundle.read(manifests[0])
        # The installed copy of the manifest, which the app reads its version from.
        require(
            bundle.read("lib/app/sq.version") == nuspec,
            "The Windows package's installed manifest differs from its package manifest",
        )
        check_nuspec(nuspec, version)
        for text in SHIPPED_TEXTS:
            require(
                bundle.read(f"lib/app/{text}") == (root / text).read_bytes(),
                f"The Windows package's {text} differs from the committed file",
            )
        assembly = bundle.read(f"lib/app/{PACKAGE_ID}.dll")
    attribute = update_key_attribute(key)
    require(
        assembly.count(attribute[: 3 + len(b"UpdatePublicKey")]) == 1 and attribute in assembly,
        "The Windows app does not embed exactly the committed update key",
    )


def check_setup_bundle(setup, package):
    """Setup.exe must carry exactly the signed package, where Velopack's bundle header says."""
    data = setup.read_bytes()
    at = data.find(SETUP_BUNDLE_SIGNATURE)
    require(at >= 16, f"{setup.name} has no Velopack bundle header")
    offset, length = struct.unpack("<qq", data[at - 16 : at])
    require(
        0 < offset and offset + length == len(data) and data[offset:] == package.read_bytes(),
        f"{setup.name} does not install exactly {package.name}",
    )


def check_portable(portable, package):
    """The portable ZIP must hold the package's app files in Velopack's portable layout."""
    with zipfile.ZipFile(package) as source, zipfile.ZipFile(portable) as copy:
        app = {
            name.removeprefix("lib/app/"): name
            for name in source.namelist()
            if name.startswith("lib/app/") and not name.endswith("/")
        }
        stubs = [name for name in app if name.endswith(STUB_SUFFIX)]
        require(len(stubs) == 1 and UPDATER in app, f"{package.name} lacks Velopack's launcher")
        expected = {
            ".portable": None,
            "Update.exe": app.pop(UPDATER),
            stubs[0].removesuffix(STUB_SUFFIX) + ".exe": app.pop(stubs[0]),
            **{"current/" + name: entry for name, entry in app.items()},
        }
        found = [name for name in copy.namelist() if not name.endswith("/")]
        require(
            sorted(found) == sorted(expected),
            f"{portable.name} does not have the package's files",
        )
        for name, entry in expected.items():
            content = b"" if entry is None else source.read(entry)
            require(copy.read(name) == content, f"{portable.name} differs from {package.name}: {name}")


def mac_bundle_id(root=Path(".")):
    return project_setting(root / "mac/project.yml", "PRODUCT_BUNDLE_IDENTIFIER")


def check_mac_candidate(app, info, version, key, root=Path(".")):
    require(
        info["CFBundleIdentifier"] == mac_bundle_id(root),
        f"Expected the bundle identifier {mac_bundle_id(root)} from mac/project.yml",
    )
    # Zero turns off Sparkle's recovery mode, which after 20 days of failing feed signatures
    # would read the unverified feed to tell the user about an update.
    interval = info.get("SUSignedFeedFailureExpirationInterval")
    require(
        type(interval) in (int, float) and interval == 0,
        "Set SUSignedFeedFailureExpirationInterval to 0 in mac/Info.plist",
    )
    require(
        info["CFBundleShortVersionString"] == version
        and info["CFBundleVersion"] == str(build_number(version)),
        f"Expected macOS version {version} with build {build_number(version)}",
    )
    require(
        info.get("SUPublicEDKey") == key
        and info["SURequireSignedFeed"]
        and info["SUVerifyUpdateBeforeExtraction"],
        "Expected the committed update key and mandatory Sparkle signature checks",
    )
    for text in SHIPPED_TEXTS:
        shipped = app / "Contents/Resources" / text
        require(
            shipped.is_file() and shipped.read_bytes() == (root / text).read_bytes(),
            f"The macOS app's {text} differs from the committed file",
        )


def github_releases(repo):
    """All releases including drafts, which carry no git tag until they are published."""
    pages = json.loads(output("gh", "api", "--paginate", "--slurp", f"repos/{repo}/releases"))
    return [release for page in pages for release in page]


def release_floor(releases):
    """The build number every new release must exceed: the highest of all published stable
    releases, not only the one GitHub marks latest. 0 before the first release."""
    builds = [0]
    for release in releases:
        if release["draft"] or release["prerelease"]:
            continue
        match = re.fullmatch(r"v(\d+\.\d+\.\d+)", release["tag_name"])
        require(
            match,
            f"The published release {release['tag_name']!r} is not tagged vX.Y.Z, so its build "
            "cannot be known. Inspect it before releasing.",
        )
        builds.append(build_number(match[1]))
    return max(builds)


def require_new_release(repo, tag, releases):
    """Refuse when the version already has a release, draft or tag, with advice for each."""
    for release in releases:
        if release["tag_name"] != tag:
            continue
        require(
            release["draft"],
            f"{tag} is already published. Never delete or edit a published release: installed "
            "apps may already have it. Raise the version and release again.",
        )
        raise SystemExit(
            f"A draft for {tag} exists (release ID {release['id']}, created "
            f"{release['created_at']}). If it is a stale draft from an interrupted run and was "
            f"never published, inspect it with: gh release view {tag} --repo {repo}\n"
            f"then delete exactly that draft with: gh api -X DELETE repos/{repo}/releases/"
            f"{release['id']}"
        )
    refs = json.loads(output("gh", "api", f"repos/{repo}/git/matching-refs/tags/{tag}"))
    require(
        all(ref["ref"] != "refs/tags/" + tag for ref in refs),
        f"The tag {tag} exists without a release, and GitHub would publish the draft at that tag "
        "instead of the reviewed commit. Check where it points with: git ls-remote --tags origin "
        f"{tag}. Choose a new version rather than moving a tag others may have fetched.",
    )


def sha256_file(path):
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def write_manifest(path, version, commit, files):
    """List every release asset's size and SHA-256 with the version and release commit.

    One asset per line, so a downloaded file's digest can be found with grep or Select-String.
    """
    names = [file.name for file in files]
    require(len(set(names)) == len(names), "Two release assets share a name")
    assets = [
        json.dumps({"name": f.name, "size": f.stat().st_size, "sha256": sha256_file(f)})
        for f in sorted(files, key=lambda f: f.name)
    ]
    header = json.dumps({"app": APP_NAME, "version": version, "commit": commit})[:-1]
    path.write_text(header + ', "assets": [\n  ' + ",\n  ".join(assets) + "\n]}\n")
    return path


def read_manifest(path, key):
    """The manifest's content after verifying its signature against the Windows update key."""
    verify_updates([path], key)
    manifest = strict_json(path.read_bytes(), MANIFEST)
    require(
        isinstance(manifest, dict)
        and set(manifest) == {"app", "version", "commit", "assets"}
        and manifest["app"] == APP_NAME
        and re.fullmatch(r"[0-9a-f]{40}", str(manifest["commit"]))
        and isinstance(manifest["assets"], list),
        f"Unexpected {MANIFEST}",
    )
    build_number(manifest["version"])
    for asset in manifest["assets"]:
        require(
            isinstance(asset, dict)
            and set(asset) == {"name", "size", "sha256"}
            and type(asset["size"]) is int
            and re.fullmatch(r"[0-9a-f]{64}", str(asset["sha256"])),
            f"Unexpected asset entry in {MANIFEST}: {asset}",
        )
    return manifest


def release_asset(repo, asset_id):
    """The bytes of an uploaded release asset, including a draft's."""
    endpoint = f"repos/{repo}/releases/assets/{asset_id}"
    return subprocess.run(
        ["gh", "api", "-H", "Accept: application/octet-stream", endpoint],
        capture_output=True,
        check=True,
    ).stdout


def verify_release(repo, manifest_path, key):
    """Read-only: the GitHub release for the manifest's version must hold exactly the signed
    manifest, its signature and the files it lists, byte for byte, at the manifest's commit."""
    manifest = read_manifest(manifest_path, key)
    tag = f"v{manifest['version']}"
    matches = [r for r in github_releases(repo) if r["tag_name"] == tag]
    require(len(matches) == 1, f"Expected exactly one release or draft for {tag}")
    (release,) = matches
    require(
        release["target_commitish"] == manifest["commit"],
        f"{tag} targets {release['target_commitish']}, not the signed commit {manifest['commit']}",
    )
    expected = {
        asset["name"]: (asset["size"], asset["sha256"]) for asset in manifest["assets"]
    }
    for local in (manifest_path, signature_path(manifest_path)):
        expected[local.name] = (local.stat().st_size, sha256_file(local))
    uploaded = {asset["name"]: asset for asset in release["assets"]}
    require(
        set(uploaded) == set(expected),
        f"{tag} has assets {sorted(uploaded)}, expected {sorted(expected)}",
    )
    for name, (size, digest) in sorted(expected.items()):
        asset = uploaded[name]
        data = release_asset(repo, asset["id"])
        require(
            asset["size"] == size == len(data) and hashlib.sha256(data).hexdigest() == digest,
            f"The uploaded {name} differs from the signed manifest",
        )
    state = "draft" if release["draft"] else "published release"
    print(f"The {state} {tag} matches {manifest_path}: {len(expected)} files at {manifest['commit']}")


def archive(app, path):
    run("ditto", "-c", "-k", "--keepParent", "--norsrc", app, path)


def signed_components(app):
    """Everything sign() signs, nested code first and the app last."""
    framework = app / "Contents/Frameworks/Sparkle.framework"
    version = framework / "Versions/Current"
    return [
        version / "XPCServices/Downloader.xpc",
        version / "XPCServices/Installer.xpc",
        version / "Autoupdate",
        version / "Updater.app",
        framework,
        app / "Contents/Helpers/draupnir",
        app,
    ]


def signing_keychain_args():
    """Restrict the publisher identity and notary profile to the same optional keychain."""
    path = os.environ.get("MAC_SIGNING_KEYCHAIN")
    if path is None:
        return []
    require(
        Path(path).is_absolute() and Path(path).is_file(),
        "MAC_SIGNING_KEYCHAIN must point to an existing keychain by absolute path",
    )
    return ["--keychain", path]


def sign(app, identity="-", entitlements=None):
    command = ["codesign", "--force", "--sign", identity]
    if identity != "-":
        command.extend(["--options", "runtime", "--timestamp"])
        command.extend(signing_keychain_args())
    *nested, _ = signed_components(app)
    for component in nested:
        run(*command, component)
    if entitlements:
        command.extend(["--entitlements", entitlements])
    run(*command, app)
    run("codesign", "--verify", "--strict", "--deep", app)


def candidate():
    helpers = APP / "Contents/Helpers"
    helpers.mkdir(exist_ok=True)
    shutil.copy2("target/release/draupnir", helpers)
    sign(APP)
    archive(APP, BUILD / "Draupnir.zip")


def footprint_mib(summary):
    match = re.search(r"^Physical footprint:\s+([0-9.]+)([KMGT]?)B?\s*$", summary, re.MULTILINE)
    require(match, "Missing physical footprint in vmmap summary")
    mib_per_unit = {"": 1 / 1024**2, "K": 1 / 1024, "M": 1, "G": 1024, "T": 1024**2}
    return float(match[1]) * mib_per_unit[match[2]]


def benchmark():
    temp = tempfile.mkdtemp(dir=BUILD.resolve())
    command = [APP / "Contents/MacOS/Draupnir", "--idle-probe"]
    with subprocess.Popen(
        command, stdout=subprocess.PIPE, env=dict(os.environ, TMPDIR=temp)
    ) as app:
        try:
            require(select.select([app.stdout], [], [], 30)[0], "Probe startup timed out")
            require(app.stdout.readline().strip() == b"ready", "Probe failed to initialize")
            time.sleep(5)
            rss = int(output("ps", "-o", "rss=", "-p", str(app.pid)))
            print(f"AppKit idle RSS {rss} KiB")
            # RSS counts shared system frameworks. Gate on the app's physical footprint.
            footprint = footprint_mib(output("vmmap", "-summary", str(app.pid)))
            print(f"AppKit physical footprint {footprint:.2f} MiB")
            require(0 < footprint <= 40, "Expected at most 40 MiB physical footprint")
        finally:
            app.kill()
            app.wait()
            run("/usr/bin/trash", temp)


def approved_run(repository, number, commit):
    endpoint = f"repos/{repository}/actions/runs/{number}"
    workflow = json.loads(output("gh", "api", endpoint))
    require(
        workflow["path"] == ".github/workflows/release.yml"
        and workflow["event"] == "workflow_dispatch"
        and workflow["head_branch"] == "main"
        and workflow["head_repository"]["full_name"] == repository
        and workflow["head_sha"] == commit
        and workflow["conclusion"] == "success"
        and workflow["run_attempt"] == 1,
        "Expected a successful, freshly dispatched main release run for this exact commit",
    )
    approvals = json.loads(output("gh", "api", f"{endpoint}/approvals"))
    require(
        any(
            review["state"] == "approved"
            and any(env["name"] == "release-signing" for env in review["environments"])
            for review in approvals
        ),
        "A required reviewer must approve the release-signing environment on GitHub",
    )
    return json.loads(output("gh", "api", f"{endpoint}/artifacts"))["artifacts"]


def download(repository, artifacts, name, directory):
    matches = [a for a in artifacts if a["name"] == name and not a["expired"]]
    require(len(matches) == 1, f"Expected exactly one current {name} artifact")
    item = matches[0]
    endpoint = f"repos/{repository}/actions/artifacts/{item['id']}/zip"
    package = directory / f"{name}.zip"
    with package.open("xb") as file:
        subprocess.run(["gh", "api", endpoint], stdout=file, check=True)
    with package.open("rb") as file:
        digest = hashlib.file_digest(file, "sha256").hexdigest()
    require(item["digest"] == f"sha256:{digest}", f"{name} checksum mismatch")
    with zipfile.ZipFile(package) as bundle:
        for member in bundle.namelist():
            require(re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9._-]*", member), "Unexpected artifact path")
        bundle.extractall(directory / name)
    return directory / name


def signing_team(identity):
    """The team ID at the end of a Developer ID Application identity's full name."""
    match = re.fullmatch(r"Developer ID Application: .+ \(([A-Z0-9]{10})\)", identity)
    require(
        match,
        "Set MAC_SIGNING_IDENTITY to the full name of a Developer ID Application identity, "
        "including its team ID in parentheses",
    )
    return match[1]


def expected_entitlements(team, bundle, root=Path(".")):
    """The app's entitlements as mac/Draupnir.entitlements defines them for this team and bundle."""
    source = (root / "mac/Draupnir.entitlements").read_text()
    rendered = source.replace("$(AppIdentifierPrefix)", team + ".")
    return plistlib.loads(rendered.replace("$(PRODUCT_BUNDLE_IDENTIFIER)", bundle).encode())


def check_profile(profile, team, entitlements):
    """A Developer ID profile of the signing team that grants exactly what the app claims."""
    granted = profile.get("Entitlements", {})
    require(
        profile.get("TeamIdentifier") == [team]
        and profile.get("ApplicationIdentifierPrefix") == [team]
        and granted.get("com.apple.developer.team-identifier") == team,
        f"The provisioning profile does not belong to team {team}",
    )
    require(
        profile.get("ProvisionsAllDevices") is True,
        "Expected a Developer ID provisioning profile",
    )
    for name, value in entitlements.items():
        allowed = granted.get(name)
        patterns = allowed if isinstance(allowed, list) else [allowed]
        values = value if isinstance(value, list) else [value]
        require(
            all(
                any(isinstance(p, str) and fnmatch.fnmatchcase(v, p) for p in patterns)
                for v in values
            ),
            f"The provisioning profile does not grant {name} {value}",
        )


def signature_details(component):
    return subprocess.run(
        ["codesign", "--display", "--verbose=2", component],
        capture_output=True,
        text=True,
        check=True,
    ).stderr


def check_signature(app, team, bundle, entitlements):
    """After signing: every component carries the team, and the app its identity and entitlements."""
    for component in signed_components(app):
        require(
            re.search(rf"^TeamIdentifier={team}$", signature_details(component), re.MULTILINE),
            f"{component.name} is not signed by team {team}",
        )
    require(
        re.search(rf"^Identifier={re.escape(bundle)}$", signature_details(app), re.MULTILINE),
        f"The app is not signed as {bundle}",
    )
    signed = plistlib.loads(
        subprocess.check_output(["codesign", "--display", "--entitlements", "-", "--xml", app])
    )
    require(
        signed == entitlements,
        f"The signed entitlements {signed} differ from mac/Draupnir.entitlements",
    )


def provision(app, team, bundle, work):
    """Embed the provisioning profile and return the entitlements file to sign with."""
    path = Path(os.environ["MAC_PROVISIONING_PROFILE"])
    profile = plistlib.loads(subprocess.check_output(["security", "cms", "-D", "-i", path]))
    entitlements = expected_entitlements(team, bundle)
    check_profile(profile, team, entitlements)
    shutil.copyfile(path, app / "Contents/embedded.provisionprofile")
    rendered = work / "Draupnir.entitlements"
    rendered.write_bytes(plistlib.dumps(entitlements))
    return rendered


def notarize(submission):
    """Submit and wait. Report the submission ID even when Apple rejects the build."""
    command = ["xcrun", "notarytool", "submit", submission, "--wait"]
    keychain = signing_keychain_args()
    credentials = [*keychain, "--keychain-profile", os.environ["NOTARY_PROFILE"]]
    command += [*credentials, "--output-format", "json"]
    result = subprocess.run(command, check=False, capture_output=True, text=True)
    try:
        reply = json.loads(result.stdout)
    except json.JSONDecodeError:
        raise SystemExit(
            f"notarytool exited {result.returncode}: {result.stderr.strip()}"
        ) from None
    print(f"Notarization submission {reply.get('id')}: {reply.get('status')}")
    if result.returncode == 0 and reply.get("status") == "Accepted":
        return
    identifier = reply.get("id")
    require(identifier, "Notarization failed without a submission ID")
    if not keychain:
        raise SystemExit(
            f'Notarization failed. Inspect: xcrun notarytool log {identifier} '
            '--keychain-profile "$NOTARY_PROFILE"'
        )
    # A temporary keychain may be destroyed as soon as the draft command exits.
    log = submission.with_name("notarization-log.json")
    try:
        diagnostic = subprocess.run(
            ["xcrun", "notarytool", "log", identifier, *credentials],
            capture_output=True, timeout=60, check=True,
        )
        with log.open("xb") as file:
            file.write(diagnostic.stdout)
    except (OSError, subprocess.SubprocessError) as error:
        raise SystemExit(f"Notarization failed for {identifier}. Could not save the log: {error}") from None
    raise SystemExit(f"Notarization failed for {identifier}. Inspect {log}")


def sign_and_notarize(app, identity, team, bundle, entitlements, work):
    """Sign with the provisioned entitlements, check the result, notarize and staple."""
    sign(app, identity, entitlements)
    check_signature(app, team, bundle, expected_entitlements(team, bundle))
    submission = work / "submit.zip"
    archive(app, submission)
    notarize(submission)
    run("xcrun", "stapler", "staple", app)
    run("xcrun", "stapler", "validate", app)
    run("spctl", "--assess", "--type", "execute", app)


def sparkle_signer(tools, platform, use_gopass):
    """Check the selected key before notarization and reuse it for this platform only."""
    secret = None
    if use_gopass:
        result = subprocess.run(
            ["gopass", "show", "-o", f"draupnir/update-key-{platform}"],
            stdin=subprocess.DEVNULL, capture_output=True, check=True,
        )
        secret = result.stdout.strip()
        check_key_backup(platform, secret)
        source = ["--ed-key-file", "-"]
    else:
        account = ACCOUNTS[platform]
        source = ["--account", account]
        require(
            output(tools / "generate_keys", *source, "-p") == update_key(platform),
            f"The Keychain key {account} does not match {update_key_path(platform)}. "
            "Installed apps would reject its signatures.",
        )

    def invoke(tool, *args):
        # Capture diagnostics so a tool error cannot echo key material to the terminal.
        result = subprocess.run(
            [tools / tool, *source, *args], input=secret, capture_output=True, check=True,
        )
        return result.stdout.strip()

    return invoke


def appcast(app, sparkle, assets, prefix, version):
    update = assets / f"Draupnir-{version}-macos-arm64.zip"
    archive(app, update)
    sparkle("generate_appcast", "--download-url-prefix", prefix, assets)
    feed = assets / "appcast.xml"
    sparkle("sign_update", "--verify", feed)
    enclosure = ET.parse(feed).find("./channel/item/enclosure")
    require(
        enclosure is not None and enclosure.get("url") == prefix + update.name,
        "Unexpected Sparkle download URL",
    )
    signature = enclosure.get(SPARKLE + "edSignature")
    require(signature, "Sparkle did not sign the update archive. Check the app's public key.")
    sparkle("sign_update", "--verify", update, signature)
    return [feed, update]


def draft(number, use_gopass):
    require(not os.environ.get("CI"), "Signing is local only")
    require(not output("git", "status", "--porcelain"), "Use a clean checkout")
    identity = os.environ["MAC_SIGNING_IDENTITY"]
    team = signing_team(identity)
    commit = output("git", "rev-parse", "HEAD")
    version = check_versions()
    keys = {platform: update_key(platform) for platform in ACCOUNTS}
    openssl()
    repo = output("gh", "repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner")
    base = f"https://github.com/{repo}/releases/"
    feed = base + "latest/download/appcast.xml"
    require(
        plistlib.loads(Path("mac/Info.plist").read_bytes())["SUFeedURL"] == feed,
        "Unexpected repository",
    )
    tag = f"v{version}"
    releases = github_releases(repo)
    require_new_release(repo, tag, releases)
    floor = release_floor(releases)
    require(
        build_number(version) > floor,
        f"Build {build_number(version)} must exceed {floor}, the highest published release",
    )
    artifacts = approved_run(repo, number, commit)
    Path("target").mkdir(exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix=f"release-{number}-", dir="target")).resolve()
    print(f"Staging in {work}")
    mac = download(repo, artifacts, "macos-arm64", work)
    windows = download(repo, artifacts, "windows-x64", work)
    run("ditto", "-x", "-k", mac / "Draupnir.zip", mac)
    app = mac / "Draupnir.app"
    run("codesign", "--verify", "--strict", "--deep", app)
    info = plistlib.loads((app / "Contents/Info.plist").read_bytes())
    require(info["SUFeedURL"] == feed, "Unexpected feed URL in the candidate")
    check_mac_candidate(app, info, version, keys["mac"])
    candidate = windows_candidate(windows, version)
    check_windows_package(candidate["package"], version, keys["windows"])
    check_setup_bundle(candidate["setup"], candidate["package"])
    check_portable(candidate["portable"], candidate["package"])
    updates = [candidate["feed"], candidate["package"]]
    files = [candidate[role] for role in ("setup", "portable", "feed", "package")]
    sparkle = work / "sparkle"
    run("mac/sparkle.sh", sparkle)
    tools = sparkle / "bin"
    mac_signer = sparkle_signer(tools, "mac", use_gopass)
    windows_signer = sparkle_signer(tools, "windows", use_gopass)
    entitlements = provision(app, team, info["CFBundleIdentifier"], work)
    require(
        input(f"Type {tag} to sign {commit}, notarize and upload a GitHub draft: ") == tag,
        "Cancelled",
    )
    sign_and_notarize(app, identity, team, info["CFBundleIdentifier"], entitlements, work)
    assets = work / "assets"
    assets.mkdir()
    files.extend(appcast(app, mac_signer, assets, base + f"download/{tag}/", version))

    def sign_windows(path):
        signature = windows_signer("sign_update", "-p", path)
        decode(signature, 64, "Windows update signature")
        return signature.decode("ascii")

    files.extend(sign_updates(updates, sign_windows))
    verify_updates(updates, keys["windows"])
    manifest = write_manifest(assets / MANIFEST, version, commit, files)
    files.extend([manifest, *sign_updates([manifest], sign_windows)])
    read_manifest(manifest, keys["windows"])
    # Signing and notarizing take a while; make sure nothing claimed the version meanwhile.
    require_new_release(repo, tag, github_releases(repo))
    run(
        "gh",
        "release",
        "create",
        tag,
        "--repo",
        repo,
        "--draft",
        "--target",
        commit,
        "--title",
        f"{APP_NAME} {version}",
        "--generate-notes",
        *files,
    )
    verify_release(repo, manifest, keys["windows"])
    print(f"Before publishing, run: python3 scripts/release.py verify {manifest}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("candidate")
    commands.add_parser("benchmark")
    commands.add_parser("versions", help="check version copies and print the version")
    prepare = commands.add_parser("draft")
    prepare.add_argument("run_id", type=int)
    prepare.add_argument("--gopass", action="store_true", help="use encrypted gopass update keys")
    commands.add_parser(
        "verify", help="compare a GitHub release with the signed local manifest (read-only)"
    ).add_argument("manifest", type=Path)
    commands.add_parser(
        "check-key-backup", help="read a backed-up private key from a pipe and check it"
    ).add_argument("platform", choices=sorted(ACCOUNTS))
    args = parser.parse_args()
    if args.command == "verify":
        args.manifest = args.manifest.resolve()  # relative to where the command was run
    os.chdir(Path(__file__).resolve().parents[1])
    if args.command == "candidate":
        candidate()
    elif args.command == "benchmark":
        benchmark()
    elif args.command == "versions":
        print(check_versions())
    elif args.command == "verify":
        openssl()
        repo = output("gh", "repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner")
        verify_release(repo, args.manifest, update_key("windows"))
    elif args.command == "check-key-backup":
        require(not sys.stdin.isatty(), "Pipe the backup in; typing it would show it on screen")
        check_key_backup(args.platform, sys.stdin.read())
    else:
        draft(args.run_id, args.gopass)
