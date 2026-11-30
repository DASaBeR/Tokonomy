<p>
  <a href="../README.md">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="assets/logos/tokonomy-logo-dark.png">
      <source media="(prefers-color-scheme: light)" srcset="assets/logos/tokonomy-logo-light.png">
      <img src="assets/logos/tokonomy-logo-light.png" alt="Tokonomy" width="200">
    </picture>
  </a>
</p>

# Benchmarking

Tokonomy's premise is a hypothesis. `tokonomy bench` exists to test it on your own tasks before anyone believes it.

## Primary metric

**Cost per successful task** = total spend across all trials of a strategy (attempts, retries, planning) ÷ trials that passed the hidden acceptance check.

A cheap run that fails is not a saving: its cost is still in the numerator.

## Strategies

| Id | Strategy | Question it answers |
|---|---|---|
| direct | The strong CLI run headless on the raw task: the prompt is the task text, no Tokonomy brief file, no plan, no gates, one attempt | What a user gets by simply running the strong tool. The honest baseline for 4 and 5 |
| 1 | Strong model, single shot (task wrapped in the Tokonomy brief) | Quality and cost baseline |
| 1b | Strong model + gates + retry | How much do gates and retries alone help? |
| 2 | Cheap model, single shot | How far does cheap get alone? |
| 3 | Architect plan + cheap worker, no gates | Does the split help by itself? |
| 4 | Architect plan + cheap worker + gates + supervision (takeover) | Does the full approach earn its complexity? |
| 5 | Strategy 4 + adaptive supervision and architectural review | Does keeping the strong model in charge during the run pay for its extra calls? |

The decision after M3 compares **4 vs 1b** (the architect/worker split's own value) and **4 vs 1** (overall). Strategy 4 includes architect takeover (see [config.md](config.md#architect-takeover-strategy-4)); results recorded before takeover existed are not comparable with later ones.

**5 vs 4** isolates adaptive supervision (worker reports, L1-L3 interventions, plan revisions and lessons, splitting,
recovery, risk-based review; see [adaptive-supervision.md](adaptive-supervision.md)). Both use the same planner, so the
planning improvements (blueprint, critique, file inspection) affect strategies 3, 4 and 5 alike. Plans made after the
planner change are not comparable with older strategy 3/4 results.

### Fair comparison options

- `--share-plans` (paired design): every strategy that uses an architect plan executes the **same** plan for a given task
  and repeat. The plan is made once, by the first such trial, and its cost is charged to every trial that uses it (each
  would have had to plan alone). Differences then come from execution, not from planner variance. The cost-by-purpose
  table records the shared plan once.
- `--judge`: after each trial an independent architect call reviews the final diff against the **task alone** (not the
  plan), with the same prompt for every strategy. It is told the task may contain wrong assumptions, so working around
  one is not penalised. Its verdict is stored as an event and never charged to the trial.
- `judges:` in the taskset replaces the single architect judge with several independent ones (an `api` judge on an
  OpenAI-compatible endpoint, or `claude-cli`, `agy-cli`, `codex-cli` on their own logins). Every judge sees the same
  prompt and its verdict is reported **separately**, with a "unanimous approve" column; use judges from a different
  model family than the architect and the worker. An `api` judge needs `base_url`, `api_key_env` (the variable NAME,
  never the key), a price in `prices.yaml` and `--max-judge-usd`, which caps what judging may spend (after that its
  verdict is `Unavailable`). A judge that fails yields `Unavailable`; it never loses the trial.
- `--seed N` shuffles the trial order so strategies are interleaved instead of run in blocks (quota, time of day and
  provider drift then do not line up with one arm). The seed and the order that ran are in the manifest.
- `--max-trials N` caps the number of trials started (the budget on a subscription is a run count);
  `--pause-seconds N` waits between trials; `--stop-after-errors N` (default 3) stops the run after N trials in a row
  ended in an environment error such as a usage limit, so they are not mistaken for failed strategies.
- `preregistration:` in the taskset (hypothesis, success criteria, exclusion rules) is copied into the manifest with a hash
  before the first trial. Write it before running anything.
- The report adds 95% bootstrap intervals for pass rate and cost per success, marked "directional only". They resample
  trials as if independent, so they understate the real uncertainty.
- Every bench writes `runs/<bench-id>.manifest.json` (models, provider kinds, executor and CLI versions, Tokonomy
  version, git commit and a hash of uncommitted changes, policy sections, prompt hashes, task prompt hashes) and
  `runs/<bench-id>.json` (every trial with its ledger-derived statistics) next to the Markdown report.
- *Unplanned changes* counts files the final branch changed that no unit of the final plan named (tests excluded), for
  every strategy with a plan.
- A trial that ended because of the environment (provider outage, usage limit, sandbox) is marked *infra* in the trial
  table. It still counts as a failed trial; re-run it rather than drop it.

### Supervision metrics

Next to cost and pass rate, the report has a **Supervision** table per strategy, read from the ledger of each trial:
units accepted, the share accepted **without an architect takeover**, worker retries, takeovers, interventions (L1 /
L2), plan revisions, review change requests, architectural violations (high-severity review findings), **repeated
mistakes** (failures of the `lessons` check: a corrected mistake made again) and human decisions. `tokonomy report
<run-id>` shows the same per run, with architect spend split by purpose.

### Tasks that exercise supervision

`examples/tasks-adaptive.yaml` holds verified shop-demo tasks whose prompt carries one deliberately **wrong assumption**
(a helper, module or file that does not exist). The hidden acceptance tests and reference solutions are the original
ones, so each task stays achievable. They are meant to provoke plan grounding, worker blocker reports, architect
diagnosis of its own plan error, plan revision and lessons. Combine them with `examples/tasks-extreme.yaml` for repeated
implementation failures. Neither has been calibrated against real models yet.

## Writing a taskset

```yaml
config: .tokonomy            # policy, executors, prices and ledger used for every trial

tasks:
  - id: rate-limit-login
    repo: login-demo         # local dir (git repo or plain dir) or a git URL
    base: HEAD               # commit or ref to start from
    prompt: |
      ...state the public API precisely, as a real ticket would...
    acceptance:
      files: acceptance/rate-limit-login   # copied over the result AFTER the run
      cmd: ["python", "-m", "unittest", "discover", "-s", "tests", "-t", "."]
      timeout_seconds: 120
```

Rules that keep results honest:

1. **Acceptance is hidden.** Workers never see `acceptance.files`. Gates may only use the repo's visible checks.
2. **Check that each task is fair.** The hidden check must fail on the base commit and pass with a reference solution written from the prompt alone. `python examples/verify_tasks.py` does this for the `shop-demo` tasks in `examples/tasks-hard.yaml` (reference solutions live in `examples/reference/`, outside the fixture workers see). Also try near-miss implementations (off-by-one boundaries, a missing edge case) and confirm the hidden tests reject them; weak tests make every strategy look the same.
3. **Repeat trials.** Model output is non-deterministic. Use `--repeat 3` or more and look at the ranges.
4. **Scope your claims.** "On these N tasks in these repos", never in general.
5. **Watch for estimates.** Costs marked *(est.)* include unmetered calls or unpriced models.

## Running

```sh
tokonomy bench examples/tasks.yaml --strategies 1,1b,2,3,4 --repeat 3 --dry-run   # trial matrix + budget ceiling
tokonomy bench examples/tasks.yaml --strategies 1,1b,2 --repeat 3
```

**Spending limit.** `--max-usd 3.00` caps the total across the whole run. Each trial may spend at most the smaller of `budget.max_usd_per_task` and what is left, and no new trial starts once less than $0.01 remains (the run reports how many trials were skipped). Use it whenever the budget is tight, and start with the cheapest strategy (`--strategies 2`) to find out which tasks the cheap model can already solve.

Each trial runs in a fresh clone under the system temp directory. The report is printed and saved to `.tokonomy/runs/bench-<id>.md`; every trial is a normal run in the ledger (`tokonomy report <run-id>`).

Untrusted repositories execute code through their build and test commands. Run tasksets you did not write inside a VM or container.

## Results so far

> **Small and not conclusive.** One taskset, one repository fixture, one executor, one run. Do not generalise from it.

**Setup.** 8 tasks in `examples/tasks-hard.yaml` (the `shop-demo` fixture), success judged only by hidden acceptance tests. Provider: AvalAI. Strong model / architect: `claude-sonnet-5-5` ($2 in / $10 out per million tokens). Cheap worker: `deepseek-v4.1-flash` via OpenCode 1.19.5. Run on 2026-11-09 with `--repeat 3 --max-usd 4.50`; the cap stopped the run, so 4 of 48 trials did not run.

| Strategy | Trials | Passed | Total cost | Cost per success | Cost per trial (min–max) |
|---|---:|---:|---:|---:|---:|
| 1b: strong model + gates + retry | 23 | 23 (100%) | $3.51 | **$0.153** | $0.127–$0.192 |
| 4: architect plan + cheap worker + gates + supervision | 21 | 21 (100%) | $0.99 | **$0.047** | $0.024–$0.077 |

Both strategies passed every trial on 7 of the 8 tasks (3/3 each). `ttl-cache` is incomplete: 1b ran 2 of 3 trials (both passed) and strategy 4 ran none.

**What this does and does not show**

- On these tasks, strategy 4 cost about 3.3× less per successful task than the strong model alone, at the same pass rate.
- The cheap worker never failed, so no takeover was triggered. These tasks do not test where supervision earns its cost.
- With 100% pass rates on both sides, the pass-rate comparison is uninformative. Only the cost difference is measured.
- Sonnet 5.5 used about twice the tokens per task of `gpt-6.1-sol` in an earlier run ($0.153 vs $0.078 per success for 1b), so the strong baseline here is expensive; a cheaper strong model would shrink the gap.
- Not measured: strategies 1, 2 and 3 in this run, other repositories, other languages, other executors, larger tasks.

Needed before any public claim: harder tasks where the cheap worker fails, more than one repository, a second executor, and more repeats.


## Results: strategy 4 vs strategy 5 (2026-11-13)

> **Four tasks, one repeat, subscriptions (Opus plans and supervises, Gemini 3.8 Flash writes code).** Full report,
> methodology and raw data: [benchmarks/2026-11-13-strategy-4-vs-5](benchmarks/2026-11-13-strategy-4-vs-5/README.md).

On `examples/tasks-adaptive.yaml` (tasks with a planted false assumption), with the same plan executed by both
strategies, both passed 4/4 hidden acceptance tests with no unplanned changes. Strategy 5 cost 16% more per task
($0.828 vs $0.713, API-equivalent) and took 37% longer to execute. The planner removed every planted assumption itself,
so strategy 5 never intervened (0 blocker reports, 0 interventions, 0 plan revisions). The benchmark therefore shows
strategy 5's overhead, not its value. **Strategy 5 stays opt-in.** The legacy planner also passed 4/4, at 11% lower
cost per task: its planning was 4.7× cheaper, but its worker needed 44% more cost and time.

## Results so far: Claude Opus + Gemini Flash on subscriptions (pilot)

> **A pilot on tasks that turned out to be easy for Opus.** Two tasks, one trial per cell, run on 2026-11-10. It checks the setup and gives a first look at token use; it does not test whether supervision pays off.

**Setup.** Tasks `cron-next` and `unified-diff` from `examples/tasks-extreme.yaml` (hidden acceptance tests, verified fair with `examples/verify_tasks.py`). Strong model / architect / supervisor: `claude-opus-5-5` on a **Claude Code subscription**. Cheap worker: `gemini-3.8-flash-high` on an **Antigravity subscription**. No API keys. Config: `examples/.tokonomy-opus-gemini/`. Gates and sandboxed hidden tests as in the other runs.

| | Strategy 2 (Gemini alone, single shot) | Strategy 4 (Opus plans + supervises, Gemini writes) | Strategy 1b (Opus alone + gates) |
|---|---|---|---|
| Passed | 2/2 | 2/2 | 2/2 |
| Average time per trial | 8.8 min | 18.6 min | **1.8 min** |
| Opus tokens (fresh input + output) | none | **16k** (+1.6k cache reads) | 57k (+518k cache reads) |
| Gemini tokens (fresh input + output) | 699k (+612k cache reads) | 1.13M (+1.95M cache reads) | none |
| Cost per success, API-equivalent | $0.70 | about $1.40 | **$0.37** |

Cost is an API-equivalent estimate, not money spent: Gemini is priced like `google/gemini-3.8-flash` on OpenRouter ($0.825 in / $4.125 out per million tokens), Opus uses Claude Code's own estimate, and on subscriptions the real marginal cost of both is $0. Antigravity counts thinking tokens in its output. Cache reads are listed separately; input is fresh (uncached) tokens.

**What this shows**

- **The tasks were easy for both models.** Gemini alone, with no gates and no supervision, also passed both. So the pilot cannot show the case supervision exists for. Opus solved both on the first attempt, with one attempt per unit, in under two minutes each. Strategy 4 never needed an architect takeover. So the pilot cannot show the case supervision exists for: a cheap worker that fails and a strong model that rescues it.
- **The practical benefit is saving Claude tokens.** Under strategy 4 the Claude subscription pays only for planning and supervision (about 16k tokens on these two tasks, against 57k plus 518k cache reads when Opus does the work), and the Antigravity subscription does the writing. If your Claude quota is the scarce resource, the simple jobs can go to Gemini and Claude is kept for the hard parts.
- **The price is time and total tokens.** Strategy 4 took about ten times longer and used about twenty times more tokens overall, because Gemini Flash-high spends a lot per call (about 100k input tokens and large thinking output). In API-equivalent dollars Opus alone was cheaper here.
- **On tasks this easy, supervision only added cost.** Strategy 4 did the same job as Gemini alone at about twice the API-equivalent cost and time, because it adds a planning step and per-unit gate runs and retries. Whether that pays off on tasks where the cheap model fails is not measured here.
- **A harness bias was found and fixed along the way.** The first Gemini-alone trials "failed" because the harness discarded the worker's output when a diff exceeded the 400-line limit, even though that strategy has no gates. Strategies without gates now skip the limit, and the re-run passed. Results from before that fix, in any benchmark, are not comparable for strategies 1, 2 and 3.

**Not measured.** More than two tasks, repeats, tasks where Opus alone struggles, and whether the cheap worker plus takeover matches Opus on those.

## Results: Strategy 5 on a project-scale build (2026-11-13)

> **One run, one plan, one project; gates only, with no independent quality review and no paired Strategy 4 result.**
> Full report, per-unit data and the list of Tokonomy bugs found: [benchmarks/project-scale](../benchmarks/project-scale/README.md).

Strategy 5 (Claude Sonnet 5.5 as strong model, Gemini 3.8 Flash as worker, both on subscriptions) built a multi-module full-stack project from a written specification: 16 of 18 units accepted, every unit passed its gates, no architect takeovers, $29.90 API-equivalent for the passing run ($52.30 for the 13 runs of the experiment). Splitting oversized units was necessary three times; two units that passed every gate were sent back by the architectural review for real defects (a global monkey-patch of the API client; broken backup commands and documentation that contradicted the design). Reviews saw truncated diffs on large units. The comparison with Strategy 4 is confounded (different settings), so no claim is made that Strategy 5 beats Strategy 4. The run used a raised diff limit (1000), host gates and an unrestricted worker shell, which are not defaults.
