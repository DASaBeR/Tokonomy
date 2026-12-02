<div align="center">

<img src="docs/assets/banners/tokonomy-github-banner.png" alt="Tokonomy — AI Coding-Agent Orchestration & Engineering Control" width="100%">

<br>

**A strong AI plans. A cheaper AI builds. Automatic checks decide what is accepted.**

[![CI](https://github.com/DASaBeR/Tokonomy/actions/workflows/ci.yml/badge.svg)](https://github.com/DASaBeR/Tokonomy/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![Status: pre-alpha](https://img.shields.io/badge/status-pre--alpha-orange)

</div>

Think of building a house: an expensive architect draws the plan once, affordable builders do the bricklaying, and an inspector with a checklist approves each part. Tokonomy (token + economy) does the same for AI coding. It is an open-source CLI that sits on top of the coding agents you already use. A strong model plans the work once and steps in only where needed: to retry with better instructions, split an oversized unit, review a risky diff, or take over. A cheaper model writes the code, one unit at a time. Deterministic gates (build, lint, tests) decide whether each unit is accepted, not the model's own claim of "done". Every call is recorded in a cost ledger, so you can see what each accepted unit actually cost.

```text
                 T O K O N O M Y
      PLAN  ->  BUILD  ->  PROVE  ->  KEEP

              .-------------------.
             /      ARCHITECT      \
            /    [ STRONG MODEL ]   \
           '------------+------------'
                        | plans once
                        v
              .-------------------.
              |     BLUEPRINT     |
              |  [1] [2] [3] ...  |
              '---------+---------'
                        | one unit at a time
                        v
              .-------------------.
              |     WORKER AI     |
      +------>|  [ CHEAP MODEL ]  |<------------------------------+
      |       '-------------------'                               |
      |                 | writes code                             |
      |                 v                                         |
      |       +-------------------+                               |
      |       |       GATES       |                               |
      |       |build . lint . test|                               |
      |       |  run in a SANDBOX |                               |
      |       |    (no network)   |                               |
      |       +-------------------+                               |
      |                 |                                         |
      |                 v                                         |
      |       <  all gates pass?  >--NO-------------+             |
next  |                 |                           |             |
unit  |                 | YES                       v             |
      |                 v               +-----------------------+ |
      |       +-------------------+     |         RETRY         |-+
      +-------|       COMMIT      |<-+  | worker sees the error |
              |    one per unit   |  |  +-----------------------+
              +-------------------+  |              | still failing?
                        |            |              v
                        v            |  +-----------------------+
             .---------------------. +---  ARCHITECT TAKES OVER |
             |      GIT BRANCH     |    |   fix is gated again  |
             |  (1)--(2)--(3)--(4) |    +-----------------------+
             '---------------------'
                        |
                        v
            [ YOU REVIEW  >  MERGE ]

 .------------------------------------------------------------------.
 |  LEDGER: every call, token, cost, attempt and gate is recorded   |
 '------------------------------------------------------------------'

         STRONG MODEL PLANS AND RESCUES  .  CHEAP MODEL BUILDS
           GATES DECIDE  .  GIT AND LEDGER ARE THE EVIDENCE

                    TRUST EVIDENCE. NOT AI CLAIMS.
```

> ⭐ If you find Tokonomy interesting or useful, consider giving it a star! It helps the project gain visibility and motivates further development. Every star is appreciated.
>
> 🔬 **Work in progress.** We are running more and harder benchmarks, and developing the project further, to find out where the strong-model-plus-cheap-worker approach really saves money and where it does not, and to keep optimizing token usage, cost and reliability. Early results are small and mixed, and we publish them as they are (see [Benchmarks](#benchmarks)). Stars, tasksets and results from your own runs all help.

> **Status: pre-alpha.** The core hypothesis (a strong model used sparingly plus a cheap model verified by gates is cheaper per successful task) is still being tested, and the evidence so far is small. See [what the benchmarks do and do not show](#benchmarks).

## Contents

[The problem](#the-problem) · [What makes it different](#what-makes-tokonomy-different) · [How it works](#how-it-works) · [Modes](#modes) · [Benchmarks](#benchmarks) · [Install](#install) · [Quick start](#quick-start) · [Configuration](#configuration) · [Documentation](#documentation) · [Roadmap](#roadmap) · [Contributing](#contributing) · [License](#license)

## The problem

- **Not every coding task needs the strongest model.** Paying frontier prices for routine edits is wasteful, but cheap models fail on hard sections and drift from your architecture.
- **A cheap run that fails is not a saving.** The honest metric is *cost per successful task*, not cost per token.
- **Routing alone does not scale to projects.** Large builds need a plan, verification, review, and a way to react when a unit turns out to be too big or fails checks.
- **Long agent runs break.** Machines reboot and providers hang. Work that is already verified should not be redone or paid for twice.

Tokonomy treats these as one workflow: plan, execute, verify, review, record.

## What makes Tokonomy different

| Capability | What it does | Why it matters |
|---|---|---|
| **Architect / worker routing** | A strong model plans, reviews and rescues; a cheap model writes the bulk of the code (or `solo` runs the strong executor with gates). Each can come from a different provider (Claude Code, Antigravity, Codex, OpenCode, or any OpenAI-compatible API). | You spend strong-model tokens only where they matter. |
| **Blueprint planning** | The architect reads the repository, then writes analysis, architecture, decisions and detailed units. Code validates the plan and a separate call critiques it before you see it. | The worker gets precise briefs instead of guessing design decisions. |
| **Deterministic gates** | Build, lint, type and test commands decide acceptance. They run in an isolated container (`docker` / `podman`) or disposable Windows Sandbox VM by default. | A model saying "done" counts for nothing. |
| **Three execution modes** | Choose `solo`, `review` (default: non-blocking comments + end-of-run bug fixes), or `supervise` (pre-commit blocking review, extra edge-case tests, splitting, and takeover). | Pick the right balance of cost, autonomy, and verification for the task. |
| **Architectural review** | In `review` mode, the architect spots cross-unit concerns early and offers one-click strong-model bug fixes at the end; in `supervise` mode, risky or failing diffs are sent back or blocked before commit. A review can never override a failing gate. | Catches design issues and defects that green build/test commands miss. |
| **Cost ledger and metering proxy** | Tokens and cost per tier and per purpose (planning, review, extra tests, takeover) are recorded, independent of what the agent reports. | You can see where the money went. |
| **Resume and recovery** | `tokonomy run --resume <run-id>` continues an interrupted run from its last verified commit, including after human decisions (`tokonomy decide`). | Finished work is neither redone nor re-billed. |
| **Git-native live workspace** | Runs execute in place on a dedicated branch (`tokonomy/<run-id>`) with one commit per unit and file-hash watching; finished runs let you stay, switch back, or merge. | Existing toolchains, editors, and dev servers work without worktree friction. |
| **One proxy for everything** | `tokonomy proxy set` routes every model call, login, git and gate command through an HTTP or SOCKS5 proxy. | Works behind V2RayN or a corporate proxy without per-tool setup. |

## How it works

```mermaid
flowchart TD
    A([Task]) --> B["Plan<br/>architect writes a blueprint of units;<br/>code validates it, a critique reviews it"]
    B --> C["Execute<br/>worker implements one unit on<br/>branch tokonomy/<run-id>"]
    C --> D{"Gates<br/>build, lint, tests,<br/>locked regions"}
    D -- pass --> R{"Mode check<br/>solo: commit · review: comments<br/>supervise: blocking review + extra tests"}
    D -- fail --> S["Supervisor / Decisions<br/>retry, escalate, split, or pause"]
    R -- pass --> K["Commit<br/>one commit per unit"]
    R -- request changes --> C
    S -- retry with feedback --> C
    S -- split or takeover (supervise) --> AR["Architect<br/>split oversized unit or take over"]
    AR -- smaller units or fix --> C
    K --> L[("Ledger and report<br/>tokens, cost by purpose,<br/>attempts, reviews, decisions")]
```

1. **Plan.** The architect investigates the repository and returns a blueprint: analysis, architecture, decisions and detailed units. Code checks structure and quality, and a separate critique call challenges the plan.
2. **Execute.** Each unit runs on branch `tokonomy/<run-id>` with hash-based workspace watching and pre-run stash protection.
3. **Gate.** Deterministic commands pass or fail the unit in an isolated container or sandbox.
4. **Decide & Review.** A rule-based supervisor retries with gate output, raises pending decisions when policy requires human input, and routes through `solo`, `review`, or `supervise` checks.
5. **Record.** Every call, attempt, decision and review lands in `.tokonomy/ledger.db`, and `tokonomy report` summarises it.

Design principles: models produce content while policy makes decisions; gates outrank opinions; judge by the git diff, not the agent's report; if it is not in the ledger, it did not happen. Terms such as *gate*, *takeover* and *locked region* are in the [glossary](docs/glossary.md).

## Modes

Tokonomy exposes three execution modes via `--mode` (and `default_mode` in `policy.yaml`):

| Mode | How the work is done | Review & escalation | Use it when |
|---|---|---|---|
| **solo** | Strong model plans and strong executor executes every unit with gates | Retries with gate feedback; pauses/stops on unit failure unless escalation opted in | You want frontier quality everywhere with deterministic gates |
| **review** *(default)* | Architect plans + cheap worker + gates | Non-blocking per-unit comments fed into next unit's brief + optional end-of-run strong bug-fix pass | Everyday builds where cheap execution + light architectural oversight wins |
| **supervise** | Architect plans + cheap worker + gates | Pre-commit blocking review (`risk` / `always`), optional extra edge-case tests (`--extra-tests`), oversized-unit splitting, and architect takeover | Large or risky changes where blocking review and automated escalation pay off |

For benchmarking, `tokonomy bench` compares `--arms solo,review,supervise` by default and also supports two raw, no-plan/no-gate baseline arms (`direct` and `cheap-alone`):

```sh
tokonomy bench examples/tasks.yaml --arms solo,review,supervise,direct,cheap-alone --repeat 3
```

See [docs/benchmarking.md](docs/benchmarking.md) for methodology and [docs/adaptive-supervision.md](docs/adaptive-supervision.md) for supervision details.

## Benchmarks

### Legacy baselines

> **Historical baselines — no equivalence claimed.**
> All benchmark results below were collected under the removed numeric strategy engine (`1`, `1b`, `2`, `3`, `4`, `5`) and earlier isolation settings (separate git worktrees and, in the project-scale run, host-unsafe gates and unrestricted shell flags). The original benchmark folders under `docs/benchmarks/` and `benchmarks/project-scale/` stay unchanged for transparency; **no equivalence is claimed** between these historical strategy baselines and current modes (`solo`, `review`, `supervise`).

#### Project-scale baseline (legacy strategy 5)

Most coding benchmarks use isolated tasks. This earlier experiment ran legacy Strategy 5 on a **realistic, multi-module full-stack product built from a written specification**: an ASP.NET Core API, a Next.js frontend, PostgreSQL and Docker deployment. The project itself is private and is not described beyond its technical shape.

##### At a glance

| Metric | Result |
|---|---|
| Legacy strategy | 5, one run, one plan |
| Models | Claude Sonnet 5.5 plans, supervises and reviews; Gemini 3.8 Flash (high) writes the code (both on subscriptions) |
| Project | Multi-module full-stack: ASP.NET Core, Next.js, PostgreSQL, Docker |
| Plan | 9 planned units; 18 after 2 automatic splits (16 accepted, 2 were split parents) |
| Gate results | All 16 accepted units passed both gate scripts (backend build and tests; frontend typecheck, lint, build and tests) |
| Result size | 89 backend and 141 frontend tests passing; about 27,300 lines added across 167 files (about 7,900 are one lockfile) |
| Worker attempts | 22 for 16 units (4 retries), **0 architect takeovers** |
| Legacy Strategy 5 activity | 3 interventions (2 splits, 1 blocker), 5 plan revisions, 3 lessons, 2 review change requests |
| Cost, passing run | $29.90 API-equivalent: worker $26.07, architect $3.83 (13%); about 5 h of active time |
| Cost, whole experiment | $52.30 API-equivalent over 13 runs, about 9 h 45 min wall time |
| Real money billed | None per token; both models ran on subscriptions |

##### What happened

The experiment started as a legacy Strategy 4 versus Strategy 5 comparison. Legacy Strategy 4 failed on its second unit, which came out at 2,091 lines against a 400-line limit, and could not split units. Continuing with legacy Strategy 5 on that plan completed the build on the 12th run after fixing experiment config limits.

In the passing run:

- **Planning:** one plan of nine units, reused unchanged from the earlier run.
- **Execution:** the worker took 11 to 15 minutes for typical feature units, and 38 minutes for the framework install.
- **Splitting:** two units (1,377 and 10,988 lines in one pass) were over the size limit and were split into smaller parts that passed.
- **Review:** 18 review events produced 14 approvals with warnings, 2 skipped as routine and 2 change requests. Both change requests caught real issues that passed every gate (a global monkey-patch of the API client and fetch; broken backup commands plus contradicting documentation).
- **Supervision:** the architect diagnosed one environment blocker correctly and declined to work around a permission control.

##### Results and observations

Clearly separated by how well each is supported:

| | Observation |
|---|---|
| **Measured** | The plan completed with all gates passing. Cost, attempts, splits, review verdicts and interventions are in [`metrics.json`](benchmarks/project-scale/metrics.json). |
| **Qualitative** | Splitting was necessary at this scale. Review found real defects that the gates did not. The reviewer saw truncated diffs on large units (at least five reviews said so). |
| **Not measured** | Whether the result meets the specification, whether it outperforms legacy Strategy 4 cleanly, and whether lessons prevented repeated mistakes. |

Cost of the passing run by role:

| Role | Purpose | Calls | Cost |
|---|---|---:|---:|
| Worker | implementation | 22 | $26.07 |
| Architect | review | 16 | $3.33 |
| Architect | decomposition | 2 | $0.33 |
| Architect | supervision | 1 | $0.17 |

##### Important limitations

This was an initial project-scale evaluation under legacy Strategy 5, **not** a controlled comparison:

- One run, one plan, one project, non-default `host-unsafe` gates and unrestricted worker shell.
- The configured gates passed, with no independent quality review of the generated code and no paired legacy Strategy 4 comparison under identical settings.
- Costs are API-equivalent estimates.

##### Historical artifacts

| Resource | Description |
|---|---|
| [`benchmark-report.md`](benchmarks/project-scale/benchmark-report.md) | Full historical methodology, execution timeline, results, costs and recommendations. |
| [`metrics.json`](benchmarks/project-scale/metrics.json) | Machine-readable data: per-unit attempts, diffs, commands, reviews, events, lessons and cost breakdowns. |
| [`config/`](benchmarks/project-scale/config/) | Configuration used during the legacy experiment. |
| [`gates/gate.py`](benchmarks/project-scale/gates/gate.py) | Gate script that checks backend and frontend quality gates. |

#### Earlier small-task baselines

These historical comparisons are small and **not conclusive**; read [docs/benchmarking.md](docs/benchmarking.md#legacy-baselines) for full data and limits:

- **Legacy strategy 4 vs strategy 1b** (8 tasks, Claude Sonnet 5.5 strong model, DeepSeek V4.1 Flash worker): Strategy 4 passed 21/21 trials at about $0.047 per successful task, against 23/23 at $0.153 for strategy 1b.
- **Legacy strategy 4 vs 5** (4 tasks with a planted false assumption): both passed 4/4; Strategy 5 cost 16% more because nothing needed supervision ([details](docs/benchmarks/2026-11-13-strategy-4-vs-5/README.md)).
- **Subscriptions pilot** (Opus plans, Gemini 3.8 Flash writes): passed 2/2; tasks were easy and Opus alone (legacy 1b) was cheaper in API-equivalent terms while the split preserved Claude quota.

Run current mode/baseline comparisons with `tokonomy bench --arms solo,review,supervise,direct,cheap-alone`. Contributions of tasksets and results are welcome.

<p align="center">
  <img src="docs/assets/readme/bench-dry-run.png" alt="Output of tokonomy bench --dry-run" width="680">
</p>

## Install

```sh
# Linux / macOS
curl -fsSL https://github.com/DASaBeR/Tokonomy/releases/latest/download/install.sh | sh
```

```powershell
# Windows
irm https://github.com/DASaBeR/Tokonomy/releases/latest/download/install.ps1 | iex
```

Both installers verify SHA-256 checksums. Single-file binaries are published for Linux (x64/arm64, glibc and musl), macOS (x64/arm64) and Windows (x64/arm64). To build from source instead, see [Contributing](#contributing).

**Prerequisites:** `git`, and at least one way to reach a model: a Claude Code, Antigravity or Codex login, or an API key (OpenRouter, Anthropic, Gemini, OpenAI, DeepSeek, or any OpenAI-compatible endpoint). Python is needed if you want the strong model to write acceptance tests or extra edge-case tests. Gate isolation uses **Docker / Podman containers** (cross-platform) or **Windows Sandbox** (Windows-only); see [gate isolation](docs/gate-isolation.md) and the [threat model](docs/threat-model.md) before running on code you do not trust. Run `tokonomy setup` to detect container engines and check readiness.

## Quick start

<p align="center">
  <img src="docs/assets/readme/cli-overview.png" alt="Output of tokonomy --help: the build, init, doctor, plan, run, login, proxy, report and bench commands" width="680">
</p>

**One command.** In any folder:

```sh
tokonomy build "a responsive landing page for a SaaS product"
```

The first time, Tokonomy asks who plans and who codes, and writes the config. It then plans, shows the plan for confirmation, builds and verifies each step in `review` mode by default (or pass `--mode solo|supervise`), and offers to stay on, switch from, or merge the run branch. API keys are checked and kept only as a user environment variable, never in a project file.

<p align="center">
  <img src="docs/assets/readme/setup.png" alt="Output of tokonomy init: detected tools, then the chosen strong and cheap models" width="680">
</p>

**Step by step**, for control over each stage:

```sh
cd your-repo
tokonomy init                                 # detect stack, choose models, write .tokonomy/
tokonomy setup                                # check Docker/Podman containers, sandbox, git and logins
tokonomy doctor                               # verify config, keys, gate tools, and prices
tokonomy plan "Add rate limiting to /login"   # architect writes the plan (or add --mode solo|review|supervise)
tokonomy run                                  # executes units on tokonomy/<run-id>; gates decide; one commit per unit
tokonomy decide                               # inspect or answer any pending human decisions
git merge tokonomy/<run-id>                   # or let `tokonomy run` merge / switch on completion
tokonomy report <run-id>                      # cost per tier and purpose, attempts, reviews, decisions
```

Run `tokonomy` with no arguments in a terminal for an interactive home screen. In a pipe or CI it prints help, and every command supports `--yes` and `--json`.

If a run is interrupted: `tokonomy run --resume <run-id>` ([recovery](docs/recovery.md)).

<details>
<summary><b>Working behind a proxy</b></summary>

```sh
tokonomy proxy set socks5://127.0.0.1:10808   # or an http:// address
tokonomy proxy test                           # checks the proxy, then each model or subscription through it
tokonomy proxy test --live                    # also one tiny real call per model
tokonomy proxy off                            # back to direct connections (the address is kept)
```

The setting is per user, saved in `%LOCALAPPDATA%\tokonomy\proxy.json`, and `TOKONOMY_PROXY` overrides it. Model calls, logins, git and gate commands use it; `localhost` never does. A password inside the proxy address is stored in that file and is visible to workers, so prefer a proxy without one. More in [docs/config.md](docs/config.md#proxy-per-user).

</details>

## Configuration

`tokonomy init` creates a `.tokonomy/` folder at the repository root:

| File | Commit it? | Purpose |
|---|---|---|
| `policy.yaml` | yes | Default mode, models, gates, gate isolation, escalation and review rules, budget |
| `executors.yaml` | yes | Adapters for coding-agent CLIs and the worker's shell permissions |
| `prices.yaml` | yes | Model prices used for cost accounting |
| `ledger.db`, `runs/` | no | Cost ledger and per-run artifacts |

Unknown keys are errors, reported with a line number, and `tokonomy doctor` validates everything. Gates **must** state where they run (`gate_execution`); there is no default and no fallback. Full reference: [docs/config.md](docs/config.md).

## Security

Runs execute in place on `tokonomy/<run-id>` with hash-based workspace watching and pre-run stash protection. Gates run inside an isolated Docker/Podman container or disposable Windows Sandbox VM with no network and no access to your host files by default. Worker CLIs run under per-unit shell approval grants (`shell_needs` -> `tokonomy decide`), scrubbed environment variables, and project-config isolation. Read the [threat model](docs/threat-model.md) before running Tokonomy on code you do not trust. There is no hosted service and no telemetry by default; your code goes only to the providers you configure.

## Documentation

| Topic | Documents |
|---|---|
| **Getting started** | [Quick start](#quick-start) · [Glossary](docs/glossary.md) |
| **Architecture** | [Project brief](PROJECT_BRIEF.md) · [Project overview](PROJECT_OVERVIEW.md) |
| **Modes & supervision** | [Modes overview](#modes) · [Supervision & blocking review (`supervise` mode)](docs/adaptive-supervision.md) |
| **Configuration** | [Configuration reference](docs/config.md) |
| **Execution and recovery** | [Crash recovery](docs/recovery.md) · [Gate isolation](docs/gate-isolation.md) · [Gate isolation research](docs/gate-isolation-research.md) · [Threat model](docs/threat-model.md) |
| **Benchmarking** | [Benchmarking guide and legacy baselines](docs/benchmarking.md) |

## Roadmap

| State | Items |
|---|---|
| **Implemented** | Three execution modes (`solo`, `review`, `supervise`) on live workspace branches with hash watch, pre-run stash, and pending human decisions (`tokonomy decide`); blueprint planning and critique; Docker/Podman container and Windows Sandbox gate isolation; `tokonomy setup`; oversized-unit splitting, blocking review, takeover, and extra edge-case tests in `supervise` mode; crash recovery (`tokonomy run --resume`); cost ledger and metering proxy; 5-arm benchmark harness (`solo`, `review`, `supervise`, `direct`, `cheap-alone`); per-user proxy; adapters for Claude Code, Antigravity, Codex and OpenCode |
| **Planned** | Paired 5-arm benchmarks (`solo`, `review`, `supervise`, `direct`, `cheap-alone`) across diverse repositories; splitting a split part recursively; expanded live container and end-to-end calibration runs |

Nothing in the Planned row is claimed as completed today.

## Contributing

Issues, benchmark results and pull requests are welcome. Report bugs and propose improvements through [GitHub Issues](https://github.com/DASaBeR/Tokonomy/issues). To run locally (requires the .NET 10 SDK):

```sh
git clone https://github.com/DASaBeR/Tokonomy.git
cd Tokonomy
dotnet build
dotnet test
dotnet run --project src/Tokonomy.Cli -- --help
```

Please run `dotnet test` before opening a pull request. There is no separate contribution guide yet.

## License

[MIT](LICENSE) © Mohsen Saberi

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/logos/tokonomy-logo-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/assets/logos/tokonomy-logo-light.png">
    <img src="docs/assets/logos/tokonomy-logo-light.png" alt="Tokonomy" width="220">
  </picture>
</p>

<sub>Keywords: AI coding agents, LLM orchestration, reduce LLM costs, token cost optimization, multi-agent coding, cost per successful task, Claude Code, Codex, Gemini CLI, OpenCode, quality gates, .NET CLI, open source.</sub>
