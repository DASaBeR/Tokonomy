#!/usr/bin/env bash
# Copy the agy login out of the two Docker volumes (made in S2) into a private host folder, so the adapter can upload
# it into each trial container. The folder holds a login: mode 700, outside the repository, never committed or logged.
# Run in WSL. Default folder: ~/p8-agy-state. Delete it (and the volumes) when P8 is over.
set -euo pipefail
DEST="${P8_AGY_STATE:-$HOME/p8-agy-state}"
umask 077
rm -rf "$DEST"; mkdir -p "$DEST/gemini" "$DEST/keyrings"
docker run --rm -v p8-agy-home:/src/gemini:ro -v p8-agy-keyring:/src/keyrings:ro -v "$DEST":/dst tokonomy-agy:p8 \
  bash -c 'cp -a /src/gemini/. /dst/gemini/ && cp -a /src/keyrings/. /dst/keyrings/ && chmod -R go-rwx /dst'
chmod 700 "$DEST"
echo "agy state exported to $DEST (files: $(find "$DEST" -type f | wc -l)); contents not shown"
