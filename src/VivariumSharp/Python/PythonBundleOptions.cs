namespace VivariumSharp;

/// <summary>
/// <see cref="VivariumPython.Resolve"/> が CPython 実行ファイルを発見した経路を表します。
/// </summary>
public enum VivariumPythonSource
{
    /// <summary>呼び出し元から明示的に指定されたパス。</summary>
    Explicit = 0,

    /// <summary>アプリケーション直下のポータブル <c>python/</c> ランタイム。</summary>
    Bundled = 1,

    /// <summary><c>VIRTUAL_ENV</c> 環境変数で指定された仮想環境。</summary>
    Venv = 2,

    /// <summary><c>PATH</c> から発見されたインタープリター（Windows Store スタブを除外）。</summary>
    Path = 3,
}

/// <summary>
/// 解決された CPython 実行ファイルのパスと探索経路を保持します。
/// </summary>
/// <param name="ExecutablePath">利用可能な CPython 実行ファイルの絶対パス。</param>
/// <param name="Source">発見経路。</param>
public sealed record VivariumPythonResolution(string ExecutablePath, VivariumPythonSource Source);

/// <summary>
/// 監視付き Python スクリプトの標準出力または標準エラー出力の 1 行を表します。
/// </summary>
/// <param name="IsStderr">標準エラー出力の場合 <see langword="true"/>、標準出力の場合 <see langword="false"/>。</param>
/// <param name="Line">末尾の改行を除いた UTF-8 行テキスト。</param>
public sealed record VivariumScriptOutputLine(bool IsStderr, string Line);

/// <summary>
/// 監視付き Python スクリプトの起動設定を指定します。
/// </summary>
public sealed class VivariumScriptOptions
{
    /// <summary>実行する Python スクリプトファイルのパスを取得または設定します。</summary>
    public required string ScriptPath { get; set; }

    /// <summary>使用する CPython 実行ファイルの明示パス。未指定時は自動探索します。</summary>
    public string? PythonExecutable { get; set; }

    /// <summary>同梱 <c>python/</c> ランタイムを探索するベースディレクトリ。</summary>
    public string? AppBaseDirectory { get; set; }

    /// <summary><c>PYTHONPATH</c> 先頭に追加する生成 Python ゲスト SDK ディレクトリ。</summary>
    public string? SdkDirectory { get; set; }

    /// <summary>スクリプトパスに続いて渡すコマンドライン引数一覧。</summary>
    public IReadOnlyList<string>? Args { get; set; }

    /// <summary>子プロセス環境変数に上書きマージするキーと値の組。値が <see langword="null"/> の場合は削除します。</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; set; }

    /// <summary>スクリプト実行のタイムアウト。<see cref="TimeSpan.Zero"/> 以下の場合は無制限です。</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.Zero;

    /// <summary>標準出力／標準エラーの最大キャプチャバイト数。<c>0</c> の場合は 1 MiB を使用します。</summary>
    public int MaxCapturedOutputBytes { get; set; }

    /// <summary>出力 1 行ごとに呼び出される任意のコールバック。</summary>
    public Action<VivariumScriptOutputLine>? OnOutput { get; set; }
}

/// <summary>
/// 監視付き Python スクリプトの終了結果を保持します。
/// </summary>
/// <param name="ExitCode">通常終了時の終了コード。強制終了時は <c>-1</c> の場合があります。</param>
/// <param name="TimedOut">タイムアウトによりプロセスツリーを終了した場合 <see langword="true"/>。</param>
/// <param name="Cancelled">キャンセルやホスト停止により終了した場合 <see langword="true"/>。</param>
/// <param name="StandardOutput">キャプチャされた標準出力テキスト。</param>
/// <param name="StandardError">キャプチャされた標準エラー出力テキスト。</param>
public sealed record VivariumScriptResult(
    int ExitCode,
    bool TimedOut,
    bool Cancelled,
    string StandardOutput = "",
    string StandardError = "");

/// <summary>
/// <see cref="VivariumPython.EnsureBundleAsync"/> に渡すポータブル CPython バンドル構築オプションです。
/// </summary>
public sealed class VivariumPythonBundleOptions
{
    /// <summary>バンドルサブディレクトリを作成する出力先ディレクトリを取得または設定します。</summary>
    public required string OutputDirectory { get; set; }

    /// <summary><see cref="OutputDirectory"/> 配下のサブディレクトリ名。既定値は <c>"python"</c> です。</summary>
    public string OutputSubdirectory { get; set; } = "python";

    /// <summary>CPython バージョン文字列または短縮エイリアス（<c>"3.14"</c>, <c>"3.15"</c>, <c>"3.14.11"</c>, <c>"3.15.3"</c>）。</summary>
    public string? Version { get; set; }

    /// <summary>配布種別（<c>"standalone"</c> または Windows 専用の <c>"embed"</c>）。</summary>
    public string? Distribution { get; set; }

    /// <summary>ターゲット RID（例: <c>"win-x64"</c>, <c>"linux-x64"</c>, <c>"osx-arm64"</c>）。未指定時は実行環境を自動判定します。</summary>
    public string? RuntimeIdentifier { get; set; }

    /// <summary>ダウンロードアーカイブのキャッシュディレクトリオーバーライド。</summary>
    public string? CacheDirectory { get; set; }

    /// <summary>ダウンロードの代わりに展開するローカルアーカイブファイル（<c>.zip</c>, <c>.tar.gz</c>, <c>.tgz</c>）のパス。</summary>
    public string? ArchivePath { get; set; }

    /// <summary>内蔵マニフェストの代わりに使用するカスタム HTTPS ダウンロード URL。</summary>
    public string? ArchiveUrl { get; set; }

    /// <summary>アーカイブ検証用の期待 SHA-256 16進ダイジェスト（64 文字）。カスタム URL 利用時は必須です。</summary>
    public string? ArchiveSha256 { get; set; }

    /// <summary>展開後に <c>pip install</c> する追加パッケージ指定子一覧。</summary>
    public IReadOnlyList<string>? Packages { get; set; }

    /// <summary>展開後に <c>pip install -r</c> で導入する <c>requirements.txt</c> のパス。</summary>
    public string? RequirementsPath { get; set; }

    /// <summary><c>pip --find-links</c> に渡すローカル wheelhouse ディレクトリのパス。</summary>
    public string? WheelhouseDirectory { get; set; }

    /// <summary><see langword="true"/> の場合、ネットワークアクセスを一切行わずにキャッシュまたはローカル資材のみを使用します。</summary>
    public bool Offline { get; set; }
}

/// <summary>
/// <see cref="VivariumPython.EnsureBundleAsync"/> の処理結果を保持します。
/// </summary>
/// <param name="PythonDirectory">展開されたポータブル Python ルートディレクトリ。</param>
/// <param name="ExecutablePath">バンドル内の Python 実行ファイルパス。</param>
/// <param name="CacheHit">既存のスタンプが一致し再展開をスキップした場合 <see langword="true"/>。</param>
public sealed record VivariumPythonBundleResult(
    string PythonDirectory,
    string ExecutablePath,
    bool CacheHit);
