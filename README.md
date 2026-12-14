# Tracepoints

**Trace .NET method calls, arguments, local assignments, return values and field writes without editing source.**

Tell `tp` which values you want to see in a public or private method or field. It adds probes to a **copy** of the compiled app and runs it. Watch a few events in your terminal, save a whole run as Parquet, or send structured logs to OpenTelemetry.

Preview · .NET 10 · [Reference](docs/reference.md) · [Contributing](CONTRIBUTING.md) · [MIT](LICENSE)

## Try it with the included simulation

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10). From the repository root, build and install into a local folder (no global install):

```sh
dotnet pack src/Tracepoints.Cli -c Release -o build/packages
dotnet tool install --tool-path build/tools --source build/packages Tracepoints.Cli --prerelease
dotnet build samples/SimDemo -c Release -o build/demo
./build/tools/tp run --spec samples/position.yaml build/demo/SimDemo.dll -- 3
```

The simulation moves two bodies. It prints totals, but not individual positions. [This file](samples/position.yaml) asks for the new value of `_x` and the name of the body that moved:

```yaml
assembly: SimDemo
traces:
  position:
    field: Body._x
    capture: { body: Name }
```

Three moves produce these three events on stderr. The program's own stdout is unchanged.

```jsonl
{"trace":"position","seq":1,"thread":1,"captures":{"value":0.08405323295577116,"body":"alpha"}}
{"trace":"position","seq":2,"thread":1,"captures":{"value":-0.17954635081325954,"body":"beta"}}
{"trace":"position","seq":3,"thread":1,"captures":{"value":-0.10318762231766598,"body":"alpha"}}
```

`--` separates tool options from application arguments. `run` uses a temporary copy and removes it after the program exits. Use a dedicated build directory, not your whole project folder.

## Follow a method from input to result

[This spec](samples/methods.yaml) follows `World.Run(int steps)`. On entry, record its argument. Each time the method assigns its local `xSum`, record the new `value` alongside `steps`. On return, select two properties of the result.

```yaml
assembly: SimDemo
traces:
  started:
    method: World.Run
    capture: [steps]
  running_total:
    method: World.Run
    local: xSum
    capture: [steps]
  finished:
    method: World.Run
    at: exit
    capture: { moves: return.Moves, total: return.XSum }
```

```sh
./build/tools/tp find build/demo World.Run  # or search for xSum
./build/tools/tp run --spec samples/methods.yaml build/demo/SimDemo.dll -- 3
```

For three steps, you get one entry, four writes (initial zero plus three updates), and one return. Omit `capture` to count calls without recording arguments. To select parts of an object argument, use `capture: [contact.Count, contact.Material]` on `Tracker.OnContact`.

**Local names need matching portable debug symbols** (a `.pdb` alongside the DLL or embedded). Release builds work when the compiler keeps the local. `tp find` lists names and `tp check` verifies direct stores. If a local disappeared, try a Debug build. Arguments and returns don't require symbols.

## Same spec, different destination

**Analyze a run offline.** Set `TP_SINK=parquet` to write typed columns using [Plank](https://github.com/Kuinox/Plank). No collector required. Examples below use a POSIX shell.

```sh
TP_SINK=parquet ./build/tools/tp run --spec samples/position.yaml build/demo/SimDemo.dll -- 50000
```

Query the files in [DuckDB](https://duckdb.org/) (the glob includes every matching run):

```sql
SELECT filename, body, count(*) AS moves, min(value), max(value)
FROM read_parquet('tp-out/run-*/position/*.parquet', filename = true)
GROUP BY filename, body;
```

**See the same changes in your logging system.** If your collector accepts OTLP/HTTP JSON on port 4318, run:

```sh
TP_SINK=otel OTEL_SERVICE_NAME=sim-demo OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4318 \
  ./build/tools/tp run --spec samples/position.yaml build/demo/SimDemo.dll -- 3
```

Look for service `sim-demo`, log body `position`, and attributes `body` and `value`. This sends **logs**, not spans. Existing W3C activity IDs are attached when available. Use `TP_SINK=parquet,otel` to keep local data too. Console and OTLP are best effort; use Parquet for high-volume captures. [Delivery and configuration](docs/reference.md#event-outputs)

## Use it on your own build

Start with a framework-dependent .NET 10 app in a folder containing its DLL, dependencies and runtime configuration. Replace `SimDemo`, `Body._x` and `Name` in the YAML with names from your build. Use `find` to discover names and `check` to validate before running.

```sh
./build/tools/tp find build/demo Body
./build/tools/tp check --spec samples/position.yaml build/demo
./build/tools/tp weave --spec samples/sim.tp.yaml --app build/demo --out build/traced
dotnet build/traced/SimDemo.dll 1000
```

`weave` keeps a reusable copy and defaults to Parquet. Choose a fresh output directory outside the input. [The larger spec](samples/sim.tp.yaml) also records method arguments, return values and a simulation clock. Prefer C#? See the [library example](samples/ApiUsage/Program.cs).

**Before you trace:** use only trusted apps and specs. Capture paths can execute getters or methods and expose private data. Probes change timing. Direct field stores are visible; writes through references or reflection are not. Method exits mean IL returns, not exceptions or eventual async completion. NativeAOT and single-file executables are not supported. [How it works and limitations](docs/reference.md)
