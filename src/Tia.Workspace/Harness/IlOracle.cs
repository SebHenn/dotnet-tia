using System.Globalization;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Tia.Core.Analysis;
using Tia.Core.Model;

namespace Tia.Workspace.Harness;

/// <summary>What the IL oracle found: how much it checked, and every access the graph does not reach.</summary>
/// <param name="Checked">Calls and field accesses into the solution's own source that were looked up.</param>
/// <param name="Missing">One line per access whose callee does not reach its caller in the graph.</param>
/// <param name="ByOpcode">Per IL opcode, how many were seen and how many are missing.</param>
/// <param name="Skipped">Why something was not checked, so a gap in the oracle is reported rather than silent.</param>
public sealed record IlOracleResult(
    int Checked,
    IReadOnlyList<string> Missing,
    IReadOnlyDictionary<string, (int Seen, int Missing)> ByOpcode,
    IReadOnlyList<string> Skipped);

/// <summary>
/// Reads the IL the compiler emitted and asks, for every call, construction, delegate creation and
/// field access into the solution's own source, whether the graph lets a change to the callee reach
/// the caller.
/// </summary>
/// <remarks>
/// <para>
/// The graph is built from syntax and the semantic model, so everything the compiler does without
/// writing it - the <c>Length</c> behind <c>^1</c>, the constructor an initializer runs in, the
/// base constructor an empty constructor calls - is something a person had to think of. The IL lists
/// every one of them, which turns "what did we forget" into a diff. It found the initializer miss
/// that the hand-written list of constructs had not.
/// </para>
/// <para>
/// The test is reachability under the real selector, not a direct edge: a path of two hops through
/// a field initializer is a correct answer, and asking for an edge flagged about a hundred of those
/// on this repository. A member that calls itself reaches itself trivially, which is right, because
/// a member that changed is itself changed. The oracle only reads; it widens nothing and selects
/// nothing, so it cannot cause a miss, only show one.
/// </para>
/// <para>
/// What it does not look at is stated, not hidden: an access whose callee or caller cannot be
/// matched to a source member (generated code, an anonymous type) is counted in
/// <see cref="IlOracleResult.Skipped"/>. Overloads are matched by name and parameter count, so a
/// call to one overload that only a sibling's edge reaches is not seen as missing.
/// </para>
/// </remarks>
public static class IlOracle
{
    private static readonly Dictionary<ushort, OpCode> Table = BuildOpCodes();

    private static readonly HashSet<string> Interesting = new(StringComparer.Ordinal)
    {
        "call", "callvirt", "newobj", "ldftn", "ldvirtftn",
        "ldfld", "stfld", "ldsfld", "stsfld", "ldflda", "ldsflda",
    };

    /// <param name="solution">The graph and the compilations it was built from.</param>
    /// <param name="graph">
    /// The graph to ask. Normally <see cref="SolutionGraph.Graph"/>; a different one lets a caller show
    /// that the oracle fails when edges are missing.
    /// </param>
    public static IlOracleResult Check(SolutionGraph solution, ImpactGraph? graph = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(solution);
        graph ??= solution.Graph;

        var missing = new List<string>();
        var skipped = new List<string>();
        var byOpcode = new Dictionary<string, (int Seen, int Missing)>(StringComparer.Ordinal);
        var reach = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var checkedCount = 0;

        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var compilation = project.Compilation;
            using var stream = new MemoryStream();
            if (!compilation.Emit(stream, cancellationToken: cancellationToken).Success)
            {
                skipped.Add($"{project.Name}: the compilation does not emit, so its IL was not read");
                continue;
            }

            stream.Position = 0;
            using var pe = new PEReader(stream);
            var scan = new ProjectScan(pe, pe.GetMetadataReader(), compilation, graph, reach, skipped);

            foreach (var access in scan.Accesses(cancellationToken))
            {
                checkedCount++;
                var seen = byOpcode.GetValueOrDefault(access.Opcode);
                byOpcode[access.Opcode] = (seen.Seen + 1, seen.Missing + (access.Reached ? 0 : 1));

                if (!access.Reached)
                {
                    missing.Add(access.Description);
                }
            }
        }

        return new IlOracleResult(
            checkedCount,
            [.. missing.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            byOpcode,
            [.. skipped.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }

    private static Dictionary<ushort, OpCode> BuildOpCodes()
    {
        var table = new Dictionary<ushort, OpCode>();
        foreach (var field in typeof(OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            if (field.GetValue(null) is OpCode opCode)
            {
                table[(ushort)opCode.Value] = opCode;
            }
        }

        return table;
    }

    private sealed record Access(string Opcode, bool Reached, string Description);

    /// <summary>One emitted assembly, read against the compilation it came from.</summary>
    private sealed class ProjectScan(
        PEReader pe,
        MetadataReader metadata,
        Compilation compilation,
        ImpactGraph graph,
        Dictionary<string, HashSet<string>> reach,
        List<string> skipped)
    {
        public IEnumerable<Access> Accesses(CancellationToken cancellationToken)
        {
            foreach (var handle in metadata.MethodDefinitions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var method = metadata.GetMethodDefinition(handle);
                if (method.RelativeVirtualAddress == 0 || CallerOf(method) is not { } callerKeys)
                {
                    continue;
                }

                foreach (var access in Body(method, callerKeys))
                {
                    yield return access;
                }
            }
        }

        private IEnumerable<Access> Body(MethodDefinition method, IReadOnlyList<string> callerKeys)
        {
            var reader = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();

            while (reader.RemainingBytes > 0)
            {
                ushort code = reader.ReadByte();
                if (code == 0xFE)
                {
                    code = (ushort)(0xFE00 | reader.ReadByte());
                }

                if (!Table.TryGetValue(code, out var opCode))
                {
                    yield break;
                }

                var token = ReadOperand(ref reader, opCode.OperandType);
                if (token is null || !Interesting.Contains(opCode.Name!) || Callee(token.Value) is not { } callee)
                {
                    continue;
                }

                if (TargetsOf(callee) is not { Count: > 0 } targets)
                {
                    continue;
                }

                var reached = targets.Any(target => callerKeys.Any(caller => Reaches(target, caller)));
                yield return new Access(opCode.Name!, reached, $"{opCode.Name} {callerKeys[0]} -> {targets[0]}");
            }
        }

        private static EntityHandle? ReadOperand(ref BlobReader reader, OperandType type)
        {
            switch (type)
            {
                case OperandType.InlineNone:
                    return null;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    reader.ReadByte();
                    return null;
                case OperandType.InlineVar:
                    reader.ReadInt16();
                    return null;
                case OperandType.InlineI8 or OperandType.InlineR:
                    reader.ReadInt64();
                    return null;
                case OperandType.InlineSwitch:
                    var count = reader.ReadInt32();
                    for (var i = 0; i < count; i++)
                    {
                        reader.ReadInt32();
                    }

                    return null;
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok or OperandType.InlineType:
                    return MetadataTokens.EntityHandle(reader.ReadInt32());
                default:
                    reader.ReadInt32();
                    return null;
            }
        }

        /// <summary>Whether a change to <paramref name="callee"/> reaches <paramref name="caller"/>.</summary>
        private bool Reaches(string callee, string caller)
        {
            if (graph.DependentsOf(callee).ContainsKey(caller))
            {
                return true;
            }

            if (!reach.TryGetValue(callee, out var impacted))
            {
                impacted = new ImpactSelector().Traverse(graph, [callee]).Impacted.ToHashSet(StringComparer.Ordinal);
                reach[callee] = impacted;
            }

            return impacted.Contains(caller);
        }

        /// <summary>
        /// The graph keys of the source member this body belongs to, or null when it has none the
        /// oracle can name. A lambda, an iterator, an async method and a local function each compile
        /// to a member of a generated type whose name carries the source member between angle
        /// brackets.
        /// </summary>
        private IReadOnlyList<string>? CallerOf(MethodDefinition method)
        {
            var declaring = method.GetDeclaringType();
            var methodName = metadata.GetString(method.Name);
            var generated = metadata.GetString(metadata.GetTypeDefinition(declaring).Name).StartsWith('<');

            var top = declaring;
            while (metadata.GetTypeDefinition(top).GetDeclaringType() is { IsNil: false } outer &&
                   metadata.GetString(metadata.GetTypeDefinition(top).Name).StartsWith('<'))
            {
                generated = true;
                top = outer;
            }

            var memberName = methodName;
            if (generated)
            {
                memberName = SourceNameOf(methodName) ?? SourceNameOf(metadata.GetString(metadata.GetTypeDefinition(declaring).Name));
                if (memberName is null)
                {
                    skipped.Add("a compiler-generated member whose source member the name does not give");
                    return null;
                }
            }

            if (compilation.GetTypeByMetadataName(TypeName(top)) is not { } type || !type.Locations.Any(l => l.IsInSource))
            {
                return null;
            }

            var parameterCount = generated ? -1 : ParameterCount(method.Signature);
            var keys = type.GetMembers()
                .Where(member => member.MetadataName == memberName &&
                                 (parameterCount < 0 || (member is IMethodSymbol m && m.Parameters.Length == parameterCount)))
                .Select(member => SymbolKeys.For(member))
                .Where(key => key is not null && graph.TryGetNode(key) is not null)
                .Select(key => key!)
                .ToList();

            return keys.Count == 0 ? null : keys;
        }

        /// <summary><c>&lt;Name&gt;b__0_1</c> and <c>&lt;Name&gt;d__3</c> say they belong to <c>Name</c>.</summary>
        private static string? SourceNameOf(string compilerName) =>
            compilerName.StartsWith('<') && !compilerName.StartsWith("<>", StringComparison.Ordinal) && compilerName.IndexOf('>', StringComparison.Ordinal) is var end and > 1
                ? compilerName[1..end]
                : null;

        private List<string>? TargetsOf((string Type, string Name, int Parameters, bool Field) callee)
        {
            if (compilation.GetTypeByMetadataName(callee.Type) is not { } type || !type.Locations.Any(l => l.IsInSource))
            {
                return null;
            }

            var keys = new List<string>();
            foreach (var member in type.GetMembers())
            {
                if (member.IsImplicitlyDeclared || member.MetadataName != callee.Name)
                {
                    continue;
                }

                var matches = callee.Field
                    ? member is IFieldSymbol
                    : member is IMethodSymbol method && method.Parameters.Length == callee.Parameters;

                if (matches && SymbolKeys.For(member) is { } key && graph.TryGetNode(key) is not null)
                {
                    keys.Add(key);
                }
            }

            return keys;
        }

        private (string Type, string Name, int Parameters, bool Field)? Callee(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                    var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                    return (TypeName(method.GetDeclaringType()), metadata.GetString(method.Name), ParameterCount(method.Signature), false);

                case HandleKind.FieldDefinition:
                    var field = metadata.GetFieldDefinition((FieldDefinitionHandle)handle);
                    return (TypeName(field.GetDeclaringType()), metadata.GetString(field.Name), -1, true);

                case HandleKind.MemberReference:
                    var member = metadata.GetMemberReference((MemberReferenceHandle)handle);
                    if (ParentName(member.Parent) is not { } parent)
                    {
                        return null;
                    }

                    var isField = metadata.GetBlobReader(member.Signature).ReadByte() == 0x06;
                    return (parent, metadata.GetString(member.Name), isField ? -1 : ParameterCount(member.Signature), isField);

                case HandleKind.MethodSpecification:
                    return Callee(metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method);

                default:
                    return null;
            }
        }

        private string? ParentName(EntityHandle parent)
        {
            switch (parent.Kind)
            {
                case HandleKind.TypeDefinition:
                    return TypeName((TypeDefinitionHandle)parent);
                case HandleKind.TypeReference:
                    return TypeName((TypeReferenceHandle)parent);
                case HandleKind.TypeSpecification:
                    // A generic instantiation: the signature is GENERICINST, then class or valuetype,
                    // then the type definition the instantiation is of.
                    var blob = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                    if (blob.ReadByte() != 0x15)
                    {
                        return null;
                    }

                    blob.ReadByte();
                    return ParentName(blob.ReadTypeHandle());
                default:
                    return null;
            }
        }

        private string TypeName(TypeDefinitionHandle handle)
        {
            var type = metadata.GetTypeDefinition(handle);
            var name = metadata.GetString(type.Name);
            if (type.GetDeclaringType() is { IsNil: false } outer)
            {
                return TypeName(outer) + "+" + name;
            }

            var @namespace = metadata.GetString(type.Namespace);
            return @namespace.Length == 0 ? name : @namespace + "." + name;
        }

        private string TypeName(TypeReferenceHandle handle)
        {
            var type = metadata.GetTypeReference(handle);
            var name = metadata.GetString(type.Name);
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                return TypeName((TypeReferenceHandle)type.ResolutionScope) + "+" + name;
            }

            var @namespace = metadata.GetString(type.Namespace);
            return @namespace.Length == 0 ? name : @namespace + "." + name;
        }

        private int ParameterCount(BlobHandle signature)
        {
            var reader = metadata.GetBlobReader(signature);
            var header = reader.ReadByte();
            if ((header & 0x10) != 0)
            {
                reader.ReadCompressedInteger();
            }

            return reader.ReadCompressedInteger();
        }
    }

    /// <summary>The oracle's result as markdown, for a report or a log.</summary>
    public static string Render(IlOracleResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"Checked {result.Checked} accesses into the solution's own source; {result.Missing.Count} not reached."),
        };

        lines.AddRange(result.ByOpcode.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => string.Create(CultureInfo.InvariantCulture, $"  {p.Key}: {p.Value.Seen} seen, {p.Value.Missing} not reached")));
        lines.AddRange(result.Missing.Select(m => "NOT REACHED " + m));
        lines.AddRange(result.Skipped.Select(s => "SKIPPED " + s));

        return string.Join(Environment.NewLine, lines);
    }
}
