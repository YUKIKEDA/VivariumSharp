namespace VivariumSharp;

/// <summary>
/// <see langword="partial"/> クラスを VivariumSharp の RPC 契約としてマークします。
/// </summary>
/// <remarks>
/// 同梱の Roslyn Source Generator が宣言を解析し、リフレクションゼロの JSON シリアライザー、
/// <c>CreateHost</c>、<c>Publish*</c>、および Python ゲスト SDK を出力する
/// <c>ExportPythonSdk</c> メソッドを生成します。
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class VivariumContractAttribute : Attribute
{
    /// <summary>
    /// 生成する Python ゲストパッケージ名を指定して属性を初期化します。
    /// </summary>
    /// <param name="packageName">snake_case 形式の Python パッケージ識別子（例: <c>"my_app"</c>）。</param>
    public VivariumContractAttribute(string packageName)
    {
        PackageName = packageName;
    }

    /// <summary>
    /// <c>ExportPythonSdk</c> が出力する Python ゲストパッケージ名を取得します。
    /// </summary>
    public string PackageName { get; }

    /// <summary>
    /// 接続情報環境変数名の接頭辞を取得または設定します。未指定時は <see cref="PackageName"/> の大文字を使用します。
    /// </summary>
    public string? EnvPrefix { get; set; }

    /// <summary>
    /// セッションディスカバリ用フォルダ名を取得または設定します。未指定時は <see cref="PackageName"/> の PascalCase を使用します。
    /// </summary>
    public string? AppFolder { get; set; }
}

/// <summary>
/// 状態を変更する RPC コマンドハンドラメソッドをマークします。
/// 既定では排他ライターゲート上で直列実行されます。
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class VivariumCommandAttribute : Attribute
{
    /// <summary>
    /// コマンド属性を初期化します。
    /// </summary>
    /// <param name="wireName">ワイヤ上の RPC メソッド名（例: <c>"note.add"</c>）。省略時はメソッド名から snake_case を導出します。</param>
    public VivariumCommandAttribute(string? wireName = null)
    {
        WireName = wireName;
    }

    /// <summary>
    /// 明示指定されたワイヤ RPC メソッド名を取得します。
    /// </summary>
    public string? WireName { get; }

    /// <summary>
    /// 型付きドメインエラーとして送出し得る型（レコード、クラス、または <c>[JsonPolymorphic]</c> 判別共用体）を取得または設定します。
    /// </summary>
    public Type? Throws { get; set; }
}

/// <summary>
/// 読み取り専用の RPC クエリハンドラメソッドをマークします。
/// トランザクション外ではリーダーゲート上で並列実行できます。
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class VivariumQueryAttribute : Attribute
{
    /// <summary>
    /// クエリ属性を初期化します。
    /// </summary>
    /// <param name="wireName">ワイヤ上の RPC メソッド名（例: <c>"note.list"</c>）。省略時はメソッド名から snake_case を導出します。</param>
    public VivariumQueryAttribute(string? wireName = null)
    {
        WireName = wireName;
    }

    /// <summary>
    /// 明示指定されたワイヤ RPC メソッド名を取得します。
    /// </summary>
    public string? WireName { get; }

    /// <summary>
    /// 型付きドメインエラーとして送出し得る型を取得または設定します。
    /// </summary>
    public Type? Throws { get; set; }
}

/// <summary>
/// 契約から接続済み全クライアントへブロードキャストするイベントトピックを宣言します。
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class VivariumEventAttribute : Attribute
{
    /// <summary>
    /// イベント宣言属性を初期化します。
    /// </summary>
    /// <param name="topic">ワイヤ上のイベントトピック名（例: <c>"note.added"</c>）。</param>
    /// <param name="payloadType">イベントペイロードの CLR 型。</param>
    public VivariumEventAttribute(string topic, Type payloadType)
    {
        Topic = topic;
        PayloadType = payloadType;
    }

    /// <summary>
    /// ワイヤ上のイベントトピック名を取得します。
    /// </summary>
    public string Topic { get; }

    /// <summary>
    /// イベントペイロードの CLR 型を取得します。
    /// </summary>
    public Type PayloadType { get; }

    /// <summary>
    /// 生成される Python ゲスト SDK の docstring に埋め込む説明文を取得または設定します。
    /// </summary>
    public string? Summary { get; set; }
}
