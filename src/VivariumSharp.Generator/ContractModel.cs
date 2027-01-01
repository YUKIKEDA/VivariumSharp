using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace VivariumSharp.Generator;

/// <summary>契約モデル内でサポートする型の分類を表します。</summary>
internal enum ModelTypeKind
{
    /// <summary>真偽値型（<see cref="bool"/>）。</summary>
    Bool,

    /// <summary>符号付き 8 ビット整数（<see cref="sbyte"/>）。</summary>
    SByte,

    /// <summary>符号なし 8 ビット整数（<see cref="byte"/>）。</summary>
    Byte,

    /// <summary>符号付き 16 ビット整数（<see cref="short"/>）。</summary>
    Int16,

    /// <summary>符号なし 16 ビット整数（<see cref="ushort"/>）。</summary>
    UInt16,

    /// <summary>符号付き 32 ビット整数（<see cref="int"/>）。</summary>
    Int32,

    /// <summary>符号なし 32 ビット整数（<see cref="uint"/>）。</summary>
    UInt32,

    /// <summary>符号付き 64 ビット整数（<see cref="long"/>）。</summary>
    Int64,

    /// <summary>符号なし 64 ビット整数（<see cref="ulong"/>）。</summary>
    UInt64,

    /// <summary>半精度浮動小数点数（<see cref="Half"/>）。</summary>
    Half,

    /// <summary>単精度浮動小数点数（<see cref="float"/>）。</summary>
    Float,

    /// <summary>倍精度浮動小数点数（<see cref="double"/>）。</summary>
    Double,

    /// <summary>10 進小数型（<see cref="decimal"/>）。</summary>
    Decimal,

    /// <summary>文字列型（<see cref="string"/>）。</summary>
    String,

    /// <summary>バイト列型（<c>byte[]</c> または <c>ReadOnlyMemory&lt;byte&gt;</c>）。</summary>
    Bytes,

    /// <summary>GUID 型（<see cref="Guid"/>）。</summary>
    Guid,

    /// <summary>オフセット付き日時型（<see cref="DateTimeOffset"/>）。</summary>
    DateTimeOffset,

    /// <summary>時間間隔型（<see cref="TimeSpan"/>）。</summary>
    TimeSpan,

    /// <summary>ゼロコピー共有メモリバイナリ記述子。</summary>
    BlobRef,

    /// <summary>ゼロコピー共有メモリテンソル記述子。</summary>
    TensorRef,

    /// <summary>要素型を持つシーケンス型。</summary>
    List,

    /// <summary>文字列キー辞書型。</summary>
    Map,

    /// <summary>列挙型。</summary>
    Enum,

    /// <summary>複合オブジェクト型。</summary>
    Object,

    /// <summary>タグ付き判別共用体型。</summary>
    Union,
}

/// <summary>リスト型に対応する C# 格納形式を表します。</summary>
internal enum ListStorageKind
{
    /// <summary>配列（<c>T[]</c>）。</summary>
    Array,

    /// <summary>可変リスト（<c>List&lt;T&gt;</c>）。</summary>
    List,

    /// <summary>読み取り専用リスト（<c>IReadOnlyList&lt;T&gt;</c>）。</summary>
    IReadOnlyList,
}

/// <summary>マップ型に対応する C# 格納形式を表します。</summary>
internal enum MapStorageKind
{
    /// <summary>可変辞書（<c>Dictionary&lt;string, T&gt;</c>）。</summary>
    Dictionary,

    /// <summary>読み取り専用辞書（<c>IReadOnlyDictionary&lt;string, T&gt;</c>）。</summary>
    IReadOnlyDictionary,
}

/// <summary>バイト列型に対応する C# 格納形式を表します。</summary>
internal enum BytesStorageKind
{
    /// <summary>バイト配列（<c>byte[]</c>）。</summary>
    Array,

    /// <summary>読み取り専用バイトメモリ（<c>ReadOnlyMemory&lt;byte&gt;</c>）。</summary>
    ReadOnlyMemory,
}

/// <summary>RPC ハンドラメソッドの戻り値形状を表します。</summary>
internal enum ReturnShape
{
    /// <summary>戻り値なしの同期メソッド。</summary>
    Void,

    /// <summary>値を返す同期メソッド。</summary>
    SyncValue,

    /// <summary>戻り値なしの <c>Task</c> メソッド。</summary>
    TaskVoid,

    /// <summary>値を返す <c>Task&lt;T&gt;</c> メソッド。</summary>
    TaskValue,

    /// <summary>戻り値なしの <c>ValueTask</c> メソッド。</summary>
    ValueTaskVoid,

    /// <summary>値を返す <c>ValueTask&lt;T&gt;</c> メソッド。</summary>
    ValueTaskValue,
}

/// <summary>ワイヤ引数から除外してホストが自動注入する特殊パラメータ種別です。</summary>
internal enum SpecialParamKind
{
    /// <summary>通常のワイヤ引数。</summary>
    None,

    /// <summary><c>VivariumRequestContext</c>。</summary>
    Context,

    /// <summary><see cref="CancellationToken"/>。</summary>
    CancellationToken,

    /// <summary><c>IProgress&lt;VivariumProgress&gt;</c>。</summary>
    Progress,
}

/// <summary>契約内の型参照を表す不変モデルです。</summary>
internal sealed class TypeRefModel
{
    /// <summary>型の分類。</summary>
    public required ModelTypeKind Kind { get; init; }

    /// <summary>非 nullable 状態の完全修飾 C# 型名。</summary>
    public required string CsFullName { get; init; }

    /// <summary>null を許容するかどうか。</summary>
    public bool IsNullable { get; init; }

    /// <summary>C# 値型かどうか。</summary>
    public bool IsValueType { get; init; }

    /// <summary>名前付き型（Enum / Object / Union）の内部識別子。</summary>
    public string NamedTypeId { get; init; } = string.Empty;

    /// <summary>リスト要素の型参照。</summary>
    public TypeRefModel? ElementType { get; init; }

    /// <summary>マップ値の型参照。</summary>
    public TypeRefModel? ValueType { get; init; }

    /// <summary>リスト型の C# 格納形式。</summary>
    public ListStorageKind ListStorage { get; init; }

    /// <summary>マップ型の C# 格納形式。</summary>
    public MapStorageKind MapStorage { get; init; }

    /// <summary>バイト列型の C# 格納形式。</summary>
    public BytesStorageKind BytesStorage { get; init; }
}

/// <summary>列挙型の単一メンバ定義です。</summary>
internal sealed class EnumMemberModel
{
    /// <summary>C# メンバ名。</summary>
    public required string CsName { get; init; }

    /// <summary>ワイヤ JSON 上の文字列表現。</summary>
    public required string WireName { get; init; }

    /// <summary>Python 列挙メンバ名。</summary>
    public required string PyName { get; init; }

    /// <summary>コンパイル時定数値。</summary>
    public object? ConstantValue { get; init; }
}

/// <summary>列挙型定義モデルです。</summary>
internal sealed class EnumDefModel
{
    /// <summary>モデル内の一意識別子。</summary>
    public required string Id { get; init; }

    /// <summary>完全修飾 C# 型名。</summary>
    public required string CsFullName { get; init; }

    /// <summary>短い型名。</summary>
    public required string ShortName { get; init; }

    /// <summary>XML ドキュメントから抽出した概要。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>列挙メンバ一覧。</summary>
    public List<EnumMemberModel> Members { get; } = [];
}

/// <summary>オブジェクト型またはユニオンバリアントのプロパティ定義です。</summary>
internal sealed class PropertyDefModel
{
    /// <summary>C# プロパティ名。</summary>
    public required string CsName { get; init; }

    /// <summary>ワイヤ JSON キー名。</summary>
    public required string WireName { get; init; }

    /// <summary>Python フィールド名。</summary>
    public required string PyName { get; init; }

    /// <summary>プロパティの型参照。</summary>
    public required TypeRefModel Type { get; init; }

    /// <summary>コンストラクタ既定値が存在するかどうか。</summary>
    public bool HasDefault { get; init; }

    /// <summary>C# 既定値リテラル。</summary>
    public string? CsDefaultLiteral { get; init; }

    /// <summary>Python 既定値リテラル。</summary>
    public string? PyDefaultLiteral { get; init; }

    /// <summary>Python 側で <c>field(default_factory=lambda: ...)</c> として出力するかどうか。</summary>
    public bool UsesDefaultFactory { get; init; }

    /// <summary>ワイヤ JSON で必須かどうか。</summary>
    public bool IsRequired { get; init; }

    /// <summary>プライマリコンストラクタ引数に由来するかどうか。</summary>
    public bool FromConstructor { get; init; }

    /// <summary>プライマリコンストラクタでの引数位置。</summary>
    public int ConstructorOrder { get; init; }

    /// <summary>XML ドキュメントから抽出した概要。</summary>
    public string Summary { get; init; } = string.Empty;
}

/// <summary>複合オブジェクト（class / record / struct）の定義モデルです。</summary>
internal sealed class ObjectDefModel
{
    /// <summary>モデル内の一意識別子。</summary>
    public required string Id { get; init; }

    /// <summary>完全修飾 C# 型名。</summary>
    public required string CsFullName { get; init; }

    /// <summary>短い型名。</summary>
    public required string ShortName { get; init; }

    /// <summary>位置引数コンストラクタで復元するかどうか。</summary>
    public bool UsePositionalCtor { get; init; }

    /// <summary>値型かどうか。</summary>
    public bool IsValueType { get; init; }

    /// <summary>XML ドキュメントから抽出した概要。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>シリアライズ対象プロパティ一覧。</summary>
    public List<PropertyDefModel> Properties { get; } = [];
}

/// <summary>判別共用体（多態型）の 1 バリアント定義です。</summary>
internal sealed class UnionVariantModel
{
    /// <summary>判別子タグ文字列。</summary>
    public required string TagName { get; init; }

    /// <summary>完全修飾 C# 派生型名。</summary>
    public required string CsFullName { get; init; }

    /// <summary>短い派生型名。</summary>
    public required string ShortName { get; init; }

    /// <summary>Python 側で生成する dataclass 名。</summary>
    public required string PyClassName { get; init; }

    /// <summary>バリアントのフィールド定義。</summary>
    public required ObjectDefModel ObjectModel { get; init; }
}

/// <summary><c>[JsonPolymorphic]</c> 判別共用体の定義モデルです。</summary>
internal sealed class UnionDefModel
{
    /// <summary>モデル内の一意識別子。</summary>
    public required string Id { get; init; }

    /// <summary>完全修飾 C# 基底型名。</summary>
    public required string CsFullName { get; init; }

    /// <summary>短い基底型名。</summary>
    public required string ShortName { get; init; }

    /// <summary>JSON 判別子プロパティ名。</summary>
    public string DiscriminatorProperty { get; init; } = "kind";

    /// <summary>XML ドキュメントから抽出した概要。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>派生バリアント一覧。</summary>
    public List<UnionVariantModel> Variants { get; } = [];
}

/// <summary>RPC ハンドラの単一パラメータ定義です。</summary>
internal sealed class ParamModel
{
    /// <summary>C# パラメータ名。</summary>
    public required string CsName { get; init; }

    /// <summary>ワイヤ JSON キー名。特殊パラメータでは空文字列。</summary>
    public required string WireName { get; init; }

    /// <summary>Python 引数名。特殊パラメータでは空文字列。</summary>
    public required string PyName { get; init; }

    /// <summary>特殊注入パラメータ種別。</summary>
    public required SpecialParamKind SpecialKind { get; init; }

    /// <summary>通常引数の型参照。</summary>
    public TypeRefModel? Type { get; init; }

    /// <summary>既定値を持つかどうか。</summary>
    public bool HasDefault { get; init; }

    /// <summary>C# 既定値リテラル。</summary>
    public string? CsDefaultLiteral { get; init; }

    /// <summary>Python 既定値リテラル。</summary>
    public string? PyDefaultLiteral { get; init; }

    /// <summary>Python 引数が <see langword="None"/> のときワイヤ辞書から省略して C# 既定値（<c>default</c>）を使うかどうか。</summary>
    public bool OmitWhenNone { get; init; }

    /// <summary>XML ドキュメントから抽出した説明。</summary>
    public string Summary { get; init; } = string.Empty;
}

/// <summary>契約で公開される RPC メソッド定義です。</summary>
internal sealed class MethodModel
{
    /// <summary>ワイヤ RPC メソッド名。</summary>
    public required string WireName { get; init; }

    /// <summary>ドット区切り名前空間部。無い場合は空文字列。</summary>
    public required string Namespace { get; init; }

    /// <summary>名前空間を除いたメソッド部。</summary>
    public required string Name { get; init; }

    /// <summary>読み取り専用クエリかどうか。</summary>
    public required bool IsQuery { get; init; }

    /// <summary>実装 C# メソッド名。</summary>
    public required string CsMethodName { get; init; }

    /// <summary>戻り値の同期/非同期形状。</summary>
    public required ReturnShape ReturnShape { get; init; }

    /// <summary>戻り値ペイロード型。void の場合は <see langword="null"/>。</summary>
    public TypeRefModel? ReturnType { get; init; }

    /// <summary>宣言されたドメインエラー型の内部 ID。</summary>
    public string? ThrowsTypeId { get; init; }

    /// <summary>宣言されたドメインエラー型の完全修飾 C# 名。</summary>
    public string? ThrowsCsFullName { get; init; }

    /// <summary>Python 側で送出する例外クラス名。</summary>
    public string? ThrowsPyErrorClass { get; init; }

    /// <summary>XML ドキュメントから抽出した概要。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>パラメータ一覧。</summary>
    public List<ParamModel> Parameters { get; } = [];
}

/// <summary>契約で宣言されたブロードキャストイベント定義です。</summary>
internal sealed class EventModel
{
    /// <summary>イベントトピック名。</summary>
    public required string Topic { get; init; }

    /// <summary>ドット区切り名前空間部。無い場合は空文字列。</summary>
    public required string Namespace { get; init; }

    /// <summary>名前空間を除いたイベント名。</summary>
    public required string Name { get; init; }

    /// <summary>C# ヘルパーメソッドに使う PascalCase 名。</summary>
    public required string CsPascalName { get; init; }

    /// <summary>Python 定数名。</summary>
    public required string PyConstName { get; init; }

    /// <summary>イベントペイロードの型参照。</summary>
    public required TypeRefModel PayloadType { get; init; }

    /// <summary>属性で指定された概要説明。</summary>
    public string Summary { get; init; } = string.Empty;
}

/// <summary>C# と Python SDK のコード生成入力となる契約全体モデルです。</summary>
internal sealed class ContractModel
{
    /// <summary>契約型の名前空間。</summary>
    public string Namespace { get; set; } = string.Empty;

    /// <summary>契約型名。</summary>
    public string TypeName { get; set; } = string.Empty;

    /// <summary>契約型のアクセシビリティ文字列。</summary>
    public string Accessibility { get; set; } = "public";

    /// <summary>Python ゲストパッケージ名。</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>接続環境変数接頭辞。</summary>
    public string EnvPrefix { get; set; } = string.Empty;

    /// <summary>セッションディスカバリディレクトリ名。</summary>
    public string AppFolder { get; set; } = string.Empty;

    /// <summary>公開イベント一覧。</summary>
    public List<EventModel> Events { get; } = [];

    /// <summary>公開 RPC メソッド一覧。</summary>
    public List<MethodModel> Methods { get; } = [];

    /// <summary>参照される列挙型一覧。</summary>
    public List<EnumDefModel> Enums { get; } = [];

    /// <summary>参照されるオブジェクト型一覧。</summary>
    public List<ObjectDefModel> Objects { get; } = [];

    /// <summary>参照される判別共用体型一覧。</summary>
    public List<UnionDefModel> Unions { get; } = [];

    /// <summary>インクリメンタル生成の等価判定に使うフィンガープリント。</summary>
    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>
/// Roslyn インクリメンタルキャッシュ向けにフィンガープリントで等価判定する抽出結果です。
/// </summary>
internal sealed class EquatableContractResult : IEquatable<EquatableContractResult>
{
    /// <summary>抽出結果と診断一覧を初期化します。</summary>
    public EquatableContractResult(ContractModel? model, EquatableArray<DiagnosticInfo> diagnostics)
    {
        Model = model;
        Diagnostics = diagnostics;
    }

    /// <summary>抽出された契約モデル。致命的エラー時は <see langword="null"/>。</summary>
    public ContractModel? Model { get; }

    /// <summary>抽出中に発生した診断一覧。</summary>
    public EquatableArray<DiagnosticInfo> Diagnostics { get; }

    /// <inheritdoc />
    public bool Equals(EquatableContractResult? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return string.Equals(Model?.Fingerprint, other.Model?.Fingerprint, StringComparison.Ordinal)
            && Diagnostics.Equals(other.Diagnostics);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is EquatableContractResult r && Equals(r);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        unchecked
        {
            return ((Model?.Fingerprint?.GetHashCode() ?? 0) * 397) ^ Diagnostics.GetHashCode();
        }
    }
}

/// <summary>C# / Python / JSON ワイヤ名間の命名変換・検証ヘルパーです。</summary>
internal static class NamingHelpers
{
    /// <summary>Python の予約語一覧。識別子衝突時のエスケープに使用します。</summary>
    private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class",
        "continue", "def", "del", "elif", "else", "except", "finally", "for", "from", "global",
        "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return",
        "try", "while", "with", "yield", "match", "case", "type",
    };

    /// <summary>Python クラス／データクラス生成時に予約されている識別子一覧。</summary>
    private static readonly HashSet<string> PythonReservedIdents = new(StringComparer.Ordinal)
    {
        "self", "cls", "_viv_raw", "to_wire", "from_wire", "__slots__",
    };

    /// <summary>生成 RPC ラッパー関数が予約するキーワード・ローカル変数名一覧。</summary>
    private static readonly HashSet<string> PythonReservedParamIdents = new(StringComparer.Ordinal)
    {
        "timeout", "on_progress", "_viv_params", "_viv_res",
        "bool", "int", "float", "str", "bytes", "list", "dict", "tuple", "object", "isinstance",
        "base64", "cast",
    };

    /// <summary>PascalCase / camelCase / 区切り文字付き文字列を <c>snake_case</c> へ変換します。</summary>
    public static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length + 8);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c is '-' or '.' or ' ')
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
                continue;
            }
            if (char.IsUpper(c))
            {
                if (i > 0 && sb.Length > 0 && sb[sb.Length - 1] != '_')
                {
                    char prev = input[i - 1];
                    bool nextLower = i + 1 < input.Length && char.IsLower(input[i + 1]);
                    if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextLower))
                    {
                        sb.Append('_');
                    }
                }
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>識別子を JSON ワイヤ向けの <c>camelCase</c> へ変換します。</summary>
    public static string ToCamelCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        if (input.Contains('_'))
        {
            string pascal = ToPascalCase(input);
            return pascal.Length == 0 ? string.Empty : char.ToLowerInvariant(pascal[0]) + pascal.Substring(1);
        }
        if (input.Length == 1) return input.ToLowerInvariant();
        if (char.IsUpper(input[0]) && char.IsUpper(input[1]))
        {
            int i = 0;
            while (i + 1 < input.Length && char.IsUpper(input[i]) && char.IsUpper(input[i + 1]))
            {
                i++;
            }
            return input.Substring(0, i).ToLowerInvariant() + input.Substring(i);
        }
        return char.ToLowerInvariant(input[0]) + input.Substring(1);
    }

    /// <summary>区切り文字付き文字列を <c>PascalCase</c> へ変換します。</summary>
    public static string ToPascalCase(string input)
    {
        var sb = new StringBuilder(input.Length);
        bool upperNext = true;
        foreach (char c in input)
        {
            if (c is '_' or '-' or '.' or ' ')
            {
                upperNext = true;
                continue;
            }
            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }
        return sb.ToString();
    }

    /// <summary>先頭数字や Python 予約語・クラス予約名と衝突しない有効な Python 識別子へ変換します。</summary>
    public static string EscapePythonIdent(string name)
    {
        string safe = string.IsNullOrEmpty(name) ? "value" : name;
        if (char.IsDigit(safe[0]))
        {
            safe = "_" + safe;
        }
        if (safe.StartsWith("_viv_", StringComparison.Ordinal))
        {
            safe = "v" + safe;
        }
        return PythonKeywords.Contains(safe) || PythonReservedIdents.Contains(safe) ? safe + "_" : safe;
    }

    /// <summary>生成 RPC ラッパー関数の予約引数（<c>timeout</c> / <c>on_progress</c> 等）とも衝突しない引数名へ変換します。</summary>
    public static string EscapePythonParamIdent(string name)
    {
        string safe = EscapePythonIdent(name);
        return PythonReservedParamIdents.Contains(safe) ? safe + "_" : safe;
    }

    /// <summary>C# 予約キーワードと衝突する識別子へ逐語的プレフィックス（<c>@</c>）を付与します。</summary>
    public static string EscapeCSharpIdent(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    /// <summary>文字列を C# 文字列リテラルへエスケープします。</summary>
    public static string EscapeCSharpString(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>文字列を Python 文字列リテラルへエスケープします。</summary>
    public static string EscapePythonString(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\x00"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\x").Append(((int)c).ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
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

    /// <summary>XML <c>&lt;summary&gt;</c> 文字列を安全な単一行 Python triple-quoted docstring 本文へエスケープします。</summary>
    public static string FormatPythonDocstring(string? summary, string fallback)
    {
        string normalized = string.IsNullOrWhiteSpace(summary)
            ? fallback
            : string.Join(" ", summary!.Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        // バックスラッシュ・三重クォート・未エスケープの末尾クォートをエスケープして生成 __init__.py の構文破壊を防ぎます。
        string escaped = normalized
            .Replace("\\", "\\\\")
            .Replace("\"\"\"", "\\\"\\\"\\\"");
        if (escaped.EndsWith("\"", StringComparison.Ordinal))
        {
            int backslashes = 0;
            for (int i = escaped.Length - 2; i >= 0 && escaped[i] == '\\'; i--)
            {
                backslashes++;
            }
            if ((backslashes & 1) == 0)
            {
                escaped = escaped.Substring(0, escaped.Length - 1) + "\\\"";
            }
        }
        return escaped;
    }

    /// <summary>Python パッケージ名が小文字 <c>snake_case</c> 識別子として有効か検証します。</summary>
    public static bool IsValidPackageName(string name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsLower(name[0]) || name[0] == '_')) return false;
        foreach (char c in name)
        {
            if (!(char.IsLower(c) || char.IsDigit(c) || c == '_')) return false;
        }
        return true;
    }

    /// <summary>環境変数接頭辞が大文字英数字と <c>_</c> のみで構成されるか検証します。</summary>
    public static bool IsValidEnvPrefix(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (char c in name)
        {
            if (!(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')) return false;
        }
        return true;
    }

    /// <summary>ディスカバリ用フォルダ名にパス区切りや不正文字が含まれないか検証します。</summary>
    public static bool IsValidAppFolder(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return false;
        return name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']) < 0;
    }
}
