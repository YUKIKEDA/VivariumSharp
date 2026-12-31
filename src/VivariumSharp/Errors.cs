namespace VivariumSharp;

/// <summary>
/// VivariumSharp が使用する標準 JSON-RPC 2.0 および拡張エラーコード定数を定義します。
/// </summary>
public static class VivariumErrorCodes
{
    /// <summary>不正なリクエスト（例: 実行中と重複する JSON-RPC <c>id</c>）。</summary>
    public const int InvalidRequest = -32600;

    /// <summary>未登録の RPC メソッド呼び出し。</summary>
    public const int MethodNotFound = -32601;

    /// <summary>パラメータの型不一致、必須項目欠落、または不正な JSON 構造。</summary>
    public const int InvalidParams = -32602;

    /// <summary>ホスト内部で発生した未処理エラー。</summary>
    public const int InternalError = -32603;

    /// <summary>ハンドシェイク未完了または認証トークン不一致。</summary>
    public const int Unauthorized = -32001;

    /// <summary>バリデーション失敗または型付きドメインエラー。</summary>
    public const int ValidationError = -32002;

    /// <summary><c>$/cancelRequest</c> などによる協調キャンセル。</summary>
    public const int OperationCancelled = -32003;

    /// <summary>トランザクションの失敗またはロールバック。</summary>
    public const int TransactionAborted = -32004;

    /// <summary>共有メモリの確保失敗、クォータ超過、所有権違反、または不正な記述子。</summary>
    public const int SharedMemoryError = -32005;
}

/// <summary>
/// VivariumSharp が送出するすべての例外の基底クラスです。
/// </summary>
public class VivariumException : Exception
{
    /// <summary>
    /// メッセージを指定して例外を初期化します。
    /// </summary>
    /// <param name="message">エラーメッセージ。</param>
    /// <param name="innerException">原因となった内部例外。</param>
    public VivariumException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// JSON-RPC 2.0 エラー応答として Python 呼び出し元へ返却される構造化例外です。
/// </summary>
public class VivariumRpcException : VivariumException
{
    /// <summary>
    /// JSON-RPC エラーコードとメッセージを指定して例外を初期化します。
    /// </summary>
    /// <param name="rpcCode">JSON-RPC 2.0 エラーコード（<see cref="VivariumErrorCodes"/> 参照）。</param>
    /// <param name="message">呼び出し元へ返すエラーメッセージ。</param>
    /// <param name="dataJson">任意の UTF-8 JSON エンコード済み <c>error.data</c> ペイロード。</param>
    /// <param name="innerException">原因となった内部例外。</param>
    public VivariumRpcException(
        int rpcCode,
        string message,
        ReadOnlyMemory<byte> dataJson = default,
        Exception? innerException = null)
        : base(message, innerException)
    {
        RpcCode = rpcCode;
        DataJson = dataJson;
    }

    /// <summary>
    /// ワイヤ上の JSON-RPC 2.0 エラーコードを取得します。
    /// </summary>
    public int RpcCode { get; }

    /// <summary>
    /// 任意の UTF-8 JSON エンコード済み <c>error.data</c> バイト列を取得します。
    /// </summary>
    public ReadOnlyMemory<byte> DataJson { get; }
}

/// <summary>
/// 契約の <c>Throws</c> で宣言された型付きドメインエラーを返却するための例外です。
/// </summary>
/// <typeparam name="TError">JSON として <c>error.data</c> にシリアライズされるドメインエラー型。</typeparam>
/// <remarks>
/// 事前に JSON バイト列へ変換する必要はありません。生成ディスパッチャがこの例外を捕捉し、
/// <see cref="Detail"/> をリフレクションゼロでシリアライズして <see cref="VivariumErrorCodes.ValidationError"/> で返却します。
/// </remarks>
public sealed class VivariumDomainException<TError> : VivariumRpcException
{
    /// <summary>
    /// 型付きドメインエラー詳細を指定して例外を初期化します。
    /// </summary>
    /// <param name="detail">Python 側へ返すドメインエラー詳細オブジェクト。</param>
    /// <param name="message">任意の人間向けエラーメッセージ。省略時は型名を使用します。</param>
    public VivariumDomainException(TError detail, string? message = null)
        : base(VivariumErrorCodes.ValidationError, message ?? $"Domain error: {typeof(TError).Name}")
    {
        Detail = detail;
    }

    /// <summary>
    /// ドメインエラーの詳細データを取得します。
    /// </summary>
    public TError Detail { get; }
}
