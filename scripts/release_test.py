"""Regression tests for the release checks. Signs only with throwaway keys; no network."""

import base64
import hashlib
import io
import json
import os
import subprocess
import tempfile
import unittest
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


class WindowsUpdateSigning(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.updates = self.root / "windows"
        self.updates.mkdir()
        self.key = Throwaway(self.root)
        self.package = self.updates / "Draupnir.Paste-0.2.0-full.nupkg"
        self.package.write_bytes(os.urandom(4096))
        self.write_feed()

    def write_feed(self, **changes):
        asset = {
            "PackageId": "Draupnir.Paste",
            "Version": "0.2.0",
            "Type": "Full",
            "FileName": self.package.name,
            "SHA1": hashlib.sha1(self.package.read_bytes()).hexdigest().upper(),
            "SHA256": hashlib.sha256(self.package.read_bytes()).hexdigest().upper(),
            "Size": self.package.stat().st_size,
        }
        feed = {"Assets": [{**asset, **changes}]}
        (self.updates / release.WINDOWS_FEED).write_text(json.dumps(feed))

    def signed(self):
        files = release.windows_updates(self.updates, "0.2.0")
        release.sign_updates(files, self.key.sign)
        return files

    def test_feed_and_packages_are_signed_and_verified(self):
        files = self.signed()
        self.assertEqual([path.name for path in files], [release.WINDOWS_FEED, self.package.name])
        for path in files:
            signature = (self.updates / (path.name + ".sig")).read_text()
            self.assertTrue(signature.endswith("\n"))
            self.assertEqual(len(base64.b64decode(signature[:-1], validate=True)), 64)
        release.verify_updates(files, self.key.public)

    def test_tampered_files_are_rejected(self):
        for target in (release.WINDOWS_FEED, self.package.name):
            with self.subTest(file=target):
                files = self.signed()
                original = (self.updates / target).read_bytes()
                (self.updates / target).write_bytes(original + b" ")
                with self.assertRaisesRegex(SystemExit, "does not verify"):
                    release.verify_updates(files, self.key.public)
                (self.updates / target).write_bytes(original)
                for path in files:
                    release.signature_path(path).unlink()

    def test_other_key_and_missing_signature_are_rejected(self):
        files = self.signed()
        with self.assertRaisesRegex(SystemExit, "does not verify"):
            release.verify_updates(files, Throwaway(self.root).public)
        release.signature_path(self.package).unlink()
        with self.assertRaisesRegex(SystemExit, "Missing signature"):
            release.verify_updates(files, self.key.public)

    def test_malformed_signature_is_rejected(self):
        files = self.signed()
        release.signature_path(self.package).write_text("not base64\n")
        with self.assertRaisesRegex(SystemExit, "signature of"):
            release.verify_updates(files, self.key.public)

    def test_feed_must_describe_the_packages(self):
        for changes in (
            {"SHA256": "0" * 64},
            {"Size": 1},
            {"Version": "0.1.0"},
            {"FileName": "../" + self.package.name},
            {"FileName": "missing.nupkg"},
        ):
            with self.subTest(changes=changes):
                self.write_feed(**changes)
                with self.assertRaises(SystemExit):
                    release.windows_updates(self.updates, "0.2.0")
        self.write_feed()
        (self.updates / "Unlisted-0.2.0-delta.nupkg").write_bytes(b"x")
        with self.assertRaisesRegex(SystemExit, "listed"):
            release.windows_updates(self.updates, "0.2.0")

    def test_windows_package_embeds_key_and_notices(self):
        dll = ("lib/app/Draupnir.Paste.dll", b"MZ UpdatePublicKey " + self.key.public.encode())
        notices = (f"lib/app/{release.NOTICES}", b"notices")
        for entries, valid in (
            ([dll, notices], True),
            ([dll], False),
            ([(dll[0], b"MZ UpdatePublicKey "), notices], False),
        ):
            with self.subTest(entries=[name for name, _ in entries]):
                with zipfile.ZipFile(self.package, "w") as bundle:
                    for name, data in entries:
                        bundle.writestr(name, data)
                if valid:
                    release.check_windows_package(self.package, self.key.public)
                else:
                    with self.assertRaises(SystemExit):
                        release.check_windows_package(self.package, self.key.public)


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

    def test_platforms_use_separate_keys(self):
        self.assertEqual(len(set(release.ACCOUNTS.values())), len(release.ACCOUNTS))
        paths = {release.update_key_path(platform) for platform in release.ACCOUNTS}
        self.assertEqual(len(paths), len(release.ACCOUNTS))

    def test_mac_candidate(self):
        key = base64.b64encode(b"k" * 32).decode()
        app = self.root / "Draupnir.app"
        (app / "Contents/Resources").mkdir(parents=True)
        info = {
            "CFBundleShortVersionString": "0.2.0",
            "CFBundleVersion": "200",
            "SUPublicEDKey": key,
            "SURequireSignedFeed": True,
            "SUVerifyUpdateBeforeExtraction": True,
        }
        for change in (
            {"CFBundleShortVersionString": "0.2.0-ci.1.gabc"},
            {"CFBundleVersion": "1"},
            {"SUPublicEDKey": ""},
            {"SURequireSignedFeed": False},
        ):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                release.check_mac_candidate(app, {**info, **change}, "0.2.0", key)
        with self.assertRaisesRegex(SystemExit, "notices"):
            release.check_mac_candidate(app, info, "0.2.0", key)
        (app / "Contents/Resources" / release.NOTICES).write_text("notices")
        release.check_mac_candidate(app, info, "0.2.0", key)

    def test_appcast_build(self):
        feed = (
            f"<rss {self.sparkle}><channel>"
            "<item><sparkle:version>100</sparkle:version><enclosure url='a'/></item>"
            "<item><enclosure url='b' sparkle:version='200'/></item>"
            "</channel></rss>"
        )
        self.assertEqual(release.appcast_build(feed), 200)
        for invalid in (
            f"<rss {self.sparkle}/>",
            f"<rss {self.sparkle}><sparkle:version>1.0b</sparkle:version></rss>",
        ):
            with self.subTest(feed=invalid), self.assertRaises(SystemExit):
                release.appcast_build(invalid)

    def test_published_build(self):
        drafts = [{"draft": True, "prerelease": False, "tag_name": "v0.2.0"}]
        with patch.object(release, "output", side_effect=AssertionError("no network")):
            self.assertEqual(release.published_build("upstream/project", drafts), 0)
        latest = {"tag_name": "v0.1.0", "assets": [{"name": "appcast.xml", "id": 7}]}
        feed = f"<rss {self.sparkle}><channel><item><sparkle:version>100</sparkle:version></item></channel></rss>"
        published = [*drafts, {"draft": False, "prerelease": False, "tag_name": "v0.1.0"}]
        with patch.object(release, "output", side_effect=[json.dumps(latest), feed]) as gh:
            self.assertEqual(release.published_build("upstream/project", published), 100)
        self.assertIn("repos/upstream/project/releases/assets/7", gh.call_args.args)
        latest["assets"] = []
        with (
            patch.object(release, "output", side_effect=[json.dumps(latest)]),
            self.assertRaisesRegex(SystemExit, "appcast"),
        ):
            release.published_build("upstream/project", published)

    def test_rerun_refuses_an_existing_draft_or_tag(self):
        draft = [{"tag_name": "v0.2.0", "draft": True, "prerelease": False}]
        with (
            patch.object(release, "output", side_effect=AssertionError("checked first")),
            self.assertRaisesRegex(SystemExit, "gh release delete v0.2.0"),
        ):
            release.require_new_release("upstream/project", "v0.2.0", draft)
        tag = json.dumps([{"ref": "refs/tags/v0.2.0"}])
        with (
            patch.object(release, "output", return_value=tag),
            self.assertRaisesRegex(SystemExit, "Tag already exists"),
        ):
            release.require_new_release("upstream/project", "v0.2.0", [])
        other = json.dumps([{"ref": "refs/tags/v0.2.0-rc"}])
        with patch.object(release, "output", return_value=other):
            release.require_new_release("upstream/project", "v0.2.0", [])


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
