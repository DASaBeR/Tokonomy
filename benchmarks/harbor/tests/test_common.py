"""Unit tests for the pure helpers. Run with: python -m unittest discover -s benchmarks/harbor/tests -t benchmarks/harbor"""

import json
import pathlib
import sys
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))

from tokonomy_harbor import common as c  # noqa: E402

CONFIG = pathlib.Path(__file__).resolve().parents[1] / "config"


class CommandBuilding(unittest.TestCase):
    def test_modes_build_expected_flags(self):
        review = c.tokonomy_build_command("review", "/logs/agent/reports")
        self.assertIn('"$P8_INSTRUCTION"', review)
        self.assertIn("--mode review", review)
        self.assertIn("--on-unit-failure skip", review)
        self.assertIn("--strong-effort medium", review)
        self.assertNotIn("--extra-tests", review)
        supervise = c.tokonomy_build_command("supervise", "/logs/agent/reports")
        self.assertIn("--extra-tests risky_units", supervise)

    def test_rejects_bad_mode_and_extra_tests_outside_supervise(self):
        with self.assertRaises(ValueError):
            c.tokonomy_build_command("direct", "/r")
        with self.assertRaises(ValueError):
            c.tokonomy_build_command("review", "/r", extra_tests="every_unit")

    def test_instruction_is_never_interpolated(self):
        cmd = c.claude_direct_command("python -m unittest discover -s tests")
        self.assertIn('"$P8_INSTRUCTION"', cmd)
        self.assertIn("--model claude-opus-5-5", cmd)
        self.assertIn("--effort medium", cmd)
        self.assertIn("--allowedTools Bash", cmd)  # open shell, the pre-registered default
        self.assertIn("--permission-mode bypassPermissions", cmd)

    def test_shell_profiles(self):
        gate = "python -m unittest discover -s tests"
        self.assertEqual(c.claude_allowed_tools(gate), "Bash")
        self.assertEqual(c.claude_allowed_tools(gate, "gate"), "Bash(python -m unittest:*)")
        self.assertIn("'Bash(python -m unittest:*)'", c.claude_direct_command(gate, shell="gate"))
        self.assertNotIn("--allowedTools", c.claude_direct_command(None, shell="gate"))
        self.assertEqual(c.agy_permission_flags(), ["--dangerously-skip-permissions"])
        self.assertEqual(c.agy_permission_flags("gate"), ["--sandbox"])
        with self.assertRaises(ValueError):
            c.claude_allowed_tools(gate, "yolo")

    def test_shell_prefix(self):
        self.assertEqual(c.shell_prefix_from_gate("python -m unittest discover -s tests"), "python -m unittest")
        self.assertEqual(c.shell_prefix_from_gate("pytest -q tests"), "pytest")
        self.assertIsNone(c.shell_prefix_from_gate("  "))

    def test_agy_command_and_settings(self):
        cmd = c.agy_direct_command("/tmp/s.json")
        self.assertIn("--model gemini-4-hydrogen-medium", cmd)
        self.assertIn("--output-format stream-json", cmd)
        self.assertIn("--dangerously-skip-permissions", cmd)
        self.assertNotIn("--sandbox", cmd)
        gated = c.agy_direct_command("/tmp/s.json", shell="gate")
        self.assertIn("--sandbox", gated)
        self.assertNotIn("dangerously", gated)
        s = json.loads(c.agy_settings_json("/app", "python -m unittest discover -s tests"))
        self.assertIn("read_file(/app)", s["permissions"]["allow"])
        self.assertIn("command(python -m unittest discover -s tests)", s["permissions"]["allow"])
        self.assertIn("write_file(/app/.git)", s["permissions"]["deny"])
        none = json.loads(c.agy_settings_json("/app", None))
        self.assertFalse(any(a.startswith("command(") for a in none["permissions"]["allow"]))

    def test_proxy_env(self):
        env = c.proxy_env()
        self.assertEqual(env["HTTPS_PROXY"], "http://host.docker.internal:10808")
        self.assertIn("api.avalai.ir", env["NO_PROXY"])
        self.assertEqual(c.proxy_env(None), {})


class Rendering(unittest.TestCase):
    def test_policy_template_is_filled(self):
        text = (CONFIG / "policy.yaml").read_text()
        out = c.render_policy(text, gate_command="python -m unittest discover -s tests -t .", max_usd_per_task=5, worker_timeout_s=1200)
        self.assertNotIn("__", out.replace("__ ", ""))  # no placeholder left
        self.assertIn('"cmd": ["python", "-m", "unittest"', out)
        self.assertIn("max_usd_per_task: 5.00", out)
        self.assertIn("provider: host-unsafe", out)
        self.assertIn("architect_effort: medium", out)

    def test_policy_without_gate_keeps_locked_regions(self):
        text = (CONFIG / "policy.yaml").read_text()
        out = c.render_policy(text, gate_command=None, max_usd_per_task=2.5, worker_timeout_s=60)
        self.assertIn('"type": "locked_regions"', out)
        self.assertNotIn("visible-tests", out)

    def test_unfilled_placeholder_is_an_error(self):
        with self.assertRaises(ValueError):
            c.render_policy("x: __GATES__\ny: __OTHER__", gate_command=None, max_usd_per_task=1, worker_timeout_s=1)

    def test_executors_template(self):
        text = (CONFIG / "executors.yaml").read_text()
        with_tools = c.render_executors(text, allowed_tools="Bash(python -m unittest:*)")
        self.assertIn('"--allowedTools", "Bash(python -m unittest:*)"', with_tools)
        without = c.render_executors(text, allowed_tools=None)
        self.assertNotIn('"--allowedTools"', without)  # the comment may mention the flag; the cmd must not carry it
        self.assertNotIn("__", without)
        open_ = c.render_executors(text, allowed_tools="Bash")
        self.assertEqual(open_.count("allow_all_commands: true"), 2)  # both executors, the product's own open-shell switch
        self.assertNotIn("--sandbox", open_)
        self.assertNotIn("dangerously", open_)  # the product adds that flag itself under allow_all_commands
        gated = c.render_executors(text, allowed_tools="Bash(python -m unittest:*)", shell="gate")
        self.assertEqual(gated.count("allow_all_commands: false"), 2)
        self.assertIn('"{settings_file}", "--sandbox"]', gated)

    def test_policy_lets_the_claude_login_variable_through(self):
        text = (CONFIG / "policy.yaml").read_text()
        self.assertIn('worker_env_allow: ["P8_CLAUDE_LOGIN", "IS_SANDBOX"]', text)

    def test_consents_yaml_shape(self):
        y = c.consents_yaml({"claude-code-sub": "2.1.316", "antigravity": None}, "2026-12-02T10:00:00Z")
        self.assertIn("- executor: claude-code-sub", y)
        self.assertIn("version: unknown", y)
        self.assertIn("host_gates:", y)


class Parsing(unittest.TestCase):
    def test_run_summary(self):
        # shape of a real run-summary.json (schema tokonomy.run-summary/1) from the first Harbor trial
        doc = {
            "schema": "tokonomy.run-summary/1", "run_id": "r1", "status": "completed", "mode": "review", "exit_code": 0,
            "architect_model": "claude-opus-5-5", "architect_effort": "medium",
            "worker_model": "gemini-4-hydrogen-medium", "worker_effort": "medium",
            "costs": {"total_usd": 0.913022, "metered_usd": 0, "estimated_usd": 0.913022, "has_unknown_cost": False,
                      "by_tier": [{"role": "architect", "calls": 6, "input_tokens": 64388, "output_tokens": 14524, "usd": 0.806333},
                                  {"role": "worker", "calls": 2, "input_tokens": 43485, "output_tokens": 4531, "usd": 0.106689}]},
            "units": [{"unit_id": "U1", "takeovers": 1}, {"unit_id": "U2", "takeovers": 0}],
        }
        s = c.parse_run_summary(json.dumps(doc))
        self.assertAlmostEqual(s["cost_usd"], 0.913022)
        self.assertFalse(s["has_unknown_cost"])
        self.assertEqual((s["units"], s["units_takeovers"]), (2, 1))
        self.assertEqual(s["architect_model"], "claude-opus-5-5")
        self.assertEqual((s["architect_output_tokens"], s["worker_input_tokens"]), (14524, 43485))
        self.assertAlmostEqual(s["worker_usd"], 0.106689)

    def test_claude_json_matches_real_smoke_shape(self):
        out = json.dumps({
            "is_error": False, "result": "OK", "total_cost_usd": 0.0481224,
            "usage": {"input_tokens": 2, "output_tokens": 4, "cache_creation_input_tokens": 5708, "cache_read_input_tokens": 11852},
            "modelUsage": {"claude-opus-5-5": {}},
        })
        p = c.parse_claude_json("some noise\n" + out)
        self.assertEqual(p["n_input_tokens"], 2 + 5708 + 11852)
        self.assertEqual(p["n_cache_tokens"], 11852)
        self.assertEqual(p["models"], ["claude-opus-5-5"])
        self.assertAlmostEqual(p["cost_usd"], 0.0481224)

    def test_agy_stream_matches_real_smoke_shape(self):
        lines = [
            {"event": "init", "conversation_id": "x", "init": {"model": "gemini-4-hydrogen-medium", "cwd": "/work"}},
            {"event": "step_update", "step_update": {"step_index": 1, "state": "ACTIVE", "text_delta": "OK"}},
            {"event": "result", "result": {"status": "SUCCESS", "response": "OK\n", "usage": {
                "input_tokens": 10541, "output_tokens": 22, "thinking_tokens": 20, "cache_read_tokens": 0, "total_tokens": 10563}}},
        ]
        p = c.parse_agy_stream("\n".join(json.dumps(x) for x in lines) + "\nnot json\n")
        self.assertEqual(p["model"], "gemini-4-hydrogen-medium")
        self.assertEqual(p["status"], "SUCCESS")
        self.assertEqual((p["n_input_tokens"], p["n_output_tokens"], p["thinking_tokens"]), (10541, 22, 20))  # output already includes thinking
        self.assertTrue(p["has_result"])
        self.assertFalse(c.parse_agy_stream("")["has_result"])

    def test_agy_cache_is_separate_from_input(self):
        # numbers from a real cheap-alone result: cached tokens exceed input tokens, so they cannot be part of it
        line = json.dumps({"event": "result", "result": {"status": "SUCCESS", "usage": {
            "input_tokens": 32599, "output_tokens": 3703, "thinking_tokens": 1567, "cache_read_tokens": 94179, "total_tokens": 36302}}})
        p = c.parse_agy_stream(line)
        self.assertEqual((p["n_input_tokens"], p["n_cache_tokens"]), (32599 + 94179, 94179))
        cost = c.price_tokens(p["n_input_tokens"], p["n_cache_tokens"], p["n_output_tokens"],
                              {"input": 1.5, "cached_input": 0.075, "output": 7.5})
        self.assertAlmostEqual(cost, (32599 * 1.5 + 94179 * 0.075 + 3703 * 7.5) / 1e6)

    def test_price_tokens(self):
        price = {"input": 1.5, "cached_input": 0.075, "output": 7.5}
        # 1M input of which 0.5M cached, 0.1M output
        self.assertAlmostEqual(c.price_tokens(1_000_000, 500_000, 100_000, price), 0.75 + 0.0375 + 0.75)

    def test_infra_classification(self):
        self.assertEqual(c.classify_infra("Error: Claude usage limit reached")[0], True)
        self.assertEqual(c.classify_infra("Error: failed to retrieve token: secret keyring is locked")[1], "agy keyring locked")
        self.assertEqual(c.classify_infra("curl: (7) Connection refused to proxy")[1], "network or proxy problem")
        self.assertEqual(c.classify_infra("AssertionError: 3 != 4", "ran 5 tests"), (False, None))
        self.assertEqual(c.classify_infra(None, None), (False, None))
        # model text, token counts and ids must not look like infrastructure problems
        self.assertEqual(c.classify_infra('{"duration_ms":14290,"cost":0.4291,"result":"fixed the proxy settings"}'), (False, None))

    def test_executors_template_has_effort_args(self):
        import pathlib
        text = (pathlib.Path(__file__).resolve().parents[1] / "config" / "executors.yaml").read_text()
        self.assertIn('effort_args: ["--effort", "{effort}"]', text)

    def test_arm_record_has_no_secrets_or_instruction(self):
        r = c.arm_record(arm="review", models={"strong": "claude-opus-5-5"}, versions={"claude": "2.1.316"}, infra=False, infra_reason=None)
        text = json.dumps(r)
        self.assertNotIn("sk-ant", text)
        self.assertEqual(r["gates_isolation"], "host-unsafe inside the Harbor container")


if __name__ == "__main__":
    unittest.main()
