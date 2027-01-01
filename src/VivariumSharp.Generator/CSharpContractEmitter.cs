using System.Globalization;
using System.Text;

namespace VivariumSharp.Generator;

/// <summary>
/// <see cref="ContractModel"/> からリフレクションゼロの C# JSON コーデック、ディスパッチャ、
/// ホスト生成・イベント配信・Python SDK 出力メソッドを生成します。
/// </summary>
internal static class CSharpContractEmitter
{
    /// <summary>ネストした配列・辞書用の重複排除済みリーダーヘルパーメソッド群を収集します。</summary>
    private sealed class HelperCollector
    {
        /// <summary>生成済みヘルパーメソッドソース一覧。</summary>
        private readonly List<string> _methods = [];
        /// <summary>配列型キーと生成メソッド名のマップ。</summary>
        private readonly Dictionary<string, string> _listHelpers = new(StringComparer.Ordinal);
        /// <summary>辞書型キーと生成メソッド名のマップ。</summary>
        private readonly Dictionary<string, string> _mapHelpers = new(StringComparer.Ordinal);
        /// <summary>一意なヘルパーメソッド連番。</summary>
        private int _seq;
        /// <summary>Decimal 厳密デコーダーを生成済みかどうか。</summary>
        private bool _hasDecimalReader;

        /// <summary>128-bit <see cref="decimal"/> を <c>TryParse</c> で厳密復元するヘルパーを取得または生成します。</summary>
        public string GetOrAddDecimalReader()
        {
            const string name = "__ReadDecimal";
            if (_hasDecimalReader)
            {
                return name;
            }
            _hasDecimalReader = true;
            var hb = new StringBuilder();
            hb.AppendLine("    /// <summary>JSON 文字列または数値トークンから 128-bit decimal を厳密復元します。</summary>");
            hb.AppendLine("    private static decimal __ReadDecimal(ref Utf8JsonReader r)");
            hb.AppendLine("    {");
            hb.AppendLine("        if (r.TokenType == JsonTokenType.String)");
            hb.AppendLine("        {");
            hb.AppendLine("            string? s = r.GetString();");
            hb.AppendLine("            if (decimal.TryParse(s, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out decimal parsed))");
            hb.AppendLine("            {");
            hb.AppendLine("                return parsed;");
            hb.AppendLine("            }");
            hb.AppendLine("            throw new JsonException($\"不正な 10 進数値文字列です: '{s}'。\");");
            hb.AppendLine("        }");
            hb.AppendLine("        return r.GetDecimal();");
            hb.AppendLine("    }");
            _methods.Add(hb.ToString());
            return name;
        }

        /// <summary>配列型に対応するリーダーヘルパーを取得または生成します。</summary>
        public string GetOrAddListReader(TypeRefModel listType)
        {
            string key = $"{listType.ListStorage}:{FormatCsType(listType.ElementType!)}";
            if (_listHelpers.TryGetValue(key, out string? existing))
            {
                return existing;
            }
            string name = $"__ReadList_{++_seq}";
            _listHelpers[key] = name;

            string elemCs = FormatCsType(listType.ElementType!);
            string retCs = FormatCsTypeNonNull(listType);
            string readElem = ReadExpr(listType.ElementType!, "r", this);
            string convert = listType.ListStorage == ListStorageKind.Array ? "[.. __list]" : "__list";

            var hb = new StringBuilder();
            hb.AppendLine("    /// <summary>JSON 配列を読み取ります。</summary>");
            hb.Append("    private static ").Append(retCs).Append(' ').Append(name).AppendLine("(ref Utf8JsonReader r)");
            hb.AppendLine("    {");
            hb.AppendLine("        if (r.TokenType != JsonTokenType.StartArray) throw new JsonException(\"JSON 配列が必要です。\");");
            hb.Append("        var __list = new List<").Append(elemCs).AppendLine(">();");
            hb.AppendLine("        while (r.Read() && r.TokenType != JsonTokenType.EndArray)");
            hb.AppendLine("        {");
            hb.Append("            __list.Add(").Append(readElem).AppendLine(");");
            hb.AppendLine("        }");
            hb.Append("        return ").Append(convert).AppendLine(";");
            hb.AppendLine("    }");
            _methods.Add(hb.ToString());
            return name;
        }

        /// <summary>辞書型に対応するリーダーヘルパーを取得または生成します。</summary>
        public string GetOrAddMapReader(TypeRefModel mapType)
        {
            string key = $"{mapType.MapStorage}:{FormatCsType(mapType.ValueType!)}";
            if (_mapHelpers.TryGetValue(key, out string? existing))
            {
                return existing;
            }
            string name = $"__ReadMap_{++_seq}";
            _mapHelpers[key] = name;

            string valCs = FormatCsType(mapType.ValueType!);
            string retCs = FormatCsTypeNonNull(mapType);
            string readVal = ReadExpr(mapType.ValueType!, "r", this);

            var hb = new StringBuilder();
            hb.AppendLine("    /// <summary>JSON オブジェクトを文字列キー辞書として読み取ります。</summary>");
            hb.Append("    private static ").Append(retCs).Append(' ').Append(name).AppendLine("(ref Utf8JsonReader r)");
            hb.AppendLine("    {");
            hb.AppendLine("        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException(\"JSON オブジェクトが必要です。\");");
            hb.Append("        var __dict = new Dictionary<string, ").Append(valCs).AppendLine(">(StringComparer.Ordinal);");
            hb.AppendLine("        while (r.Read() && r.TokenType != JsonTokenType.EndObject)");
            hb.AppendLine("        {");
            hb.AppendLine("            if (r.TokenType != JsonTokenType.PropertyName) throw new JsonException(\"辞書キーが必要です。\");");
            hb.AppendLine("            string __key = r.GetString() ?? string.Empty;");
            hb.AppendLine("            if (!r.Read()) throw new JsonException(\"辞書値が欠落しています。\");");
            hb.Append("            __dict[__key] = ").Append(readVal).AppendLine(";");
            hb.AppendLine("        }");
            hb.AppendLine("        return __dict;");
            hb.AppendLine("    }");
            _methods.Add(hb.ToString());
            return name;
        }

        /// <summary>収集した全ヘルパーメソッドを出力バッファへ追記します。</summary>
        public void AppendAll(StringBuilder sb)
        {
            foreach (string m in _methods)
            {
                sb.AppendLine(m);
            }
        }
    }

    /// <summary>契約モデルと埋め込み Python <c>__init__.py</c> から C# partial 実装を生成します。</summary>
    public static string Emit(ContractModel model, string pythonInitPy)
    {
        var helpers = new HelperCollector();
        var sb = new StringBuilder(16 * 1024);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        // 同期 RPC ハンドラも例外捕捉と Task 返却形式を統一するため async メソッドで生成し CS1998 を抑止する。
        sb.AppendLine("#pragma warning disable CS1998");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Globalization;");
        sb.AppendLine("using System.IO;");
        sb.AppendLine("using System.Text;");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using VivariumSharp;");
        sb.AppendLine();

        bool hasNs = !string.IsNullOrEmpty(model.Namespace);
        if (hasNs)
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        sb.Append(model.Accessibility).Append(" partial class ").AppendLine(model.TypeName);
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>CreateHost で関連付けられたホストインスタンス。</summary>");
        sb.AppendLine("    private VivariumHost? __vivariumHost;");
        sb.AppendLine();

        sb.AppendLine("    /// <summary>生成された Python ゲストパッケージ名。</summary>");
        sb.Append("    public const string VivariumPackageName = ").Append(NamingHelpers.EscapeCSharpString(model.PackageName)).AppendLine(";");
        sb.AppendLine();

        // イベントトピック定数 + Publish メソッド
        foreach (EventModel ev in model.Events)
        {
            sb.Append("    /// <summary>イベントトピック <c>").Append(ev.Topic).AppendLine("</c> のワイヤ名。</summary>");
            sb.Append("    public const string Event").Append(ev.CsPascalName).Append(" = ").Append(NamingHelpers.EscapeCSharpString(ev.Topic)).AppendLine(";");
            sb.AppendLine();

            string payloadCs = FormatCsType(ev.PayloadType);
            sb.Append("    /// <summary>関連付けられたホストからイベント <c>").Append(ev.Topic).AppendLine("</c> をブロードキャストします。</summary>");
            sb.Append("    public void Publish").Append(ev.CsPascalName).Append('(').Append(payloadCs).AppendLine(" payload)");
            sb.AppendLine("    {");
            sb.AppendLine("        VivariumHost host = __vivariumHost ?? throw new InvalidOperationException(\"先に CreateHost() を呼び出してホストを関連付けてください。\");");
            sb.Append("        Publish").Append(ev.CsPascalName).AppendLine("(host, payload);");
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.Append("    /// <summary>指定したホストからイベント <c>").Append(ev.Topic).AppendLine("</c> をブロードキャストします。</summary>");
            sb.Append("    public static void Publish").Append(ev.CsPascalName).Append("(VivariumHost host, ").Append(payloadCs).AppendLine(" payload)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(host);");
            sb.AppendLine("        using var __ms = new MemoryStream();");
            sb.AppendLine("        using (var __w = new Utf8JsonWriter(__ms))");
            sb.AppendLine("        {");
            sb.Append("            ").Append(WriteExpr(ev.PayloadType, "__w", "payload")).AppendLine(";");
            sb.AppendLine("        }");
            sb.Append("        host.PublishEventJson(").Append(NamingHelpers.EscapeCSharpString(ev.Topic)).AppendLine(", __ms.GetBuffer().AsSpan(0, (int)__ms.Length));");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // CreateHost
        sb.AppendLine("    /// <summary>この契約インスタンスに紐づく <see cref=\"VivariumHost\"/> を生成してイベント配信先を自動バインドします。</summary>");
        sb.AppendLine("    public VivariumHost CreateHost(VivariumHostOptions? options = null, IVivariumTransactionHandler? transactionHandler = null)");
        sb.AppendLine("    {");
        sb.AppendLine("        var methods = new VivariumMethodDescriptor[]");
        sb.AppendLine("        {");
        foreach (MethodModel m in model.Methods)
        {
            string dispatchName = "__Dispatch_" + NamingHelpers.ToPascalCase(m.WireName);
            sb.Append("            new VivariumMethodDescriptor(")
                .Append(NamingHelpers.EscapeCSharpString(m.WireName))
                .Append(", ")
                .Append(m.IsQuery ? "true" : "false")
                .Append(", ")
                .Append(dispatchName)
                .AppendLine("),");
        }
        sb.AppendLine("        };");
        sb.Append("        var descriptor = new VivariumContractDescriptor(")
            .Append(NamingHelpers.EscapeCSharpString(model.PackageName)).Append(", ")
            .Append(NamingHelpers.EscapeCSharpString(model.EnvPrefix)).Append(", ")
            .Append(NamingHelpers.EscapeCSharpString(model.AppFolder)).AppendLine(", methods);");
        sb.AppendLine("        IVivariumTransactionHandler? tx = transactionHandler ?? (((object)this) as IVivariumTransactionHandler);");
        sb.AppendLine("        var host = new VivariumHost(descriptor, options, tx);");
        sb.AppendLine("        __vivariumHost = host;");
        sb.AppendLine("        return host;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // ExportPythonSdk
        sb.AppendLine("    /// <summary>コンパイル時に生成された外部依存ゼロの Python ゲスト SDK パッケージを指定ディレクトリへ出力します。</summary>");
        sb.AppendLine("    public static void ExportPythonSdk(string outputDirectory)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);");
        sb.Append("        string pkgDir = Path.Combine(Path.GetFullPath(outputDirectory), ")
            .Append(NamingHelpers.EscapeCSharpString(model.PackageName)).AppendLine(");");
        sb.AppendLine("        Directory.CreateDirectory(pkgDir);");
        sb.AppendLine("        File.WriteAllText(Path.Combine(pkgDir, \"_errors.py\"), VivariumGuestRuntimeTemplates.ErrorsPy.Replace(\"\\r\\n\", \"\\n\", StringComparison.Ordinal), new UTF8Encoding(false));");
        sb.AppendLine("        File.WriteAllText(Path.Combine(pkgDir, \"_shm.py\"), VivariumGuestRuntimeTemplates.ShmPy.Replace(\"\\r\\n\", \"\\n\", StringComparison.Ordinal), new UTF8Encoding(false));");
        sb.AppendLine("        File.WriteAllText(Path.Combine(pkgDir, \"_runtime.py\"), VivariumGuestRuntimeTemplates.RuntimePy.Replace(\"\\r\\n\", \"\\n\", StringComparison.Ordinal), new UTF8Encoding(false));");
        sb.AppendLine("        File.WriteAllText(Path.Combine(pkgDir, \"__init__.py\"), __PythonInitPy.Replace(\"\\r\\n\", \"\\n\", StringComparison.Ordinal), new UTF8Encoding(false));");
        sb.AppendLine("        File.WriteAllText(Path.Combine(pkgDir, \"py.typed\"), string.Empty, new UTF8Encoding(false));");
        sb.AppendLine("    }");
        sb.AppendLine();

        // 各メソッドのディスパッチャ
        foreach (MethodModel m in model.Methods)
        {
            EmitMethodDispatcher(sb, m, helpers);
        }

        // Enum / Object / Union コーデック
        foreach (EnumDefModel en in model.Enums)
        {
            EmitEnumCodec(sb, en);
        }
        foreach (ObjectDefModel obj in model.Objects)
        {
            EmitObjectCodec(sb, obj, helpers);
        }
        foreach (UnionDefModel union in model.Unions)
        {
            EmitUnionCodec(sb, union);
            foreach (UnionVariantModel v in union.Variants)
            {
                EmitObjectCodec(sb, v.ObjectModel, helpers, extraDiscriminator: (union.DiscriminatorProperty, v.TagName));
            }
        }

        helpers.AppendAll(sb);

        // 埋め込み __init__.py 文字列（raw string literal の区切り長を動的に調整）
        string quotes = GetSafeRawQuotes(pythonInitPy);
        sb.AppendLine("    /// <summary>生成済み Python ゲスト SDK の <c>__init__.py</c> 本文。</summary>");
        sb.Append("    private static readonly string __PythonInitPy = ").Append(quotes).AppendLine();
        foreach (string line in pythonInitPy.Replace("\r\n", "\n").Split('\n'))
        {
            sb.Append("        ").AppendLine(line);
        }
        sb.Append("        ").Append(quotes).AppendLine(";");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>単一 RPC メソッドのパラメータ復元・呼び出し・エラー変換ディスパッチャを生成します。</summary>
    private static void EmitMethodDispatcher(StringBuilder sb, MethodModel m, HelperCollector helpers)
    {
        string name = "__Dispatch_" + NamingHelpers.ToPascalCase(m.WireName);
        sb.Append("    /// <summary>RPC メソッド <c>").Append(m.WireName).AppendLine("</c> のディスパッチャ。</summary>");
        sb.Append("    private async Task<byte[]> ").Append(name).AppendLine("(VivariumRequestContext __ctx, ReadOnlyMemory<byte> __paramsJson)");
        sb.AppendLine("    {");

        List<ParamModel> wireParams = m.Parameters.Where(p => p.SpecialKind == SpecialParamKind.None).ToList();
        foreach (ParamModel p in wireParams)
        {
            string csType = FormatCsType(p.Type!);
            if (p.HasDefault)
            {
                sb.Append("        ").Append(csType).Append(" __p_").Append(p.CsName).Append(" = ").Append(p.CsDefaultLiteral).AppendLine(";");
            }
            else if (p.Type!.IsNullable)
            {
                sb.Append("        ").Append(csType).Append(" __p_").Append(p.CsName).AppendLine(" = default;");
            }
            else
            {
                sb.Append("        ").Append(csType).Append(" __p_").Append(p.CsName).AppendLine(" = default!;");
                sb.Append("        bool __has_").Append(p.CsName).AppendLine(" = false;");
            }
        }

        sb.AppendLine("        try");
        sb.AppendLine("        {");
        sb.AppendLine("            var __r = new Utf8JsonReader(__paramsJson.Span);");
        sb.AppendLine("            if (!__r.Read() || __r.TokenType != JsonTokenType.StartObject)");
        sb.AppendLine("            {");
        sb.AppendLine("                throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, \"RPC params には JSON オブジェクトが必要です。\");");
        sb.AppendLine("            }");
        sb.AppendLine("            while (__r.Read() && __r.TokenType != JsonTokenType.EndObject)");
        sb.AppendLine("            {");
        sb.AppendLine("                if (__r.TokenType != JsonTokenType.PropertyName) throw new JsonException(\"プロパティ名が期待されます。\");");
        sb.AppendLine("                string __prop = __r.GetString() ?? string.Empty;");
        sb.AppendLine("                if (!__r.Read()) throw new JsonException(\"プロパティ値が欠落しています。\");");
        sb.AppendLine("                switch (__prop)");
        sb.AppendLine("                {");
        foreach (ParamModel p in wireParams)
        {
            sb.Append("                    case ").Append(NamingHelpers.EscapeCSharpString(p.WireName)).AppendLine(":");
            sb.Append("                        __p_").Append(p.CsName).Append(" = ").Append(ReadExpr(p.Type!, "__r", helpers)).AppendLine(";");
            if (!p.HasDefault && !p.Type!.IsNullable)
            {
                sb.Append("                        __has_").Append(p.CsName).AppendLine(" = true;");
            }
            sb.AppendLine("                        break;");
        }
        sb.AppendLine("                    default: __r.Skip(); break;");
        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("        catch (VivariumRpcException) { throw; }");
        sb.AppendLine("        catch (Exception __ex)");
        sb.AppendLine("        {");
        sb.AppendLine("            throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, $\"パラメータ解析エラー: {__ex.Message}\", innerException: __ex);");
        sb.AppendLine("        }");

        foreach (ParamModel p in wireParams)
        {
            if (!p.HasDefault && !p.Type!.IsNullable)
            {
                sb.Append("        if (!__has_").Append(p.CsName).Append(") throw new VivariumRpcException(VivariumErrorCodes.InvalidParams, ")
                    .Append(NamingHelpers.EscapeCSharpString($"必須パラメータ '{p.WireName}' が指定されていません。")).AppendLine(");");
            }
        }

        string callArgs = string.Join(", ", m.Parameters.Select(p => p.SpecialKind switch
        {
            SpecialParamKind.Context => "__ctx",
            SpecialParamKind.CancellationToken => "__ctx.CancellationToken",
            SpecialParamKind.Progress => "__ctx.Progress",
            _ => "__p_" + p.CsName,
        }));

        bool hasThrows = m.ThrowsTypeId is not null && m.ThrowsCsFullName is not null;
        if (hasThrows)
        {
            sb.AppendLine("        try");
            sb.AppendLine("        {");
        }

        string indent = hasThrows ? "            " : "        ";
        string escapedCsMethod = NamingHelpers.EscapeCSharpIdent(m.CsMethodName);
        switch (m.ReturnShape)
        {
            case ReturnShape.Void:
                sb.Append(indent).Append(escapedCsMethod).Append('(').Append(callArgs).AppendLine(");");
                sb.Append(indent).AppendLine("return \"null\"u8.ToArray();");
                break;
            case ReturnShape.SyncValue:
                sb.Append(indent).Append("var __ret = ").Append(escapedCsMethod).Append('(').Append(callArgs).AppendLine(");");
                EmitWriteResult(sb, indent, m.ReturnType!);
                break;
            case ReturnShape.TaskVoid:
                sb.Append(indent).Append("await ").Append(escapedCsMethod).Append('(').Append(callArgs).AppendLine(").ConfigureAwait(false);");
                sb.Append(indent).AppendLine("return \"null\"u8.ToArray();");
                break;
            case ReturnShape.TaskValue:
                sb.Append(indent).Append("var __ret = await ").Append(escapedCsMethod).Append('(').Append(callArgs).AppendLine(").ConfigureAwait(false);");
                EmitWriteResult(sb, indent, m.ReturnType!);
                break;
            case ReturnShape.ValueTaskVoid:
                sb.Append(indent).Append("await ").Append(escapedCsMethod).Append('(').Append(callArgs).AppendLine(").ConfigureAwait(false);");
                sb.Append(indent).AppendLine("return \"null\"u8.ToArray();");
                break;
            case ReturnShape.ValueTaskValue:
                sb.Append(indent).Append("var __ret = await ").Append(escapedCsMethod).Append('(').Append(callArgs).AppendLine(").ConfigureAwait(false);");
                EmitWriteResult(sb, indent, m.ReturnType!);
                break;
        }

        if (hasThrows)
        {
            sb.AppendLine("        }");
            sb.Append("        catch (VivariumDomainException<").Append(m.ThrowsCsFullName).AppendLine("> __domEx)");
            sb.AppendLine("        {");
            sb.AppendLine("            using var __ems = new MemoryStream();");
            sb.AppendLine("            using (var __ew = new Utf8JsonWriter(__ems))");
            sb.AppendLine("            {");
            sb.Append("                __Write_").Append(m.ThrowsTypeId).AppendLine("(__ew, __domEx.Detail);");
            sb.AppendLine("            }");
            sb.AppendLine("            throw new VivariumRpcException(VivariumErrorCodes.ValidationError, __domEx.Message, __ems.ToArray());");
            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>戻り値を UTF-8 JSON バイト列として書き出すコードを生成します。</summary>
    private static void EmitWriteResult(StringBuilder sb, string indent, TypeRefModel retType)
    {
        sb.Append(indent).AppendLine("using var __ms = new MemoryStream();");
        sb.Append(indent).AppendLine("using (var __w = new Utf8JsonWriter(__ms))");
        sb.Append(indent).AppendLine("{");
        sb.Append(indent).Append("    ").Append(WriteExpr(retType, "__w", "__ret")).AppendLine(";");
        sb.Append(indent).AppendLine("}");
        sb.Append(indent).AppendLine("return __ms.ToArray();");
    }

    /// <summary>列挙型のシリアライザー／デシリアライザーを生成します。</summary>
    private static void EmitEnumCodec(StringBuilder sb, EnumDefModel en)
    {
        sb.Append("    /// <summary><c>").Append(en.ShortName).AppendLine("</c> を JSON 文字列として書き込みます。</summary>");
        sb.Append("    private static void __Write_").Append(en.Id).Append("(Utf8JsonWriter w, ").Append(en.CsFullName).AppendLine(" value)");
        sb.AppendLine("    {");
        sb.AppendLine("        switch (value)");
        sb.AppendLine("        {");
        var emittedValues = new HashSet<string>(StringComparer.Ordinal);
        foreach (EnumMemberModel m in en.Members)
        {
            // 同一値エイリアスメンバーで switch case が CS0152 衝突しないよう先頭定義のみ出力する。
            string valueKey = Convert.ToString(m.ConstantValue, CultureInfo.InvariantCulture) ?? m.CsName;
            if (!emittedValues.Add(valueKey))
            {
                continue;
            }
            sb.Append("            case ").Append(en.CsFullName).Append('.').Append(NamingHelpers.EscapeCSharpIdent(m.CsName))
                .Append(": w.WriteStringValue(").Append(NamingHelpers.EscapeCSharpString(m.WireName)).AppendLine("); break;");
        }
        sb.AppendLine("            default: throw new JsonException($\"未定義の列挙値です: {value}\");");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.Append("    /// <summary>JSON 文字列から <c>").Append(en.ShortName).AppendLine("</c> を復元します。</summary>");
        sb.Append("    private static ").Append(en.CsFullName).Append(" __Read_").Append(en.Id).AppendLine("(ref Utf8JsonReader r)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (r.TokenType != JsonTokenType.String) throw new JsonException(\"列挙値には文字列が必要です。\");");
        sb.AppendLine("        return r.GetString() switch");
        sb.AppendLine("        {");
        foreach (EnumMemberModel m in en.Members)
        {
            sb.Append("            ").Append(NamingHelpers.EscapeCSharpString(m.WireName))
                .Append(" => ").Append(en.CsFullName).Append('.').Append(NamingHelpers.EscapeCSharpIdent(m.CsName)).AppendLine(",");
        }
        sb.Append("            var __other => throw new JsonException($\"未知の列挙値 '{__other}' です。\"),").AppendLine();
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>レコード／クラスのシリアライザー／デシリアライザーを生成します。</summary>
    private static void EmitObjectCodec(StringBuilder sb, ObjectDefModel obj, HelperCollector helpers, (string Prop, string Value)? extraDiscriminator = null)
    {
        sb.Append("    /// <summary><c>").Append(obj.ShortName).AppendLine("</c> を JSON オブジェクトとして書き込みます。</summary>");
        sb.Append("    private static void __Write_").Append(obj.Id).Append("(Utf8JsonWriter w, ").Append(obj.CsFullName).AppendLine(" value)");
        sb.AppendLine("    {");
        if (!obj.IsValueType)
        {
            sb.AppendLine("        if (value is null) { w.WriteNullValue(); return; }");
        }
        sb.AppendLine("        w.WriteStartObject();");
        if (extraDiscriminator is { } disc)
        {
            sb.Append("        w.WriteString(").Append(NamingHelpers.EscapeCSharpString(disc.Prop)).Append(", ")
                .Append(NamingHelpers.EscapeCSharpString(disc.Value)).AppendLine(");");
        }
        foreach (PropertyDefModel p in obj.Properties)
        {
            sb.Append("        w.WritePropertyName(").Append(NamingHelpers.EscapeCSharpString(p.WireName)).AppendLine(");");
            sb.Append("        ").Append(WriteExpr(p.Type, "w", $"value.{NamingHelpers.EscapeCSharpIdent(p.CsName)}")).AppendLine(";");
        }
        sb.AppendLine("        w.WriteEndObject();");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.Append("    /// <summary>JSON オブジェクトから <c>").Append(obj.ShortName).AppendLine("</c> を復元します。</summary>");
        sb.Append("    private static ").Append(obj.CsFullName).Append(" __Read_").Append(obj.Id).AppendLine("(ref Utf8JsonReader r)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException(\"JSON オブジェクトが必要です。\");");
        foreach (PropertyDefModel p in obj.Properties)
        {
            string csType = FormatCsType(p.Type);
            if (p.HasDefault)
            {
                sb.Append("        ").Append(csType).Append(" __f_").Append(p.CsName).Append(" = ").Append(p.CsDefaultLiteral).AppendLine(";");
            }
            else if (p.Type.IsNullable)
            {
                sb.Append("        ").Append(csType).Append(" __f_").Append(p.CsName).AppendLine(" = default;");
            }
            else
            {
                sb.Append("        ").Append(csType).Append(" __f_").Append(p.CsName).AppendLine(" = default!;");
                sb.Append("        bool __has_").Append(p.CsName).AppendLine(" = false;");
            }
        }
        sb.AppendLine("        while (r.Read() && r.TokenType != JsonTokenType.EndObject)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (r.TokenType != JsonTokenType.PropertyName) throw new JsonException(\"プロパティ名が期待されます。\");");
        sb.AppendLine("            string __prop = r.GetString() ?? string.Empty;");
        sb.AppendLine("            if (!r.Read()) throw new JsonException(\"プロパティ値が欠落しています。\");");
        sb.AppendLine("            switch (__prop)");
        sb.AppendLine("            {");
        foreach (PropertyDefModel p in obj.Properties)
        {
            sb.Append("                case ").Append(NamingHelpers.EscapeCSharpString(p.WireName)).AppendLine(":");
            sb.Append("                    __f_").Append(p.CsName).Append(" = ").Append(ReadExpr(p.Type, "r", helpers)).AppendLine(";");
            if (!p.HasDefault && !p.Type.IsNullable)
            {
                sb.Append("                    __has_").Append(p.CsName).AppendLine(" = true;");
            }
            sb.AppendLine("                    break;");
        }
        sb.AppendLine("                default: r.Skip(); break;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        foreach (PropertyDefModel p in obj.Properties)
        {
            if (!p.HasDefault && !p.Type.IsNullable)
            {
                sb.Append("        if (!__has_").Append(p.CsName).Append(") throw new JsonException(")
                    .Append(NamingHelpers.EscapeCSharpString($"必須フィールド '{p.WireName}' が欠落しています。")).AppendLine(");");
            }
        }

        if (obj.UsePositionalCtor)
        {
            List<PropertyDefModel> ctorProps = obj.Properties.Where(p => p.FromConstructor).OrderBy(p => p.ConstructorOrder).ToList();
            List<PropertyDefModel> initProps = obj.Properties.Where(p => !p.FromConstructor).ToList();
            string args = string.Join(", ", ctorProps.Select(p => "__f_" + p.CsName));
            if (initProps.Count == 0)
            {
                sb.Append("        return new ").Append(obj.CsFullName).Append('(').Append(args).AppendLine(");");
            }
            else
            {
                sb.Append("        return new ").Append(obj.CsFullName).Append('(').Append(args).AppendLine(")");
                sb.AppendLine("        {");
                foreach (PropertyDefModel p in initProps)
                {
                    sb.Append("            ").Append(NamingHelpers.EscapeCSharpIdent(p.CsName)).Append(" = __f_").Append(p.CsName).AppendLine(",");
                }
                sb.AppendLine("        };");
            }
        }
        else
        {
            sb.Append("        return new ").Append(obj.CsFullName).AppendLine();
            sb.AppendLine("        {");
            foreach (PropertyDefModel p in obj.Properties)
            {
                sb.Append("            ").Append(NamingHelpers.EscapeCSharpIdent(p.CsName)).Append(" = __f_").Append(p.CsName).AppendLine(",");
            }
            sb.AppendLine("        };");
        }
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>判別共用体のシリアライザー／デシリアライザーを生成します。</summary>
    private static void EmitUnionCodec(StringBuilder sb, UnionDefModel union)
    {
        sb.Append("    /// <summary>判別共用体 <c>").Append(union.ShortName).AppendLine("</c> を JSON として書き込みます。</summary>");
        sb.Append("    private static void __Write_").Append(union.Id).Append("(Utf8JsonWriter w, ").Append(union.CsFullName).AppendLine(" value)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (value is null) { w.WriteNullValue(); return; }");
        sb.AppendLine("        switch (value)");
        sb.AppendLine("        {");
        foreach (UnionVariantModel v in union.Variants)
        {
            sb.Append("            case ").Append(v.CsFullName).Append(" __v: __Write_").Append(v.ObjectModel.Id).AppendLine("(w, __v); break;");
        }
        sb.AppendLine("            default: throw new JsonException($\"未知のバリアント型です: {value.GetType().FullName}\");");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.Append("    /// <summary>判別子フィールドを先読みして <c>").Append(union.ShortName).AppendLine("</c> を復元します。</summary>");
        sb.Append("    private static ").Append(union.CsFullName).Append(" __Read_").Append(union.Id).AppendLine("(ref Utf8JsonReader r)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (r.TokenType != JsonTokenType.StartObject) throw new JsonException(\"判別共用体には JSON オブジェクトが必要です。\");");
        sb.AppendLine("        Utf8JsonReader __peek = r;");
        sb.AppendLine("        string? __tag = null;");
        sb.AppendLine("        while (__peek.Read() && __peek.TokenType != JsonTokenType.EndObject)");
        sb.AppendLine("        {");
        sb.AppendLine("            string __p = __peek.GetString() ?? string.Empty;");
        sb.AppendLine("            if (!__peek.Read()) break;");
        sb.Append("            if (__p == ").Append(NamingHelpers.EscapeCSharpString(union.DiscriminatorProperty)).AppendLine(" && __peek.TokenType == JsonTokenType.String)");
        sb.AppendLine("            {");
        sb.AppendLine("                __tag = __peek.GetString();");
        sb.AppendLine("                break;");
        sb.AppendLine("            }");
        sb.AppendLine("            __peek.Skip();");
        sb.AppendLine("        }");
        sb.AppendLine("        return __tag switch");
        sb.AppendLine("        {");
        foreach (UnionVariantModel v in union.Variants)
        {
            sb.Append("            ").Append(NamingHelpers.EscapeCSharpString(v.TagName))
                .Append(" => __Read_").Append(v.ObjectModel.Id).AppendLine("(ref r),");
        }
        sb.Append("            _ => throw new JsonException($\"未知の判別子 '{__tag}' です。\"),").AppendLine();
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>null 許容性を考慮した JSON 書き込み式を生成します。</summary>
    private static string WriteExpr(TypeRefModel t, string w, string val, int depth = 0)
    {
        if (t.IsNullable)
        {
            string innerVal = t.IsValueType ? $"({val}).Value" : val;
            string nonNull = WriteNonNullExpr(t, w, innerVal, depth);
            return t.IsValueType
                ? $"{{ if ({val} is null) {{ {w}.WriteNullValue(); }} else {{ {nonNull}; }} }}"
                : $"{{ if ({val} is null) {{ {w}.WriteNullValue(); }} else {{ {nonNull}; }} }}";
        }
        return WriteNonNullExpr(t, w, val, depth);
    }

    /// <summary>非 null 値の JSON 書き込み式を生成します。</summary>
    private static string WriteNonNullExpr(TypeRefModel t, string w, string val, int depth = 0) => t.Kind switch
    {
        ModelTypeKind.Bool => $"{w}.WriteBooleanValue({val})",
        ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16 or ModelTypeKind.Int32 => $"{w}.WriteNumberValue({val})",
        ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64 or ModelTypeKind.Float or ModelTypeKind.Double => $"{w}.WriteNumberValue({val})",
        // 128-bit decimal は IEEE-754 float 丸めを防ぐため不変カルチャの 10 進文字列で送出する。
        ModelTypeKind.Decimal => $"{w}.WriteStringValue(({val}).ToString(CultureInfo.InvariantCulture))",
        ModelTypeKind.Half => $"{w}.WriteNumberValue((float)({val}))",
        ModelTypeKind.String => $"{w}.WriteStringValue({val})",
        ModelTypeKind.Bytes => t.BytesStorage == BytesStorageKind.Array
            ? $"{w}.WriteBase64StringValue({val})"
            : $"{w}.WriteBase64StringValue(({val}).Span)",
        ModelTypeKind.Guid => $"{w}.WriteStringValue(({val}).ToString(\"D\"))",
        ModelTypeKind.DateTimeOffset => $"{w}.WriteStringValue(({val}).ToString(\"O\", CultureInfo.InvariantCulture))",
        ModelTypeKind.TimeSpan => $"{w}.WriteNumberValue(({val}).TotalSeconds)",
        ModelTypeKind.BlobRef => $"({val}).WriteJson({w})",
        ModelTypeKind.TensorRef => $"({val}).WriteJson({w})",
        ModelTypeKind.Enum or ModelTypeKind.Object or ModelTypeKind.Union => $"__Write_{t.NamedTypeId}({w}, {val})",
        ModelTypeKind.List => $"{{ {w}.WriteStartArray(); foreach (var __item{depth} in {val}) {{ {WriteExpr(t.ElementType!, w, $"__item{depth}", depth + 1)}; }} {w}.WriteEndArray(); }}",
        ModelTypeKind.Map => $"{{ {w}.WriteStartObject(); foreach (var __kv{depth} in {val}) {{ {w}.WritePropertyName(__kv{depth}.Key); {WriteExpr(t.ValueType!, w, $"__kv{depth}.Value", depth + 1)}; }} {w}.WriteEndObject(); }}",
        _ => $"{w}.WriteNullValue()",
    };

    /// <summary>null 許容性を考慮した JSON 読み取り式を生成します。</summary>
    private static string ReadExpr(TypeRefModel t, string r, HelperCollector helpers)
    {
        if (t.IsNullable)
        {
            return $"({r}.TokenType == JsonTokenType.Null ? ({FormatCsType(t)})null : {ReadNonNullExpr(t, r, helpers)})";
        }
        return ReadNonNullExpr(t, r, helpers);
    }

    /// <summary>非 null 値の JSON 読み取り式を生成します。</summary>
    private static string ReadNonNullExpr(TypeRefModel t, string r, HelperCollector helpers) => t.Kind switch
    {
        ModelTypeKind.Bool => $"{r}.GetBoolean()",
        ModelTypeKind.SByte => $"{r}.GetSByte()",
        ModelTypeKind.Byte => $"{r}.GetByte()",
        ModelTypeKind.Int16 => $"{r}.GetInt16()",
        ModelTypeKind.UInt16 => $"{r}.GetUInt16()",
        ModelTypeKind.Int32 => $"{r}.GetInt32()",
        ModelTypeKind.UInt32 => $"{r}.GetUInt32()",
        ModelTypeKind.Int64 => $"{r}.GetInt64()",
        ModelTypeKind.UInt64 => $"{r}.GetUInt64()",
        ModelTypeKind.Half => $"(Half){r}.GetSingle()",
        ModelTypeKind.Float => $"{r}.GetSingle()",
        ModelTypeKind.Double => $"{r}.GetDouble()",
        ModelTypeKind.Decimal => $"{helpers.GetOrAddDecimalReader()}(ref {r})",
        ModelTypeKind.String => $"{r}.TokenType == JsonTokenType.String ? ({r}.GetString() ?? string.Empty) : throw new JsonException(\"文字列が必要です。\")",
        ModelTypeKind.Bytes => t.BytesStorage == BytesStorageKind.Array
            ? $"{r}.GetBytesFromBase64()"
            : $"new ReadOnlyMemory<byte>({r}.GetBytesFromBase64())",
        ModelTypeKind.Guid => $"Guid.Parse({r}.GetString() ?? throw new JsonException(\"Guid 文字列が必要です。\"))",
        ModelTypeKind.DateTimeOffset => $"DateTimeOffset.Parse({r}.GetString() ?? throw new JsonException(\"ISO-8601 日時文字列が必要です。\"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)",
        ModelTypeKind.TimeSpan => $"TimeSpan.FromSeconds({r}.GetDouble())",
        ModelTypeKind.BlobRef => $"BlobRef.ReadJson(ref {r})",
        ModelTypeKind.TensorRef => $"TensorRef.ReadJson(ref {r})",
        ModelTypeKind.Enum or ModelTypeKind.Object or ModelTypeKind.Union => $"__Read_{t.NamedTypeId}(ref {r})",
        ModelTypeKind.List => $"{helpers.GetOrAddListReader(t)}(ref {r})",
        ModelTypeKind.Map => $"{helpers.GetOrAddMapReader(t)}(ref {r})",
        _ => "default!",
    };

    /// <summary>null 許容性を反映した C# 型名を取得します。</summary>
    private static string FormatCsType(TypeRefModel t)
    {
        string core = FormatCsTypeNonNull(t);
        return t.IsNullable ? core + "?" : core;
    }

    /// <summary>内部要素の null 許容性まで再帰的に保持した非 null C# 完全修飾型名を取得します。</summary>
    private static string FormatCsTypeNonNull(TypeRefModel t) => t.Kind switch
    {
        ModelTypeKind.List when t.ElementType is not null => t.ListStorage switch
        {
            ListStorageKind.Array => $"{FormatCsType(t.ElementType)}[]",
            ListStorageKind.IReadOnlyList => $"global::System.Collections.Generic.IReadOnlyList<{FormatCsType(t.ElementType)}>",
            _ => $"global::System.Collections.Generic.List<{FormatCsType(t.ElementType)}>",
        },
        ModelTypeKind.Map when t.ValueType is not null => t.MapStorage switch
        {
            MapStorageKind.IReadOnlyDictionary => $"global::System.Collections.Generic.IReadOnlyDictionary<string, {FormatCsType(t.ValueType)}>",
            _ => $"global::System.Collections.Generic.Dictionary<string, {FormatCsType(t.ValueType)}>",
        },
        _ => t.CsFullName,
    };

    /// <summary>本文中の連続引用符と衝突しない raw string literal の区切り文字列を算出します。</summary>
    private static string GetSafeRawQuotes(string content)
    {
        int maxRun = 2;
        int cur = 0;
        foreach (char c in content)
        {
            if (c == '"')
            {
                cur++;
                if (cur > maxRun) maxRun = cur;
            }
            else
            {
                cur = 0;
            }
        }
        return new string('"', Math.Max(4, maxRun + 1));
    }
}
