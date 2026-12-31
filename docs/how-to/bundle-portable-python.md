---
sidebar_label: ポータブル CPython を同梱する
sidebar_position: 6
---

# ポータブル CPython を同梱・配布する

`VivariumPython.EnsureBundleAsync` を使うと、サードパーティ NuGet パッケージなしで隔離済み CPython 3.14 / 3.15 ランタイムの取得・SHA-256 検証・展開・`_pth` パッチ・`pip` パッケージ導入を自動化できます。

## 基本的な使い方

```csharp
using VivariumSharp;

var progress = new Progress<VivariumProgress>(p =>
    Console.WriteLine($"{p.Progress:P0} {p.Message}"));

VivariumPythonBundleResult bundle = await VivariumPython.EnsureBundleAsync(
    new VivariumPythonBundleOptions
    {
        OutputDirectory = AppContext.BaseDirectory,
        Version = "3.15",
        Packages = ["numpy"],
    },
    progress: progress);

Console.WriteLine($"Python: {bundle.ExecutablePath} (CacheHit={bundle.CacheHit})");
```

2 回目以降は `.vivarium-stamp.json` が一致する限り再展開・再インストールをスキップし、`CacheHit == true` を返します。

## オフライン環境 / 社内 wheelhouse での構築

`ArchivePath`、`WheelhouseDirectory`、`Offline = true` を組み合わせることで、インターネット接続のないビルド・実行環境でも再現可能に構築できます。

```csharp
VivariumPythonBundleResult offline = await VivariumPython.EnsureBundleAsync(
    new VivariumPythonBundleOptions
    {
        OutputDirectory = AppContext.BaseDirectory,
        ArchivePath = @"C:\mirror\cpython-3.15.3.tar.gz",
        ArchiveSha256 = "54093039080d089b12c3f769ce81cbe7f5b1508de1b228acd9f336d5d41d01ae",
        Packages = ["numpy"],
        WheelhouseDirectory = @"C:\mirror\wheels",
        Offline = true,
    });
```

## Windows Embeddable の `PYTHONPATH` 橋渡し

Windows の `embed` 配布には `python*._pth` が含まれており、そのままでは `PYTHONPATH` が無視されます。`EnsureBundleAsync` は展開後に `#import site` を有効化し、`sitecustomize.py` を配置してユーザー site-packages を隔離したまま `SdkDirectory` などの `PYTHONPATH` を通します。
