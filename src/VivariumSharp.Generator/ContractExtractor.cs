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
    /// <summary><c>[VivariumContract]</c> のメタデータ名。</summary>
    internal const string ContractAttr = "VivariumSharp.VivariumContractAttribute";

    /// <summary><c>[VivariumCommand]</c> のメタデータ名。</summary>
    private const string CommandAttr = "VivariumSharp.VivariumCommandAttribute";

    /// <summary><c>[VivariumQuery]</c> のメタデータ名。</summary>
    private const string QueryAttr = "VivariumSharp.VivariumQueryAttribute";

    /// <summary><c>[VivariumEvent]</c> のメタデータ名。</summary>
    private const string EventAttr = "VivariumSharp.VivariumEventAttribute";

    /// <summary><c>[JsonPropertyName]</c> のメタデータ名。</summary>
    private const string JsonPropertyNameAttr = "System.Text.Json.Serialization.JsonPropertyNameAttribute";

    /// <summary><c>[JsonPolymorphic]</c> のメタデータ名。</summary>
    private const string JsonPolymorphicAttr = "System.Text.Json.Serialization.JsonPolymorphicAttribute";

    /// <summary><c>[JsonDerivedType]</c> のメタデータ名。</summary>
    private const string JsonDerivedTypeAttr = "System.Text.Json.Serialization.JsonDerivedTypeAttribute";

    /// <summary><c>[JsonStringEnumMemberName]</c> のメタデータ名。</summary>
    private const string JsonStringEnumMemberNameAttr = "System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute";

    /// <summary><c>[JsonIgnore]</c> のメタデータ名。</summary>
    private const string JsonIgnoreAttr = "System.Text.Json.Serialization.JsonIgnoreAttribute";

    /// <summary>生成 Python <c>Client</c> / <c>AsyncClient</c> の予約メンバー名一覧。</summary>
    private static readonly HashSet<string> ReservedPythonClientMembers = new(StringComparer.Ordinal)
    {
        "_conn", "ping", "transaction", "alloc_blob", "alloc_tensor",
        "open_blob", "open_tensor", "add_event_listener", "remove_event_listener",
        "poll_event", "close",
    };

    /// <summary>生成 Python 名前空間ラッパークラスの予約メンバー名一覧。</summary>
    private static readonly HashSet<string> ReservedPythonNamespaceMembers = new(StringComparer.Ordinal)
    {
        "_conn",
    };

    /// <summary>生成 Python モジュールトップレベルの予約シンボル名一覧。</summary>
    private static readonly HashSet<string> ReservedPythonTopLevelSymbols = new(StringComparer.Ordinal)
    {
        "annotations", "asyncio", "base64", "builtins", "os",
        "Callable", "dataclass", "field", "Decimal", "Enum", "StrEnum",
        "Any", "Self", "TypeAlias", "cast",
        "PACKAGE_NAME", "ENV_PREFIX", "APP_FOLDER", "_EVENT_DECODERS",
        "Events", "Client", "AsyncClient",
        "connect", "connect_async", "discover_sessions", "_discover_sessions", "resolve_connection",
        "BlobRef", "TensorRef", "SharedBlob", "SharedTensor",
        "RpcConnection", "TransactionContext", "AsyncTransactionContext",
        "EventCallback", "ProgressCallback",
        "VivariumError", "VivariumRpcError", "VivariumConnectionError", "VivariumAuthError",
        "VivariumCancelledError", "VivariumValidationError", "VivariumDomainError",
        "VivariumTransactionError", "VivariumSharedMemoryError", "VivariumMethodNotFoundError",
        "VivariumInvalidParamsError", "VivariumHostError",
    };

    /// <summary>抽出中に蓄積された診断一覧。</summary>
    private readonly List<DiagnosticInfo> _diagnostics = [];

    /// <summary>プロパティ初期化子定数値を解決するためのコンパイル情報。</summary>
    private readonly Compilation? _compilation;

    /// <summary>契約抽出器を初期化します。</summary>
    /// <param name="compilation">プロパティ初期化子の定数評価に使用するコンパイル。</param>
    public ContractExtractor(Compilation? compilation = null)
    {
        _compilation = compilation;
    }

    /// <summary>構築中の契約モデル。</summary>
    private readonly ContractModel _model = new();

    /// <summary>型シンボルから一意 ID への対応表。</summary>
    private readonly Dictionary<INamedTypeSymbol, string> _namedTypeIds = new(SymbolEqualityComparer.Default);

    /// <summary>払い出し済みの内部型 ID 集合。</summary>
    private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);

    /// <summary>払い出し済みの PascalCase 変換後 ID 集合（<c>Item_2</c> と <c>Item2</c> の衝突防止）。</summary>
    private readonly HashSet<string> _usedPascalIds = new(StringComparer.Ordinal);

    /// <summary>再帰的な型参照検出用の処理中シンボル集合。</summary>
    private readonly HashSet<INamedTypeSymbol> _inProgressTypes = new(SymbolEqualityComparer.Default);

    /// <summary>診断情報を結果一覧へ追加します。</summary>
    private void AddDiag(DiagnosticDescriptor descriptor, Location? location, params string[] args) =>
        _diagnostics.Add(new DiagnosticInfo(descriptor, location, args));

    /// <summary>契約クラスシンボルから検証済みの契約モデルと診断一覧を抽出します。</summary>
    public EquatableContractResult Extract(INamedTypeSymbol contractSymbol, SyntaxNode syntax)
    {
        Location location = syntax.GetLocation();
        AttributeData? contractData = FindAttr(contractSymbol, ContractAttr);
        if (contractData is null || contractData.ConstructorArguments.Length < 1)
        {
            return new EquatableContractResult(null, new EquatableArray<DiagnosticInfo>(_diagnostics.ToImmutableArray()));
        }

        if (syntax is not ClassDeclarationSyntax cls || !cls.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            AddDiag(Diagnostics.MustBePartial, location, contractSymbol.Name);
            return Fail();
        }
        if (contractSymbol.ContainingType is not null || contractSymbol.IsGenericType)
        {
            AddDiag(Diagnostics.MustBePartial, location, contractSymbol.Name);
            return Fail();
        }

        // 既存の JSON 契約属性をそのまま解釈して独自属性を増やさない設計にしています。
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
        var seenPyEventConsts = new HashSet<string>(StringComparer.Ordinal);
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
            string pyConstName = NamingHelpers.ToSnakeCase(topic).ToUpperInvariant();
            if (!seenPyEventConsts.Add(pyConstName))
            {
                AddDiag(Diagnostics.NameCollision, location, contractSymbol.Name, pyConstName, $"イベント名 '{topic}' から生成される Python 定数名が重複しています。");
                continue;
            }
            if (payloadSym is null)
            {
                AddDiag(Diagnostics.UnsupportedType, location, "null", topic, "イベントペイロード型が指定されていません。");
                continue;
            }
            if (contractSymbol.DeclaredAccessibility == Accessibility.Public && !IsEffectivelyPublic(payloadSym))
            {
                AddDiag(Diagnostics.UnsupportedType, location, payloadSym.ToDisplayString(), topic, "public 契約のイベントペイロード型は public である必要があります。");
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
                PyConstName = pyConstName,
                PayloadType = payloadType,
                Summary = GetNamedString(attr, "Summary") ?? string.Empty,
            });
        }

        var seenMethods = new HashSet<string>(StringComparer.Ordinal);
        var seenDispatchNames = new HashSet<string>(StringComparer.Ordinal);
        var seenTopLevelMethods = new HashSet<string>(StringComparer.Ordinal);
        var seenNamespaceAttrs = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenNamespacePascals = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenPyMethodsByNs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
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

            string dispatchName = NamingHelpers.ToPascalCase(wireName);
            if (!seenDispatchNames.Add(dispatchName))
            {
                AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, dispatchName, $"ワイヤ名 '{wireName}' から生成される C# ディスパッチャ名が重複しています。");
                continue;
            }

            string pyMethod = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(mName));
            if (string.IsNullOrEmpty(mNs))
            {
                if (ReservedPythonClientMembers.Contains(pyMethod))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, pyMethod, $"トップレベルメソッド '{wireName}' が Client の予約メンバー名と衝突しています。");
                    continue;
                }
                if (seenNamespaceAttrs.ContainsKey(pyMethod))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, pyMethod, $"トップレベルメソッド '{wireName}' が名前空間属性と衝突しています。");
                    continue;
                }
                if (!seenTopLevelMethods.Add(pyMethod))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, pyMethod, $"トップレベルメソッド '{wireName}' の Python メソッド名が重複しています。");
                    continue;
                }
            }
            else
            {
                string pyNsAttr = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(mNs));
                string nsPascal = NamingHelpers.ToPascalCase(mNs);
                if (ReservedPythonClientMembers.Contains(pyNsAttr))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, pyNsAttr, $"名前空間 '{mNs}' が Client の予約メンバー名と衝突しています。");
                    continue;
                }
                if (seenTopLevelMethods.Contains(pyNsAttr))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, pyNsAttr, $"名前空間 '{mNs}' がトップレベルメソッドと衝突しています。");
                    continue;
                }
                if (seenNamespaceAttrs.TryGetValue(pyNsAttr, out string? existingNsForAttr) && existingNsForAttr != mNs)
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, pyNsAttr, $"名前空間 '{mNs}' が '{existingNsForAttr}' の Python 属性名と衝突しています。");
                    continue;
                }
                if (seenNamespacePascals.TryGetValue(nsPascal, out string? existingNsForPascal) && existingNsForPascal != mNs)
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, nsPascal, $"名前空間 '{mNs}' が '{existingNsForPascal}' の Python クラス名と衝突しています。");
                    continue;
                }
                seenNamespaceAttrs[pyNsAttr] = mNs;
                seenNamespacePascals[nsPascal] = mNs;
                if (!seenPyMethodsByNs.TryGetValue(mNs, out HashSet<string>? nsMethods))
                {
                    nsMethods = new HashSet<string>(StringComparer.Ordinal);
                    seenPyMethodsByNs[mNs] = nsMethods;
                }
                if (ReservedPythonNamespaceMembers.Contains(pyMethod))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, $"{mNs}.{pyMethod}", $"メソッド '{wireName}' が名前空間クラスの予約メンバー名 '{pyMethod}' と衝突しています。");
                    continue;
                }
                if (!nsMethods.Add(pyMethod))
                {
                    AddDiag(Diagnostics.NameCollision, mLoc, contractSymbol.Name, $"{mNs}.{pyMethod}", $"メソッド '{wireName}' の Python メソッド名が名前空間内で重複しています。");
                    continue;
                }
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
            var seenPyParams = new HashSet<string>(StringComparer.Ordinal);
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

                if (param.RefKind != RefKind.None)
                {
                    AddDiag(Diagnostics.UnsupportedType, param.Locations.FirstOrDefault() ?? mLoc, param.Type.ToDisplayString(), $"{wireName}.{param.Name}", "ref / out / in パラメータはサポートされていません。");
                    paramOk = false;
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

                string pyParam = NamingHelpers.EscapePythonParamIdent(NamingHelpers.ToSnakeCase(param.Name));
                if (!seenPyParams.Add(pyParam))
                {
                    AddDiag(Diagnostics.NameCollision, param.Locations.FirstOrDefault() ?? mLoc, contractSymbol.Name, pyParam, $"メソッド '{wireName}' 内で Python 引数名が重複しています。");
                    paramOk = false;
                    continue;
                }
                bool hasDefault = param.HasExplicitDefaultValue;
                string? csDef = null;
                string? pyDef = null;
                bool omitWhenNone = false;
                if (hasDefault)
                {
                    (csDef, pyDef) = FormatDefaultLiteral(
                        param.ExplicitDefaultValue,
                        pType,
                        param.Locations.FirstOrDefault() ?? mLoc,
                        $"{wireName}.{param.Name}",
                        allowOmitWhenNone: true,
                        out omitWhenNone,
                        out _);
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
                    OmitWhenNone = omitWhenNone,
                    Summary = pDoc ?? string.Empty,
                });
            }

            if (paramOk)
            {
                _model.Methods.Add(methodModel);
            }
        }

        if (!ValidatePythonTopLevelSymbols(contractSymbol.Name, location))
        {
            return Fail();
        }

        _model.Fingerprint = ComputeFingerprint(_model);
        return new EquatableContractResult(_model, new EquatableArray<DiagnosticInfo>(_diagnostics.ToImmutableArray()));
    }

    /// <summary>生成される Python モジュールのトップレベルシンボル衝突（予約語および相互重複）を検査します。</summary>
    private bool ValidatePythonTopLevelSymbols(string contractName, Location loc)
    {
        var used = new HashSet<string>(ReservedPythonTopLevelSymbols, StringComparer.Ordinal);
        bool ok = true;

        bool Claim(string symbolName, string kind)
        {
            if (used.Add(symbolName))
            {
                return true;
            }
            string detail = ReservedPythonTopLevelSymbols.Contains(symbolName)
                ? $"{kind} '{symbolName}' は生成 Python SDK の予約シンボルと衝突しています。"
                : $"{kind} '{symbolName}' が生成 Python SDK の他シンボルと衝突しています。";
            AddDiag(Diagnostics.NameCollision, loc, contractName, symbolName, detail);
            ok = false;
            return false;
        }

        foreach (EnumDefModel en in _model.Enums)
        {
            Claim(NamingHelpers.ToPascalCase(en.Id), "Enum 型");
        }
        foreach (ObjectDefModel obj in _model.Objects)
        {
            Claim(NamingHelpers.ToPascalCase(obj.Id), "オブジェクト型");
        }
        foreach (UnionDefModel u in _model.Unions)
        {
            Claim(NamingHelpers.ToPascalCase(u.Id), "判別共用体型");
            foreach (UnionVariantModel v in u.Variants)
            {
                Claim(v.PyClassName, "判別共用体バリアント");
            }
        }
        foreach (string ns in _model.Methods
            .Select(m => m.Namespace)
            .Where(ns => !string.IsNullOrEmpty(ns))
            .Distinct(StringComparer.Ordinal))
        {
            string syncNs = NamingHelpers.ToPascalCase(ns) + "Namespace";
            Claim(syncNs, "名前空間クラス");
            Claim("Async" + syncNs, "非同期名前空間クラス");
        }
        foreach (string errClass in _model.Methods
            .Where(m => m.ThrowsPyErrorClass is not null)
            .Select(m => m.ThrowsPyErrorClass!)
            .Distinct(StringComparer.Ordinal))
        {
            Claim(errClass, "ドメイン例外クラス");
        }
        return ok;
    }

    /// <summary>抽出失敗時の結果を現在の診断一覧とともに返します。</summary>
    private EquatableContractResult Fail() =>
        new(null, new EquatableArray<DiagnosticInfo>(_diagnostics.ToImmutableArray()));

    /// <summary>ホスト自動注入の特殊パラメータかどうかを判定します。</summary>
    private static SpecialParamKind ClassifySpecialParam(ITypeSymbol type)
    {
        string full = type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString();
        if (full == "VivariumSharp.VivariumRequestContext") return SpecialParamKind.Context;
        if (full == "System.Threading.CancellationToken") return SpecialParamKind.CancellationToken;
        if (full == "System.IProgress<VivariumSharp.VivariumProgress>") return SpecialParamKind.Progress;
        return SpecialParamKind.None;
    }

    /// <summary>ハンドラ戻り値型を同期/非同期の形状と内部ペイロード型へ分類します。</summary>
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

    /// <summary>Roslyn 型シンボルを検証し、<see cref="TypeRefModel"/> へ変換します。</summary>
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

            bool isPolymorphic = HasAttr(generic, JsonPolymorphicAttr)
                || generic.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == JsonDerivedTypeAttr);
            if (isPolymorphic && generic.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
            {
                if (generic.TypeKind == TypeKind.Struct)
                {
                    AddDiag(Diagnostics.InvalidPolymorphicType, loc, generic.ToDisplayString(), "構造体を判別共用体の基底型にすることはできません。");
                    return null;
                }
                string? uid = RegisterUnion(generic, loc);
                return uid is null ? null : new TypeRefModel
                {
                    Kind = ModelTypeKind.Union,
                    CsFullName = csFull,
                    IsNullable = isNullable,
                    NamedTypeId = uid,
                };
            }

            if (generic.TypeKind is TypeKind.Class or TypeKind.Struct)
            {
                if (generic.IsRefLikeType || generic.IsUnboundGenericType || generic.SpecialType != SpecialType.None)
                {
                    AddDiag(Diagnostics.UnsupportedType, loc, symbol.ToDisplayString(), context, "シリアライズ対象の型としてサポートされていません。");
                    return null;
                }
                if (ImplementsIEnumerable(generic))
                {
                    AddDiag(Diagnostics.UnsupportedType, loc, symbol.ToDisplayString(), context, "未対応のコレクション型です。配列、List<T>、IReadOnlyList<T>、Dictionary<string, T>、または IReadOnlyDictionary<string, T> を使用してください。");
                    return null;
                }
                if (IsSystemNamespace(generic))
                {
                    AddDiag(Diagnostics.UnsupportedType, loc, symbol.ToDisplayString(), context, "未対応の System BCL 型です。");
                    return null;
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

    /// <summary>プリミティブまたは組み込み記述子型の <see cref="TypeRefModel"/> を生成します。</summary>
    private static TypeRefModel Primitive(ModelTypeKind kind, string csFull, bool isNullable, bool isValueType) =>
        new() { Kind = kind, CsFullName = csFull, IsNullable = isNullable, IsValueType = isValueType };

    /// <summary>名前付き型シンボルにモデル内で一意な識別子を割り当てます。</summary>
    private string AllocateUniqueId(INamedTypeSymbol symbol)
    {
        if (_namedTypeIds.TryGetValue(symbol, out string? existing))
        {
            return existing;
        }
        string candidate = symbol.Name;
        int suffix = 2;
        while (_usedIds.Contains(candidate) || _usedPascalIds.Contains(NamingHelpers.ToPascalCase(candidate)))
        {
            candidate = $"{symbol.Name}_{suffix++}";
        }
        _usedIds.Add(candidate);
        _usedPascalIds.Add(NamingHelpers.ToPascalCase(candidate));
        _namedTypeIds[symbol] = candidate;
        return candidate;
    }

    /// <summary>判別共用体バリアント用の重複しない内部識別子を払い出します。</summary>
    private string AllocateUniqueVariantId(string preferred)
    {
        string candidate = preferred;
        int suffix = 2;
        while (_usedIds.Contains(candidate) || _usedPascalIds.Contains(NamingHelpers.ToPascalCase(candidate)))
        {
            candidate = $"{preferred}_{suffix++}";
        }
        _usedIds.Add(candidate);
        _usedPascalIds.Add(NamingHelpers.ToPascalCase(candidate));
        return candidate;
    }

    /// <summary>型（配列要素・ジェネリック型引数を含む）が外部から <c>public</c> に参照可能か判定します。</summary>
    private static bool IsEffectivelyPublic(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol arr)
        {
            return IsEffectivelyPublic(arr.ElementType);
        }
        if (type is INamedTypeSymbol named)
        {
            if (named.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
            for (INamedTypeSymbol? cur = named.ContainingType; cur is not null; cur = cur.ContainingType)
            {
                if (cur.DeclaredAccessibility != Accessibility.Public)
                {
                    return false;
                }
            }
            foreach (ITypeSymbol arg in named.TypeArguments)
            {
                if (!IsEffectivelyPublic(arg))
                {
                    return false;
                }
            }
            return true;
        }
        return type.DeclaredAccessibility is Accessibility.Public or Accessibility.NotApplicable;
    }

    /// <summary>型が <c>System.Collections.IEnumerable</c> を実装しているか判定します。</summary>
    private static bool ImplementsIEnumerable(INamedTypeSymbol type)
    {
        if (type.ToDisplayString() == "System.Collections.IEnumerable")
        {
            return true;
        }
        return type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Collections.IEnumerable");
    }

    /// <summary>型が <c>System</c> または <c>System.*</c> 名前空間に属するか判定します。</summary>
    private static bool IsSystemNamespace(INamedTypeSymbol type)
    {
        INamespaceSymbol ns = type.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return false;
        }
        while (ns is not null && !ns.IsGlobalNamespace)
        {
            if (ns.ContainingNamespace is null || ns.ContainingNamespace.IsGlobalNamespace)
            {
                return string.Equals(ns.Name, "System", StringComparison.Ordinal);
            }
            ns = ns.ContainingNamespace;
        }
        return false;
    }

    /// <summary>列挙型をモデルへ登録し、割り当てた ID を返します。</summary>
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
        var seenWireNames = new HashSet<string>(StringComparer.Ordinal);
        var seenPyNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (IFieldSymbol field in sym.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.HasConstantValue) continue;
            AttributeData? memberAttr = FindAttr(field, JsonStringEnumMemberNameAttr);
            string wire = memberAttr is { ConstructorArguments.Length: > 0 } && memberAttr.ConstructorArguments[0].Value is string w && !string.IsNullOrEmpty(w)
                ? w
                : NamingHelpers.ToSnakeCase(field.Name);
            if (!seenWireNames.Add(wire))
            {
                AddDiag(Diagnostics.NameCollision, field.Locations.FirstOrDefault(), sym.Name, wire, $"列挙型 '{sym.Name}' 内でワイヤ名 '{wire}' が重複しています。");
                continue;
            }
            string pyName = NamingHelpers.ToSnakeCase(field.Name).ToUpperInvariant();
            if (!seenPyNames.Add(pyName))
            {
                // StrEnum のメンバー名重複は Python import 時に TypeError となるためコンパイル時に拒否する。
                AddDiag(Diagnostics.NameCollision, field.Locations.FirstOrDefault(), sym.Name, pyName, $"列挙型 '{sym.Name}' 内で Python メンバー名 '{pyName}' が重複しています。");
                continue;
            }
            model.Members.Add(new EnumMemberModel
            {
                CsName = field.Name,
                WireName = wire,
                PyName = pyName,
                ConstantValue = field.ConstantValue,
            });
        }
        _model.Enums.Add(model);
        return id;
    }

    /// <summary><c>[JsonPolymorphic]</c> 判別共用体を検証・登録し、割り当てた ID を返します。</summary>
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
            if (derived.TypeKind is not (TypeKind.Class or TypeKind.Struct) || derived.IsAbstract)
            {
                AddDiag(
                    Diagnostics.InvalidPolymorphicType,
                    attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? loc,
                    sym.ToDisplayString(),
                    $"バリアント型 '{derived.ToDisplayString()}' は具象クラスまたは構造体である必要があります。");
                continue;
            }
            if (!IsValidDerivedVariant(sym, derived))
            {
                AddDiag(
                    Diagnostics.InvalidPolymorphicType,
                    attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? loc,
                    sym.ToDisplayString(),
                    $"バリアント型 '{derived.ToDisplayString()}' は '{sym.ToDisplayString()}' を継承または実装している必要があります。");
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

            string variantId = AllocateUniqueVariantId($"{id}_{derived.Name}");
            ObjectDefModel? objModel = BuildObjectModel(derived, variantId, loc, skipDiscriminator: disc);
            if (objModel is null)
            {
                continue;
            }
            unionModel.Variants.Add(new UnionVariantModel
            {
                TagName = tag,
                CsFullName = derived.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ShortName = derived.Name,
                PyClassName = $"{NamingHelpers.ToPascalCase(variantId)}",
                ObjectModel = objModel,
            });
        }
        return id;
    }

    /// <summary>派生バリアント型が判別共用体の基底型を継承、またはインターフェースを実装しているか判定します。</summary>
    private static bool IsValidDerivedVariant(INamedTypeSymbol unionSym, INamedTypeSymbol derived)
    {
        if (SymbolEqualityComparer.Default.Equals(unionSym, derived))
        {
            return false;
        }
        if (unionSym.TypeKind == TypeKind.Interface)
        {
            return derived.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, unionSym));
        }
        for (INamedTypeSymbol? cur = derived.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(cur, unionSym))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>複合オブジェクト型を再帰ガード付きでモデルへ登録します。</summary>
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

    /// <summary>オブジェクト型またはユニオンバリアントから <see cref="ObjectDefModel"/> を構築します。</summary>
    private ObjectDefModel? BuildObjectModel(INamedTypeSymbol sym, string id, Location loc, string? skipDiscriminator)
    {
        if (sym.IsAbstract)
        {
            AddDiag(
                Diagnostics.UnsupportedType,
                loc,
                sym.ToDisplayString(),
                sym.Name,
                "抽象型または静的型は直接シリアライズできません。判別共用体として扱う場合は [JsonPolymorphic] と [JsonDerivedType] を指定してください。");
            return null;
        }

        IMethodSymbol? primaryCtor = sym.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public && !c.IsImplicitlyDeclared && c.Parameters.Length > 0)
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault();

        // struct の暗黙引数なしコンストラクタ（IsImplicitlyDeclared）は明示デフォルト構築とみなさない。
        bool hasExplicitParameterless = sym.InstanceConstructors.Any(
            c => c.DeclaredAccessibility == Accessibility.Public && !c.IsImplicitlyDeclared && c.Parameters.Length == 0);

        bool usePositional = primaryCtor is not null && (!hasExplicitParameterless || sym.IsRecord);
        if (!usePositional && !sym.IsValueType
            && !sym.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length == 0))
        {
            AddDiag(
                Diagnostics.UnsupportedType,
                loc,
                sym.ToDisplayString(),
                sym.Name,
                "復元には public な引数なしコンストラクタ、または公開プロパティに対応する public コンストラクタが必要です。");
            return null;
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

        // BaseType を基底 -> 派生の順に辿り、継承したプロパティも含めて最派生側の宣言を採用する。
        var hierarchy = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? cur = sym;
            cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
            cur = cur.BaseType)
        {
            hierarchy.Add(cur);
        }
        hierarchy.Reverse();

        var collectedProps = new List<IPropertySymbol>();
        var propIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (INamedTypeSymbol level in hierarchy)
        {
            foreach (IFieldSymbol field in level.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsStatic || field.IsImplicitlyDeclared || field.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }
                if (HasAttr(field, JsonIgnoreAttr))
                {
                    continue;
                }
                AddDiag(
                    Diagnostics.UnsupportedType,
                    field.Locations.FirstOrDefault() ?? loc,
                    sym.ToDisplayString(),
                    $"{sym.Name}.{field.Name}",
                    "公開インスタンスフィールドはシリアライズされません。公開プロパティを使用してください。");
                return null;
            }
            foreach (IPropertySymbol prop in level.GetMembers().OfType<IPropertySymbol>())
            {
                if (prop.IsStatic || prop.IsIndexer || prop.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }
                if (prop.Name == "EqualityContract")
                {
                    continue;
                }
                if (propIndexByName.TryGetValue(prop.Name, out int existingIdx))
                {
                    collectedProps[existingIdx] = prop;
                }
                else
                {
                    propIndexByName[prop.Name] = collectedProps.Count;
                    collectedProps.Add(prop);
                }
            }
        }

        var seenProps = new HashSet<string>(StringComparer.Ordinal);
        var seenPyProps = new HashSet<string>(StringComparer.Ordinal);
        foreach (IPropertySymbol prop in collectedProps)
        {
            if (HasAttr(prop, JsonIgnoreAttr) || prop.GetMethod is null)
            {
                continue;
            }

            bool fromCtor = ctorParamMap.TryGetValue(prop.Name, out (IParameterSymbol Param, int Index) ctorInfo);
            IMethodSymbol? setMethod = prop.SetMethod ?? prop.OverriddenProperty?.SetMethod;
            bool hasPublicSetter = setMethod is not null && setMethod.DeclaredAccessibility == Accessibility.Public;
            // 位置指定レコード／struct であっても、コンストラクタ引数でも setter 付きでもない計算プロパティは除外する。
            if (!fromCtor && !hasPublicSetter)
            {
                continue;
            }

            AttributeData? jsonProp = FindAttr(prop, JsonPropertyNameAttr);
            string wireName = jsonProp is { ConstructorArguments.Length: > 0 } && jsonProp.ConstructorArguments[0].Value is string jp && !string.IsNullOrEmpty(jp)
                ? jp
                : NamingHelpers.ToCamelCase(prop.Name);
            if (skipDiscriminator is not null && string.Equals(wireName, skipDiscriminator, StringComparison.Ordinal))
            {
                AddDiag(
                    Diagnostics.InvalidPolymorphicType,
                    prop.Locations.FirstOrDefault() ?? loc,
                    sym.ToDisplayString(),
                    $"バリアント型 '{sym.Name}' のプロパティ '{prop.Name}' が判別子プロパティ名 '{skipDiscriminator}' と衝突しています。");
                return null;
            }
            if (!seenProps.Add(wireName))
            {
                AddDiag(
                    Diagnostics.NameCollision,
                    prop.Locations.FirstOrDefault() ?? loc,
                    sym.Name,
                    wireName,
                    $"型 '{sym.Name}' 内で JSON プロパティ名 '{wireName}' が重複しています。");
                return null;
            }

            string pyName = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(prop.Name));
            if (!seenPyProps.Add(pyName))
            {
                AddDiag(Diagnostics.NameCollision, prop.Locations.FirstOrDefault() ?? loc, sym.Name, pyName, $"型 '{sym.Name}' 内で Python プロパティ名が重複しています。");
                return null;
            }

            TypeRefModel? pType = MapType(prop.Type, prop.Locations.FirstOrDefault() ?? loc, $"{sym.Name}.{prop.Name}");
            if (pType is null) return null;

            bool hasDefault = fromCtor && ctorInfo.Param.HasExplicitDefaultValue;
            string? csDef = null;
            string? pyDef = null;
            bool usesDefaultFactory = false;
            if (hasDefault)
            {
                (csDef, pyDef) = FormatDefaultLiteral(
                    ctorInfo.Param.ExplicitDefaultValue,
                    pType,
                    prop.Locations.FirstOrDefault() ?? loc,
                    $"{sym.Name}.{prop.Name}",
                    allowOmitWhenNone: false,
                    out _,
                    out usesDefaultFactory);
            }
            else if (TryExtractPropertyInitializerDefault(prop, pType, out object? initConstValue))
            {
                // POCO のプロパティ初期化子（例: public int Limit { get; init; } = 50;）も既定値として反映する。
                hasDefault = true;
                (csDef, pyDef) = FormatDefaultLiteral(
                    initConstValue,
                    pType,
                    prop.Locations.FirstOrDefault() ?? loc,
                    $"{sym.Name}.{prop.Name}",
                    allowOmitWhenNone: false,
                    out _,
                    out usesDefaultFactory);
            }

            obj.Properties.Add(new PropertyDefModel
            {
                CsName = prop.Name,
                WireName = wireName,
                PyName = pyName,
                Type = pType,
                HasDefault = hasDefault,
                CsDefaultLiteral = csDef,
                PyDefaultLiteral = pyDef,
                UsesDefaultFactory = usesDefaultFactory,
                IsRequired = prop.IsRequired || (fromCtor && !hasDefault && !pType.IsNullable),
                FromConstructor = fromCtor,
                ConstructorOrder = fromCtor ? ctorInfo.Index : int.MaxValue,
                Summary = ParseXmlDocs(prop).Summary,
            });
        }

        if (obj.Properties.Count == 0 && !sym.IsRecord && skipDiscriminator is null)
        {
            AddDiag(
                Diagnostics.UnsupportedType,
                loc,
                sym.ToDisplayString(),
                sym.Name,
                "シリアライズ可能な公開プロパティが 1 つも見つかりません。空オブジェクトには空 record を使用してください。");
            return null;
        }

        if (usePositional && primaryCtor is not null)
        {
            int matchedCtorCount = obj.Properties.Count(p => p.FromConstructor);
            if (matchedCtorCount != primaryCtor.Parameters.Length)
            {
                AddDiag(
                    Diagnostics.UnsupportedType,
                    primaryCtor.Locations.FirstOrDefault() ?? loc,
                    sym.ToDisplayString(),
                    sym.Name,
                    $"コンストラクタ引数（{primaryCtor.Parameters.Length} 件）に対応する公開プロパティ（{matchedCtorCount} 件）が不足しています。");
                return null;
            }
        }

        return obj;
    }

    /// <summary>プロパティ宣言の初期化子式からコンパイル時定数または <c>default</c> 既定値を抽出します。</summary>
    private bool TryExtractPropertyInitializerDefault(IPropertySymbol prop, TypeRefModel pType, out object? defaultValue)
    {
        defaultValue = null;
        if (_compilation is null)
        {
            return false;
        }
        foreach (SyntaxReference syntaxRef in prop.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is not PropertyDeclarationSyntax { Initializer.Value: { } initExpr })
            {
                continue;
            }
            if (!_compilation.ContainsSyntaxTree(initExpr.SyntaxTree))
            {
                continue;
            }
            ExpressionSyntax unwrapped = initExpr;
            while (unwrapped is ParenthesizedExpressionSyntax paren)
            {
                unwrapped = paren.Expression;
            }
            // CS8618 抑止の定型記法（= null!; / = default!; / = default(T)!;）は既定値ではなく必須フィールドとして扱う。
            if (unwrapped.IsKind(SyntaxKind.SuppressNullableWarningExpression))
            {
                return false;
            }
            SemanticModel sem = _compilation.GetSemanticModel(unwrapped.SyntaxTree);
            Optional<object?> constVal = sem.GetConstantValue(unwrapped);
            if (constVal.HasValue)
            {
                if (constVal.Value is null && !pType.IsNullable && !pType.IsValueType)
                {
                    return false;
                }
                defaultValue = constVal.Value;
                return true;
            }
            if ((unwrapped.IsKind(SyntaxKind.DefaultLiteralExpression) || unwrapped is DefaultExpressionSyntax)
                && (pType.IsNullable || (pType.IsValueType && pType.Kind != ModelTypeKind.Object)))
            {
                defaultValue = null;
                return true;
            }
        }
        return false;
    }

    /// <summary>コンパイル時既定値を C# / Python のリテラル表現ペアへ整形します。</summary>
    private (string Cs, string Py) FormatDefaultLiteral(
        object? value,
        TypeRefModel type,
        Location loc,
        string ownerName,
        bool allowOmitWhenNone,
        out bool omitParamWhenNone,
        out bool usesDefaultFactory)
    {
        omitParamWhenNone = false;
        usesDefaultFactory = false;

        if (type.Kind == ModelTypeKind.Enum)
        {
            if (value is null && type.IsNullable)
            {
                return ("default", "None");
            }
            string targetVal = value is null ? "0" : (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0");
            EnumDefModel? enumDef = _model.Enums.FirstOrDefault(e => e.Id == type.NamedTypeId);
            if (enumDef is not null)
            {
                EnumMemberModel? matched = enumDef.Members.FirstOrDefault(m =>
                    m.ConstantValue is not null && Equals(Convert.ToString(m.ConstantValue, CultureInfo.InvariantCulture), targetVal));
                if (matched is not null)
                {
                    return ($"{type.CsFullName}.{NamingHelpers.EscapeCSharpIdent(matched.CsName)}", $"{NamingHelpers.ToPascalCase(enumDef.Id)}.{matched.PyName}");
                }
            }
            AddDiag(Diagnostics.UnsupportedType, loc, type.CsFullName, ownerName, $"列挙型既定値 '{targetVal}' に対応するメンバーが定義されていません。");
            return ($"({type.CsFullName}){targetVal}", "None");
        }

        if (value is null)
        {
            if (type.IsNullable)
            {
                return ("default", "None");
            }
            if (!type.IsValueType)
            {
                AddDiag(Diagnostics.UnsupportedType, loc, type.CsFullName, ownerName, "非 Nullable 参照型には null 既定値を指定できません。Nullable 型（'?'）を使用してください。");
                return ("default!", "None");
            }

            // Guid・TimeSpan・Half・ReadOnlyMemory<byte>・struct の `= default` は Roslyn 上で ExplicitDefaultValue == null になるため型別に正規化する。
            switch (type.Kind)
            {
                case ModelTypeKind.Bool:
                    return ("false", "False");
                case ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16
                    or ModelTypeKind.Int32 or ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64:
                    return ("0", "0");
                case ModelTypeKind.Half or ModelTypeKind.Float or ModelTypeKind.Double or ModelTypeKind.TimeSpan:
                    return ("default", "0.0");
                case ModelTypeKind.Decimal:
                    return ("0m", "Decimal(\"0\")");
                case ModelTypeKind.Guid:
                    return ("default", "\"00000000-0000-0000-0000-000000000000\"");
                case ModelTypeKind.DateTimeOffset:
                    return ("default", "\"0001-01-01T00:00:00.0000000+00:00\"");
                case ModelTypeKind.Bytes:
                    return ("default", "b\"\"");
                case ModelTypeKind.Object:
                    if (allowOmitWhenNone)
                    {
                        omitParamWhenNone = true;
                        return ("default", "None");
                    }
                    if (TryBuildZeroValuePyExpr(type, [], out string zeroExpr))
                    {
                        usesDefaultFactory = true;
                        return ("default", zeroExpr);
                    }
                    AddDiag(Diagnostics.UnsupportedType, loc, type.CsFullName, ownerName, "値型オブジェクトの既定値 `default` を Python dataclass 既定値へ変換できません（必須参照フィールドを含みます）。");
                    return ("default", "None");
                default:
                    AddDiag(Diagnostics.UnsupportedType, loc, type.CsFullName, ownerName, "この値型の `default` 既定値はサポートされていません。");
                    return ("default", "None");
            }
        }
        if (value is float floatVal && (float.IsNaN(floatVal) || float.IsInfinity(floatVal)))
        {
            AddDiag(Diagnostics.UnsupportedType, loc, type.CsFullName, ownerName, "JSON-RPC は非有限の浮動小数点数（NaN / Infinity）を既定値に使用できません。");
            return ("default", "0.0");
        }
        if (value is double doubleVal && (double.IsNaN(doubleVal) || double.IsInfinity(doubleVal)))
        {
            AddDiag(Diagnostics.UnsupportedType, loc, type.CsFullName, ownerName, "JSON-RPC は非有限の浮動小数点数（NaN / Infinity）を既定値に使用できません。");
            return ("default", "0.0");
        }
        return value switch
        {
            bool b => (b ? "true" : "false", b ? "True" : "False"),
            string s => (NamingHelpers.EscapeCSharpString(s), NamingHelpers.EscapePythonString(s)),
            float f => (f.ToString("R", CultureInfo.InvariantCulture) + "f", f.ToString("R", CultureInfo.InvariantCulture)),
            double d => (d.ToString("R", CultureInfo.InvariantCulture), d.ToString("R", CultureInfo.InvariantCulture)),
            decimal m => (m.ToString(CultureInfo.InvariantCulture) + "m", $"Decimal({NamingHelpers.EscapePythonString(m.ToString(CultureInfo.InvariantCulture))})"),
            long l => (l.ToString(CultureInfo.InvariantCulture) + "L", l.ToString(CultureInfo.InvariantCulture)),
            ulong ul => (ul.ToString(CultureInfo.InvariantCulture) + "UL", ul.ToString(CultureInfo.InvariantCulture)),
            uint ui => (ui.ToString(CultureInfo.InvariantCulture) + "U", ui.ToString(CultureInfo.InvariantCulture)),
            _ => (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "default!", Convert.ToString(value, CultureInfo.InvariantCulture) ?? "None"),
        };
    }

    /// <summary>値型オブジェクトを Python のゼロ値コンストラクタ式へ再帰的に変換します。</summary>
    private bool TryBuildZeroValuePyExpr(TypeRefModel type, HashSet<string> visiting, out string expr)
    {
        expr = string.Empty;
        if (type.IsNullable)
        {
            expr = "None";
            return true;
        }
        if (!type.IsValueType)
        {
            return false;
        }
        switch (type.Kind)
        {
            case ModelTypeKind.Bool:
                expr = "False";
                return true;
            case ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16
                or ModelTypeKind.Int32 or ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64:
                expr = "0";
                return true;
            case ModelTypeKind.Half or ModelTypeKind.Float or ModelTypeKind.Double or ModelTypeKind.TimeSpan:
                expr = "0.0";
                return true;
            case ModelTypeKind.Decimal:
                expr = "Decimal(\"0\")";
                return true;
            case ModelTypeKind.Guid:
                expr = "\"00000000-0000-0000-0000-000000000000\"";
                return true;
            case ModelTypeKind.DateTimeOffset:
                expr = "\"0001-01-01T00:00:00.0000000+00:00\"";
                return true;
            case ModelTypeKind.Bytes:
                expr = "b\"\"";
                return true;
            case ModelTypeKind.Enum:
                EnumDefModel? enumDef = _model.Enums.FirstOrDefault(e => e.Id == type.NamedTypeId);
                EnumMemberModel? zero = enumDef?.Members.FirstOrDefault(m =>
                    m.ConstantValue is not null && Equals(Convert.ToString(m.ConstantValue, CultureInfo.InvariantCulture), "0"));
                if (enumDef is null || zero is null)
                {
                    return false;
                }
                expr = $"{NamingHelpers.ToPascalCase(enumDef.Id)}.{zero.PyName}";
                return true;
            case ModelTypeKind.Object:
                if (!visiting.Add(type.NamedTypeId))
                {
                    return false;
                }
                try
                {
                    ObjectDefModel? obj = _model.Objects.FirstOrDefault(o => o.Id == type.NamedTypeId);
                    if (obj is null)
                    {
                        return false;
                    }
                    var args = new List<string>(obj.Properties.Count);
                    foreach (PropertyDefModel p in obj.Properties)
                    {
                        if (p.HasDefault && p.PyDefaultLiteral is not null && !p.UsesDefaultFactory)
                        {
                            args.Add($"{p.PyName}={p.PyDefaultLiteral}");
                        }
                        else if (TryBuildZeroValuePyExpr(p.Type, visiting, out string propZero))
                        {
                            args.Add($"{p.PyName}={propZero}");
                        }
                        else
                        {
                            return false;
                        }
                    }
                    expr = $"{NamingHelpers.ToPascalCase(obj.Id)}({string.Join(", ", args)})";
                    return true;
                }
                finally
                {
                    visiting.Remove(type.NamedTypeId);
                }
            default:
                return false;
        }
    }

    /// <summary>ワイヤ名を検証し、名前空間部とメソッド/イベント名へ分割します。</summary>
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
        // 予約接頭辞（rpc. / $/）と衝突するワイヤ名はコンパイル時に拒否します。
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

    /// <summary>メソッド名末尾の <c>Async</c> 接尾辞を取り除きます。</summary>
    private static string StripAsyncSuffix(string name) =>
        name.EndsWith("Async", StringComparison.Ordinal) && name.Length > 5
            ? name.Substring(0, name.Length - 5)
            : name;

    /// <summary>指定メタデータ名に一致する最初の属性データを取得します。</summary>
    private static AttributeData? FindAttr(ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == metadataName);

    /// <summary>指定メタデータ名の属性が付与されているかを返します。</summary>
    private static bool HasAttr(ISymbol symbol, string metadataName) => FindAttr(symbol, metadataName) is not null;

    /// <summary>属性の名前付き文字列引数を取得します。</summary>
    private static string? GetNamedString(AttributeData attr, string name)
    {
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Value is string s) return s;
        }
        return null;
    }

    /// <summary>属性の名前付き型引数を取得します。</summary>
    private static ITypeSymbol? GetNamedType(AttributeData attr, string name)
    {
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            if (kv.Key == name && kv.Value.Value is ITypeSymbol t) return t;
        }
        return null;
    }

    /// <summary>シンボルの XML ドキュメントコメントから概要と引数説明を抽出します。</summary>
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

    /// <summary>XML ドキュメント文字列の改行と連続空白を単一スペースへ正規化します。</summary>
    private static string NormalizeDocText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return string.Join(" ", raw!.Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>型参照の全構造（Null 許容性・格納形式・要素型）を再帰的にフィンガープリントへ追記します。</summary>
    private static void AppendTypeRef(StringBuilder sb, TypeRefModel? t)
    {
        if (t is null)
        {
            sb.Append("void");
            return;
        }
        sb.Append(t.Kind)
            .Append(':').Append(t.CsFullName)
            .Append(t.IsNullable ? '?' : '!')
            .Append(t.IsValueType ? 'V' : 'R')
            .Append(':').Append(t.NamedTypeId)
            .Append(':').Append(t.ListStorage)
            .Append(':').Append(t.MapStorage)
            .Append(':').Append(t.BytesStorage);
        if (t.ElementType is not null)
        {
            sb.Append('[');
            AppendTypeRef(sb, t.ElementType);
            sb.Append(']');
        }
        if (t.ValueType is not null)
        {
            sb.Append('{');
            AppendTypeRef(sb, t.ValueType);
            sb.Append('}');
        }
    }

    /// <summary>オブジェクト定義の全プロパティ・既定値・要約をフィンガープリントへ追記します。</summary>
    private static void AppendObjectDef(StringBuilder sb, ObjectDefModel o)
    {
        sb.Append(o.Id).Append(':').Append(o.CsFullName).Append(':').Append(o.ShortName)
            .Append(':').Append(o.UsePositionalCtor).Append(':').Append(o.IsValueType)
            .Append(':').Append(o.Summary);
        foreach (PropertyDefModel p in o.Properties)
        {
            sb.Append(',').Append(p.CsName).Append(':').Append(p.WireName).Append(':').Append(p.PyName).Append(':');
            AppendTypeRef(sb, p.Type);
            sb.Append(':').Append(p.HasDefault).Append(':').Append(p.CsDefaultLiteral ?? "")
                .Append(':').Append(p.PyDefaultLiteral ?? "").Append(':').Append(p.UsesDefaultFactory)
                .Append(':').Append(p.IsRequired).Append(':').Append(p.FromConstructor)
                .Append(':').Append(p.ConstructorOrder).Append(':').Append(p.Summary);
        }
    }

    /// <summary>インクリメンタル生成キャッシュ判定用の正規化フィンガープリントを生成します。</summary>
    private static string ComputeFingerprint(ContractModel m)
    {
        var sb = new StringBuilder(2048);
        sb.Append(m.Namespace).Append('|').Append(m.TypeName).Append('|').Append(m.Accessibility)
            .Append('|').Append(m.PackageName).Append('|').Append(m.EnvPrefix).Append('|').Append(m.AppFolder);
        foreach (EventModel e in m.Events)
        {
            sb.Append("|E:").Append(e.Topic).Append(':').Append(e.CsPascalName).Append(':').Append(e.PyConstName).Append(':');
            AppendTypeRef(sb, e.PayloadType);
            sb.Append(':').Append(e.Summary);
        }
        foreach (MethodModel fn in m.Methods)
        {
            sb.Append("|M:").Append(fn.WireName).Append(':').Append(fn.IsQuery).Append(':').Append(fn.CsMethodName)
                .Append(':').Append(fn.ReturnShape).Append(':');
            AppendTypeRef(sb, fn.ReturnType);
            sb.Append(':').Append(fn.ThrowsTypeId ?? "").Append(':').Append(fn.ThrowsCsFullName ?? "")
                .Append(':').Append(fn.ThrowsPyErrorClass ?? "").Append(':').Append(fn.Summary);
            foreach (ParamModel p in fn.Parameters)
            {
                sb.Append(",P:").Append(p.CsName).Append(':').Append(p.WireName).Append(':').Append(p.PyName)
                    .Append(':').Append(p.SpecialKind).Append(':');
                AppendTypeRef(sb, p.Type);
                sb.Append(':').Append(p.HasDefault).Append(':').Append(p.CsDefaultLiteral ?? "")
                    .Append(':').Append(p.PyDefaultLiteral ?? "").Append(':').Append(p.OmitWhenNone)
                    .Append(':').Append(p.Summary);
            }
        }
        foreach (EnumDefModel en in m.Enums)
        {
            sb.Append("|EN:").Append(en.Id).Append(':').Append(en.CsFullName).Append(':').Append(en.ShortName).Append(':').Append(en.Summary);
            foreach (EnumMemberModel em in en.Members)
            {
                sb.Append(',').Append(em.CsName).Append('=').Append(em.WireName).Append(':').Append(em.PyName)
                    .Append(':').Append(Convert.ToString(em.ConstantValue, CultureInfo.InvariantCulture) ?? "");
            }
        }
        foreach (ObjectDefModel o in m.Objects)
        {
            sb.Append("|O:");
            AppendObjectDef(sb, o);
        }
        foreach (UnionDefModel u in m.Unions)
        {
            sb.Append("|U:").Append(u.Id).Append(':').Append(u.CsFullName).Append(':').Append(u.ShortName)
                .Append(':').Append(u.DiscriminatorProperty).Append(':').Append(u.Summary);
            foreach (UnionVariantModel v in u.Variants)
            {
                sb.Append(",V:").Append(v.TagName).Append('=').Append(v.CsFullName)
                    .Append(':').Append(v.ShortName).Append(':').Append(v.PyClassName).Append(':');
                AppendObjectDef(sb, v.ObjectModel);
            }
        }
        return sb.ToString();
    }
}
