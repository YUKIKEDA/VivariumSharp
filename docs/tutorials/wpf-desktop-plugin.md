---
sidebar_label: WPF デスクトップアプリに組み込む
sidebar_position: 2
---

# WPF デスクトップアプリに組み込む

このチュートリアルでは、リポジトリ同梱の `samples/VivariumSharp.WpfSample` を通じて、UI スレッド同期・Undo/Redo トランザクション・ゼロコピーヒートマップ・外部セッション接続を動かします。

## 1. ヘッドレススモークテストを実行する

次のコマンドで WPF サンプルをビルドし、3 つの Python プラグインを自動実行します。

```bash
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release -- --headless-smoke
```

次の出力が表示されれば、UI スレッド同期・ヒートマップ・外部アタッチ・Undo/Redo がすべて正常に動作しています。

```text
WPF_HEADLESS_SMOKE_OK items=13 heatmap=64x64
```

## 2. GUI を起動して操作する

```bash
dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release
```

1. **スパイラル配置を実行** をクリックすると、単一トランザクションで 12 個の図形が追加されます。
2. **ゼロコピーヒートマップ** をクリックすると、Python が OS 共有メモリへ書き込んだ 64×64 画像がキャンバスに反映されます。
3. **Undo** / **Redo** でトランザクション単位に状態が戻ります。

## 3. UI スレッドマーシャリングの要点

`StudioContract` は `CaptureUiSynchronizationContext()` で作成した `VivariumHostOptions` を `CreateHost` に渡します。詳しいレシピは [UI スレッドへ安全にマーシャリングする](../how-to/marshal-ui-thread.md) を参照してください。
