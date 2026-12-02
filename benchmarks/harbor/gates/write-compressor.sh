#!/bin/bash
# From the instruction: data.comp is at most 2500 bytes and `cat data.comp | /app/decomp` gives exactly data.txt.
set -e
cd /app
test -f data.comp
test "$(stat -c %s data.comp)" -le 2500
cat data.comp | /app/decomp > /tmp/p8-decomp.out
cmp -s /tmp/p8-decomp.out /app/data.txt
