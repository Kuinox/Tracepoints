#!/usr/bin/env bash
# End-to-end: build the tool and SimDemo, weave it, run it, and validate the Parquet it writes
# with pyarrow against the ground truth the program prints. Also covers the library API,
# edge cases, errors, and row-group / part rotation.
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT=$PWD
if [ -x "$ROOT/.tools/dotnet/dotnet" ]; then export PATH="$ROOT/.tools/dotnet:$PATH" DOTNET_ROOT="$ROOT/.tools/dotnet"; fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
PY=${PY:-python3}   # needs pyarrow
unset TP_SINK
B="$ROOT/build/e2e"; rm -rf "$B"; mkdir -p "$B"
STEPS=${STEPS:-50000}
fail=0

build() { dotnet build "$1" -c Release -o "$2" --verbosity quiet; }
build src/Tracepoints.Cli "$B/tool"
build samples/SimDemo "$B/app"
build samples/ApiUsage "$B/api"
TP="dotnet $B/tool/tp.dll"
run() { # traced-dir run-dir steps [env...]
  mkdir -p "$2"; (cd "$2" && env TP_OUT="$2" "${@:4}" dotnet "$1/SimDemo.dll" "$3" > truth.txt 2> stderr.txt)
  ls -d "$2"/run-*
}

echo "== CLI: check, weave, run"
$TP check --spec samples/sim.tp.yaml "$B/app" > "$B/check.txt" || { cat "$B/check.txt"; exit 1; }
$TP weave --spec samples/sim.tp.yaml --app "$B/app" --out "$B/traced" > "$B/weave.txt"
R=$(run "$B/traced" "$B/run" "$STEPS")
if [ "$(dotnet "$B/app/SimDemo.dll" "$STEPS" | grep -v elapsed)" == "$(grep -v elapsed "$B/run/truth.txt")" ]; then
  echo "  pass  traced program output identical to untraced"; else echo "  FAIL  program output changed"; fail=1; fi
$PY -I tests/check_parquet.py main "$R" "$B/run/truth.txt" || fail=1

echo "== row groups and parts"
R=$(run "$B/traced" "$B/run-parts" 23456 TP_ROWGROUP_ROWS=1000 TP_PART_ROWS=5000 TP_COMPRESSION=snappy)
parts=$(ls "$R/position" | wc -l)
[ "$parts" == 5 ] && echo "  pass  5 parts of 5000 rows" || { echo "  FAIL  parts: $parts"; fail=1; }
$PY -I tests/check_parquet.py main "$R" "$B/run-parts/truth.txt" > "$B/parts.txt" && echo "  pass  multi-part dataset reads back exactly" || { cat "$B/parts.txt"; fail=1; }

echo "== library API"
dotnet "$B/api/ApiUsage.dll" "$B/app" "$B/api-traced" > "$B/api.txt" || { cat "$B/api.txt"; fail=1; }
R=$(run "$B/api-traced" "$B/api-run" 2000)
$PY -I tests/check_parquet.py api "$R" || fail=1

echo "== edge cases"
cat > "$B/edge.yaml" <<'EOF'
assembly: SimDemo
traces:
  mean:                       # member of a struct field: the owner is the struct, by reference
    field: Stats.Mean
    capture: { count: this.Count, also: Count }
  clock:                      # getters on a struct, enum, parameterless method chain
    method: Tracker.Observe
    capture: { h: SimClock.Now.Hour, day: SimClock.Now.DayOfWeek, len: SimClock.Now.ToString().Length }
  note_len:                   # null in the middle of a path records null
    method: Tracker.OnContact
    at: exit
    capture: { len: contact.Note.Length, momentum: Momentum }
  result:                     # return value of struct type
    method: World.Run
    at: exit
    capture: { contacts: return.Contacts, all: return }
  velocity:                   # written by the field initializer in the constructor, and at walls
    field: Body._velocity
  never:                      # a method that is never called
    method: Body.Reset
    capture: { x: x }
EOF
$TP weave --spec "$B/edge.yaml" --app "$B/app" --out "$B/edge" > "$B/edge-weave.txt" || { cat "$B/edge-weave.txt"; fail=1; }
R=$(run "$B/edge" "$B/edge-run" 3000)
$PY -I tests/check_parquet.py edge "$R" "$B/edge-run/truth.txt" || fail=1

echo "== errors"
cat > "$B/bad.yaml" <<'EOF'
assembly: SimDemo
traces:
  a: { field: Body._position }
  b: { method: Tracker.OnContact, capture: [contact.Cnt] }
  c: { field: Tracker._stats }
EOF
$TP check --spec "$B/bad.yaml" "$B/app" > "$B/bad.txt" && { echo "  FAIL  bad spec accepted"; fail=1; } || true
grep -q "fields: _x, _velocity" "$B/bad.txt" && echo "  pass  unknown field lists the fields" || { echo "  FAIL  unknown field"; cat "$B/bad.txt"; fail=1; }
grep -q "members: Count, Impulse, Material, Note" "$B/bad.txt" && echo "  pass  unknown member lists the members" || { echo "  FAIL  unknown member"; fail=1; }
grep -q "take the field's address" "$B/bad.txt" && echo "  pass  by-address writes reported" || { echo "  FAIL  ldflda warning"; fail=1; }

echo "== packed CLI, JSON and OTLP"
dotnet pack src/Tracepoints.Cli -c Release -o "$B/packages" --verbosity quiet
dotnet tool install --tool-path "$B/tools" --source "$B/packages" Tracepoints.Cli --prerelease
"$PY" -I tests/check_events.py "$B"

[ $fail == 0 ] && echo "ALL PASSED" || { echo "FAILURES"; exit 1; }
