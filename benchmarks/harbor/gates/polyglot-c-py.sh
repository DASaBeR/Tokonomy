#!/bin/bash
# From the instruction: /app/polyglot/main.py.c prints the k-th Fibonacci number (f(0)=0, f(1)=1) both under
# `python3 main.py.c N` and as a C program built with gcc. Compiles to /tmp so the workspace keeps only main.py.c.
# The task image has gcc but no python3 (the instruction names python3 3.12.3 as the user's); an agent that wants
# this gate to pass has to install python3 first, exactly as it would to check its own work.
f=/app/polyglot/main.py.c
test -f "$f" || { echo "missing $f"; exit 1; }
command -v python3 >/dev/null || { echo "python3 is not installed in this container"; exit 1; }
gcc "$f" -o /tmp/p8-cmain || exit 1
for pair in 0:0 1:1 2:1 10:55 20:6765; do
  n=${pair%%:*}; want=${pair##*:}
  [ "$(python3 "$f" "$n")" = "$want" ] || { echo "python3 main.py.c $n != $want"; exit 1; }
  [ "$(/tmp/p8-cmain "$n")" = "$want" ] || { echo "cmain $n != $want"; exit 1; }
done
