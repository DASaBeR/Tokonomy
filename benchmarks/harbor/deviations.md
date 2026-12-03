# Deviations from the frozen pre-registration

`preregistration.md` (SHA-256 in `preregistration.sha256`) is not edited. Every departure from it, and every adapter
or product fix made after it was frozen, is listed here with the date, the reason and what it affects.

## 2026-12-03, found by the S5 smoke run

| # | Change | Why | Affects |
|---|---|---|---|
| D1 | The `direct` arm runs with `--permission-mode bypassPermissions` instead of `acceptEdits` plus `--allowedTools Bash` (it keeps `--allowedTools Bash`). | Tokonomy's own open-shell switch, `permissions.allow_all_commands: true`, makes the Claude executor use `bypassPermissions`. The pre-registered intent (open shell for every arm) is unchanged; this makes the mechanism the same in every Claude arm. | `direct` only. |
| D2 | Both Tokonomy executors set `permissions.allow_all_commands: true` (the product's mechanism), not hand-written flags. agy gets `--dangerously-skip-permissions` and no `--sandbox` from the product. | Without it, a unit that lists shell commands raises a ShellApproval decision. A non-interactive run never auto-approves it and stops with exit 3 and 0 attempts. | `solo`, `review`, `supervise`. |
| D3 | `isolation.worker_env_allow` lists `P8_CLAUDE_LOGIN` and `IS_SANDBOX`. | Executors only see allowlisted variables. Without them the Claude Code worker had no login and refused `bypassPermissions` as root ("cannot be used with root/sudo privileges"). | `solo` (the strong executor as worker); takeovers in `review` and `supervise`. |
| D4 | Container setup retries the whole apt step up to 4 times (and `curl --retry 5`). | The proxy path from containers dropped connections now and then during `apt` (7 setup failures in the smoke run, none reproducible in a 40-parallel burst test). | All arms, setup only. |
| D5 | The baseline git commit uses `--allow-empty`. | `polyglot-c-py` starts with an empty `/app`. | All arms on that task. |
| D6 | agy token accounting: cached tokens are separate from input tokens (a real result had 94,179 cached against 32,599 input). The adapter's `cheap-alone` cost was too low by about 2.4×; fixed and costs recomputed. | Tokonomy's own pricing already reads agy this way. | `cheap-alone` cost. |
| D7 | `AgyUsageParser` counts agy `output_tokens` once, because thinking tokens are already inside it (committed in `b55f2cd`). | `total_tokens` = input + output in real results. | `review`, `supervise` worker cost (committed before the freeze). |
| D8 | Infra classification reads Claude's structured `api_error_status` (401, 403, 429, 5xx), never the model's text. | A 401 login failure was recorded as a task failure in the infra simulation. | `direct` classification. |
| D9 | Trials with no `arm.json`, or whose Harbor trial raised an exception, count as infra. | Matches section 7, now enforced by `scripts/run_trials.py`. | All arms. |

## What the smoke run did not exercise

- Setup-failure retries (D4) were added after the failures; the second pass had no setup failure, so D4 is untested.
- `solo` ran once on each task on the final config after D2 and D3 (both passed). `review` and `supervise` ran once each per task
  on a config that differs from the final one only by D3 and the cache accounting; they are not re-run before Stage A.
