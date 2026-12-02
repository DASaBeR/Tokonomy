<p>
  <a href="../README.md">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="assets/logos/tokonomy-logo-dark.png">
      <source media="(prefers-color-scheme: light)" srcset="assets/logos/tokonomy-logo-light.png">
      <img src="assets/logos/tokonomy-logo-light.png" alt="Tokonomy" width="200">
    </picture>
  </a>
</p>

# Glossary

The words Tokonomy uses, in the order you meet them.

**Strong model / cheap model.** The two roles. The strong model (also called the *architect*) plans the work, rescues steps the cheap model cannot do, reviews, and can write the tests. The cheap model (the *worker*) writes the code. Each can come from a different provider; see [config.md](config.md#connections-any-model-from-any-provider).

**Plan, unit.** The strong model turns your request into a *plan*: a short list of *units*, each a small, checkable piece of work (for a landing page: the HTML, then the CSS, then the JavaScript), with the order they depend on each other.

**Run branch.** Each run executes in place on its own git branch (`tokonomy/<run-id>`), one commit per accepted unit, while hashing tracked files to catch unexpected edits. When the run finishes you choose to stay on the run branch, switch back to your starting branch, or merge.

**Gate.** An automatic pass/fail check that Tokonomy runs on the worker's output before it accepts a unit. A gate is an ordinary command: a build, a linter, a type check, your test suite. Because a command decides, the model's own claim that it finished counts for nothing. A unit is accepted only when every gate passes. Gates are listed under `gates:` in `.tokonomy/policy.yaml` and are detected for your stack by `tokonomy init`.

**Acceptance tests.** Gates for projects with no test suite of their own (a landing page, a script). The strong model writes tests for each unit while it plans; they are committed before the worker starts, the worker cannot change them (anything it does to them is undone before they run), and a unit is accepted only when they pass. See [config.md](config.md#acceptance-tests-written-by-the-architect). (In the benchmark, *hidden acceptance tests* are a different thing: tests the worker never sees that decide whether a trial succeeded.)

**Baseline.** Before any worker runs, Tokonomy runs every gate once on your starting commit. A gate then blocks a unit only for failures that are *new* compared with that baseline, so a test that was already broken does not stop the work.

**Retry.** When a gate fails, the worker runs again with the gate's output as feedback.

**Takeover.** When retries run out (or the worker times out or makes no changes), the strong model fixes the unit itself with exact search-and-replace edits, then hands back to a fresh worker for the next unit. Takeovers are recorded and the commit is labelled `[architect takeover]`.

**Locked region.** Text the strong model wrote during a takeover. A built-in gate checks it is still in place, so a later worker cannot undo the fix.

**Blueprint.** The detailed plan the strong model writes by default: what it found in the repository (facts with evidence, assumptions kept apart), the architecture, its decisions (ADRs) and units with exact steps, files to create, modify and avoid, interfaces, edge cases and acceptance criteria. It is checked by code and critiqued by a second strong-model call before you see it.

**Plan revision.** When an oversized unit is split in `supervise` mode, the plan advances a revision so remaining work and completed-unit history stay traceable. The original plan is preserved untouched.

**Intervention.** In `supervise` mode, the strong model stepping in during a run: splitting an oversized unit or taking over after retries run out.

**Lesson.** Historical supervision note or architectural finding carried into later work.

**Worker report.** Historical strategy-5 signal file (`tokonomy-report.json`); no longer used by current modes.

**Architectural review.** In `review` mode, the strong model reads each unit's diff after gates pass for non-blocking comments (plus an optional end-of-run bug-fix pass). In `supervise` mode, it reviews diffs before commit (`risk` or `always`) and can request changes or block a unit; it can never accept a unit whose gates failed.

**Gate isolation (sandbox).** Gates run code the worker wrote, so by default they run inside an isolated container (`docker` or `podman`) or a disposable Windows Sandbox VM with a copy of your source, no network, and none of your host files. See [gate-isolation.md](gate-isolation.md).

**Mode.** How a run is supervised: `solo` (strong executor runs every unit with gates), `review` (default: strong plan + cheap worker + gates + non-blocking comments and optional end-of-run bug fixes), `supervise` (strong plan + cheap worker + gates + blocking review + extra edge-case tests + takeover + splitting). In `tokonomy bench`, raw baseline arms (`direct` and `cheap-alone`) are also available via `--arms`. See [benchmarking.md](benchmarking.md).

**Ledger.** The local database (`.tokonomy/ledger.db`) that records every model call, its tokens and cost, every attempt, and every gate result. `tokonomy report` reads it.
