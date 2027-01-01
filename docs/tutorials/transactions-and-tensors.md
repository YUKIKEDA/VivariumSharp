---
sidebar_label: トランザクションとテンソル
sidebar_position: 2
---

# トランザクション・進捗キャンセル・ゼロコピー共有メモリを追加する

このチュートリアルでは、[最初の Python プラグインをゼロから動かす](getting-started.md) で作成したコンソールアプリを拡張し、次の 4 機能を一つの実行可能サンプルに統合します。

1. `IVivariumTransactionHandler` によるスナップショットベースの自動ロールバック
2. `IProgress<VivariumProgress>` による進捗通知
3. `CancellationToken` と `timeout` による協調キャンセル
4. `SharedTensor<float>` を使ったゼロコピー共有メモリ配列のインプレース更新

## 前提条件

- [最初の Python プラグインをゼロから動かす](getting-started.md) を完了し、`dotnet run -c Release` が動作する状態であること。

## 1. 契約クラスにトランザクション・進捗・テンソルを追加する

`Program.cs` を次のコードに置き換えます。設計のポイントを 3 つ先に確認します。

- `WorkspaceContract` に `IVivariumTransactionHandler` を実装すると、`CreateHost()` が自動的にトランザクションハンドラとして登録します。
- `IProgress<VivariumProgress>`、`CancellationToken`、`VivariumRequestContext` は、ワイヤ JSON 引数から自動的に除外されてメソッド呼び出し時に注入されます。
- `ctx.AllocTensor<float>([count])` は、型引数 `float` から DLPack `dtype`（`"f32"`）を自動導出し、呼び出し元セッションが所有する共有メモリ領域を確保します。
- `workflow.py` の `(b)` で実験的（Experimental / Opt-in）な `interactive=True` トランザクションを試すため、`VivariumHostOptions` に `AllowInteractiveTransactions = true` を指定します。

```csharp compile
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace TxTensorTutorial;

/// <summary>状態変更・進捗タスク・ゼロコピーテンソルを束ねた契約。</summary>
[VivariumContract("workspace")]
public sealed partial class WorkspaceContract : IVivariumTransactionHandler
{
    private readonly object _gate = new();
    private List<string> _items = [];
    private List<string>? _snapshot;

    [VivariumCommand("item.add")]
    public void AddItem(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new VivariumRpcException(
                VivariumErrorCodes.ValidationError,
                "name は空にできません。");
        }
        lock (_gate)
        {
            _items.Add(name);
        }
    }

    [VivariumQuery("item.list")]
    public List<string> ListItems()
    {
        lock (_gate)
        {
            return [.. _items];
        }
    }

    [VivariumQuery("job.run")]
    public async Task<int> RunJobAsync(
        int steps,
        int delayMs,
        IProgress<VivariumProgress> progress,
        CancellationToken cancellationToken)
    {
        for (int i = 1; i <= steps; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            progress.Report(new VivariumProgress((double)i / steps, $"step {i}/{steps}"));
        }
        return steps;
    }

    [VivariumCommand("tensor.alloc_f32")]
    public TensorRef AllocFloatTensor(VivariumRequestContext ctx, long count, float fill)
    {
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([count], clientReadOnly: false);
        tensor.AsSpan().Fill(fill);
        return tensor.Descriptor;
    }

    [VivariumQuery("tensor.sum_f32")]
    public double SumFloatTensor(VivariumRequestContext ctx, TensorRef tensor)
    {
        using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
        double total = 0.0;
        foreach (float value in view.AsReadOnlySpan())
        {
            total += value;
        }
        return total;
    }

    public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _snapshot = [.. _items];
        }
        return Task.CompletedTask;
    }

    public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _snapshot = null;
        }
        return Task.CompletedTask;
    }

    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_snapshot is not null)
            {
                _items = _snapshot;
                _snapshot = null;
            }
        }
        return Task.CompletedTask;
    }
}

internal static class Program
{
    public static async Task<int> Main()
    {
        string sdkDir = Path.Combine(AppContext.BaseDirectory, "sdk");
        string scriptPath = Path.Combine(AppContext.BaseDirectory, "workflow.py");

        Directory.CreateDirectory(sdkDir);
        WorkspaceContract.ExportPythonSdk(sdkDir);

        var contract = new WorkspaceContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
        {
            WindowTitle = "Workspace Tutorial",
            AllowInteractiveTransactions = true,
            InteractiveTransactionTimeout = TimeSpan.FromSeconds(15),
        });
        host.Start();

        VivariumScriptResult result = await host.RunScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = scriptPath,
            SdkDirectory = sdkDir,
            Timeout = TimeSpan.FromSeconds(30),
            OnOutput = static line =>
            {
                if (line.IsStderr) Console.Error.WriteLine(line.Line);
                else Console.WriteLine(line.Line);
            },
        }).ConfigureAwait(false);

        return result.ExitCode;
    }
}
```

`.csproj` の `<None Update="workflow.py" CopyToOutputDirectory="PreserveNewest" />` も追加してください。

## 2. 4 機能を順に検証する `workflow.py` を書く

プロジェクト直下に `workflow.py` を作成します。

```python
import concurrent.futures

import workspace

with workspace.connect() as app:
    # (a) バッチトランザクション成功
    with app.transaction("Batch Add"):
        app.item.add(name="A")
        app.item.add(name="B")
    print("after batch ok:", app.item.list())

    # (a') バッチトランザクション途中失敗 -> 自動ロールバック
    try:
        with app.transaction("Batch Fail"):
            app.item.add(name="WillRollback")
            app.item.add(name="   ")
    except workspace.VivariumTransactionError as exc:
        print("batch rolled back:", exc.code)
    print("after batch fail:", app.item.list())

    # (b) 対話型トランザクション（途中でクエリ可能）
    with app.transaction("Interactive Add", interactive=True):
        app.item.add(name="C")
        inside = app.item.list()
        print("inside interactive tx:", inside)
        assert "C" in inside

    # (c) 進捗通知の受信と、timeout による協調キャンセル
    progress_log: list[str] = []
    done = app.job.run(
        steps=3,
        delay_ms=10,
        on_progress=lambda p, msg: progress_log.append(f"{p:.2f}:{msg}"),
    )
    print("job done:", done, progress_log)

    try:
        app.job.run(steps=100, delay_ms=20, timeout=0.05)
    except concurrent.futures.TimeoutError:
        print("job cancelled by timeout")

    # (d) ゼロコピー共有メモリ（memoryview で直接書き換えてフラッシュ）
    ref = app.tensor.alloc_f32(count=8, fill=2.5)
    before_sum = app.tensor.sum_f32(tensor=ref)
    with app.open_tensor(ref) as view:
        mv = view.as_memoryview()
        mv[0] = 10.5
        del mv
        view.flush()
        after_sum = app.tensor.sum_f32(tensor=ref)
    print(f"tensor sum: {before_sum:.1f} -> {after_sum:.1f}")
```

## 3. 実行して出力を確認する

```bash
dotnet run -c Release
```

次のような出力が表示されれば、4 機能すべてが動作しています。

```text
after batch ok: ['A', 'B']
batch rolled back: -32004
after batch fail: ['A', 'B']
inside interactive tx: ['A', 'B', 'C']
job done: 3 ['0.33:step 1/3', '0.67:step 2/3', '1.00:step 3/3']
job cancelled by timeout
tensor sum: 20.0 -> 28.0
```

確認するポイントは 3 点です。

- バッチ失敗後に `WillRollback` が残っていないこと（`after batch fail: ['A', 'B']`）。
- 最後の進捗通知 `1.00:step 3/3` が戻り値より前に到達していること（単一 FIFO 送信チャネルによる順序保証）。
- `mv[0] = 10.5` の書き換えが JSON 再送信なしでホスト側の `tensor.sum_f32` に反映されていること（`20.0 -> 28.0`）。

## 次のステップ

- 対話型トランザクションで WPF の Undo/Redo を構築するには [WPF デスクトップアプリに組み込む](wpf-desktop-plugin.md) を参照してください。
- NumPy や PyTorch（DLPack）と組み合わせるレシピは [ゼロコピーテンソルとバイナリを送受信する](../how-to/zero-copy-tensors.md) を参照してください。
- 並行実行ゲートや単一 FIFO 送信チャネルの内部設計は [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md) を参照してください。
