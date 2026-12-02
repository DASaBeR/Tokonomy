"""Pick the Terminal-Bench 2.0 subset for P8 with a written rule, before any arm runs on these tasks.

    python select_tb_tasks.py <terminal-bench-dir> [seed]

Rule (pre-registered in preregistration.md):
  keep   category == software-engineering, difficulty in {medium, hard}, no GPU, agent timeout <= 1800 s
  drop   tags containing ocr, images, video, or no-verified-solution; ids starting with torch- (heavy ML installs)
  order  the remaining ids sorted by name, shuffled with random.Random(seed); take the first 5
  then   each chosen task's oracle must score 1 on two runs; a task that fails is replaced by the next id in the shuffled order
The script prints the full shuffled order so replacements are deterministic. It never looks at model results.
"""

from __future__ import annotations

import pathlib
import random
import sys
import tomllib

DEFAULT_SEED = 20261202
DROP_TAGS = {"ocr", "images", "video", "no-verified-solution"}


def qualifying(root: pathlib.Path) -> list[str]:
    ids = []
    for toml in sorted(root.glob("*/task.toml")):
        doc = tomllib.loads(toml.read_text())
        md, env, agent = doc.get("metadata", {}), doc.get("environment", {}), doc.get("agent", {})
        tags = set(md.get("tags") or [])
        name = toml.parent.name
        if (
            md.get("category") == "software-engineering"
            and md.get("difficulty") in ("medium", "hard")
            and not env.get("gpus")
            and float(agent.get("timeout_sec") or 0) <= 1800
            and not (tags & DROP_TAGS)
            and not name.startswith("torch-")
            and (toml.parent / "solution" / "solve.sh").exists()
        ):
            ids.append(name)
    return ids


def main(argv: list[str]) -> int:
    root = pathlib.Path(argv[0])
    seed = int(argv[1]) if len(argv) > 1 else DEFAULT_SEED
    ids = qualifying(root)
    order = list(ids)
    random.Random(seed).shuffle(order)
    print(f"seed {seed}; {len(ids)} qualifying: {', '.join(ids)}")
    print(f"shuffled order: {', '.join(order)}")
    print(f"chosen (first 5): {', '.join(order[:5])}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
