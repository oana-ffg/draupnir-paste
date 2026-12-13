#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
derived="${1:-$PWD/build}"
if [[ $# -gt 0 ]]; then shift; fi
if [[ -z "${RUST_DIR:-}" ]]; then
    MACOSX_DEPLOYMENT_TARGET=14.0 cargo build --locked --release -p draupnir-paste-core
    RUST_DIR="$(cd .. && pwd)/target/release"
fi
./sparkle.sh
xcodegen generate
xcodebuild -project Draupnir.xcodeproj -scheme Draupnir -configuration Release \
  -derivedDataPath "$derived" -destination 'platform=macOS,arch='"$(uname -m)" \
  ONLY_ACTIVE_ARCH=YES CODE_SIGNING_ALLOWED=NO "RUST_DIR=$RUST_DIR" \
  "SPARKLE_PUBLIC_KEY=${SPARKLE_PUBLIC_KEY:-}" "$@" build
