# P8 Harbor benchmark: environment notes

Working notes from setting up the Harbor environment (step S1, 2026-12-02). No model calls were made in this step.

## Versions

| Component | Version |
|---|---|
| Harbor | 0.27.0 |
| uv | 0.13.12 |
| Python (inside WSL, for Harbor) | 3.12.16 (python-build-standalone 20261201) |
| Docker Engine (Docker Desktop, WSL2 backend) | 28.0.1 |
| WSL | 3.0.5 |
| Linux distro for Harbor | Ubuntu 26.04.1 LTS (system Python 3.14, not usable for Harbor) |
| Dataset | `terminal-bench@2.0` (89 tasks) |

Harbor needs Python < 3.14 (a dependency pins it), so it runs from a separate Python 3.12.

## S1 result

Two small Terminal-Bench 2.0 tasks, `fix-git` and `cobol-modernization`, `-n 1`:

| Agent | Mean reward | Exceptions | Runtime |
|---|---|---|---|
| `oracle` | 1.0 (2 of 2) | 0 | 14m 16s (first run: builds images, verifier installs packages) |
| `nop` | 0.0 (2 of 2) | 0 | 1m 6s (images cached) |

`harbor view <jobs dir>` serves the trials (checked: HTTP 200 and the jobs listed).

## Network findings

- Direct access from the Linux distro to the internet is blocked (PyPI, GitHub, astral.sh, docs). The Windows host
  reaches them directly. WSL mirrored networking did not help, and the host loopback proxy is not reachable from WSL.
- Harbor's own registry (`harbor datasets ...`) is reachable from WSL. Docker pulls work (the Docker engine uses the
  host network).
- Install method used: wheels resolved for Linux and Python 3.12 on the host (`uv pip compile --python-platform
  x86_64-manylinux_2_28 --python-version 3.12`), downloaded with `pip download`, then
  `uv tool install harbor --offline --no-index --find-links <wheels>` in WSL. The Linux `uv` binary and the Python
  tarball were downloaded on the host from their GitHub releases.
- **Containers have direct internet, but Debian mirrors (`deb.debian.org`, `security.debian.org`) are blocked
  directly.** They work through the local HTTP proxy at `host.docker.internal:10808`. Ubuntu's mirror, GitHub, PyPI
  and astral.sh work directly. The proxy is reachable from containers without any "allow LAN" change.
- Terminal-Bench verifiers (`tests/test.sh`) run `apt-get` and download uv, so without the proxy they hang until the
  verifier timeout. Fix: pass the proxy to the verifier only, with Harbor's `--ve`:
  `--ve HTTP_PROXY=http://host.docker.internal:10808 --ve HTTPS_PROXY=... --ve NO_PROXY=localhost,127.0.0.1`
  (and the lowercase variants). The same approach (`--ae`) is the plan for the agent environment in S2/S3, with
  `NO_PROXY` covering the judge host so it is never proxied.
- No Docker Desktop proxy setting was changed.
- **Default proxy for every container started from the Linux distro** (added after S1, so `--ae`/`--ve` proxy flags are
  no longer needed): `~/.docker/config.json` in the distro has
  `"proxies": {"default": {"httpProxy": "http://host.docker.internal:10808", "httpsProxy": "http://host.docker.internal:10808", "noProxy": "localhost,127.0.0.1,api.avalai.ir"}}`.
  The Docker client injects these variables into every container it creates (checked: `HTTP(S)_PROXY` and `NO_PROXY`
  present, Debian mirror 200 through the proxy, `api.avalai.ir` reached directly). It only affects programs that honor
  the variables, and only containers started from that distro. Undo: delete the `proxies` block (backup:
  `config.json.bak-p8`).
- Stopping a `wsl ... docker run` command abruptly left the Docker engine returning HTTP 500 until
  `docker desktop restart`. Avoid killing a running Docker CLI call; restart Docker Desktop if it happens.

## S2: credentials (in progress)

Secret-handling method (never the values):
- The Claude token (from `claude setup-token`) and the AvalAI key are stored as **user environment variables** on the
  host, set with `setx` from a terminal outside the editor, and never written to a repo file, image, log or config.
  Harbor passes the Claude token to the agent with `--ae CLAUDE_CODE_OAUTH_TOKEN=...` taken from the environment.
- Tools check variables only as present/length/prefix, never print them. Careful with PowerShell: a helper function
  named `H` is an alias of `Get-History` and echoed a secret into a tool log once, so never name helpers with
  built-in alias names, and never pass a secret as an argument of anything that echoes errors.
- A running editor keeps the environment it started with, even after a restart from another process. When the
  variable is missing from the process, read it from the user registry inside one command instead.
- The judge call goes direct, never through the proxy: HttpClient with `UseProxy = $false` (PowerShell's
  `Invoke-RestMethod` would use the Windows proxy setting), and `api.avalai.ir` is in the containers' `NO_PROXY`.

Judge smoke call (AvalAI, direct): `/v1/models` 200 and `deepseek-v4.1-flash` is listed (also `deepseek-v4-pro`,
`deepseek-v4-flash`, `deepseek-chat`, `deepseek-reasoner`). One chat call, 33 prompt + 10 completion tokens, status
200, but the reply text was **empty**: the model spent the 10-token cap on hidden reasoning. The judge must use a
generous `max_tokens` (and the result parser must tolerate an empty `content`).

Claude smoke call (done, inside a container): Claude Code 2.1.316, `claude -p "Reply with OK" --model claude-opus-5-5
--effort medium --permission-mode acceptEdits --no-session-persistence --setting-sources "" --strict-mcp-config`
returned `OK`, `is_error` false, models used `claude-opus-5-5` only, API-equivalent cost reported $0.048 (almost all
cache tokens). The subscription token (`CLAUDE_CODE_OAUTH_TOKEN`) reached the container through `docker run -e` from
the environment; the container saw it, and the value was never printed.

Fail-closed network for CLI agents (agy, Claude): everything that can leave the PC goes through the proxy.
- `docker network create --internal p8-internal` has no route to the internet.
- A forwarder container `p8-proxy` (alpine/socat) sits on both `bridge` and `p8-internal` and relays port 10808 to the
  host proxy (`host.docker.internal:10808`).
- Agent containers run with `--network p8-internal` and `HTTP(S)_PROXY=http://p8-proxy:10808`,
  `NO_PROXY=localhost,127.0.0.1`. Checked: direct `github.com` and `1.1.1.1` blocked (curl 000), the same hosts and
  antigravity.google reachable through the proxy (200). A program that ignores the proxy variables fails instead of
  leaking.
- Not yet applied to Harbor's task containers: that is for S3 (the adapter).

agy image `tokonomy-agy:p8` (Ubuntu 24.04, agy 1.5.22 from the official installer into /usr/local/bin, dbus +
gnome-keyring with a blank-password `login` keyring created by `entrypoint.sh`; keyring check: a secret is stored and
read back). Volumes: `p8-agy-keyring` (`/root/.local/share/keyrings`) and `p8-agy-home` (`/root/.gemini`).

agy sign-in and smoke call (done): one interactive sign-in inside the container (Google OAuth, URL plus pasted code),
stored in the two volumes. A **fresh container** on the same volumes, proxy-only network, ran
`agy -p "Reply with OK" --model gemini-4-hydrogen-medium --output-format stream-json`: exit 0, no login prompt,
`init.model` = `gemini-4-hydrogen-medium`, result status `SUCCESS`, response `OK`, 2.1 s, usage 10,541 input,
22 output (20 of them thinking), 0 cache-read tokens. So the Antigravity subscription login persists across
containers via a keyring volume. stream-json event shape (for the adapter's parser): `{"event":"init","init":{"model":...}}`,
`{"event":"step_update","step_update":{...,"usage":{...}}}`, `{"event":"result","result":{"status","response","usage":
{"input_tokens","output_tokens","thinking_tokens","cache_read_tokens","total_tokens"}}}`. Cost is not reported (unpriced).
Note the fixed prompt overhead of about 10.5k input tokens even for a trivial prompt (agy's tool definitions).

## S2 conclusion

All three credential paths work from containers with proxy-only egress: Claude (subscription token, Opus 5.5 medium),
agy (keyring volume, Hydrogen medium), and the DeepSeek judge (direct, no proxy). Cleanup at the end of P8: revoke the
Claude token (it was exposed in a log once), clear the two environment variables, delete the two agy volumes
(`docker volume rm p8-agy-keyring p8-agy-home`, they hold the Antigravity login), remove the `p8-proxy` container and
the `p8-internal` network.

## Harbor CLI facts checked (0.27.0)

- `-p/--path` takes a local task or dataset directory; `-i/-x` include/exclude task names; `-l` limits task count;
  `-t` is a Harbor Hub task, not a name filter.
- `-a module:Class` for a custom agent; `--ak` agent kwargs, `--ae` agent env, `--ve` verifier env, `-n` concurrency,
  `-o/--jobs-dir`, `--job-name`, `-y`.
- No `--stop-after-errors` option: the adapter must stop the job after repeated infra failures itself.

## Housekeeping done

- Freed disk on the system drive (Docker build cache and untagged images pruned, old temp files removed, Docker's
  data disk compacted). Named images and volumes of other projects were left alone.
- The Hyper-V firewall setting for WSL (`DefaultInboundAction Allow`) was changed during troubleshooting. It did not
  solve the problem and can be set back to `Block`.
