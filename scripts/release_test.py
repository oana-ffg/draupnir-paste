"""Regression tests for the release checks. Signs only with throwaway keys; no network."""

import base64
import hashlib
import io
import json
import os
import plistlib
import struct
import subprocess
import tempfile
import unittest
import warnings
import zipfile
from pathlib import Path
from typing import ClassVar
from unittest.mock import patch

import release


class Footprint(unittest.TestCase):
    def test_idle_footprint(self):
        summary = "Physical footprint:      13.9M\nPhysical footprint (peak): 47.8M"
        self.assertEqual(release.footprint_mib(summary), 13.9)
        self.assertEqual(release.footprint_mib("Physical footprint: 1024K"), 1)
        self.assertEqual(release.footprint_mib("Physical footprint: 1G"), 1024)
        with self.assertRaises(SystemExit):
            release.footprint_mib("Physical footprint (peak): 47.8M")


class SigningGate(unittest.TestCase):
    workflow: ClassVar = {
        "path": ".github/workflows/release.yml",
        "event": "workflow_dispatch",
        "head_branch": "main",
        "head_repository": {"full_name": "upstream/project"},
        "head_sha": "a" * 40,
        "conclusion": "success",
        "run_attempt": 1,
    }
    approval: ClassVar = {"state": "approved", "environments": [{"name": "release-signing"}]}

    def review(self, workflow, approvals):
        responses = [json.dumps(body) for body in (workflow, approvals, {"artifacts": [1]})]
        with patch.object(release, "output", side_effect=responses):
            return release.approved_run("upstream/project", 1, self.workflow["head_sha"])

    def test_exact_run(self):
        self.assertEqual(self.review(self.workflow, [self.approval]), [1])

    def test_run_mismatch(self):
        for key, value in {
            "event": "pull_request",
            "path": ".github/workflows/ci.yml",
            "head_branch": "feature",
            "head_repository": {"full_name": "fork/project"},
            "head_sha": "b" * 40,
            "conclusion": "failure",
            "run_attempt": 2,
        }.items():
            with self.subTest(field=key), self.assertRaises(SystemExit):
                self.review({**self.workflow, key: value}, [self.approval])

    def test_unreviewed_or_rejected(self):
        for reviews in (
            [],
            [{**self.approval, "state": "rejected"}],
            [{**self.approval, "environments": [{"name": "other"}]}],
        ):
            with self.subTest(reviews=reviews), self.assertRaises(SystemExit):
                self.review(self.workflow, reviews)

    def test_corrupt_download_rejected_before_extraction(self):
        artifact = {
            "name": "macos-arm64",
            "id": 1,
            "digest": "sha256:" + "0" * 64,
            "expired": False,
        }
        with (
            patch.object(Path, "open", side_effect=[io.BytesIO(), io.BytesIO(b"corrupt")]),
            patch.object(release.subprocess, "run"),
            self.assertRaisesRegex(SystemExit, "checksum"),
        ):
            release.download("upstream/project", [artifact], "macos-arm64", Path("."))


def openssl(*args, data=None):
    return subprocess.run(["openssl", *args], input=data, capture_output=True, check=True).stdout


class Throwaway:
    """An Ed25519 key pair generated for one test, used the way Sparkle's sign_update signs."""

    def __init__(self, directory):
        self.private = directory / f"key-{os.urandom(4).hex()}.pem"
        openssl("genpkey", "-algorithm", "ed25519", "-out", str(self.private))
        der = openssl("pkey", "-in", str(self.private), "-pubout", "-outform", "DER")
        self.public = base64.b64encode(der[-32:]).decode()
        # What Sparkle keeps in the Keychain: Base64 of the 32-byte seed.
        seed = openssl("pkey", "-in", str(self.private), "-outform", "DER")[-32:]
        self.keychain_secret = base64.b64encode(seed).decode()

    def sign(self, path):
        command = ["pkeyutl", "-sign", "-inkey", str(self.private), "-rawin", "-in", str(path)]
        return base64.b64encode(openssl(*command)).decode()


def nuspec(version="0.2.0", **changes):
    """A package manifest in the form vpk 1.2.161 writes."""
    fields = {
        "id": "Draupnir.Paste",
        "title": "Draupnir Paste",
        "description": "Draupnir Paste",
        "authors": "Draupnir contributors",
        "version": version,
        "channel": "win",
        "mainExe": "Draupnir.Paste.exe",
        "os": "win",
        "rid": "win-x64",
        "runtimeDependencies": "net10-x64-desktop,vcredist143-x64",
        "shortcutLocations": "Desktop,StartMenuRoot",
        "machineArchitecture": "x64",
        **changes,
    }
    body = "".join(f"<{name}>{value}</{name}>\n" for name, value in fields.items() if value)
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">\n'
        f"<metadata>\n{body}</metadata>\n</package>"
    ).encode()


class Candidate:
    """A Windows candidate laid out as vpk 1.2.161 writes it, with stand-in binaries."""

    def __init__(self, directory, key, root, version="0.2.0"):
        self.version = version
        self.files = {
            role: directory / name for role, name in release.windows_asset_names(version).items()
        }
        self.app = {
            "Draupnir.Paste.exe": b"MZ app",
            "Draupnir.Paste.dll": b"MZ assembly " + release.update_key_attribute(key) + b" end",
            "draupnir.exe": b"MZ cli",
            "draupnir_paste_core.dll": b"MZ core",
            "draupnir_windows.dll": b"MZ bindings",
            "Draupnir.Paste.deps.json": b'{"libraries": {}}',
            "Squirrel.exe": b"MZ updater",
            "Draupnir Paste_ExecutionStub.exe": b"MZ launcher",
            "tessdata/eng.traineddata": os.urandom(256),
            **{text: (root / text).read_bytes() for text in release.SHIPPED_TEXTS},
        }
        self.write_package()
        for name in release.WINDOWS_UNPUBLISHED:
            (directory / name).write_text("{}")

    def write_package(self, manifest=None, installed=None, app=None, extra=()):
        manifest = manifest or nuspec(self.version)
        entries = [
            ("[Content_Types].xml", b"<Types/>"),
            ("Draupnir.Paste.nuspec", manifest),
            ("setup.ico", b"icon"),
            *(("lib/app/" + name, data) for name, data in (app or self.app).items()),
            ("lib/app/sq.version", installed or manifest),
            ("_rels/.rels", b"<Relationships/>"),
            *extra,
        ]
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")  # duplicate entry names are a test case
            with zipfile.ZipFile(self.files["package"], "w") as bundle:
                for name, data in entries:
                    bundle.writestr(name, data)
        self.write_setup()
        self.write_portable()
        self.write_feed()

    def write_setup(self, appended=None):
        package = self.files["package"].read_bytes() if appended is None else appended
        head, tail = b"MZ setup " + os.urandom(64), os.urandom(64)
        offset = len(head) + 16 + len(release.SETUP_BUNDLE_SIGNATURE) + len(tail)
        header = struct.pack("<qq", offset, len(package)) + release.SETUP_BUNDLE_SIGNATURE
        self.files["setup"].write_bytes(head + header + tail + package)

    def write_portable(self, **changes):
        app = dict(self.app)
        files = {
            ".portable": b"",
            "Update.exe": app.pop("Squirrel.exe"),
            "Draupnir Paste.exe": app.pop("Draupnir Paste_ExecutionStub.exe"),
            "current/sq.version": nuspec(self.version),
            **{"current/" + name: data for name, data in app.items()},
            **changes,
        }
        with zipfile.ZipFile(self.files["portable"], "w") as bundle:
            for name, data in files.items():
                if data is not None:
                    bundle.writestr(name, data)

    def asset(self):
        data = self.files["package"].read_bytes()
        return {
            "PackageId": "Draupnir.Paste",
            "Version": self.version,
            "Type": "Full",
            "FileName": self.files["package"].name,
            "SHA1": hashlib.sha1(data).hexdigest().upper(),
            "SHA256": hashlib.sha256(data).hexdigest().upper(),
            "Size": len(data),
        }

    def write_feed(self, text=None, **changes):
        asset = {key: value for key, value in {**self.asset(), **changes}.items() if value != DROP}
        feed = text or json.dumps({"Assets": [asset]}, separators=(",", ":"))
        self.files["feed"].write_text(feed)


DROP = object()


class WindowsCandidate(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        for text in release.SHIPPED_TEXTS:
            (self.root / text).write_text(f"committed {text}\n")
        self.updates = self.root / "windows"
        self.updates.mkdir()
        self.key = Throwaway(self.root)
        self.candidate = Candidate(self.updates, self.key.public, self.root)

    def check(self):
        files = release.windows_candidate(self.updates, "0.2.0")
        release.check_windows_package(files["package"], "0.2.0", self.key.public, self.root)
        release.check_setup_bundle(files["setup"], files["package"])
        release.check_portable(files["portable"], files["package"])
        return files

    def refused(self, pattern="."):
        return self.assertRaisesRegex(SystemExit, pattern)

    def test_vpk_layout_passes(self):
        files = self.check()
        self.assertEqual(files, self.candidate.files)

    def test_signed_updates_verify(self):
        updates = [self.candidate.files["feed"], self.candidate.files["package"]]
        release.sign_updates(updates, self.key.sign)
        for path in updates:
            signature = release.signature_path(path).read_text()
            self.assertTrue(signature.endswith("\n"))
            self.assertEqual(len(base64.b64decode(signature[:-1], validate=True)), 64)
        release.verify_updates(updates, self.key.public)
        with self.refused("does not verify"):
            release.verify_updates(updates, Throwaway(self.root).public)
        for path in updates:
            original = path.read_bytes()
            path.write_bytes(original + b" ")
            with self.subTest(file=path.name), self.refused("does not verify"):
                release.verify_updates(updates, self.key.public)
            path.write_bytes(original)
        release.signature_path(updates[1]).write_text("not base64\n")
        with self.refused("signature of"):
            release.verify_updates(updates, self.key.public)
        release.signature_path(updates[1]).unlink()
        with self.refused("Missing signature"):
            release.verify_updates(updates, self.key.public)

    def test_exact_file_set(self):
        (self.updates / "RELEASES").unlink()
        self.check()
        for name in ("Draupnir.Paste-0.1.0-delta.nupkg", "Draupnir.Paste-0.1.0-full.nupkg", "x"):
            (self.updates / name).write_bytes(b"x")
            with self.subTest(extra=name), self.refused("Unexpected"):
                self.check()
            (self.updates / name).unlink()
        self.candidate.files["setup"].unlink()
        with self.refused("lacks"):
            self.check()

    def test_feed_must_describe_exactly_the_package(self):
        asset = self.candidate.asset()
        for changes in (
            {"PackageId": "Other.App"},
            {"PackageId": DROP},
            {"Version": "0.1.0"},
            {"Version": "0.2.0-ci.1.gabc"},
            {"Type": "Delta"},
            {"FileName": "./" + asset["FileName"]},
            {"SHA1": "short"},
            {"SHA1": DROP},
            {"SHA256": asset["SHA256"].lower()},
            {"SHA256": "0" * 64},
            {"Size": 1},
            {"Size": float(asset["Size"])},
            {"Size": str(asset["Size"])},
            {"NotesMarkdown": "unexpected"},
        ):
            with self.subTest(changes=changes):
                self.candidate.write_feed(**changes)
                with self.refused(release.WINDOWS_FEED):
                    self.check()
        twice = json.dumps({"Assets": [asset, asset]})
        for text in (twice, '{"Assets": []}', "{", "[]"):
            with self.subTest(feed=text[:40]):
                self.candidate.write_feed(text)
                with self.refused(release.WINDOWS_FEED):
                    self.check()
        # Parsers disagree on repeated keys: Python keeps the last, others the first or refuse.
        body = json.dumps(asset)
        self.candidate.write_feed('{"Assets": [{"Version": "0.1.0", ' + body[1:] + "]}")
        with self.refused("repeats a key"):
            self.check()

    def test_package_manifest_must_match_the_feed(self):
        # The reviewer's reproduction: a feed for 0.2.0 around a package that installs 0.1.0.
        for manifest in (
            nuspec("0.1.0"),
            nuspec(id="Other.App"),
            nuspec(channel="beta"),
            nuspec(mainExe="Other.exe"),
            nuspec(rid="win-arm64"),
            nuspec(version=""),
            nuspec().replace(b"<version>", b"<version>0.2.0</version><version>"),
            b"<package>",
        ):
            with self.subTest(manifest=manifest[-160:]):
                self.candidate.write_package(manifest)
                with self.refused("manifest"):
                    self.check()
        self.candidate.write_package(installed=nuspec("0.1.0"))
        with self.refused("installed manifest"):
            self.check()

    def check_package(self):
        release.check_windows_package(
            self.candidate.files["package"], "0.2.0", self.key.public, self.root
        )

    def test_stale_sdk_reference(self):
        app = {**self.candidate.app, "Draupnir.Paste.deps.json": b'{"libraries":{"runtimepack.Microsoft.Windows.SDK.NET.Ref/1":{}}}'}
        self.candidate.write_package(app=app)
        with self.refused("Windows SDK projection"):
            self.check_package()

    def test_package_structure(self):
        for extra, reason in (
            ([("lib/app/nested/WINRT.Runtime.dll", b"MZ")], "Windows SDK projection"),
            ([("lib/app/Microsoft.Windows.SDK.NET.dll", b"MZ")], "Windows SDK projection"),
            ([("lib/app/Other.nuspec", nuspec())], "exactly the manifest"),
            ([("lib/app/UPPER.NUSPEC", nuspec())], "exactly the manifest"),
            ([("../escape.txt", b"x")], "unsafe"),
            ([("lib/app/../../escape.txt", b"x")], "unsafe"),
            ([("C:/escape.txt", b"x")], "unsafe"),
            ([("lib\\app\\escape.txt", b"x")], "unsafe"),
            ([("lib/app/Draupnir.exe", b"MZ other")], "repeats"),
            ([("lib/app/draupnir.exe", b"MZ other")], "repeats"),
        ):
            with self.subTest(extra=extra[0][0]):
                self.candidate.write_package(extra=extra)
                with self.refused(reason):
                    self.check_package()
        for name in (*release.WINDOWS_APP_FILES, *release.SHIPPED_TEXTS):
            app = {key: value for key, value in self.candidate.app.items() if key != name}
            with self.subTest(missing=name):
                self.candidate.write_package(app=app)
                with self.refused("lacks"):
                    self.check_package()

    def test_bundled_texts_must_be_the_committed_bytes(self):
        for text in release.SHIPPED_TEXTS:
            with self.subTest(text=text):
                self.candidate.write_package(app={**self.candidate.app, text: b"stale\n"})
                with self.refused(f"{text} differs"):
                    self.check()

    def test_assembly_must_embed_exactly_the_committed_key(self):
        other = Throwaway(self.root).public
        attribute = release.update_key_attribute(self.key.public)
        for assembly in (
            b"MZ no key",
            b"MZ " + release.update_key_attribute(other),
            b"MZ plain text " + self.key.public.encode(),
            b"MZ " + attribute + release.update_key_attribute(other),
        ):
            with self.subTest(assembly=assembly[:40]):
                app = {**self.candidate.app, "Draupnir.Paste.dll": assembly}
                self.candidate.write_package(app=app)
                with self.refused("update key"):
                    self.check()

    def test_setup_must_install_exactly_the_package(self):
        package = self.candidate.files["package"].read_bytes()
        for appended in (package[:-1], package + b"x", b"PK other package"):
            with self.subTest(size=len(appended)):
                self.candidate.write_setup(appended)
                with self.refused("does not install"):
                    self.check()
        self.candidate.files["setup"].write_bytes(b"MZ no bundle")
        with self.refused("bundle header"):
            self.check()

    def test_portable_must_mirror_the_package(self):
        for changes in (
            {"current/draupnir.exe": b"MZ other"},
            {"current/extra.dll": b"MZ extra"},
            {".portable": None},
            {"Update.exe": b"MZ other updater"},
        ):
            with self.subTest(changes=list(changes)):
                self.candidate.write_portable(**changes)
                with self.refused("Portable"):
                    self.check()


class Versions(unittest.TestCase):
    def tree(self, version="0.2.0", mac=("0.2.0", "200"), ios=("0.2.0", "200"), inherit=True):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        (root / "Cargo.toml").write_text(f'[workspace.package]\nversion = "{version}"\n')
        for crate in ("core", "cli"):
            (root / crate).mkdir()
            line = "version.workspace = true" if inherit else f'version = "{version}"'
            (root / crate / "Cargo.toml").write_text(f'[package]\nname = "{crate}"\n{line}\n')
        for project, (marketing, build) in (("mac", mac), ("ios", ios)):
            (root / project).mkdir()
            settings = f'  MARKETING_VERSION: "{marketing}"\n  CURRENT_PROJECT_VERSION: {build}\n'
            (root / project / "project.yml").write_text("settings:\n" + settings)
        return root

    def test_build_number_rises_with_the_version(self):
        ordered = ["0.1.0", "0.1.9", "0.2.0", "0.10.0", "0.99.99", "1.0.0", "2.3.4"]
        builds = [release.build_number(version) for version in ordered]
        self.assertEqual(builds, sorted(builds))
        self.assertEqual(len(set(builds)), len(builds))
        self.assertEqual(release.build_number("1.2.3"), 10203)
        for invalid in ("1.2", "1.2.3-ci.4", "1.100.0", "1.0.100", "v1.0.0"):
            with self.subTest(version=invalid), self.assertRaises(SystemExit):
                release.build_number(invalid)

    def test_consistent_versions(self):
        self.assertEqual(release.check_versions(self.tree()), "0.2.0")

    def test_drift_is_rejected(self):
        for changes in (
            {"mac": ("0.1.0", "100")},
            {"ios": ("0.2.0", "1")},
            {"mac": ("0.2.0", "199")},
            {"inherit": False},
            {"version": "0.2.0-beta", "mac": ("0.2.0-beta", "200")},
        ):
            with self.subTest(changes=changes), self.assertRaises(SystemExit):
                release.check_versions(self.tree(**changes))

    def test_repository_versions_agree(self):
        release.check_versions(Path(__file__).resolve().parents[1])


class ReleaseChecks(unittest.TestCase):
    sparkle: ClassVar = 'xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle"'

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_update_keys_must_be_committed_and_valid(self):
        (self.root / "assets").mkdir()
        for platform in release.ACCOUNTS:
            with self.subTest(platform=platform):
                with self.assertRaisesRegex(SystemExit, f"Commit the {platform} update public key"):
                    release.update_key(platform, self.root)
                path = self.root / release.update_key_path(platform)
                for invalid in ("", "not-base64", base64.b64encode(b"x" * 31).decode()):
                    path.write_text(invalid)
                    with self.subTest(key=invalid), self.assertRaises(SystemExit):
                        release.update_key(platform, self.root)
                key = base64.b64encode(os.urandom(32)).decode()
                path.write_text(key + "\n")
                self.assertEqual(release.update_key(platform, self.root), key)

    def test_key_backup_must_match_the_committed_key(self):
        key = Throwaway(self.root)
        path = self.root / release.update_key_path("mac")
        path.parent.mkdir()
        path.write_text(key.public + "\n")
        with patch("builtins.print") as printed:
            release.check_key_backup("mac", key.keychain_secret + "\n", self.root)
        self.assertNotIn(key.keychain_secret, str(printed.call_args_list))
        other = Throwaway(self.root)
        with self.assertRaisesRegex(SystemExit, "does not match") as refused:
            release.check_key_backup("mac", other.keychain_secret, self.root)
        self.assertNotIn(other.keychain_secret, str(refused.exception))
        for malformed in ("", "not base64", base64.b64encode(b"s" * 31).decode()):
            with self.subTest(backup=malformed), self.assertRaisesRegex(SystemExit, "backup"):
                release.check_key_backup("mac", malformed, self.root)
        with self.assertRaisesRegex(SystemExit, "windows update public key"):
            release.check_key_backup("windows", key.keychain_secret, self.root)

    def test_gopass_uses_only_the_selected_key_on_stdin(self):
        for platform in release.ACCOUNTS:
            with self.subTest(platform=platform):
                key = Throwaway(self.root)
                secret = key.keychain_secret.encode()
                real_run = subprocess.run

                def execute(command, **options):
                    self.assertNotIn(key.keychain_secret, str(command))
                    if command[0] == "gopass":
                        self.assertEqual(command[1:], ["show", "-o", f"draupnir/update-key-{platform}"])
                        self.assertTrue(options["capture_output"])
                        return subprocess.CompletedProcess(command, 0, stdout=secret + b"\n")
                    if command[0] == self.root / "sign_update":
                        self.assertEqual(command[1:], ["--ed-key-file", "-", "-p", "update"])
                        self.assertEqual(options["input"], secret)
                        self.assertTrue(options["capture_output"])
                        return subprocess.CompletedProcess(command, 0, stdout=b"signature\n")
                    return real_run(command, **options)

                with patch.object(release.subprocess, "run", side_effect=execute), patch.object(
                    release, "update_key", return_value=key.public
                ) as public:
                    signer = release.sparkle_signer(self.root, platform, True)
                    self.assertEqual(signer("sign_update", "-p", "update"), b"signature")
                    public.assert_called_once_with(platform, Path("."))

    def test_missing_gopass_key_does_not_fall_back_to_keychain(self):
        failure = subprocess.CalledProcessError(1, ["gopass"], stderr=b"private diagnostic")
        with patch.object(release.subprocess, "run", side_effect=failure) as attempted:
            with self.assertRaises(subprocess.CalledProcessError) as error:
                release.sparkle_signer(self.root, "mac", True)
        attempted.assert_called_once()
        self.assertNotIn("private diagnostic", str(error.exception))

    def test_default_signer_checks_and_uses_platform_account(self):
        account = release.ACCOUNTS["mac"]
        with patch.object(release, "output", return_value="key") as check, patch.object(
            release, "update_key", return_value="key"
        ), patch.object(release.subprocess, "run") as invoke:
            signer = release.sparkle_signer(self.root, "mac", False)
            check.assert_called_once_with(self.root / "generate_keys", "--account", account, "-p")
            signer("sign_update", "--verify", "feed.xml")
            invoke.assert_called_once_with(
                [self.root / "sign_update", "--account", account, "--verify", "feed.xml"],
                input=None, capture_output=True, check=True,
            )

    def test_platforms_use_separate_keys(self):
        self.assertEqual(len(set(release.ACCOUNTS.values())), len(release.ACCOUNTS))
        paths = {release.update_key_path(platform) for platform in release.ACCOUNTS}
        self.assertEqual(len(paths), len(release.ACCOUNTS))

    def test_mac_candidate(self):
        key = base64.b64encode(b"k" * 32).decode()
        app = self.root / "Draupnir.app"
        resources = app / "Contents/Resources"
        resources.mkdir(parents=True)
        for text in release.SHIPPED_TEXTS:
            (self.root / text).write_text(f"committed {text}\n")
            (resources / text).write_text(f"committed {text}\n")
        (self.root / "mac").mkdir()
        (self.root / "mac/project.yml").write_text("    PRODUCT_BUNDLE_IDENTIFIER: org.example.app\n")
        info = {
            "CFBundleIdentifier": "org.example.app",
            "CFBundleShortVersionString": "0.2.0",
            "CFBundleVersion": "200",
            "SUPublicEDKey": key,
            "SURequireSignedFeed": True,
            "SUVerifyUpdateBeforeExtraction": True,
            "SUSignedFeedFailureExpirationInterval": 0,
        }
        release.check_mac_candidate(app, info, "0.2.0", key, self.root)
        for change in (
            {"CFBundleIdentifier": "org.example.other"},
            {"SUSignedFeedFailureExpirationInterval": 1728000},
            {"SUSignedFeedFailureExpirationInterval": False},
            {"SUSignedFeedFailureExpirationInterval": "0"},
            {"CFBundleShortVersionString": "0.2.0-ci.1.gabc"},
            {"CFBundleVersion": "1"},
            {"SUPublicEDKey": ""},
            {"SURequireSignedFeed": False},
            {"SUVerifyUpdateBeforeExtraction": False},
        ):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                release.check_mac_candidate(app, {**info, **change}, "0.2.0", key, self.root)
        for text in release.SHIPPED_TEXTS:
            with self.subTest(text=text):
                (resources / text).write_text("stale\n")
                with self.assertRaisesRegex(SystemExit, f"{text} differs"):
                    release.check_mac_candidate(app, info, "0.2.0", key, self.root)
                (resources / text).write_text(f"committed {text}\n")
                (resources / text).unlink()
                with self.assertRaisesRegex(SystemExit, f"{text} differs"):
                    release.check_mac_candidate(app, info, "0.2.0", key, self.root)
                (resources / text).write_text(f"committed {text}\n")

    def test_floor_covers_every_published_stable_release(self):
        def published(tag, draft=False, prerelease=False):
            return {"tag_name": tag, "draft": draft, "prerelease": prerelease}

        self.assertEqual(release.release_floor([]), 0)
        self.assertEqual(release.release_floor([published("v0.2.0", draft=True)]), 0)
        # GitHub may mark an older release latest; the newest stable one still sets the floor.
        releases = [published("v0.3.0"), published("v0.1.0"), published("v9.0.0", prerelease=True)]
        self.assertEqual(release.release_floor(releases), 300)
        for odd in ("0.4.0", "v0.4", "v0.4.0-hotfix"):
            with self.subTest(tag=odd), self.assertRaisesRegex(SystemExit, "Inspect"):
                release.release_floor([*releases, published(odd)])

    def test_existing_release_draft_or_tag_is_refused_with_safe_advice(self):
        existing = {"tag_name": "v0.2.0", "id": 42, "created_at": "2026-12-01T00:00:00Z"}
        offline = patch.object(release, "output", side_effect=AssertionError("checked first"))
        with offline, self.assertRaises(SystemExit) as refused:
            release.require_new_release("upstream/project", "v0.2.0", [{**existing, "draft": False}])
        self.assertIn("already published", str(refused.exception))
        self.assertNotIn("DELETE", str(refused.exception))
        self.assertNotIn("delete v0.2.0", str(refused.exception))
        with offline, self.assertRaises(SystemExit) as refused:
            release.require_new_release("upstream/project", "v0.2.0", [{**existing, "draft": True}])
        self.assertIn("gh api -X DELETE repos/upstream/project/releases/42", str(refused.exception))
        tag = json.dumps([{"ref": "refs/tags/v0.2.0"}])
        with (
            patch.object(release, "output", return_value=tag),
            self.assertRaisesRegex(SystemExit, "exists without a release"),
        ):
            release.require_new_release("upstream/project", "v0.2.0", [])
        other = json.dumps([{"ref": "refs/tags/v0.2.0-rc"}])
        with patch.object(release, "output", return_value=other):
            release.require_new_release("upstream/project", "v0.2.0", [])


class ReleaseManifest(unittest.TestCase):
    commit = "c" * 40

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.key = Throwaway(self.root)
        self.files = []
        for name in ("Draupnir.Paste-win-Setup.exe", "appcast.xml", "releases.win.json.sig"):
            (self.root / name).write_bytes(os.urandom(100))
            self.files.append(self.root / name)
        self.manifest = release.write_manifest(
            self.root / release.MANIFEST, "0.2.0", self.commit, self.files
        )
        release.sign_updates([self.manifest], self.key.sign)

    def test_lists_every_asset_with_version_and_commit(self):
        manifest = release.read_manifest(self.manifest, self.key.public)
        self.assertEqual((manifest["version"], manifest["commit"]), ("0.2.0", self.commit))
        self.assertEqual(
            manifest["assets"],
            [
                {"name": f.name, "size": 100, "sha256": hashlib.sha256(f.read_bytes()).hexdigest()}
                for f in sorted(self.files)
            ],
        )
        # One asset per line, so a user can find a digest with grep or Select-String.
        setup = self.files[0]
        digest = hashlib.sha256(setup.read_bytes()).hexdigest()
        (line,) = [line for line in self.manifest.read_text().splitlines() if digest in line]
        self.assertIn(setup.name, line)

    def test_openssl_verifies_the_signature_as_users_do(self):
        der = release.ED25519_SPKI + base64.b64decode(self.key.public)
        key = self.root / "key.der"
        key.write_bytes(der)
        signature = self.root / "signature.bin"
        signature.write_bytes(base64.b64decode(release.signature_path(self.manifest).read_text()))
        openssl(
            *("pkeyutl", "-verify", "-pubin", "-keyform", "DER", "-inkey", str(key)),
            *("-rawin", "-in", str(self.manifest), "-sigfile", str(signature)),
        )

    def test_tampered_or_foreign_manifest_is_refused(self):
        with self.assertRaisesRegex(SystemExit, "does not verify"):
            release.read_manifest(self.manifest, Throwaway(self.root).public)
        self.manifest.write_text(self.manifest.read_text().replace("0.2.0", "0.3.0"))
        with self.assertRaisesRegex(SystemExit, "does not verify"):
            release.read_manifest(self.manifest, self.key.public)

    def github(self, draft=True, target=None, assets=None, content=None):
        uploads = {f.name: f.read_bytes() for f in [*self.files, self.manifest]}
        uploads[self.manifest.name + ".sig"] = release.signature_path(self.manifest).read_bytes()
        uploads.update(content or {})
        listed = [
            {"name": name, "id": index, "size": len(data)}
            for index, (name, data) in enumerate(uploads.items())
            if assets is None or name in assets
        ]
        published = {
            "tag_name": "v0.2.0",
            "draft": draft,
            "target_commitish": target or self.commit,
            "assets": listed,
        }
        data = list(uploads.values())
        return (
            patch.object(release, "github_releases", return_value=[published]),
            patch.object(release, "release_asset", side_effect=lambda repo, i: data[i]),
            patch("builtins.print"),
        )

    def verify(self, **github):
        mocks = self.github(**github)
        with mocks[0], mocks[1], mocks[2]:
            release.verify_release("upstream/project", self.manifest, self.key.public)

    def test_verify_accepts_exactly_the_signed_files(self):
        self.verify()
        self.verify(draft=False)

    def test_verify_refuses_any_difference(self):
        setup = self.files[0].name
        for github in (
            {"target": "d" * 40},
            {"assets": {setup, "appcast.xml"}},
            {"content": {setup: os.urandom(100)}},
            {"content": {setup: os.urandom(101)}},
            {"content": {"unlisted.zip": b"x"}},
            {"content": {release.MANIFEST + ".sig": b"other\n"}},
        ):
            with self.subTest(github=list(github)), self.assertRaises(SystemExit):
                self.verify(**github)


class MacSigningIdentity(unittest.TestCase):
    team = "ABCDE12345"
    bundle = "org.example.app"

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "mac").mkdir()
        source = Path(__file__).resolve().parents[1] / "mac/Draupnir.entitlements"
        (self.root / "mac/Draupnir.entitlements").write_bytes(source.read_bytes())
        self.entitlements = release.expected_entitlements(self.team, self.bundle, self.root)

    def test_publisher_and_notary_use_the_selected_keychain_only_for_release(self):
        keychain = self.root / "signing test.keychain-db"
        keychain.touch()
        app = self.root / "Test.app"
        identity = f"Developer ID Application: Example Maker ({self.team})"
        for selected in (None, str(keychain)):
            env = {"NOTARY_PROFILE": "publisher"}
            if selected:
                env["MAC_SIGNING_KEYCHAIN"] = selected
            with self.subTest(selected=selected), patch.dict(os.environ, env, clear=True):
                with patch.object(release, "run") as run:
                    release.sign(app, identity)
                    commands = [c.args for c in run.call_args_list if "--sign" in c.args]
                    self.assertEqual([cmd[-1] for cmd in commands], release.signed_components(app))
                    run.reset_mock()
                    release.sign(app)
                    for call in run.call_args_list:
                        self.assertNotIn("--keychain", call.args)
                with patch.object(subprocess, "run") as submit:
                    submit.return_value = subprocess.CompletedProcess(
                        [], 0, stdout='{"id":"test","status":"Accepted"}'
                    )
                    with patch("builtins.print"):
                        release.notarize(self.root / "submit.zip")
                    notary = submit.call_args.args[0]
                    self.assertEqual(notary[notary.index("--keychain-profile") + 1], "publisher")
                for command in [*commands, notary]:
                    if selected:
                        self.assertEqual(command[command.index("--keychain") + 1], selected)
                    else:
                        self.assertNotIn("--keychain", command)

    def test_notary_rejection_fetches_log_before_keychain_cleanup(self):
        keychain = self.root / "temporary.keychain-db"
        keychain.touch()
        submission = self.root / "submit.zip"
        path = self.root / "notarization-log.json"
        rejected = subprocess.CompletedProcess([], 1, stdout='{"id":"test","status":"Invalid"}')
        for log in (subprocess.TimeoutExpired("notarytool", 60), subprocess.CompletedProcess([], 0, stdout=b"{}")):
            with self.subTest(log=log), patch.dict(
                os.environ, MAC_SIGNING_KEYCHAIN=str(keychain), NOTARY_PROFILE="publisher"
            ), patch.object(subprocess, "run", side_effect=[rejected, log]) as run, patch("builtins.print"):
                failure = "Could not save" if isinstance(log, Exception) else "Inspect"
                with self.assertRaisesRegex(SystemExit, f"Notarization failed for test.*{failure}"):
                    release.notarize(submission)
                self.assertEqual(run.call_args.args[0], [
                    "xcrun", "notarytool", "log", "test", "--keychain", str(keychain),
                    "--keychain-profile", "publisher",
                ])
                if isinstance(log, Exception):
                    self.assertFalse(path.exists())
                else:
                    self.assertEqual(path.read_bytes(), b"{}")

    def test_no_fallback_to_default_for_invalid_keychain(self):
        for path in ("", "relative", str(self.root), str(self.root / "missing")):
            with self.subTest(path=path), patch.dict(os.environ, MAC_SIGNING_KEYCHAIN=path):
                with self.assertRaisesRegex(SystemExit, "MAC_SIGNING_KEYCHAIN"):
                    release.signing_keychain_args()

    def test_team_comes_from_the_identity_name(self):
        identity = f"Developer ID Application: Example Maker ({self.team})"
        self.assertEqual(release.signing_team(identity), self.team)
        for invalid in (
            "Developer ID Application: Example Maker",
            f"Apple Development: Example Maker ({self.team})",
            f"Developer ID Application: Example Maker ({self.team.lower()})",
        ):
            with self.subTest(identity=invalid), self.assertRaises(SystemExit):
                release.signing_team(invalid)

    def test_entitlements_render_the_project_file(self):
        app_id = f"{self.team}.{self.bundle}"
        self.assertEqual(
            self.entitlements,
            {"com.apple.application-identifier": app_id, "keychain-access-groups": [app_id]},
        )

    def profile(self, **changes):
        profile = {
            "TeamIdentifier": [self.team],
            "ApplicationIdentifierPrefix": [self.team],
            "ProvisionsAllDevices": True,
            "Entitlements": {
                "com.apple.application-identifier": f"{self.team}.{self.bundle}",
                "com.apple.developer.team-identifier": self.team,
                "keychain-access-groups": [f"{self.team}.*"],
            },
        }
        for key, value in changes.items():
            target = profile["Entitlements"] if key.startswith(("com.", "keychain")) else profile
            target[key] = value
        return profile

    def test_profile_must_belong_to_the_team_and_grant_the_entitlements(self):
        release.check_profile(self.profile(), self.team, self.entitlements)
        for changes in (
            {"TeamIdentifier": ["ZZZZZ99999"]},
            {"ApplicationIdentifierPrefix": ["ZZZZZ99999"]},
            {"com.apple.developer.team-identifier": "ZZZZZ99999"},
            {"ProvisionsAllDevices": False},
            {"com.apple.application-identifier": f"{self.team}.org.example.other"},
            {"keychain-access-groups": ["ZZZZZ99999.*"]},
            {"keychain-access-groups": []},
        ):
            with self.subTest(changes=changes), self.assertRaises(SystemExit):
                release.check_profile(self.profile(**changes), self.team, self.entitlements)

    def signed(self, team=None, identifier=None, entitlements=None):
        details = f"Identifier={identifier or self.bundle}\nTeamIdentifier={team or self.team}\n"
        claimed = plistlib.dumps(entitlements or self.entitlements)
        with (
            patch.object(
                release.subprocess,
                "run",
                return_value=subprocess.CompletedProcess([], 0, "", details),
            ),
            patch.object(release.subprocess, "check_output", return_value=claimed),
        ):
            release.check_signature(Path("Draupnir.app"), self.team, self.bundle, self.entitlements)

    def test_signed_app_must_carry_team_identity_and_entitlements(self):
        self.signed()
        for changes in (
            {"team": "ZZZZZ99999"},
            {"identifier": "org.example.other"},
            {"entitlements": {**self.entitlements, "keychain-access-groups": ["ZZZZZ99999.x"]}},
            {"entitlements": {**self.entitlements, "com.apple.security.get-task-allow": True}},
        ):
            with self.subTest(changes=changes), self.assertRaises(SystemExit):
                self.signed(**changes)


class Notarization(unittest.TestCase):
    def notarize(self, code, stdout, stderr=""):
        reply = subprocess.CompletedProcess([], code, stdout, stderr)
        with (
            patch.dict(os.environ, {"NOTARY_PROFILE": "profile"}),
            patch.object(release.subprocess, "run", return_value=reply),
            patch("builtins.print"),
        ):
            release.notarize(Path("submit.zip"))

    def test_accepted(self):
        self.notarize(0, json.dumps({"id": "accepted-id", "status": "Accepted"}))

    def test_rejection_keeps_the_submission_id(self):
        with self.assertRaisesRegex(SystemExit, "notarytool log rejected-id"):
            self.notarize(1, json.dumps({"id": "rejected-id", "status": "Invalid"}))

    def test_unreadable_output_reports_stderr(self):
        with self.assertRaisesRegex(SystemExit, "exited 69: network down"):
            self.notarize(69, "", "network down\n")


if __name__ == "__main__":
    unittest.main()
