# Tracepoints reference

[Try the sample](../README.md) · [Event outputs](#event-outputs) · [Limits](#limits)

You describe *what* to observe: "every store to this field", "every call of this method, with
these parts of its arguments". `tp` copies the built program and rewrites the IL of only those
places, adding a small probe. Other methods don't get those probe calls.
By default a persistent woven app writes what the probes capture straight to Parquet (with
[Plank](https://github.com/Kuinox/Plank)): one dataset per trace, nothing to decode afterwards.

A spec is plain data (names as strings). Nothing is compiled against the target: names are
resolved when the spec is applied to a given dll. So the same tooling works on any build, and
choosing which spec goes with which build is left to the caller.

## How the user says what to trace

A spec lists **traces**. Each trace has a name, a **target**, and **captures**.

| Target | Fires | Captures can start from |
|---|---|---|
| `field: Type.field` | after every store to the field (`stfld` / `stsfld`), in every method of the rewritten assemblies | `value` (the new value, always captured), `this` (the object whose field was written), parameters of the writing method, statics |
| `field: Type.AutoProperty` | the same, on the compiler-generated backing field | same |
| `method: Type.Method` (`at: enter`, the default) | on entry, before the first instruction | parameters, `this`, statics |
| `method: Type.Method` with `local: name` | after each direct assignment to that local | `value` (new local value), parameters, `this`, statics |
| `method: Type.Method` with `at: exit` | before every `ret` | `return`, parameters, `this`, statics |

- **Context** entries are static paths (a clock, a step counter...) added to every record.
- **Captures** are paths: `a.b.c`, where each step is a field, a property, or a parameterless
  method `M()`.
  - A bare name that isn't a parameter is a member of `this`: `Name` == `this.Name`.
  - Private members work.
  - Null paths record null. A getter or method can still throw or have side effects. Avoid capture paths that recursively trigger the same probe.
  - `seq`, `thread` and the `tp.` prefix are reserved for metadata.
- **Overloads** are picked with a signature: `Tracker.OnContact(Contact)`. Namespaces are
  optional when a type name is unique.

### As YAML

```yaml
assembly: SimDemo                # assemblies to rewrite (or a list)

context:
  time: SimClock.Now
  step: SimClock.Step

traces:
  position:                      # every store to Body._x
    field: Body._x
    capture: { body: Name }      # this.Name, "this" being the Body that changed
  contact:                       # every call, parts of the argument
    method: Tracker.OnContact
    capture: [contact.Count, contact.Impulse, contact.Material, contact.Note]
  deviation:                     # argument + return value
    method: Tracker.Observe
    at: exit
    capture: { x: x, deviation: return }
```

### In code (`Tracepoints.Weaving` library)

```csharp
var spec = new TraceSpec("SimDemo")
    .WithContext("step", "SimClock.Step")
    .OnLocalWrite("running_total", "World.Run", "xSum", ("steps", "steps"))
    .OnFieldWrite("position", "Body._x", ("body", "Name"))
    .OnEnter("contact", "Tracker.OnContact", ("count", "contact.Count"), ("material", "contact.Material"))
    .OnExit("deviation", "Tracker.Observe", ("x", "x"), ("deviation", "return"));

BindResult check = Weaver.Check(spec, appDir);          // resolve only: errors, warnings, number of sites
WeaveResult result = Weaver.Weave(spec, appDir, outDir); // writes nothing if the spec does not bind
// then run outDir's program: it writes $TP_OUT/run-<utc>-<pid>/<trace>/part-*.parquet
```

### CLI

```sh
tp find   <app-dir> Body                      # list fields / methods, with how many places write each field
tp check  --spec sim.tp.yaml <app-dir>        # resolve, write nothing
tp weave  --spec sim.tp.yaml --app <app-dir> --out <traced-dir>
TP_OUT=runs/1 dotnet <traced-dir>/SimDemo.dll
# -> runs/1/run-<utc>-<pid>/position/part-00000.parquet, .../contact/..., ...
tp il     <traced-dir>/SimDemo.dll Body.Advance   # see what the weaver did
```

`check` explains what's wrong:
- an unknown field lists the type's fields;
- an unknown member in a path lists the members of the type at that point;
- an ambiguous overload lists the overloads.

## How the weaving works

`Weaver.Weave` loads the app folder with Mono.Cecil, then:

1. **Binds** each trace (`Binder`). It finds the field or method, then the *sites*:
   - for a field: every `stfld` / `stsfld` of it in every method of the rewritten assemblies,
     including constructors, lambdas and async state machines;
   - for a method: its entry, or each of its `ret` instructions.

   Places that take the field's address (`ldflda`: `ref`, `Interlocked`, `_struct.Member = x`)
   are counted and reported, because those writes cannot be seen as stores to the field.
2. **Compiles each capture path** (`ExprCompiler`) into typed steps (`ldfld`, getter call,
   static load). It resolves generic instantiations, inserts a null check before
   dereferencing a reference, and picks how to store the result:
   - numbers, bool, char, decimal, DateTime, TimeSpan and string are stored in binary;
   - enums are written with their names;
   - anything else is stored as `ToString()`.
3. **Rewrites the IL at each site** (`Weaver`).

   A field store keeps its original instruction object, so jumps and try/catch ranges that
   point at it stay valid:

   ```
   original                          woven
   ...                               ...
   call   Math::Clamp                call   Math::Clamp
   stfld  Body::_x                   stloc  V_val          // was the stfld instruction
                                     stloc  V_obj
                                     ldloc  V_obj
                                     ldloc  V_val
                                     stfld  Body::_x       // the real store, unchanged semantics
                                     ldloc  V_obj ; callvirt Body::get_Name ; stloc V_name
                                     call   SimClock::get_Now ; stloc V_time
                                     ldsfld SimClock::Step ; stloc V_step
                                     ldc.i4 <point id> ; call Probe::Begin
                                     ldloc V_val  ; call Probe::WriteR8
                                     ldloc V_name ; call Probe::WriteString
                                     ldloc V_time ; call Probe::WriteDateTime
                                     ldloc V_step ; call Probe::WriteI8
                                     call   Probe::End
   ```

   - **Entry probes** are inserted before the first instruction. **Exit probes** go before each
     `ret`, with the return value parked in a local. Jumps and try/catch ranges that pointed at
     the old instruction are moved to the new code.
   - Every captured value is computed into locals **before** `Probe.Begin`. User code (getters,
     `ToString`) never runs while a record is open, so probes are safe even if that code is
     itself traced.
   - Each probe works directly on the values on the evaluation stack: no `try` block is inserted
     (one couldn't start at an arbitrary stack depth anyway), and nothing is boxed except values
     that go through `ToString()`.
4. **Fixes up the module:**
   - adds `[IgnoresAccessChecksTo]`, so probes can read private members (CoreCLR honours it);
   - adds a module initializer that calls `Probe.Init(schema)`, which embeds the description of
     every point in the dll;
   - clears the ReadyToRun flag, since the precompiled code no longer matches the IL;
   - copies the probe runtime (`Tracepoints.Runtime.dll`, Plank and its compression libraries) next to
     the app and merges their entries into `*.deps.json`. If the app already ships one of these
     packages, its own copy is kept.

The JIT sees ordinary IL, but the added calls can change inlining, register use and timing. Rewriting clears the strong-name signature flag; don't distribute the traced copy as a signed build.

## Event outputs

`TP_SINK` accepts a comma-separated list: `console` (default for `tp run`), `parquet` (default for standalone woven apps), `otel`. The runtime only contacts a collector when `otel` is explicitly selected. `console` writes one JSON object per event to stderr. Application diagnostics can appear alongside those objects.

OTel uses **OTLP/HTTP JSON**. Each hit becomes one log record. The body and `eventName` are the trace name. Attributes include `tp.seq`, `tp.thread`, `tp.site` and non-null captures. Integers and finite doubles retain numeric types; decimal and unsigned 64-bit values use strings to preserve precision. Dates use round-trip format, durations use ticks. Existing W3C `Activity.Current` IDs are copied at the probe; the exporter doesn't create application spans. The event timestamp is wall time, not the simulation clock.

| Environment variable | Meaning |
|---|---|
| `OTEL_SERVICE_NAME` | Service name; defaults to the app domain's friendly name |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Base URL, default `http://localhost:4318`; appends `/v1/logs` |
| `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT` | Exact URL, overrides the base URL |
| `OTEL_EXPORTER_OTLP_HEADERS` | Comma-separated `key=value` pairs, percent-encode values; use HTTPS for credentials |
| `OTEL_EXPORTER_OTLP_LOGS_HEADERS` | Overrides general headers |

Console and OTLP share a background thread. They copy each record into a bounded queue (4,096 records or 16 MiB of raw data); overflow drops events and reports a count at shutdown. OTLP batches up to 256 records, normally waiting at most 200 ms to fill a batch. A failed request (3 s timeout) disables OTLP for that process; there are no retries or durable buffering. Use a local collector for retries. Event shutdown waits up to 5 s. Parquet has a separate queue and isn't subject to event drops.

## Output: Parquet, written by the traced program

```
probe (hot path)        append [point id][seq][thread][values...] to a per-thread 1 MB buffer
  |  full buffer
  v
decode thread           turn records into column batches, one table per trace
  |  full batch (double-buffered)
  v
encoder thread(s)       Plank: encode + compress a row group, write it
  v
$TP_OUT/run-<utc>-<pid>/<trace>/part-00000.parquet     (TP_OUT defaults to ./tp-out)
```

Each trace becomes one table:
- `seq` is the global order of records across all traces and threads;
- `thread` is the managed thread id;
- then one column per capture, every capture nullable.

| Captured .NET type | Parquet column |
|---|---|
| `int`, `short`, `byte`, ... | `int32` |
| `long`, `uint` | `int64` |
| `ulong` | `uint64` |
| `float`, `double` | `double` |
| `bool` | `boolean` |
| `decimal` | `decimal(29, 10)`: rounded to 10 decimals; a value with more than 19 integer digits becomes null, with a warning |
| `DateTime` | `timestamp[ns, UTC]` (`Unspecified` is read as UTC, `Local` is converted) |
| `TimeSpan` | `int64` ticks |
| `string`, `char`, enums (by name), anything else (`ToString()`) | `string` |

Each file also carries, in its key/value metadata, the trace description (target, capture paths,
.NET types) and the woven sites. The run folder holds `tracepoints.schema.json`.

Settings, read from environment variables by the traced program:

| Variable | Default | |
|---|---|---|
| `TP_OUT` | `./tp-out` | output root |
| `TP_COMPRESSION` | `zstd` | `none`, `snappy` or `zstd` |
| `TP_ROWGROUP_ROWS` | 262144 | rows per row group (memory: 2 batches per trace) |
| `TP_PART_ROWS` | 16777216 | rows per file; a crash only loses the file being written |
| `TP_WORKERS` | 1 | encoder threads; traces are spread over them |

**Parquet performance and failure modes:**
- The hot path reuses per-thread buffers; large records may grow them. Stringification and user code can allocate.
- Decoding uses typed column arrays and UTF-8 arenas.
- queues are bounded, so if encoding falls behind, the program slows down rather than using
  more memory;
- a write error disables only the affected trace;
- files are closed at process exit; a trace that never fired still gets an empty file with its
  schema.

## Layout

| Path | What |
|---|---|
| `src/Tracepoints.Weaving` | Library: `TraceSpec`, `Binder`, `ExprCompiler`, `Weaver`; ships the runtime bundle in `tp-runtime/` |
| `src/Tracepoints.Runtime` | Probe runtime + Parquet sink (net10.0, uses Plank), shipped next to the woven app |
| `src/Tracepoints.Cli` | `tp` command |
| `samples/SimDemo` | Small simulation used by the tests |
| `samples/sim.tp.yaml` | Example spec |
| `samples/ApiUsage` | Library usage |
| `tests/e2e.sh`, `tests/check_parquet.py` | Builds, weaves, runs; checks the Parquet with pyarrow (independent of Plank) against the program's own totals; edge and error cases |
| `tests/bench.sh` | Overhead measurements |

## Limits

- Only real stores to a field are seen. Writes through an address (`ref`, `Interlocked`,
  `Unsafe`) and through reflection are not; `check` reports the first kind.
- Named locals require a matching portable PDB (external or embedded). `local:` is a trigger, not a way to read arbitrary locals at method entry or exit. It records direct `stloc` instructions within the local's debug scope, including initialization. Indirect updates, compiler-eliminated or hoisted variables, and ambiguous names across scopes are not supported. Use `tp find` to discover names and `tp check` to verify the spec. See [the method example](../samples/methods.yaml).
- No conditions or sampling.
- Paths can't step through members of a generic type parameter `T`. A captured `T` is recorded
  as text.
- The target must run on .NET 10 (Plank requires it). The woven copy loses its ReadyToRun code
  (startup and steady-state performance can change).
- If the process is killed (not a normal exit), the Parquet file being written has no footer and
  is lost. Earlier closed parts are complete; buffered records can also be lost.
