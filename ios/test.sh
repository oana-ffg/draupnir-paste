#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
work="$(mktemp -d "$TMPDIR/draupnir-tests.XXXXXX")"
trap '/usr/bin/trash "$work"' EXIT
mkdir "$work/fixtures"
cargo build --locked --package draupnir-paste-core
xcrun swiftc -swift-version 6 -import-objc-header App/Bridge.h \
  Shared/*.swift App/Pairing.swift App/RefreshCycle.swift App/Core.swift App/Pager.swift App/Services.swift \
  App/ImageCapture.swift App/Thumbnails.swift App/SyncSchedule.swift App/SyncJournal.swift App/SyncCoordinator.swift \
  App/Problems.swift App/PrivacyGate.swift App/HistoryModel.swift Tests/*.swift \
  ../target/debug/libdraupnir_paste_core.a -liconv -framework Security -o "$work/tests"
"$work/tests" "$work/fixtures"
