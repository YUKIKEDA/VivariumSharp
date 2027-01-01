---
sidebar_label: Python 解決・バンドラ・スクリプト監視
sidebar_position: 4
---

# C# リファレンス: Python 解決・バンドラ・スクリプト監視

すべての型は `VivariumSharp` 名前空間に定義されています。実装レシピは [ポータブル CPython を同梱・配布する](../how-to/bundle-portable-python.md) および [Python スクリプトを監視実行・ストリーミングする](../how-to/supervise-and-stream-scripts.md) を参照してください。

## `VivariumPython`

CPython 実行ファイルの探索とポータブル CPython バンドル構築を行う静的クラスです。

```csharp
public static class VivariumPython
```

### メソッド

| シグネチャ | 戻り値 | 例外 / 説明 |
| --- | --- | --- |
| `Resolve(string? preferredPath = null, string? appBaseDirectory = null)` | `VivariumPythonResolution` | `Explicit` → `Bundled` → `Venv` → `Path`（Windows Store スタブ除外）の順で解決。見つからない場合 `VivariumException`。 |
| `TryResolve(out VivariumPythonResolution? resolution, string? preferredPath = null, string? appBaseDirectory = null)` | `bool` | 例外を送出せず解決を試行。 |
| `EnsureBundleAsync(VivariumPythonBundleOptions options, IProgress<VivariumProgress>? progress = null, CancellationToken cancellationToken = default)` | `Task<VivariumPythonBundleResult>` | CPython 取得・SHA-256 検証・展開・`_pth` パッチ・`pip` 導入・`.vivarium-stamp.json` 管理を実行。検証失敗時は `VivariumException`。 |

### 使用例

```csharp compile
using System;
using VivariumSharp;

namespace RefPython;

internal static class ResolveExample
{
    public static string GetPythonPath()
    {
        VivariumPythonResolution resolved = VivariumPython.Resolve();
        Console.WriteLine($"{resolved.Source}: {resolved.ExecutablePath}");
        return resolved.ExecutablePath;
    }
}
```

関連: [ポータブル CPython を同梱・配布する](../how-to/bundle-portable-python.md)

## `VivariumPythonSource`

`VivariumPython.Resolve` が実行ファイルを発見した経路を表す列挙型です。

```csharp
public enum VivariumPythonSource
{
    Explicit = 0,
    Bundled = 1,
    Venv = 2,
    Path = 3,
}
```

| 値 | 数値 | 探索対象 |
| --- | --- | --- |
| `Explicit` | `0` | 明示指定された `preferredPath` / `PythonExecutable`。 |
| `Bundled` | `1` | `appBaseDirectory`（既定 `AppContext.BaseDirectory`）配下の `python/`。 |
| `Venv` | `2` | `VIRTUAL_ENV` 環境変数の仮想環境。 |
| `Path` | `3` | `PATH` 環境変数上（Windows では `\Microsoft\WindowsApps` スタブを除外）。 |

## `VivariumPythonResolution`

解決された CPython 実行ファイル情報です。

```csharp
public sealed record VivariumPythonResolution(
    string ExecutablePath,
    VivariumPythonSource Source);
```

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `ExecutablePath` | `string` | 応答確認済みの CPython 実行ファイル絶対パス。 |
| `Source` | `VivariumPythonSource` | 発見経路。 |

## `VivariumPythonBundleOptions`

`VivariumPython.EnsureBundleAsync` に渡すポータブル CPython バンドル構築オプションです。

```csharp
public sealed class VivariumPythonBundleOptions
```

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `OutputDirectory` | `required string` | 必須 | サブディレクトリを作成する親出力先。 |
| `OutputSubdirectory` | `string` | `"python"` | `OutputDirectory` 配下の配置サブディレクトリ名。 |
| `Version` | `string?` | `null`（`3.14.11`） | `"3.14"`, `"3.15"`, または厳密バージョン（`"3.14.11"`, `"3.15.3"`）。 |
| `Distribution` | `string?` | `null`（自動選択） | `"standalone"` または Windows 専用 `"embed"`。追加パッケージあり・非 Windows は `"standalone"`。 |
| `RuntimeIdentifier` | `string?` | `null`（実行環境判定） | `"win-x64"`, `"win-arm64"`, `"linux-x64"`, `"linux-arm64"`, `"osx-x64"`, `"osx-arm64"`。 |
| `CacheDirectory` | `string?` | `null` | アーカイブキャッシュ保存先オーバーライド。 |
| `ArchivePath` | `string?` | `null` | ローカルアーカイブパス（`.zip`, `.tar.gz`, `.tgz`）。 |
| `ArchiveUrl` | `string?` | `null` | カスタム HTTPS ダウンロード URL（`ArchiveSha256` 必須）。 |
| `ArchiveSha256` | `string?` | `null` | 期待 SHA-256 16 進ダイジェスト（64 文字）。 |
| `Packages` | `IReadOnlyList<string>?` | `null` | 展開後に `pip install` するパッケージ一覧。 |
| `RequirementsPath` | `string?` | `null` | 展開後に `pip install -r` で導入するファイルパス。 |
| `WheelhouseDirectory` | `string?` | `null` | `pip --find-links` ローカルディレクトリ。 |
| `Offline` | `bool` | `false` | `true` の場合ネットワークアクセスを一切行わない。 |

### 内蔵マニフェスト対応組み合わせ

| CPython バージョン | `win-x64` / `win-arm64` | `linux-x64` / `linux-arm64` | `osx-x64` / `osx-arm64` |
| --- | --- | --- | --- |
| `3.14.11`（エイリアス `"3.14"`、既定） | `embed` / `standalone` | `standalone` | `standalone` |
| `3.15.3`（エイリアス `"3.15"`） | `embed` / `standalone` | `standalone` | `standalone` |

関連: [ポータブル CPython を同梱・配布する](../how-to/bundle-portable-python.md)

## `VivariumPythonBundleResult`

`VivariumPython.EnsureBundleAsync` の処理結果です。

```csharp
public sealed record VivariumPythonBundleResult(
    string PythonDirectory,
    string ExecutablePath,
    bool CacheHit);
```

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `PythonDirectory` | `string` | 展開されたポータブル Python ルートディレクトリ。 |
| `ExecutablePath` | `string` | バンドル内の CPython 実行ファイルパス。 |
| `CacheHit` | `bool` | `.vivarium-stamp.json` が一致して再展開をスキップした場合 `true`。 |

## `VivariumScriptOptions`

監視付き Python スクリプトの起動設定です。

```csharp
public sealed class VivariumScriptOptions
```

### プロパティ

| 名前 | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `ScriptPath` | `required string` | 必須 | 実行する Python スクリプトパス。 |
| `PythonExecutable` | `string?` | `null` | 明示 CPython パス。未指定時は `VivariumPython.Resolve` で探索。 |
| `AppBaseDirectory` | `string?` | `null` | 同梱 `python/` 探索ベースディレクトリ。 |
| `SdkDirectory` | `string?` | `null` | `PYTHONPATH` 先頭に追加する生成 SDK ディレクトリ。 |
| `Args` | `IReadOnlyList<string>?` | `null` | スクリプト引数一覧。 |
| `Environment` | `IReadOnlyDictionary<string, string?>?` | `null` | 上書き・追加・削除（`null` 値）する環境変数辞書。 |
| `Timeout` | `TimeSpan` | `TimeSpan.Zero` | 実行タイムアウト（`Zero` 以下は無制限）。 |
| `MaxCapturedOutputBytes` | `int` | `0`（1 MiB） | stdout / stderr それぞれの最大キャプチャバイト数。 |
| `OnOutput` | `Action<VivariumScriptOutputLine>?` | `null` | 1 行ごとのコールバック（バックグラウンドスレッド呼び出し）。 |

### 使用例

```csharp compile
using System;
using System.Collections.Generic;
using VivariumSharp;

namespace RefPython;

internal static class ScriptOptionsExample
{
    public static VivariumScriptOptions Create(string scriptPath, string sdkDir) => new()
    {
        ScriptPath = scriptPath,
        SdkDirectory = sdkDir,
        Args = ["--verbose"],
        Environment = new Dictionary<string, string?> { ["MY_MODE"] = "prod", ["SECRET"] = null },
        Timeout = TimeSpan.FromSeconds(30),
        MaxCapturedOutputBytes = 1024 * 1024,
    };
}
```

関連: [Python スクリプトを監視実行・ストリーミングする](../how-to/supervise-and-stream-scripts.md)

## `VivariumScriptOutputLine`

監視付き Python スクリプトの stdout / stderr 出力 1 行です。

```csharp
public sealed record VivariumScriptOutputLine(bool IsStderr, string Line);
```

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `IsStderr` | `bool` | 標準エラー出力なら `true`、標準出力なら `false`。 |
| `Line` | `string` | 末尾改行を除いた UTF-8 行文字列。 |

## `VivariumScriptResult`

監視付き Python スクリプトの終了結果です。

```csharp
public sealed record VivariumScriptResult(
    int ExitCode,
    bool TimedOut,
    bool Cancelled,
    string StandardOutput = "",
    string StandardError = "");
```

| プロパティ | 型 | 既定値 | 説明 |
| --- | --- | --- | --- |
| `ExitCode` | `int` | 必須 | 通常終了時の終了コード。強制終了時は `-1` の場合あり。 |
| `TimedOut` | `bool` | 必須 | タイムアウトでプロセスツリーを終了した場合 `true`。 |
| `Cancelled` | `bool` | 必須 | キャンセルまたはホスト停止で終了した場合 `true`。 |
| `StandardOutput` | `string` | `""` | キャプチャされた標準出力テキスト。 |
| `StandardError` | `string` | `""` | キャプチャされた標準エラー出力テキスト。 |

## `VivariumGuestRuntimeTemplates`

生成された `ExportPythonSdk` が Python パッケージへ書き出す、外部 PyPI 依存ゼロの共通ランタイムソースコードプロパティです。実体は `src/VivariumSharp/Python/vivarium_guest_runtime/` に配置され、埋め込みリソースから読み込まれます。

```csharp
public static class VivariumGuestRuntimeTemplates
```

| プロパティ | 型 | 出力ファイル名 | 内容 |
| --- | --- | --- | --- |
| `ErrorsPy` | `string` | `_errors.py` | 例外階層と `raise_for_rpc_error` マッパー。 |
| `ShmPy` | `string` | `_shm.py` | `BlobRef`, `TensorRef`, `SharedBlob`, `SharedTensor`, DLPack `PyCapsule`。 |
| `RuntimePy` | `string` | `_runtime.py` | Win32 Overlapped Named Pipe / POSIX `AF_UNIX`、LSP フレーミング、二重スレッド `RpcConnection`、セッションディスカバリ。 |

関連: [Python ゲスト SDK リファレンス](python-guest-sdk.md)
