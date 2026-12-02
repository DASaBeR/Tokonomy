"""Build Harbor-format tasks from the M3 pilot taskset (examples/tasks-pilot.yaml).

    python make_roombook_tasks.py back-to-back [csv-import ...]     # ids; no ids = all

Per task it writes benchmarks/harbor/tasks/roombook-<id>/:
    instruction.md      the task prompt, verbatim
    task.toml           Harbor task config
    environment/        Dockerfile + the fixture repo (examples/roombook) at its current state
    tests/test.sh       overlays the hidden acceptance tests, runs the acceptance command, writes the reward
    tests/acceptance/   the hidden acceptance files (only uploaded after the agent has finished)
    solution/           reference solution + solve.sh (used only by the oracle agent)

Needs PyYAML (present in Harbor's environment). Generated task folders are reproducible, so they are not hand-edited.
"""

from __future__ import annotations

import pathlib
import shutil
import sys

import yaml

HERE = pathlib.Path(__file__).resolve().parent
BENCH = HERE.parent
REPO = BENCH.parent.parent
EXAMPLES = REPO / "examples"
OUT = BENCH / "tasks"

TASK_TOML = """version = "1.0"

[metadata]
author_name = "Tokonomy"
difficulty = "medium"
category = "software-engineering"
tags = [ "python", "roombook", "m3-pilot",]

[verifier]
timeout_sec = 600.0

[agent]
timeout_sec = 1800.0

[environment]
build_timeout_sec = 900.0
cpus = 2
memory = "4G"
storage = "10G"
"""

DOCKERFILE = """FROM python:3.12-slim-bookworm

# tzdata: roombook uses zoneinfo and the slim image has no timezone database.
RUN apt-get update && apt-get install -y --no-install-recommends git tzdata && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY app/ /app/
"""

TEST_SH = """#!/bin/bash
# Hidden acceptance check. Harbor uploads /tests only after the agent has finished.
mkdir -p /logs/verifier
echo 0 > /logs/verifier/reward.txt
cd /app || exit 1
# acceptance/ also holds frozen copies of tests/helpers.py and tests/__init__.py, so an agent that
# refactors the helpers cannot fail the hidden test by accident.
cp -r /tests/acceptance/. /app/
{cmd} > /logs/verifier/test-output.txt 2>&1
if [ $? -eq 0 ]; then
  echo 1 > /logs/verifier/reward.txt
else
  echo 0 > /logs/verifier/reward.txt
fi
"""

SOLVE_SH = """#!/bin/bash
# Reference solution (oracle agent only): overlay the reference files on the fixture.
cp -r /solution/reference/. /app/
"""

IGNORE = shutil.ignore_patterns("__pycache__", "*.pyc", ".git", ".pytest_cache")


def build(task: dict) -> pathlib.Path:
    tid = task["id"]
    root = OUT / f"roombook-{tid}"
    if root.exists():
        shutil.rmtree(root)
    (root / "environment").mkdir(parents=True)
    (root / "tests").mkdir()
    (root / "solution").mkdir()

    (root / "instruction.md").write_text(task["prompt"].rstrip() + "\n", encoding="utf-8", newline="\n")
    (root / "task.toml").write_text(TASK_TOML, encoding="utf-8", newline="\n")
    (root / "environment" / "Dockerfile").write_text(DOCKERFILE, encoding="utf-8", newline="\n")
    shutil.copytree(EXAMPLES / task["repo"], root / "environment" / "app", ignore=IGNORE)

    acc = task["acceptance"]
    cmd = " ".join(acc["cmd"])
    (root / "tests" / "test.sh").write_text(TEST_SH.format(cmd=cmd), encoding="utf-8", newline="\n")
    shutil.copytree(EXAMPLES / acc["files"], root / "tests" / "acceptance", ignore=IGNORE)
    for frozen in ("helpers.py", "__init__.py"):
        shutil.copy2(EXAMPLES / task["repo"] / "tests" / frozen, root / "tests" / "acceptance" / "tests" / frozen)

    (root / "solution" / "solve.sh").write_text(SOLVE_SH, encoding="utf-8", newline="\n")
    shutil.copytree(EXAMPLES / "pilot" / "reference" / tid, root / "solution" / "reference", ignore=IGNORE)
    return root


def main(argv: list[str]) -> int:
    doc = yaml.safe_load((EXAMPLES / "tasks-pilot.yaml").read_text(encoding="utf-8"))
    tasks = {t["id"]: t for t in doc["tasks"]}
    ids = argv or list(tasks)
    missing = [i for i in ids if i not in tasks]
    if missing:
        print(f"unknown task id(s): {missing}; known: {sorted(tasks)}", file=sys.stderr)
        return 2
    for tid in ids:
        root = build(tasks[tid])
        print(f"wrote {root.relative_to(REPO)}  (gate: {' '.join(tasks[tid]['acceptance']['cmd'])})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
