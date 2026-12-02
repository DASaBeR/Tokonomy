# Visible gates for the Terminal-Bench tasks

The five Terminal-Bench 2.0 tasks ship no visible tests. Each script here is a smoke check written **from the task's
`instruction.md` only**, never from its hidden tests (pre-registration, decision 2026-12-02). The adapter uploads the
script to `/opt/p8/gate.sh` and Tokonomy runs it as the `visible-tests` gate (`--ak gate_file=gates/<task>.sh`).
Every arm gets the same script; only Tokonomy runs it automatically.

Scripts write scratch output under `/tmp` so they never add files to the agent's workspace (for example,
`polyglot-c-py`'s instruction names `/app/polyglot/main.py.c` as the only file).
