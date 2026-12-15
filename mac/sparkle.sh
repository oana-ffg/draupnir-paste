#!/bin/bash
set -euo pipefail
# Without an argument, install into mac/build/Sparkle wherever this script is run from.
out="${1:-$(cd "$(dirname "$0")" && pwd)/build/Sparkle}"
if [[ $# -gt 0 ]]; then
    mkdir "$out"
fi
# Pin the official binary artifact and verify before extracting. No GitHub credentials needed.
artifact="$out/Sparkle-2.10.1.zip"
mkdir -p "$out"
if [[ ! -f "$artifact" ]]; then
    curl -fsSL --retry 3 https://github.com/sparkle-project/Sparkle/releases/download/2.10.1/Sparkle-for-Swift-Package-Manager.zip -o "$artifact.part"
    mv "$artifact.part" "$artifact"
fi
echo "4c2e48a3e50ebcc2c88a58a4c7264a1a99c3c31857ce754357afb9cdb323022a  $artifact" | shasum -a 256 -c -
ditto -x -k "$artifact" "$out"
