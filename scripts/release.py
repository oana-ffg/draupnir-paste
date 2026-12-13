"""Package a local test build or prepare an explicitly reviewed desktop draft."""

import argparse
import hashlib
import json
import os
import plistlib
import re
import select
import shutil
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

BUILD = Path("mac/build")
APP = BUILD / "Build/Products/Release/Draupnir.app"
ACCOUNT = "draupnir-paste"


def run(*args):
    subprocess.run(args, check=True)


def output(*args):
    return subprocess.check_output(args, text=True).strip()


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def archive(app, path):
    run("ditto", "-c", "-k", "--keepParent", "--norsrc", app, path)


def sign(app, identity="-", entitlements=None):
    framework = app / "Contents/Frameworks/Sparkle.framework"
    version = framework / "Versions/Current"
    command = ["codesign", "--force", "--sign", identity]
    if identity != "-":
        command.extend(["--options", "runtime", "--timestamp"])
    for component in (
        version / "XPCServices/Downloader.xpc",
        version / "XPCServices/Installer.xpc",
        version / "Autoupdate",
        version / "Updater.app",
        framework,
        app / "Contents/Helpers/draupnir",
    ):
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


def provision(app, info, work):
    profile = Path(os.environ["MAC_PROVISIONING_PROFILE"])
    metadata = plistlib.loads(subprocess.check_output(["security", "cms", "-D", "-i", profile]))
    bundle = info["CFBundleIdentifier"]
    prefix = metadata["ApplicationIdentifierPrefix"][0] + "."
    app_id = metadata["Entitlements"]["com.apple.application-identifier"]
    require(
        app_id == prefix + bundle and metadata.get("ProvisionsAllDevices"),
        "Expected a matching Developer ID distribution profile",
    )
    shutil.copyfile(profile, app / "Contents/embedded.provisionprofile")
    source = Path("mac/Draupnir.entitlements").read_text()
    entitlements = work / "Draupnir.entitlements"
    entitlements.write_text(
        source.replace("$(AppIdentifierPrefix)", prefix).replace(
            "$(PRODUCT_BUNDLE_IDENTIFIER)", bundle
        )
    )
    return entitlements


def sign_and_notarize(app, info, work, tools):
    identity = os.environ["MAC_SIGNING_IDENTITY"]
    require(
        identity.startswith("Developer ID Application: "),
        "Select a Developer ID Application identity",
    )
    entitlements = provision(app, info, work)
    info["SUPublicEDKey"] = output(tools / "generate_keys", "--account", ACCOUNT, "-p")
    require(
        info["SUPublicEDKey"]
        and info["SURequireSignedFeed"]
        and info["SUVerifyUpdateBeforeExtraction"],
        "Expected a public key and mandatory Sparkle signature checks",
    )
    (app / "Contents/Info.plist").write_bytes(plistlib.dumps(info, fmt=plistlib.FMT_BINARY))
    sign(app, identity, entitlements)
    submission = work / "submit.zip"
    archive(app, submission)
    result = json.loads(
        output(
            "xcrun",
            "notarytool",
            "submit",
            submission,
            "--wait",
            "--keychain-profile",
            os.environ["NOTARY_PROFILE"],
            "--output-format",
            "json",
        )
    )
    require(
        result["status"] == "Accepted", f"Notarization failed. Inspect submission {result['id']}"
    )
    run("xcrun", "stapler", "staple", app)
    run("xcrun", "stapler", "validate", app)
    run("spctl", "--assess", "--type", "execute", app)


def appcast(app, tools, assets, prefix, version):
    update = assets / f"Draupnir-{version}-macos-arm64.zip"
    archive(app, update)
    run(tools / "generate_appcast", "--account", ACCOUNT, "--download-url-prefix", prefix, assets)
    feed = assets / "appcast.xml"
    verify = [tools / "sign_update", "--account", ACCOUNT, "--verify"]
    run(*verify, feed)
    enclosure = ET.parse(feed).find("./channel/item/enclosure")
    require(
        enclosure is not None and enclosure.get("url") == prefix + update.name,
        "Unexpected Sparkle download URL",
    )
    run(
        *verify,
        update,
        enclosure.attrib["{http://www.andymatuschak.org/xml-namespaces/sparkle}edSignature"],
    )
    return [feed, update]


def draft(number):
    require(not os.environ.get("CI"), "Signing is local only")
    require(not output("git", "status", "--porcelain"), "Use a clean checkout")
    commit = output("git", "rev-parse", "HEAD")
    repo = output("gh", "repo", "view", "--json", "nameWithOwner", "--jq", ".nameWithOwner")
    base = f"https://github.com/{repo}/releases/"
    feed = base + "latest/download/appcast.xml"
    require(
        plistlib.loads(Path("mac/Info.plist").read_bytes())["SUFeedURL"] == feed,
        "Unexpected repository",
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
    version = info["CFBundleShortVersionString"]
    require(
        info["SUFeedURL"] == feed and re.fullmatch(r"\d+\.\d+\.\d+", version),
        "Check candidate version and feed URL",
    )
    files = sorted(windows.glob("*"))
    require(
        any(p.name.endswith(f"-{version}-full.nupkg") for p in files)
        and any(p.match("releases.*.json") for p in files)
        and any(p.match("*Setup.exe") for p in files),
        "Incomplete or mismatched Windows package",
    )
    tag = f"v{version}"
    refs = json.loads(output("gh", "api", f"repos/{repo}/git/matching-refs/tags/{tag}"))
    require(all(ref["ref"] != "refs/tags/" + tag for ref in refs), "Tag already exists")
    require(
        input(f"Type {tag} to sign {commit}, notarize and upload a GitHub draft: ") == tag,
        "Cancelled",
    )
    sparkle = work / "sparkle"
    run("mac/sparkle.sh", sparkle)
    tools = sparkle / "bin"
    sign_and_notarize(app, info, work, tools)
    assets = work / "assets"
    assets.mkdir()
    files.extend(appcast(app, tools, assets, base + f"download/{tag}/", version))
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
        f"Draupnir Paste {version}",
        "--generate-notes",
        *files,
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("candidate")
    commands.add_parser("benchmark")
    commands.add_parser("draft").add_argument("run_id", type=int)
    args = parser.parse_args()
    os.chdir(Path(__file__).resolve().parents[1])
    if args.command == "candidate":
        candidate()
    elif args.command == "benchmark":
        benchmark()
    else:
        draft(args.run_id)
