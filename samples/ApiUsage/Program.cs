using Tracepoints;

// Using the weaver as a library: build the spec in code, check it against a build, weave.
// The woven program writes the Parquet files itself (one dataset per trace under $TP_OUT).
// usage: ApiUsage <app-dir> <out-dir>

var spec = new TraceSpec("SimDemo")
    .WithContext("step", "SimClock.Step")
    .OnFieldWrite("position", "Body._x", ("body", "Name"))
    .OnEnter("contact", "Tracker.OnContact", ("count", "contact.Count"), ("impulse", "contact.Impulse"), ("material", "contact.Material"))
    .OnExit("deviation", "Tracker.Observe", ("x", "x"), ("deviation", "return"));

var check = Weaver.Check(spec, args[0]);
Report.Print(check, Console.Out);
if (check.HasErrors) return 2;

var result = Weaver.Weave(spec, args[0], args[1]);
Console.WriteLine($"rewrote {string.Join(", ", result.RewrittenFiles.Select(Path.GetFileName))}, {result.Bind.Points.Count} probes");
return 0;
