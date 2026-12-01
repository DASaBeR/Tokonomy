namespace Tokonomy.Runtime.Gates.Isolation;

/// <summary>
/// POSIX <c>/bin/sh</c> runner mounted read-only inside the gate container at <c>/tokonomy-ctl/runner.sh</c>.
/// Mirrors <see cref="SandboxRunnerScript"/>: nonce-authenticated status JSON, per-command timeout with process-group
/// cleanup, tail-capped logs, report extraction, and dependency export.
/// </summary>
internal static class ContainerRunnerScript
{
    public const string ContainerSource = "/tokonomy-src";
    public const string ContainerControl = "/tokonomy-ctl";
    public const string ContainerOutput = "/tokonomy-out";
    public const string ContainerDependencies = "/tokonomy-deps";
    public const string ContainerWork = "/work";
    public const string DependencyArchive = "deps.tar";

    public static string Render(string nonce) =>
        ScriptTemplate.Replace("__NONCE__", nonce, StringComparison.Ordinal).ReplaceLineEndings("\n");

    private const string ScriptTemplate = """
        #!/bin/sh
        set -u

        NONCE='__NONCE__'
        SRC='/tokonomy-src'
        OUT='/tokonomy-out'
        DEPS='/tokonomy-deps/deps.tar'
        WORK='/work'

        cmd="$1"
        shift || true

        write_status() {
          idx="$1"
          exit_code="$2"
          timed_out="$3"
          not_found="$4"
          printf '{"nonce":"%s","index":%s,"exit":%s,"timedOut":%s,"notFound":%s}\n' \
            "$NONCE" "$idx" "$exit_code" "$timed_out" "$not_found" > "$OUT/$idx.status.json"
        }

        case "$cmd" in
          probe)
            exit 0
            ;;
          setup)
            mkdir -p "$WORK"
            if [ -f "$DEPS" ]; then
              tar -xf "$DEPS" -C "$WORK" || { echo "deps unpack failed" > "$OUT/setup.log"; exit 1; }
            fi
            if [ -d "$SRC" ]; then
              (cd "$SRC" && tar -cf - .) | (cd "$WORK" && tar -xf -) || { echo "source copy failed" > "$OUT/setup.log"; exit 1; }
            fi
            exit 0
            ;;
          export)
            mkdir -p "$OUT"
            tar -cf "$OUT/deps.tar" -C "$WORK" . > "$OUT/export.log" 2>&1
            exit $?
            ;;
          run)
            idx="$1"
            timeout_sec="$2"
            max_log="$3"
            max_report="$4"
            report_b64="$5"
            shift 5

            mkdir -p "$OUT"
            cd "$WORK" || exit 1
            raw_log="$OUT/$idx.raw.log"
            final_log="$OUT/$idx.log"
            rm -f "$raw_log" "$final_log" "$OUT/$idx.report" "$OUT/$idx.status.json"

            exe="$1"
            if ! command -v "$exe" >/dev/null 2>&1; then
              printf 'command not found: %s\n' "$exe" > "$final_log"
              write_status "$idx" 127 false true
              exit 127
            fi

            "$@" > "$raw_log" 2>&1 &
            child_pid=$!

            timed_flag="$OUT/$idx.timedout"
            rm -f "$timed_flag"
            (
              sleep "$timeout_sec"
              if kill -0 "$child_pid" 2>/dev/null; then
                touch "$timed_flag"
                kill -TERM "$child_pid" 2>/dev/null || true
                sleep 2
                kill -KILL "$child_pid" 2>/dev/null || true
              fi
            ) &
            watcher_pid=$!

            wait "$child_pid"
            rc=$?
            kill -TERM "$watcher_pid" 2>/dev/null || true
            wait "$watcher_pid" 2>/dev/null || true

            if [ -f "$raw_log" ]; then
              tail -c "$max_log" "$raw_log" > "$final_log" 2>/dev/null || cp "$raw_log" "$final_log"
              rm -f "$raw_log"
            else
              : > "$final_log"
            fi

            if [ "$report_b64" != "-" ]; then
              rel_report=$(printf '%s' "$report_b64" | base64 -d 2>/dev/null || true)
              if [ -n "$rel_report" ] && [ -f "$WORK/$rel_report" ]; then
                cp "$WORK/$rel_report" "$OUT/$idx.report"
              fi
            fi

            if [ -f "$timed_flag" ]; then
              rm -f "$timed_flag"
              write_status "$idx" "$rc" true false
              exit 124
            fi

            write_status "$idx" "$rc" false false
            exit "$rc"
            ;;
          *)
            echo "unknown command: $cmd" > "$OUT/runner-error.log"
            exit 2
            ;;
        esac
        """;
}
