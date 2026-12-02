# Tokonomy on Harbor (P8)

Runs the three Tokonomy modes (`solo`, `review`, `supervise`) and two baselines (`direct`, `cheap-alone`) on Harbor tasks, so cost per successful task can be compared.

## Layout

| Path | What |
|---|---|
| `tokonomy_harbor/agents.py` | Harbor agents: `TokonomyAgent` (modes), `DirectClaudeAgent`, `CheapAloneAgent` |
| `tokonomy_harbor/common.py` | Pure helpers (commands, config rendering, result parsing, pricing); unit tested |
| `config/` | policy, executors and prices templates rendered per trial |
| `scripts/build-tokonomy-linux.sh` | builds the self-contained linux-x64 Tokonomy into `dist/` (git-ignored) |
| `scripts/export-agy-state.sh` | copies the agy login state for the cheap worker (a credential copy, keep it private; git-ignored) |
| `scripts/make_roombook_tasks.py` | generates Harbor tasks from `examples/tasks-pilot.yaml` |
| `tasks/` | generated Harbor tasks (`roombook-<id>`) |
| `NOTES.md` | environment notes, network design, findings |

## Run

Everything runs inside WSL (Ubuntu) with Docker Desktop, one Docker job at a time.

1. Build Tokonomy: `bash scripts/build-tokonomy-linux.sh`
2. Generate tasks: `python scripts/make_roombook_tasks.py` (all) or with ids
3. Check a task: run the `oracle` agent (expects reward 1) and `nop` (expects 0)
4. Run an arm: `harbor run -p tasks -i roombook-back-to-back -a tokonomy_harbor.agents:TokonomyAgent --ak mode=review ...`
5. Read results: `harbor view <jobs dir>`; each trial also has `arm.json` (cost, tokens, infra flag) next to the Harbor result.

Credentials come only from the host environment (`CLAUDE_CODE_OAUTH_TOKEN`, `AVALAI_API_KEY`) and are passed per command. Nothing is written to disk. All Claude and Google traffic goes through the proxy.

Unit tests: `python -m unittest discover -s tests -t .`
