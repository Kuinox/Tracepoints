#!/usr/bin/env bash
# Overhead of tracing SimDemo: untraced vs one cheap trace vs the full sample spec, with several settings.
# Expects tests/e2e.sh to have built build/e2e (tool, app, traced). Writes traces to local /tmp.
set -uo pipefail
cd "$(dirname "$0")/.."
ROOT=$PWD
export PATH="$ROOT/.tools/dotnet:$PATH" DOTNET_ROOT="$ROOT/.tools/dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
B="$ROOT/build/e2e"; N=${N:-5000000}; OUT=$(mktemp -d)
echo "machine=${FLANNAS_MACHINE:-?} cpus=$(nproc) quota=$(cat /sys/fs/cgroup/cpu.max 2>/dev/null) steps=$N"
cat > "$OUT/pos.yaml" <<'EOF'
assembly: SimDemo
traces:
  position: { field: Body._x }
EOF
dotnet "$B/tool/tp.dll" weave --spec "$OUT/pos.yaml" --app "$B/app" --out "$OUT/pos-traced" > /dev/null
ms() { grep elapsed | cut -d= -f2; }
for i in 1 2 3; do
  echo "run $i"
  echo "  untraced                     $(dotnet "$B/app/SimDemo.dll" "$N" | ms) ms"
  echo "  position only (5M rows)      $(TP_OUT=$OUT/t dotnet "$OUT/pos-traced/SimDemo.dll" "$N" 2>/dev/null | ms) ms"
  for cfg in "TP_COMPRESSION=zstd TP_WORKERS=1" "TP_COMPRESSION=zstd TP_WORKERS=2" "TP_COMPRESSION=snappy TP_WORKERS=2" "TP_COMPRESSION=none TP_WORKERS=2"; do
    echo "  full spec (16M rows) $cfg  $(env TP_OUT=$OUT/t $cfg dotnet "$B/traced/SimDemo.dll" "$N" 2>/dev/null | ms) ms"
    rm -rf "$OUT/t"
  done
done
rm -rf "$OUT"
