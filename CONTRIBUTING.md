# Contributing to Tracepoints

Start with the [three-move demo](README.md). Please include a minimal, synthetic sample app and YAML spec when reporting a problem. Include OS, `dotnet --info`, `tp --version`, expected and actual output. Don't attach private binaries, raw logs, credentials or production captures.

## Run the checks

Use .NET 10 SDK, Bash and Python 3.12. From the repository root:

```sh
python3 -m venv .venv
.venv/bin/python -m pip install pyarrow==22.0.0
PY="$PWD/.venv/bin/python" bash tests/e2e.sh
```

The suite builds the sample, checks traced vs original results, reads Parquet independently, installs the tool package, and receives OTLP on a temporary loopback port. It replaces `build/e2e/`. No external collector is needed.

## Where changes belong

- `src/Tracepoints.Weaving`: YAML and C# spec, binding, IL generation and runtime deployment. Add a sample and an end-to-end assertion for new IL patterns.
- `src/Tracepoints.Runtime`: per-thread binary probes and background writers. Keep optional outputs off the default Parquet path. When changing a storage type update both decoders and the tests.
- `src/Tracepoints.Cli`: command parsing, diagnostics and the local tool package. Exercise CLI behavior via `tests/check_events.py`.

Keep changes focused. Document user-visible behavior in the README or [reference](docs/reference.md). For performance claims include hardware, runtime version, workload, sink settings and baseline. `tests/bench.sh` is a starting point.
