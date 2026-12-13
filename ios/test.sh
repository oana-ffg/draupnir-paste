#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
work="$(mktemp -d "$TMPDIR/draupnir-tests.XXXXXX")"
trap '/usr/bin/trash "$work"' EXIT
mkdir "$work/fixtures"
xcrun swiftc -swift-version 6 Shared/*.swift App/Pairing.swift Tests/Tests.swift -o "$work/tests"
"$work/tests" "$work/fixtures"
