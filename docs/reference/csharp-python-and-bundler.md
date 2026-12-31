---
sidebar_label: Python 解決・バンドラ・スクリプト監視
sidebar_position: 4
---

# C# リファレンス: Python 解決・バンドラ・スクリプト監視

## `VivariumPython`

CPython 実行ファイルの探索およびポータブル CPython バンドル構築を行う静的クラスです。

| メソッド | 説明 |
| --- | --- |
| `Resolve(string? preferredPath = null, string? appBaseDirectory = null)` | 利用可能な CPython を解決します。見つからない場合は `VivariumException` を送出します。 |
| `TryResolve(out VivariumPythonResolution? resolution, string? preferredPath = null, string? appBaseDirectory = null)` | 例外を送出せずに CPython 解決を試みます。 |
| `EnsureBundleAsync(VivariumPythonBundleOptions options, IProgress<VivariumProgress>? progress = null, CancellationToken cancellationToken = default)` | CPython アーカイブの検証・展開・`_pth` パッチ・`pip` 導入・スタンプ管理を実行します。 |

```csharp
VivariumPythonResolution python = VivariumPython.Resolve();
Console.WriteLine($"{python.Source}: {python.ExecutablePath}");
```

## `VivariumPythonSource`

| 値 | 説明 |
| --- | --- |
| `Explicit` | 明示指定されたパス。 |
| `Bundled` | アプリ直下の `python/` ランタイム。 |
| `Venv` | `VIRTUAL_ENV` 環境変数上の仮想環境。 |
| `Path` | `PATH` 上の Python（Windows Store スタブを除外）。 |

## `VivariumPythonResolution`

`sealed record VivariumPythonResolution(string ExecutablePath, VivariumPythonSource Source)`

## `VivariumPythonBundleOptions`

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `OutputDirectory` | `required string` | バンドルサブディレクトリの親出力先。 |
| `OutputSubdirectory` | `string` | サブディレクトリ名（既定 `"python"`）。 |
| `Version` | `string?` | `"3.14"`, `"3.15"`, または厳密バージョン（例 `"3.15.3"`）。 |
| `Distribution` | `string?` | `"standalone"` または Windows 専用 `"embed"`。 |
| `RuntimeIdentifier` | `string?` | `"win-x64"`, `"win-arm64"`, `"linux-x64"`, `"linux-arm64"`, `"osx-x64"`, `"osx-arm64"`。 |
| `CacheDirectory` | `string?` | アーカイブキャッシュ保存先オーバーライド。 |
| `ArchivePath` | `string?` | ローカルアーカイブパス（`.zip` / `.tar.gz` / `.tgz`）。 |
| `ArchiveUrl` | `string?` | カスタム HTTPS ダウンロード URL（`ArchiveSha256` 必須）。 |
| `ArchiveSha256` | `string?` | 期待 SHA-256 16 進文字列（64 文字）。 |
| `Packages` | `IReadOnlyList<string>?` | 追加 `pip install` パッケージ一覧。 |
| `RequirementsPath` | `string?` | `requirements.txt` パス。 |
| `WheelhouseDirectory` | `string?` | `pip --find-links` ローカルディレクトリ。 |
| `Offline` | `bool` | ネットワークアクセスを禁止。 |

## `VivariumPythonBundleResult`

`sealed record VivariumPythonBundleResult(string PythonDirectory, string ExecutablePath, bool CacheHit)`

## `VivariumScriptOptions`

| プロパティ | 型 | 説明 |
| --- | --- | --- |
| `ScriptPath` | `required string` | 実行する Python スクリプトパス。 |
| `PythonExecutable` | `string?` | 明示 CPython パス。 |
| `AppBaseDirectory` | `string?` | 同梱 `python/` 探索ベースディレクトリ。 |
| `SdkDirectory` | `string?` | `PYTHONPATH` 先頭に追加する SDK ディレクトリ。 |
| `Args` | `IReadOnlyList<string>?` | コマンドライン引数一覧。 |
| `Environment` | `IReadOnlyDictionary<string, string?>?` | 追加・上書き・削除（`null`）環境変数。 |
| `Timeout` | `TimeSpan` | 実行タイムアウト（`TimeSpan.Zero` 以下は無制限）。 |
| `MaxCapturedOutputBytes` | `int` | 最大キャプチャバイト数（既定 1 MiB）。 |
| `OnOutput` | `Action<VivariumScriptOutputLine>?` | 1 行ごとの出力コールバック。 |

## `VivariumScriptOutputLine`

`sealed record VivariumScriptOutputLine(bool IsStderr, string Line)`

## `VivariumScriptResult`

`sealed record VivariumScriptResult(int ExitCode, bool TimedOut, bool Cancelled, string StandardOutput = "", string StandardError = "")`

## `VivariumGuestRuntimeTemplates`

`ExportPythonSdk` が Python ゲストパッケージへ書き込むゼロ依存テンプレート定数です。

| 定数 | 説明 |
| --- | --- |
| `ErrorsPy` | `_errors.py` のソースコード。 |
| `ShmPy` | `_shm.py` のソースコード。 |
| `RuntimePy` | `_runtime.py` のソースコード。 |
