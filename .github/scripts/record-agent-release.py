#!/usr/bin/env python3
# =====================================================================================
# FILE PURPOSE (in plain terms):
#   Writes agent.json in the CONTROL repo — the record that authorises the fleet to
#   install a build. It's run by publish-agent.yml (cwd = a clone of the control repo),
#   and it understands the canary ring:
#
#     - Normal build (a push to main, or a manual run without "promote"):
#         * canarySha256 := the new build's hash   (the build under test)
#         * if there ARE canary machines configured -> leave sha256 (the STABLE build)
#           untouched, so only those machines take the new build.
#         * if there are NO canary machines (or this is the first ever publish) ->
#           set sha256 := the new build too, i.e. ship it to everyone. This keeps the
#           old "every push goes to the whole fleet" behaviour when you're not using
#           the canary ring.
#
#     - Promote (a manual run with promote=true, no rebuild):
#         * sha256 := the current canarySha256, so the build the canaries have been
#           running now goes to the whole fleet. The binary already on the dist branch
#           is the one promoted (CI keeps dist == canarySha256), so every machine can
#           download exactly what the canaries validated.
#
#   canaryMachines can be set/cleared with the CANARY_MACHINES_INPUT env (blank = leave
#   as-is; "none" = clear). Everything else in agent.json (enabled, exeUrl, ...) is
#   carried forward untouched, so the kill switch and manual edits survive a publish.
#
#   This is a separate file (not inline YAML) so it can be unit-tested; see
#   tests/ci/test_record_agent_release.py. publish-agent.yml signs the file afterwards.
# =====================================================================================

import json
import os
import sys
import datetime


def hex_only(value):
    """Lower-case hex digits only, so 'sha256:AB..' / casing / spaces all compare equal."""
    return "".join(c for c in (value or "") if c in "0123456789abcdefABCDEF").lower()


def is_sha256(value):
    return len(hex_only(value)) == 64


def main():
    promote = os.environ.get("PROMOTE", "").strip().lower() == "true"
    canary_input = os.environ.get("CANARY_MACHINES_INPUT", "").strip()
    new_sha = os.environ.get("SHA256", "").strip()
    exe_url = os.environ.get("EXE_URL", "").strip()
    commit = os.environ.get("COMMIT", "").strip()
    now = datetime.datetime.now(datetime.timezone.utc).isoformat()

    # Carry forward whatever is already in agent.json (enabled, exeUrl, canaryMachines, ...).
    existing = {}
    if os.path.exists("agent.json"):
        try:
            with open("agent.json") as f:
                existing = json.load(f)
        except (json.JSONDecodeError, OSError) as e:
            print(f"::warning::existing agent.json is unreadable, starting fresh: {e}")
            existing = {}
    if not isinstance(existing, dict):
        existing = {}

    rel = dict(existing)
    rel.setdefault("enabled", True)

    # Update the canary machine list if the operator passed one in.
    if canary_input:
        if canary_input.lower() == "none":
            rel["canaryMachines"] = []
        else:
            rel["canaryMachines"] = [s.strip() for s in canary_input.split(",") if s.strip()]
    canary_machines = rel.get("canaryMachines") or []

    if promote:
        canary = (rel.get("canarySha256") or "").strip()
        if not is_sha256(canary):
            print("::error::promote was requested but agent.json has no canary build to promote.")
            sys.exit(1)
        rel["sha256"] = canary
        rel["publishedUtc"] = now
        print(f"Promoting canary build {hex_only(canary)[:12]} to the whole fleet.")
    else:
        if not is_sha256(new_sha):
            print(f"::error::SHA256 env is not a valid sha256: {new_sha!r}")
            sys.exit(1)
        rel["canarySha256"] = new_sha
        if exe_url:
            rel["exeUrl"] = exe_url
        rel["commit"] = commit
        rel["publishedUtc"] = now
        stable = (rel.get("sha256") or "").strip()
        if not canary_machines or not is_sha256(stable):
            # No canary ring configured, or no stable build recorded yet -> ship to everyone.
            rel["sha256"] = new_sha
            print(f"No canary machines set: publishing build {new_sha[:12]} to the whole fleet.")
        else:
            print(f"Publishing build {new_sha[:12]} to {len(canary_machines)} canary machine(s); "
                  f"stable stays {stable[:12]}. Run this workflow with promote=true to roll it out.")

    # Write with a stable, readable key order.
    ordered = {}
    for key in ("sha256", "canarySha256", "canaryMachines", "exeUrl", "commit", "publishedUtc", "enabled"):
        if key in rel:
            ordered[key] = rel[key]
    for key, value in rel.items():   # keep any other fields we didn't know about
        ordered.setdefault(key, value)

    with open("agent.json", "w") as f:
        json.dump(ordered, f, indent=2)
        f.write("\n")


if __name__ == "__main__":
    main()
