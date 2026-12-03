"""Harbor agents for the P8 benchmark: three Tokonomy modes plus the two baselines.

    tokonomy_harbor.agents:TokonomyAgent        kwargs: mode=solo|review|supervise
    tokonomy_harbor.agents:DirectClaudeAgent    `claude -p` (Opus 5.5, medium), same flags as the claude-code-sub executor
    tokonomy_harbor.agents:CheapAloneAgent      `agy -p` (Hydrogen medium), same permission approach as the executor

Design rules (docs/modes-and-live-workspace-implementation-plan.md, P8.2 and S3):
- The instruction reaches every arm unchanged, through an environment variable, never through string interpolation.
- Credentials are read from the host environment at run time and passed per command. Nothing secret is written to a
  file, an image or a log. ``arm.json`` never holds a credential or the instruction.
- A failing arm is data. ``run()`` never raises because the CLI exited non-zero; it records the exit code. Failures
  that look like the environment's fault (limits, login, network) are flagged ``infra`` in ``arm.json`` so the run
  can re-run them instead of counting them against an arm.
- Cost is parsed on the host after Harbor syncs ``/logs/agent`` (``populate_context_post_run``).
"""

from __future__ import annotations

import datetime as _dt
import json
import os
import pathlib
import shlex
from typing import Any

from harbor.agents.capabilities import AgentCapabilities
from harbor.agents.installed.base import BaseInstalledAgent
from harbor.environments.base import BaseEnvironment
from harbor.models.agent.context import AgentContext

from . import common as c

BENCH_DIR = pathlib.Path(__file__).resolve().parents[1]
CONFIG_DIR = BENCH_DIR / "config"
SCRIPTS_DIR = BENCH_DIR / "scripts"
DEFAULT_DIST = BENCH_DIR / "dist" / "tokonomy-linux-x64"

CLAUDE_VERSION = "2.1.316"
AGY_VERSION = "1.5.22"
BASELINE_IDENTITY = ("bench", "bench@localhost")
GATE_PATH = "/opt/p8/gate.sh"
# Files larger than this, and nested git repositories, stay out of the baseline commit (Terminal-Bench images ship
# model weights and cloned sources in /app). They are listed in .git/info/exclude, so the tree is still clean.
BASELINE_MAX_FILE_BYTES = 5 * 1024 * 1024

# Hydrogen price, API-equivalent (see config/prices.yaml; unverified third-party figures).
HYDROGEN_PRICE = {"input": 1.50, "cached_input": 0.075, "output": 7.50}

# Tokonomy scrubs every secret-looking variable (names with TOKEN, KEY, AUTH...) from the environment of the Claude Code it
# starts, by design: on a real machine Claude uses its own login. The container has no login file, only the subscription
# token, so a small shim named `claude` hands the token to the real binary from a variable whose name the scrub does
# not match. The value lives only in the environment of each command, never in a file, image or log.
CLAUDE_SHIM = (
    "#!/bin/sh\n"
    'if [ -n "$P8_CLAUDE_LOGIN" ]; then CLAUDE_CODE_OAUTH_TOKEN="$P8_CLAUDE_LOGIN"; export CLAUDE_CODE_OAUTH_TOKEN; fi\n'
    "unset P8_CLAUDE_LOGIN\n"
    'exec /opt/p8/claude-real "$@"'
)

APT_BASE ="git curl ca-certificates"
APT_AGY = "dbus dbus-x11 gnome-keyring libsecret-1-0 libsecret-tools"
# Runtime libraries the self-contained .NET build needs on a slim image (names differ across releases, so best effort).
APT_DOTNET = "libssl3 zlib1g libstdc++6 libgcc-s1"


class _BenchAgent(BaseInstalledAgent):
    """Shared container setup. Subclasses say which tools they need and what ``run()`` does."""

    capabilities = AgentCapabilities()

    ARM = ""
    NEEDS_TOKONOMY = False
    NEEDS_CLAUDE = False
    NEEDS_AGY = False

    def __init__(
        self,
        *args: Any,
        gate_command: str | None = None,
        gate_file: str | None = None,
        shell: str = "open",
        max_usd_per_task: float = 1000.0,  # effectively uncapped: all arms run unlimited, cost is scored afterwards
        worker_timeout_s: int = 1200,
        trial_timeout_s: int = 1620,  # task.toml agent timeout (1800) minus a margin, so the CLI is killed inside run()
        tokonomy_dist: str | None = None,
        agy_state: str | None = None,
        proxy_url: str | None = c.DEFAULT_PROXY_URL,
        **kwargs: Any,
    ) -> None:
        super().__init__(*args, **kwargs)
        # The visible gate: a command (roombook: the task's own tests) or a script written from the instruction
        # (Terminal-Bench, see gates/README.md) that is uploaded to GATE_PATH. Required: without it Tokonomy's gates
        # check nothing, and the gate-only shell profile would leave the CLIs with no shell at all.
        if bool(gate_command) == bool(gate_file):
            raise ValueError("pass exactly one of --ak gate_command='<visible test command>' or --ak gate_file=gates/<task>.sh")
        self._gate_file = (BENCH_DIR / gate_file) if gate_file else None
        if self._gate_file is not None and not self._gate_file.is_file():
            raise ValueError(f"gate file not found: {self._gate_file}")
        self._gate_command = gate_command or f"bash {GATE_PATH}"
        if shell not in c.SHELL_PROFILES:
            raise ValueError(f"shell must be one of {c.SHELL_PROFILES}")
        self._shell = shell
        self._max_usd = float(max_usd_per_task)
        self._worker_timeout_s = int(worker_timeout_s)
        self._trial_timeout_s = int(trial_timeout_s)
        self._dist = pathlib.Path(tokonomy_dist or os.environ.get("P8_TOKONOMY_DIST") or DEFAULT_DIST)
        self._agy_state = pathlib.Path(agy_state or os.environ.get("P8_AGY_STATE") or pathlib.Path.home() / "p8-agy-state")
        self._proxy_url = proxy_url
        self._workdir = "/app"

    # -------------------------------------------------------------------------------------------- identity

    def get_version_command(self) -> str | None:
        return None  # versions are recorded per tool in arm.json

    # -------------------------------------------------------------------------------------------- environment

    def _env(self) -> dict[str, str]:
        """Per-command environment: proxy, the Claude token if the arm needs it, and .NET settings."""
        env = dict(c.proxy_env(self._proxy_url))
        env["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1"
        env["IS_SANDBOX"] = "1"
        if self.NEEDS_CLAUDE or self.NEEDS_TOKONOMY:
            # Export it in the shell that runs Harbor; do not pass it with --ae (that lands in process args and job config).
            token = os.environ.get("CLAUDE_CODE_OAUTH_TOKEN") or self._get_env("CLAUDE_CODE_OAUTH_TOKEN")
            if not token:
                raise RuntimeError("infra: CLAUDE_CODE_OAUTH_TOKEN is not set in the environment that runs Harbor")
            env["P8_CLAUDE_LOGIN"] = token  # picked up by the claude shim, see CLAUDE_SHIM
        return env

    async def install(self, environment: BaseEnvironment) -> None:
        packages = APT_BASE + (" " + APT_DOTNET if self.NEEDS_TOKONOMY else "") + (" " + APT_AGY if self.NEEDS_AGY else "")
        await self.exec_as_root(
            environment,
            "if command -v apt-get >/dev/null; then "
            # The proxy path from a container drops connections now and then (seen in the smoke run), so the whole
            # step is retried, not only single downloads.
            "ok=0; for attempt in 1 2 3 4; do "
            f"if apt-get -o Acquire::Retries=5 update -qq && apt-get -o Acquire::Retries=5 install -y -qq --no-install-recommends {packages} >/dev/null; "
            "then ok=1; break; fi; echo \"apt attempt $attempt failed, retrying\" >&2; sleep 15; done; [ $ok = 1 ]; "
            "else echo 'only Debian/Ubuntu based task images are supported' >&2; exit 1; fi",
            env=self._env_for_install(),
            timeout_sec=900,
        )
        if self.NEEDS_TOKONOMY:
            if not (self._dist / "tokonomy").is_file():
                raise RuntimeError(f"infra: no linux-x64 build at {self._dist}; run scripts/build-tokonomy-linux.sh")
            await self.exec_as_root(environment, f"mkdir -p {c.TOKONOMY_HOME}")
            await environment.upload_dir(self._dist, c.TOKONOMY_HOME)
            await self.exec_as_root(
                environment, f"chmod +x {c.TOKONOMY_HOME}/tokonomy && ln -sf {c.TOKONOMY_HOME}/tokonomy /usr/local/bin/tokonomy"
            )
        if self.NEEDS_CLAUDE or self.NEEDS_TOKONOMY:
            await self.exec_as_root(
                environment,
                f"curl -fsSL --retry 5 --retry-delay 3 https://downloads.claude.ai/claude-code-releases/bootstrap.sh | bash -s -- {CLAUDE_VERSION} "
                ">/dev/null 2>&1 && mkdir -p /opt/p8 && ln -sf \"$(readlink -f \"$HOME/.local/bin/claude\")\" /opt/p8/claude-real && "
                f"printf '%s\\n' {shlex.quote(CLAUDE_SHIM)} > /usr/local/bin/claude && chmod +x /usr/local/bin/claude && claude --version",
                env=self._env_for_install(),
                timeout_sec=600,
            )
        if self.NEEDS_AGY:
            await self.exec_as_root(
                environment,
                "curl -fsSL --retry 5 --retry-delay 3 https://antigravity.google/cli/install.sh | bash -s -- --dir /usr/local/bin >/dev/null 2>&1 "
                "&& agy --version",
                env=self._env_for_install(),
                timeout_sec=600,
            )
            await environment.exec("mkdir -p /opt/p8", user="root")
            await environment.upload_file(SCRIPTS_DIR / "with-keyring.sh", "/opt/p8/with-keyring.sh")
            await self.exec_as_root(environment, "chmod +x /opt/p8/with-keyring.sh")

    def _env_for_install(self) -> dict[str, str]:
        return dict(c.proxy_env(self._proxy_url))

    async def configure(self, environment: BaseEnvironment) -> None:
        who = await self.exec_as_agent(environment, "id -u && pwd")
        uid, _, cwd = (who.stdout or "").strip().partition("\n")
        if uid.strip() != "0":
            raise RuntimeError("the adapter assumes the task runs as root (agy state lives under /root)")
        self._workdir = cwd.strip() or "/app"

        # Git baseline: Tokonomy needs a repo with a clean tree, and every arm gets the same final.diff.
        name, email = BASELINE_IDENTITY
        await self.exec_as_agent(
            environment,
            f"cd {shlex.quote(self._workdir)} && "
            "(git rev-parse --git-dir >/dev/null 2>&1 || git init -q) && "
            f"git config user.name {shlex.quote(name)} && git config user.email {shlex.quote(email)} && "
            "mkdir -p .git/info && grep -qx '.tokonomy/' .git/info/exclude 2>/dev/null || echo '.tokonomy/' >> .git/info/exclude; "
            f"cd {shlex.quote(self._workdir)} && "
            f"find . -path ./.git -prune -o -type f -size +{BASELINE_MAX_FILE_BYTES // 1024}k -print | sed 's|^[.]/|/|' >> .git/info/exclude; "
            "find . -mindepth 2 -name .git -prune -print | sed -e 's|^[.]/|/|' -e 's|/[.]git$|/|' >> .git/info/exclude; "
            "cd "
            f"{shlex.quote(self._workdir)} && git add -A && "
            "git commit -q --allow-empty -m 'bench baseline' && "
            f"git rev-parse HEAD > {self.environment_logs_dir.as_posix()}/baseline.sha",
        )

        await environment.exec("mkdir -p /opt/p8", user="root")
        if self._gate_file is not None:
            await environment.upload_file(self._gate_file, GATE_PATH)
            await self.exec_as_root(environment, f"chmod 755 {GATE_PATH}")
        if self.NEEDS_AGY:
            await self._upload_agy_state(environment)
        if self.NEEDS_TOKONOMY:
            await self._write_tokonomy_config(environment)

    async def _upload_agy_state(self, environment: BaseEnvironment) -> None:
        for sub, target in c.AGY_STATE_DIRS.items():
            src = self._agy_state / sub
            if not src.is_dir():
                raise RuntimeError(f"infra: agy login state missing at {src}; run scripts/export-agy-state.sh")
            await environment.exec(f"mkdir -p {shlex.quote(target)}", user="root")
            await environment.upload_dir(src, target)
        await self.exec_as_root(environment, "chmod -R go-rwx /root/.gemini /root/.local/share/keyrings")

    async def _write_tokonomy_config(self, environment: BaseEnvironment) -> None:
        policy = c.render_policy(
            (CONFIG_DIR / "policy.yaml").read_text(),
            gate_command=self._gate_command,
            max_usd_per_task=self._max_usd,
            worker_timeout_s=self._worker_timeout_s,
        )
        executors = c.render_executors(
            (CONFIG_DIR / "executors.yaml").read_text(),
            allowed_tools=c.claude_allowed_tools(self._gate_command, self._shell),
            shell=self._shell,
        )
        now = _dt.datetime.now(_dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        consents = c.consents_yaml({"claude-code-sub": CLAUDE_VERSION, "antigravity": AGY_VERSION}, now)
        cfg = f"{self._workdir}/.tokonomy"
        await self.exec_as_agent(environment, f"mkdir -p {shlex.quote(cfg)}")
        for filename, content in (
            ("policy.yaml", policy),
            ("executors.yaml", executors),
            ("prices.yaml", (CONFIG_DIR / "prices.yaml").read_text()),
            ("consents.yaml", consents),
        ):
            await self._upload_config_text(environment, content=content, remote_path=f"{cfg}/{filename}", filename=filename)

    # -------------------------------------------------------------------------------------------- running

    async def _run_logged(
        self, environment: BaseEnvironment, command: str, stdout_name: str, instruction: str, extra_env: dict[str, str] | None = None
    ) -> None:
        """Run one CLI with a hard timeout, capture stdout/stderr to /logs/agent, record the exit code, never raise."""
        logs = self.environment_logs_dir.as_posix()
        env = {**self._env(), c.INSTRUCTION_ENV: instruction, **(extra_env or {})}
        wrapped = (
            f"cd {shlex.quote(self._workdir)} && "
            f"timeout --kill-after=30 {self._trial_timeout_s} bash -c {shlex.quote(command)} "
            f"> {logs}/{stdout_name} 2> {logs}/{stdout_name}.stderr; "
            f"echo $? > {logs}/exit_code.txt; true"
        )
        await self.exec_as_agent(environment, wrapped, env=env)

    async def _collect(self, environment: BaseEnvironment) -> None:
        """final.diff against the baseline commit (including new files, excluding .tokonomy) and tool versions."""
        logs = self.environment_logs_dir.as_posix()
        await self.exec_as_agent(
            environment,
            f"cd {shlex.quote(self._workdir)} && export GIT_INDEX_FILE=/tmp/p8.idx && base=$(cat {logs}/baseline.sha) && "
            f"git read-tree \"$base\" && git add -A && git diff --cached --binary \"$base\" > {logs}/final.diff; "
            f"( echo claude=$(claude --version 2>&1 | head -1); echo agy=$(agy --version 2>&1 | head -1); "
            f"  echo tokonomy=$(tokonomy --help 2>&1 | head -1) ) > {logs}/versions.txt; "
            f"cp .tokonomy/ledger.db {logs}/ledger.db 2>/dev/null; true",
        )

    # -------------------------------------------------------------------------------------------- results (host side)

    def _read(self, name: str) -> str | None:
        path = self.logs_dir / name
        try:
            return path.read_text(errors="replace")
        except OSError:
            return None

    def _versions(self) -> dict[str, str | None]:
        out: dict[str, str | None] = {}
        for line in (self._read("versions.txt") or "").splitlines():
            key, _, value = line.partition("=")
            out[key.strip()] = value.strip() or None
        if self.NEEDS_TOKONOMY:
            try:
                out["tokonomy_build"] = json.loads((self._dist / "BUILD_INFO.json").read_text()).get("commit")
            except (OSError, ValueError):
                out["tokonomy_build"] = None
        return out

    def _write_arm(self, record: dict[str, Any]) -> None:
        (self.logs_dir / "arm.json").write_text(json.dumps(record, indent=2))

    def _exit_code(self) -> int | None:
        text = (self._read("exit_code.txt") or "").strip()
        return int(text) if text.lstrip("-").isdigit() else None


class TokonomyAgent(_BenchAgent):
    """``tokonomy build --mode solo|review|supervise`` inside the container."""

    NEEDS_TOKONOMY = True
    NEEDS_AGY = True  # the cheap worker; `solo` never calls it, but one image keeps the arms comparable

    def __init__(self, *args: Any, mode: str = "review", extra_tests: str | None = None, **kwargs: Any) -> None:
        super().__init__(*args, **kwargs)
        if mode not in c.MODES:
            raise ValueError(f"mode must be one of {c.MODES}")
        self._mode = mode
        self._extra_tests = extra_tests
        self.ARM = mode  # type: ignore[misc]

    @staticmethod
    def name() -> str:
        return "tokonomy"  # the mode is recorded in arm.json and context.metadata["arm"]; group by that

    async def run(self, instruction: str, environment: BaseEnvironment, context: AgentContext) -> None:
        logs = self.environment_logs_dir.as_posix()
        command = c.tokonomy_build_command(
            self._mode, f"{logs}/reports", extra_tests=self._extra_tests if self._mode == "supervise" else None
        )
        await self._run_logged(environment, command, "tokonomy.stdout.txt", instruction)
        await self._collect(environment)

    def populate_context_post_run(self, context: AgentContext) -> None:
        summary: dict[str, Any] | None = None
        for path in sorted((self.logs_dir / "reports").glob("*/run-summary*.json"), key=lambda p: p.stat().st_mtime):
            try:
                summary = c.parse_run_summary(path.read_text())
            except (OSError, ValueError):
                continue
        exit_code = self._exit_code()
        infra, reason = (False, None)
        if summary is None:
            # No result at all: the run died early, so either stream may say why.
            infra, reason = c.classify_infra(self._read("tokonomy.stdout.txt"), self._read("tokonomy.stdout.txt.stderr"))
        elif exit_code not in (0, None) and summary.get("status") not in ("completed", "completed_with_blocked_units"):
            infra, reason = c.classify_infra(self._read("tokonomy.stdout.txt.stderr"))
        if summary:
            context.cost_usd = summary["cost_usd"]
        context.metadata = {
            "arm": self._mode,
            "cost_is_estimate": True,
            "has_unknown_cost": bool(summary and summary["has_unknown_cost"]),
            "exit_code": exit_code,
            "infra": infra,
            "cost_complete": summary is not None,  # no summary: spend is only in ledger.db, so cost is missing, not zero
        }
        self._write_arm(
            c.arm_record(
                arm=self._mode,
                models={
                    "strong": (summary or {}).get("architect_model") or c.STRONG_MODEL,
                    "strong_effort": (summary or {}).get("architect_effort") or c.STRONG_EFFORT,
                    "worker": (summary or {}).get("worker_model") or c.WORKER_MODEL,
                },
                versions=self._versions(),
                infra=infra,
                infra_reason=reason,
                extra={"exit_code": exit_code, "run_summary": summary, "gate_command": self._gate_command, "shell": self._shell},
            )
        )


class DirectClaudeAgent(_BenchAgent):
    """``direct``: the strong CLI alone on the raw instruction, no plan, no gates, one attempt."""

    NEEDS_CLAUDE = True
    ARM = "direct"

    @staticmethod
    def name() -> str:
        return "p8-direct-claude"

    async def run(self, instruction: str, environment: BaseEnvironment, context: AgentContext) -> None:
        await self._run_logged(environment, c.claude_direct_command(self._gate_command, shell=self._shell), "claude.json", instruction)
        await self._collect(environment)

    def populate_context_post_run(self, context: AgentContext) -> None:
        out = self._read("claude.json") or ""
        parsed: dict[str, Any] | None = None
        try:
            parsed = c.parse_claude_json(out)
        except ValueError:
            pass
        exit_code = self._exit_code()
        infra, reason = (False, None)
        if parsed is None:
            infra, reason = c.classify_infra(out, self._read("claude.json.stderr"))
        elif parsed["is_error"] or exit_code not in (0, None):
            infra, reason = c.classify_api_status(parsed.get("api_error_status"))
            if not infra:
                infra, reason = c.classify_infra(self._read("claude.json.stderr"))
        if parsed:
            context.cost_usd = parsed["cost_usd"]
            context.n_input_tokens = parsed["n_input_tokens"]
            context.n_cache_tokens = parsed["n_cache_tokens"]
            context.n_output_tokens = parsed["n_output_tokens"]
        context.metadata = {"arm": self.ARM, "cost_is_estimate": True, "exit_code": exit_code, "infra": infra}
        self._write_arm(
            c.arm_record(
                arm=self.ARM,
                models={"strong": (parsed or {}).get("models") and ",".join(parsed["models"]) or None, "strong_effort": c.STRONG_EFFORT},
                versions=self._versions(),
                infra=infra,
                infra_reason=reason,
                extra={"exit_code": exit_code, "gate_command": self._gate_command, "shell": self._shell},
            )
        )


class CheapAloneAgent(_BenchAgent):
    """``cheap-alone``: the worker alone on the raw instruction, no plan, no gates, one attempt."""

    NEEDS_AGY = True
    ARM = "cheap-alone"

    @staticmethod
    def name() -> str:
        return "p8-cheap-alone"

    async def run(self, instruction: str, environment: BaseEnvironment, context: AgentContext) -> None:
        settings_path = "/installed-agent/agy-settings.json"
        await self._upload_config_text(
            environment,
            content=c.agy_settings_json(self._workdir, self._gate_command),
            remote_path=settings_path,
            filename="agy-settings.json",
        )
        await self._run_logged(environment, c.agy_direct_command(settings_path, shell=self._shell), "agy.jsonl", instruction)
        await self._collect(environment)

    def populate_context_post_run(self, context: AgentContext) -> None:
        out = self._read("agy.jsonl") or ""
        parsed = c.parse_agy_stream(out)
        exit_code = self._exit_code()
        ok = parsed["has_result"] and parsed["status"] == "SUCCESS"
        infra, reason = (False, None)
        if not parsed["has_result"]:
            infra, reason = c.classify_infra(out, self._read("agy.jsonl.stderr"))
        elif not ok or exit_code not in (0, None):
            infra, reason = c.classify_infra(self._read("agy.jsonl.stderr"))
        wrong_model = parsed["model"] not in (None, c.WORKER_MODEL)
        if parsed["has_result"]:
            context.n_input_tokens = parsed["n_input_tokens"]
            context.n_cache_tokens = parsed["n_cache_tokens"]
            context.n_output_tokens = parsed["n_output_tokens"]
            context.cost_usd = c.price_tokens(
                parsed["n_input_tokens"], parsed["n_cache_tokens"], parsed["n_output_tokens"], HYDROGEN_PRICE
            )
        context.metadata = {"arm": self.ARM, "cost_is_estimate": True, "exit_code": exit_code, "infra": infra}
        self._write_arm(
            c.arm_record(
                arm=self.ARM,
                models={"worker": parsed["model"], "expected_worker": c.WORKER_MODEL},
                versions=self._versions(),
                infra=infra,
                infra_reason=reason,
                extra={
                    "exit_code": exit_code,
                    "agy_status": parsed["status"],
                    "thinking_tokens": parsed["thinking_tokens"],
                    "invalid_model": wrong_model,
                    "gate_command": self._gate_command,
                    "shell": self._shell,
                },
            )
        )
