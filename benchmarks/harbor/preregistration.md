# P8 pre-registration: Tokonomy modes vs baselines on Harbor

Status: **draft, not yet approved.** Once the user approves it, this file is frozen. Its SHA-256 is written to
`preregistration.sha256` and recorded in every run manifest. Any later change is a deviation: it is dated, explained
in `deviations.md`, and reported with the results.

Written 2026-12-02, before any arm ran on the Terminal-Bench tasks. Model results seen so far: one roombook smoke
trial (`review` on `roombook-back-to-back`, reward 1, $0.91 API-equivalent). It is not part of the data.

## 1. Question

Do Tokonomy's modes give a lower **cost per successful task** than running the strong model alone, or the cheap model
alone, on multi-step coding tasks? The result is reported whichever way it goes.

## 2. Hypotheses (directional, not claims)

- **H1.** `review` has a lower cost per success than `direct` on roombook.
- **H2.** `review` has a lower cost per success than `direct` on Terminal-Bench.
- **H3.** `supervise` has a pass rate at least as high as `direct`, pooled over both families.
- **H4.** `cheap-alone` has the lowest cost per trial and the lowest pass rate of all arms.
- **H5.** `solo` costs more per success than `direct`, because Tokonomy's planning and gates add overhead to the same
  strong model.

## 3. Arms (5)

| Arm | What runs | Models |
|---|---|---|
| `solo` | `tokonomy build --mode solo` | Opus 5.5 plans and builds |
| `review` | `tokonomy build --mode review` | Opus 5.5 plans and reviews, Hydrogen builds |
| `supervise` | `tokonomy build --mode supervise --extra-tests risky_units` | Opus 5.5 plans and supervises, Hydrogen builds |
| `direct` | `claude -p` once on the raw instruction | Opus 5.5 |
| `cheap-alone` | `agy -p` once on the raw instruction | Hydrogen |

- Strong model: `claude-opus-5-5` at effort `medium` (Claude Code 2.1.316, Claude subscription).
- Cheap model: `gemini-4-hydrogen-medium` (agy 1.5.22, Antigravity subscription).
- A trial that ran on any other model or effort is **invalid**. `arm.json` and the run summary record which model ran.
- Tokonomy build: the commit that adds this file, built with `scripts/build-tokonomy-linux.sh`. Its `BUILD_INFO.json`
  must show `src dirty: 0`.

## 4. Tasks (10)

**Roombook (5):** `back-to-back`, `csv-import`, `daily-quota`, `maintenance`, `cancel-permissions`. These are generated
by `scripts/make_roombook_tasks.py` from `examples/tasks-pilot.yaml`. The visible gate is the task's own test command:
`python -m unittest discover -s tests -t .`.

**Terminal-Bench 2.0 (5):** `gpt2-codegolf`, `make-mips-interpreter`, `write-compressor`, `polyglot-c-py`,
`cancel-async-tasks`.

- Selection rule: see `scripts/select_tb_tasks.py`, seed 20261202. The rule:
  - category `software-engineering`, difficulty medium or hard, no GPU, agent timeout ≤ 1800 s, has a reference solution
  - no `ocr`/`images`/`video`/`no-verified-solution` tags, no `torch-*` tasks
  - shuffle the 11 qualifying tasks with the seed and take the first 5
- Each chosen task's reference solution (Harbor's `oracle` agent) had to score 1 on two runs.
  - `make-doom-for-mips` scored 0 on both oracle runs. Following the rule, it was replaced by the next task in the
    shuffled order, `cancel-async-tasks`, which scored 1 on both.
- None of these tasks ships visible tests. Each gets a smoke script under `gates/`, written from its
  `instruction.md` only and never from the hidden tests. Every gate fails on the untouched task and passes with the
  reference solution (checked 2026-12-02).
  - One exception for `polyglot-c-py`: its image has gcc but no python3, so the gate passes with the reference only
    once python3 is installed. An agent has to install python3 to check its own work, for this gate or any other way.
    The hidden verifier brings its own Python.

**Fairness checks (all passed 2026-12-02):**
- On all 10 tasks, the reference solution scores 1 and doing nothing scores 0.
- For roombook, `examples/verify_pilot.py` confirms that all 10 plausible-but-wrong solutions are caught.

## 5. Conditions, the same for every arm

| Setting | Value |
|---|---|
| Container | The task's own image. One fresh container per trial. Harbor `-n 1`, so trials run one at a time. |
| Shell access | **Open** for every arm: Claude gets `--allowedTools Bash`, agy gets `--dangerously-skip-permissions`. The Harbor container is the isolation boundary. |
| Gates (Tokonomy arms) | The visible gate, plus `locked_regions`. Gates run `host-unsafe` inside the container, so the container is the only isolation. |
| Agent timeout | Roombook: 1800 s. Terminal-Bench: the task timeout × 2 (`--agent-timeout-multiplier 2.0`), which gives 1800 s, or 3600 s for `make-mips-interpreter`. The CLI is killed 180 s before Harbor's limit, so logs and costs are still collected. |
| Worker timeout (Tokonomy) | 1200 s per worker call. |
| Spending cap per trial | None. `max_usd_per_task` is set to 1000, which never triggers, and cost is scored afterwards. |
| Retries | Tokonomy's own policy: at most 2 retries and 1 takeover per unit, `--on-unit-failure skip`. Baselines get one attempt. |
| Network | Claude and Google traffic goes through the proxy at `host.docker.internal:10808`. |
| Instruction | Passed unchanged to every arm, through an environment variable. |

**Deviations from the product defaults, on purpose and for the benchmark only:**
- Gates run host-unsafe inside the container.
- Executor and gate consents are pre-recorded in `.tokonomy/consents.yaml`.
- There is no spending cap.
- Shell access is open.
- A `claude` shim passes the subscription token to Claude Code. Tokonomy removes token-named variables from the
  environment it gives Claude.

## 6. Size, order and stopping

- Size: 10 tasks × 5 arms × **3 repeats = 150 trials**, run in two stages:
  - **Stage A:** roombook, 75 trials.
  - **Stage B:** Terminal-Bench, 75 trials.
  - Stage B starts only after the user gives a separate "go" with the Stage A numbers. Stage A results do not change
    any rule here.
- Trial order: within each stage, every `(task, arm, repeat)` triple is shuffled with `random.Random(20261202)`.
  - One Harbor job per trial, with a 60 s pause between trials.
  - This way time-of-day and quota drift do not line up with one arm.
- Stop and tell the user after 3 infra failures in a row, or when any subscription reports a usage limit. In that
  case, wait for the reset rather than skipping trials.

## 7. Classification of trials

- **Valid:** the arm ran on the pre-registered models and finished or timed out. Reward = the hidden verifier's
  result (1 or 0).
- **Infra:** the environment failed, not the arm. Examples: login, rate or usage limit, proxy or network, provider
  outage, a container setup failure, or a trial with no `arm.json`.
  - Infra trials are **re-run, not dropped**, at most 2 times each.
  - If a trial is still infra after 2 re-runs, it counts as reward 0 with the cost it recorded.
- **Invalid:** the wrong model or effort ran. Invalid trials are re-run like infra trials.
- **Reporting:** the cost of infra and invalid attempts is reported separately and kept out of the primary metric.
  Every re-run is logged in `runs/<date>/run-log.md`.

## 8. Metrics

**Primary: cost per successful task (CPS)**, per arm and per stage:

    CPS(arm) = sum of API-equivalent cost of all valid trials of the arm  /  number of those trials with reward 1

- Failed trials count in the numerator.
- An arm with no successes has no CPS. It is reported as "no successes", not as infinity.

**Cost source.** All figures are API-equivalent estimates. Subscriptions are not billed per token.
- Opus calls use Claude Code's own `total_cost_usd`, in both the Tokonomy arms and `direct`.
- Hydrogen calls use the token counts agy reports, at the rates in `config/prices.yaml`. Hydrogen's output tokens
  already include thinking tokens, and both arms count them the same way.
- The Hydrogen rate must be confirmed against Google's official price page before anything is published. If it
  changes, CPS is recomputed for every arm with the new rate. The effect is reported.

**Secondary metrics:**
- Pass rate.
- Wall time per trial.
- Tokonomy supervision metrics from the run reports: units, attempts, takeovers, review findings.
- DeepSeek judge verdicts on `final.diff` (`deepseek-v4.1-flash` via AvalAI, rubric fixed before judging, S7).
- Usefulness of review comments: the user spot-checks a fixed random sample of 10 comments, drawn with the same seed
  before reading any of them.
- Estimate accuracy: Tokonomy's cost estimate vs the actual cost, where an estimate was produced.

## 9. Analysis

- For each stage, and pooled over both: the CPS ratio of each Tokonomy arm to `direct`, and to `cheap-alone`.
- Uncertainty: a 95% bootstrap interval that resamples tasks with replacement, 10,000 draws, seed 20261202. Repeats
  stay grouped with their task.
- How to read a ratio:
  - **lower** if the whole interval is below 1
  - **higher** if the whole interval is above 1
  - otherwise **no detectable difference**
- With 5 tasks per stage, the test has little power. "No detectable difference" is the expected outcome unless the
  effect is large. It is reported as such and never as "equal".
- Pass rates are compared the same way: a bootstrap interval for the difference in pass rate.
- Every trial's row (task, arm, repeat, reward, cost, time, classification) is published with the results, so anyone
  can recompute everything.

## 10. What would change the conclusions

- A bug found in the adapter or in Tokonomy during the run means stop, fix, and re-run the affected arm on every task.
  This is logged as a deviation.
- If the Hydrogen price is off by more than 2× from the rate used, H1, H2 and H4 are reported under both prices.
