---
sidebar_label: トランザクションとロールバック
sidebar_position: 3
---

# トランザクションと自動ロールバックを実装する

複数の変更操作を 1 回の Undo 単位やアトミックな変更としてまとめるには、契約クラスに `IVivariumTransactionHandler` を実装します。

## ホスト側の実装

`CreateHost()` は契約自身が `IVivariumTransactionHandler` を実装している場合、自動的にトランザクションハンドラとして登録します。

```csharp compile
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace TxGuide;

[VivariumContract("editor")]
public sealed partial class EditorContract : IVivariumTransactionHandler
{
    private List<string> _items = [];
    private List<string>? _snapshot;

    [VivariumCommand("item.add")]
    public void Add(string name) => _items.Add(name);

    [VivariumQuery("item.list")]
    public List<string> List() => [.. _items];

    public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken)
    {
        _snapshot = [.. _items];
        return Task.CompletedTask;
    }

    public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
    {
        _snapshot = null;
        return Task.CompletedTask;
    }

    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
    {
        if (_snapshot is not null)
        {
            _items = _snapshot;
            _snapshot = null;
        }
        return Task.CompletedTask;
    }
}
```

## Python 側での 2 つのトランザクションモード

```python
import editor

with editor.connect() as app:
    # 1. バッチトランザクション（通信 1 回で一括コミット。クエリは不可）
    with app.transaction("Batch Add"):
        app.item.add(name="A")
        app.item.add(name="B")

    # 2. 対話型トランザクション（途中でクエリ可能。切断・タイムアウト時は自動ロールバック）
    with app.transaction("Interactive Add", interactive=True):
        app.item.add(name="C")
        assert "C" in app.item.list()
```

アイドルタイムアウトで自動ロールバックさせたい場合は、`VivariumHostOptions.InteractiveTransactionTimeout` を設定してください。
