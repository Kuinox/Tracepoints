using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tracepoints;

/// <summary>
/// The probe runtime as shipped into a woven app: Tracepoints.Runtime.dll and its dependencies (Plank, compression
/// libraries). The build publishes it to "tp-runtime" next to this assembly.
/// </summary>
internal static class RuntimeBundle
{
    public static string Directory => Path.Combine(Path.GetDirectoryName(typeof(RuntimeBundle).Assembly.Location)!, "tp-runtime");
    public static string RuntimeAssembly => Path.Combine(Directory, "Tracepoints.Runtime.dll");
    private static string RuntimeDeps => Path.Combine(Directory, "Tracepoints.Runtime.deps.json");

    /// <summary>The runtime (through Plank) needs .NET 10: refuse apps that run on an older framework.</summary>
    public static void CheckTargetFramework(string appDir)
    {
        foreach (var file in System.IO.Directory.EnumerateFiles(appDir, "*.runtimeconfig.json"))
        {
            var options = JsonNode.Parse(File.ReadAllText(file))?["runtimeOptions"];
            var frameworks = options?["frameworks"]?.AsArray().ToList() ?? new List<JsonNode?> { options?["framework"] };
            foreach (var fw in frameworks)
            {
                if (fw?["name"]?.GetValue<string>() != "Microsoft.NETCore.App") continue;
                var version = fw["version"]?.GetValue<string>();
                if (version != null && int.TryParse(version.Split('.')[0], out int major) && major < 10)
                    throw new SpecException($"{Path.GetFileName(file)}: the app runs on .NET {version}; traced apps need .NET 10 or later (Parquet output uses Plank)");
            }
        }
    }

    /// <summary>Copies the runtime files into the app and registers them in its *.deps.json.</summary>
    public static void Install(string outDir, TextWriter log)
    {
        if (!File.Exists(RuntimeAssembly)) throw new SpecException($"probe runtime not found in {Directory}: rebuild Tracepoints.Weaving");
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Directory, file);
            if (rel.EndsWith(".deps.json", StringComparison.Ordinal) || rel.EndsWith(".pdb", StringComparison.Ordinal)) continue;
            var dest = Path.Combine(outDir, rel);
            if (File.Exists(dest) && !rel.StartsWith("Tracepoints.Runtime", StringComparison.Ordinal))
            {
                log.WriteLine($"note: keeping the app's own {rel}");
                continue;
            }
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
        foreach (var deps in System.IO.Directory.EnumerateFiles(outDir, "*.deps.json"))
            MergeDeps(deps, log);
    }

    /// <summary>
    /// Adds the runtime's libraries (from its own deps.json) to the app's deps.json, so the host puts them on the
    /// load path. A package the app already has, in any version, is left to the app.
    /// </summary>
    private static void MergeDeps(string appDepsPath, TextWriter log)
    {
        var app = JsonNode.Parse(File.ReadAllText(appDepsPath))!.AsObject();
        var rt = JsonNode.Parse(File.ReadAllText(RuntimeDeps))!.AsObject();
        string? appTarget = app["runtimeTarget"]?["name"]?.GetValue<string>();
        string? rtTarget = rt["runtimeTarget"]?["name"]?.GetValue<string>();
        if (appTarget == null || rtTarget == null || app["targets"]?[appTarget] is not JsonObject appLibs || rt["targets"]?[rtTarget] is not JsonObject rtLibs)
            return;
        var appLibraries = app["libraries"] as JsonObject ?? (JsonObject)(app["libraries"] = new JsonObject());
        var rtLibraries = rt["libraries"]!.AsObject();
        static string Id(string key) => key[..key.IndexOf('/')];
        var present = appLibs.Select(kv => Id(kv.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in rtLibs)
        {
            if (present.Contains(Id(key)))
            {
                log.WriteLine($"note: {Path.GetFileName(appDepsPath)} already has {Id(key)}, keeping the app's version");
                continue;
            }
            appLibs[key] = value!.DeepClone();
            if (rtLibraries[key] is { } lib) appLibraries[key] = lib.DeepClone();
        }
        File.WriteAllText(appDepsPath, app.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
