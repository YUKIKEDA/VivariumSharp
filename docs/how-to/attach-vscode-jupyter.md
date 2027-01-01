---
sidebar_label: VS Code / Jupyter から接続する
sidebar_position: 6
---

# 稼働中のアプリへ VS Code / Jupyter から接続する

実行中の C# アプリケーションを止めずに、VS Code の Python 拡張機能や Jupyter Notebook から環境変数なしで接続し、対話的にデバッグや自動化を行います。

## 前提知識

- [Python ゲスト SDK リファレンス](../reference/python-guest-sdk.md)
- [セッションディスカバリ JSON 仕様](../reference/type-mapping-and-wire-protocol.md#セッションディスカバリ-json-形式)

## 1. ホストでセッションディスカバリを有効化する

[`VivariumHostOptions.EnableSessionDiscovery`](../reference/csharp-host-and-context.md#vivariumhostoptions) を `true` に設定し、識別しやすい `WindowTitle` を指定します。外部接続の安全性を高めるため、同時接続数・対話型トランザクションタイムアウト・切断コールバックもあわせて設定します。

```csharp compile
using System;
using VivariumSharp;

namespace DiscoveryGuide;

internal static class HostConfig
{
    public static VivariumHostOptions CreateDiscoveryOptions(string windowTitle) => new()
    {
        WindowTitle = windowTitle,
        EnableSessionDiscovery = true,
        MaxConcurrentSessions = 8,
        InteractiveTransactionTimeout = TimeSpan.FromSeconds(30),
        OnSessionClosed = static sessionId =>
            Console.WriteLine($"External session closed: {sessionId}"),
    };
}
```

ホストを起動すると、次のディレクトリへ所有者のみアクセス可能な JSON ファイル（POSIX ではディレクトリ `0700`・ファイル `0600`）がアトミックに書き出されます。

| OS | 既定のディスカバリディレクトリ |
| --- | --- |
| Windows | `%LOCALAPPDATA%\Vivarium\sessions\<AppFolder>\` |
| Linux | `$XDG_RUNTIME_DIR/vivarium/sessions/<AppFolder>/`（未設定時は `/tmp/vivarium-<user>/sessions/<AppFolder>/`） |
| macOS | `$XDG_RUNTIME_DIR/vivarium/sessions/<AppFolder>/`（未設定時は `$TMPDIR/vivarium-<user>/sessions/<AppFolder>/`） |

`StopAsync()` または `DisposeAsync()` でホストを正常終了すると、この JSON ファイルは自動削除されます。ホストが異常終了してファイルが残っていても、Python 側の `discover_sessions()` が PID の生存確認と起動時刻照合（Windows / Linux）を行い、死んだホストのファイルを自動で除外します。

## 2. 複数ウィンドウの一覧取得と絞り込み接続

```python
import vivarium_studio

# 稼働中の全ウィンドウを確認する
for info in vivarium_studio.discover_sessions():
    print(f"pid={info['pid']} title={info.get('windowTitle')} endpoint={info['endpoint']}")

# ウィンドウタイトル部分一致で接続する
with vivarium_studio.connect(window_title="Project A") as app:
    print(app.ping())

# PID 指定で接続する
with vivarium_studio.connect(pid=12345) as app:
    print(app.canvas.list_items())
```

明示的なテスト環境などカスタム保存先を使う場合は、ホスト側の `SessionDiscoveryBaseDir` と Python 側の `session_base_dir=`（または `<ENV_PREFIX>_SESSION_DIR` 環境変数）を同じパスに揃えます（POSIX 環境ではマルチユーザー衝突を防ぐため `<base>/vivarium-<user>/sessions/<AppFolder>/` 配下へ自動分離されます）。

## 3. Jupyter Notebook / IPython から接続する

Jupyter Notebook セルでは既に `asyncio` イベントループが動作しています。`connect_async()` を使うと、トップレベル `await` でイベントループをブロックせずに呼び出せます。

```python
import vivarium_studio

async with await vivarium_studio.connect_async(window_title="Project A") as app:
    items = await app.canvas.list_items()
    print(f"items: {len(items)}")
```

## 4. VS Code（Pylance / Pyright）と `ty` で型補完を有効にする

`ExportPythonSdk(sdkDir)` はパッケージ内に PEP 561 の `py.typed` マーカーと完全な型ヒント・docstring を出力します。ワークスペースの `.vscode/settings.json` へ `sdkDir` を追加すると、メソッド名・引数名・`StrEnum`・`@dataclass`・例外型の補完がそのまま有効になります。

```json
{
  "python.analysis.extraPaths": ["./sdk"]
}
```

コマンドラインで `ty` による型検査を行う場合は、`--extra-search-path` に同じディレクトリを指定します。

```bash
ty check --extra-search-path ./sdk ./plugins
```

## 関連ページ

- [WPF デスクトップアプリに組み込む](../tutorials/wpf-desktop-plugin.md)
- [アウトオブプロセス分離とセキュリティ境界](../explanation/out-of-process-architecture.md)
