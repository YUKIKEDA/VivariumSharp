---
sidebar_label: ポータブル CPython を同梱する
sidebar_position: 7
---

# ポータブル CPython を同梱・配布する

[`VivariumPython.EnsureBundleAsync`](../reference/csharp-python-and-bundler.md#vivariumpython) を使い、外部ツールや追加 NuGet パッケージなしで隔離済み CPython 3.14 / 3.15 ランタイムを取得・SHA-256 検証・展開・`_pth` パッチ・`pip` 導入します。

## 前提知識

- [Python 解決・バンドラ・スクリプト監視リファレンス](../reference/csharp-python-and-bundler.md)

## 1. オンライン環境で初回プロビジョニングを行う

`OutputDirectory` と `Version`（`"3.14"` または `"3.15"`）を指定します。追加の PyPI パッケージが必要な場合は `Packages` または `RequirementsPath` を渡します。

```csharp compile
using System;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace BundlerGuide;

internal static class BundlerRecipes
{
    public static async Task<VivariumPythonBundleResult> SetupOnlineAsync(
        string outputDir,
        CancellationToken ct)
    {
        var progress = new Progress<VivariumProgress>(p =>
            Console.WriteLine($"{p.Progress:P0} {p.Message}"));

        VivariumPythonBundleResult result = await VivariumPython.EnsureBundleAsync(
            new VivariumPythonBundleOptions
            {
                OutputDirectory = outputDir,
                Version = "3.15", // 内蔵マニフェストの 3.15.3 へ解決される。
                Packages = ["numpy"],
            },
            progress: progress,
            cancellationToken: ct).ConfigureAwait(false);

        Console.WriteLine($"Python={result.ExecutablePath} CacheHit={result.CacheHit}");
        return result;
    }
}
```

- 配布種別 `Distribution` を省略した場合、Windows かつ追加パッケージ無しなら軽量な `embed`、追加パッケージ有りまたは Linux / macOS なら `pip` 同梱の `standalone` が自動選択されます。
- 展開完了後は `<OutputDirectory>/<OutputSubdirectory>/.vivarium-stamp.json` が書き出されます。2 回目以降に設定が一致していればダウンロード・展開・`pip install` をスキップし、`CacheHit == true` を返します。

## 2. オフライン環境 / 社内ミラー / エアギャップ配布

外部インターネットへ接続できない環境では、`ArchivePath`・`ArchiveSha256`・`WheelhouseDirectory`・`Offline = true` を組み合わせます。

```csharp compile
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace BundlerGuide;

internal static class OfflineBundler
{
    public static Task<VivariumPythonBundleResult> SetupOfflineAsync(
        string outputDir,
        string archivePath,
        string wheelhouseDir,
        CancellationToken ct) =>
        VivariumPython.EnsureBundleAsync(
            new VivariumPythonBundleOptions
            {
                OutputDirectory = outputDir,
                ArchivePath = archivePath,
                ArchiveSha256 = "54093039080d089b12c3f769ce81cbe7f5b1508de1b228acd9f336d5d41d01ae",
                Packages = ["numpy"],
                WheelhouseDirectory = wheelhouseDir,
                Offline = true,
            },
            cancellationToken: ct);
}
```

カスタム HTTPS サーバーから配布する場合は `ArchiveUrl` と `ArchiveSha256`（64 文字の 16 進 SHA-256 ダイジェスト）を両方指定します。ハッシュ不一致時は展開前に `VivariumException` を送出します。

## 3. CI リリースビルド時にターゲット OS 向けに事前配置する

アプリ起動時のダウンロードを避けたい場合は、配布ビルドパイプラインでターゲット RID を明示して `publish/python/` へ事前展開します。

| `RuntimeIdentifier` | 選択可能な `Distribution` |
| --- | --- |
| `win-x64` / `win-arm64` | `embed`（`pip` なし・軽量） / `standalone`（`pip` あり） |
| `linux-x64` / `linux-arm64` | `standalone` |
| `osx-x64` / `osx-arm64` | `standalone` |

```csharp
await VivariumPython.EnsureBundleAsync(new VivariumPythonBundleOptions
{
    OutputDirectory = publishDir,
    Version = "3.15",
    RuntimeIdentifier = "linux-x64",
    Distribution = "standalone",
});
```

アプリ本体の実行時、`VivariumPython.Resolve()` は `AppContext.BaseDirectory/python/` を `VIRTUAL_ENV` や `PATH` より優先して自動検出します（`VivariumPythonSource.Bundled`）。

## 4. Windows Embeddable の `PYTHONPATH` 橋渡し

Windows 公式の `embed` 配布には `python314._pth` / `python315._pth` が含まれており、初期状態では `import site` が無効化されているため `PYTHONPATH` が無視されます。

`EnsureBundleAsync` は展開直後に次の 2 処理を自動で適用します。

1. `python*._pth` 内の `#import site` を有効化する。
2. ユーザーグローバル `site-packages` を隔離したまま、`PYTHONPATH` に含まれるディレクトリ（`SdkDirectory` など）を `sys.path` へ挿入する `sitecustomize.py` を配置する。

そのため利用者の PC に別バージョンの Python やグローバルライブラリが入っていても、バンドル側と衝突しません。
