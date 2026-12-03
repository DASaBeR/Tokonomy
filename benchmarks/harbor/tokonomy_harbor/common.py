"""Pure helpers for the Harbor adapter: no Harbor imports, no I/O, so they can be unit-tested anywhere.

Everything here builds strings or parses text. The agents in ``agents.py`` do the container work.
"""

from __future__ import annotations

import json
import re
import shlex
from typing import Any

# Models fixed by the pre-registration (docs: P8.1). A trial that ran with anything else is invalid.
STRONG_MODEL = "claude-opus-5-5"
STRONG_EFFORT = "medium"
WORKER_MODEL = "gemini-4-hydrogen-medium"

MODES = ("solo", "review", "supervise")

# The task instruction reaches the CLI through this environment variable, never through string interpolation.
INSTRUCTION_ENV = "P8_INSTRUCTION"

# Proxy as seen from inside a container. AvalAI (the judge) must never use it.
DEFAULT_PROXY_URL = "http://host.docker.internal:10808"
DEFAULT_NO_PROXY = "localhost,127.0.0.1,api.avalai.ir"

TOKONOMY_HOME = "/opt/tokonomy"
AGY_STATE_DIRS = {"gemini": "/root/.gemini", "keyrings": "/root/.local/share/keyrings"}


def proxy_env(proxy_url: str | None = DEFAULT_PROXY_URL, no_proxy: str = DEFAULT_NO_PROXY) -> dict[str, str]:
    """Proxy variables for the agent CLIs (both cases, because tools disagree on which they read)."""
    if not proxy_url:
        return {}
    return {
        "HTTP_PROXY": proxy_url,
        "HTTPS_PROXY": proxy_url,
        "http_proxy": proxy_url,
        "https_proxy": proxy_url,
        "NO_PROXY": no_proxy,
        "no_proxy": no_proxy,
    }


def shell_prefix_from_gate(gate_command: str | None) -> str | None:
    """The command prefix a CLI may run, derived from the task's visible test command.

    ``python -m unittest discover -s tests`` becomes ``python -m unittest``; any other command keeps its first word.
    Mirrors the pilot, which allowed only ``Bash(python -m unittest:*)`` for the strong executor and the direct arm.
    """
    if not gate_command or not gate_command.strip():
        return None
    parts = shlex.split(gate_command)
    if len(parts) >= 3 and parts[1] == "-m":
        return " ".join(parts[:3])
    return parts[0]


SHELL_PROFILES = ("open", "gate")


def claude_allowed_tools(gate_command: str | None, shell: str = "open") -> str | None:
    """``open`` (pre-registered for P8): any shell command, the Harbor container is the isolation boundary.
    ``gate``: only the visible test command's prefix, as in the M3 pilot."""
    if shell not in SHELL_PROFILES:
        raise ValueError(f"shell must be one of {SHELL_PROFILES}")
    if shell == "open":
        return "Bash"
    prefix = shell_prefix_from_gate(gate_command)
    return f"Bash({prefix}:*)" if prefix else None


def agy_permission_flags(shell: str = "open") -> list[str]:
    """``open``: agy auto-approves every tool call (no terminal sandbox). ``gate``: agy's terminal sandbox plus the
    literal allow rules in the settings file."""
    if shell not in SHELL_PROFILES:
        raise ValueError(f"shell must be one of {SHELL_PROFILES}")
    return ["--dangerously-skip-permissions"] if shell == "open" else ["--sandbox"]


def tokonomy_build_command(
    mode: str,
    reports_dir: str,
    *,
    extra_tests: str | None = None,
    on_unit_failure: str = "skip",
    strong_effort: str = STRONG_EFFORT,
    worker_effort: str | None = None,
) -> str:
    """Shell command for ``tokonomy build``. The instruction is read from the environment variable at run time."""
    if mode not in MODES:
        raise ValueError(f"mode must be one of {MODES}, got {mode!r}")
    argv = [
        "tokonomy", "build", f'"${INSTRUCTION_ENV}"',
        "--mode", mode,
        "-y",
        "--on-unit-failure", on_unit_failure,
        "--reports-dir", shlex.quote(reports_dir),
        "--strong-effort", strong_effort,
    ]
    if worker_effort:
        argv += ["--worker-effort", worker_effort]
    if mode == "supervise":
        argv += ["--extra-tests", extra_tests or "risky_units"]
    elif extra_tests:
        raise ValueError("--extra-tests only applies to supervise mode")
    return " ".join(argv)


def claude_direct_command(
    gate_command: str | None, *, model: str = STRONG_MODEL, effort: str = STRONG_EFFORT, shell: str = "open"
) -> str:
    """The ``direct`` arm: same flags as the ``claude-code-sub`` executor, plus the fixed model and effort."""
    argv = [
        "claude", "-p", f'"${INSTRUCTION_ENV}"',
        "--output-format", "json",
        "--permission-mode", "bypassPermissions" if shell == "open" else "acceptEdits",
        "--no-session-persistence",
        "--setting-sources", '""',
        "--strict-mcp-config",
        "--model", model,
        "--effort", effort,
    ]
    tools = claude_allowed_tools(gate_command, shell)
    if tools:
        argv += ["--allowedTools", shlex.quote(tools)]
    return " ".join(argv)


def agy_settings_json(workdir: str, gate_command: str | None) -> str:
    """Per-run agy settings, same rules the antigravity executor writes: files only under the workdir, and one
    literal ``command(...)`` rule for the task's visible test command (agy matches commands literally)."""
    allow = [f"read_file({workdir})", f"write_file({workdir})"]
    if gate_command and gate_command.strip() and "(" not in gate_command and ")" not in gate_command:
        allow.append(f"command({' '.join(shlex.split(gate_command))})")
    deny = [f"write_file({workdir}/.git)", f"write_file({workdir}/.tokonomy)"]
    return json.dumps({"permissions": {"allow": allow, "deny": deny}}, indent=2)


def agy_direct_command(settings_path: str, *, model: str = WORKER_MODEL, shell: str = "open") -> str:
    """The ``cheap-alone`` arm: the worker alone, one attempt, same permission approach as the executor."""
    argv = [
        "/opt/p8/with-keyring.sh", "agy", "-p", f'"${INSTRUCTION_ENV}"',
        "--model", model,
        "--output-format", "stream-json",
        "--settings", shlex.quote(settings_path),
        *agy_permission_flags(shell),
    ]
    return " ".join(argv)


def consents_yaml(executors: dict[str, str | None], now_iso: str) -> str:
    """``.tokonomy/consents.yaml`` for a benchmark container.

    The container is the isolation boundary, so host-unsafe gate execution and the executor versions are consented
    here, on purpose, in the one place the product provides for it. The product defaults are not touched."""
    lines = ["executors:"]
    for name, version in executors.items():
        lines += [
            f"- executor: {name}",
            f"  version: {version or 'unknown'}",
            f"  consented_at: {now_iso}",
            "  reason: benchmark container (Harbor) is the isolation boundary",
        ]
    lines += [
        "host_gates:",
        f"- consented_at: {now_iso}",
        "  reason: benchmark container (Harbor) is the isolation boundary",
        "container_bases: []",
        "container_lifecycles: []",
    ]
    return "\n".join(lines) + "\n"


def render_policy(template: str, *, gate_command: str | None, max_usd_per_task: float, worker_timeout_s: int) -> str:
    """Fill the bench policy template. Gates are an argument array, never a shell string."""
    gates = []
    if gate_command and gate_command.strip():
        gates.append({"name": "visible-tests", "cmd": shlex.split(gate_command), "timeout_seconds": 600})
    gates.append({"type": "locked_regions"})
    out = template.replace("__GATES__", json.dumps(gates))
    out = out.replace("__MAX_USD__", f"{max_usd_per_task:.2f}")
    out = out.replace("__WORKER_TIMEOUT__", str(int(worker_timeout_s)))
    if re.search(r"__[A-Z_]+__", out):
        raise ValueError("policy template has an unfilled placeholder")
    return out


def render_executors(template: str, *, allowed_tools: str | None, shell: str = "open") -> str:
    """Fill the bench executors template. ``open`` sets the product's own ``allow_all_commands`` on both executors (Claude
    Code gets bypassPermissions, agy gets --dangerously-skip-permissions and no --sandbox, and the per-unit shell approval
    that stops a non-interactive run is skipped). ``gate`` keeps agy's --sandbox and the allowed-tools list."""
    if shell not in SHELL_PROFILES:
        raise ValueError(f"shell must be one of {SHELL_PROFILES}")
    flags = f', "--allowedTools", {json.dumps(allowed_tools)}' if allowed_tools else ""
    sandbox = "" if shell == "open" else ', "--sandbox"'
    out = (
        template.replace("__ALLOWED_TOOLS_FLAGS__", flags)
        .replace("__AGY_SANDBOX_FLAG__", sandbox)
        .replace("__ALLOW_ALL__", "true" if shell == "open" else "false")
    )
    if re.search(r"__[A-Z_]+__", out):
        raise ValueError("executors template has an unfilled placeholder")
    return out


# ---------------------------------------------------------------------------------------------- parsing results


def parse_run_summary(text: str) -> dict[str, Any]:
    """Cost and outcome from Tokonomy's ``run-summary.json`` (schema tokonomy.run-summary/1, snake_case keys)."""
    doc = json.loads(text)
    costs = doc.get("costs") or {}
    units = doc.get("units") or []
    tiers = {t.get("role"): t for t in (costs.get("by_tier") or []) if isinstance(t, dict)}

    def tier(role: str, field: str) -> int:
        return int((tiers.get(role) or {}).get(field) or 0)

    return {
        "status": doc.get("status"),
        "mode": doc.get("mode"),
        "cost_usd": float(costs.get("total_usd") or 0),
        "metered_usd": float(costs.get("metered_usd") or 0),
        "estimated_usd": float(costs.get("estimated_usd") or 0),
        "has_unknown_cost": bool(costs.get("has_unknown_cost")),
        "architect_model": doc.get("architect_model"),
        "architect_effort": doc.get("architect_effort"),
        "worker_model": doc.get("worker_model"),
        "worker_effort": doc.get("worker_effort"),
        "units": len(units),
        "units_takeovers": sum(int(u.get("takeovers") or 0) for u in units),
        "exit_code": doc.get("exit_code"),
        "architect_input_tokens": tier("architect", "input_tokens"),
        "architect_output_tokens": tier("architect", "output_tokens"),
        "worker_input_tokens": tier("worker", "input_tokens"),
        "worker_output_tokens": tier("worker", "output_tokens"),
        "architect_usd": float((tiers.get("architect") or {}).get("usd") or 0),
        "worker_usd": float((tiers.get("worker") or {}).get("usd") or 0),
    }


def parse_claude_json(text: str) -> dict[str, Any]:
    """Usage and cost from ``claude -p --output-format json`` (a single JSON object, maybe preceded by noise)."""
    start = text.find("{")
    if start < 0:
        raise ValueError("no JSON object in Claude output")
    doc = json.loads(text[start : text.rfind("}") + 1])
    usage = doc.get("usage") or {}
    cache_read = int(usage.get("cache_read_input_tokens") or 0)
    cache_create = int(usage.get("cache_creation_input_tokens") or 0)
    fresh = int(usage.get("input_tokens") or 0)
    return {
        "is_error": bool(doc.get("is_error")),
        "api_error_status": doc.get("api_error_status"),
        "cost_usd": float(doc.get("total_cost_usd") or 0),
        "n_input_tokens": fresh + cache_read + cache_create,  # Harbor's field includes cached tokens
        "n_cache_tokens": cache_read,
        "n_output_tokens": int(usage.get("output_tokens") or 0),
        "models": sorted((doc.get("modelUsage") or {}).keys()),
    }


def parse_agy_stream(text: str) -> dict[str, Any]:
    """Model, status, response and usage from ``agy --output-format stream-json`` (one JSON object per line)."""
    model = None
    result: dict[str, Any] | None = None
    for line in text.splitlines():
        line = line.strip()
        if not line.startswith("{"):
            continue
        try:
            event = json.loads(line)
        except json.JSONDecodeError:
            continue
        kind = event.get("event")
        if kind == "init":
            model = (event.get("init") or {}).get("model") or model
        elif kind == "result":
            result = event.get("result") or {}
    usage = (result or {}).get("usage") or {}
    return {
        "model": model,
        "status": (result or {}).get("status"),
        "response": (result or {}).get("response"),
        # agy reports cached tokens separately from input (a real result had 94179 cached against 32599 input), the way
        # Tokonomy's own pricing reads them, so Harbor's field (input including cached) is their sum.
        "n_input_tokens": int(usage.get("input_tokens") or 0) + int(usage.get("cache_read_tokens") or 0),
        "n_cache_tokens": int(usage.get("cache_read_tokens") or 0),
        # output_tokens already includes thinking: a real result had total 10563 = input 10541 + output 22 (thinking 20).
        "n_output_tokens": int(usage.get("output_tokens") or 0),
        "thinking_tokens": int(usage.get("thinking_tokens") or 0),
        "has_result": result is not None,
    }


def price_tokens(n_input: int, n_cache: int, n_output: int, price: dict[str, float]) -> float:
    """API-equivalent cost from token counts. ``price`` holds USD per million tokens (input, cached_input, output)."""
    fresh = max(n_input - n_cache, 0)
    return (
        fresh * price["input"] + n_cache * price.get("cached_input", price["input"]) + n_output * price["output"]
    ) / 1_000_000


# Patterns that mean "the environment failed", not "the arm failed" (docs: P8.3, S3 rules).
_INFRA_PATTERNS: list[tuple[str, str]] = [
    (r"usage limit|limit reached|quota exceeded|out of (extra )?usage|too many requests|HTTP 429|status(?: code)?:? 429", "rate or usage limit"),
    (r"authentication required|not logged in|invalid (api key|token)|oauth token|401 unauthorized|please run .?/login", "login or token problem"),
    (r"keyring is locked|failed to retrieve token", "agy keyring locked"),
    (r"could not resolve host|connection (refused|timed out|reset)|network is unreachable|ETIMEDOUT|ECONNRESET|ENOTFOUND|proxy (error|connect)", "network or proxy problem"),
    (r"overloaded_error|503 service|502 bad gateway|upstream connect error", "provider outage"),
]


_INFRA_HTTP_STATUS = {
    401: "login or token problem", 403: "login or token problem", 408: "network or proxy problem",
    429: "rate or usage limit", 500: "provider outage", 502: "provider outage", 503: "provider outage",
    504: "provider outage", 529: "provider outage",
}


def classify_api_status(status: Any) -> tuple[bool, str | None]:
    """Infra verdict from a structured HTTP status in a CLI result (Claude's ``api_error_status``), never from text."""
    try:
        reason = _INFRA_HTTP_STATUS.get(int(status))
    except (TypeError, ValueError):
        return False, None
    return (True, f"{reason} (HTTP {int(status)})") if reason else (False, None)


def classify_infra(*texts: str | None) -> tuple[bool, str | None]:
    """Is this failure the environment's fault? Returns ``(True, reason)`` for the first matching pattern.

    Callers pass stderr always, and stdout only when the CLI produced no valid result: stdout of a finished run holds
    the model's own text, token counts and test output, which must never be read as an infrastructure signal.
    """
    blob = "\n".join(t for t in texts if t)
    for pattern, reason in _INFRA_PATTERNS:
        if re.search(pattern, blob, re.IGNORECASE):
            return True, reason
    return False, None


def arm_record(
    *,
    arm: str,
    models: dict[str, str | None],
    versions: dict[str, str | None],
    infra: bool,
    infra_reason: str | None,
    extra: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """The ``arm.json`` written next to every trial (docs: P8.2). Never contains credentials or the instruction."""
    record: dict[str, Any] = {
        "arm": arm,
        "models": models,
        "versions": versions,
        "infra": infra,
        "infra_reason": infra_reason,
        "cost_note": "API-equivalent estimates; subscriptions are not billed per token",
        "gates_isolation": "host-unsafe inside the Harbor container",
    }
    if extra:
        record.update(extra)
    return record
