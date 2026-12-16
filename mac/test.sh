#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p build
work=$(mktemp -d "$PWD/build/check.XXXXXX")
# The agent socket path must fit in 104 bytes, which a long checkout path can
# exceed. The I/O suite also gets a private directory under TMPDIR and uses
# whichever root gives the shorter socket path.
short=$(mktemp -d "${TMPDIR:-/tmp}/dio.XXXXXX")
trap '/usr/bin/trash "$work" "$short"' EXIT
echo "Synthetic fixtures in $work"
if [[ ! -d build/Sparkle/Sparkle.xcframework ]]; then ./sparkle.sh; fi
if [[ -z "${RUST_DIR:-}" ]]; then
    MACOSX_DEPLOYMENT_TARGET=14.0 cargo build --locked --release -p draupnir-paste-core
    RUST_DIR="../target/release"
fi
sparkle="$PWD/build/Sparkle/Sparkle.xcframework/macos-arm64_x86_64"
sources=()
for file in Sources/*.swift; do
    if [[ "$file" != Sources/main.swift ]]; then sources+=("$file"); fi
done
swiftc -swift-version 5 -import-objc-header Bridging.h -F "$sparkle" -Xlinker -rpath -Xlinker "$sparkle" \
    -framework Security -framework SystemConfiguration "$RUST_DIR/libdraupnir_paste_core.a" \
    "${sources[@]}" IO/*.swift Tests/*.swift -o "$work/check"
"$work/check" "$work"
swiftc -swift-version 5 -D DRAUPNIR_IO_TESTS IO/*.swift -o "$work/io"
"$work/io" "$work" "$short"
