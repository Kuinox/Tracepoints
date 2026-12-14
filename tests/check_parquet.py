"""Validates the Parquet written by a woven SimDemo with pyarrow (an implementation independent of Plank).

usage: check_parquet.py main <run-dir> <truth.txt>
       check_parquet.py api  <run-dir>
       check_parquet.py edge <run-dir> <truth.txt>
Prints pass/FAIL lines; exits 1 on any failure.
"""
import sys
import pyarrow.compute as pc
import pyarrow.parquet as pq

failures = 0


def check(name, expected, actual):
    global failures
    if expected == actual:
        print(f"  pass  {name}")
    else:
        failures += 1
        print(f"  FAIL  {name}: expected {expected!r}, got {actual!r}")


def table(run, trace):
    return pq.read_table(f"{run}/{trace}")


def truth(path):
    return dict(line.strip().split("=", 1) for line in open(path) if "=" in line)


mode, run = sys.argv[1], sys.argv[2]

if mode == "main":
    t = truth(sys.argv[3])
    pos = table(run, "position")
    check("position rows = moves", int(t["moves"]), pos.num_rows)
    check("sum of x = x_sum", round(float(t["x_sum"]), 6), round(pc.sum(pos["value"]).as_py(), 6))
    check("position columns", ["seq", "thread", "value", "body", "time", "step"], pos.column_names)
    check("position types", ["int64", "int32", "double", "string", "timestamp[ns, tz=UTC]", "int64"], [str(f.type) for f in pos.schema])
    check("body names", ["alpha", "beta"], sorted(pc.unique(pos["body"]).to_pylist()))
    check("seq strictly increasing", True, pc.all(pc.greater(pos["seq"][1:], pos["seq"][:-1])).as_py())
    con = table(run, "contact")
    check("contact rows", int(t["contacts"]), con.num_rows)
    check("contact count sum", int(t["contact_count_sum"]), pc.sum(con["Count"]).as_py())
    check("contact columns", ["seq", "thread", "Count", "Impulse", "Material", "Note", "time", "step"], con.column_names)
    check("decimal column", "decimal128(29, 10)", str(con.schema.field("Impulse").type))
    check("enum names", ["Ice", "Rock"], sorted(pc.unique(con["Material"]).to_pylist()))
    check("null strings", con.num_rows, con["Note"].null_count)
    mom = table(run, "momentum")
    check("final momentum", t["momentum"], format(mom["value"][-1].as_py().normalize(), "f"))
    meta = pq.read_metadata(f"{run}/contact/part-00000.parquet").metadata
    check("trace description in file metadata", True, b"tracepoints.trace" in meta and b"Tracker.OnContact" in meta[b"tracepoints.trace"])

elif mode == "api":
    con = table(run, "contact")
    check("api: contact columns", ["seq", "thread", "count", "impulse", "material", "step"], con.column_names)
    check("api: rows", True, con.num_rows > 0)

elif mode == "edge":
    t = truth(sys.argv[3])
    mean = table(run, "mean")
    check("struct member writes", int(t["steps"]), mean.num_rows)
    check("struct owner capture (this.Count == Count)", True, pc.all(pc.equal(mean["count"], mean["also"])).as_py())
    check("struct owner values", [0, 1, 2], mean["count"][:3].to_pylist())
    clock = table(run, "clock")
    check("struct getters + enum + method chain", {"h": 0, "day": "Thursday", "len": 19}, {k: clock[k][0].as_py() for k in ["h", "day", "len"]})
    note = table(run, "note_len")
    check("null in path -> null", note.num_rows, note["len"].null_count)
    res = table(run, "result")
    check("struct return value", int(t["contacts"]), res["contacts"][0].as_py())
    vel = table(run, "velocity")
    check("constructor writes traced (field initializers)", [1.0, 1.0], vel["value"][:2].to_pylist())
    never = table(run, "never")
    check("trace never hit -> empty file with schema", (0, ["seq", "thread", "x"]), (never.num_rows, never.column_names))

sys.exit(1 if failures else 0)
