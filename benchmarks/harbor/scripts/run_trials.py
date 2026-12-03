"""Run P8 trials one at a time through Harbor, in the pre-registered shuffled order.

    python run_trials.py --stage smoke --out ~/p8-jobs/s5 --roombook back-to-back --tb polyglot-c-py [--repeats 1]

Runs inside WSL with Harbor's Python. Every trial is its own Harbor job (arms interleaved by the seeded shuffle, so
time-of-day and quota drift do not line up with one arm), with a pause between trials. Stops after 3 infra failures in
a row. Needs CLAUDE_CODE_OAUTH_TOKEN in the environment (pass it with WSLENV; it is never written anywhere here).
Writes <out>/run-log.md and <out>/trials.jsonl (one row per trial: task, arm, repeat, reward, cost, seconds, infra).
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import pathlib
import random
import shutil
import subprocess
import sys
import time

BENCH = pathlib.Path(__file__).resolve().parents[1]
HARBOR = shutil.which("harbor") or str(pathlib.Path.home() / ".local/share/uv/tools/harbor/bin/harbor")
SEED = 20261202
ARMS = {
    "solo": ("TokonomyAgent", ["mode=solo"]),
    "review": ("TokonomyAgent", ["mode=review"]),
    "supervise": ("TokonomyAgent", ["mode=supervise"]),
    "direct": ("DirectClaudeAgent", []),
    "cheap-alone": ("CheapAloneAgent", []),
}
ROOMBOOK_GATE = "python -m unittest discover -s tests -t ."
# Harbor's agent timeout is the task value (roombook 1800 s) times the multiplier (Terminal-Bench 2.0): the adapter's
# internal timeout must stay under it, with a margin for collecting logs.
TB_MULTIPLIER = 2.0
INTERNAL_TIMEOUT_MARGIN = 180


def task_spec(kind: str, name: str) -> dict:
    if kind == "roombook":
        return {"path": BENCH / "tasks", "include": f"roombook-{name}", "gate": ["gate_command=" + ROOMBOOK_GATE],
                "extra": [], "agent_timeout": 1800}
    tb = pathlib.Path.home() / "tb2" / "terminal-bench"
    import tomllib
    base = float(tomllib.loads((tb / name / "task.toml").read_text())["agent"]["timeout_sec"])
    return {"path": tb, "include": name, "gate": [f"gate_file=gates/{name}.sh"],
            "extra": ["--agent-timeout-multiplier", str(TB_MULTIPLIER)], "agent_timeout": int(base * TB_MULTIPLIER)}


def docker_ok() -> bool:
    return subprocess.run(["docker", "info"], capture_output=True, timeout=60).returncode == 0


def run_trial(out: pathlib.Path, kind: str, task: str, arm: str, repeat: int) -> dict:
    spec = task_spec(kind, task)
    cls, kwargs = ARMS[arm]
    job = f"{kind[:2]}-{task}-{arm}-r{repeat}"
    jobs = out / "jobs"
    shutil.rmtree(jobs / job, ignore_errors=True)
    cmd = [HARBOR, "run", "-p", str(spec["path"]), "-i", spec["include"], "-a", f"tokonomy_harbor.agents:{cls}",
           "-n", "1", "-o", str(jobs), "--job-name", job, "-y", *spec["extra"]]
    for kv in kwargs + spec["gate"] + [f"trial_timeout_s={spec['agent_timeout'] - INTERNAL_TIMEOUT_MARGIN}"]:
        cmd += ["--ak", kv]
    env = {**os.environ, "PYTHONPATH": str(BENCH), "PYTHONWARNINGS": "ignore"}
    start = time.time()
    proc = subprocess.run(cmd, env=env, capture_output=True, text=True)
    seconds = round(time.time() - start)
    row = {"task": f"{kind}:{task}", "arm": arm, "repeat": repeat, "job": job, "seconds": seconds,
           "harbor_exit": proc.returncode, "reward": None, "cost_usd": None, "infra": None, "infra_reason": None,
           "exception": None, "arm_json": False}
    trial_dirs = sorted((jobs / job).glob("*__*/"))
    if trial_dirs:
        t = trial_dirs[0]
        try:
            row["reward"] = float((t / "verifier" / "reward.txt").read_text().strip())
        except (OSError, ValueError):
            pass
        try:
            result = json.loads((t / "result.json").read_text())
            row["exception"] = (result.get("exception_info") or {}).get("exception_type")
            row["cost_usd"] = (result.get("agent_result") or {}).get("cost_usd")
        except (OSError, ValueError):
            pass
        try:
            arm_doc = json.loads((t / "agent" / "arm.json").read_text())
            row.update(arm_json=True, infra=arm_doc.get("infra"), infra_reason=arm_doc.get("infra_reason"))
            if row["cost_usd"] is None:
                row["cost_usd"] = (arm_doc.get("run_summary") or {}).get("cost_usd")
        except (OSError, ValueError):
            pass
    # A trial without arm.json, or one that raised during setup, counts as infra (pre-registration, section 7).
    if not row["arm_json"] or row["exception"]:
        row["infra"] = True
        row["infra_reason"] = row["infra_reason"] or f"no arm.json or exception ({row['exception']})"
    return row


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--roombook", nargs="*", default=[])
    ap.add_argument("--tb", nargs="*", default=[])
    ap.add_argument("--repeats", type=int, default=1)
    ap.add_argument("--pause", type=int, default=60)
    ap.add_argument("--arms", nargs="*", default=list(ARMS))
    args = ap.parse_args()
    if not os.environ.get("CLAUDE_CODE_OAUTH_TOKEN"):
        print("CLAUDE_CODE_OAUTH_TOKEN is not set", file=sys.stderr)
        return 3
    out = pathlib.Path(args.out).expanduser()
    out.mkdir(parents=True, exist_ok=True)

    trials = [(k, t, a, r) for k, names in (("roombook", args.roombook), ("tb", args.tb)) for t in names
              for a in args.arms for r in range(1, args.repeats + 1)]
    random.Random(SEED).shuffle(trials)
    log = out / "run-log.md"
    rows = out / "trials.jsonl"

    def note(text: str) -> None:
        line = f"- {dt.datetime.now(dt.timezone.utc):%Y-%m-%d %H:%M:%SZ} {text}"
        print(line, flush=True)
        with log.open("a") as f:
            f.write(line + "\n")

    # Resume: a trial that already has a valid (non-infra) row is not run again; infra trials are re-run (pre-registration 7).
    done = set()
    if rows.exists():
        for line in rows.read_text().splitlines():
            r = json.loads(line)
            if r.get("infra") is False:
                done.add((r["task"], r["arm"], r["repeat"]))
    trials = [t for t in trials if (f"{t[0]}:{t[1]}", t[2], t[3]) not in done]
    note(f"start: {len(trials)} trials, seed {SEED}, pause {args.pause}s, order: " + ", ".join(f"{k}:{t}/{a}/r{r}" for k, t, a, r in trials))
    infra_streak = 0
    for i, (kind, task, arm, repeat) in enumerate(trials, 1):
        if not docker_ok():
            note("docker is not answering; stopping before the next trial")
            return 4
        note(f"trial {i}/{len(trials)} start: {kind}:{task} {arm} r{repeat}")
        row = run_trial(out, kind, task, arm, repeat)
        with rows.open("a") as f:
            f.write(json.dumps(row) + "\n")
        note(f"trial {i}/{len(trials)} done: reward={row['reward']} cost={row['cost_usd']} seconds={row['seconds']} "
             f"infra={row['infra']} ({row['infra_reason']})")
        infra_streak = infra_streak + 1 if row["infra"] else 0
        if infra_streak >= 3:
            note("3 infra failures in a row: stopping; tell the owner (do not burn quota)")
            return 5
        if i < len(trials):
            time.sleep(args.pause)
    note("finished")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
