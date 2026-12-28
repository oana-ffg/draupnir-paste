# Testing and releasing Draupnir

[CI](../.github/workflows/ci.yml) runs on pull requests and pushes to main. It has read-only repository access. No job deploys a Worker, uses publisher credentials or publishes a release. Release candidates run the same jobs on an explicitly selected commit.

## Continuous integration

- Rust runs `cargo fmt`, `cargo clippy --all-targets -- -D warnings` and the tests on Linux, Windows and macOS, so platform-only code is linted too. [rust-toolchain.toml](../rust-toolchain.toml) pins the compiler; `rust-version` in [Cargo.toml](../Cargo.toml) matches it. [global.json](../global.json) pins the exact .NET SDK (see [Third-party notices](#third-party-notices)), and C# warnings are errors. Each Windows project commits a `packages.lock.json`, and CI restores in locked mode ([windows/Directory.Build.props](../windows/Directory.Build.props)), so a NuGet dependency changes only through a committed lock file; after changing a package reference, run `dotnet restore` and commit the lock file. vpk is a .NET tool, which lock files do not cover; pack.ps1 installs an exact version. [install-xcodegen.sh](../scripts/install-xcodegen.sh) installs a checksum-verified XcodeGen. NASM, Sparkle and the OCR package and models are checksum-verified as well.
- The iOS job builds the core for `aarch64-apple-ios` and lints it there with clippy. `ios/test.sh` compiles the Swift tests for the macOS host against a host build of the core and runs them on the runner. The job then builds the device app and Share extension without signing. Nothing runs on an iOS device or simulator.
- `python3 scripts/release.py versions` checks that every version copy agrees (see [Versions](#versions)). `python3 scripts/release_test.py` tests the release checks with throwaway keys.
- `python3 scripts/notices.py --check` (macOS job) fails when [THIRD_PARTY_NOTICES.txt](../THIRD_PARTY_NOTICES.txt) no longer matches the shipped dependencies, and `--check-publish` (Windows job, after packaging) fails when a published file or a crate in Velopack's programs has no notice. `python3 scripts/notices_test.py` tests the publish check. See [Third-party notices](#third-party-notices).

## Testing builds

Open the Actions run for the reviewed commit and check **all** job results. Pull requests and pushes to main build and test Windows packages without uploading Windows binaries. Only the manual [desktop signing workflow](../.github/workflows/release.yml) uploads the two Windows artifacts. Confirm redistribution rights before dispatching it, since those files are downloadable before signing approval. Artifacts remain available for ten days. Some upload before the tests finish so a failed run can still provide debugging binaries. Pull request binaries are untrusted.

| Artifact | Contents and limits |
| --- | --- |
| `windows-rust-x64` | Rust DLL and CLI with the licence and notices. Keep them together with the matching desktop build. |
| `windows-x64` | Unsigned Velopack setup, portable app and update files. Install setup to test updates. The CI package has no signed identity MSIX. |
| `macos-arm64` | Apple silicon app with ad hoc signatures and bundled `Contents/Helpers/draupnir`. Suitable for isolated developer tests. It lacks distribution entitlements and notarization. |
| `ios-unsigned` | Device app with embedded Share extension. Installing it requires matching provisioning and signing for both targets and their App Group. |

Builds outside a release dispatch carry the version `X.Y.Z-ci.<run>.g<commit>`: the Windows package version and the macOS marketing version name the Actions run number and the first 12 characters of the commit. The Windows version sorts below the release `X.Y.Z`, so a release replaces a CI install. The macOS build number is the release's own (see below).

The macOS probe (`--idle-probe`) runs the app's normal startup with a throwaway profile: a directory under `TMPDIR`, keys and preferences in memory, no Secure Enclave, and a pasteboard of its own for the clipboard watcher. It starts the agent socket and hotkey, loads the updater without starting it, and opens and closes the drawer once before printing `ready`. Five seconds later the benchmark reports RSS with `ps` and enforces a **40 MiB physical footprint** with `vmmap`. RSS includes shared system frameworks and can exceed 40 MiB. Windows opens and dismisses the drawer with synthetic data, reports cold-open time and enforces a **100 MiB working set**. Both measurements exclude normal clipboard traffic and OCR. Test real permissions, paste restoration, updater installation, OCR, idle memory and the Share extension on hardware before publishing.

## Versions

`version` under `[workspace.package]` in [Cargo.toml](../Cargo.toml) is the one version of every app and the CLI. Copy it to `MARKETING_VERSION` in [mac/project.yml](../mac/project.yml) and [ios/project.yml](../ios/project.yml), and set `CURRENT_PROJECT_VERSION` there to major·10000 + minor·100 + patch (0.2.0 → 200). Minor and patch stay below 100. Sparkle compares that build number, so it rises with every release. `python3 scripts/release.py versions` prints the version or names the copy that disagrees. Velopack uses the version itself.

## Update trust

Each desktop platform has its own Ed25519 update key, so a leaked or lost key affects only that platform and each can be rotated alone. The private halves live only in the release Mac's Keychain, under the accounts `draupnir-paste-mac` and `draupnir-paste-windows`. The public halves are committed as `assets/update-public-key-mac.txt` and `assets/update-public-key-windows.txt`, each the standard Base64 of the 32-byte key (the format `generate_keys -p` prints). GitHub only hosts files: an account that can publish releases cannot produce an update that a signing-enabled app accepts. It can still withhold updates or delete releases.

- **Build injection.** [mac/build.sh](../mac/build.sh) passes the macOS key as `SUPublicEDKey`. [Draupnir.Paste.csproj](../windows/Draupnir.Paste.csproj) embeds the Windows key as the assembly metadata `UpdatePublicKey`. Without its key file, a build has no key and cannot install updates; `release.py draft` refuses to run until both files exist.
- **macOS.** What [Sparkle 2.10.1](https://github.com/sparkle-project/Sparkle/tree/2.10.1/Sparkle) enforces with this app's settings:
  - The appcast must carry a valid EdDSA signature from the installed app's key (`SURequireSignedFeed`). By default Sparkle enters a recovery mode after 20 days of failed feed signatures and then reads the unverified feed to announce updates. `SUSignedFeedFailureExpirationInterval` is 0 to turn that off, and `release.py draft` refuses a candidate without it.
  - The downloaded archive must verify against the installed app's EdDSA key before Sparkle extracts it (`SUVerifyUpdateBeforeExtraction`). If that fails, Sparkle accepts the archive only when the archive file itself carries a valid Developer ID code signature from the installed app's team, and then the new app's own key must verify the archive too. This is Sparkle's key-rotation path; a ZIP download normally carries no code signature, so in practice the EdDSA check decides.
  - After extraction, Sparkle checks only that the new app is still code signed with a valid signature and still has an EdDSA key. It does **not** require the same Developer ID team, signing identity or bundle identifier. Keychain access to the encrypted history depends on the team and bundle identifier, so `release.py draft` enforces them before signing (see [Desktop release](#desktop-release)).
- **Windows.** `release.py draft` writes `<asset>.sig` for `releases.win.json` and for every `.nupkg` the feed lists. Each `.sig` holds one line: the standard padded Base64 of the 64-byte Ed25519 signature over the exact file bytes, followed by a newline. The script verifies every signature with OpenSSL against the committed key before it uploads. The client ([UpdateTrust.cs](../windows/UpdateTrust.cs), [SignedUpdateSource.cs](../windows/SignedUpdateSource.cs)) checks, in order:
  1. A build whose `UpdatePublicKey` is missing or does not decode to 32 bytes does not look for updates. A portable copy never updates itself, even with a key; only a copy installed by `Setup.exe` does.
  2. It fetches `releases.win.json` and its `.sig` from `https://github.com/<owner>/<repo>/releases/latest/download/` and verifies the signature over the raw bytes **before** parsing the feed. If a release is published between the two requests, verification fails and the next check retries.
  3. It takes the newest full package of its own package ID above the installed version. A malformed entry for that package rejects the whole feed.
  4. It downloads that package and `<FileName>.sig` from `https://github.com/<owner>/<repo>/releases/download/v<Version>/`, then checks the size and SHA-256 the feed lists and the package signature. After the signature, the package's root `Draupnir.Paste.nuspec` and its `lib/app/sq.version` must each name the app and the version the signed feed lists, because those decide what Velopack installs.
  5. Immediately before applying, it verifies the staged package again, since Velopack reopens files by name.

  The feed and its signature have 1 minute to arrive, and a package and its signature 30 minutes. On any failure the client deletes the download, keeps the installed version and reports a persistent problem that names the failed check. `release.py draft` enforces the same package contents on the release side, so a release the client would refuse cannot be uploaded.
- Windows builds that predate this check trust whatever the newest GitHub release contains. Turn on GitHub's immutable releases so published assets cannot be replaced.
- **Release manifest.** Every release carries `release-manifest.json`, which lists each other asset's name, size and SHA-256 together with the version and the release commit, and `release-manifest.json.sig`, its signature with the Windows key in the same format as the other `.sig` files. It authenticates the files that no updater checks: the Windows `Setup.exe` and portable ZIP that establish a first install, and the macOS ZIP. The Windows key signs it because Windows is the platform without a publisher check of its own (the apps are not Authenticode-signed); macOS downloads are also covered by Developer ID and notarization. The [README](../README.md#verify-a-download) shows how users check a download with OpenSSL.
- **What signing cannot prevent.** Signatures stop forged or altered updates, but not stale ones. Whoever controls what a client downloads (GitHub, a mirror or the network) can keep serving an older genuinely signed feed, so a client never learns about the newest release, or can offer an older signed update to a client that is further behind. Both clients refuse anything not above the installed version, so neither can be downgraded. Neither remembers the newest version it has seen or checks how fresh a feed is, so a withheld release goes unnoticed. `release.py draft` derives the next build's floor from every published stable release, so a release can never be numbered at or below one already out.

Losing a Keychain key ends updates for that platform's installed apps: they need a manual reinstall of a build with a new committed key. Back both keys up.

### Key backup

`generate_keys` keeps each private key as a generic password in the login Keychain: service `https://sparkle-project.org`, account `draupnir-paste-mac` or `draupnir-paste-windows`, label "Private key for signing Sparkle updates" ([Sparkle 2.10.1 source](https://github.com/sparkle-project/Sparkle/blob/2.10.1/generate_keys/main.swift)). The password is the standard Base64 of the 32-byte Ed25519 seed, so anyone who reads it can sign updates. Never use `generate_keys -x`: it writes that secret to a file without encryption, and without `--account` it exports a different key.

Copy each item straight from the Keychain into an encrypted password store. With [gopass](https://www.gopass.pw/), which reads a piped secret:

```sh
for platform in mac windows; do
  security find-generic-password -s https://sparkle-project.org -a "draupnir-paste-$platform" -w |
    gopass insert "draupnir/update-key-$platform"
done
```

macOS asks whether `security` may read each item; choose **Allow**, not **Always Allow**. The secret travels only through the pipe, never through a file, an argument or the terminal. Then check that each backup belongs to the committed public key. The check derives the public key with OpenSSL through a pipe and prints only public keys:

```sh
for platform in mac windows; do
  gopass show -o "draupnir/update-key-$platform" | python3 scripts/release.py check-key-backup "$platform"
done
```

To restore a key on a new signing Mac, import it from the store into the Keychain (`generate_keys -f` reads the piped secret through `/dev/stdin`), then compare its public half with the committed one:

```sh
mac/sparkle.sh
gopass show -o draupnir/update-key-mac |
  mac/build/Sparkle/bin/generate_keys --account draupnir-paste-mac -f /dev/stdin
diff <(mac/build/Sparkle/bin/generate_keys --account draupnir-paste-mac -p) assets/update-public-key-mac.txt
```

Repeat with `windows` for the other key. `release.py draft` repeats the comparison for both keys before it signs anything.

## Third-party notices

Every app and release artifact carries the project's MIT [LICENSE](../LICENSE) and [THIRD_PARTY_NOTICES.txt](../THIRD_PARTY_NOTICES.txt), byte for byte as committed; `release.py draft` refuses a candidate whose copies differ. [notices.py](../scripts/notices.py) generates the notices from what ships:

- the Rust standard library, compiler builtins and libraries installed for the three targets;
- the crates of the core and CLI for each shipped target (Cargo.lock);
- the Windows app's NuGet packages, and the two SDK packs its framework-dependent publish includes: the apphost, which becomes `Draupnir.Paste.exe`, and the Windows SDK projection, `Microsoft.Windows.SDK.NET.dll` and `WinRT.Runtime.dll`;
- Velopack's `Setup.exe`, `Update.exe` and launcher stub, which vpk copies into every Windows release: the crates of Velopack's lock file at the commit the restored Velopack package names, and Microsoft's WebView2 loader, which `webview2-com-sys` links statically;
- Sparkle.

The file starts with an index of every component and the platforms it ships on. Licence texts come from the packages. A package without one needs its upstream file, pinned by commit and SHA-256, in `UPSTREAM`, or a committed copy in `LOCAL`. Before generating notices, run `rustup component add rust-src` and `rustup target add aarch64-apple-darwin aarch64-apple-ios x86_64-pc-windows-msvc`. After changing rust-toolchain.toml, Cargo.lock, a NuGet package, Velopack, Sparkle or the .NET SDK, run `mac/sparkle.sh` once (from any directory, it installs Sparkle into `mac/build/Sparkle`), then `python3 scripts/notices.py`, and commit the result. The script checks out Velopack's Rust workspace sparsely under `target/notices/`.

The apphost and Windows SDK projection versions follow the SDK, so [global.json](../global.json) pins it exactly (`rollForward: disable`). Install that SDK to build; raise it deliberately and regenerate the notices.

`--check-publish` maps every file of `windows/bin/publish` to a `deps.json` library or to a known source in `PUBLISH_FILES`, and every crate path in Velopack's programs to a component. Each must be listed for Windows. An unknown file fails the check.

**Terms that apply beyond attribution.** The Windows SDK projection is redistributable under the [Windows SDK licence](../scripts/licenses/windows-sdk.txt) (it is on Microsoft's [REDIST list](https://learn.microsoft.com/en-us/legal/windows-sdk/redist) for apps that call WinRT APIs). That licence also requires the program to add significant primary functionality and display a valid copyright notice; the app executable carries the project copyright in its file properties, and `LICENSE` ships beside it. It requires distributors and end users to agree to terms that protect the SDK files at least as much as that licence. It requires indemnifying Microsoft for claims related to the distribution or use of the program, and running only on Microsoft operating systems. Microsoft's notices must stay unaltered. The MIT licence alone does not bind end users to such terms; the owner decides how to meet that requirement.

The generator uses the in-tree notices in Rust's `COPYRIGHT-library.html` and matches the libraries installed for each target to `rust-src`'s lock file and vendored licence texts. This includes some libraries the final linker may discard. Velopack uses its own Rust compiler. Review its crate versions on each vpk upgrade, including `rustc-demangle`, which is absent from Velopack’s lock file. The publish check rejects unknown versions.

## Desktop release

1. Configure the GitHub environment `release-signing` with a required release reviewer and restrict it to main. With a single maintainer, GitHub lets you approve your own run, so the approval records intent rather than a second review. The local signing key and the typed confirmation are the real gate. Keep all private signing material in the local macOS Keychain. Use a Developer ID Application identity, its matching Developer ID provisioning profile, and a saved `notarytool` Keychain profile. Configure `MAC_SIGNING_IDENTITY` with the full identity name, `MAC_PROVISIONING_PROFILE` with the path to the profile outside the checkout, and `NOTARY_PROFILE` with the saved profile name. These variables contain references only. If the identity and notary profile are in a dedicated keychain, set `MAC_SIGNING_KEYCHAIN` to its absolute path. Keep it unlocked through notarization. This selects the same keychain for every Developer ID signature and for `notarytool`. If Apple rejects the submission, the helper tries to save `notarization-log.json` in the private staging directory before the keychain is removed. Omit the variable to use the normal lookup. Update keys stay in the login Keychain.
2. On the signing Mac, use Python 3.11 or newer, Xcode, OpenSSL 3 or newer first on `PATH` (macOS's LibreSSL cannot verify Ed25519) and the authenticated GitHub CLI. For initial setup only, create both keys and commit their public halves:

   ```sh
   mac/sparkle.sh
   for platform in mac windows; do
     mac/build/Sparkle/bin/generate_keys --account "draupnir-paste-$platform"
     mac/build/Sparkle/bin/generate_keys --account "draupnir-paste-$platform" -p > "assets/update-public-key-$platform.txt"
   done
   ```

   Keep both Keychain items across releases and back them up as described in [Key backup](#key-backup).
3. Set the new version as described in [Versions](#versions), run `cargo update --workspace` to refresh Cargo.lock, and commit. Bump the version in the commit you release, so CI builds of earlier commits never carry it.
4. Dispatch [Request desktop signing](../.github/workflows/release.yml) on main. It builds the exact version without a CI suffix. Inspect the commit, CI results and artifacts, then approve the environment on GitHub. Start a fresh dispatch if a job failed. The local helper rejects rerun attempts and missing approval.
5. On a clean checkout of that exact commit, run `python3 scripts/release.py draft "$RUN_ID"` with `RUN_ID` set to the numeric Actions run ID. Before asking you to type the tag, the script checks:
   - the version copies agree, no release, draft or tag exists for the version, and the build number exceeds that of every published stable release (each must be tagged `vX.Y.Z`), not only the one GitHub marks latest;
   - GitHub's SHA-256 digests of both artifacts;
   - the macOS candidate's version, build number and `SUPublicEDKey`, Sparkle's mandatory signature settings, and that its bundled notices and `LICENSE` are the committed bytes;
   - that the Windows candidate holds exactly the files `vpk` writes: `releases.win.json`, one `Draupnir.Paste-X.Y.Z-full.nupkg`, `Draupnir.Paste-win-Setup.exe` and `Draupnir.Paste-win-Portable.zip`, plus Velopack's unpublished `assets.win.json` and legacy `RELEASES`;
   - that `releases.win.json` lists only that package, as `Draupnir.Paste`, the release version, type `Full`, its exact file name, size, SHA-1 and SHA-256;
   - that the package is a well-formed archive with safe, unique entry names and exactly one manifest, `Draupnir.Paste.nuspec`, whose id, version, channel, main executable and runtime match, and that its installed copy `lib/app/sq.version` is identical. The app assembly must carry exactly one `UpdatePublicKey` attribute holding the committed Windows key, and the bundled notices and `LICENSE` must be the committed bytes;
   - that `Setup.exe` carries exactly that package where Velopack's bundle header points, and that the portable ZIP holds the package's files in Velopack's portable layout;
   - that both Keychain keys equal the committed public keys.

   It reads the team ID from the end of `MAC_SIGNING_IDENTITY` and refuses a provisioning profile that belongs to another team, is not a Developer ID profile, or does not grant the entitlements that [Draupnir.entitlements](../mac/Draupnir.entitlements) defines for the bundle identifier in [mac/project.yml](../mac/project.yml). After signing it checks that every signed component carries that team, that the app is signed as that bundle identifier, and that its signed entitlements are exactly the expected ones. The team ID is not pinned in the repository: keep `MAC_SIGNING_IDENTITY` on the team that signed the installed apps, because their Keychain access group depends on it.

   It then signs nested executables and the app, submits it to Apple (printing the submission ID even when Apple rejects it), staples the ticket, checks Gatekeeper, creates and verifies the [Sparkle feed and archive signatures](https://sparkle-project.org/documentation/publishing/), signs and verifies the Windows feed and package, and writes and signs the [release manifest](#update-trust). Right before uploading it checks again that no release, draft or tag claimed the version during signing, because GitHub publishes a draft at an existing tag instead of the reviewed commit. It uploads exactly the allowlisted files (the Windows Setup, portable ZIP, feed and package, the macOS archive and appcast, every `.sig` and the manifest) to a **draft** targeting the commit, then runs `verify` against it. The staging directory under `target` includes the provisioning profile and the manifest. Keep it private and keep it until the release is published.

   If the script stops, its message says what exists. A **published** release is never deleted or edited: installed apps may already have it, so raise the version instead. A **stale draft** from an interrupted run, which was never published, is named with its release ID; inspect it with `gh release view vX.Y.Z` and delete exactly that draft with the `gh api -X DELETE …/releases/<ID>` command the script prints. Then run the script again with a fresh dispatch.
6. Immediately before publishing, run the read-only check against the local manifest the draft step printed:

   ```sh
   python3 scripts/release.py verify target/release-<run>-<suffix>/assets/release-manifest.json
   ```

   It verifies the manifest's signature with the committed Windows key, then requires the draft for that version to target the manifest's commit and to hold exactly the listed files plus the manifest and its signature, comparing each uploaded file's size and SHA-256 by downloading it. Do not publish if it fails. Review the release notes, then publish manually as the latest stable release only after approval. Keep the two desktop channels together because Sparkle follows the latest release and Velopack reads its Windows metadata. Editing a signed appcast, feed or package invalidates its signature.

The draft uses the unsigned Windows output as built in CI. It has no Authenticode signature or signed sparse identity package, so Windows SmartScreen warns on first install. A Windows build with identity requires the optional certificate parameter of [pack.ps1](../windows/pack.ps1) on an authorized Windows machine. CI packs without earlier releases, so there are no delta packages; every update downloads the full package. This workflow does not distribute iOS builds or provision any cloud service.
