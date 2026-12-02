#!/usr/bin/env bash
# Build the self-contained linux-x64 Tokonomy that the adapter uploads into every trial container.
# Same command as .github/workflows/release.yml. Run from the repository root (Windows or WSL, with the .NET SDK).
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
OUT=benchmarks/harbor/dist/tokonomy-linux-x64
SHA=$(git rev-parse --short HEAD)
DIRTY=$(git status --porcelain -- src | head -c1 | wc -c | tr -d ' ')
rm -rf "$OUT"
dotnet publish src/Tokonomy.Cli -c Release -r linux-x64 --self-contained -p:Version="0.0.0-p8.$SHA" -o "$OUT"
printf '{"commit":"%s","src_dirty":%s,"built_at":"%s"}\n' "$SHA" "$([ "$DIRTY" = 0 ] && echo false || echo true)" "$(date -u +%FT%TZ)" > "$OUT/BUILD_INFO.json"
chmod +x "$OUT/tokonomy"
echo "built $OUT (commit $SHA, src dirty: $DIRTY)"
