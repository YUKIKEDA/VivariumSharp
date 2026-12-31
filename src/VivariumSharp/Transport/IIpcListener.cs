namespace VivariumSharp.Transport;

/// <summary>
/// Named Pipe および Unix Domain Socket を共通化する内部 IPC リスナー契約です。
/// </summary>
internal interface IIpcListener : IAsyncDisposable
{
    /// <summary>
    /// Python ゲストへ公開する完全な接続エンドポイント文字列（例: <c>\\.\pipe\vivarium-...</c>）。
    /// </summary>
    string Endpoint { get; }

    /// <summary>
    /// クライアントからの新しい双方向ストリーム接続を 1 件待機して返します。
    /// </summary>
    Task<Stream> AcceptAsync(CancellationToken cancellationToken);
}
