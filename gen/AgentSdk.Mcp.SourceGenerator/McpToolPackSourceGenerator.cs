using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AgentSdk.Mcp.SourceGenerator;

/// <summary>
/// Incremental Roslyn source generator for <c>[GeneratedMcpToolPack]</c>.
/// Computes canonical compact JSON Schemas at compile time, emits zero-reflection
/// typed argument binders, and generates <c>ICustomMcpTool</c> adapters.
/// </summary>
[Generator]
public sealed class McpToolPackSourceGenerator : IIncrementalGenerator
{
    private const string ToolPackAttrName = "AgentSdk.Mcp.GeneratedMcpToolPackAttribute";
    private const string McpToolAttrName = "AgentSdk.Mcp.McpToolAttribute";
    private const string McpToolParamAttrName = "AgentSdk.Mcp.McpToolParamAttribute";
    private const string SessionIdTypeName = "AgentSdk.Abstractions.Identifiers.SessionId";
    private const string CancellationTokenTypeName = "System.Threading.CancellationToken";
    private const string ToolCallResultTypeName = "AgentSdk.Mcp.McpToolCallResult";
    private const string TaskTypeName = "System.Threading.Tasks.Task";
    private const string ValueTaskTypeName = "System.Threading.Tasks.ValueTask";

    private static readonly SymbolDisplayFormat s_typeFormat = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly DiagnosticDescriptor s_mustBePartial = new(
        "AGMCP001",
        "MCP tool pack must be partial",
        "Type '{0}' marked with [GeneratedMcpToolPack] must be declared partial",
        "AgentSdk.Mcp",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_duplicateToolName = new(
        "AGMCP002",
        "Duplicate MCP tool name",
        "Duplicate MCP tool name '{0}' in tool pack '{1}'",
        "AgentSdk.Mcp",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unsupportedParamType = new(
        "AGMCP003",
        "Unsupported MCP tool parameter type",
        "Parameter '{0}' of type '{1}' in MCP tool '{2}' is not supported",
        "AgentSdk.Mcp",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<PackModel?> packs = context.SyntaxProvider.ForAttributeWithMetadataName(
            ToolPackAttrName,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, _) => ExtractPackModel(ctx));

        context.RegisterSourceOutput(
            packs,
            static (spc, pack) => EmitPack(spc, pack));
    }

    private static PackModel? ExtractPackModel(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetNode is not ClassDeclarationSyntax classSyntax ||
            context.TargetSymbol is not INamedTypeSymbol classSymbol)
        {
            return null;
        }

        List<DiagModel> diagnostics = new();
        Location classLocation = classSyntax.Identifier.GetLocation();

        bool isPartial = classSyntax.Modifiers.Any(SyntaxKind.PartialKeyword);
        if (!isPartial)
        {
            diagnostics.Add(new DiagModel("AGMCP001", classSymbol.Name, null, null, classLocation));
        }

        List<ContainingTypeModel> parents = new();
        for (INamedTypeSymbol? parent = classSymbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            bool parentPartial = IsTypePartial(parent);
            if (!parentPartial && isPartial)
            {
                diagnostics.Add(new DiagModel("AGMCP001", parent.Name, null, null, classLocation));
            }

            parents.Add(new ContainingTypeModel(
                parent.Name,
                GetTypeKeyword(parent),
                GetAccessibilityKeyword(parent.DeclaredAccessibility),
                parent.IsStatic,
                parentPartial));
        }

        parents.Reverse();

        Dictionary<string, DtoModel> dtoRegistry = new(StringComparer.Ordinal);
        List<ToolModel> tools = new();
        HashSet<string> seenToolNames = new(StringComparer.Ordinal);
        HashSet<string> seenConstNames = new(StringComparer.Ordinal);

        foreach (ISymbol member in classSymbol.GetMembers())
        {
            if (member is not IMethodSymbol method)
            {
                continue;
            }

            AttributeData? toolAttr = FindAttribute(method, McpToolAttrName);
            if (toolAttr is null)
            {
                continue;
            }

            ToolModel? tool = ExtractToolModel(method, toolAttr, classSymbol.Name, seenToolNames, seenConstNames, dtoRegistry, diagnostics);
            if (tool is not null)
            {
                tools.Add(tool);
            }
        }

        string? ns = classSymbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : classSymbol.ContainingNamespace.ToDisplayString();

        return new PackModel(
            HintName: BuildHintName(classSymbol),
            Namespace: ns,
            ContainingTypes: parents.ToImmutableArray(),
            ClassName: classSymbol.Name,
            Accessibility: GetAccessibilityKeyword(classSymbol.DeclaredAccessibility),
            IsStatic: classSymbol.IsStatic,
            Tools: tools.ToImmutableArray(),
            Dtos: dtoRegistry.Values.OrderBy(static d => d.SafeName, StringComparer.Ordinal).ToImmutableArray(),
            Diagnostics: diagnostics.ToImmutableArray());
    }

    private static ToolModel? ExtractToolModel(
        IMethodSymbol method,
        AttributeData toolAttr,
        string packName,
        HashSet<string> seenToolNames,
        HashSet<string> seenConstNames,
        Dictionary<string, DtoModel> dtoRegistry,
        List<DiagModel> diagnostics)
    {
        Location methodLocation = toolAttr.ApplicationSyntaxReference?.GetSyntax().GetLocation()
            ?? method.Locations.FirstOrDefault()
            ?? Location.None;

        string toolName = toolAttr.ConstructorArguments.Length > 0 && toolAttr.ConstructorArguments[0].Value is string n
            ? n
            : method.Name;
        string description = toolAttr.ConstructorArguments.Length > 1 && toolAttr.ConstructorArguments[1].Value is string d
            ? d
            : string.Empty;

        if (!seenToolNames.Add(toolName))
        {
            diagnostics.Add(new DiagModel("AGMCP002", toolName, packName, null, methodLocation));
            return null;
        }

        string pascalName = ToPascalIdentifier(toolName);
        if (!seenConstNames.Add(pascalName))
        {
            pascalName = method.Name;
            seenConstNames.Add(pascalName);
        }

        (ReturnKind returnKind, bool isCustomExecutable) = ClassifyReturnType(method.ReturnType);
        bool hasLeadingSessionId = method.Parameters.Length > 0
            && string.Equals(method.Parameters[0].Type.ToDisplayString(), SessionIdTypeName, StringComparison.Ordinal);
        bool hasTrailingCancellationToken = method.Parameters.Length > (hasLeadingSessionId ? 1 : 0)
            && string.Equals(method.Parameters[method.Parameters.Length - 1].Type.ToDisplayString(), CancellationTokenTypeName, StringComparison.Ordinal);

        int startIdx = hasLeadingSessionId ? 1 : 0;
        int endIdx = method.Parameters.Length - (hasTrailingCancellationToken ? 1 : 0);

        List<ParamModel> parameters = new();
        for (int i = startIdx; i < endIdx; i++)
        {
            IParameterSymbol param = method.Parameters[i];
            ParamModel? model = ExtractParamModel(param, toolName, dtoRegistry, new HashSet<string>(StringComparer.Ordinal), diagnostics);
            if (model is null)
            {
                return null;
            }

            parameters.Add(model);
        }

        string schemaJson = BuildObjectSchemaJson(parameters, dtoRegistry);
        ToolAnnotationsModel? annotations = ReadToolAnnotations(toolAttr);

        return new ToolModel(
            ToolName: toolName,
            Description: description,
            MethodName: method.Name,
            PascalName: pascalName,
            IsStatic: method.IsStatic,
            HasLeadingSessionId: hasLeadingSessionId,
            HasTrailingCancellationToken: hasTrailingCancellationToken,
            ReturnKind: returnKind,
            IsCustomExecutable: isCustomExecutable,
            Parameters: parameters.ToImmutableArray(),
            InputSchemaJson: schemaJson,
            Annotations: annotations);
    }

    private static (ReturnKind Kind, bool IsExecutable) ClassifyReturnType(ITypeSymbol returnType)
    {
        string display = returnType.ToDisplayString();
        if (string.Equals(display, ToolCallResultTypeName, StringComparison.Ordinal))
        {
            return (ReturnKind.SyncResult, true);
        }

        if (returnType is INamedTypeSymbol named && named.IsGenericType && named.TypeArguments.Length == 1)
        {
            string argDisplay = named.TypeArguments[0].ToDisplayString();
            if (string.Equals(argDisplay, ToolCallResultTypeName, StringComparison.Ordinal))
            {
                string genericDef = named.ConstructedFrom.ToDisplayString();
                if (genericDef.StartsWith(TaskTypeName + "<", StringComparison.Ordinal))
                {
                    return (ReturnKind.TaskResult, true);
                }

                if (genericDef.StartsWith(ValueTaskTypeName + "<", StringComparison.Ordinal))
                {
                    return (ReturnKind.ValueTaskResult, true);
                }
            }
        }

        return (ReturnKind.SchemaOnly, false);
    }

    private static ParamModel? ExtractParamModel(
        IParameterSymbol param,
        string toolName,
        Dictionary<string, DtoModel> dtoRegistry,
        HashSet<string> activeTypes,
        List<DiagModel> diagnostics)
    {
        AttributeData? paramAttr = FindAttribute(param, McpToolParamAttrName);
        ParamMetadata meta = ReadParamMetadata(paramAttr);
        string jsonName = !string.IsNullOrEmpty(meta.NameOverride) ? meta.NameOverride! : param.Name;
        Location paramLoc = param.Locations.FirstOrDefault() ?? Location.None;

        TypeSpec? typeSpec = AnalyzeType(param.Type, jsonName, toolName, paramLoc, dtoRegistry, activeTypes, diagnostics);
        if (typeSpec is null)
        {
            return null;
        }

        bool isNullable = param.NullableAnnotation == NullableAnnotation.Annotated || typeSpec.IsNullableValueType;
        bool hasDefault = param.HasExplicitDefaultValue;
        DefaultValueModel? defaultVal = hasDefault ? FormatDefaultValue(param.ExplicitDefaultValue) : null;
        bool isRequired = !isNullable && !hasDefault;

        return new ParamModel(
            CsName: param.Name,
            JsonName: jsonName,
            CsTypeFull: param.Type.ToDisplayString(s_typeFormat),
            Type: typeSpec,
            IsNullable: isNullable,
            IsRequired: isRequired,
            HasExplicitDefault: hasDefault,
            DefaultValue: defaultVal,
            Description: meta.Description,
            Minimum: meta.Minimum,
            Maximum: meta.Maximum,
            AllowedValues: meta.AllowedValues);
    }

    private static TypeSpec? AnalyzeType(
        ITypeSymbol type,
        string paramName,
        string toolName,
        Location location,
        Dictionary<string, DtoModel> dtoRegistry,
        HashSet<string> activeTypes,
        List<DiagModel> diagnostics)
    {
        bool isNullableValueType = false;
        ITypeSymbol unwrapped = type;

        if (type is INamedTypeSymbol nullableNamed
            && nullableNamed.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && nullableNamed.TypeArguments.Length == 1)
        {
            isNullableValueType = true;
            unwrapped = nullableNamed.TypeArguments[0];
        }

        switch (unwrapped.SpecialType)
        {
            case SpecialType.System_String:
                return new TypeSpec(SchemaTypeKind.String, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
            case SpecialType.System_Boolean:
                return new TypeSpec(SchemaTypeKind.Boolean, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
            case SpecialType.System_Int32:
                return new TypeSpec(SchemaTypeKind.Int32, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
            case SpecialType.System_Int64:
                return new TypeSpec(SchemaTypeKind.Int64, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
            case SpecialType.System_Double:
                return new TypeSpec(SchemaTypeKind.Double, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
            case SpecialType.System_Single:
                return new TypeSpec(SchemaTypeKind.Single, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
            case SpecialType.System_Decimal:
                return new TypeSpec(SchemaTypeKind.Decimal, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, null, CollectionKind.None, null);
        }

        if (TryGetCollectionElementType(unwrapped, out ITypeSymbol? elemType, out CollectionKind collKind))
        {
            TypeSpec? elemSpec = AnalyzeType(elemType!, paramName, toolName, location, dtoRegistry, activeTypes, diagnostics);
            if (elemSpec is null)
            {
                return null;
            }

            return new TypeSpec(SchemaTypeKind.Array, unwrapped.ToDisplayString(s_typeFormat), isNullableValueType, elemSpec, collKind, null);
        }

        if (unwrapped is INamedTypeSymbol namedDto && CanAnalyzeAsDto(namedDto))
        {
            string fullKey = namedDto.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!activeTypes.Add(fullKey))
            {
                diagnostics.Add(new DiagModel("AGMCP003", paramName, unwrapped.ToDisplayString(), toolName, location));
                return null;
            }

            try
            {
                if (!dtoRegistry.TryGetValue(fullKey, out DtoModel? dto))
                {
                    dto = ExtractDtoModel(namedDto, toolName, location, dtoRegistry, activeTypes, diagnostics);
                    if (dto is null)
                    {
                        return null;
                    }

                    dtoRegistry[fullKey] = dto;
                }

                return new TypeSpec(SchemaTypeKind.Object, fullKey, isNullableValueType, null, CollectionKind.None, dto.SafeName);
            }
            finally
            {
                activeTypes.Remove(fullKey);
            }
        }

        diagnostics.Add(new DiagModel("AGMCP003", paramName, type.ToDisplayString(), toolName, location));
        return null;
    }

    private static bool TryGetCollectionElementType(ITypeSymbol type, out ITypeSymbol? elementType, out CollectionKind kind)
    {
        if (type is IArrayTypeSymbol arrayType && arrayType.Rank == 1)
        {
            elementType = arrayType.ElementType;
            kind = CollectionKind.Array;
            return true;
        }

        if (type is INamedTypeSymbol named && named.IsGenericType && named.TypeArguments.Length == 1)
        {
            string defName = named.ConstructedFrom.ToDisplayString();
            if (string.Equals(defName, "System.Collections.Generic.IReadOnlyList<T>", StringComparison.Ordinal) ||
                string.Equals(defName, "System.Collections.Generic.IReadOnlyCollection<T>", StringComparison.Ordinal) ||
                string.Equals(defName, "System.Collections.Generic.IList<T>", StringComparison.Ordinal) ||
                string.Equals(defName, "System.Collections.Generic.ICollection<T>", StringComparison.Ordinal) ||
                string.Equals(defName, "System.Collections.Generic.List<T>", StringComparison.Ordinal) ||
                string.Equals(defName, "System.Collections.Generic.IEnumerable<T>", StringComparison.Ordinal))
            {
                elementType = named.TypeArguments[0];
                kind = CollectionKind.List;
                return true;
            }
        }

        elementType = null;
        kind = CollectionKind.None;
        return false;
    }

    private static bool CanAnalyzeAsDto(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class
        && !type.IsAbstract
        && !type.IsStatic
        && type.SpecialType == SpecialType.None
        && !string.Equals(type.ToDisplayString(), "System.Object", StringComparison.Ordinal)
        && !string.Equals(type.ToDisplayString(), "System.DateTimeOffset", StringComparison.Ordinal)
        && !string.Equals(type.ToDisplayString(), "System.DateTime", StringComparison.Ordinal)
        && !string.Equals(type.ToDisplayString(), "System.TimeSpan", StringComparison.Ordinal)
        && !string.Equals(type.ToDisplayString(), "System.Guid", StringComparison.Ordinal)
        && !string.Equals(type.ToDisplayString(), "System.Uri", StringComparison.Ordinal)
        && !string.Equals(type.ToDisplayString(), "System.Text.Json.JsonElement", StringComparison.Ordinal);

    private static DtoModel? ExtractDtoModel(
        INamedTypeSymbol dtoType,
        string toolName,
        Location location,
        Dictionary<string, DtoModel> dtoRegistry,
        HashSet<string> activeTypes,
        List<DiagModel> diagnostics)
    {
        List<IPropertySymbol> props = new();
        foreach (ISymbol member in dtoType.GetMembers())
        {
            if (member is IPropertySymbol prop
                && prop.DeclaredAccessibility == Accessibility.Public
                && !prop.IsStatic
                && !prop.IsIndexer
                && prop.GetMethod is not null
                && !string.Equals(prop.Name, "EqualityContract", StringComparison.Ordinal))
            {
                props.Add(prop);
            }
        }

        IMethodSymbol? primaryCtor = FindBestConstructor(dtoType, props);
        if (primaryCtor is not null)
        {
            List<ParamModel> ctorParams = new();
            foreach (IParameterSymbol param in primaryCtor.Parameters)
            {
                AttributeData? paramAttr = FindAttribute(param, McpToolParamAttrName);
                ParamMetadata meta = ReadParamMetadata(paramAttr);
                string jsonName = !string.IsNullOrEmpty(meta.NameOverride) ? meta.NameOverride! : ToCamelCase(param.Name);
                TypeSpec? typeSpec = AnalyzeType(param.Type, jsonName, toolName, location, dtoRegistry, activeTypes, diagnostics);
                if (typeSpec is null)
                {
                    return null;
                }

                bool isNullable = param.NullableAnnotation == NullableAnnotation.Annotated || typeSpec.IsNullableValueType;
                bool hasDefault = param.HasExplicitDefaultValue;
                DefaultValueModel? defaultVal = hasDefault ? FormatDefaultValue(param.ExplicitDefaultValue) : null;
                ctorParams.Add(new ParamModel(
                    CsName: param.Name,
                    JsonName: jsonName,
                    CsTypeFull: param.Type.ToDisplayString(s_typeFormat),
                    Type: typeSpec,
                    IsNullable: isNullable,
                    IsRequired: !isNullable && !hasDefault,
                    HasExplicitDefault: hasDefault,
                    DefaultValue: defaultVal,
                    Description: meta.Description,
                    Minimum: meta.Minimum,
                    Maximum: meta.Maximum,
                    AllowedValues: meta.AllowedValues));
            }

            return new DtoModel(
                SafeName: BuildSafeTypeName(dtoType),
                FullTypeName: dtoType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                UseConstructor: true,
                Members: ctorParams.ToImmutableArray());
        }

        bool hasParameterlessCtor = dtoType.InstanceConstructors.Any(static c =>
            c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length == 0);
        if (!hasParameterlessCtor || props.Count == 0)
        {
            diagnostics.Add(new DiagModel("AGMCP003", dtoType.Name, dtoType.ToDisplayString(), toolName, location));
            return null;
        }

        List<ParamModel> propModels = new();
        foreach (IPropertySymbol prop in props)
        {
            if (prop.SetMethod is null || prop.SetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            string jsonName = ToCamelCase(prop.Name);
            TypeSpec? typeSpec = AnalyzeType(prop.Type, jsonName, toolName, location, dtoRegistry, activeTypes, diagnostics);
            if (typeSpec is null)
            {
                return null;
            }

            bool isNullable = prop.NullableAnnotation == NullableAnnotation.Annotated || typeSpec.IsNullableValueType;
            propModels.Add(new ParamModel(
                CsName: prop.Name,
                JsonName: jsonName,
                CsTypeFull: prop.Type.ToDisplayString(s_typeFormat),
                Type: typeSpec,
                IsNullable: isNullable,
                IsRequired: !isNullable,
                HasExplicitDefault: false,
                DefaultValue: null,
                Description: null,
                Minimum: int.MinValue,
                Maximum: int.MaxValue,
                AllowedValues: null));
        }

        return new DtoModel(
            SafeName: BuildSafeTypeName(dtoType),
            FullTypeName: dtoType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            UseConstructor: false,
            Members: propModels.ToImmutableArray());
    }

    private static IMethodSymbol? FindBestConstructor(INamedTypeSymbol dtoType, List<IPropertySymbol> props)
    {
        if (props.Count == 0)
        {
            return null;
        }

        HashSet<string> propNames = new(props.Select(static p => p.Name), StringComparer.OrdinalIgnoreCase);
        IMethodSymbol? best = null;
        foreach (IMethodSymbol ctor in dtoType.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility != Accessibility.Public || ctor.Parameters.Length == 0)
            {
                continue;
            }

            bool allMatch = true;
            foreach (IParameterSymbol param in ctor.Parameters)
            {
                if (!propNames.Contains(param.Name))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch && (best is null || ctor.Parameters.Length > best.Parameters.Length))
            {
                best = ctor;
            }
        }

        return best;
    }

    private static void EmitPack(SourceProductionContext spc, PackModel? pack)
    {
        if (pack is null)
        {
            return;
        }

        bool hasFatal = false;
        foreach (DiagModel diag in pack.Diagnostics)
        {
            DiagnosticDescriptor descriptor = diag.Id switch
            {
                "AGMCP001" => s_mustBePartial,
                "AGMCP002" => s_duplicateToolName,
                _ => s_unsupportedParamType,
            };

            object?[] args = diag.Id switch
            {
                "AGMCP001" => [diag.Arg1],
                "AGMCP002" => [diag.Arg1, diag.Arg2],
                _ => [diag.Arg1, diag.Arg2, diag.Arg3],
            };

            spc.ReportDiagnostic(Diagnostic.Create(descriptor, diag.Location, args));
            if (string.Equals(diag.Id, "AGMCP001", StringComparison.Ordinal))
            {
                hasFatal = true;
            }
        }

        if (hasFatal)
        {
            return;
        }

        string source = GenerateSource(pack);
        spc.AddSource($"{pack.HintName}.McpToolPack.g.cs", SourceText.From(source, Encoding.UTF8));
    }

    private static string GenerateSource(PackModel pack)
    {
        StringBuilder sb = new(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        sb.AppendLine("#pragma warning disable MA0048");
        sb.AppendLine("#pragma warning disable MA0051");
        sb.AppendLine("#pragma warning disable CA1031");
        sb.AppendLine();

        if (pack.Namespace is not null)
        {
            sb.Append("namespace ").Append(pack.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        string indent = string.Empty;
        foreach (ContainingTypeModel parent in pack.ContainingTypes)
        {
            sb.Append(indent)
                .Append(parent.Accessibility)
                .Append(parent.IsStatic ? " static" : string.Empty)
                .Append(" partial ")
                .Append(parent.Keyword)
                .Append(' ')
                .AppendLine(parent.Name);
            sb.Append(indent).AppendLine("{");
            indent += "    ";
        }

        sb.Append(indent)
            .Append(pack.Accessibility)
            .Append(pack.IsStatic ? " static" : string.Empty)
            .Append(" partial class ")
            .AppendLine(pack.ClassName);
        sb.Append(indent).AppendLine("{");
        string m = indent + "    ";

        // 1. Canonical JSON Schema constants
        foreach (ToolModel tool in pack.Tools)
        {
            sb.Append(m)
                .Append(pack.Accessibility)
                .Append(" const string ")
                .Append(tool.PascalName)
                .Append("InputSchemaJson = ")
                .Append(ToCSharpLiteral(tool.InputSchemaJson))
                .AppendLine(";");
        }

        if (pack.Tools.Length > 0)
        {
            sb.AppendLine();
        }

        // 2. Typed zero-reflection argument binders (dictionary + JsonElement overloads)
        foreach (ToolModel tool in pack.Tools)
        {
            EmitToolBinders(sb, m, pack.Accessibility, tool, pack.Dtos);
        }

        // 3. Nested DTO binders
        foreach (DtoModel dto in pack.Dtos)
        {
            EmitDtoBinder(sb, m, dto, pack.Dtos);
        }

        // 4. CreateCustomTools() and zero-reflection ICustomMcpTool adapters
        ImmutableArray<ToolModel> execTools = pack.Tools.Where(static t => t.IsCustomExecutable).ToImmutableArray();
        if (execTools.Length > 0)
        {
            bool allStatic = execTools.All(static t => t.IsStatic);
            EmitCustomToolAdapters(sb, m, pack.Accessibility, pack.ClassName, allStatic, execTools);
        }

        sb.Append(indent).AppendLine("}");

        for (int i = pack.ContainingTypes.Length - 1; i >= 0; i--)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.Append(indent).AppendLine("}");
        }

        return sb.ToString();
    }

    private static void EmitToolBinders(
        StringBuilder sb,
        string indent,
        string accessibility,
        ToolModel tool,
        ImmutableArray<DtoModel> dtos)
    {
        // Dictionary overload
        sb.Append(indent)
            .Append(accessibility)
            .Append(" static void Bind")
            .Append(tool.MethodName)
            .Append("Args(global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Text.Json.JsonElement>? arguments");
        foreach (ParamModel p in tool.Parameters)
        {
            sb.Append(", out ").Append(p.CsTypeFull).Append(' ').Append(p.CsName);
        }

        sb.AppendLine(")");
        sb.Append(indent).AppendLine("{");
        foreach (ParamModel p in tool.Parameters)
        {
            EmitBindParamFromDictionary(sb, indent + "    ", p, dtos);
        }

        sb.Append(indent).AppendLine("}");
        sb.AppendLine();

        // JsonElement overload
        sb.Append(indent)
            .Append(accessibility)
            .Append(" static void Bind")
            .Append(tool.MethodName)
            .Append("Args(global::System.Text.Json.JsonElement arguments");
        foreach (ParamModel p in tool.Parameters)
        {
            sb.Append(", out ").Append(p.CsTypeFull).Append(' ').Append(p.CsName);
        }

        sb.AppendLine(")");
        sb.Append(indent).AppendLine("{");
        foreach (ParamModel p in tool.Parameters)
        {
            EmitBindParamFromElement(sb, indent + "    ", p, dtos, "arguments", isAssigningOut: true);
        }

        sb.Append(indent).AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitBindParamFromDictionary(StringBuilder sb, string indent, ParamModel p, ImmutableArray<DtoModel> dtos)
    {
        string propVar = $"__prop_{p.CsName}";
        sb.Append(indent)
            .Append("global::System.Text.Json.JsonElement ")
            .Append(propVar)
            .Append(" = default; bool __has_")
            .Append(p.CsName)
            .Append(" = arguments is not null && arguments.TryGetValue(")
            .Append(ToCSharpLiteral(p.JsonName))
            .Append(", out ")
            .Append(propVar)
            .AppendLine(");");
        EmitBindValueFromPropVar(sb, indent, p, dtos, $"__has_{p.CsName}", propVar, p.CsName);
    }

    private static void EmitBindParamFromElement(
        StringBuilder sb,
        string indent,
        ParamModel p,
        ImmutableArray<DtoModel> dtos,
        string objExpr,
        bool isAssigningOut)
    {
        string propVar = $"__prop_{p.CsName}";
        sb.Append(indent)
            .Append("global::System.Text.Json.JsonElement ")
            .Append(propVar)
            .Append(" = default; bool __has_")
            .Append(p.CsName)
            .Append(" = ")
            .Append(objExpr)
            .Append(".ValueKind == global::System.Text.Json.JsonValueKind.Object && ")
            .Append(objExpr)
            .Append(".TryGetProperty(")
            .Append(ToCSharpLiteral(p.JsonName))
            .Append("u8, out ")
            .Append(propVar)
            .AppendLine(");");
        string targetVar = isAssigningOut ? p.CsName : $"__val_{p.CsName}";
        if (!isAssigningOut)
        {
            sb.Append(indent).Append(p.CsTypeFull).Append(' ').Append(targetVar).AppendLine(";");
        }

        EmitBindValueFromPropVar(sb, indent, p, dtos, $"__has_{p.CsName}", propVar, targetVar);
    }

    private static void EmitBindValueFromPropVar(
        StringBuilder sb,
        string indent,
        ParamModel p,
        ImmutableArray<DtoModel> dtos,
        string hasVar,
        string propVar,
        string targetVar)
    {
        string nameLit = ToCSharpLiteral(p.JsonName);

        switch (p.Type.Kind)
        {
            case SchemaTypeKind.String:
                if (p.IsRequired)
                {
                    sb.Append(indent).Append("if (!").Append(hasVar).Append(" || ").Append(propVar)
                        .Append(".ValueKind != global::System.Text.Json.JsonValueKind.String || ").Append(propVar)
                        .Append(".GetString() is not { } __str_").Append(p.CsName).AppendLine(")");
                    sb.Append(indent).AppendLine("{");
                    sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Missing required string parameter '")
                        .Append(EscapeForMessage(p.JsonName)).Append("'.\", ").Append(nameLit).AppendLine(");");
                    sb.Append(indent).AppendLine("}");
                    EmitAllowedValuesCheck(sb, indent, p, $"__str_{p.CsName}");
                    sb.Append(indent).Append(targetVar).Append(" = __str_").Append(p.CsName).AppendLine(";");
                }
                else
                {
                    sb.Append(indent).Append(targetVar).Append(" = ").Append(hasVar).Append(" && ").Append(propVar)
                        .Append(".ValueKind == global::System.Text.Json.JsonValueKind.String ? ").Append(propVar)
                        .Append(".GetString() : ").Append(GetCsDefaultExpr(p)).AppendLine(";");
                    EmitAllowedValuesCheck(sb, indent, p, targetVar);
                }

                break;

            case SchemaTypeKind.Boolean:
                if (p.IsRequired)
                {
                    sb.Append(indent).Append("if (!").Append(hasVar).Append(" || ").Append(propVar)
                        .Append(".ValueKind is not (global::System.Text.Json.JsonValueKind.True or global::System.Text.Json.JsonValueKind.False))");
                    sb.AppendLine();
                    sb.Append(indent).AppendLine("{");
                    sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Missing required boolean parameter '")
                        .Append(EscapeForMessage(p.JsonName)).Append("'.\", ").Append(nameLit).AppendLine(");");
                    sb.Append(indent).AppendLine("}");
                    sb.Append(indent).Append(targetVar).Append(" = ").Append(propVar).AppendLine(".GetBoolean();");
                }
                else
                {
                    sb.Append(indent).Append(targetVar).Append(" = ").Append(hasVar).Append(" && ").Append(propVar)
                        .Append(".ValueKind is global::System.Text.Json.JsonValueKind.True or global::System.Text.Json.JsonValueKind.False ? ")
                        .Append(propVar).Append(".GetBoolean() : ").Append(GetCsDefaultExpr(p)).AppendLine(";");
                }

                break;

            case SchemaTypeKind.Int32:
            case SchemaTypeKind.Int64:
            case SchemaTypeKind.Double:
            case SchemaTypeKind.Single:
            case SchemaTypeKind.Decimal:
                EmitBindNumber(sb, indent, p, hasVar, propVar, targetVar);
                break;

            case SchemaTypeKind.Array:
                EmitBindArray(sb, indent, p, dtos, hasVar, propVar, targetVar);
                break;

            case SchemaTypeKind.Object:
                EmitBindObject(sb, indent, p, hasVar, propVar, targetVar);
                break;
        }
    }

    private static void EmitBindNumber(
        StringBuilder sb,
        string indent,
        ParamModel p,
        string hasVar,
        string propVar,
        string targetVar)
    {
        string tryMethod = p.Type.Kind switch
        {
            SchemaTypeKind.Int32 => "TryGetInt32",
            SchemaTypeKind.Int64 => "TryGetInt64",
            SchemaTypeKind.Double => "TryGetDouble",
            SchemaTypeKind.Single => "TryGetSingle",
            _ => "TryGetDecimal",
        };
        string nameLit = ToCSharpLiteral(p.JsonName);
        string numVar = $"__num_{p.CsName}";

        if (p.IsRequired)
        {
            sb.Append(indent).Append("if (!").Append(hasVar).Append(" || ").Append(propVar)
                .Append(".ValueKind != global::System.Text.Json.JsonValueKind.Number || !").Append(propVar)
                .Append('.').Append(tryMethod).Append("(out ").Append(p.Type.ElementCsType).Append(' ').Append(numVar).AppendLine("))");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Missing required numeric parameter '")
                .Append(EscapeForMessage(p.JsonName)).Append("'.\", ").Append(nameLit).AppendLine(");");
            sb.Append(indent).AppendLine("}");
            EmitRangeCheck(sb, indent, p, numVar);
            sb.Append(indent).Append(targetVar).Append(" = ").Append(numVar).AppendLine(";");
        }
        else
        {
            sb.Append(indent).Append(targetVar).Append(" = ").Append(GetCsDefaultExpr(p)).AppendLine(";");
            sb.Append(indent).Append("if (").Append(hasVar).Append(" && ").Append(propVar)
                .Append(".ValueKind == global::System.Text.Json.JsonValueKind.Number && ").Append(propVar)
                .Append('.').Append(tryMethod).Append("(out ").Append(p.Type.ElementCsType).Append(' ').Append(numVar).AppendLine("))");
            sb.Append(indent).AppendLine("{");
            EmitRangeCheck(sb, indent + "    ", p, numVar);
            sb.Append(indent).Append("    ").Append(targetVar).Append(" = ").Append(numVar).AppendLine(";");
            sb.Append(indent).AppendLine("}");
        }
    }

    private static void EmitRangeCheck(StringBuilder sb, string indent, ParamModel p, string valueExpr)
    {
        bool hasMin = p.Minimum != int.MinValue;
        bool hasMax = p.Maximum != int.MaxValue;
        if (!hasMin && !hasMax)
        {
            return;
        }

        string nameLit = ToCSharpLiteral(p.JsonName);
        if (hasMin && hasMax)
        {
            sb.Append(indent).Append("if (").Append(valueExpr).Append(" < ").Append(p.Minimum.ToString(CultureInfo.InvariantCulture))
                .Append(" || ").Append(valueExpr).Append(" > ").Append(p.Maximum.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Parameter '")
                .Append(EscapeForMessage(p.JsonName)).Append("' must be between ")
                .Append(p.Minimum.ToString(CultureInfo.InvariantCulture)).Append(" and ")
                .Append(p.Maximum.ToString(CultureInfo.InvariantCulture)).Append(".\", ").Append(nameLit).AppendLine(");");
            sb.Append(indent).AppendLine("}");
        }
        else if (hasMin)
        {
            sb.Append(indent).Append("if (").Append(valueExpr).Append(" < ").Append(p.Minimum.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Parameter '")
                .Append(EscapeForMessage(p.JsonName)).Append("' must be >= ")
                .Append(p.Minimum.ToString(CultureInfo.InvariantCulture)).Append(".\", ").Append(nameLit).AppendLine(");");
            sb.Append(indent).AppendLine("}");
        }
        else
        {
            sb.Append(indent).Append("if (").Append(valueExpr).Append(" > ").Append(p.Maximum.ToString(CultureInfo.InvariantCulture)).AppendLine(")");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Parameter '")
                .Append(EscapeForMessage(p.JsonName)).Append("' must be <= ")
                .Append(p.Maximum.ToString(CultureInfo.InvariantCulture)).Append(".\", ").Append(nameLit).AppendLine(");");
            sb.Append(indent).AppendLine("}");
        }
    }

    private static void EmitAllowedValuesCheck(StringBuilder sb, string indent, ParamModel p, string valueExpr)
    {
        if (p.AllowedValues is not { Length: > 0 } allowed)
        {
            return;
        }

        string nameLit = ToCSharpLiteral(p.JsonName);
        sb.Append(indent).Append("if (");
        if (!p.IsRequired)
        {
            sb.Append(valueExpr).Append(" is not null && ");
        }

        for (int i = 0; i < allowed.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(" && ");
            }

            sb.Append("!string.Equals(").Append(valueExpr).Append(", ").Append(ToCSharpLiteral(allowed[i])).Append(", global::System.StringComparison.Ordinal)");
        }

        sb.AppendLine(")");
        sb.Append(indent).AppendLine("{");
        sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Parameter '")
            .Append(EscapeForMessage(p.JsonName)).Append("' must be one of: ")
            .Append(EscapeForMessage(string.Join(", ", allowed))).Append(".\", ").Append(nameLit).AppendLine(");");
        sb.Append(indent).AppendLine("}");
    }

    private static void EmitBindArray(
        StringBuilder sb,
        string indent,
        ParamModel p,
        ImmutableArray<DtoModel> dtos,
        string hasVar,
        string propVar,
        string targetVar)
    {
        TypeSpec elem = p.Type.Element!;
        string listVar = $"__list_{p.CsName}";
        string elemVar = $"__elem_{p.CsName}";
        string nameLit = ToCSharpLiteral(p.JsonName);
        string elemType = elem.ElementCsType;
        bool directObjectArray = p.Type.CollectionKind == CollectionKind.Array && elem.Kind == SchemaTypeKind.Object;
        string lenVar = $"__len_{p.CsName}";
        string arrVar = $"__arr_{p.CsName}";
        string idxVar = $"__idx_{p.CsName}";
        string convertExpr = p.Type.CollectionKind == CollectionKind.Array ? $"{listVar}.ToArray()" : listVar;

        if (p.IsRequired)
        {
            sb.Append(indent).Append("if (!").Append(hasVar).Append(" || ").Append(propVar)
                .AppendLine(".ValueKind != global::System.Text.Json.JsonValueKind.Array)");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Missing required '")
                .Append(EscapeForMessage(p.JsonName)).Append("' array parameter.\", ").Append(nameLit).AppendLine(");");
            sb.Append(indent).AppendLine("}");
            sb.Append(indent).Append("int ").Append(lenVar).Append(" = ").Append(propVar).AppendLine(".GetArrayLength();");
            if (directObjectArray)
            {
                sb.Append(indent).Append(elemType).Append("[] ").Append(arrVar).Append(" = ").Append(lenVar)
                    .Append(" == 0 ? [] : new ").Append(elemType).Append('[').Append(lenVar).AppendLine("];");
                sb.Append(indent).Append("int ").Append(idxVar).AppendLine(" = 0;");
                sb.Append(indent).Append("foreach (global::System.Text.Json.JsonElement ").Append(elemVar).Append(" in ").Append(propVar).AppendLine(".EnumerateArray())");
                sb.Append(indent).AppendLine("{");
                sb.Append(indent).Append("    ").Append(arrVar).Append('[').Append(idxVar).Append("++] = BindDto_").Append(elem.DtoSafeName).Append('(').Append(elemVar).AppendLine(");");
                sb.Append(indent).AppendLine("}");
                sb.Append(indent).Append(targetVar).Append(" = ").Append(arrVar).AppendLine(";");
            }
            else
            {
                sb.Append(indent).Append("global::System.Collections.Generic.List<").Append(elemType).Append("> ").Append(listVar)
                    .Append(" = new(").Append(lenVar).AppendLine(");");
                sb.Append(indent).Append("foreach (global::System.Text.Json.JsonElement ").Append(elemVar).Append(" in ").Append(propVar).AppendLine(".EnumerateArray())");
                sb.Append(indent).AppendLine("{");
                EmitAppendArrayElement(sb, indent + "    ", elem, elemVar, listVar);
                sb.Append(indent).AppendLine("}");
                sb.Append(indent).Append(targetVar).Append(" = ").Append(convertExpr).AppendLine(";");
            }
        }
        else
        {
            sb.Append(indent).Append(targetVar).AppendLine(" = null;");
            sb.Append(indent).Append("if (").Append(hasVar).Append(" && ").Append(propVar)
                .AppendLine(".ValueKind == global::System.Text.Json.JsonValueKind.Array)");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    int ").Append(lenVar).Append(" = ").Append(propVar).AppendLine(".GetArrayLength();");
            if (directObjectArray)
            {
                sb.Append(indent).Append("    ").Append(elemType).Append("[] ").Append(arrVar).Append(" = ").Append(lenVar)
                    .Append(" == 0 ? [] : new ").Append(elemType).Append('[').Append(lenVar).AppendLine("];");
                sb.Append(indent).Append("    int ").Append(idxVar).AppendLine(" = 0;");
                sb.Append(indent).Append("    foreach (global::System.Text.Json.JsonElement ").Append(elemVar).Append(" in ").Append(propVar).AppendLine(".EnumerateArray())");
                sb.Append(indent).AppendLine("    {");
                sb.Append(indent).Append("        ").Append(arrVar).Append('[').Append(idxVar).Append("++] = BindDto_").Append(elem.DtoSafeName).Append('(').Append(elemVar).AppendLine(");");
                sb.Append(indent).AppendLine("    }");
                sb.Append(indent).Append("    ").Append(targetVar).Append(" = ").Append(arrVar).AppendLine(";");
            }
            else
            {
                sb.Append(indent).Append("    global::System.Collections.Generic.List<").Append(elemType).Append("> ").Append(listVar)
                    .Append(" = new(").Append(lenVar).AppendLine(");");
                sb.Append(indent).Append("    foreach (global::System.Text.Json.JsonElement ").Append(elemVar).Append(" in ").Append(propVar).AppendLine(".EnumerateArray())");
                sb.Append(indent).AppendLine("    {");
                EmitAppendArrayElement(sb, indent + "        ", elem, elemVar, listVar);
                sb.Append(indent).AppendLine("    }");
                sb.Append(indent).Append("    ").Append(targetVar).Append(" = ").Append(convertExpr).AppendLine(";");
            }
            sb.Append(indent).AppendLine("}");
        }
    }

    private static void EmitAppendArrayElement(
        StringBuilder sb,
        string indent,
        TypeSpec elem,
        string elemVar,
        string listVar)
    {
        switch (elem.Kind)
        {
            case SchemaTypeKind.String:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind == global::System.Text.Json.JsonValueKind.String && ")
                    .Append(elemVar).Append(".GetString() is { } __s) { ").Append(listVar).AppendLine(".Add(__s); }");
                break;
            case SchemaTypeKind.Boolean:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind is global::System.Text.Json.JsonValueKind.True or global::System.Text.Json.JsonValueKind.False) { ")
                    .Append(listVar).Append(".Add(").Append(elemVar).AppendLine(".GetBoolean()); }");
                break;
            case SchemaTypeKind.Int32:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind == global::System.Text.Json.JsonValueKind.Number && ")
                    .Append(elemVar).Append(".TryGetInt32(out int __v)) { ").Append(listVar).AppendLine(".Add(__v); }");
                break;
            case SchemaTypeKind.Int64:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind == global::System.Text.Json.JsonValueKind.Number && ")
                    .Append(elemVar).Append(".TryGetInt64(out long __v)) { ").Append(listVar).AppendLine(".Add(__v); }");
                break;
            case SchemaTypeKind.Double:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind == global::System.Text.Json.JsonValueKind.Number && ")
                    .Append(elemVar).Append(".TryGetDouble(out double __v)) { ").Append(listVar).AppendLine(".Add(__v); }");
                break;
            case SchemaTypeKind.Single:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind == global::System.Text.Json.JsonValueKind.Number && ")
                    .Append(elemVar).Append(".TryGetSingle(out float __v)) { ").Append(listVar).AppendLine(".Add(__v); }");
                break;
            case SchemaTypeKind.Decimal:
                sb.Append(indent).Append("if (").Append(elemVar).Append(".ValueKind == global::System.Text.Json.JsonValueKind.Number && ")
                    .Append(elemVar).Append(".TryGetDecimal(out decimal __v)) { ").Append(listVar).AppendLine(".Add(__v); }");
                break;
            case SchemaTypeKind.Object:
                sb.Append(indent).Append(listVar).Append(".Add(BindDto_").Append(elem.DtoSafeName).Append('(').Append(elemVar).AppendLine("));");
                break;
        }
    }

    private static void EmitBindObject(
        StringBuilder sb,
        string indent,
        ParamModel p,
        string hasVar,
        string propVar,
        string targetVar)
    {
        string nameLit = ToCSharpLiteral(p.JsonName);
        if (p.IsRequired)
        {
            sb.Append(indent).Append("if (!").Append(hasVar).Append(" || ").Append(propVar)
                .AppendLine(".ValueKind != global::System.Text.Json.JsonValueKind.Object)");
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("    throw new global::System.ArgumentException(\"Missing required object parameter '")
                .Append(EscapeForMessage(p.JsonName)).Append("'.\", ").Append(nameLit).AppendLine(");");
            sb.Append(indent).AppendLine("}");
            sb.Append(indent).Append(targetVar).Append(" = BindDto_").Append(p.Type.DtoSafeName).Append('(').Append(propVar).AppendLine(");");
        }
        else
        {
            sb.Append(indent).Append(targetVar).Append(" = ").Append(hasVar).Append(" && ").Append(propVar)
                .Append(".ValueKind == global::System.Text.Json.JsonValueKind.Object ? BindDto_")
                .Append(p.Type.DtoSafeName).Append('(').Append(propVar).AppendLine(") : null;");
        }
    }

    private static void EmitDtoBinder(StringBuilder sb, string indent, DtoModel dto, ImmutableArray<DtoModel> dtos)
    {
        sb.Append(indent)
            .Append("private static ")
            .Append(dto.FullTypeName)
            .Append(" BindDto_")
            .Append(dto.SafeName)
            .AppendLine("(global::System.Text.Json.JsonElement obj)");
        sb.Append(indent).AppendLine("{");

        foreach (ParamModel m in dto.Members)
        {
            EmitBindParamFromElement(sb, indent + "    ", m, dtos, "obj", isAssigningOut: false);
        }

        if (dto.UseConstructor)
        {
            sb.Append(indent).Append("    return new ").Append(dto.FullTypeName).Append('(');
            for (int i = 0; i < dto.Members.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                sb.Append("__val_").Append(dto.Members[i].CsName);
            }

            sb.AppendLine(");");
        }
        else
        {
            sb.Append(indent).Append("    return new ").Append(dto.FullTypeName).AppendLine();
            sb.Append(indent).AppendLine("    {");
            foreach (ParamModel m in dto.Members)
            {
                sb.Append(indent).Append("        ").Append(m.CsName).Append(" = __val_").Append(m.CsName).AppendLine(",");
            }

            sb.Append(indent).AppendLine("    };");
        }

        sb.Append(indent).AppendLine("}");
        sb.AppendLine();
    }

    private static void EmitCustomToolAdapters(
        StringBuilder sb,
        string indent,
        string accessibility,
        string className,
        bool allStatic,
        ImmutableArray<ToolModel> tools)
    {
        sb.Append(indent)
            .Append(accessibility)
            .Append(allStatic ? " static" : string.Empty)
            .AppendLine(" global::System.Collections.Generic.IReadOnlyList<global::AgentSdk.Mcp.ICustomMcpTool> CreateCustomTools() =>");
        sb.Append(indent).AppendLine("[");
        foreach (ToolModel tool in tools)
        {
            sb.Append(indent).Append("    new ").Append(tool.PascalName).Append("CustomTool(")
                .Append(tool.IsStatic ? string.Empty : "this").AppendLine("),");
        }

        sb.Append(indent).AppendLine("];");
        sb.AppendLine();

        foreach (ToolModel tool in tools)
        {
            string adapterName = $"{tool.PascalName}CustomTool";
            sb.Append(indent).Append("private sealed class ").Append(adapterName)
                .Append(tool.IsStatic ? string.Empty : $"({className} owner)")
                .AppendLine(" : global::AgentSdk.Mcp.ICustomMcpTool");
            sb.Append(indent).AppendLine("{");
            string am = indent + "    ";
            if (tool.Annotations is { } ann)
            {
                sb.Append(am)
                    .Append("private static readonly global::AgentSdk.Mcp.McpToolAnnotations s_annotations = new(")
                    .Append("Title: ").Append(ann.Title is null ? "null" : ToCSharpLiteral(ann.Title))
                    .Append(", ReadOnlyHint: ").Append(FormatNullableBool(ann.ReadOnlyHint))
                    .Append(", DestructiveHint: ").Append(FormatNullableBool(ann.DestructiveHint))
                    .Append(", IdempotentHint: ").Append(FormatNullableBool(ann.IdempotentHint))
                    .Append(", OpenWorldHint: ").Append(FormatNullableBool(ann.OpenWorldHint))
                    .AppendLine(");");
            }

            sb.Append(am).Append("public string Name => ").Append(ToCSharpLiteral(tool.ToolName)).AppendLine(";");
            sb.Append(am).Append("public string Description => ").Append(ToCSharpLiteral(tool.Description)).AppendLine(";");
            sb.Append(am).Append("public string InputSchemaJson => ").Append(tool.PascalName).AppendLine("InputSchemaJson;");
            if (tool.Annotations is not null)
            {
                sb.Append(am).AppendLine("public global::AgentSdk.Mcp.McpToolAnnotations? Annotations => s_annotations;");
            }
            sb.AppendLine();
            bool isAsync = tool.ReturnKind is ReturnKind.TaskResult or ReturnKind.ValueTaskResult;
            sb.Append(am)
                .Append("public ")
                .Append(isAsync ? "async " : string.Empty)
                .AppendLine("global::System.Threading.Tasks.Task<global::AgentSdk.Mcp.McpToolCallResult> ExecuteAsync(global::AgentSdk.Abstractions.Identifiers.SessionId sessionId, string argumentsJson, global::System.Threading.CancellationToken ct = default)");
            sb.Append(am).AppendLine("{");
            string bm = am + "    ";
            sb.Append(bm).AppendLine("try");
            sb.Append(bm).AppendLine("{");
            string tm = bm + "    ";
            sb.Append(tm).AppendLine("using global::System.Text.Json.JsonDocument doc = string.IsNullOrWhiteSpace(argumentsJson)");
            sb.Append(tm).AppendLine("    ? global::System.Text.Json.JsonDocument.Parse(\"{}\")");
            sb.Append(tm).AppendLine("    : global::System.Text.Json.JsonDocument.Parse(argumentsJson);");
            sb.Append(tm).AppendLine("if (doc.RootElement.ValueKind != global::System.Text.Json.JsonValueKind.Object)");
            sb.Append(tm).AppendLine("{");
            if (isAsync)
            {
                sb.Append(tm).AppendLine("    return global::AgentSdk.Mcp.McpToolCallResult.Text(\"Tool arguments must be a JSON object.\", isError: true);");
            }
            else
            {
                sb.Append(tm).AppendLine("    return global::System.Threading.Tasks.Task.FromResult(global::AgentSdk.Mcp.McpToolCallResult.Text(\"Tool arguments must be a JSON object.\", isError: true));");
            }
            sb.Append(tm).AppendLine("}");

            sb.Append(tm).Append("Bind").Append(tool.MethodName).Append("Args(doc.RootElement");
            foreach (ParamModel p in tool.Parameters)
            {
                sb.Append(", out ").Append(p.CsTypeFull).Append(' ').Append(p.CsName);
            }

            sb.AppendLine(");");

            string targetPrefix = tool.IsStatic ? className : "owner";
            string callExpr = BuildInvocationExpr(targetPrefix, tool);
            if (tool.ReturnKind == ReturnKind.TaskResult)
            {
                sb.Append(tm).Append("return await ").Append(callExpr).AppendLine(".ConfigureAwait(false);");
            }
            else if (tool.ReturnKind == ReturnKind.ValueTaskResult)
            {
                sb.Append(tm).Append("return await ").Append(callExpr).AppendLine(".ConfigureAwait(false);");
            }
            else
            {
                sb.Append(tm).Append("return global::System.Threading.Tasks.Task.FromResult(").Append(callExpr).AppendLine(");");
            }

            sb.Append(bm).AppendLine("}");
            sb.Append(bm).AppendLine("catch (global::System.Exception ex) when (ex is global::System.ArgumentException or global::System.Text.Json.JsonException)");
            sb.Append(bm).AppendLine("{");
            if (isAsync)
            {
                sb.Append(bm).AppendLine("    return global::AgentSdk.Mcp.McpToolCallResult.Text(ex.Message, isError: true);");
            }
            else
            {
                sb.Append(bm).AppendLine("    return global::System.Threading.Tasks.Task.FromResult(global::AgentSdk.Mcp.McpToolCallResult.Text(ex.Message, isError: true));");
            }

            sb.Append(bm).AppendLine("}");
            sb.Append(am).AppendLine("}");
            sb.AppendLine();

            sb.Append(am)
                .Append("public ")
                .Append(isAsync ? "async " : string.Empty)
                .AppendLine("global::System.Threading.Tasks.Task<global::AgentSdk.Mcp.McpToolCallResult> ExecuteAsync(global::AgentSdk.Abstractions.Identifiers.SessionId sessionId, global::System.Collections.Generic.IReadOnlyDictionary<string, global::System.Text.Json.JsonElement>? arguments, global::System.Threading.CancellationToken ct = default)");
            sb.Append(am).AppendLine("{");
            sb.Append(bm).AppendLine("try");
            sb.Append(bm).AppendLine("{");
            sb.Append(tm).Append("Bind").Append(tool.MethodName).Append("Args(arguments");
            foreach (ParamModel p in tool.Parameters)
            {
                sb.Append(", out ").Append(p.CsTypeFull).Append(' ').Append(p.CsName);
            }

            sb.AppendLine(");");
            if (tool.ReturnKind is ReturnKind.TaskResult or ReturnKind.ValueTaskResult)
            {
                sb.Append(tm).Append("return await ").Append(callExpr).AppendLine(".ConfigureAwait(false);");
            }
            else
            {
                sb.Append(tm).Append("return global::System.Threading.Tasks.Task.FromResult(").Append(callExpr).AppendLine(");");
            }

            sb.Append(bm).AppendLine("}");
            sb.Append(bm).AppendLine("catch (global::System.Exception ex) when (ex is global::System.ArgumentException or global::System.Text.Json.JsonException)");
            sb.Append(bm).AppendLine("{");
            if (isAsync)
            {
                sb.Append(bm).AppendLine("    return global::AgentSdk.Mcp.McpToolCallResult.Text(ex.Message, isError: true);");
            }
            else
            {
                sb.Append(bm).AppendLine("    return global::System.Threading.Tasks.Task.FromResult(global::AgentSdk.Mcp.McpToolCallResult.Text(ex.Message, isError: true));");
            }

            sb.Append(bm).AppendLine("}");
            sb.Append(am).AppendLine("}");
            sb.Append(indent).AppendLine("}");
            sb.AppendLine();
        }
    }

    private static string BuildInvocationExpr(string targetPrefix, ToolModel tool)
    {
        List<string> args = new();
        if (tool.HasLeadingSessionId)
        {
            args.Add("sessionId");
        }

        foreach (ParamModel p in tool.Parameters)
        {
            args.Add(p.CsName);
        }

        if (tool.HasTrailingCancellationToken)
        {
            args.Add("ct");
        }

        return $"{targetPrefix}.{tool.MethodName}({string.Join(", ", args)})";
    }

    // ---- JSON Schema canonical emitter (StringComparer.Ordinal key order) ----

    private static string BuildObjectSchemaJson(IReadOnlyList<ParamModel> parameters, Dictionary<string, DtoModel> dtos)
    {
        StringBuilder sb = new();
        WriteObjectSchema(sb, parameters, new HashSet<string>(StringComparer.Ordinal), dtos);
        return sb.ToString();
    }

    private static void WriteObjectSchema(
        StringBuilder sb,
        IReadOnlyList<ParamModel> parameters,
        HashSet<string> visitedDtos,
        Dictionary<string, DtoModel>? dtos)
    {
        // Keys in exact StringComparer.Ordinal order: additionalProperties, properties, required (optional), type.
        sb.Append("{\"additionalProperties\":false,\"properties\":{");

        List<ParamModel> sortedProps = parameters.OrderBy(static p => p.JsonName, StringComparer.Ordinal).ToList();
        for (int i = 0; i < sortedProps.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            ParamModel p = sortedProps[i];
            sb.Append(ToJsonString(p.JsonName)).Append(':');
            WritePropertySchema(sb, p, visitedDtos, dtos);
        }

        sb.Append('}');

        List<string> required = parameters
            .Where(static p => p.IsRequired)
            .Select(static p => p.JsonName)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToList();
        if (required.Count > 0)
        {
            sb.Append(",\"required\":[");
            for (int i = 0; i < required.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(ToJsonString(required[i]));
            }

            sb.Append(']');
        }

        sb.Append(",\"type\":\"object\"}");
    }

    private static void WritePropertySchema(
        StringBuilder sb,
        ParamModel p,
        HashSet<string> visitedDtos,
        Dictionary<string, DtoModel>? dtos)
    {
        if (p.Type.Kind == SchemaTypeKind.Object
            && p.Type.DtoSafeName is not null
            && dtos is not null
            && p.DefaultValue is null
            && string.IsNullOrEmpty(p.Description))
        {
            DtoModel? dto = dtos.Values.FirstOrDefault(d => string.Equals(d.SafeName, p.Type.DtoSafeName, StringComparison.Ordinal));
            if (dto is not null && visitedDtos.Add(dto.SafeName))
            {
                try
                {
                    WriteObjectSchema(sb, dto.Members, visitedDtos, dtos);
                    return;
                }
                finally
                {
                    visitedDtos.Remove(dto.SafeName);
                }
            }
        }

        // Keys in exact StringComparer.Ordinal order:
        // default, description, enum, items, maximum, minimum, type
        sb.Append('{');
        bool first = true;

        if (p.DefaultValue is { JsonLiteral: not null } defVal)
        {
            AppendKey(sb, ref first, "default");
            sb.Append(defVal.JsonLiteral);
        }

        if (!string.IsNullOrEmpty(p.Description))
        {
            AppendKey(sb, ref first, "description");
            sb.Append(ToJsonString(p.Description!));
        }

        if (p.AllowedValues is { Length: > 0 } allowed)
        {
            AppendKey(sb, ref first, "enum");
            sb.Append('[');
            for (int i = 0; i < allowed.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(ToJsonString(allowed[i]));
            }

            sb.Append(']');
        }

        if (p.Type.Kind == SchemaTypeKind.Array && p.Type.Element is not null)
        {
            AppendKey(sb, ref first, "items");
            WriteTypeSchema(sb, p.Type.Element, visitedDtos, dtos);
        }

        if (p.Maximum != int.MaxValue)
        {
            AppendKey(sb, ref first, "maximum");
            sb.Append(p.Maximum.ToString(CultureInfo.InvariantCulture));
        }

        if (p.Minimum != int.MinValue)
        {
            AppendKey(sb, ref first, "minimum");
            sb.Append(p.Minimum.ToString(CultureInfo.InvariantCulture));
        }

        AppendKey(sb, ref first, "type");
        sb.Append(ToJsonString(GetJsonTypeName(p.Type.Kind)));
        sb.Append('}');
    }

    private static void WriteTypeSchema(
        StringBuilder sb,
        TypeSpec type,
        HashSet<string> visitedDtos,
        Dictionary<string, DtoModel>? dtos)
    {
        if (type.Kind == SchemaTypeKind.Array && type.Element is not null)
        {
            sb.Append("{\"items\":");
            WriteTypeSchema(sb, type.Element, visitedDtos, dtos);
            sb.Append(",\"type\":\"array\"}");
            return;
        }

        if (type.Kind == SchemaTypeKind.Object && type.DtoSafeName is not null && dtos is not null)
        {
            DtoModel? dto = dtos.Values.FirstOrDefault(d => string.Equals(d.SafeName, type.DtoSafeName, StringComparison.Ordinal));
            if (dto is not null && visitedDtos.Add(dto.SafeName))
            {
                try
                {
                    WriteObjectSchema(sb, dto.Members, visitedDtos, dtos);
                    return;
                }
                finally
                {
                    visitedDtos.Remove(dto.SafeName);
                }
            }
        }

        sb.Append("{\"type\":").Append(ToJsonString(GetJsonTypeName(type.Kind))).Append('}');
    }

    private static void AppendKey(StringBuilder sb, ref bool first, string key)
    {
        if (!first)
        {
            sb.Append(',');
        }

        first = false;
        sb.Append(ToJsonString(key)).Append(':');
    }

    private static string GetJsonTypeName(SchemaTypeKind kind) => kind switch
    {
        SchemaTypeKind.String => "string",
        SchemaTypeKind.Boolean => "boolean",
        SchemaTypeKind.Int32 or SchemaTypeKind.Int64 => "integer",
        SchemaTypeKind.Double or SchemaTypeKind.Single or SchemaTypeKind.Decimal => "number",
        SchemaTypeKind.Array => "array",
        _ => "object",
    };

    // ---- Helpers ----

    private static AttributeData? FindAttribute(ISymbol symbol, string metadataName)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (string.Equals(attr.AttributeClass?.ToDisplayString(), metadataName, StringComparison.Ordinal))
            {
                return attr;
            }
        }

        return null;
    }

    private static string FormatNullableBool(bool? value) =>
        value.HasValue ? (value.Value ? "true" : "false") : "null";

    private static ToolAnnotationsModel? ReadToolAnnotations(AttributeData toolAttr)
    {
        string? title = null;
        bool? readOnlyHint = null;
        bool? destructiveHint = null;
        bool? idempotentHint = null;
        bool? openWorldHint = null;

        foreach (KeyValuePair<string, TypedConstant> named in toolAttr.NamedArguments)
        {
            switch (named.Key)
            {
                case "Title":
                    title = named.Value.Value as string;
                    break;
                case "ReadOnlyHint":
                    if (named.Value.Value is bool ro)
                    {
                        readOnlyHint = ro;
                    }

                    break;
                case "DestructiveHint":
                    if (named.Value.Value is bool d)
                    {
                        destructiveHint = d;
                    }

                    break;
                case "IdempotentHint":
                    if (named.Value.Value is bool idemp)
                    {
                        idempotentHint = idemp;
                    }

                    break;
                case "OpenWorldHint":
                    if (named.Value.Value is bool ow)
                    {
                        openWorldHint = ow;
                    }

                    break;
            }
        }

        if (title is null
            && !readOnlyHint.HasValue
            && !destructiveHint.HasValue
            && !idempotentHint.HasValue
            && !openWorldHint.HasValue)
        {
            return null;
        }

        return new ToolAnnotationsModel(title, readOnlyHint, destructiveHint, idempotentHint, openWorldHint);
    }

    private static ParamMetadata ReadParamMetadata(AttributeData? attr)
    {
        string? nameOverride = null;
        string? description = null;
        int min = int.MinValue;
        int max = int.MaxValue;
        string[]? allowed = null;

        if (attr is not null)
        {
            foreach (KeyValuePair<string, TypedConstant> named in attr.NamedArguments)
            {
                switch (named.Key)
                {
                    case "Name":
                        nameOverride = named.Value.Value as string;
                        break;
                    case "Description":
                        description = named.Value.Value as string;
                        break;
                    case "Minimum":
                        if (named.Value.Value is int minVal)
                        {
                            min = minVal;
                        }

                        break;
                    case "Maximum":
                        if (named.Value.Value is int maxVal)
                        {
                            max = maxVal;
                        }

                        break;
                    case "AllowedValues":
                        if (!named.Value.IsNull && named.Value.Kind == TypedConstantKind.Array)
                        {
                            List<string> vals = new();
                            foreach (TypedConstant item in named.Value.Values)
                            {
                                if (item.Value is string s)
                                {
                                    vals.Add(s);
                                }
                            }

                            allowed = vals.ToArray();
                        }

                        break;
                }
            }
        }

        return new ParamMetadata(nameOverride, description, min, max, allowed);
    }

    private static DefaultValueModel FormatDefaultValue(object? value) => value switch
    {
        null => new DefaultValueModel(null, "null"),
        bool b => new DefaultValueModel(b ? "true" : "false", b ? "true" : "false"),
        int i => new DefaultValueModel(i.ToString(CultureInfo.InvariantCulture), i.ToString(CultureInfo.InvariantCulture)),
        long l => new DefaultValueModel(l.ToString(CultureInfo.InvariantCulture), l.ToString(CultureInfo.InvariantCulture) + "L"),
        double d => new DefaultValueModel(d.ToString("R", CultureInfo.InvariantCulture), d.ToString("R", CultureInfo.InvariantCulture) + "D"),
        float f => new DefaultValueModel(f.ToString("R", CultureInfo.InvariantCulture), f.ToString("R", CultureInfo.InvariantCulture) + "F"),
        decimal dec => new DefaultValueModel(dec.ToString(CultureInfo.InvariantCulture), dec.ToString(CultureInfo.InvariantCulture) + "M"),
        string s => new DefaultValueModel(ToJsonString(s), ToCSharpLiteral(s)),
        _ => new DefaultValueModel(null, "default"),
    };

    private static string GetCsDefaultExpr(ParamModel p)
    {
        if (p.DefaultValue is not null)
        {
            return p.DefaultValue.CsLiteral;
        }

        return "default";
    }

    private static string GetAccessibilityKeyword(Accessibility accessibility) =>
        accessibility.ToString() switch
        {
            "Public" => "public",
            "Internal" => "internal",
            "Protected" => "protected",
            "Private" => "private",
            "ProtectedOrInternal" => "protected internal",
            "ProtectedAndInternal" => "private protected",
            _ => "internal",
        };

    private static string GetTypeKeyword(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Struct
            ? (type.IsRecord ? "record struct" : "struct")
            : (type.IsRecord ? "record" : "class");

    private static bool IsTypePartial(INamedTypeSymbol type)
    {
        foreach (SyntaxReference sr in type.DeclaringSyntaxReferences)
        {
            if (sr.GetSyntax() is TypeDeclarationSyntax tds && tds.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildHintName(INamedTypeSymbol type) =>
        type.ToDisplayString()
            .Replace('.', '_')
            .Replace('+', '_')
            .Replace('<', '_')
            .Replace('>', '_')
            .Replace(',', '_')
            .Replace(' ', '_');

    private static string BuildSafeTypeName(INamedTypeSymbol type) =>
        type.ToDisplayString()
            .Replace('.', '_')
            .Replace('+', '_')
            .Replace('<', '_')
            .Replace('>', '_')
            .Replace(',', '_')
            .Replace(' ', '_')
            .Replace(':', '_');

    private static string ToPascalIdentifier(string name)
    {
        StringBuilder sb = new(name.Length);
        bool upperNext = true;
        foreach (char c in name)
        {
            if (c is '_' or '-' or '.' or ' ')
            {
                upperNext = true;
                continue;
            }

            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }

        return sb.Length > 0 ? sb.ToString() : name;
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || char.IsLower(name[0]))
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    private static string ToJsonString(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ')
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static string ToCSharpLiteral(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default: sb.Append(c); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static string EscapeForMessage(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // ---- Pipeline data models ----

    private sealed record PackModel(
        string HintName,
        string? Namespace,
        ImmutableArray<ContainingTypeModel> ContainingTypes,
        string ClassName,
        string Accessibility,
        bool IsStatic,
        ImmutableArray<ToolModel> Tools,
        ImmutableArray<DtoModel> Dtos,
        ImmutableArray<DiagModel> Diagnostics);

    private sealed record ContainingTypeModel(
        string Name,
        string Keyword,
        string Accessibility,
        bool IsStatic,
        bool IsPartial);

    private sealed record ToolModel(
        string ToolName,
        string Description,
        string MethodName,
        string PascalName,
        bool IsStatic,
        bool HasLeadingSessionId,
        bool HasTrailingCancellationToken,
        ReturnKind ReturnKind,
        bool IsCustomExecutable,
        ImmutableArray<ParamModel> Parameters,
        string InputSchemaJson,
        ToolAnnotationsModel? Annotations);

    private sealed record ToolAnnotationsModel(
        string? Title,
        bool? ReadOnlyHint,
        bool? DestructiveHint,
        bool? IdempotentHint,
        bool? OpenWorldHint);

    private sealed record ParamModel(
        string CsName,
        string JsonName,
        string CsTypeFull,
        TypeSpec Type,
        bool IsNullable,
        bool IsRequired,
        bool HasExplicitDefault,
        DefaultValueModel? DefaultValue,
        string? Description,
        int Minimum,
        int Maximum,
        string[]? AllowedValues);

    private sealed record TypeSpec(
        SchemaTypeKind Kind,
        string ElementCsType,
        bool IsNullableValueType,
        TypeSpec? Element,
        CollectionKind CollectionKind,
        string? DtoSafeName);

    private sealed record DtoModel(
        string SafeName,
        string FullTypeName,
        bool UseConstructor,
        ImmutableArray<ParamModel> Members);

    private sealed record DefaultValueModel(string? JsonLiteral, string CsLiteral);

    private sealed record ParamMetadata(
        string? NameOverride,
        string? Description,
        int Minimum,
        int Maximum,
        string[]? AllowedValues);

    private sealed record DiagModel(
        string Id,
        string Arg1,
        string? Arg2,
        string? Arg3,
        Location Location);

    private enum SchemaTypeKind
    {
        String,
        Boolean,
        Int32,
        Int64,
        Double,
        Single,
        Decimal,
        Array,
        Object,
    }

    private enum CollectionKind
    {
        None,
        Array,
        List,
    }

    private enum ReturnKind
    {
        SchemaOnly,
        SyncResult,
        TaskResult,
        ValueTaskResult,
    }
}
