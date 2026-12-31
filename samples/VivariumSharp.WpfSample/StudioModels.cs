using System.Text.Json.Serialization;

namespace VivariumSharp.WpfSample;

/// <summary>キャンバス上に配置する図形種別。</summary>
public enum ShapeKind
{
    /// <summary>円形。</summary>
    Circle,
    /// <summary>矩形。</summary>
    Rect,
    /// <summary>菱形。</summary>
    Diamond,
}

/// <summary>キャンバス要素のスナップショット DTO。</summary>
/// <param name="Id">要素 ID。</param>
/// <param name="Name">表示ラベル。</param>
/// <param name="Kind">図形種別。</param>
/// <param name="X">X 座標（DIP）。</param>
/// <param name="Y">Y 座標（DIP）。</param>
/// <param name="Size">サイズ（DIP）。</param>
/// <param name="ColorHex">16 進 RGB カラー文字列。</param>
public sealed record CanvasItemDto(
    int Id,
    string Name,
    ShapeKind Kind,
    double X,
    double Y,
    double Size,
    string ColorHex);

/// <summary>選択変更イベントのペイロード。</summary>
/// <param name="ItemId">選択された要素 ID。未選択時は <see langword="null"/>。</param>
public sealed record SelectionChangedPayload(int? ItemId);

/// <summary>WPF スタジオ契約が送出する型付きドメインエラー。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ValidationFailed), "validation_failed")]
[JsonDerivedType(typeof(ItemNotFound), "item_not_found")]
public abstract record StudioError
{
    /// <summary>外部派生を禁止する非公開コンストラクタ。</summary>
    private StudioError()
    {
    }

    /// <summary>入力検証エラー。</summary>
    /// <param name="Message">理由メッセージ。</param>
    public sealed record ValidationFailed(string Message) : StudioError;

    /// <summary>対象 ID が見つからないエラー。</summary>
    /// <param name="ItemId">見つからなかった ID。</param>
    public sealed record ItemNotFound(int ItemId) : StudioError;
}
