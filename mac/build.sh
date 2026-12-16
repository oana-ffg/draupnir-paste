#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
derived="${1:-$PWD/build}"
if [[ $# -gt 0 ]]; then shift; fi
if [[ -z "${RUST_DIR:-}" ]]; then
    MACOSX_DEPLOYMENT_TARGET=14.0 cargo build --locked --release -p draupnir-paste-core
    RUST_DIR="$(cd .. && pwd)/target/release"
fi
# The committed macOS update key is the only source of SUPublicEDKey. Without it the app
# builds with updates unavailable.
key_file=../assets/update-public-key-mac.txt
update_key=""
if [[ -f "$key_file" ]]; then
    update_key="$(<"$key_file")"
else
    echo "note: $key_file is missing; this build cannot install updates" >&2
fi
./sparkle.sh
xcodegen generate
xcodebuild -project Draupnir.xcodeproj -scheme Draupnir -configuration Release \
  -derivedDataPath "$derived" -destination 'platform=macOS,arch='"$(uname -m)" \
  ONLY_ACTIVE_ARCH=YES CODE_SIGNING_ALLOWED=NO "RUST_DIR=$RUST_DIR" \
  "SPARKLE_PUBLIC_KEY=$update_key" "$@" build
