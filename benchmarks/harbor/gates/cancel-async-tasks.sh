#!/bin/bash
# From the instruction: /app/run.py defines async run_tasks(tasks, max_concurrent) importable as `from run import
# run_tasks`. Smoke check: all tasks run and no more than max_concurrent run at once.
cd /app || exit 1
python3 - <<'PY'
import asyncio
from run import run_tasks

running = peak = done = 0

def make():
    async def task():
        global running, peak, done
        running += 1
        peak = max(peak, running)
        await asyncio.sleep(0.05)
        running -= 1
        done += 1
    return task

asyncio.run(run_tasks([make() for _ in range(6)], 2))
assert done == 6, f"{done} of 6 tasks finished"
assert peak <= 2, f"{peak} tasks ran at once with max_concurrent=2"
PY
