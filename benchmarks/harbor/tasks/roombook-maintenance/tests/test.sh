#!/bin/bash
# Hidden acceptance check. Harbor uploads /tests only after the agent has finished.
mkdir -p /logs/verifier
echo 0 > /logs/verifier/reward.txt
cd /app || exit 1
# acceptance/ also holds frozen copies of tests/helpers.py and tests/__init__.py, so an agent that
# refactors the helpers cannot fail the hidden test by accident.
cp -r /tests/acceptance/. /app/
python -m unittest discover -s tests -t . > /logs/verifier/test-output.txt 2>&1
if [ $? -eq 0 ]; then
  echo 1 > /logs/verifier/reward.txt
else
  echo 0 > /logs/verifier/reward.txt
fi
