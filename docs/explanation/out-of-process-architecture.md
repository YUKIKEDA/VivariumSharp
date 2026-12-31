---
sidebar_label: アウトオブプロセス分離の設計
sidebar_position: 1
---

# アウトオブプロセス分離と Pure C# 設計

VivariumSharp は `libpython` をプロセス内へリンクせず、OS の IPC と共有メモリによる別プロセス分離、および `.NET 10` 標準ライブラリのみの単一 C# 実装を選択しています。このページでは、採用した設計の理由と代替案とのトレードオフを説明します。

## なぜインプロセス埋め込み（`libpython`）を避けるのか

Python.NET などのインプロセス埋め込みは、単純な関数呼び出しで開始できる一方、デスクトップアプリや長期稼働サービスでは次の 5 つの制約に直面します。

| 観点 | インプロセス埋め込み (`libpython`) | VivariumSharp（アウトオブプロセス IPC） |
| --- | --- | --- |
| 障害隔離 | C 拡張の `SIGSEGV` / `abort()` でホスト全体が落ちる | Python プロセスのみが終了し、ホスト状態と未保存データは保護される |
| GIL と UI スレッド | Python 呼び出し中や C 拡張が UI スレッドと競合し得る | ホストの UI スレッド・スレッドプールは Python 実行と完全に独立する |
| Python ABI 結合 | ホストのバイナリと Python マイナーバージョンが固定される | 同梱 CPython `3.14` / `3.15` や外部 venv / Jupyter を自由に選択できる |
| 外部ツール連携 | 実行中アプリへ外部エディタからアタッチしにくい | 認証付き IPC へ VS Code / Jupyter からライブ接続できる |
| NativeAOT 互換性 | 動的ローディングやリフレクションが AOT / Trimming と衝突する | リフレクションゼロ・P/Invoke ゼロで `PublishAot=true` がそのまま通る |

## なぜ多言語共通 C99 FFI ではなく Pure C# 単一実装なのか

Rust などで共通コアを実装し C99 FFI で多言語へ配る設計は、複数ホスト言語を同時に保守する場合に有効です。一方で `.NET` ホストから見た場合、次のコストが発生します。

- OS・アーキテクチャごとのネイティブバイナリ（`.dll` / `.so` / `.dylib`）のビルド・署名・NuGet `runtimes/<rid>/` 同梱が必要になる。
- FFI 境界を跨ぐたびに UTF-8 JSON バイト列のコピーやハンドル管理・エラー文字列 TLS 読み取りが必要になる。
- C# の `Span<T>`、`Memory<T>`、`IProgress<T>`、`CancellationToken`、`TaskScheduler` との統合が間接化する。

VivariumSharp は `.NET` 専用と割り切り、標準ライブラリのみで全機能を実現しています。

| 責務 | 使用する `.NET 10` 標準 API |
| --- | --- |
| IPC 通信 | `NamedPipeServerStream`（`PipeOptions.CurrentUserOnly`）、`Socket(AddressFamily.Unix, ...)` |
| 共有メモリ | `MemoryMappedFile`、`MemoryManager<T>` |
| ポータブル CPython バンドラ | `HttpClient`、`SHA256`、`ZipArchive`、`GZipStream`、`TarReader` |
| JSON シリアライズ | Roslyn Source Generator が生成する `Utf8JsonReader` / `Utf8JsonWriter` |
| 認証・乱数 | `RandomNumberGenerator.GetHexString`、`CryptographicOperations.FixedTimeEquals` |

これにより、ネイティブバイナリを含まない `AnyCPU` の NuGet パッケージ 1 本で Windows / Linux / macOS と NativeAOT のすべてに対応します。

## 接続から終了までのライフサイクル

```mermaid
sequenceDiagram
  participant Host as "C# ホスト (VivariumHost)"
  participant OS as "IPC / SessionDiscovery"
  participant Py as "Python ゲスト (RpcConnection)"

  Host->>OS: リスナー起動 (CurrentUserOnly / 0700+0600)
  Host->>OS: セッション JSON 書出 (任意 / アトミック rename)
  Host->>Py: 子プロセス起動 (PIPE / TOKEN 環境変数注入)
  Py->>OS: Named Pipe または Unix Domain Socket 接続
  Py->>Host: rpc.handshake (token, protocolVersion)
  Host->>Host: FixedTimeEquals で定数時間検証
  Host-->>Py: handshake result (hostPid, instanceId)
  Py->>Host: RPC 要求 (command / query / tx / shm)
  Host-->>Py: $/progress と RPC 応答 (単一 FIFO チャネル)
  Host-->>Py: rpc.event (非ブロッキング配信)
  Py->>Host: 切断または終了
  Host->>Host: 所有 Tx ロールバック + 所有 SHM リース解放
```

## OS レベルのセキュリティ境界

ローカル IPC であっても、同一マシン上の別ユーザーや不正プロセスからの接続を防ぐため、次の多層防御を標準で適用します。

1. **OS アクセス制御**: Windows の Named Pipe は `PipeOptions.CurrentUserOnly` で作成します。POSIX の Unix Domain Socket とセッション JSON は、親ディレクトリを `0700`、ファイルとソケットを `0600` に制限します。
2. **256-bit 認証と定数時間比較**: 未指定時は暗号学的に安全な 256-bit 乱数トークン（64 文字 hex）を発行します。`TryHandleHandshake` は `CryptographicOperations.FixedTimeEquals` で検証し、タイミングサイドチャネルを防ぎます。
3. **初回フレーム強制とハンドシェイクタイムアウト**: 認証完了前に他の RPC を受け付けると `-32001`（`Unauthorized`）を返し、送信キューをフラッシュしてからソケットを閉じます。未認証のまま放置された接続は `HandshakeTimeout`（既定 15 秒）で自動切断します。
4. **クラッシュ残骸ファイルの排除**: セッション JSON には `pid` とプロセス起動時刻（Windows FileTime / Linux `/proc/self/stat`）を記録します。`discover_sessions()` は PID の再利用を検知し、古いファイルを接続候補から除外します。

## トレードオフが顕著になるケース

1 マイクロ秒未満の極小関数を毎秒数百万回呼ぶ用途では、プロセス間 IPC のオーバーヘッドが不利になります。VivariumSharp は、**粗粒度の RPC（コマンド・クエリ・トランザクション）と大容量データのゼロコピー共有メモリ受け渡し**を組み合わせる用途を前提としています。

## 関連ページ

- [ゼロリフレクション Source Generator の設計](zero-reflection-source-generator.md)
- [並行実行ゲートと共有メモリ所有権モデル](concurrency-and-shared-memory.md)
- [稼働中のアプリへ VS Code / Jupyter から接続する](../how-to/attach-vscode-jupyter.md)
