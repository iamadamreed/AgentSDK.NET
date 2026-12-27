using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AgentSdk.Identifiers.SourceGenerator;

/// <summary>
/// Incremental Roslyn source generator for <c>[StronglyTypedId]</c>.
/// Emits <c>ISpanParsable&lt;T&gt;</c>, <c>ISpanFormattable</c>, <c>IUtf8SpanFormattable</c>,
/// and a bare-string AOT-safe <c>JsonConverter&lt;T&gt;</c>.
/// </summary>
[Generator]
public sealed class StronglyTypedIdSourceGenerator : IIncrementalGenerator
{
    private const string AttributeMetadataName = "AgentSdk.Abstractions.Identifiers.StronglyTypedIdAttribute";
    private const string JsonSerializableAttributeMetadataName = "System.Text.Json.Serialization.JsonSerializableAttribute";
    private const string JsonConverterAttributeMetadataName = "System.Text.Json.Serialization.JsonConverterAttribute";
    private const string JsonConverterFactoryMetadataName = "System.Text.Json.Serialization.JsonConverterFactory";
    private const string JsonConverterOfTMetadataName = "System.Text.Json.Serialization.JsonConverter`1";
    private const string JsonSourceGenerationOptionsMetadataName = "System.Text.Json.Serialization.JsonSourceGenerationOptionsAttribute";
    private const string StronglyTypedIdJsonConverterMetadataName = "AgentSdk.Abstractions.Identifiers.StronglyTypedIdJsonConverter`1";
    private const int MaxTypeGraphNodes = 512;

    private static readonly DiagnosticDescriptor s_invalidTargetDescriptor = new(
        "AGID001",
        "Invalid [StronglyTypedId] target",
        "Type '{0}' marked with [StronglyTypedId] must be a non-generic partial readonly record struct with a 'string Value' property and a single-string constructor ({1})",
        "AgentSdk.Identifiers",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_sameAssemblyJsonContextDescriptor = new(
        "AGID002",
        "Same-assembly JsonSerializerContext requires explicit [JsonConverter] on [StronglyTypedId]",
        "Strongly-typed ID '{0}' is serialized by same-assembly JsonSerializerContext '{1}', which runs in parallel with source generation and cannot observe generated attributes. Add '[JsonConverter(typeof(StronglyTypedIdJsonConverter<{0}>))]' directly on '{0}' or move '{0}' to a referenced assembly.",
        "AgentSdk.Identifiers",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<TargetResult> targets = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeMetadataName,
            predicate: static (node, _) => node is TypeDeclarationSyntax,
            transform: static (ctx, _) => ExtractTarget(ctx));

        context.RegisterSourceOutput(
            targets,
            static (spc, result) => Emit(spc, result));

        IncrementalValuesProvider<ImmutableArray<SameAssemblyDiagnostic>> jsonContextDiagnostics =
            context.SyntaxProvider.ForAttributeWithMetadataName(
                JsonSerializableAttributeMetadataName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => FindSameAssemblyJsonContextIssues(ctx));

        context.RegisterSourceOutput(
            jsonContextDiagnostics,
            static (spc, findings) => EmitSameAssemblyDiagnostics(spc, findings));
    }

    private static TargetResult ExtractTarget(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetNode is not TypeDeclarationSyntax typeSyntax ||
            context.TargetSymbol is not INamedTypeSymbol symbol)
        {
            return TargetResult.None;
        }

        string displayName = symbol.Name;
        Location location = typeSyntax.Identifier.GetLocation();

        if (symbol.TypeKind != TypeKind.Struct || !symbol.IsRecord || !symbol.IsReadOnly)
        {
            return TargetResult.Error(displayName, "must be a readonly record struct", location);
        }

        if (symbol.Arity != 0)
        {
            return TargetResult.Error(displayName, "generic types are not supported", location);
        }

        if (!IsPartial(typeSyntax))
        {
            return TargetResult.Error(displayName, "type declaration must include the 'partial' modifier", location);
        }

        if (!HasValueStringProperty(symbol))
        {
            return TargetResult.Error(displayName, "must declare a 'string Value' property", location);
        }

        if (!HasSingleStringConstructor(symbol))
        {
            return TargetResult.Error(displayName, "must declare an accessible constructor taking a single string parameter", location);
        }

        string? containingError = ValidateContainingTypes(symbol);
        if (containingError is not null)
        {
            return TargetResult.Error(displayName, containingError, location);
        }

        bool validateIdentifier = true;
        foreach (AttributeData attr in context.Attributes)
        {
            if (!string.Equals(attr.AttributeClass?.ToDisplayString(), AttributeMetadataName, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
            {
                if (string.Equals(namedArg.Key, "ValidateIdentifier", StringComparison.Ordinal) &&
                    namedArg.Value.Value is bool flag)
                {
                    validateIdentifier = flag;
                }
            }

            break;
        }

        string namespaceName = symbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();

        string accessibility = FormatAccessibility(symbol.DeclaredAccessibility);
        string containingHeaders = BuildContainingHeaders(symbol);
        int containingDepth = CountContainingTypes(symbol);
        string hintName = BuildHintName(symbol);
        bool hasExplicitJsonConverter = HasExplicitJsonConverterAttribute(symbol);
        bool hasExplicitTryParseUtf8 = HasExplicitTryParseUtf8(symbol);

        return TargetResult.Valid(new TargetModel(
            hintName,
            namespaceName,
            symbol.Name,
            accessibility,
            validateIdentifier,
            hasExplicitJsonConverter,
            hasExplicitTryParseUtf8,
            containingHeaders,
            containingDepth));
    }

    private static bool HasExplicitTryParseUtf8(INamedTypeSymbol symbol)
    {
        foreach (ISymbol member in symbol.GetMembers("TryParseUtf8"))
        {
            if (member is IMethodSymbol method &&
                method.IsStatic &&
                method.ReturnType.SpecialType == SpecialType.System_Boolean &&
                method.Parameters.Length == 2 &&
                method.Parameters[1].RefKind == RefKind.Out &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, symbol) &&
                method.Parameters[0].Type is INamedTypeSymbol param0 &&
                string.Equals(BuildMetadataName(param0.OriginalDefinition), "System.ReadOnlySpan`1", StringComparison.Ordinal) &&
                param0.TypeArguments.Length == 1 &&
                param0.TypeArguments[0].SpecialType == SpecialType.System_Byte)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasExplicitJsonConverterAttribute(INamedTypeSymbol symbol)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (InheritsOrEquals(attr.AttributeClass, JsonConverterAttributeMetadataName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool InheritsOrEquals(INamedTypeSymbol? type, string metadataName)
    {
        INamedTypeSymbol? current = type;
        while (current is not null)
        {
            INamedTypeSymbol candidate = current.OriginalDefinition;
            if (string.Equals(BuildMetadataName(candidate), metadataName, StringComparison.Ordinal))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static string BuildMetadataName(INamedTypeSymbol symbol)
    {
        if (symbol.ContainingNamespace.IsGlobalNamespace)
        {
            return symbol.MetadataName;
        }

        return symbol.ContainingNamespace.ToDisplayString() + "." + symbol.MetadataName;
    }

    private static ImmutableArray<SameAssemblyDiagnostic> FindSameAssemblyJsonContextIssues(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetNode is not ClassDeclarationSyntax classSyntax ||
            context.TargetSymbol is not INamedTypeSymbol contextSymbol)
        {
            return ImmutableArray<SameAssemblyDiagnostic>.Empty;
        }

        if (!InspectContextConverters(contextSymbol, out HashSet<ITypeSymbol> coveredTypes))
        {
            // A JsonConverterFactory is registered on this context; skip to avoid false positives.
            return ImmutableArray<SameAssemblyDiagnostic>.Empty;
        }

        IAssemblySymbol currentAssembly = contextSymbol.ContainingAssembly;
        Location fallbackLocation = classSyntax.Identifier.GetLocation();

        HashSet<ITypeSymbol> visited = new(SymbolEqualityComparer.Default);
        Queue<ITypeSymbol> queue = new();
        HashSet<string> reported = new(StringComparer.Ordinal);
        ImmutableArray<SameAssemblyDiagnostic>.Builder findings = ImmutableArray.CreateBuilder<SameAssemblyDiagnostic>();

        foreach (AttributeData attr in context.Attributes)
        {
            if (!string.Equals(BuildMetadataName(attr.AttributeClass!), JsonSerializableAttributeMetadataName, StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is ITypeSymbol rootType)
            {
                EnqueueType(rootType, visited, queue);
            }
        }

        while (queue.Count > 0 && visited.Count <= MaxTypeGraphNodes)
        {
            ITypeSymbol current = queue.Dequeue();

            if (current is IArrayTypeSymbol arrayType)
            {
                EnqueueType(arrayType.ElementType, visited, queue);
                continue;
            }

            if (current is not INamedTypeSymbol named)
            {
                continue;
            }

            foreach (ITypeSymbol typeArg in named.TypeArguments)
            {
                EnqueueType(typeArg, visited, queue);
            }

            if (SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, currentAssembly) &&
                HasAttribute(named, AttributeMetadataName) &&
                !HasExplicitJsonConverterAttribute(named) &&
                !coveredTypes.Contains(named))
            {
                string key = named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (reported.Add(key))
                {
                    Location location = named.Locations.Length > 0 ? named.Locations[0] : fallbackLocation;
                    findings.Add(new SameAssemblyDiagnostic(named.Name, contextSymbol.Name, location));
                }

                continue;
            }

            if (IsSystemNamespace(named.ContainingNamespace))
            {
                continue;
            }

            foreach (ISymbol member in named.GetMembers())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                if (member is IPropertySymbol property && !property.IsIndexer && property.GetMethod is not null)
                {
                    EnqueueType(property.Type, visited, queue);
                }
                else if (member is IFieldSymbol field)
                {
                    EnqueueType(field.Type, visited, queue);
                }
            }
        }

        return findings.Count == 0 ? ImmutableArray<SameAssemblyDiagnostic>.Empty : findings.ToImmutable();
    }

    private static bool InspectContextConverters(INamedTypeSymbol contextSymbol, out HashSet<ITypeSymbol> coveredTypes)
    {
        coveredTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);

        foreach (AttributeData attr in contextSymbol.GetAttributes())
        {
            if (attr.AttributeClass is null ||
                !string.Equals(BuildMetadataName(attr.AttributeClass), JsonSourceGenerationOptionsMetadataName, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
            {
                if (!string.Equals(namedArg.Key, "Converters", StringComparison.Ordinal) ||
                    namedArg.Value.Kind != TypedConstantKind.Array)
                {
                    continue;
                }

                foreach (TypedConstant element in namedArg.Value.Values)
                {
                    if (element.Value is not INamedTypeSymbol converterType)
                    {
                        continue;
                    }

                    if (InheritsOrEquals(converterType, JsonConverterFactoryMetadataName))
                    {
                        return false;
                    }

                    if (TryExtractConverterTargetType(converterType, out ITypeSymbol? targetType))
                    {
                        coveredTypes.Add(targetType!);
                    }
                }
            }
        }

        return true;
    }

    private static bool TryExtractConverterTargetType(INamedTypeSymbol converterType, out ITypeSymbol? targetType)
    {
        INamedTypeSymbol? current = converterType;
        while (current is not null)
        {
            if (current.Arity == 1 &&
                (string.Equals(BuildMetadataName(current.OriginalDefinition), StronglyTypedIdJsonConverterMetadataName, StringComparison.Ordinal) ||
                 string.Equals(BuildMetadataName(current.OriginalDefinition), JsonConverterOfTMetadataName, StringComparison.Ordinal)))
            {
                targetType = current.TypeArguments[0];
                return true;
            }

            current = current.BaseType;
        }

        targetType = null;
        return false;
    }

    private static bool HasAttribute(INamedTypeSymbol symbol, string metadataName)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass is not null &&
                string.Equals(BuildMetadataName(attr.AttributeClass), metadataName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSystemNamespace(INamespaceSymbol? ns)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return false;
        }

        string display = ns.ToDisplayString();
        return string.Equals(display, "System", StringComparison.Ordinal)
            || display.StartsWith("System.", StringComparison.Ordinal);
    }

    private static void EnqueueType(ITypeSymbol type, HashSet<ITypeSymbol> visited, Queue<ITypeSymbol> queue)
    {
        if (visited.Count >= MaxTypeGraphNodes)
        {
            return;
        }

        if (visited.Add(type))
        {
            queue.Enqueue(type);
        }
    }

    private static void EmitSameAssemblyDiagnostics(SourceProductionContext context, ImmutableArray<SameAssemblyDiagnostic> findings)
    {
        foreach (SameAssemblyDiagnostic finding in findings)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                s_sameAssemblyJsonContextDescriptor,
                finding.Location,
                finding.IdTypeName,
                finding.ContextTypeName));
        }
    }

    private static bool IsPartial(TypeDeclarationSyntax syntax)
    {
        foreach (SyntaxToken modifier in syntax.Modifiers)
        {
            if (modifier.IsKind(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasValueStringProperty(INamedTypeSymbol symbol)
    {
        foreach (ISymbol member in symbol.GetMembers("Value"))
        {
            if (member is IPropertySymbol prop &&
                !prop.IsStatic &&
                prop.Type.SpecialType == SpecialType.System_String)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSingleStringConstructor(INamedTypeSymbol symbol)
    {
        foreach (IMethodSymbol ctor in symbol.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 1 &&
                ctor.Parameters[0].Type.SpecialType == SpecialType.System_String &&
                ctor.DeclaredAccessibility is not Accessibility.Private)
            {
                return true;
            }
        }

        return false;
    }

    private static string? ValidateContainingTypes(INamedTypeSymbol symbol)
    {
        INamedTypeSymbol? current = symbol.ContainingType;
        while (current is not null)
        {
            if (current.Arity != 0)
            {
                return $"containing type '{current.Name}' must not be generic";
            }

            bool allPartial = true;
            foreach (SyntaxReference syntaxRef in current.DeclaringSyntaxReferences)
            {
                if (syntaxRef.GetSyntax() is TypeDeclarationSyntax parentSyntax && !IsPartial(parentSyntax))
                {
                    allPartial = false;
                    break;
                }
            }

            if (!allPartial)
            {
                return $"containing type '{current.Name}' must include the 'partial' modifier";
            }

            current = current.ContainingType;
        }

        return null;
    }

    private static int CountContainingTypes(INamedTypeSymbol symbol)
    {
        int count = 0;
        INamedTypeSymbol? current = symbol.ContainingType;
        while (current is not null)
        {
            count++;
            current = current.ContainingType;
        }

        return count;
    }

    private static string BuildContainingHeaders(INamedTypeSymbol symbol)
    {
        Stack<INamedTypeSymbol> stack = new();
        INamedTypeSymbol? current = symbol.ContainingType;
        while (current is not null)
        {
            stack.Push(current);
            current = current.ContainingType;
        }

        if (stack.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        while (stack.Count > 0)
        {
            INamedTypeSymbol parent = stack.Pop();
            string kind = parent.IsRecord
                ? (parent.TypeKind == TypeKind.Struct ? "record struct" : "record")
                : parent.TypeKind switch
                {
                    TypeKind.Struct => "struct",
                    TypeKind.Interface => "interface",
                    _ => "class",
                };

            string readOnlyModifier = parent.IsReadOnly && parent.TypeKind == TypeKind.Struct
                ? "readonly "
                : string.Empty;

            sb.Append("partial ")
                .Append(readOnlyModifier)
                .Append(kind)
                .Append(' ')
                .Append(parent.Name)
                .Append('\n');
        }

        return sb.ToString();
    }

    private static string BuildHintName(INamedTypeSymbol symbol)
    {
        Stack<string> parts = new();
        INamedTypeSymbol? current = symbol;
        while (current is not null)
        {
            parts.Push(current.Name);
            current = current.ContainingType;
        }

        StringBuilder sb = new();
        if (!symbol.ContainingNamespace.IsGlobalNamespace)
        {
            sb.Append(symbol.ContainingNamespace.ToDisplayString()).Append('.');
        }

        bool first = true;
        while (parts.Count > 0)
        {
            if (!first)
            {
                sb.Append('.');
            }

            sb.Append(parts.Pop());
            first = false;
        }

        sb.Append(".StronglyTypedId.g.cs");
        return sb.ToString();
    }

    private static string FormatAccessibility(Accessibility accessibility)
        => accessibility.ToString() switch
        {
            "Public" => "public",
            "Internal" => "internal",
            "Protected" => "protected",
            "ProtectedOrInternal" => "protected internal",
            "ProtectedAndInternal" => "private protected",
            "Private" => "private",
            _ => "internal",
        };

    private static void Emit(SourceProductionContext context, TargetResult result)
    {
        if (result.DiagnosticTarget is not null && result.DiagnosticReason is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                s_invalidTargetDescriptor,
                result.DiagnosticLocation ?? Location.None,
                result.DiagnosticTarget,
                result.DiagnosticReason));
            return;
        }

        if (result.Model is not { } model)
        {
            return;
        }

        string source = RenderSource(model);
        context.AddSource(model.HintName, SourceText.From(source, Encoding.UTF8));
    }

    private static string RenderSource(TargetModel model)
    {
        StringBuilder sb = new(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        string indent = string.Empty;
        if (model.NamespaceName.Length > 0)
        {
            sb.Append("namespace ").Append(model.NamespaceName).AppendLine(";");
            sb.AppendLine();
        }

        if (model.ContainingHeaders.Length > 0)
        {
            string[] lines = model.ContainingHeaders.Split(['\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (string header in lines)
            {
                sb.Append(indent).AppendLine(header);
                sb.Append(indent).AppendLine("{");
                indent += "    ";
            }
        }

        RenderStruct(sb, indent, model);

        for (int i = 0; i < model.ContainingDepth; i++)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.Append(indent).AppendLine("}");
        }

        return sb.ToString();
    }

    private static void RenderStruct(StringBuilder sb, string indent, TargetModel model)
    {
        string name = model.TypeName;
        string i1 = indent + "    ";
        string i2 = i1 + "    ";
        string i3 = i2 + "    ";

        if (!model.HasExplicitJsonConverter)
        {
            sb.Append(indent)
                .Append("[global::System.Text.Json.Serialization.JsonConverter(typeof(global::AgentSdk.Abstractions.Identifiers.StronglyTypedIdJsonConverter<")
                .Append(name)
                .AppendLine(">))]");
        }

        sb.Append(indent)
            .Append(model.Accessibility)
            .Append(" readonly partial record struct ")
            .Append(name)
            .Append(" : global::AgentSdk.Abstractions.Identifiers.IStronglyTypedId<")
            .Append(name)
            .Append(">, global::System.ISpanParsable<")
            .Append(name)
            .Append(">, global::System.ISpanFormattable, global::System.IUtf8SpanFormattable")
            .AppendLine();
        sb.Append(indent).AppendLine("{");

        // Parse(string, IFormatProvider?)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).Append("public static ").Append(name).AppendLine(" Parse(string s, global::System.IFormatProvider? provider)");
        sb.Append(i1).AppendLine("{");
        sb.Append(i2).AppendLine("global::System.ArgumentNullException.ThrowIfNull(s);");
        sb.Append(i2).AppendLine("if (!IsValidCore(global::System.MemoryExtensions.AsSpan(s)))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).Append("throw new global::System.FormatException(\"Value is not a valid ").Append(name).AppendLine(".\");");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        sb.Append(i2).Append("return new ").Append(name).AppendLine("(s);");
        sb.Append(i1).AppendLine("}");
        sb.AppendLine();

        // TryParse(string?, IFormatProvider?, out T)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).Append("public static bool TryParse([global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? s, global::System.IFormatProvider? provider, out ").Append(name).AppendLine(" result)");
        sb.Append(i1).AppendLine("{");
        sb.Append(i2).AppendLine("if (s is null || !IsValidCore(global::System.MemoryExtensions.AsSpan(s)))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).AppendLine("result = default;");
        sb.Append(i3).AppendLine("return false;");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        sb.Append(i2).Append("result = new ").Append(name).AppendLine("(s);");
        sb.Append(i2).AppendLine("return true;");
        sb.Append(i1).AppendLine("}");
        sb.AppendLine();

        // Parse(ReadOnlySpan<char>, IFormatProvider?)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).Append("public static ").Append(name).AppendLine(" Parse(global::System.ReadOnlySpan<char> s, global::System.IFormatProvider? provider)");
        sb.Append(i1).AppendLine("{");
        sb.Append(i2).AppendLine("if (!IsValidCore(s))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).Append("throw new global::System.FormatException(\"Value is not a valid ").Append(name).AppendLine(".\");");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        sb.Append(i2).Append("return new ").Append(name).AppendLine("(s.ToString());");
        sb.Append(i1).AppendLine("}");
        sb.AppendLine();

        // TryParse(ReadOnlySpan<char>, IFormatProvider?, out T)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).Append("public static bool TryParse(global::System.ReadOnlySpan<char> s, global::System.IFormatProvider? provider, out ").Append(name).AppendLine(" result)");
        sb.Append(i1).AppendLine("{");
        sb.Append(i2).AppendLine("if (!IsValidCore(s))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).AppendLine("result = default;");
        sb.Append(i3).AppendLine("return false;");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        sb.Append(i2).Append("result = new ").Append(name).AppendLine("(s.ToString());");
        sb.Append(i2).AppendLine("return true;");
        sb.Append(i1).AppendLine("}");
        sb.AppendLine();

        // TryParseUtf8(ReadOnlySpan<byte>, out T)
        if (!model.HasExplicitTryParseUtf8)
        {
            sb.Append(i1).AppendLine("/// <inheritdoc />");
            sb.Append(i1).Append("public static bool TryParseUtf8(global::System.ReadOnlySpan<byte> utf8, out ").Append(name).AppendLine(" result)");
            sb.Append(i1).AppendLine("{");
            if (model.ValidateIdentifier)
            {
                sb.Append(i2).AppendLine("if (!global::AgentSdk.Abstractions.Identifiers.IdentifierGuard.IsValidUtf8(utf8))");
                sb.Append(i2).AppendLine("{");
                sb.Append(i3).AppendLine("result = default;");
                sb.Append(i3).AppendLine("return false;");
                sb.Append(i2).AppendLine("}");
                sb.AppendLine();
                sb.Append(i2).Append("result = new ").Append(name).AppendLine("(global::System.Text.Encoding.ASCII.GetString(utf8));");
                sb.Append(i2).AppendLine("return true;");
            }
            else
            {
                sb.Append(i2).AppendLine("if (utf8.IsEmpty)");
                sb.Append(i2).AppendLine("{");
                sb.Append(i3).AppendLine("result = default;");
                sb.Append(i3).AppendLine("return false;");
                sb.Append(i2).AppendLine("}");
                sb.AppendLine();
                sb.Append(i2).AppendLine("string decoded = global::System.Text.Encoding.UTF8.GetString(utf8);");
                sb.Append(i2).AppendLine("if (string.IsNullOrWhiteSpace(decoded))");
                sb.Append(i2).AppendLine("{");
                sb.Append(i3).AppendLine("result = default;");
                sb.Append(i3).AppendLine("return false;");
                sb.Append(i2).AppendLine("}");
                sb.AppendLine();
                sb.Append(i2).Append("result = new ").Append(name).AppendLine("(decoded);");
                sb.Append(i2).AppendLine("return true;");
            }

            sb.Append(i1).AppendLine("}");
            sb.AppendLine();
        }

        // ToString(string?, IFormatProvider?)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).AppendLine("public string ToString(string? format, global::System.IFormatProvider? formatProvider) => Value ?? string.Empty;");
        sb.AppendLine();

        // TryFormat(Span<char>, out int, ReadOnlySpan<char>, IFormatProvider?)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).AppendLine("public bool TryFormat(global::System.Span<char> destination, out int charsWritten, global::System.ReadOnlySpan<char> format, global::System.IFormatProvider? provider)");
        sb.Append(i1).AppendLine("{");
        sb.Append(i2).AppendLine("string? value = Value;");
        sb.Append(i2).AppendLine("if (string.IsNullOrEmpty(value))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).AppendLine("charsWritten = 0;");
        sb.Append(i3).AppendLine("return true;");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        sb.Append(i2).AppendLine("if (global::System.MemoryExtensions.AsSpan(value).TryCopyTo(destination))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).AppendLine("charsWritten = value.Length;");
        sb.Append(i3).AppendLine("return true;");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        sb.Append(i2).AppendLine("charsWritten = 0;");
        sb.Append(i2).AppendLine("return false;");
        sb.Append(i1).AppendLine("}");
        sb.AppendLine();

        // TryFormat(Span<byte>, out int, ReadOnlySpan<char>, IFormatProvider?)
        sb.Append(i1).AppendLine("/// <inheritdoc />");
        sb.Append(i1).AppendLine("public bool TryFormat(global::System.Span<byte> utf8Destination, out int bytesWritten, global::System.ReadOnlySpan<char> format, global::System.IFormatProvider? provider)");
        sb.Append(i1).AppendLine("{");
        sb.Append(i2).AppendLine("string? value = Value;");
        sb.Append(i2).AppendLine("if (string.IsNullOrEmpty(value))");
        sb.Append(i2).AppendLine("{");
        sb.Append(i3).AppendLine("bytesWritten = 0;");
        sb.Append(i3).AppendLine("return true;");
        sb.Append(i2).AppendLine("}");
        sb.AppendLine();
        if (model.ValidateIdentifier)
        {
            sb.Append(i2).AppendLine("if (utf8Destination.Length < value.Length)");
            sb.Append(i2).AppendLine("{");
            sb.Append(i3).AppendLine("bytesWritten = 0;");
            sb.Append(i3).AppendLine("return false;");
            sb.Append(i2).AppendLine("}");
            sb.AppendLine();
            sb.Append(i2).AppendLine("if (global::System.Text.Ascii.FromUtf16(global::System.MemoryExtensions.AsSpan(value), utf8Destination, out bytesWritten) == global::System.Buffers.OperationStatus.Done)");
            sb.Append(i2).AppendLine("{");
            sb.Append(i3).AppendLine("return true;");
            sb.Append(i2).AppendLine("}");
            sb.AppendLine();
        }

        sb.Append(i2).AppendLine("return global::System.Text.Encoding.UTF8.TryGetBytes(global::System.MemoryExtensions.AsSpan(value), utf8Destination, out bytesWritten);");
        sb.Append(i1).AppendLine("}");
        sb.AppendLine();

        // IsValidCore helper
        sb.Append(i1).AppendLine("private static bool IsValidCore(global::System.ReadOnlySpan<char> value)");
        sb.Append(i1).AppendLine("{");
        if (model.ValidateIdentifier)
        {
            sb.Append(i2).AppendLine("return global::AgentSdk.Abstractions.Identifiers.IdentifierGuard.IsValid(value);");
        }
        else
        {
            sb.Append(i2).AppendLine("return !value.IsEmpty && !global::System.MemoryExtensions.IsWhiteSpace(value);");
        }

        sb.Append(i1).AppendLine("}");
        sb.Append(indent).AppendLine("}");
    }

    private sealed record TargetModel(
        string HintName,
        string NamespaceName,
        string TypeName,
        string Accessibility,
        bool ValidateIdentifier,
        bool HasExplicitJsonConverter,
        bool HasExplicitTryParseUtf8,
        string ContainingHeaders,
        int ContainingDepth);

    private readonly record struct SameAssemblyDiagnostic(
        string IdTypeName,
        string ContextTypeName,
        Location Location);

    private readonly record struct TargetResult(
        TargetModel? Model,
        string? DiagnosticTarget,
        string? DiagnosticReason,
        Location? DiagnosticLocation)
    {
        public static TargetResult None => default;

        public static TargetResult Valid(TargetModel model) => new(model, null, null, null);

        public static TargetResult Error(string target, string reason, Location location) => new(null, target, reason, location);
    }
}
