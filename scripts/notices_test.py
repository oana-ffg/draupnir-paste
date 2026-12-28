"""Regression tests for the notices inventory and the Windows publish check. Synthetic files only."""

import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import notices
from notices import WINDOWS, Component


def component(name, version, *platforms, text="licence"):
    return Component(name, version, "MIT", set(platforms), [("LICENSE", f"{name} {text}")])


# The components a synthetic Windows publish folder and Velopack programs need.
SHIPPED = [
    component("Lib", "1.0.0", WINDOWS),
    component("Native", "2.0.0", WINDOWS),
    component("Microsoft.NETCore.App.Host.win-x64", "10.0.12", WINDOWS),
    component("TesseractOCR.Languages.English", "1.0.0", WINDOWS),
    component("rustc-demangle", "0.1.28", WINDOWS),
    component("zip", "8.6.0", WINDOWS),
    component("serde", "1.0.0", "macOS", "iOS", WINDOWS),
]


class RustLibrary(unittest.TestCase):
    def test_compiler_must_match_the_pin(self):
        with patch.object(notices.subprocess, "check_output", return_value="rustc 0.0.0"):
            with self.assertRaisesRegex(SystemExit, "expected"):
                notices.rust_library({})

    def test_velopack_versions_are_independent_of_the_app_toolchain(self):
        newer = component("rustc-demangle", "0.1.29", "macOS")
        components = {(newer.name, newer.version): newer}
        with patch.object(notices, "vpk_version", return_value="1.2.161"), patch.object(
            notices, "download", return_value=b"licence"
        ):
            notices.velopack_standard_library(components)
        self.assertEqual(newer.platforms, {"macOS"})
        for key in [("rustc-demangle", "0.1.28"), ("hashbrown", "0.17.1")]:
            self.assertEqual(components[key].platforms, {WINDOWS})
            self.assertEqual(len(components[key].texts), 2)

    def test_uses_target_libraries_and_rejects_unknown_crates(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            library = root / "library"
            package = library / "vendor/example-crate-1.0"
            package.mkdir(parents=True)
            meta = 'name = "example-crate"\nversion = "1.0"'
            (package / "Cargo.toml").write_text("[package]\n" + meta)
            (package / "LICENSE").write_text("Example licence")
            (library / "Cargo.lock").write_text(
                '[[package]]\nname = "std"\nversion = "0.0.0"\n[[package]]\nsource = "registry"\n' + meta
            )
            for target, platform in notices.TARGETS.items():
                binaries = root / "lib/rustlib" / target / "lib"
                binaries.mkdir(parents=True)
                (binaries / "libstd-123.rlib").touch()
                if platform != WINDOWS:
                    (binaries / "libexample_crate-123.rlib").touch()
            components = {}
            notices.standard_dependencies(root, library, components)
            included = components["example-crate", "1.0"]
            self.assertEqual(included.platforms, {"macOS", "iOS"})
            self.assertEqual(included.texts, [("LICENSE", "Example licence")])
            (binaries / "libunknown-123.rlib").touch()
            with self.assertRaisesRegex(SystemExit, "unknown"):
                notices.standard_dependencies(root, library, components)


class Index(unittest.TestCase):
    def test_library_notices_preserve_hidden_licences_entities_and_links(self):
        parser = notices.LibraryNotices()
        parser.feed('<details><summary>Notice</summary><pre>A &amp; B\n  C &lt;D&gt;</pre></details>'
                    '<p><a href="https://example.org/">Licence</a></p>')
        parser.close()
        self.assertIn("A & B\n  C <D>", parser.text())
        self.assertIn("Licence (https://example.org/)", parser.text())

    def test_lists_components_shipped_on_windows(self):
        rendered = notices.render([*SHIPPED, component("Sparkle", "2.10.1", "macOS")])
        listed = notices.listed_components(rendered)
        self.assertIn(("Lib", "1.0.0"), listed)
        self.assertIn(("serde", "1.0.0"), listed)
        self.assertNotIn(("Sparkle", "2.10.1"), listed)

    def test_ignores_licence_texts_that_look_like_headers(self):
        # Licence texts may contain the separators and lines shaped like component labels.
        text = "\n".join(["=" * 80, "Fake 9.9.9 (MIT; Windows): LICENSE", "-" * 80, "body"])
        rendered = notices.render([component("Real", "1.0.0", "macOS", text=text)])
        self.assertEqual(notices.listed_components(rendered), set())

    def test_refuses_notices_without_a_readable_index(self):
        with self.assertRaises(SystemExit):
            notices.listed_components("THIRD-PARTY NOTICES\n\nLib 1.0.0\n")
        with self.assertRaises(SystemExit):
            notices.listed_components(f"{notices.INDEX}\nnot a label\n")


class Publish(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        root = Path(scratch.name)
        self.publish, self.vendor = root / "publish", root / "vendor"
        target = ".NETCoreApp,Version=v10.0/win-x64"
        deps = {
            "runtimeTarget": {"name": target},
            "targets": {
                ".NETCoreApp,Version=v10.0": {"Other/3.0.0": {"runtime": {"lib/Other.dll": {}}}},
                target: {
                    "Draupnir.Paste/1.0.0": {"runtime": {"Draupnir.Paste.dll": {}}},
                    "Lib/1.0.0": {
                        "runtime": {"lib/net10.0/Lib.dll": {}},
                        "resources": {"lib/net10.0/da/Lib.resources.dll": {"locale": "da"}},
                    },
                    "Native/2.0.0": {"native": {"runtimes/win-x64/native/native.dll": {}}},
                },
            },
            "libraries": {
                "Other/3.0.0": {"type": "package"},
                "Draupnir.Paste/1.0.0": {"type": "project"},
                "Lib/1.0.0": {"type": "package"},
                "Native/2.0.0": {"type": "package"},
            },
        }
        self.write("Draupnir.Paste.deps.json", json.dumps(deps))
        for name in (
            "Draupnir.Paste.dll",
            "Lib.dll",
            "da/Lib.resources.dll",
            "native.dll",
            "draupnir_windows.dll",
            "Draupnir.Paste.exe",
            "draupnir_paste_core.dll",
            "LICENSE",
            "THIRD_PARTY_NOTICES.txt",
            "tessdata/eng.traineddata",
        ):
            self.write(name, "")
        crates = rb"C:\cargo\registry\src\index.crates.io-1949cf8c6b5b557f\zip-8.6.0\src\read.rs"
        std = rb"index.crates.io-1949cf8c6b5b557f\rustc-demangle-0.1.28\src\lib.rs"
        self.vendor.mkdir()
        for program in notices.VELOPACK_PROGRAMS:
            (self.vendor / program).write_bytes(b"MZ\0" + crates + b"\0" + std + b"\0")

    def write(self, name, text):
        path = self.publish / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)

    def problems(self, components=SHIPPED):
        return notices.publish_problems(self.publish, self.vendor, notices.render(components))

    def without(self, name):
        return [c for c in SHIPPED if c.name != name]

    def assert_problem(self, problems, subject):
        self.assertTrue(any(subject in p for p in problems), problems)

    def test_covered_release_passes(self):
        self.assertEqual(self.problems(), [])

    def test_unknown_file_fails(self):
        self.write("tools/helper.exe", "")
        self.assert_problem(self.problems(), "tools/helper.exe")

    def test_package_file_needs_its_exact_version(self):
        older = [c for c in SHIPPED if c.name != "Lib"] + [component("Lib", "0.9.0", WINDOWS)]
        problems = self.problems(older)
        self.assert_problem(problems, "Lib.dll")
        self.assert_problem(problems, "da/Lib.resources.dll")

    def test_component_must_be_listed_for_windows(self):
        mac_only = [*self.without("Native"), component("Native", "2.0.0", "macOS")]
        self.assert_problem(self.problems(mac_only), "native.dll")

    def test_sdk_projection_is_forbidden_even_with_notices(self):
        deps = json.loads((self.publish / notices.DEPS).read_text())
        pack = "runtimepack.Microsoft.Windows.SDK.NET.Ref/10.0.1"
        deps["libraries"][pack] = {"type": "runtimepack"}
        self.write(notices.DEPS, json.dumps(deps))
        self.write("WINRT.Runtime.dll", "")
        self.write("nested/Microsoft.Windows.SDK.NET.dll", "")
        problems = self.problems([*SHIPPED, component("Microsoft.Windows.SDK.NET.Ref", "10.0.1", WINDOWS)])
        self.assert_problem(problems, "Unexpected Windows SDK projection file WINRT.Runtime.dll")
        self.assert_problem(problems, "Unexpected Windows SDK projection file nested/Microsoft.Windows.SDK.NET.dll")
        self.assert_problem(problems, "still references")

    def test_apphost_needs_its_notice(self):
        problems = self.problems(self.without("Microsoft.NETCore.App.Host.win-x64"))
        self.assert_problem(problems, "Draupnir.Paste.exe")

    def test_content_files_need_their_package(self):
        problems = self.problems(self.without("TesseractOCR.Languages.English"))
        self.assert_problem(problems, "tessdata/eng.traineddata")

    def test_velopack_crates_must_be_listed(self):
        problems = self.problems(self.without("zip"))
        for program in notices.VELOPACK_PROGRAMS:
            self.assert_problem(problems, f"{program} contains crate zip 8.6.0")
        self.assertFalse(any("rustc-demangle" in p for p in problems), problems)

    def test_velopack_standard_library_crate_needs_the_exact_version(self):
        wrong = self.without("rustc-demangle") + [component("rustc-demangle", "0.1.27", WINDOWS)]
        self.assert_problem(self.problems(wrong), "contains crate rustc-demangle 0.1.28")

    def test_missing_velopack_program_fails(self):
        (self.vendor / "stub_x64.exe").unlink()
        self.assert_problem(self.problems(), "stub_x64.exe")


if __name__ == "__main__":
    unittest.main()
