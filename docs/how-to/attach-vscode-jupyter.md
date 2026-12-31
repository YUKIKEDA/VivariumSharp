---
sidebar_label: VS Code / Jupyter から接続する
sidebar_position: 5
---

# 稼働中のアプリへ VS Code / Jupyter から接続する

ホストアプリで `EnableSessionDiscovery = true` を設定すると、起動時にセッションメタデータ JSON がユーザー専用ディレクトリに書き出され、外部ツールから環境変数なしで接続できます。

## ホスト側の設定

```csharp
VivariumHostOptions options = new VivariumHostOptions
{
    WindowTitle = "Analysis Studio - Project A",
    EnableSessionDiscovery = true,
};
await using VivariumHost host = contract.CreateHost(options);
host.Start();
```

## VS Code / Jupyter からの接続

```python
import vivarium_studio

# 稼働中ウィンドウ一覧を確認
for info in vivarium_studio.discover_sessions():
    print(info["pid"], info.get("windowTitle"), info["endpoint"])

# 最初の稼働中インスタンス、またはウィンドウタイトルで絞り込んで接続
with vivarium_studio.connect(window_title="Project A") as app:
    print(app.ping())
```

ホストを終了（`StopAsync` / `DisposeAsync`）すると、セッション JSON ファイルは自動的に削除されます。また Python 側の `discover_sessions()` は PID の生存確認と起動時刻の照合を行い、クラッシュ後に残った古いファイルを除外します。
