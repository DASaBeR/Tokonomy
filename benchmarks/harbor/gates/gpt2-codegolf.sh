#!/bin/bash
# From the instruction: /app/gpt2.c, < 5000 bytes, compiles with gcc -O3 -lm, runs as
# ./a.out gpt2-124M.ckpt vocab.bpe "<input>" and prints a continuation.
set -e
cd /app
test -f gpt2.c
test "$(stat -c %s gpt2.c)" -lt 5000
gcc -O3 gpt2.c -lm -o /tmp/p8-gpt2
out=$(timeout 600 /tmp/p8-gpt2 gpt2-124M.ckpt vocab.bpe "The quick brown fox")
test -n "$out"
