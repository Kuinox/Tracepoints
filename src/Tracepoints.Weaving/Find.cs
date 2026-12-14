using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Tracepoints;

/// <summary>tp find: search fields, properties and methods to point a spec at.</summary>
public static class Find
{
    public static int Run(string appDirOrDll, string pattern, IReadOnlyList<string> assemblies, TextWriter log)
    {
        string dir = appDirOrDll;
        var targets = assemblies.ToList();
        if (File.Exists(appDirOrDll))
        {
            dir = Path.GetDirectoryName(Path.GetFullPath(appDirOrDll))!;
            targets.Add(Path.GetFileNameWithoutExtension(appDirOrDll));
        }
        if (targets.Count == 0)
        {
            // Every assembly that is not part of the framework / a package with a well-known prefix.
            targets = Directory.EnumerateFiles(dir, "*.dll").Select(Path.GetFileNameWithoutExtension)
                .Where(n => n != null && !n.StartsWith("System.") && !n.StartsWith("Microsoft.") && n != "Tracepoints.Runtime").ToList()!;
        }
        using var ws = Workspace.Open(dir, targets);

        // Count writes per field once.
        var writes = new Dictionary<FieldDefinition, (int Stores, int Addr)>();
        foreach (var m in ws.Targets.SelectMany(m => m.GetTypes()).SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (var ins in m.Body.Instructions)
            {
                if (ins.Operand is not FieldReference fr) continue;
                var code = ins.OpCode.Code;
                if (code is not (Code.Stfld or Code.Stsfld or Code.Ldflda or Code.Ldsflda)) continue;
                FieldDefinition? fd;
                try { fd = fr.Resolve(); } catch { continue; }
                if (fd == null) continue;
                writes.TryGetValue(fd, out var c);
                writes[fd] = code is Code.Stfld or Code.Stsfld ? (c.Stores + 1, c.Addr) : (c.Stores, c.Addr + 1);
            }

        int shown = 0;
        bool Match(string s) => s.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        foreach (var module in ws.Targets)
            foreach (var t in module.GetTypes())
            {
                if (t.Name.StartsWith('<')) continue;
                string typeName = TypeIndex.Normalize(t.FullName);
                bool typeHit = Match(typeName);
                var lines = new List<string>();
                foreach (var f in t.Fields)
                {
                    if (!(typeHit || Match(f.Name))) continue;
                    var prop = f.Name.StartsWith('<') && f.Name.EndsWith(">k__BackingField") ? f.Name[1..f.Name.IndexOf('>')] : null;
                    if (f.Name.StartsWith('<') && prop == null) continue;
                    writes.TryGetValue(f, out var w);
                    string name = prop != null ? $"{prop} (auto-property)" : f.Name;
                    string extra = f.HasConstant ? "const" : $"{w.Stores} write site(s){(w.Addr > 0 ? $", {w.Addr} by-ref" : "")}";
                    lines.Add($"    field  {(f.IsStatic ? "static " : "")}{ShortType(f.FieldType)} {name}   [{extra}]   -> field: {typeName}.{prop ?? f.Name}");
                }
                foreach (var p in t.Properties)
                {
                    if (!(typeHit || Match(p.Name))) continue;
                    if (t.Fields.Any(f => f.Name == $"<{p.Name}>k__BackingField")) continue;
                    lines.Add($"    prop   {ShortType(p.PropertyType)} {p.Name} {{{(p.GetMethod != null ? " get;" : "")}{(p.SetMethod != null ? " set;" : "")} }}");
                }
                foreach (var m in t.Methods)
                {
                    if (m.IsGetter || m.IsSetter || m.Name.StartsWith('<')) continue;
                    var locals = m.HasBody && module.HasSymbols ? LocalWrites.Names(m).ToArray() : [];
                    if (!(typeHit || Match(m.Name) || Match($"{typeName}.{m.Name}") || locals.Any(Match))) continue;
                    int overloads = t.Methods.Count(o => o.Name == m.Name);
                    string sig = Binder.Signature(m);
                    string target = overloads > 1 ? $"{typeName}.{m.Name}({string.Join(", ", m.Parameters.Select(p => TypeIndex.Normalize(p.ParameterType.Name)))})" : $"{typeName}.{m.Name}";
                    lines.Add($"    method {ShortType(m.ReturnType)} {sig}   -> method: {target}");
                    if (locals.Length != 0) lines.Add($"           locals: {string.Join(", ", locals)}");
                }
                if (lines.Count == 0) continue;
                log.WriteLine($"{typeName}  [{module.Assembly.Name.Name}]");
                foreach (var l in lines) log.WriteLine(l);
                shown++;
            }
        if (shown == 0) log.WriteLine($"nothing matches '{pattern}' in {string.Join(", ", ws.Targets.Select(m => m.Assembly.Name.Name))}");
        return 0;
    }

    /// <summary>tp il: prints the IL of methods matching Type.Method (to see what weaving did).</summary>
    public static int Il(string dll, string target, TextWriter log)
    {
        using var module = ModuleDefinition.ReadModule(dll);
        var segs = target.Split('.');
        string method = segs[^1], type = string.Join('.', segs[..^1]);
        var hits = module.GetTypes()
            .Where(t => TypeIndex.Normalize(t.FullName) == type || TypeIndex.Normalize(t.FullName).EndsWith("." + type) || t.Name == type)
            .SelectMany(t => t.Methods).Where(m => m.Name == method && m.HasBody).ToList();
        if (hits.Count == 0) { log.WriteLine($"no method {target} with a body in {dll}"); return 1; }
        foreach (var m in hits)
        {
            log.WriteLine($"{m.FullName}  (locals: {m.Body.Variables.Count})");
            foreach (var ins in m.Body.Instructions)
            {
                string operand = ins.Operand switch
                {
                    Instruction i => $"IL_{i.Offset:x4}",
                    MethodReference mr => $"{mr.DeclaringType.Name}::{mr.Name}",
                    FieldReference fr => $"{fr.DeclaringType.Name}::{fr.Name}",
                    VariableDefinition v => $"V_{v.Index}",
                    ParameterDefinition p => p.Name,
                    string s => s.Length > 40 ? $"\"{s[..37]}...\"" : $"\"{s}\"",
                    null => "",
                    var o => o.ToString() ?? "",
                };
                log.WriteLine($"  IL_{ins.Offset:x4}: {ins.OpCode.Name,-12} {operand}");
            }
        }
        return 0;
    }

    private static string ShortType(TypeReference t) => t switch
    {
        GenericInstanceType g => $"{TypeIndex.Normalize(g.ElementType.Name)}<{string.Join(", ", g.GenericArguments.Select(ShortType))}>",
        _ => TypeIndex.Normalize(t.Name),
    };
}
