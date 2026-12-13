"""Regression tests for the approval and artifact checks. No signing or network."""

import io
import json
from pathlib import Path
import unittest
from unittest.mock import patch

import release


class SigningGate(unittest.TestCase):
    workflow = {
        "path": ".github/workflows/release.yml",
        "event": "workflow_dispatch",
        "head_branch": "main",
        "head_repository": {"full_name": "upstream/project"},
        "head_sha": "a" * 40,
        "conclusion": "success",
        "run_attempt": 1,
    }
    approval = {"state": "approved", "environments": [{"name": "release-signing"}]}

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
        for reviews in ([], [{**self.approval, "state": "rejected"}],
                        [{**self.approval, "environments": [{"name": "other"}]}]):
            with self.subTest(reviews=reviews), self.assertRaises(SystemExit):
                self.review(self.workflow, reviews)

    def test_corrupt_download_rejected_before_extraction(self):
        artifact = {"name": "macos-arm64", "id": 1, "digest": "sha256:" + "0" * 64, "expired": False}
        with patch.object(Path, "open", side_effect=[io.BytesIO(), io.BytesIO(b"corrupt")]), \
                patch.object(release.subprocess, "run"), self.assertRaisesRegex(SystemExit, "checksum"):
            release.download("upstream/project", [artifact], "macos-arm64", Path("."))


if __name__ == "__main__":
    unittest.main()
