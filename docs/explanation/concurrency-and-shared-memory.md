---
sidebar_label: 並行実行と共有メモリ所有権
sidebar_position: 3
---

# 並行実行ゲートと共有メモリ所有権モデル

## FIFO チケット方式の Read/Write ゲート

`AsyncExecutionGate` は、クライアントからパイプライン送信されたリクエスト群の順序逆転を防ぐため、フレーム受信ループ上で同期的にゲートチケットを FIFO キューへ登録します。

- **通常時**: `[VivariumQuery]`（読み取り）は並列実行し、`[VivariumCommand]`（書き込み）は排他実行します。
- **対話型トランザクション中**: 所有セッション以外の全リクエストをブロックし、所有セッション内のコマンドとクエリを到着順に単一排他で実行します。
- **切断・アイドルタイムアウト時**: 所有セッションが切断されるか `InteractiveTransactionTimeout` を超過すると、自動的にロールバックを実行してゲートを解放します。

## 単一 FIFO 送信チャネルと滞留対策

各セッションの送信ループ（`ClientSession`）は、RPC 応答・`$/progress`・`rpc.event` を単一 FIFO チャネルから送出します。これにより `$/progress` が直後の RPC 応答に追い越される競合を防ぎます。一方、通知件数は `MaxBufferedNotificationsPerSession` を上限に非ブロッキングでドロップするため、読み取りを停止したクライアントが存在しても他セッションへのイベント配信が滞りません。

## 1 リース = 1 OS マッピングと参照カウント

共有メモリはセッション間の不要なメモリ露出を防ぐため、1 リースごとに独立した OS マッピング（Windows は `Local\vivarium-<hex>`、POSIX は `0600` ファイル）を作成します。

- ホストのリーステーブルが基本参照 `1` を保持します。
- ホスト側で `SharedBlob` / `SharedTensor<T>` をピン留めするたびに参照カウントを `+1` し、`Dispose()` で `-1` します。
- Python 側が先に `rpc.shm.release` を呼ぶか切断しても、C# 側の `SharedTensor<T>` が破棄されるまで OS マッピングは解放されないため、Use-After-Free は発生しません。
- `0` バイトリースは OS `MemoryMappedFile` が拒否するため仮想エントリとして管理し、`MaxLeasesPerSession`（既定 `1024`）のクォータ対象に含めます。
