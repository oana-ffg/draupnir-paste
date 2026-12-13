#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
case "${1:-device}" in
  device) target=aarch64-apple-ios ;;
  simulator) target=aarch64-apple-ios-sim ;;
  *) echo "Usage: $0 [device|simulator]" >&2; exit 2 ;;
esac
cargo build --locked --release --package draupnir-paste-core --target "$target"
xcrun swift MakeIcon.swift
xcodegen generate
