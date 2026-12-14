using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Tracepoints;

// A slot may be reused by different locals. Only attribute stores inside the declaring PDB scope.
internal static class LocalWrites
{
    private record Local(string Name, int Index, ScopeDebugInformation Scope);

    private static IEnumerable<Local> Locals(MethodDefinition method) =>
        from scope in method.DebugInformation.GetScopes()
        from variable in scope.Variables
        where !variable.IsDebuggerHidden && !string.IsNullOrEmpty(variable.Name)
        select new Local(variable.Name, variable.Index, scope);

    public static IEnumerable<string> Names(MethodDefinition method) =>
        Locals(method).Select(v => v.Name).Distinct();

    public static List<Site> Bind(MethodDefinition method, string name)
    {
        if (!method.Module.HasSymbols)
            throw new SpecException($"{method.Name}: local '{name}' requires a matching portable PDB next to the DLL or embedded in it");
        var matches = Locals(method).Where(v => v.Name == name).ToArray();
        if (matches.Length == 0)
            throw new SpecException($"{method.Name}: local '{name}' not found (possibly optimized away; try a Debug build). Visible locals: {string.Join(", ", Names(method))}");
        if (matches.Length > 1)
            throw new SpecException($"{method.Name}: local '{name}' is ambiguous across multiple scopes");
        var local = matches[0];
        var body = method.Body;
        if ((uint)local.Index >= (uint)body.Variables.Count)
            throw new SpecException($"{method.Name}: invalid symbol slot for local '{name}'");
        var type = body.Variables[local.Index].VariableType;
        if (type.IsByReference || type.IsPointer || type.IsPinned || type.IsFunctionPointer || type.MetadataType == MetadataType.TypedByReference ||
            (type.IsValueType && type.Resolve()?.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute") == true))
            throw new SpecException($"{method.Name}: unsupported local type {type.FullName}");
        var sites = new List<Site>();
        foreach (var instruction in body.Instructions)
        {
            if (instruction.Offset < local.Scope.Start.Offset ||
                (!local.Scope.End.IsEndOfMethod && instruction.Offset >= local.Scope.End.Offset)) continue;
            // Binding happens before SimplifyMacros: recognize both compact and full store opcodes.
            int slot = instruction.OpCode.Code switch
            {
                Code.Stloc_0 => 0, Code.Stloc_1 => 1, Code.Stloc_2 => 2, Code.Stloc_3 => 3,
                Code.Stloc or Code.Stloc_S => ((VariableDefinition)instruction.Operand).Index,
                _ => -1
            };
            if (slot == local.Index)
                sites.Add(new Site { Kind = SiteKind.LocalWrite, Method = method, Instr = instruction, ValueType = type });
        }
        if (sites.Count == 0)
            throw new SpecException($"{method.Name}: local '{name}' has no direct stores (stloc); writes through an address are not supported");
        return sites;
    }
}
