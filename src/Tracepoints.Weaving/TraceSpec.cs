using YamlDotNet.RepresentationModel;

namespace Tracepoints;

public sealed class SpecException(string message) : Exception(message);

public enum TraceKind
{
    /// <summary>Every store to a field (or auto-property backing field).</summary>
    FieldWrite,
    /// <summary>Every call of a method, on entry.</summary>
    MethodEnter,
    /// <summary>Every return of a method.</summary>
    MethodExit,
    LocalWrite,
}

/// <summary>A named capture: column name + path, e.g. ("name", "body.Name").</summary>
public readonly record struct Capture(string Name, string Path)
{
    public static implicit operator Capture((string Name, string Path) t) => new(t.Name, t.Path);
}

/// <summary>One thing to trace. Its records go to the output named <see cref="Name"/>.</summary>
public sealed class Trace
{
    public required string Name { get; init; }
    public required TraceKind Kind { get; init; }
    /// <summary>"Type.field", "Type.Method" or "Type.Method(ParamType, ...)". Namespace optional when unambiguous.</summary>
    public required string Target { get; init; }
    public string? Local { get; init; }
    public List<Capture> Captures { get; init; } = new();
    /// <summary>Where it was declared (file:line), for error messages.</summary>
    public string? Source { get; init; }

    public string Describe() => Kind switch
    {
        TraceKind.FieldWrite => $"write {Target}",
        TraceKind.LocalWrite => $"write {Target} local {Local}",
        TraceKind.MethodEnter => $"enter {Target}",
        _ => $"exit {Target}",
    };
}

/// <summary>
/// What to trace in one build of a program. Built in code or loaded from YAML. Nothing in it is
/// compiled against the target: names are resolved when the spec is applied to a given assembly.
/// </summary>
public sealed class TraceSpec
{
    /// <summary>Assemblies to rewrite (names without .dll). Fields and methods must live in them.</summary>
    public List<string> Assemblies { get; } = new();
    /// <summary>Static paths captured with every record (e.g. a simulation clock).</summary>
    public List<Capture> Context { get; } = new();
    public List<Trace> Traces { get; } = new();

    public TraceSpec(params string[] assemblies) => Assemblies.AddRange(assemblies);

    public TraceSpec WithContext(string name, string path) { Context.Add(new(name, path)); return this; }

    public TraceSpec OnFieldWrite(string name, string field, params Capture[] captures) => Add(name, TraceKind.FieldWrite, field, captures);
    public TraceSpec OnEnter(string name, string method, params Capture[] captures) => Add(name, TraceKind.MethodEnter, method, captures);
    public TraceSpec OnExit(string name, string method, params Capture[] captures) => Add(name, TraceKind.MethodExit, method, captures);

    public TraceSpec OnLocalWrite(string name, string method, string local, params Capture[] captures) => Add(name, TraceKind.LocalWrite, method, captures, local);

    private TraceSpec Add(string name, TraceKind kind, string target, Capture[] captures, string? local = null)
    {
        Traces.Add(new Trace { Name = name, Kind = kind, Target = target, Local = local, Captures = captures.ToList() });
        return this;
    }

    /// <summary>Checks names are unique and well formed; binding against an assembly checks the rest.</summary>
    public void Validate()
    {
        if (Assemblies.Count == 0) throw new SpecException("no assembly to rewrite");
        if (Traces.Count == 0) throw new SpecException("no traces: specify a field or method under traces");
        foreach (var c in Context.Concat(Traces.SelectMany(t => t.Captures)))
        {
            if (string.IsNullOrWhiteSpace(c.Name) || c.Name is "seq" or "thread" || c.Name.StartsWith("tp.", StringComparison.Ordinal))
                throw new SpecException($"invalid capture name '{c.Name}': use a nonempty name other than seq, thread or tp.*");
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in Traces.Select(t => (Name: t.Name, Source: t.Source)).Concat(Context.Select(c => (Name: c.Name, Source: (string?)"context"))))
        {
            if (string.IsNullOrWhiteSpace(n.Name) || n.Name is "." or ".." || n.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || n.Name.Contains('\\'))
                throw new SpecException($"{n.Source}: '{n.Name}' is not a valid name");
            if (!names.Add(n.Name)) throw new SpecException($"{n.Source}: duplicate name '{n.Name}'");
        }
        foreach (var t in Traces)
        {
            if (t.Kind == TraceKind.LocalWrite ? string.IsNullOrWhiteSpace(t.Local) : t.Local != null)
                throw new SpecException($"{t.Name}: local writes require a method and a nonempty local name");
            var dup = t.Captures.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) throw new SpecException($"{t.Source ?? t.Name}: capture '{dup.Key}' used twice");
        }
    }

    // ---- YAML ---------------------------------------------------------------------------------
    //
    // assembly: Simulation            # or a list
    // context:
    //   time: SimClock.Now
    // traces:
    //   body_x:
    //     field: Body._x
    //     capture: { body: Name }
    //   collision:
    //     method: World.OnCollision   # optionally World.OnCollision(Body, Body, double)
    //     capture: [a.Name, b.Name, impulse]
    //   energy:
    //     method: World.Step
    //     at: exit                    # enter (default) | exit
    //     capture: { total: return }

    public static TraceSpec Load(string path)
    {
        try { return Parse(File.ReadAllText(path), path); }
        catch (FileNotFoundException) { throw new SpecException($"{path}: not found"); }
    }

    public static TraceSpec Parse(string yaml, string source = "spec")
    {
        var stream = new YamlStream();
        try { stream.Load(new StringReader(yaml)); }
        catch (YamlDotNet.Core.YamlException e) { throw new SpecException($"{source}: {e.Message}"); }
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new SpecException($"{source}: expected a mapping at the top level");

        var spec = new TraceSpec();
        foreach (var (k, v) in root.Children)
        {
            switch (Scalar(k, source))
            {
                case "assembly":
                case "assemblies":
                    if (v is YamlSequenceNode seq) spec.Assemblies.AddRange(seq.Select(n => StripExt(Scalar(n, source))));
                    else spec.Assemblies.Add(StripExt(Scalar(v, source)));
                    break;
                case "context":
                    if (v is not YamlMappingNode cm) throw Err(source, v, "context: expected name: Type.StaticMember entries");
                    foreach (var (ck, cv) in cm.Children) spec.Context.Add(new(Scalar(ck, source), Scalar(cv, source)));
                    break;
                case "traces":
                    if (v is not YamlMappingNode tm) throw Err(source, v, "traces: expected name: { field: ... | method: ... } entries");
                    foreach (var (tk, tv) in tm.Children) spec.Traces.Add(ParseTrace(Scalar(tk, source), tv, source));
                    break;
                default:
                    throw Err(source, k, $"unknown key '{Scalar(k, source)}' (expected assembly, context, traces)");
            }
        }
        spec.Validate();
        return spec;
    }

    private static Trace ParseTrace(string name, YamlNode node, string source)
    {
        if (node is not YamlMappingNode map) throw Err(source, node, $"{name}: expected a mapping with field: or method:");
        string? field = null, method = null, at = null, local = null;
        YamlNode? capture = null;
        foreach (var (k, v) in map.Children)
        {
            switch (Scalar(k, source))
            {
                case "field": field = Scalar(v, source); break;
                case "method": method = Scalar(v, source); break;
                case "at": at = Scalar(v, source); break;
                case "local": local = Scalar(v, source); break;
                case "capture": capture = v; break;
                default: throw Err(source, k, $"unknown key '{Scalar(k, source)}' (expected field, method, local, at, capture)");
            }
        }
        if ((field == null) == (method == null)) throw Err(source, node, $"{name}: needs exactly one of field: or method:");
        if (local != null && (method == null || at != null)) throw Err(source, node, $"{name}: local: requires method: without at:");
        if (field != null && at != null) throw Err(source, node, $"{name}: at: only applies to method:");
        if (at is not (null or "enter" or "exit")) throw Err(source, node, $"{name}: at: must be enter or exit");

        var captures = new List<Capture>();
        switch (capture)
        {
            case YamlMappingNode cm:
                foreach (var (ck, cv) in cm.Children) captures.Add(new(Scalar(ck, source), Scalar(cv, source)));
                break;
            case YamlSequenceNode cs:
                foreach (var item in cs) captures.Add(Auto(Scalar(item, source)));
                break;
            case YamlScalarNode one:
                captures.Add(Auto(one.Value ?? ""));
                break;
        }
        return new Trace
        {
            Name = name,
            Local = local,
            Kind = field != null ? TraceKind.FieldWrite : local != null ? TraceKind.LocalWrite : at == "exit" ? TraceKind.MethodExit : TraceKind.MethodEnter,
            Target = (field ?? method)!,
            Captures = captures,
            Source = $"{source}:{node.Start.Line}",
        };
    }

    /// <summary>A capture listed without a name is named after its last segment: "a.Name" -> "Name".</summary>
    private static Capture Auto(string path) => new(path.Trim().TrimEnd(')', '(').Split('.')[^1], path);

    private static string StripExt(string s) =>
        s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;

    private static string Scalar(YamlNode n, string source) =>
        n is YamlScalarNode s ? s.Value ?? "" : throw Err(source, n, "expected a scalar");

    private static SpecException Err(string source, YamlNode n, string msg) => new($"{source}:{n.Start.Line}: {msg}");
}
