using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace VivariumSharp.Generator;

/// <summary>
/// Roslyn 増分パイプラインキャッシュからシンタックス／シンボル参照を切り離す診断スナップショットです。
/// </summary>
internal sealed class DiagnosticInfo : IEquatable<DiagnosticInfo>
{
    /// <summary>ロケーションを値型データへ変換して診断スナップショットを初期化します。</summary>
    public DiagnosticInfo(DiagnosticDescriptor descriptor, Location? location, string[] args)
    {
        Descriptor = descriptor;
        FilePath = location?.SourceTree?.FilePath ?? string.Empty;
        SourceSpan = location?.SourceSpan ?? default;
        LineSpan = location?.GetLineSpan().Span ?? default;
        Args = args;
    }

    /// <summary>診断記述子。</summary>
    public DiagnosticDescriptor Descriptor { get; }
    /// <summary>対象ソースファイルパス。</summary>
    public string FilePath { get; }
    /// <summary>テキストスパン。</summary>
    public TextSpan SourceSpan { get; }
    /// <summary>行列スパン。</summary>
    public LinePositionSpan LineSpan { get; }
    /// <summary>書式引数配列。</summary>
    public string[] Args { get; }

    /// <summary>Roslyn <see cref="Diagnostic"/> へ復元します。</summary>
    public Diagnostic ToDiagnostic()
    {
        Location loc = string.IsNullOrEmpty(FilePath)
            ? Location.None
            : Location.Create(FilePath, SourceSpan, LineSpan);
        return Diagnostic.Create(Descriptor, loc, Args);
    }

    /// <inheritdoc />
    public bool Equals(DiagnosticInfo? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Descriptor.Id == other.Descriptor.Id
            && FilePath == other.FilePath
            && SourceSpan.Equals(other.SourceSpan)
            && Args.SequenceEqual(other.Args, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DiagnosticInfo d && Equals(d);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        unchecked
        {
            int hash = Descriptor.Id.GetHashCode();
            hash = (hash * 397) ^ FilePath.GetHashCode();
            hash = (hash * 397) ^ SourceSpan.GetHashCode();
            foreach (string arg in Args)
            {
                hash = (hash * 397) ^ arg.GetHashCode();
            }
            return hash;
        }
    }
}

/// <summary>
/// VivariumSharp Roslyn Source Generator が報告する診断定義（<c>VIV001</c> 〜 <c>VIV008</c>）。
/// </summary>
internal static class Diagnostics
{
    /// <summary>全診断共通カテゴリ名。</summary>
    private const string Category = "VivariumSharp";

    /// <summary>VIV001: 契約クラスが partial でない。</summary>
    public static readonly DiagnosticDescriptor MustBePartial = new(
        "VIV001",
        "契約クラスは partial である必要があります",
        "[VivariumContract] クラス '{0}' はトップレベルの非ジェネリック partial クラスとして宣言してください。",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV002: 契約メタデータ不正。</summary>
    public static readonly DiagnosticDescriptor InvalidContractMetadata = new(
        "VIV002",
        "契約メタデータが不正です",
        "契約 '{0}' のメタデータが不正です: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV003: ワイヤ名不正または重複。</summary>
    public static readonly DiagnosticDescriptor InvalidWireName = new(
        "VIV003",
        "ワイヤ名が不正または重複しています",
        "契約 '{1}' のワイヤ名 '{0}' が不正です: {2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV004: 未対応の型またはシグネチャ。</summary>
    public static readonly DiagnosticDescriptor UnsupportedType = new(
        "VIV004",
        "未対応の型またはシグネチャです",
        "メンバー '{1}' の型 '{0}' はサポートされていません: {2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV005: 戻り値のないクエリ。</summary>
    public static readonly DiagnosticDescriptor VoidQuery = new(
        "VIV005",
        "[VivariumQuery] には戻り値が必要です",
        "読み取り専用クエリ '{0}' は void / Task / ValueTask ではなく値を返す必要があります。",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV006: Throws 型が不正。</summary>
    public static readonly DiagnosticDescriptor InvalidThrowsType = new(
        "VIV006",
        "Throws 型が不正です",
        "メソッド '{1}' の Throws 型 '{0}' はレコード、クラス、または [JsonPolymorphic] 判別共用体である必要があります。",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV007: 判別共用体定義が不正。</summary>
    public static readonly DiagnosticDescriptor InvalidPolymorphicType = new(
        "VIV007",
        "判別共用体定義が不正です",
        "型 '{0}' の [JsonPolymorphic] 定義が不正です: {1}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>VIV008: 識別子衝突。</summary>
    public static readonly DiagnosticDescriptor NameCollision = new(
        "VIV008",
        "名前が衝突しています",
        "契約 '{0}' 内で識別子 '{1}' が衝突しています: {2}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}
