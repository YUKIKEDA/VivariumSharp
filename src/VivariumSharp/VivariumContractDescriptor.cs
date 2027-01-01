namespace VivariumSharp;

/// <summary>
/// 生成された契約ディスパッチャが受け取る RPC メソッド登録エントリです。
/// </summary>
/// <param name="Method">ワイヤ上の RPC メソッド名。</param>
/// <param name="IsQuery">読み取り専用クエリの場合 <see langword="true"/>。</param>
/// <param name="Invoke">ハンドラを実行し、UTF-8 JSON 結果を返すデリゲート。</param>
public readonly record struct VivariumMethodDescriptor(
    string Method,
    bool IsQuery,
    Func<VivariumRequestContext, ReadOnlyMemory<byte>, Task<byte[]>> Invoke);

/// <summary>
/// 契約のメタデータとディスパッチテーブルを保持する記述子です。
/// </summary>
public sealed class VivariumContractDescriptor
{
    /// <summary>
    /// 契約記述子を初期化します。
    /// </summary>
    /// <param name="packageName">Python ゲストパッケージ名。</param>
    /// <param name="envPrefix">環境変数接頭辞。</param>
    /// <param name="appFolder">セッションディスカバリフォルダ名。</param>
    /// <param name="methods">公開 RPC メソッド一覧。</param>
    public VivariumContractDescriptor(
        string packageName,
        string envPrefix,
        string appFolder,
        IReadOnlyList<VivariumMethodDescriptor> methods)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        ArgumentException.ThrowIfNullOrWhiteSpace(envPrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(appFolder);
        ArgumentNullException.ThrowIfNull(methods);
        PackageName = packageName;
        EnvPrefix = envPrefix;
        AppFolder = appFolder;
        Methods = methods;
    }

    /// <summary>Python ゲストパッケージ名を取得します。</summary>
    public string PackageName { get; }

    /// <summary>接続環境変数接頭辞を取得します。</summary>
    public string EnvPrefix { get; }

    /// <summary>セッションディスカバリフォルダ名を取得します。</summary>
    public string AppFolder { get; }

    /// <summary>登録済み RPC メソッド一覧を取得します。</summary>
    public IReadOnlyList<VivariumMethodDescriptor> Methods { get; }
}
