using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Tracepoints;

public sealed class BoundCapture
{
    public required string Name { get; init; }
    public required ExprPlan Plan { get; init; }
    public bool IsContext { get; init; }
}

/// <summary>One probe: a trace bound to one site (a field store, a method entry or a return).</summary>
public sealed class BoundPoint
{
    public int Id { get; set; }
    public required Trace Trace { get; init; }
    public required Site Site { get; init; }
    public required string SiteText { get; init; }
    public List<BoundCapture> Captures { get; } = new();
}

public enum Status { Ok, Warning, Error }

public sealed class TraceReport
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public string? Source { get; init; }
    public bool IsContext { get; init; }
    public Status Status { get; set; }
    public List<string> Messages { get; } = new();
    public int Sites { get; set; }
}

public sealed class BindResult
{
    public List<BoundPoint> Points { get; } = new();
    public List<TraceReport> Reports { get; } = new();
    public bool HasErrors => Reports.Any(r => r.Status == Status.Error);
}

/// <summary>Resolves a spec's names against the loaded assemblies: finds the sites and type-checks every capture.</summary>
public static class Binder
{
    public static BindResult Bind(TraceSpec spec, Workspace ws)
    {
        spec.Validate();
        var result = new BindResult();

        // Context: static paths captured with every record.
        var context = new List<(string Name, ExprPlan Plan)>();
        foreach (var c in spec.Context)
        {
            var report = new TraceReport { Name = c.Name, Description = c.Path, IsContext = true };
            result.Reports.Add(report);
            try { context.Add((c.Name, ExprCompiler.Compile(c.Path, null, ws))); }
            catch (ExprException e) { Fail(report, e.Message); }
        }

        foreach (var trace in spec.Traces)
        {
            var report = new TraceReport { Name = trace.Name, Description = trace.Describe(), Source = trace.Source };
            result.Reports.Add(report);
            List<Site> sites;
            try { sites = trace.Kind == TraceKind.FieldWrite ? FieldSites(trace, ws, report) : MethodSites(trace, ws); }
            catch (Exception e) when (e is SpecException or ExprException) { Fail(report, e.Message); continue; }

            report.Sites = sites.Count;
            if (sites.Count == 0 && report.Status != Status.Error)
            {
                report.Status = Status.Warning;
                report.Messages.Add("no write sites found: nothing will be recorded");
            }
            foreach (var site in sites)
            {
                var point = new BoundPoint { Trace = trace, Site = site, SiteText = site.Describe() };
                try
                {
                    if (site.Kind is SiteKind.FieldWrite or SiteKind.LocalWrite && !trace.Captures.Any(c => c.Name == "value"))
                        point.Captures.Add(new BoundCapture { Name = "value", Plan = ExprCompiler.Compile("value", site, ws) });
                    foreach (var (name, path) in trace.Captures)
                        point.Captures.Add(new BoundCapture { Name = name, Plan = ExprCompiler.Compile(path, site, ws) });
                    foreach (var (name, plan) in context)
                    {
                        if (point.Captures.Any(c => c.Name == name)) throw new ExprException($"capture '{name}' clashes with a context value");
                        point.Captures.Add(new BoundCapture { Name = name, Plan = plan, IsContext = true });
                    }
                    result.Points.Add(point);
                }
                catch (ExprException e) { Fail(report, $"{point.SiteText}: {e.Message}"); }
            }
        }

        // One trace = one table: every site must produce the same columns with the same storage.
        foreach (var group in result.Points.GroupBy(p => p.Trace))
        {
            string Shape(BoundPoint p) => string.Join(", ", p.Captures.Select(c => $"{c.Name}:{c.Plan.Storage.Kind}/{c.Plan.Storage.Store}"));
            var shapes = group.Select(Shape).Distinct().ToList();
            if (shapes.Count > 1)
                Fail(result.Reports.First(r => r.Name == group.Key.Name),
                    $"sites produce different column types, give the captures types that agree: {string.Join(" | ", shapes)}");
        }
        if (result.HasErrors) result.Points.RemoveAll(p => result.Reports.First(r => r.Name == p.Trace.Name).Status == Status.Error);
        for (int i = 0; i < result.Points.Count; i++) result.Points[i].Id = i;
        return result;
    }

    private static void Fail(TraceReport r, string msg) { r.Status = Status.Error; r.Messages.Add(msg); }

    // ---- fields -------------------------------------------------------------------------------

    private static List<Site> FieldSites(Trace rule, Workspace ws, TraceReport report)
    {
        var (type, member) = TypeAndMember(rule.Target, ws);
        var field = type.Fields.FirstOrDefault(f => f.Name == member);
        if (field == null)
        {
            var prop = type.Properties.FirstOrDefault(p => p.Name == member);
            if (prop != null)
            {
                field = type.Fields.FirstOrDefault(f => f.Name == $"<{member}>k__BackingField");
                if (field == null)
                {
                    if (prop.SetMethod == null) throw new SpecException($"{type.FullName}.{member} is a computed property without setter; target the fields it reads, or use method: with at: exit");
                    if (!prop.SetMethod.HasBody) throw new SpecException($"setter of {type.FullName}.{member} has no body");
                    report.Messages.Add($"{member} is a property with a hand-written setter: tracing calls to its setter");
                    return new List<Site> { new() { Kind = SiteKind.Enter, Method = prop.SetMethod } };
                }
            }
        }
        if (field == null)
            throw new SpecException($"no field or property '{member}' on {type.FullName}; fields: {string.Join(", ", type.Fields.Where(f => !f.Name.Contains('<')).Select(f => f.Name).Concat(type.Properties.Select(p => p.Name)).Distinct())}");
        if (field.HasConstant) throw new SpecException($"{field.Name} is a const: it is never written");

        var sites = new List<Site>();
        int addressTaken = 0;
        var addressSites = new List<string>();
        foreach (var module in ws.Targets)
            foreach (var t in module.GetTypes())
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.Operand is not FieldReference fr || fr.Name != field.Name || !Same(fr, field)) continue;
                        var code = ins.OpCode.Code;
                        if (code is Code.Stfld or Code.Stsfld)
                        {
                            var owner = fr.DeclaringType;
                            sites.Add(new Site
                            {
                                Kind = SiteKind.FieldWrite,
                                Method = m,
                                Instr = ins,
                                Field = fr,
                                StaticField = code == Code.Stsfld,
                                ValueType = ExprCompiler.Subst(fr.FieldType, owner),
                                OwnerType = ExprCompiler.IsValueType(owner) ? new ByReferenceType(owner) : owner,
                            });
                        }
                        else if (code is Code.Ldflda or Code.Ldsflda)
                        {
                            addressTaken++;
                            if (addressSites.Count < 3) addressSites.Add($"{m.DeclaringType.Name}::{m.Name} IL_{ins.Offset:x4}");
                        }
                    }
                }
        if (addressTaken > 0)
        {
            report.Status = Status.Warning;
            report.Messages.Add($"{addressTaken} place(s) take the field's address (ref, Interlocked, struct member writes) and are not traced: {string.Join(", ", addressSites)}{(addressTaken > 3 ? ", ..." : "")}");
        }
        return sites;
    }

    private static bool Same(FieldReference fr, FieldDefinition fd)
    {
        FieldDefinition? r;
        try { r = fr.Resolve(); } catch { return false; }
        return r == fd || (r != null && r.FullName == fd.FullName && r.Module.Assembly.Name.Name == fd.Module.Assembly.Name.Name);
    }

    // ---- methods ------------------------------------------------------------------------------

    private static List<Site> MethodSites(Trace rule, Workspace ws)
    {
        string target = rule.Target.Trim();
        string? sig = null;
        int paren = target.IndexOf('(');
        if (paren >= 0)
        {
            if (!target.EndsWith(')')) throw new SpecException($"bad method '{target}'");
            sig = target[(paren + 1)..^1];
            target = target[..paren].Trim();
        }
        var (type, name) = TypeAndMember(target, ws);
        if (name is "ctor" or "new") name = ".ctor";
        var candidates = type.Methods.Where(m => m.Name == name).ToList();
        if (candidates.Count == 0)
        {
            var prop = type.Properties.FirstOrDefault(p => p.Name == name);
            if (prop?.GetMethod != null && rule.Kind == TraceKind.MethodExit) candidates.Add(prop.GetMethod);
        }
        if (candidates.Count == 0)
            throw new SpecException($"no method '{name}' on {type.FullName}; methods: {string.Join(", ", type.Methods.Where(m => !m.IsGetter && !m.IsSetter).Select(m => m.Name).Distinct())}");
        if (sig != null)
        {
            var wanted = sig.Length == 0 ? Array.Empty<string>() : sig.Split(',').Select(s => s.Trim()).ToArray();
            candidates = candidates.Where(m => m.Parameters.Count == wanted.Length
                && m.Parameters.Select((p, i) => TypeMatches(p.ParameterType, wanted[i])).All(b => b)).ToList();
            if (candidates.Count == 0)
                throw new SpecException($"no overload {name}({sig}); overloads: {string.Join("; ", type.Methods.Where(m => m.Name == name).Select(Signature))}");
        }
        if (candidates.Count > 1)
            throw new SpecException($"{name} has {candidates.Count} overloads, pick one with a signature: {string.Join("; ", candidates.Select(Signature))}");
        var method = candidates[0];
        if (!method.HasBody) throw new SpecException($"{Signature(method)} has no body (abstract, extern or interface): target an implementation");
        if (!ws.Types.IsTarget(method.Module)) throw new SpecException($"{type.FullName} is in {method.Module.Assembly.Name.Name}, which is not listed in assembly:");

        if (rule.Kind == TraceKind.LocalWrite) return LocalWrites.Bind(method, rule.Local!);
        return new List<Site>
        {
            new()
            {
                Kind = rule.Kind == TraceKind.MethodExit ? SiteKind.Exit : SiteKind.Enter,
                Method = method,
                ValueType = method.ReturnType,
            },
        };
    }

    public static string Signature(MethodDefinition m) =>
        $"{m.Name}({string.Join(", ", m.Parameters.Select(p => ShortName(p.ParameterType) + " " + p.Name))})";

    private static string ShortName(TypeReference t) => TypeIndex.Normalize(t.Name);

    private static bool TypeMatches(TypeReference t, string wanted)
    {
        wanted = wanted.Replace(" ", "");
        string w = wanted.StartsWith("ref", StringComparison.Ordinal) ? wanted[3..] : wanted.StartsWith("out", StringComparison.Ordinal) || wanted.StartsWith("in", StringComparison.Ordinal) ? wanted[(wanted.StartsWith("in") ? 2 : 3)..] : wanted;
        var tt = t is ByReferenceType br ? br.ElementType : t;
        string full = TypeIndex.Normalize(tt.FullName), shortName = TypeIndex.Normalize(tt.Name);
        string alias = full switch
        {
            "System.Int32" => "int", "System.Int64" => "long", "System.Double" => "double", "System.Single" => "float",
            "System.Decimal" => "decimal", "System.String" => "string", "System.Boolean" => "bool", "System.Object" => "object",
            "System.Byte" => "byte", "System.Int16" => "short", "System.UInt32" => "uint", "System.UInt64" => "ulong", "System.Char" => "char",
            _ => "",
        };
        return w == full || w == shortName || w == alias || TypeIndex.Normalize(w) == shortName;
    }

    private static (TypeDefinition Type, string Member) TypeAndMember(string target, Workspace ws)
    {
        var segs = target.Split('.', StringSplitOptions.TrimEntries);
        if (segs.Length < 2) throw new SpecException($"'{target}': expected Type.Member (namespace optional when the type name is unique)");
        var split = ws.Types.SplitTypePrefix(segs[..^1]);
        if (split is not { } sp || sp.Tail.Length != 0)
            throw new SpecException($"type '{string.Join('.', segs[..^1])}' not found");
        return (sp.Type, segs[^1]);
    }
}
