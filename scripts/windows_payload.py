"""Shared checks for the Windows publish directory and the full update package."""

import json

BRIDGE = "draupnir_windows.dll"
DEPS = "Draupnir.Paste.deps.json"
PROJECTIONS = {"microsoft.windows.sdk.net.dll", "winrt.runtime.dll"}


def projection_problems(paths, deps):
    problems = [
        f"Unexpected Windows SDK projection file {path}"
        for path in paths
        if path.rsplit("/", 1)[-1].casefold() in PROJECTIONS
    ]
    # Include inactive targets and runtime packs, even if a later packaging
    # step happened to remove the DLLs themselves.
    metadata = json.dumps(deps).casefold()
    if any(name in metadata for name in (*PROJECTIONS, "microsoft.windows.sdk.net.ref")):
        problems.append(f"{DEPS} still references the Windows SDK projection")
    return problems
