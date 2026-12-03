"""Agent tests that need Harbor installed (skipped otherwise). They cover construction and host-side result parsing
with synthetic logs, so they cost nothing. Run with Harbor's own Python, e.g. in WSL:
    ~/.local/share/uv/tools/harbor/bin/python -m unittest discover -s tests -t .
"""

import json
import pathlib
import sys
import tempfile
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))

try:
    from harbor.models.agent.context import AgentContext

    from tokonomy_harbor import agents as a
    from tokonomy_harbor import common as c

    HAVE_HARBOR = True
except ImportError:  # pragma: no cover
    HAVE_HARBOR = False


@unittest.skipUnless(HAVE_HARBOR, "harbor is not installed in this Python")
class AgentTests(unittest.TestCase):
    def make(self, cls, **kw):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        kw.setdefault("gate_command", "python -m unittest discover -s tests")
        return cls(logs_dir=pathlib.Path(tmp.name), **kw), pathlib.Path(tmp.name)

    def test_names_and_construction(self):
        self.assertEqual(a.TokonomyAgent.name(), "tokonomy")
        self.assertEqual(a.DirectClaudeAgent.name(), "p8-direct-claude")
        self.assertEqual(a.CheapAloneAgent.name(), "p8-cheap-alone")
        agent, _ = self.make(a.TokonomyAgent, mode="supervise", gate_command="python -m unittest discover -s tests")
        self.assertEqual(agent.ARM, "supervise")
        with self.assertRaises(ValueError):
            self.make(a.TokonomyAgent, mode="direct")
        with self.assertRaises(ValueError):
            self.make(a.DirectClaudeAgent, gate_command="")
        with self.assertRaises(ValueError):  # both a command and a file
            self.make(a.DirectClaudeAgent, gate_file="gates/polyglot-c-py.sh")
        with self.assertRaises(ValueError):  # missing file
            self.make(a.DirectClaudeAgent, gate_command=None, gate_file="gates/nope.sh")
        tb, _ = self.make(a.CheapAloneAgent, gate_command=None, gate_file="gates/polyglot-c-py.sh")
        self.assertEqual(tb._gate_command, "bash /opt/p8/gate.sh")
        self.assertEqual(tb._shell, "open")

    def test_unknown_kwargs_do_not_leak_into_harbor(self):
        # our kwargs are consumed; Harbor must not see them
        agent, _ = self.make(a.DirectClaudeAgent, gate_command="pytest -q", max_usd_per_task=2, trial_timeout_s=60)
        self.assertEqual(agent._trial_timeout_s, 60)

    def test_tokonomy_populates_cost_and_arm_json(self):
        agent, d = self.make(a.TokonomyAgent, mode="review", gate_command="python -m unittest discover -s tests")
        run = d / "reports" / "run1"
        run.mkdir(parents=True)
        (run / "run-summary.json").write_text(json.dumps({
            "status": "completed", "mode": "review", "exit_code": 0, "architect_model": "claude-opus-5-5", "architect_effort": "medium",
            "worker_model": "gemini-4-hydrogen-medium",
            "costs": {"total_usd": 0.9, "metered_usd": 0.0, "estimated_usd": 0.9, "has_unknown_cost": True}, "units": [{"unit_id": "u"}],
        }))
        (d / "exit_code.txt").write_text("0\n")
        (d / "versions.txt").write_text("claude=2.1.316 (Claude Code)\nagy=1.5.22\ntokonomy=0.0.0-p8.abc\n")
        ctx = AgentContext()
        agent.populate_context_post_run(ctx)
        self.assertAlmostEqual(ctx.cost_usd, 0.9)
        self.assertTrue(ctx.metadata["has_unknown_cost"])
        arm = json.loads((d / "arm.json").read_text())
        self.assertFalse(arm["infra"])
        self.assertEqual(arm["arm"], "review")
        self.assertEqual(arm["versions"]["claude"], "2.1.316 (Claude Code)")
        self.assertNotIn("sk-ant", json.dumps(arm))

    def test_tokonomy_usage_limit_is_infra(self):
        agent, d = self.make(a.TokonomyAgent, mode="solo")
        (d / "exit_code.txt").write_text("1\n")
        (d / "tokonomy.stdout.txt").write_text("architect call failed: Claude usage limit reached, resets at 5pm")
        agent.populate_context_post_run(AgentContext())
        arm = json.loads((d / "arm.json").read_text())
        self.assertTrue(arm["infra"])
        self.assertEqual(arm["infra_reason"], "rate or usage limit")

    def test_direct_claude_parsing(self):
        agent, d = self.make(a.DirectClaudeAgent)
        (d / "claude.json").write_text(json.dumps({
            "is_error": False, "result": "done", "total_cost_usd": 0.5,
            "usage": {"input_tokens": 10, "output_tokens": 20, "cache_creation_input_tokens": 100, "cache_read_input_tokens": 1000},
            "modelUsage": {"claude-opus-5-5": {}},
        }))
        (d / "exit_code.txt").write_text("0\n")
        ctx = AgentContext()
        agent.populate_context_post_run(ctx)
        self.assertEqual(ctx.n_input_tokens, 1110)
        self.assertEqual(ctx.n_cache_tokens, 1000)
        self.assertAlmostEqual(ctx.cost_usd, 0.5)
        arm = json.loads((d / "arm.json").read_text())
        self.assertFalse(arm["infra"])
        self.assertEqual(arm["models"]["strong"], "claude-opus-5-5")

    def test_direct_login_failure_is_infra_from_the_structured_status(self):
        # real shape from the infra simulation: HTTP 401 in api_error_status, text in "result"
        agent, d = self.make(a.DirectClaudeAgent)
        (d / "claude.json").write_text(json.dumps({
            "is_error": True, "api_error_status": 401, "total_cost_usd": 0, "usage": {},
            "result": "Failed to authenticate. API Error: 401 Invalid bearer token"}))
        (d / "exit_code.txt").write_text("1\n")
        agent.populate_context_post_run(AgentContext())
        arm = json.loads((d / "arm.json").read_text())
        self.assertTrue(arm["infra"])
        self.assertIn("login", arm["infra_reason"])

    def test_direct_task_failure_text_is_not_infra(self):
        # a model that says "429" or "proxy" in its answer, with no API error status, is a task failure
        agent, d = self.make(a.DirectClaudeAgent)
        (d / "claude.json").write_text(json.dumps({
            "is_error": False, "api_error_status": None, "total_cost_usd": 0.2, "usage": {"output_tokens": 429},
            "result": "I could not fix the proxy handling; rate limit logic untouched (429)"}))
        (d / "exit_code.txt").write_text("0\n")
        agent.populate_context_post_run(AgentContext())
        self.assertFalse(json.loads((d / "arm.json").read_text())["infra"])

    def test_cheap_alone_prices_tokens_and_flags_wrong_model(self):
        agent, d = self.make(a.CheapAloneAgent)
        lines = [
            {"event": "init", "init": {"model": "gemini-4-hydrogen-high"}},
            {"event": "result", "result": {"status": "SUCCESS", "response": "x", "usage": {
                "input_tokens": 1_000_000, "output_tokens": 100_000, "thinking_tokens": 5, "cache_read_tokens": 0}}},
        ]
        (d / "agy.jsonl").write_text("\n".join(json.dumps(x) for x in lines))
        (d / "exit_code.txt").write_text("0\n")
        ctx = AgentContext()
        agent.populate_context_post_run(ctx)
        self.assertAlmostEqual(ctx.cost_usd, 1.5 + 0.75)
        arm = json.loads((d / "arm.json").read_text())
        self.assertTrue(arm["invalid_model"])  # high effort id ran, not the pre-registered medium

    def test_missing_outputs_do_not_crash(self):
        for cls in (a.TokonomyAgent, a.DirectClaudeAgent, a.CheapAloneAgent):
            agent, d = self.make(cls)
            agent.populate_context_post_run(AgentContext())
            self.assertTrue((d / "arm.json").exists())

    def test_claude_shim_variable_survives_tokonomys_secret_scrub(self):
        import re
        # Same pattern as EnvironmentBuilder.SecretName in the product; the shim variable must not match it.
        scrub = re.compile(r"(API_?KEY|TOKEN|SECRET|PASSWORD|PASSWD|(^|_)PASS($|_)|CREDENTIAL|PRIVATE_KEY|ACCESS_KEY|AUTH|COOKIE|SESSION|"
                           r"DATABASE_URL|CONNECTION_?STRING|(^|_)DSN$|SSH_AUTH_SOCK|SSH_AGENT|GPG_AGENT|GNUPGHOME|KEYCHAIN|_SOCK$)", re.I)
        self.assertIsNone(scrub.search("P8_CLAUDE_LOGIN"))
        self.assertIn("P8_CLAUDE_LOGIN", a.CLAUDE_SHIM)
        self.assertNotIn("sk-ant", a.CLAUDE_SHIM)


if __name__ == "__main__":
    unittest.main()
