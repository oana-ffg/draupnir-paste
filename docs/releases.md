# Testing and releasing Draupnir

[CI](../.github/workflows/ci.yml) runs on pull requests and pushes to main. It has read-only repository access. No job deploys a Worker, uses publisher credentials or publishes a release. Release candidates run the same jobs on an explicitly selected commit.

## Testing builds

Open the Actions run for the reviewed commit and check **all** job results. Artifacts remain available for ten days. Some upload before the tests finish so a failed run can still provide debugging binaries. Pull request binaries are untrusted.

| Artifact | Contents and limits |
| --- | --- |
| `windows-rust-x64` | Rust DLL and CLI. Keep them together with the matching desktop build. |
| `windows-x64` | Unsigned Velopack setup, portable app and update files. Install setup to test updates. The CI package has no signed identity MSIX. |
| `macos-arm64` | Apple silicon app with ad hoc signatures and bundled `Contents/Helpers/draupnir`. Suitable for isolated developer tests. It lacks distribution entitlements, notarization and an update key. |
| `ios-unsigned` | Device app with embedded Share extension. Installing it requires matching provisioning and signing for both targets and their App Group. |

The macOS probe opens a disposable database without capture or IPC. Five seconds after startup it reports RSS with `ps` and enforces a **40 MiB physical footprint** with `vmmap`. RSS includes shared system frameworks and can exceed 40 MiB. Windows opens and dismisses the drawer with synthetic data, reports cold-open time and enforces a **100 MiB working set**. Both measurements exclude normal clipboard traffic and OCR. Test real permissions, paste restoration, updater installation, OCR, idle memory and the Share extension on hardware before publishing.

## Desktop release

1. Configure the GitHub environment `release-signing` with a required release reviewer and restrict it to main. Keep all private signing material in the local macOS Keychain. Use a Developer ID Application identity, its matching Developer ID provisioning profile, and a saved `notarytool` Keychain profile. Configure `MAC_SIGNING_IDENTITY` with the full identity name, `MAC_PROVISIONING_PROFILE` with the path to the profile outside the checkout, and `NOTARY_PROFILE` with the saved profile name. These variables contain references only.
2. On the signing Mac, use Python 3.11 or newer, Xcode and the authenticated GitHub CLI. For initial setup only, run `(cd mac && ./sparkle.sh && build/Sparkle/bin/generate_keys --account draupnir-paste)`. Keep that Keychain identity across releases. Losing it breaks continuity for installed clients.
3. Bump both crate versions, refresh Cargo.lock, set the same stable three-part marketing version in `mac/project.yml` and increment its numeric build number. Check both numbers exceed the previous release. Velopack uses the core version. Use a fresh tag for each version.
4. Dispatch [Request desktop signing](../.github/workflows/release.yml) on main. Inspect the commit, CI results and artifacts, then approve the environment on GitHub. Start a fresh dispatch if a job failed. The local helper rejects rerun attempts and missing reviewer approval.
5. On a clean checkout of that exact commit, run `python3 scripts/release.py draft "$RUN_ID"` with `RUN_ID` set to the numeric Actions run ID. Review the displayed commit and confirm the version. The script verifies GitHub's SHA-256 digests, signs nested executables and the app, submits it to Apple, staples the accepted ticket, checks Gatekeeper, and creates and verifies the [Sparkle feed and archive signatures](https://sparkle-project.org/documentation/publishing/). It uploads the macOS update, appcast and Windows assets to a **draft**. The staging directory under `target` includes the provisioning profile. Keep it private.
6. Review the GitHub draft, tag target, release notes, installer and update files. Check that the signed feed URL and archive name match exactly. Publish manually as the latest stable release only after approval. Keep the two desktop channels together because Sparkle follows the latest release and Velopack reads its Windows metadata. Editing the signed appcast or archive invalidates its signature.

The draft uses the unsigned Windows output as built in CI. It has no Authenticode signature or signed sparse identity package. A Windows build with identity requires the optional certificate parameter of [pack.ps1](../windows/pack.ps1) on an authorized Windows machine. This workflow does not distribute iOS builds or provision any cloud service.
