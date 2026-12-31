using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace VivariumSharp.Generator;

/// <summary>
/// Roslyn シンボルから検証済みの <see cref="ContractModel"/> を抽出します。
/// </summary>
internal sealed class ContractExtractor
{
    internal const string ContractAttr = "VivariumSharp.VivariumContractAttribute";
    private const string CommandAttr = "VivariumSharp.VivariumCommandAttribute";
    private const string QueryAttr = "VivariumSharp.VivariumQueryAttribute";
    private const string EventAttr = "VivariumSharp.VivariumEventAttribute";
    private const string JsonPropertyNameAttr = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string JsonPolymorphicAttr = "System.Text.Json.Serialization.JsonPolymorphicAttribute";
    private const string JsonDerivedTypeAttr = "System.Text.Json.Serialization.JsonDerivedTypeAttribute";
    private const string JsonStringEnumMemberNameAttr = "System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute";
    private const string JsonIgnoreAttr = "System.Text.Json.Serialization.JsonIgnoreAttribute";

    private readonly List<DiagnosticInfo> _diagnostics = [];
    private readonly ContractModel _model = new();
    private readonly Dictionary<INamedTypeSymbol, string> _namedTypeIds = new(SymbolEqualityComparer.Default);
    private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
    private readonly HashSet<INamedTypeSymbol> _inProgressTypes = new(SymbolEqualityComparer.Default);

    private void AddDiag(DiagnosticDescriptor descriptor, Location? location, params string[] args) =>
        _diagnostics.Add(new DiagnosticInfo(descriptor, location, args));

    public EquatableContractResult Extract(INamedTypeSymbol contractSymbol, SyntaxNode syntax)
    {
        Location location = syntax.GetLocation();
        AttributeData? contractData = FindAttr(contractSymbol, ContractAttr);
        if (contractData is null || contractData.ConstructorArguments.Length < 1)
        {
            return new EquatableContractResult(null, new EquatableArray<DiagnosticInfo>(_diagnostics.ToImmutableArray()));
        }

        if (syntax is ClassDeclarationSyntax cls && !cls.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            AddDiag(Diagnostics.MustBePartial, location, contractSymbol.Name);
            return Fail();
        }
        if (contractSymbol.ContainingType is not null || contractSymbol.IsGenericType)
        {
            AddDiag(Diagnostics.MustBePartial, location, contractSymbol.Name);
            return Fail();
        }

        string packageName = contractData.ConstructorArguments[0].Value as string ?? string.Empty;
        string? envPrefixArg = GetNamedString(contractData, "EnvPrefix");
        string? appFolderArg = GetNamedString(contractData, "AppFolder");
        string envPrefix = string.IsNullOrEmpty(envPrefixArg) ? packageName.ToUpperInvariant() : envPrefixArg!;
        string appFolder = string.IsNullOrEmpty(appFolderArg) ? NamingHelpers.ToPascalCase(packageName) : appFolderArg!;

        if (!NamingHelpers.IsValidPackageName(packageName))
        {
            AddDiag(Diagnostics.InvalidContractMetadata, location, contractSymbol.Name, $"パッケージ名 '{packageName}' は snake_case 小文字識別子である必要があります。");
            return Fail();
        }
        if (!NamingHelpers.IsValidEnvPrefix(envPrefix))
        {
            AddDiag(Diagnostics.InvalidContractMetadata, location, contractSymbol.Name, $"EnvPrefix '{envPrefix}' は大文字英数字と '_' のみ使用できます。");
            return Fail();
        }
        if (!NamingHelpers.IsValidAppFolder(appFolder))
        {
            AddDiag(Diagnostics.InvalidContractMetadata, location, contractSymbol.Name, $"AppFolder '{appFolder}' に使用できない文字が含まれています。");
            return Fail();
        }

        _model.Namespace = contractSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : contractSymbol.ContainingNamespace.ToDisplayString();
        _model.TypeName = contractSymbol.Name;
        _model.Accessibility = SyntaxFacts.GetText(contractSymbol.DeclaredAccessibility);
        _model.PackageName = packageName;
        _model.EnvPrefix = envPrefix;
        _model.AppFolder = appFolder;

        var seenEvents = new HashSet<string>(StringComparer.Ordinal);
        var seenEventNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (AttributeData attr in contractSymbol.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != EventAttr || attr.ConstructorArguments.Length < 2)
            {
                continue;
            }
            string topic = attr.ConstructorArguments[0].Value as string ?? string.Empty;
            var payloadSym = attr.ConstructorArguments[1].Value as ITypeSymbol;
            if (!TrySplitWireName(topic, location, contractSymbol.Name, seenEvents, out string evNs, out string evName))
            {
                continue;
            }
            string csPascal = NamingHelpers.ToPascalCase(topic);
            if (!seenEventNames.Add(csPascal))
            {
                AddDiag(Diagnostics.NameCollision, location, contractSymbol.Name, csPascal, $"イベント名 '{topic}' から生成される識別子が重複しています。");
                continue;
            }
            if (payloadSym is null)
            {
                AddDiag(Diagnostics.UnsupportedType, location, "null", topic, "イベントペイロード型が指定されていません。");
                continue;
            }
            TypeRefModel? payloadType = MapType(payloadSym, location, topic);
            if (payloadType is null)
            {
                continue;
            }
            _model.Events.Add(new EventModel
            {
                Topic = topic,
                Namespace = evNs,
                Name = evName,
                CsPascalName = csPascal,
                PyConstName = NamingHelpers.ToSnakeCase(topic).ToUpperInvariant(),
                PayloadType = payloadType,
                Summary = GetNamedString(attr, "Summary") ?? string.Empty,
            });
        }

        var seenMethods = new HashSet<string>(StringComparer.Ordinal);
        foreach (IMethodSymbol member in contractSymbol.GetMembers().OfType<IMethodSymbol>())
        {
            AttributeData? cmdAttr = FindAttr(member, CommandAttr);
            AttributeData? qryAttr = FindAttr(member, QueryAttr);
            if (cmdAttr is null && qryAttr is null)
            {
                continue;
            }

            Location mLoc = member.Locations.FirstOrDefault() ?? location;
            if (cmdAttr is not null && qryAttr is not null)
            {
                AddDiag(Diagnostics.InvalidWireName, mLoc, member.Name, contractSymbol.Name, "[VivariumCommand] と [VivariumQuery] は同時に指定できません。");
                continue;
            }
            if (member.IsStatic || member.IsGenericMethod)
            {
                AddDiag(Diagnostics.UnsupportedType, mLoc, member.Name, contractSymbol.Name, "RPC ハンドラは非静的・非ジェネリックのインスタンスメソッドである必要があります。");
                continue;
            }

            bool isQuery = qryAttr is not null;
            AttributeData activeAttr = isQuery ? qryAttr! : cmdAttr!;
            string? explicitWire = activeAttr.ConstructorArguments.Length >= 1
                ? activeAttr.ConstructorArguments[0].Value as string
                : null;
            string wireName = string.IsNullOrEmpty(explicitWire)
                ? NamingHelpers.ToSnakeCase(StripAsyncSuffix(member.Name))
                : explicitWire!;

            if (!TrySplitWireName(wireName, mLoc, contractSymbol.Name, seenMethods, out string mNs, out string mName))
            {
                continue;
            }

            (ReturnShape retShape, ITypeSymbol? retSym) = ClassifyReturn(member.ReturnType);
            TypeRefModel? retModel = null;
            if (retSym is not null)
            {
                retModel = MapType(retSym, mLoc, $"{wireName} return");
                if (retModel is null) continue;
            }
            else if (isQuery)
            {
                AddDiag(Diagnostics.VoidQuery, mLoc, member.Name);
                continue;
            }

            string? throwsTypeId = null;
            string? throwsCsFull = null;
            string? throwsPyError = null;
            ITypeSymbol? throwsSym = GetNamedType(activeAttr, "Throws");
            if (throwsSym is not null)
            {
                TypeRefModel? errModel = MapType(throwsSym, mLoc, $"{wireName} Throws");
                if (errModel is null || errModel.Kind is not (ModelTypeKind.Object or ModelTypeKind.Union))
                {
                    AddDiag(Diagnostics.InvalidThrowsType, mLoc, throwsSym.ToDisplayString(), member.Name);
                    continue;
                }
                throwsTypeId = errModel.NamedTypeId;
                throwsCsFull = errModel.CsFullName;
                throwsPyError = NamingHelpers.ToPascalCase(errModel.NamedTypeId) + "Error";
            }

            (string summary, Dictionary<string, string> paramDocs) = ParseXmlDocs(member);
            var methodModel = new MethodModel
            {
                WireName = wireName,
                Namespace = mNs,
                Name = mName,
                IsQuery = isQuery,
                CsMethodName = member.Name,
                ReturnShape = retShape,
                ReturnType = retModel,
                ThrowsTypeId = throwsTypeId,
                ThrowsCsFullName = throwsCsFull,
                ThrowsPyErrorClass = throwsPyError,
                Summary = summary,
            };

            var seenWireParams = new HashSet<string>(StringComparer.Ordinal);
            bool paramOk = true;
            foreach (IParameterSymbol param in member.Parameters)
            {
                SpecialParamKind special = ClassifySpecialParam(param.Type);
                if (special != SpecialParamKind.None)
                {
                    methodModel.Parameters.Add(new ParamModel
                    {
                        CsName = param.Name,
                        WireName = string.Empty,
                        PyName = string.Empty,
                        SpecialKind = special,
                    });
                    continue;
                }

                TypeRefModel? pType = MapType(param.Type, param.Locations.FirstOrDefault() ?? mLoc, $"{wireName}.{param.Name}");
                if (pType is null)
                {
                    paramOk = false;
                    continue;
                }

                AttributeData? jsonProp = FindAttr(param, JsonPropertyNameAttr);
                string wireParam = jsonProp is { ConstructorArguments.Length: > 0 } && jsonProp.ConstructorArguments[0].Value is string jp && !string.IsNullOrEmpty(jp)
                    ? jp
                    : NamingHelpers.ToCamelCase(param.Name);
                if (!seenWireParams.Add(wireParam))
                {
                    AddDiag(Diagnostics.NameCollision, param.Locations.FirstOrDefault() ?? mLoc, contractSymbol.Name, wireParam, $"メソッド '{wireName}' 内でパラメータ名が重複しています。");
                    paramOk = false;
                    continue;
                }

                string pyParam = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(param.Name));
                bool hasDefault = param.HasExplicitDefaultValue;
                string? csDef = null;
                string? pyDef = null;
                if (hasDefault)
                {
                    (csDef, pyDef) = FormatDefaultLiteral(param.ExplicitDefaultValue, pType);
                }

                paramDocs.TryGetValue(param.Name, out string? pDoc);
                methodModel.Parameters.Add(new ParamModel
                {
                    CsName = param.Name,
                    WireName = wireParam,
                    PyName = pyParam,
                    SpecialKind = SpecialParamKind.None,
                    Type = pType,
                    HasDefault = hasDefault,
                    CsDefaultLiteral = csDef,
                    PyDefaultLiteral = pyDef,
                    Summary = pDoc ?? string.Empty,
                });
            }

            if (paramOk)
            {
                _model.Methods.Add(methodModel);
            }
        }

        _model.Fingerprint = ComputeFingerprint(_model);
        return new EquatableContractResult(_model, new EquatableArray<DiagnosticInfo>(_diagnostics.ToImmutableArray()));
    }

    private EquatableContractResult Fail() =>
        new(null, new EquatableArray<DiagnosticInfo>(_diagnostics.ToImmutableArray()));

    private static SpecialParamKind ClassifySpecialParam(ITypeSymbol type)
    {
        string full = type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString();
        if (full == "VivariumSharp.VivariumRequestContext") return SpecialParamKind.Context;
        if (full == "System.Threading.CancellationToken") return SpecialParamKind.CancellationToken;
        if (full == "System.IProgress<VivariumSharp.VivariumProgress>") return SpecialParamKind.Progress;
        return SpecialParamKind.None;
    }

    private static (ReturnShape Shape, ITypeSymbol? Inner) ClassifyReturn(ITypeSymbol returnType)
    {
        if (returnType.SpecialType == SpecialType.System_Void)
        {
            return (ReturnShape.Void, null);
        }
        if (returnType is INamedTypeSymbol named)
        {
            string full = named.OriginalDefinition.ToDisplayString();
            if (full == "System.Threading.Tasks.Task") return (ReturnShape.TaskVoid, null);
            if (full == "System.Threading.Tasks.Task<TResult>" && named.TypeArguments.Length == 1)
                return (ReturnShape.TaskValue, named.TypeArguments[0]);
            if (full == "System.Threading.Tasks.ValueTask") return (ReturnShape.ValueTaskVoid, null);
            if (full == "System.Threading.Tasks.ValueTask<TResult>" && named.TypeArguments.Length == 1)
                return (ReturnShape.ValueTaskValue, named.TypeArguments[0]);
        }
        return (ReturnShape.SyncValue, returnType);
    }

    private TypeRefModel? MapType(ITypeSymbol symbol, Location loc, string context)
    {
        bool isNullable = symbol.NullableAnnotation == NullableAnnotation.Annotated;
        ITypeSymbol underlying = symbol;

        if (symbol is INamedTypeSymbol nts
            && nts.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && nts.TypeArguments.Length == 1)
        {
            isNullable = true;
            underlying = nts.TypeArguments[0];
        }
        else if (isNullable && !symbol.IsValueType)
        {
            underlying = symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        string csFull = underlying.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool isValueType = underlying.IsValueType;

        switch (underlying.SpecialType)
        {
            case SpecialType.System_Boolean: return Primitive(ModelTypeKind.Bool, csFull, isNullable, true);
            case SpecialType.System_SByte: return Primitive(ModelTypeKind.SByte, csFull, isNullable, true);
            case SpecialType.System_Byte: return Primitive(ModelTypeKind.Byte, csFull, isNullable, true);
            case SpecialType.System_Int16: return Primitive(ModelTypeKind.Int16, csFull, isNullable, true);
            case SpecialType.System_UInt16: return Primitive(ModelTypeKind.UInt16, csFull, isNullable, true);
            case SpecialType.System_Int32: return Primitive(ModelTypeKind.Int32, csFull, isNullable, true);
            case SpecialType.System_UInt32: return Primitive(ModelTypeKind.UInt32, csFull, isNullable, true);
            case SpecialType.System_Int64: return Primitive(ModelTypeKind.Int64, csFull, isNullable, true);
            case SpecialType.System_UInt64: return Primitive(ModelTypeKind.UInt64, csFull, isNullable, true);
            case SpecialType.System_Single: return Primitive(ModelTypeKind.Float, csFull, isNullable, true);
            case SpecialType.System_Double: return Primitive(ModelTypeKind.Double, csFull, isNullable, true);
            case SpecialType.System_Decimal: return Primitive(ModelTypeKind.Decimal, csFull, isNullable, true);
            case SpecialType.System_String: return Primitive(ModelTypeKind.String, csFull, isNullable, false);
        }

        string display = underlying.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString();
        if (display == "System.Half") return Primitive(ModelTypeKind.Half, csFull, isNullable, true);
        if (display == "System.Guid") return Primitive(ModelTypeKind.Guid, csFull, isNullable, true);
        if (display == "System.DateTimeOffset") return Primitive(ModelTypeKind.DateTimeOffset, csFull, isNullable, true);
        if (display == "System.TimeSpan") return Primitive(ModelTypeKind.TimeSpan, csFull, isNullable, true);
        if (display == "VivariumSharp.BlobRef") return Primitive(ModelTypeKind.BlobRef, csFull, isNullable, false);
        if (display == "VivariumSharp.TensorRef") return Primitive(ModelTypeKind.TensorRef, csFull, isNullable, false);

        if (underlying is IArrayTypeSymbol arr)
        {
            if (arr.ElementType.SpecialType == SpecialType.System_Byte)
            {
                return new TypeRefModel
                {
                    Kind = ModelTypeKind.Bytes,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    BytesStorage = BytesStorageKind.Array,
                };
            }
            TypeRefModel? elem = MapType(arr.ElementType, loc, context);
            return elem is null ? null : new TypeRefModel
            {
                Kind = ModelTypeKind.List,
                CsFullName = csFull,
                IsNullable = isNullable,
                ElementType = elem,
                ListStorage = ListStorageKind.Array,
            };
        }

        if (underlying is INamedTypeSymbol generic)
        {
            string orig = generic.OriginalDefinition.ToDisplayString();
            if (orig == "System.ReadOnlyMemory<T>" && generic.TypeArguments.Length == 1 && generic.TypeArguments[0].SpecialType == SpecialType.System_Byte)
            {
                return new TypeRefModel
                {
                    Kind = ModelTypeKind.Bytes,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    IsValueType = true,
                    BytesStorage = BytesStorageKind.ReadOnlyMemory,
                };
            }
            if ((orig == "System.Collections.Generic.List<T>" || orig == "System.Collections.Generic.IReadOnlyList<T>")
                && generic.TypeArguments.Length == 1)
            {
                TypeRefModel? elem = MapType(generic.TypeArguments[0], loc, context);
                return elem is null ? null : new TypeRefModel
                {
                    Kind = ModelTypeKind.List,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    ElementType = elem,
                    ListStorage = orig.EndsWith("List<T>", StringComparison.Ordinal) && !orig.Contains("IReadOnly")
                        ? ListStorageKind.List
                        : ListStorageKind.IReadOnlyList,
                };
            }
            if ((orig == "System.Collections.Generic.Dictionary<TKey, TValue>" || orig == "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>")
                && generic.TypeArguments.Length == 2)
            {
                if (generic.TypeArguments[0].SpecialType != SpecialType.System_String)
                {
                    AddDiag(Diagnostics.UnsupportedType, loc, generic.ToDisplayString(), context, "辞書のキー型は string のみサポートしています。");
                    return null;
                }
                TypeRefModel? val = MapType(generic.TypeArguments[1], loc, context);
                return val is null ? null : new TypeRefModel
                {
                    Kind = ModelTypeKind.Map,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    ValueType = val,
                    MapStorage = orig.Contains("IReadOnly", StringComparison.Ordinal)
                        ? MapStorageKind.IReadOnlyDictionary
                        : MapStorageKind.Dictionary,
                };
            }

            if (generic.TypeKind == TypeKind.Enum)
            {
                string id = RegisterEnum(generic);
                return new TypeRefModel
                {
                    Kind = ModelTypeKind.Enum,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    IsValueType = true,
                    NamedTypeId = id,
                };
            }

            if (generic.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                if (HasAttr(generic, JsonPolymorphicAttr) || generic.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == JsonDerivedTypeAttr))
                {
                    string? uid = RegisterUnion(generic, loc);
                    return uid is null ? null : new TypeRefModel
                    {
                        Kind = ModelTypeKind.Union,
                        CsFullName = csFull,
                        IsNullable = isNullable,
                        NamedTypeId = uid,
                    };
                }

                string? oid = RegisterObject(generic, loc);
                return oid is null ? null : new TypeRefModel
                {
                    Kind = ModelTypeKind.Object,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    IsValueType = isValueType,
                    NamedTypeId = oid,
                };
            }
        }

        AddDiag(Diagnostics.UnsupportedType, loc, symbol.ToDisplayString(), context, "シリアライズ対象の型としてサポートされていません。");
        return null;
    }

    private static TypeRefModel Primitive(ModelTypeKind kind, string csFull, bool isNullable, bool isValueType) =>
        new() { Kind = kind, CsFullName = csFull, IsNullable = isNullable, IsValueType = isValueType };

    private string AllocateUniqueId(INamedTypeSymbol symbol)
    {
        if (_namedTypeIds.TryGetValue(symbol, out string? existing))
        {
            return existing;
        }
        string candidate = symbol.Name;
        int suffix = 2;
        while (!_usedIds.Add(candidate))
        {
            candidate = $"{symbol.Name}_{suffix++}";
        }
        _namedTypeIds[symbol] = candidate;
        return candidate;
    }

    private string RegisterEnum(INamedTypeSymbol sym)
    {
        if (_namedTypeIds.TryGetValue(sym, out string? existing))
        {
            return existing;
        }
        string id = AllocateUniqueId(sym);
        var model = new EnumDefModel
        {
            Id = id,
            CsFullName = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ShortName = sym.Name,
            Summary = ParseXmlDocs(sym).Summary,
        };
        foreach (IFieldSymbol field in sym.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.HasConstantValue) continue;
            AttributeData? memberAttr = FindAttr(field, JsonStringEnumMemberNameAttr);
            string wire = memberAttr is { ConstructorArguments.Length: > 0 } && memberAttr.ConstructorArguments[0].Value is string w && !string.IsNullOrEmpty(w)
                ? w
                : NamingHelpers.ToSnakeCase(field.Name);
            model.Members.Add(new EnumMemberModel
            {
                CsName = field.Name,
                WireName = wire,
                PyName = NamingHelpers.ToSnakeCase(field.Name).ToUpperInvariant(),
                ConstantValue = field.ConstantValue,
            });
        }
        _model.Enums.Add(model);
        return id;
    }

    private string? RegisterUnion(INamedTypeSymbol sym, Location loc)
    {
        if (_namedTypeIds.TryGetValue(sym, out string? existing))
        {
            return existing;
        }
        string id = AllocateUniqueId(sym);
        AttributeData? polyAttr = FindAttr(sym, JsonPolymorphicAttr);
        string disc = polyAttr is not null
            ? GetNamedString(polyAttr, "TypeDiscriminatorPropertyName") ?? "kind"
            : "kind";

        var derivedAttrs = sym.GetAttributes()
            .Where(a => a.AttributeClass?.ToDisplayString() == JsonDerivedTypeAttr)
            .ToList();
        if (derivedAttrs.Count == 0)
        {
            AddDiag(Diagnostics.InvalidPolymorphicType, loc, sym.ToDisplayString(), "[JsonDerivedType] が 1 つも指定されていません。");
            return null;
        }

        var unionModel = new UnionDefModel
        {
            Id = id,
            CsFullName = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ShortName = sym.Name,
            DiscriminatorProperty = disc,
            Summary = ParseXmlDocs(sym).Summary,
        };
        _model.Unions.Add(unionModel);

        var seenTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (AttributeData attr in derivedAttrs)
        {
            if (attr.ConstructorArguments.Length < 1 || attr.ConstructorArguments[0].Value is not INamedTypeSymbol derived)
            {
                continue;
            }
            string tag = attr.ConstructorArguments.Length >= 2 && attr.ConstructorArguments[1].Value is string s && !string.IsNullOrEmpty(s)
                ? s
                : NamingHelpers.ToSnakeCase(derived.Name);
            if (!seenTags.Add(tag))
            {
                AddDiag(Diagnostics.InvalidPolymorphicType, loc, sym.ToDisplayString(), $"バリアント識別子 '{tag}' が重複しています。");
                continue;
            }

            ObjectDefModel? objModel = BuildObjectModel(derived, $"{id}_{derived.Name}", loc, skipDiscriminator: disc);
            if (objModel is null)
            {
                continue;
            }
            unionModel.Variants.Add(new UnionVariantModel
            {
                TagName = tag,
                CsFullName = derived.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ShortName = derived.Name,
                PyClassName = $"{NamingHelpers.ToPascalCase(id)}{NamingHelpers.ToPascalCase(derived.Name)}",
                ObjectModel = objModel,
            });
        }
        return id;
    }

    private string? RegisterObject(INamedTypeSymbol sym, Location loc)
    {
        if (_namedTypeIds.TryGetValue(sym, out string? existing))
        {
            return existing;
        }
        if (!_inProgressTypes.Add(sym))
        {
            return AllocateUniqueId(sym);
        }
        string id = AllocateUniqueId(sym);
        try
        {
            ObjectDefModel? built = BuildObjectModel(sym, id, loc, skipDiscriminator: null);
            if (built is null) return null;
            _model.Objects.Add(built);
            return id;
        }
        finally
        {
            _inProgressTypes.Remove(sym);
        }
    }

    private ObjectDefModel? BuildObjectModel(INamedTypeSymbol sym, string id, Location loc, string? skipDiscriminator)
    {
        IMethodSymbol? primaryCtor = sym.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public && !c.IsImplicitlyDeclared && c.Parameters.Length > 0)
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault();

        bool hasParameterless = sym.InstanceConstructors.Any(
            c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length == 0);

        bool usePositional = primaryCtor is not null && !hasParameterless;
        // C# record は既定でプライマリコンストラクタ（+ EqualityContract 以外のプロパティ）を持ちます。
        if (sym.IsRecord && primaryCtor is not null)
        {
            usePositional = true;
        }

        var obj = new ObjectDefModel
        {
            Id = id,
            CsFullName = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ShortName = sym.Name,
            UsePositionalCtor = usePositional,
            IsValueType = sym.IsValueType,
            Summary = ParseXmlDocs(sym).Summary,
        };

        var ctorParamMap = new Dictionary<string, (IParameterSymbol Param, int Index)>(StringComparer.OrdinalIgnoreCase);
        if (usePositional && primaryCtor is not null)
        {
            for (int i = 0; i < primaryCtor.Parameters.Length; i++)
            {
                ctorParamMap[primaryCtor.Parameters[i].Name] = (primaryCtor.Parameters[i], i);
            }
        }

        var seenProps = new HashSet<string>(StringComparer.Ordinal);
        foreach (IPropertySymbol prop in sym.GetMembers().OfType<IPropertySymbol>())
        {
            if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }
            if (prop.Name == "EqualityContract" || HasAttr(prop, JsonIgnoreAttr))
            {
                continue;
            }
            if (prop.GetMethod is null)
            {
                continue;
            }
            if (!usePositional && (prop.SetMethod is null || prop.SetMethod.DeclaredAccessibility != Accessibility.Public))
            {
                continue;
            }

            AttributeData? jsonProp = FindAttr(prop, JsonPropertyNameAttr);
            string wireName = jsonProp is { ConstructorArguments.Length: > 0 } && jsonProp.ConstructorArguments[0].Value is string jp && !string.IsNullOrEmpty(jp)
                ? jp
                : NamingHelpers.ToCamelCase(prop.Name);
            if (skipDiscriminator is not null && string.Equals(wireName, skipDiscriminator, StringComparison.Ordinal))
            {
                continue;
            }
            if (!seenProps.Add(wireName))
            {
                continue;
            }

            TypeRefModel? pType = MapType(prop.Type, prop.Locations.FirstOrDefault() ?? loc, $"{sym.Name}.{prop.Name}");
            if (pType is null) return null;

            bool fromCtor = ctorParamMap.TryGetValue(prop.Name, out (IParameterSymbol Param, int Index) ctorInfo);
            bool hasDefault = fromCtor && ctorInfo.Param.HasExplicitDefaultValue;
            string? csDef = null;
            string? pyDef = null;
            if (hasDefault)
            {
                (csDef, pyDef) = FormatDefaultLiteral(ctorInfo.Param.ExplicitDefaultValue, pType);
            }

            obj.Properties.Add(new PropertyDefModel
            {
                CsName = prop.Name,
                WireName = wireName,
                PyName = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(prop.Name)),
                Type = pType,
                HasDefault = hasDefault,
                CsDefaultLiteral = csDef,
                PyDefaultLiteral = pyDef,
                IsRequired = prop.IsRequired || (fromCtor && !hasDefault && !pType.IsNullable),
                FromConstructor = fromCtor,
                ConstructorOrder = fromCtor ? ctorInfo.Index : int.MaxValue,
                Summary = ParseXmlDocs(prop).Summary,
            });
        }

        return obj;
    }

    private (string Cs, string Py) FormatDefaultLiteral(object? value, TypeRefModel type)
    {
        if (value is null)
        {
            return ("default!", "None");
        }
        if (type.Kind == ModelTypeKind.Enum)
        {
            EnumDefModel? enumDef = _model.Enums.FirstOrDefault(e => e.Id == type.NamedTypeId);
            if (enumDef is not null)
            {
                EnumMemberModel? matched = enumDef.Members.FirstOrDefault(m =>
                    m.ConstantValue is not null && Equals(Convert.ToString(m.ConstantValue, CultureInfo.InvariantCulture), Convert.ToString(value, CultureInfo.InvariantCulture)));
                if (matched is not null)
                {
                    return ($"{type.CsFullName}.{matched.CsName}", $"{NamingHelpers.ToPascalCase(enumDef.Id)}.{matched.PyName}");
                }
                return ($"({type.CsFullName}){Convert.ToString(value, CultureInfo.InvariantCulture)}", "None");
            }
        }
        return value switch
        {
            bool b => (b ? "true" : "false", b ? "True" : "False"),
            string s => (NamingHelpers.EscapeCSharpString(s), NamingHelpers.EscapePythonString(s)),
            float f => (f.ToString("R", CultureInfo.InvariantCulture) + "f", f.ToString("R", CultureInfo.InvariantCulture)),
            double d => (d.ToString("R", CultureInfo.InvariantCulture), d.ToString("R", CultureInfo.InvariantCulture)),
            decimal m => (m.ToString(CultureInfo.InvariantCulture) + "m", m.ToString(CultureInfo.InvariantCulture)),
            long l => (l.ToString(CultureInfo.InvariantCulture) + "L", l.ToString(CultureInfo.InvariantCulture)),
            ulong ul => (ul.ToString(CultureInfo.InvariantCulture) + "UL", ul.ToString(CultureInfo.InvariantCulture)),
            uint ui => (ui.ToString(CultureInfo.InvariantCulture) + "U", ui.ToString(CultureInfo.InvariantCulture)),
            _ => (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default!", Convert.ToString(value, CultureInfo.InvariantCulture) ?? "None"),
        };
    }

    private bool TrySplitWireName(
        string wireName,
        Location loc,
        string ownerName,
        HashSet<string> seen,
        out string ns,
        out string name)
    {
        ns = string.Empty;
        name = string.Empty;
        if (string.IsNullOrWhiteSpace(wireName) || wireName.StartsWith("rpc.", StringComparison.Ordinal) || wireName.StartsWith("$/", StringComparison.Ordinal))
        {
            AddDiag(Diagnostics.InvalidWireName, loc, wireName, ownerName, "空文字列または予約接頭辞（rpc. / $/）は使用できません。");
            return false;
        }
        if (!seen.Add(wireName))
        {
            AddDiag(Diagnostics.InvalidWireName, loc, wireName, ownerName, "同じワイヤ名が既に定義されています。");
            return false;
        }
        int dot = wireName.IndexOf('.');
        if (dot < 0)
        {
            name = wireName;
            return true;
        }
        if (dot == 0 || dot == wireName.Length - 1 || wireName.IndexOf('.', dot + 1) >= 0)
        {
            AddDiag(Diagnostics.InvalidWireName, loc, wireName, ownerName, "名前空間付きワイヤ名は 'namespace.method' 形式にしてください。");
            return false;
        }
        ns = wireName.Substring(0, dot);
        name = wireName.Substring(dot + 1);
        return true;
    }

    private static string StripAsyncSuffix(string name) =>
        name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5
            ? name.Substring(0, name.Length - 5)
            : name;

    private static AttributeData? FindAttr(ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == metadataName);

    private static bool HasAttr(ISymbol symbol, string metadataName) => FindAttr(symbol, metadataName) is not null;

    private static string? GetNamedString(AttributeData attr, string name)
    {
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Value is string s) return s;
        }
        return null;
    }

    private static ITypeSymbol? GetNamedType(AttributeData attr, string name)
    {
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Value is ITypeSymbol t) return t;
        }
        return null;
    }

    private static (string Summary, Dictionary<string, string> Params) ParseXmlDocs(ISymbol symbol)
    {
        string xml = symbol.GetDocumentationCommentXml() ?? string.Empty;
        var paramDocs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return (string.Empty, paramDocs);
        }
        try
        {
            XDocument doc = XDocument.Parse($"<root>{xml}</root>");
            string summary = NormalizeDocText(doc.Root?.Element("summary")?.Value ?? doc.Descendants("summary").FirstOrDefault()?.Value);
            foreach (XElement p in doc.Descendants("param"))
            {
                string? name = p.Attribute("name")?.Value;
                if (!string.IsNullOrEmpty(name))
                {
                    paramDocs[name!] = NormalizeDocText(p.Value);
                }
            }
            return (summary, paramDocs);
        }
        catch
        {
            return (string.Empty, paramDocs);
        }
    }

    private static string NormalizeDocText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return string.Join(" ", raw!.Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ComputeFingerprint(ContractModel m)
    {
        var sb = new StringBuilder(1024);
        sb.Append(m.Namespace).Append('|').Append(m.TypeName).Append('|').Append(m.Accessibility)
            .Append('|').Append(m.PackageName).Append('|').Append(m.EnvPrefix).Append('|').Append(m.AppFolder);
        foreach (EventModel e in m.Events)
        {
            sb.Append("|E:").Append(e.Topic).Append(':').Append(e.PayloadType.CsFullName).Append(':').Append(e.Summary);
        }
        foreach (MethodModel fn in m.Methods)
        {
            sb.Append("|M:").Append(fn.WireName).Append(':').Append(fn.IsQuery).Append(':').Append(fn.CsMethodName)
                .Append(':').Append(fn.ReturnShape).Append(':').Append(fn.ReturnType?.CsFullName ?? "void")
                .Append(':').Append(fn.ThrowsTypeId ?? "").Append(':').Append(fn.Summary);
            foreach (ParamModel p in fn.Parameters)
            {
                sb.Append(",P:").Append(p.CsName).Append(':').Append(p.WireName).Append(':').Append(p.SpecialKind)
                    .Append(':').Append(p.Type?.CsFullName ?? "").Append(':').Append(p.HasDefault).Append(':').Append(p.CsDefaultLiteral ?? "");
            }
        }
        foreach (EnumDefModel en in m.Enums)
        {
            sb.Append("|EN:").Append(en.Id).Append(':').Append(en.CsFullName);
            foreach (EnumMemberModel em in en.Members)
            {
                sb.Append(',').Append(em.CsName).Append('=').Append(em.WireName);
            }
        }
        foreach (ObjectDefModel o in m.Objects)
        {
            sb.Append("|O:").Append(o.Id).Append(':').Append(o.CsFullName);
            foreach (PropertyDefModel p in o.Properties)
            {
                sb.Append(',').Append(p.CsName).Append(':').Append(p.WireName).Append(':').Append(p.Type.CsFullName).Append(':').Append(p.HasDefault);
            }
        }
        foreach (UnionDefModel u in m.Unions)
        {
            sb.Append("|U:").Append(u.Id).Append(':').Append(u.DiscriminatorProperty);
            foreach (UnionVariantModel v in u.Variants)
            {
                sb.Append(',').Append(v.TagName).Append('=').Append(v.CsFullName);
            }
        }
        return sb.ToString();
    }
}
