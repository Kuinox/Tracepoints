using Tracepoints;

const string usage = """
tp - trace values out of a .NET program by rewriting its IL

  tp find   <app-dir|dll> <pattern> [--assembly Name]...
        search fields / properties / methods; prints what to write in a spec
  tp check  --spec spec.yaml <app-dir>
        resolve the spec against the app, write nothing
  tp weave  --spec spec.yaml --app <app-dir> --out <dir>
        copy the app to <dir> with probes woven in; run it from there
  tp il     <dll> <Type.Method>
        print a method's IL (compare the original and the woven dll)

The woven program writes one Parquet dataset per trace:
  $TP_OUT/run-<utc>-<pid>/<trace>/part-00000.parquet      (TP_OUT defaults to ./tp-out)
Other settings: TP_ROWGROUP_ROWS, TP_PART_ROWS, TP_COMPRESSION (none|snappy|zstd), TP_WORKERS.
""";

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.Write(usage); return 0; }
    var (positional, options, flags) = ParseArgs(args[1..]);
    string? Opt(string name) => options.TryGetValue(name, out var v) ? v.Last() : null;
    string Req(string name) => Opt(name) ?? throw new SpecException($"--{name} is required\n\n{usage}");

    switch (args[0])
    {
        case "find":
            if (positional.Count != 2) throw new SpecException("usage: tp find <app-dir|dll> <pattern>");
            return Find.Run(positional[0], positional[1], options.GetValueOrDefault("assembly") ?? new List<string>(), Console.Out);

        case "il":
            if (positional.Count != 2) throw new SpecException("usage: tp il <dll> <Type.Method>");
            return Find.Il(positional[0], positional[1], Console.Out);

        case "check":
        {
            if (positional.Count != 1) throw new SpecException("usage: tp check --spec spec.yaml <app-dir>");
            var bind = Weaver.Check(TraceSpec.Load(Req("spec")), positional[0]);
            Report.Print(bind, Console.Out);
            return bind.HasErrors ? 2 : 0;
        }

        case "weave":
        {
            var result = Weaver.Weave(TraceSpec.Load(Req("spec")), Req("app"), Req("out"), Console.Out);
            Report.Print(result.Bind, Console.Out);
            if (!result.Written) { Console.WriteLine("errors: nothing written"); return 2; }
            Console.WriteLine($"done: run the program from {Path.GetFullPath(Req("out"))}");
            return 0;
        }

        default:
            Console.Error.Write(usage);
            return 1;
    }
}
catch (SpecException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

static (List<string> Positional, Dictionary<string, List<string>> Options, HashSet<string> Flags) ParseArgs(string[] args)
{
    var positional = new List<string>();
    var options = new Dictionary<string, List<string>>();
    var flags = new HashSet<string>();
    string[] valued = { "spec", "app", "out", "assembly" };
    for (int i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--")) { positional.Add(args[i]); continue; }
        string name = args[i][2..];
        string? value = null;
        int eq = name.IndexOf('=');
        if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
        if (valued.Contains(name))
        {
            if (value == null)
            {
                if (i + 1 >= args.Length) throw new SpecException($"--{name} needs a value");
                value = args[++i];
            }
            if (!options.TryGetValue(name, out var list)) options[name] = list = new();
            list.Add(value);
        }
        else flags.Add(name);
    }
    return (positional, options, flags);
}
