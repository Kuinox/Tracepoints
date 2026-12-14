using System.Text.Json;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Tracepoints;

/// <summary>References to Tracepoints.Runtime, imported into one target module.</summary>
internal sealed class RuntimeRefs
{
    public readonly ModuleDefinition M;
    public readonly MethodReference Begin, End, WriteNull, Stringify, Init;
    private readonly Dictionary<StoreKind, MethodReference> _writers = new();
    private readonly Dictionary<StoreKind, TypeReference> _locals = new();

    public RuntimeRefs(ModuleDefinition module, ModuleDefinition runtime)
    {
        M = module;
        var probe = runtime.GetType("Tracepoints.Runtime.Probe");
        MethodReference Get(string name) => module.ImportReference(probe.Methods.Single(m => m.Name == name));
        Begin = Get("Begin"); End = Get("End"); WriteNull = Get("WriteNull"); Stringify = Get("Stringify"); Init = Get("Init");
        (StoreKind, string)[] writers =
        {
            (StoreKind.Bool, "WriteBool"), (StoreKind.I4, "WriteI4"), (StoreKind.I8, "WriteI8"), (StoreKind.R8, "WriteR8"),
            (StoreKind.Dec, "WriteDecimal"), (StoreKind.DateTime, "WriteDateTime"), (StoreKind.TimeSpan, "WriteTimeSpan"), (StoreKind.Str, "WriteString"),
        };
        foreach (var (k, n) in writers)
        {
            var w = Get(n);
            _writers[k] = w;
            _locals[k] = w.Parameters[1].ParameterType; // already imported, scoped like the runtime's own references
        }
    }

    public MethodReference Writer(StoreKind k) => _writers[k];
    public TypeReference LocalType(StoreKind k) => _locals[k];
}

/// <summary>Reuses temporaries across the probes of one method.</summary>
internal sealed class LocalPool(MethodDefinition method)
{
    private readonly Dictionary<string, Stack<VariableDefinition>> _free = new();
    private readonly List<VariableDefinition> _taken = new();

    public VariableDefinition Take(TypeReference t)
    {
        t = method.Module.ImportReference(t, method);
        var key = t.FullName;
        if (!_free.TryGetValue(key, out var stack)) _free[key] = stack = new();
        var v = stack.Count > 0 ? stack.Pop() : Add(t);
        _taken.Add(v);
        return v;
    }

    public VariableDefinition Dedicated(TypeReference t) => Add(method.Module.ImportReference(t, method));

    private VariableDefinition Add(TypeReference t)
    {
        var v = new VariableDefinition(t);
        method.Body.Variables.Add(v);
        return v;
    }

    public void ReleaseAll()
    {
        foreach (var v in _taken) _free[v.VariableType.FullName].Push(v);
        _taken.Clear();
    }
}

internal sealed class Roots
{
    public VariableDefinition? Value, Owner, Return;
}

public sealed class WeaveResult
{
    public required BindResult Bind { get; init; }
    /// <summary>False when the spec did not bind (see Bind.Reports); nothing was written then.</summary>
    public bool Written { get; init; }
    public List<string> RewrittenFiles { get; } = new();
}

/// <summary>
/// Applies a <see cref="TraceSpec"/> to a built application: copies the app folder to an output folder,
/// rewrites the IL of the listed assemblies at the traced sites only, and adds the probe runtime.
/// </summary>
public static class Weaver
{
    public const string SchemaFile = "tracepoints.schema.json";

    /// <summary>Resolves the spec against the app without writing anything.</summary>
    public static BindResult Check(TraceSpec spec, string appDir)
    {
        RuntimeBundle.CheckTargetFramework(appDir);
        using var ws = Workspace.Open(appDir, spec.Assemblies, readSymbols: spec.Traces.Any(t => t.Kind == TraceKind.LocalWrite));
        return Binder.Bind(spec, ws);
    }

    public static WeaveResult Weave(TraceSpec spec, string appDir, string outDir, TextWriter? log = null)
    {
        log ??= TextWriter.Null;
        appDir = Path.GetFullPath(appDir);
        outDir = Path.GetFullPath(outDir);
        static bool ContainsPath(string parent, string child)
        {
            var rel = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        if (ContainsPath(appDir, outDir) || ContainsPath(outDir, appDir))
            throw new SpecException("the app and output folders must be separate, not nested");
        if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            throw new SpecException($"output folder is not empty: {outDir}; choose a fresh folder");
        if (File.Exists(Path.Combine(appDir, SchemaFile)))
            throw new SpecException("this app appears to be woven already; use the original build");

        RuntimeBundle.CheckTargetFramework(appDir);
        using var ws = Workspace.Open(appDir, spec.Assemblies);
        var bind = Binder.Bind(spec, ws);
        if (bind.HasErrors) return new WeaveResult { Bind = bind, Written = false };

        string schemaJson = BuildSchema(bind, ws).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        CopyDir(appDir, outDir);
        using var runtime = ModuleDefinition.ReadModule(RuntimeBundle.RuntimeAssembly);
        var result = new WeaveResult { Bind = bind, Written = true };

        foreach (var module in ws.Targets)
        {
            var refs = new RuntimeRefs(module, runtime);
            var points = bind.Points.Where(p => p.Site.Method.Module == module).ToList();
            foreach (var methodGroup in points.GroupBy(p => p.Site.Method))
                WeaveMethod(methodGroup.Key, methodGroup.ToList(), refs);

            var accessed = points.SelectMany(p => p.Captures).SelectMany(c => c.Plan.Accessed)
                .Select(a => a.Name.Name).Append(module.Assembly.Name.Name).Distinct();
            AddIgnoresAccessChecks(module, accessed);
            AddModuleInitializer(module, refs, schemaJson);

            module.Attributes &= ~(ModuleAttributes.ILLibrary | ModuleAttributes.StrongNameSigned); // drop ReadyToRun code / stale signature
            module.Attributes |= ModuleAttributes.ILOnly;
            string file = Path.Combine(outDir, Path.GetFileName(module.FileName));
            module.Write(file, new WriterParameters { WriteSymbols = module.HasSymbols });
            result.RewrittenFiles.Add(file);
            log.WriteLine($"wrote {file} ({points.Count} probes)");
        }

        RuntimeBundle.Install(outDir, log);
        File.WriteAllText(Path.Combine(outDir, SchemaFile), schemaJson);
        return result;
    }

    // ---- IL -----------------------------------------------------------------------------------

    private static void WeaveMethod(MethodDefinition method, List<BoundPoint> points, RuntimeRefs r)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var pool = new LocalPool(method);

        foreach (var group in points.GroupBy(p => p.Site.Key))
        {
            var site = group.First().Site;
            var list = group.ToList();
            switch (site.Kind)
            {
                case SiteKind.FieldWrite: WeaveFieldWrite(method, site, list, r, pool); break;
                case SiteKind.LocalWrite:
                {
                    // Insert only on the store's fallthrough edge, not branches to its successor.
                    var anchor = site.Instr!;
                    var roots = new Roots { Value = (VariableDefinition)anchor.Operand };
                    var il = new IL(method);
                    foreach (var p in list) EmitPoint(il, p, roots, r, pool);
                    var processor = body.GetILProcessor();
                    foreach (var instruction in il.Code) { processor.InsertAfter(anchor, instruction); anchor = instruction; }
                    break;
                }
                case SiteKind.Enter:
                {
                    var il = new IL(method);
                    var roots = new Roots();
                    foreach (var p in list) EmitPoint(il, p, roots, r, pool);
                    InsertBefore(body, body.Instructions[0], il.Code);
                    break;
                }
                case SiteKind.Exit:
                {
                    bool isVoid = method.ReturnType.MetadataType == MetadataType.Void;
                    var roots = new Roots { Return = isVoid ? null : pool.Dedicated(method.ReturnType) };
                    foreach (var ret in body.Instructions.Where(i => i.OpCode.Code == Code.Ret).ToList())
                    {
                        var il = new IL(method);
                        if (!isVoid) il.Emit(OpCodes.Stloc, roots.Return!);
                        foreach (var p in list) EmitPoint(il, p, roots, r, pool);
                        if (!isVoid) il.Emit(OpCodes.Ldloc, roots.Return!);
                        InsertBefore(body, ret, il.Code);
                    }
                    break;
                }
            }
        }
        body.OptimizeMacros();
    }

    /// <summary>
    /// [obj] value  stfld F       becomes
    /// [obj] value  stloc tmpVal  (stloc tmpObj ldloc tmpObj)  ldloc tmpVal  stfld F  probes...
    /// The original instruction object is kept (turned into the stloc) so branches and EH ranges stay valid.
    /// </summary>
    private static void WeaveFieldWrite(MethodDefinition method, Site site, List<BoundPoint> points, RuntimeRefs r, LocalPool pool)
    {
        var body = method.Body;
        var ins = site.Instr!;
        var prefix = ins.Previous is { OpCode.OpCodeType: OpCodeType.Prefix } p ? p : null;
        if (prefix?.Previous is { OpCode.OpCodeType: OpCodeType.Prefix })
            throw new SpecException($"{site.Describe()}: stores with several prefixes are not supported");

        bool needOwner = !site.StaticField && points.Any(pt => pt.Captures.Any(c => c.Plan.Root == RootKind.Owner));
        var roots = new Roots
        {
            Value = pool.Dedicated(site.ValueType!),
            Owner = needOwner ? pool.Dedicated(site.OwnerType!) : null,
        };

        var after = new List<Instruction>();
        if (needOwner)
        {
            after.Add(Instruction.Create(OpCodes.Stloc, roots.Owner!));
            after.Add(Instruction.Create(OpCodes.Ldloc, roots.Owner!));
        }
        after.Add(Instruction.Create(OpCodes.Ldloc, roots.Value));
        Instruction store;
        if (prefix != null)
        {
            var copy = Instruction.Create(OpCodes.Nop);
            copy.OpCode = prefix.OpCode;
            copy.Operand = prefix.Operand;
            after.Add(copy);
            store = ins;
        }
        else
        {
            store = Instruction.Create(ins.OpCode, (FieldReference)ins.Operand);
            after.Add(store);
        }

        var head = prefix ?? ins;
        head.OpCode = OpCodes.Stloc;
        head.Operand = roots.Value;
        var processor = body.GetILProcessor();
        var anchor = head;
        foreach (var i in after) { processor.InsertAfter(anchor, i); anchor = i; }

        var il = new IL(method);
        foreach (var pt in points) EmitPoint(il, pt, roots, r, pool);
        anchor = store;
        foreach (var i in il.Code) { processor.InsertAfter(anchor, i); anchor = i; }
    }

    /// <summary>
    /// Computes every capture into a local (user code such as getters / ToString runs here), then writes the record:
    /// Begin(id) Write*(b, v)... End(b). Null receivers along a path record a null instead of throwing.
    /// </summary>
    private static void EmitPoint(IL il, BoundPoint point, Roots roots, RuntimeRefs r, LocalPool pool)
    {
        var values = new List<(VariableDefinition Value, VariableDefinition? Present, StoreKind Store)>();
        foreach (var cap in point.Captures)
        {
            var plan = cap.Plan;
            Instruction? isNull = plan.NeedsNullLabel ? Instruction.Create(OpCodes.Nop) : null;
            EmitLoad(il, plan, roots, isNull, r, pool);
            switch (plan.Storage.Conv)
            {
                case Conversion.ConvU8: il.Emit(OpCodes.Conv_U8); break;
                case Conversion.ConvR8: il.Emit(OpCodes.Conv_R8); break;
                case Conversion.Box:
                    il.Emit(OpCodes.Box, il.Import(plan.Storage.BoxType!));
                    il.Emit(OpCodes.Call, r.Stringify);
                    break;
                case Conversion.Stringify: il.Emit(OpCodes.Call, r.Stringify); break;
            }
            var v = pool.Take(r.LocalType(plan.Storage.Store));
            il.Emit(OpCodes.Stloc, v);
            VariableDefinition? present = null;
            if (isNull != null)
            {
                present = pool.Take(r.M.TypeSystem.Boolean);
                var done = Instruction.Create(OpCodes.Nop);
                il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stloc, present); il.Emit(OpCodes.Br, done);
                il.Mark(isNull);
                il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, present);
                il.Mark(done);
            }
            values.Add((v, present, plan.Storage.Store));
        }

        il.Emit(OpCodes.Ldc_I4, point.Id);
        il.Emit(OpCodes.Call, r.Begin);
        foreach (var (v, present, store) in values)
        {
            if (present == null)
            {
                il.Emit(OpCodes.Ldloc, v);
                il.Emit(OpCodes.Call, r.Writer(store));
                continue;
            }
            var whenNull = Instruction.Create(OpCodes.Nop);
            var next = Instruction.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldloc, present); il.Emit(OpCodes.Brfalse, whenNull);
            il.Emit(OpCodes.Ldloc, v); il.Emit(OpCodes.Call, r.Writer(store)); il.Emit(OpCodes.Br, next);
            il.Mark(whenNull);
            il.Emit(OpCodes.Call, r.WriteNull);
            il.Mark(next);
        }
        il.Emit(OpCodes.Call, r.End);
        pool.ReleaseAll();
    }

    private static void EmitLoad(IL il, ExprPlan plan, Roots roots, Instruction? isNull, RuntimeRefs r, LocalPool pool)
    {
        TypeReference? cur = null;
        switch (plan.Root)
        {
            case RootKind.Value: il.Emit(OpCodes.Ldloc, roots.Value!); cur = roots.Value!.VariableType; break;
            case RootKind.Return: il.Emit(OpCodes.Ldloc, roots.Return!); cur = roots.Return!.VariableType; break;
            case RootKind.Owner: il.Emit(OpCodes.Ldloc, roots.Owner!); cur = roots.Owner!.VariableType; break;
            case RootKind.This: il.Emit(OpCodes.Ldarg_0); cur = ExprCompiler.ThisType(il.Method); break;
            case RootKind.Arg: il.Emit(OpCodes.Ldarg, plan.Param!); cur = plan.Param!.ParameterType; break;
            case RootKind.Static: break;
        }
        bool addr = cur is ByReferenceType;
        if (addr) cur = ((ByReferenceType)cur!).ElementType;

        foreach (var step in plan.Steps)
        {
            if (step.IsStatic)
            {
                if (step.IsField) il.Emit(OpCodes.Ldsfld, il.Import((FieldReference)step.Member));
                else il.Emit(OpCodes.Call, il.Import((MethodReference)step.Member));
            }
            else
            {
                if (addr && !step.ReceiverIsValueType) { il.Emit(OpCodes.Ldind_Ref); addr = false; }
                if (step.Guard)
                {
                    var ok = Instruction.Create(OpCodes.Nop);
                    il.Emit(OpCodes.Dup); il.Emit(OpCodes.Brtrue, ok);
                    il.Emit(OpCodes.Pop); il.Emit(OpCodes.Br, isNull!);
                    il.Mark(ok);
                }
                if (step.IsField)
                {
                    il.Emit(OpCodes.Ldfld, il.Import((FieldReference)step.Member));
                }
                else
                {
                    var mr = il.Import((MethodReference)step.Member);
                    if (step.ReceiverIsValueType)
                    {
                        if (!addr)
                        {
                            var spill = pool.Take(step.ReceiverType!);
                            il.Emit(OpCodes.Stloc, spill);
                            il.Emit(OpCodes.Ldloca, spill);
                        }
                        bool own = TypeIndex.Normalize(step.Member.DeclaringType.FullName) == TypeIndex.Normalize(step.ReceiverType!.FullName);
                        if (own) il.Emit(OpCodes.Call, mr);
                        else { il.Emit(OpCodes.Constrained, il.Import(step.ReceiverType!)); il.Emit(OpCodes.Callvirt, mr); }
                    }
                    else il.Emit(OpCodes.Callvirt, mr);
                }
            }
            cur = step.ResultType;
            addr = false;
        }
        if (addr) il.Emit(OpCodes.Ldobj, il.Import(cur!));
    }

    /// <summary>Inserts <paramref name="code"/> before <paramref name="target"/>; jumps and EH boundaries that pointed at target now point at the new code.</summary>
    private static void InsertBefore(MethodBody body, Instruction target, List<Instruction> code)
    {
        if (code.Count == 0) return;
        var processor = body.GetILProcessor();
        foreach (var i in code) processor.InsertBefore(target, i);
        var first = code[0];
        var own = code.ToHashSet();
        foreach (var ins in body.Instructions)
        {
            if (own.Contains(ins)) continue;
            if (ins.Operand == target) ins.Operand = first;
            else if (ins.Operand is Instruction[] targets)
                for (int k = 0; k < targets.Length; k++) if (targets[k] == target) targets[k] = first;
        }
        foreach (var eh in body.ExceptionHandlers)
        {
            if (eh.TryStart == target) eh.TryStart = first;
            if (eh.TryEnd == target) eh.TryEnd = first;
            if (eh.HandlerStart == target) eh.HandlerStart = first;
            if (eh.HandlerEnd == target) eh.HandlerEnd = first;
            if (eh.FilterStart == target) eh.FilterStart = first;
        }
    }

    /// <summary>
    /// [assembly: IgnoresAccessChecksTo("X")] lets the probes read private members, like a debugger would.
    /// The attribute type is defined in the module itself; CoreCLR recognises it by name.
    /// </summary>
    private static void AddIgnoresAccessChecks(ModuleDefinition module, IEnumerable<string> assemblies)
    {
        const string ns = "System.Runtime.CompilerServices", name = "IgnoresAccessChecksToAttribute";
        var attr = module.Types.FirstOrDefault(t => t.Namespace == ns && t.Name == name);
        if (attr == null)
        {
            var attributeBase = new TypeReference("System", "Attribute", module, module.TypeSystem.CoreLibrary);
            attr = new TypeDefinition(ns, name, TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit | TypeAttributes.Class, attributeBase);
            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
            ctor.Parameters.Add(new ParameterDefinition("assemblyName", ParameterAttributes.None, module.TypeSystem.String));
            var baseCtor = new MethodReference(".ctor", module.TypeSystem.Void, attributeBase) { HasThis = true };
            var il = ctor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, baseCtor);
            il.Emit(OpCodes.Ret);
            attr.Methods.Add(ctor);
            module.Types.Add(attr);
        }
        var ctorDef = attr.Methods.First(m => m.IsConstructor && m.Parameters.Count == 1);
        var existing = module.Assembly.CustomAttributes.Where(a => a.AttributeType.FullName == attr.FullName)
            .Select(a => a.ConstructorArguments[0].Value as string).ToHashSet();
        foreach (var a in assemblies)
        {
            if (existing.Contains(a)) continue;
            var ca = new CustomAttribute(ctorDef);
            ca.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, a));
            module.Assembly.CustomAttributes.Add(ca);
        }
    }

    /// <summary>Calls Probe.Init(schema) from the module initializer, before any code of the module runs.</summary>
    private static void AddModuleInitializer(ModuleDefinition module, RuntimeRefs r, string schemaJson)
    {
        var moduleType = module.Types.First(t => t.Name == "<Module>");
        var cctor = moduleType.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic);
        if (cctor == null)
        {
            cctor = new MethodDefinition(".cctor",
                MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                module.TypeSystem.Void);
            cctor.Body.GetILProcessor().Emit(OpCodes.Ret);
            moduleType.Methods.Add(cctor);
        }
        var il = cctor.Body.GetILProcessor();
        var first = cctor.Body.Instructions[0];
        il.InsertBefore(first, Instruction.Create(OpCodes.Ldstr, schemaJson));
        il.InsertBefore(first, Instruction.Create(OpCodes.Call, r.Init));
    }

    // ---- files --------------------------------------------------------------------------------

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var path in Directory.EnumerateFileSystemEntries(from))
        {
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new SpecException($"unsupported link in app folder: {path}");
            var dest = Path.Combine(to, Path.GetFileName(path));
            if (attrs.HasFlag(FileAttributes.Directory)) CopyDir(path, dest);
            else File.Copy(path, dest);
        }
    }

    /// <summary>
    /// The description embedded in the woven module and handed to the runtime: per trace its columns
    /// (one per capture, same for every site of the trace), and per point (site) the trace it feeds.
    /// </summary>
    private static JsonObject BuildSchema(BindResult bind, Workspace ws)
    {
        var traces = new JsonArray();
        foreach (var group in bind.Points.GroupBy(p => p.Trace))
        {
            var first = group.First();
            var columns = new JsonArray();
            foreach (var c in first.Captures)
            {
                var s = c.Plan.Storage;
                var o = new JsonObject
                {
                    ["name"] = c.Name,
                    ["path"] = c.Plan.Text,
                    ["kind"] = s.Kind,
                    ["store"] = s.Store.ToString(),
                    ["type"] = s.ClrType,
                    ["context"] = c.IsContext,
                };
                if (s.EnumNames != null)
                {
                    var names = new JsonObject();
                    foreach (var (k, n) in s.EnumNames) names[k.ToString()] = n;
                    o["enum"] = names;
                    o["flags"] = s.EnumFlags;
                }
                columns.Add(o);
            }
            traces.Add(new JsonObject { ["name"] = group.Key.Name, ["target"] = group.Key.Describe(), ["columns"] = columns });
        }
        var points = new JsonArray();
        foreach (var p in bind.Points)
            points.Add(new JsonObject { ["id"] = p.Id, ["trace"] = p.Trace.Name, ["site"] = p.SiteText });
        return new JsonObject
        {
            ["format"] = 2,
            ["assemblies"] = new JsonArray(ws.Targets.Select(m => (JsonNode)new JsonObject
            {
                ["name"] = m.Assembly.Name.Name,
                ["mvid"] = m.Mvid.ToString(),
            }).ToArray()),
            ["wovenUtc"] = DateTime.UtcNow.ToString("o"),
            ["traces"] = traces,
            ["points"] = points,
        };
    }
}

/// <summary>Tiny instruction list builder.</summary>
internal sealed class IL(MethodDefinition method)
{
    public readonly List<Instruction> Code = new();
    public MethodDefinition Method => method;
    public TypeReference Import(TypeReference t) => method.Module.ImportReference(t, method);
    public MethodReference Import(MethodReference m) => method.Module.ImportReference(m, method);
    public FieldReference Import(FieldReference f) => method.Module.ImportReference(f, method);
    public void Mark(Instruction label) => Code.Add(label);
    public void Emit(OpCode op) => Code.Add(Instruction.Create(op));
    public void Emit(OpCode op, int v) => Code.Add(Instruction.Create(op, v));
    public void Emit(OpCode op, TypeReference t) => Code.Add(Instruction.Create(op, t));
    public void Emit(OpCode op, MethodReference m) => Code.Add(Instruction.Create(op, m));
    public void Emit(OpCode op, FieldReference f) => Code.Add(Instruction.Create(op, f));
    public void Emit(OpCode op, VariableDefinition v) => Code.Add(Instruction.Create(op, v));
    public void Emit(OpCode op, ParameterDefinition p) => Code.Add(Instruction.Create(op, p));
    public void Emit(OpCode op, Instruction target) => Code.Add(Instruction.Create(op, target));
}
