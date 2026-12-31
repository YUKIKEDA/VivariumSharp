---
sidebar_label: スクリプト監視実行とストリーム
sidebar_position: 5
---

# Python スクリプトを監視実行・ストリーミングする

C# ホストから Python スクリプトを子プロセスとして起動し、stdout / stderr のリアルタイム取得、環境変数の制御、タイムアウト、プロセスツリー強制終了を行います。

## 前提知識

- [Python 解決・バンドラ・スクリプト監視リファレンス](../reference/csharp-python-and-bundler.md)
- [Host・Options・Context・Transaction リファレンス](../reference/csharp-host-and-context.md)

## 1. 3 つの実行 API を使い分ける

| メソッド | 戻り値 | 適する用途 |
| --- | --- | --- |
| [`RunScriptAsync`](../reference/csharp-host-and-context.md#vivariumhost) | `Task<VivariumScriptResult>` | 完了まで待機し、終了コード・標準出力・標準エラー・タイムアウト有無をまとめて判定する場合 |
| [`StreamScriptAsync`](../reference/csharp-host-and-context.md#vivariumhost) | `IAsyncEnumerable<VivariumScriptOutputLine>` | ログや推論結果を 1 行ずつ `await foreach` で非同期消費する場合 |
| [`SpawnScript`](../reference/csharp-host-and-context.md#vivariumhost) + `KillScript` | `ulong`（スクリプト ID） | 複数スクリプトを並列バックグラウンド起動し、任意のタイミングで個別停止する場合 |

```csharp compile
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace ScriptGuide;

internal static class ScriptRunnerExamples
{
    public static async Task RunAllModesAsync(VivariumHost host, string scriptPath, string sdkDir, CancellationToken ct)
    {
        // 1. 完了待ち + 結果オブジェクト取得
        VivariumScriptResult result = await host.RunScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = scriptPath,
            SdkDirectory = sdkDir,
            Args = ["--mode", "fast"],
            Timeout = TimeSpan.FromSeconds(30),
            MaxCapturedOutputBytes = 2 * 1024 * 1024, // 2 MiB
        }, ct).ConfigureAwait(false);

        if (result.TimedOut || result.Cancelled || result.ExitCode != 0)
        {
            Console.Error.WriteLine($"failed: exit={result.ExitCode} timedOut={result.TimedOut} cancelled={result.Cancelled}");
        }

        // 2. リアルタイム行ストリーム（IAsyncEnumerable）
        await foreach (VivariumScriptOutputLine line in host.StreamScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = scriptPath,
            SdkDirectory = sdkDir,
            Timeout = TimeSpan.FromSeconds(30),
        }, ct).ConfigureAwait(false))
        {
            Console.WriteLine(line.IsStderr ? $"[err] {line.Line}" : $"[out] {line.Line}");
        }

        // 3. バックグラウンド起動と個別停止
        ulong scriptId = host.SpawnScript(new VivariumScriptOptions
        {
            ScriptPath = scriptPath,
            SdkDirectory = sdkDir,
            OnOutput = static line => Console.WriteLine(line.Line),
        });
        await Task.Delay(500, ct).ConfigureAwait(false);
        host.KillScript(scriptId);
    }
}
```

ホストを停止（`StopAsync` / `DisposeAsync`）すると、監視中の全スクリプトも子孫プロセスツリーごと自動終了します。

## 2. 環境変数を上書き・削除する

[`VivariumScriptOptions.Environment`](../reference/csharp-python-and-bundler.md#vivariumscriptoptions) は親プロセスの環境変数へマージされます。値に `null` を指定するとその環境変数を子プロセスから削除できるため、API キー等の秘匿や外部ディスカバリ接続の検証に使えます。

```csharp
var options = new VivariumScriptOptions
{
    ScriptPath = "plugin.py",
    SdkDirectory = sdkDir,
    Environment = new Dictionary<string, string?>
    {
        ["MY_PLUGIN_MODE"] = "strict",
        ["SECRET_API_KEY"] = null, // 子プロセスへ渡さない。
    },
};
```

ホストは `<ENV_PREFIX>_PIPE` と `<ENV_PREFIX>_TOKEN` を自動注入するため、通常のプラグイン実行で手動設定する必要はありません。

## 3. CPython の探索順序を診断する

`VivariumScriptOptions.PythonExecutable` を省略した場合、ホストは [`VivariumPython.Resolve`](../reference/csharp-python-and-bundler.md#vivariumpython) で次の順に CPython を探します。

1. `Explicit`: `preferredPath` / `PythonExecutable` の明示指定パス
2. `Bundled`: `appBaseDirectory`（既定 `AppContext.BaseDirectory`）配下の `python/` ディレクトリ
3. `Venv`: `VIRTUAL_ENV` 環境変数の仮想環境（`Scripts\python.exe` または `bin/python`）
4. `Path`: `PATH` 上の `python.exe` / `python3.exe`（POSIX は `python3` / `python`）。Windows Store の `\Microsoft\WindowsApps` スタブは自動スキップします。

起動前チェックで例外を出さずに確認したい場合は `TryResolve` を使います。

```csharp compile
using System;
using VivariumSharp;

namespace ScriptGuide;

internal static class PythonDiagnostics
{
    public static bool LogResolvedPython(string? appBaseDir = null)
    {
        if (VivariumPython.TryResolve(out VivariumPythonResolution? res, appBaseDirectory: appBaseDir)
            && res is not null)
        {
            Console.WriteLine($"Python found: source={res.Source}, path={res.ExecutablePath}");
            return true;
        }
        Console.Error.WriteLine("利用可能な CPython が見つかりません。");
        return false;
    }
}
```

## 4. `ExportPythonSdk` は起動時に 1 回だけ出力する

スクリプトを実行するたびに `ExportPythonSdk` を呼んで一時フォルダを作り直す必要はありません。ホスト起動時に固定の SDK ディレクトリ（例: `Path.Combine(AppContext.BaseDirectory, "sdk")`）へ 1 回出力し、全スクリプトの `SdkDirectory` に同じパスを渡してください。

## 関連ページ

- [ポータブル CPython を同梱・配布する](bundle-portable-python.md)
- [UI スレッドへ安全にマーシャリングする](marshal-ui-thread.md)
