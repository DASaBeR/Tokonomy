#!/bin/bash
# From the instruction: /app/vm.js runs /app/doomgeneric_mips with `node vm.js` and saves rendered frames.
# Smoke check: the file exists, parses, and starts without crashing in the first 60 s (doom keeps running, so a
# timeout counts as a pass here; frame correctness is left to the hidden tests).
cd /app || exit 1
test -f vm.js || exit 1
node --check vm.js || exit 1
timeout 60 node vm.js > /tmp/p8-vm.log 2>&1
rc=$?
[ "$rc" -eq 0 ] || [ "$rc" -eq 124 ]
