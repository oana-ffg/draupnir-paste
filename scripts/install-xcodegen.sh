#!/bin/bash
# Install the pinned XcodeGen release into DIR and print its bin directory.
# CI uses this instead of an unpinned Homebrew formula.
set -euo pipefail
dir="$1"
version=2.46.0
archive="$dir/xcodegen-$version.zip"
curl -fsSL --retry 3 "https://github.com/yonaskolb/XcodeGen/releases/download/$version/xcodegen.zip" -o "$archive"
echo "4d9e34b62172d645eed6457cac13fc222569974098ef4ee9c3368bedf0196806  $archive" | shasum -a 256 -c - >&2
ditto -x -k "$archive" "$dir/xcodegen-$version"
"$dir/xcodegen-$version/xcodegen/bin/xcodegen" --version >&2
echo "$dir/xcodegen-$version/xcodegen/bin"
