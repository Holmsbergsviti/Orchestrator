#!/usr/bin/env python3
# =====================================================================================
# FILE PURPOSE (in plain terms):
#   Checks for .github/scripts/record-agent-release.py — the script that writes
#   agent.json with the canary-ring logic. These run without any GitHub Actions
#   machinery: each case sets up a temp dir with (optionally) an existing agent.json,
#   runs the script with a set of env vars, and asserts on the agent.json it writes.
#   Run it directly:  python3 -I tests/ci/test_record_agent_release.py
# =====================================================================================

import json
import os
import subprocess
import sys
import tempfile

SCRIPT = os.path.join(os.path.dirname(__file__), "..", "..", ".github", "scripts", "record-agent-release.py")
SHA_A = "a" * 64
SHA_B = "b" * 64
SHA_C = "c" * 64
failures = []


def run(existing=None, env=None, expect_fail=False):
    d = tempfile.mkdtemp()
    if existing is not None:
        with open(os.path.join(d, "agent.json"), "w") as f:
            json.dump(existing, f)
    full_env = dict(os.environ)
    full_env.update(env or {})
    r = subprocess.run([sys.executable, "-I", os.path.abspath(SCRIPT)],
                       cwd=d, env=full_env, capture_output=True, text=True)
    if expect_fail:
        assert r.returncode != 0, f"expected failure, got success: {r.stdout}\n{r.stderr}"
        return None
    assert r.returncode == 0, f"script failed: {r.stdout}\n{r.stderr}"
    with open(os.path.join(d, "agent.json")) as f:
        return json.load(f)


def check(name, fn):
    try:
        fn()
        print(f"  ok: {name}")
    except AssertionError as e:
        failures.append(f"{name}: {e}")
        print(f"  FAIL: {name}: {e}")


# 1. No canary machines, first publish -> ships to everyone (sha256 == new build).
def t1():
    out = run(existing=None, env={"PROMOTE": "false", "SHA256": SHA_A,
                                  "EXE_URL": "https://x/agent.exe", "COMMIT": "abc123"})
    assert out["sha256"] == SHA_A, out
    assert out["canarySha256"] == SHA_A, out
    assert out["exeUrl"] == "https://x/agent.exe"
    assert out.get("enabled") is True
check("no canaries -> whole fleet", t1)


# 2. Canary machines set -> new build goes to canarySha256 only; stable sha256 unchanged.
def t2():
    out = run(existing={"sha256": SHA_A, "enabled": True, "exeUrl": "https://x/agent.exe",
                        "canaryMachines": ["lab-pc"]},
              env={"PROMOTE": "false", "SHA256": SHA_B, "COMMIT": "def456"})
    assert out["sha256"] == SHA_A, out      # stable pinned
    assert out["canarySha256"] == SHA_B, out
    assert out["canaryMachines"] == ["lab-pc"], out
check("with canaries -> canary only, stable pinned", t2)


# 3. Setting canary machines via input from a clean 'everyone' state.
def t3():
    out = run(existing={"sha256": SHA_A, "enabled": True, "exeUrl": "https://x/agent.exe"},
              env={"PROMOTE": "false", "SHA256": SHA_B,
                   "CANARY_MACHINES_INPUT": "lab-pc, test-laptop"})
    assert out["canaryMachines"] == ["lab-pc", "test-laptop"], out
    assert out["sha256"] == SHA_A, out       # stable stays because canaries are now set
    assert out["canarySha256"] == SHA_B, out
check("CANARY_MACHINES_INPUT sets the list", t3)


# 4. Promote -> stable becomes the current canary, no rebuild needed.
def t4():
    out = run(existing={"sha256": SHA_A, "canarySha256": SHA_B, "enabled": True,
                        "exeUrl": "https://x/agent.exe", "canaryMachines": ["lab-pc"]},
              env={"PROMOTE": "true"})
    assert out["sha256"] == SHA_B, out       # promoted
    assert out["canarySha256"] == SHA_B, out
check("promote -> stable := canary", t4)


# 5. Promote with no canary build present -> hard error (nothing to promote).
def t5():
    run(existing={"sha256": SHA_A, "enabled": True, "exeUrl": "https://x/agent.exe"},
        env={"PROMOTE": "true"}, expect_fail=True)
check("promote with no canary -> fails", t5)


# 6. Clearing canaries with "none", on a normal build -> back to whole-fleet.
def t6():
    out = run(existing={"sha256": SHA_A, "canarySha256": SHA_B, "enabled": True,
                        "exeUrl": "https://x/agent.exe", "canaryMachines": ["lab-pc"]},
              env={"PROMOTE": "false", "SHA256": SHA_C, "CANARY_MACHINES_INPUT": "none"})
    assert out["canaryMachines"] == [], out
    assert out["sha256"] == SHA_C, out        # no canaries now -> everyone gets the new build
    assert out["canarySha256"] == SHA_C, out
check("CANARY_MACHINES_INPUT=none clears and ships to all", t6)


# 7. The kill switch and unknown fields are carried through a publish.
def t7():
    out = run(existing={"sha256": SHA_A, "enabled": False, "exeUrl": "https://x/agent.exe",
                        "somethingNew": 42},
              env={"PROMOTE": "false", "SHA256": SHA_B})
    assert out["enabled"] is False, out       # brake preserved
    assert out["somethingNew"] == 42, out     # forward-compatible
check("enabled:false and unknown fields survive", t7)


if __name__ == "__main__":
    if failures:
        print(f"\n{len(failures)} failure(s).")
        sys.exit(1)
    print("\nAll record-agent-release scenarios passed.")
