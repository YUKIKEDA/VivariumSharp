---
sidebar_label: トランザクションとロールバック
sidebar_position: 3
---

# トランザクションと自動ロールバックを実装する

複数の RPC コマンドを 1 つのアトミックな変更または Undo 1 回分にまとめ、失敗・タイムアウト・クラッシュ時に元の状態へ自動ロールバックします。

## 前提知識

- [Host・Options・Context・Transaction リファレンス](../reference/csharp-host-and-context.md)
- [並行実行ゲートと共有メモリ所有権モデル](../explanation/concurrency-and-shared-memory.md)

## バッチと対話型の選び方

Python の `app.transaction(label, interactive=...)` は 2 つのモードを持ちます。

| 比較項目 | バッチ (`interactive=False`, 既定・安定版) | 対話型 (`interactive=True`, **Experimental / Opt-in**) |
| --- | --- | --- |
| 有効化条件 | 常に有効 | ホスト側で `AllowInteractiveTransactions = true` が必要（既定 `false`） |
| IPC 往復回数 | `with` 終了時に `rpc.batch_transaction` 1 回 | `rpc.tx.begin` + 各コマンド/クエリ + `commit`/`rollback` |
| 途中の `[VivariumQuery]` 呼び出し | 不可（`VivariumTransactionError` `-32004`） | 可（同一セッションの直列排他で実行） |
| 途中のコマンド戻り値 | キューに記録するため常に `None` | 実戻り値を即時に受け取れる |
| 他セッションへの影響 | 実行中のみ書き込みゲートを専有 | `begin` から終了まで他セッションの全要求をブロック |
| 適する用途 | 確定済みコマンド列の一括適用 | 途中結果を読みながら分岐するレイアウト・Undo/Redo |

:::warning Experimental（実験的・Opt-in 機能）について
対話型トランザクション（`interactive=True`）はプロセス境界を越えてホストの排他ロックを保持するため、原則として安定版のバッチトランザクション（`interactive=False`）を優先してください。ホスト採番 ID や途中計算結果の参照が不可欠な CAD・3D・ノードグラフ等の用途でのみ `VivariumHostOptions.AllowInteractiveTransactions = true` を設定して有効化します（将来のマイナーバージョンで細部の挙動を調整する可能性があります）。

有効化する場合は次の 3 点を守ってください。

1. `with` / `async with` スコープ内で外部 HTTP 通信や `time.sleep` などの長時間待機を行わない。
2. イベントリスナー（`add_event_listener`）内からトランザクション外の同期 RPC を呼ばない（`VivariumTransactionError` `-32004` になります）。
3. 既定 `30` 秒の `InteractiveTransactionTimeout` やクライアント切断による自動ロールバック前提で処理を設計する。
:::

## ホスト側で `IVivariumTransactionHandler` を実装する

契約クラスに [`IVivariumTransactionHandler`](../reference/csharp-host-and-context.md#ivivariumtransactionhandler) を実装すると、`CreateHost()` が自動的に登録します。別オブジェクトに実装したい場合は `contract.CreateHost(options, myTxHandler)` の第 2 引数へ渡します。

次の例は、トランザクション内外で `ctx.TxId` を使い分け、単発コマンドでもバッチでも対話型でも同じ Undo/Redo スタックへ 1 単位として積む実装です。

```csharp compile
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace TxGuide;

[VivariumContract("editor")]
public sealed partial class EditorContract : IVivariumTransactionHandler
{
    private readonly object _gate = new();
    private List<string> _items = [];
    private readonly Stack<List<string>> _undo = new();
    private readonly Stack<List<string>> _redo = new();
    private (ulong TxId, List<string> Before)? _activeTx;

    [VivariumCommand("item.add")]
    public void Add(VivariumRequestContext ctx, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new VivariumRpcException(VivariumErrorCodes.ValidationError, "name は空にできません。");
        }

        lock (_gate)
        {
            // トランザクション外（TxId == 0）の単発呼び出しも 1 回の Undo として積む。
            if (ctx.TxId == 0)
            {
                _undo.Push([.. _items]);
                _redo.Clear();
            }
            _items.Add(name);
        }
    }

    [VivariumQuery("item.list")]
    public List<string> List()
    {
        lock (_gate)
        {
            return [.. _items];
        }
    }

    [VivariumCommand("editor.undo")]
    public bool Undo()
    {
        lock (_gate)
        {
            if (_undo.Count == 0) return false;
            _redo.Push([.. _items]);
            _items = _undo.Pop();
            return true;
        }
    }

    [VivariumCommand("editor.redo")]
    public bool Redo()
    {
        lock (_gate)
        {
            if (_redo.Count == 0) return false;
            _undo.Push([.. _items]);
            _items = _redo.Pop();
            return true;
        }
    }

    public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _activeTx = (txId, [.. _items]);
        }
        return Task.CompletedTask;
    }

    public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_activeTx is { } tx && tx.TxId == txId)
            {
                _undo.Push(tx.Before);
                _redo.Clear();
                _activeTx = null;
            }
        }
        return Task.CompletedTask;
    }

    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_activeTx is { } tx && tx.TxId == txId)
            {
                _items = tx.Before;
                _activeTx = null;
            }
        }
        return Task.CompletedTask;
    }
}
```

## Python 側での呼び出し例

```python
import editor

with editor.connect() as app:
    # 1. バッチトランザクション（失敗時はホストが全操作をロールバックする）
    with app.transaction("Batch Add"):
        app.item.add(name="A")
        app.item.add(name="B")

    # 2. 対話型トランザクション（途中クエリと条件分岐ができる）
    with app.transaction("Interactive Add", interactive=True):
        app.item.add(name="C")
        items = app.item.list()
        if "C" in items:
            app.item.add(name="D")

    # 2 つ目のトランザクション全体が 1 回の Undo で取り消される
    assert app.editor.undo() is True
    assert app.item.list() == ["A", "B"]
```

## 4 つの異常系とロールバック保証

| 異常系 | 挙動 |
| --- | --- |
| Python `with` ブロック内で例外発生 | バッチ時は送信せずに破棄する。対話型時は `rpc.tx.rollback` を送り、ホストが `RollbackAsync` を呼ぶ。 |
| ホストのコマンドハンドラが例外送出 | バッチ時は途中までのコマンドを即中断し `RollbackAsync` を呼んで `-32004` を返す。対話型時は呼び出し元の `with` 終了時にロールバックする。 |
| `InteractiveTransactionTimeout` 超過 | ホストの監視タイマーが `bypassInteractiveTxWait` チケットでゲートに入り、`RollbackAsync` を強制実行してゲートを解放する。 |
| Python プロセスの強制終了（`os._exit` / `SIGKILL`）・切断 | ホストの `CleanupSessionAsync` が切断を検知し、所有トランザクションを自動ロールバックしてゲートと共有メモリを解放する。 |

対話型トランザクションを公開するアプリでは、`AllowInteractiveTransactions = true` を明示指定したうえで、Python 側のハングで他セッションが永久待機しないよう `InteractiveTransactionTimeout`（既定 `30` 秒、`TimeSpan.Zero` による無制限化は非推奨）を維持または適切に短縮してください。
