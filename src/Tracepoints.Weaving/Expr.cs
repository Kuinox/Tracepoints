using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Tracepoints;

public enum SiteKind { FieldWrite, Enter, Exit, LocalWrite }

/// <summary>A place in a method where probes are inserted.</summary>
public sealed class Site
{
    public required SiteKind Kind { get; init; }
    public required MethodDefinition Method { get; init; }
    /// <summary>The original field or local store.</summary>
    public Instruction? Instr { get; init; }
    public FieldReference? Field { get; init; }
    public bool StaticField { get; init; }
    /// <summary>Type of the written value (field writes) or of the return value (exit).</summary>
    public TypeReference? ValueType { get; init; }
    /// <summary>Stack type of the object whose field is written (a byref for structs).</summary>
    public TypeReference? OwnerType { get; init; }

    public string Describe() => Kind switch
    {
        SiteKind.FieldWrite or SiteKind.LocalWrite => $"{Method.DeclaringType.Name}::{Method.Name} IL_{Instr!.Offset:x4}",
        SiteKind.Enter => $"{Method.DeclaringType.Name}::{Method.Name} enter",
        _ => $"{Method.DeclaringType.Name}::{Method.Name} exit",
    };

    /// <summary>Key used to group probes inserted at the same place.</summary>
    public object Key => Instr != null ? Instr : (Method, Kind);
}

public enum RootKind { Value, Owner, This, Return, Arg, Static }

public sealed class Step
{
    public required MemberReference Member { get; init; }   // FieldReference or MethodReference (not imported yet)
    public required bool IsField { get; init; }
    public required bool IsStatic { get; init; }
    public required TypeReference ResultType { get; init; }
    /// <summary>Type the member is looked up on, as it is on the stack (without byref).</summary>
    public TypeReference? ReceiverType { get; init; }
    public bool ReceiverIsValueType { get; init; }
    /// <summary>Null-check the receiver before this step.</summary>
    public bool Guard { get; init; }
    public bool Virtual { get; init; }
}

public enum StoreKind { Bool, I4, I8, R8, Dec, DateTime, TimeSpan, Str }
public enum Conversion { None, ConvU8, ConvR8, Box, Stringify }

/// <summary>How a captured value is stored in the trace.</summary>
public sealed class Storage
{
    public required StoreKind Store { get; init; }
    /// <summary>Display kind written in the schema: i32, u64, f64, decimal, string, enum, text...</summary>
    public required string Kind { get; init; }
    public Conversion Conv { get; init; }
    public TypeReference? BoxType { get; init; }
    public Dictionary<long, string>? EnumNames { get; init; }
    public bool EnumFlags { get; init; }
    public string? ClrType { get; init; }
}

public sealed class ExprPlan
{
    public required string Text { get; init; }
    public RootKind Root { get; set; }
    public ParameterDefinition? Param { get; set; }
    public List<Step> Steps { get; } = new();
    public TypeReference ResultType { get; set; } = null!;
    public bool NeedsNullLabel { get; set; }
    public Storage Storage { get; set; } = null!;
    public HashSet<AssemblyDefinition> Accessed { get; } = new();
}

public sealed class ExprException(string message) : Exception(message);

public static class ExprCompiler
{
    private readonly record struct Seg(string Name, bool IsCall);

    private static List<Seg> Parse(string text)
    {
        var segs = new List<Seg>();
        foreach (var raw in text.Split('.'))
        {
            var s = raw.Trim();
            bool call = s.EndsWith("()", StringComparison.Ordinal);
            if (call) s = s[..^2].Trim();
            if (s.Length == 0 || s.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '[' or ']'))
                throw new ExprException($"cannot parse '{text}' (expected a.b.c, optionally ending members with ())");
            segs.Add(new Seg(s, call));
        }
        return segs;
    }

    /// <summary>Compiles a capture path. <paramref name="site"/> is null for context expressions, which must be static.</summary>
    public static ExprPlan Compile(string text, Site? site, Workspace ws)
    {
        var segs = Parse(text);
        var plan = new ExprPlan { Text = text };
        int i = 0;
        TypeReference? cur = null;
        bool mayBeNull = false;
        TypeDefinition? staticType = null;
        bool resolved = false;

        if (site != null && !segs[0].IsCall)
        {
            string first = segs[0].Name;
            if (first == "value" && site.Kind is SiteKind.FieldWrite or SiteKind.LocalWrite)
            {
                plan.Root = RootKind.Value; cur = site.ValueType!; mayBeNull = !IsValueType(cur); resolved = true;
            }
            else if (first == "return")
            {
                if (site.Kind != SiteKind.Exit) throw new ExprException("'return' is only available with at: exit");
                if (site.Method.ReturnType.MetadataType == MetadataType.Void) throw new ExprException($"{site.Method.Name} returns void");
                plan.Root = RootKind.Return; cur = site.ValueType!; mayBeNull = !IsValueType(cur); resolved = true;
            }
            else if (first == "this")
            {
                if (site.Kind == SiteKind.FieldWrite && !site.StaticField) { plan.Root = RootKind.Owner; cur = site.OwnerType!; }
                else if (site.Method.HasThis) { plan.Root = RootKind.This; cur = ThisType(site.Method); }
                else throw new ExprException($"'this' is not available: {site.Method.Name} is static");
                resolved = true;
            }
            else if (site.Method.Parameters.FirstOrDefault(p => p.Name == first) is { } param)
            {
                plan.Root = RootKind.Arg; plan.Param = param; cur = param.ParameterType;
                mayBeNull = cur is not ByReferenceType && !IsValueType(cur); resolved = true;
            }
            if (resolved) i = 1;
        }

        if (!resolved)
        {
            (TypeDefinition Type, string[] Tail)? split = null;
            try { split = ws.Types.SplitTypePrefix(segs.Select(s => s.Name).ToArray()); }
            catch (SpecException) when (site != null) { } // ambiguous type name: maybe an implicit 'this' member
            catch (SpecException e) { throw new ExprException(e.Message); }
            // A type prefix wins only if its first member exists as a static, so "Owner.Name" still
            // means this.Owner.Name when Owner is also a type name.
            if (split is { } sp && sp.Tail.Length > 0
                && (site == null || Lookup(sp.Type, sp.Tail[0], true, segs[segs.Count - sp.Tail.Length].IsCall) != null))
            {
                plan.Root = RootKind.Static; staticType = sp.Type; i = segs.Count - sp.Tail.Length; resolved = true;
            }
            else if (site != null && site.Kind == SiteKind.FieldWrite && !site.StaticField)
            {
                plan.Root = RootKind.Owner; cur = site.OwnerType!; resolved = true; // implicit owner member: "Name" == "this.Name"
            }
            else if (site != null && site.Method.HasThis)
            {
                plan.Root = RootKind.This; cur = ThisType(site.Method); resolved = true;
            }
            else
            {
                string avail = site == null ? "context expressions must start with a type name (static member)"
                    : "available: " + string.Join(", ", Available(site));
                throw new ExprException($"unknown name '{segs[0].Name}'; {avail}");
            }
        }

        if (i == segs.Count && plan.Root == RootKind.Static)
            throw new ExprException($"'{text}' names a type, not a value");

        for (; i < segs.Count; i++)
        {
            var seg = segs[i];
            bool isStatic = staticType != null;
            TypeReference receiver = isStatic ? staticType! : Strip(cur!);
            if (receiver is GenericParameter)
                throw new ExprException($"cannot access '{seg.Name}' on generic parameter type {receiver.Name}");
            var hit = Lookup(receiver, seg.Name, isStatic, seg.IsCall)
                ?? throw new ExprException($"no {(isStatic ? "static " : "")}{(seg.IsCall ? "parameterless method" : "field or property")} '{seg.Name}' on {receiver.FullName}; members: {Members(receiver, isStatic)}");
            bool recvValue = !isStatic && IsValueType(receiver);
            bool guard = !isStatic && !recvValue && mayBeNull && cur is not ByReferenceType;
            if (guard) plan.NeedsNullLabel = true;
            plan.Steps.Add(new Step
            {
                Member = hit.Member,
                IsField = hit.IsField,
                IsStatic = isStatic,
                ResultType = hit.Result,
                ReceiverType = receiver,
                ReceiverIsValueType = recvValue,
                Guard = guard,
                Virtual = hit.Virtual,
            });
            plan.Accessed.Add(hit.Owner.DeclaringType.Module.Assembly);
            cur = hit.Result;
            mayBeNull = !IsValueType(cur);
            staticType = null;
        }

        plan.ResultType = cur is ByReferenceType br ? br.ElementType : cur!;
        if (plan.Root == RootKind.Arg && plan.Steps.Count == 0 && cur is ByReferenceType) plan.ResultType = ((ByReferenceType)cur).ElementType;
        plan.Storage = Classify(plan.ResultType);
        return plan;
    }

    private static IEnumerable<string> Available(Site site)
    {
        if (site.Kind == SiteKind.FieldWrite) yield return "value";
        if (site.Kind == SiteKind.Exit && site.Method.ReturnType.MetadataType != MetadataType.Void) yield return "return";
        if ((site.Kind == SiteKind.FieldWrite && !site.StaticField) || site.Method.HasThis) yield return "this";
        foreach (var p in site.Method.Parameters) yield return p.Name;
        yield return "Type.StaticMember";
    }

    public static TypeReference ThisType(MethodDefinition m)
    {
        TypeReference t = m.DeclaringType;
        if (m.DeclaringType.HasGenericParameters)
        {
            var git = new GenericInstanceType(m.DeclaringType);
            foreach (var gp in m.DeclaringType.GenericParameters) git.GenericArguments.Add(gp);
            t = git;
        }
        return m.DeclaringType.IsValueType ? new ByReferenceType(t) : t;
    }

    private static TypeReference Strip(TypeReference t) => t is ByReferenceType br ? br.ElementType : t;

    public static bool IsValueType(TypeReference t)
    {
        if (t is ByReferenceType || t is PointerType) return false;
        if (t is GenericParameter) return false;
        if (t is ArrayType) return false;
        var elem = t is GenericInstanceType g ? g.ElementType : t;
        try { return elem.Resolve()?.IsValueType ?? t.IsValueType; } catch { return t.IsValueType; }
    }

    private sealed record Hit(MemberReference Member, bool IsField, TypeReference Result, IMemberDefinition Owner, bool Virtual);

    /// <summary>Finds a field, property getter or parameterless method on <paramref name="type"/> or its base types / interfaces.</summary>
    private static Hit? Lookup(TypeReference type, string name, bool isStatic, bool isCall)
    {
        var queue = new Queue<TypeReference>();
        queue.Enqueue(type);
        var seen = new HashSet<string>();
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!seen.Add(cur.FullName)) continue;
            TypeDefinition? td;
            try { td = cur.Resolve(); } catch { td = null; }
            if (td == null) throw new ExprException($"cannot load type {cur.FullName} (is its assembly in the app folder?)");

            if (!isCall)
            {
                var f = td.Fields.FirstOrDefault(f => f.Name == name && f.IsStatic == isStatic);
                if (f != null)
                {
                    FieldReference fr = cur is GenericInstanceType ? new FieldReference(f.Name, f.FieldType, cur) : f;
                    return new Hit(fr, true, Subst(f.FieldType, cur), f, false);
                }
                var p = td.Properties.FirstOrDefault(p => p.Name == name && !p.HasParameters && p.GetMethod != null && p.GetMethod.IsStatic == isStatic);
                if (p != null) return MethodHit(p.GetMethod, cur);
            }
            else
            {
                var m = td.Methods.FirstOrDefault(m => m.Name == name && !m.HasParameters && !m.HasGenericParameters && m.IsStatic == isStatic && m.ReturnType.MetadataType != MetadataType.Void);
                if (m != null) return MethodHit(m, cur);
            }
            if (td.BaseType != null) queue.Enqueue(Subst(td.BaseType, cur));
            if (td.IsInterface || isCall)
                foreach (var it in td.Interfaces) queue.Enqueue(Subst(it.InterfaceType, cur));
        }
        return null;
    }

    private static Hit MethodHit(MethodDefinition m, TypeReference declaring)
    {
        MethodReference mr = m;
        if (declaring is GenericInstanceType)
        {
            mr = new MethodReference(m.Name, m.ReturnType, declaring) { HasThis = m.HasThis, ExplicitThis = m.ExplicitThis, CallingConvention = m.CallingConvention };
        }
        return new Hit(mr, false, Subst(m.ReturnType, declaring), m, m.IsVirtual);
    }

    /// <summary>Replaces the declaring type's generic parameters in <paramref name="t"/> by the arguments of <paramref name="context"/>.</summary>
    public static TypeReference Subst(TypeReference t, TypeReference context)
    {
        if (context is not GenericInstanceType git) return t;
        switch (t)
        {
            case GenericParameter gp when gp.Type == GenericParameterType.Type && gp.Position < git.GenericArguments.Count:
                return git.GenericArguments[gp.Position];
            case GenericInstanceType g:
                var n = new GenericInstanceType(g.ElementType);
                foreach (var a in g.GenericArguments) n.GenericArguments.Add(Subst(a, context));
                return n;
            case ArrayType a:
                return new ArrayType(Subst(a.ElementType, context), a.Rank);
            case ByReferenceType b:
                return new ByReferenceType(Subst(b.ElementType, context));
            default:
                return t;
        }
    }

    private static string Members(TypeReference type, bool isStatic)
    {
        try
        {
            var td = type.Resolve();
            var names = td.Fields.Where(f => f.IsStatic == isStatic && !f.Name.Contains('<')).Select(f => f.Name)
                .Concat(td.Properties.Where(p => p.GetMethod != null && p.GetMethod.IsStatic == isStatic).Select(p => p.Name))
                .Distinct().Take(30).ToList();
            return names.Count == 0 ? "(none)" : string.Join(", ", names);
        }
        catch { return "?"; }
    }

    public static Storage Classify(TypeReference t)
    {
        if (t is GenericParameter) return new Storage { Store = StoreKind.Str, Kind = "text", Conv = Conversion.Box, BoxType = t, ClrType = t.Name };
        if (t is PointerType || t is ByReferenceType || t.IsFunctionPointer) throw new ExprException($"cannot capture a value of type {t.FullName}");
        switch (t.FullName)
        {
            case "System.Boolean": return S(StoreKind.Bool, "bool");
            case "System.Byte": return S(StoreKind.I4, "u8");
            case "System.SByte": return S(StoreKind.I4, "i8");
            case "System.Int16": return S(StoreKind.I4, "i16");
            case "System.UInt16": return S(StoreKind.I4, "u16");
            case "System.Char": return S(StoreKind.I4, "char");
            case "System.Int32": return S(StoreKind.I4, "i32");
            case "System.UInt32": return S(StoreKind.I8, "u32", Conversion.ConvU8);
            case "System.Int64": return S(StoreKind.I8, "i64");
            case "System.UInt64": return S(StoreKind.I8, "u64");
            case "System.Single": return S(StoreKind.R8, "f32", Conversion.ConvR8);
            case "System.Double": return S(StoreKind.R8, "f64");
            case "System.Decimal": return S(StoreKind.Dec, "decimal");
            case "System.DateTime": return S(StoreKind.DateTime, "datetime");
            case "System.TimeSpan": return S(StoreKind.TimeSpan, "timespan");
            case "System.String": return S(StoreKind.Str, "string");
        }
        TypeDefinition? td = null;
        try { td = (t is GenericInstanceType g ? g.ElementType : t).Resolve(); } catch { }
        if (td is { IsEnum: true })
        {
            var underlying = td.Fields.First(f => !f.IsStatic).FieldType;
            var u = Classify(underlying);
            var names = new Dictionary<long, string>();
            foreach (var f in td.Fields.Where(f => f.IsStatic && f.HasConstant))
                names.TryAdd(Convert.ToInt64(f.Constant), f.Name);
            return new Storage
            {
                Store = u.Store, Kind = "enum", Conv = u.Conv, EnumNames = names, ClrType = t.FullName,
                EnumFlags = td.CustomAttributes.Any(a => a.AttributeType.FullName == "System.FlagsAttribute"),
            };
        }
        bool valueType = td?.IsValueType ?? t.IsValueType;
        return new Storage { Store = StoreKind.Str, Kind = "text", Conv = valueType ? Conversion.Box : Conversion.Stringify, BoxType = valueType ? t : null, ClrType = t.FullName };

        Storage S(StoreKind k, string kind, Conversion c = Conversion.None) => new() { Store = k, Kind = kind, Conv = c, ClrType = t.FullName };
    }
}
