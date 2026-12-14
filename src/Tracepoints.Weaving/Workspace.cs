using System.Runtime.InteropServices;
using Mono.Cecil;

namespace Tracepoints;

/// <summary>An application folder loaded with Cecil: the assemblies to weave, plus every other managed dll for name lookup.</summary>
public sealed class Workspace : IDisposable
{
    public string AppDir { get; }
    public List<ModuleDefinition> Targets { get; } = new();
    public List<ModuleDefinition> All { get; } = new();
    public TypeIndex Types { get; }
    private readonly Resolver _resolver = new();

    private sealed class Resolver : DefaultAssemblyResolver { public void Register(AssemblyDefinition a) => RegisterAssembly(a); }

    private Workspace(string appDir, IEnumerable<string> targetNames, bool readSymbols)
    {
        AppDir = Path.GetFullPath(appDir);
        _resolver.AddSearchDirectory(AppDir);
        _resolver.AddSearchDirectory(RuntimeEnvironment.GetRuntimeDirectory());

        var targets = new HashSet<string>(targetNames, StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(AppDir, "*.dll").Concat(Directory.EnumerateFiles(AppDir, "*.exe")).OrderBy(f => f))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            bool isTarget = targets.Contains(name);
            ModuleDefinition? module = null;
            try
            {
                var rp = new ReaderParameters
                {
                    AssemblyResolver = _resolver,
                    InMemory = true,
                    ReadingMode = isTarget ? ReadingMode.Immediate : ReadingMode.Deferred,
                    ReadSymbols = isTarget && readSymbols, // portable, embedded or none: retried without on failure
                };
                try { module = ModuleDefinition.ReadModule(file, rp); }
                catch (Exception) when (rp.ReadSymbols) { rp.ReadSymbols = false; module = ModuleDefinition.ReadModule(file, rp); }
            }
            catch (BadImageFormatException) { continue; } // native dll
            if (module.Assembly == null) continue;
            _resolver.Register(module.Assembly); // so references resolve to these very instances
            All.Add(module);
            if (isTarget) Targets.Add(module);
        }
        foreach (var t in targets)
            if (!Targets.Any(m => string.Equals(m.Assembly.Name.Name, t, StringComparison.OrdinalIgnoreCase)))
                throw new SpecException($"assembly '{t}' not found in {AppDir}");
        Types = new TypeIndex(All, Targets);
    }

    public static Workspace Open(string appDir, IEnumerable<string> targetNames, bool readSymbols = true) => new(appDir, targetNames, readSymbols);

    public void Dispose()
    {
        foreach (var m in All) m.Dispose();
        _resolver.Dispose();
    }
}

/// <summary>Finds types by full name ("Ns.Outer.Inner") or, when unique, by short name ("Inner").</summary>
public sealed class TypeIndex
{
    private readonly Dictionary<string, List<TypeDefinition>> _byFull = new();
    private readonly Dictionary<string, List<TypeDefinition>> _byShort = new();
    private readonly HashSet<ModuleDefinition> _targets;

    public TypeIndex(IEnumerable<ModuleDefinition> modules, IEnumerable<ModuleDefinition> targets)
    {
        _targets = targets.ToHashSet();
        // Target modules first so that, on a short-name clash, error messages list them first.
        foreach (var m in modules.OrderBy(m => _targets.Contains(m) ? 0 : 1))
        {
            IEnumerable<TypeDefinition> types;
            try { types = m.GetTypes().ToList(); } catch { continue; }
            foreach (var t in types)
            {
                if (t.Name == "<Module>") continue;
                Add(_byFull, Normalize(t.FullName), t);
                Add(_byShort, Normalize(t.Name), t);
            }
        }
    }

    private static void Add(Dictionary<string, List<TypeDefinition>> d, string k, TypeDefinition t)
    {
        if (!d.TryGetValue(k, out var l)) d[k] = l = new();
        l.Add(t);
    }

    /// <summary>"Ns.Outer/Inner`1" -> "Ns.Outer.Inner"</summary>
    public static string Normalize(string name)
    {
        name = name.Replace('/', '.').Replace('+', '.');
        var sb = new System.Text.StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] == '`') { while (i + 1 < name.Length && char.IsDigit(name[i + 1])) i++; continue; }
            sb.Append(name[i]);
        }
        return sb.ToString();
    }

    public List<TypeDefinition> Lookup(string name)
    {
        name = Normalize(name);
        if (_byFull.TryGetValue(name, out var l)) return l;
        if (!name.Contains('.') && _byShort.TryGetValue(name, out l)) return l;
        // "Outer.Inner" without namespace
        var hits = _byFull.Where(kv => kv.Key.EndsWith("." + name, StringComparison.Ordinal)).SelectMany(kv => kv.Value).ToList();
        return hits;
    }

    /// <summary>
    /// Splits "Ns.Type.Member.Sub" into the longest prefix that names exactly one type and the remaining segments.
    /// Returns null when no prefix is a type.
    /// </summary>
    public (TypeDefinition Type, string[] Tail)? SplitTypePrefix(string[] segments)
    {
        for (int k = segments.Length; k >= 1; k--)
        {
            var hits = Lookup(string.Join('.', segments[..k]));
            if (hits.Count == 1) return (hits[0], segments[k..]);
            if (hits.Count > 1)
                throw new SpecException($"'{string.Join('.', segments[..k])}' is ambiguous: {string.Join(", ", hits.Select(h => h.FullName + " [" + h.Module.Assembly.Name.Name + "]"))}");
        }
        return null;
    }

    public bool IsTarget(ModuleDefinition m) => _targets.Contains(m);
}
