using Tracepoints;

const string usage = """
tp - trace values out of a .NET program by rewriting its IL

  tp run    --spec spec.yaml <app.dll> [-- app arguments...]
        trace a temporary copy; defaults to JSON on stderr
  tp find   <app-dir|dll> <pattern> [--assembly Name]...
        search fields, properties, methods and named locals (locals require symbols)
  tp check  --spec spec.yaml <app-dir>
        resolve the spec against the app, write nothing
  tp weave  --spec spec.yaml --app <app-dir> --out <dir>
        copy the app to <dir> with probes woven in; run it from there
  tp il     <dll> <Type.Method>
        print a method's IL (compare the original and the woven dll)

TP_SINK=console|parquet|otel (comma-separated for multiple outputs).
OTLP/HTTP JSON: OTEL_EXPORTER_OTLP_ENDPOINT defaults to http://localhost:4318.
Persistent woven copies default to one Parquet dataset per trace:
  $TP_OUT/run-<utc>-<pid>/<trace>/part-00000.parquet      (TP_OUT defaults to ./tp-out)
Other settings: TP_ROWGROUP_ROWS, TP_PART_ROWS, TP_COMPRESSION (none|snappy|zstd), TP_WORKERS.
""";

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.Write(usage); return 0; }
    if (args[0] == "--version") { Console.WriteLine(System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Program).Assembly)?.InformationalVersion); return 0; }
    int sep = args[0] == "run" ? Array.IndexOf(args, "--") : -1;
    var (positional, options) = ParseArgs(args[1..(sep < 0 ? args.Length : sep)]);
    foreach (var (key, values) in options)
    {
        bool valid = args[0] switch {
            "run" or "check" => key == "spec", "find" => key == "assembly",
            "weave" => key is "app" or "out" or "spec", _ => false };
        if (!valid || (values.Count > 1 && key != "assembly")) throw new SpecException($"unexpected or repeated option --{key}");
    }
    string? Opt(string name) => options.TryGetValue(name, out var v) ? v.Last() : null;
    string Req(string name) => Opt(name) ?? throw new SpecException($"--{name} is required\n\n{usage}");

    switch (args[0])
    {
        case "run":
        {
            if (positional.Count != 1) throw new SpecException("usage: tp run --spec spec.yaml app.dll [-- arguments...]");
            var dll = Path.GetFullPath(positional[0]);
            if (!File.Exists(dll) || !File.Exists(Path.ChangeExtension(dll, "runtimeconfig.json")))
                throw new SpecException($"expected an executable DLL with a matching .runtimeconfig.json: {dll}");
            var spec = TraceSpec.Load(Req("spec"));
            var temp = Directory.CreateTempSubdirectory("tp-");
            try
            {
                var result = Weaver.Weave(spec, Path.GetDirectoryName(dll)!, temp.FullName);
                if (!result.Written) { Report.Print(result.Bind, Console.Error); return 2; }
                var start = new System.Diagnostics.ProcessStartInfo("dotnet") { UseShellExecute = false };
                start.ArgumentList.Add(Path.Combine(temp.FullName, Path.GetFileName(dll)));
                if (sep >= 0) foreach (var arg in args[(sep + 1)..]) start.ArgumentList.Add(arg);
                start.Environment.TryAdd("TP_SINK", "console");
                using var process = System.Diagnostics.Process.Start(start)!;
                process.WaitForExit();
                return process.ExitCode;
            }
            finally
            {
                try { temp.Delete(true); }
                catch (IOException) { Console.Error.WriteLine($"warning: could not remove {temp.FullName}"); }
            }
        }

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
            if (positional.Count != 0) throw new SpecException("usage: tp weave --spec spec.yaml --app <app-dir> --out <dir>");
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
catch (Exception e) when (e is SpecException or IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 2;
}

static (List<string> Positional, Dictionary<string, List<string>> Options) ParseArgs(string[] args)
{
    var positional = new List<string>();
    var options = new Dictionary<string, List<string>>();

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
                if (i + 1 >= args.Length || args[i+1].StartsWith("--")) throw new SpecException($"--{name} needs a value");
                value = args[++i];
            }
            if (!options.TryGetValue(name, out var list)) options[name] = list = new();
            list.Add(value);
        }
        else throw new SpecException($"unknown option --{name}");
    }
    return (positional, options);
}
