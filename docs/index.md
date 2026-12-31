---
slug: /
sidebar_label: はじめに
sidebar_position: 1
---

# VivariumSharp ドキュメント

VivariumSharp は、Pure C#（`net10.0`、NativeAOT 対応、P/Invoke ゼロ、サードパーティ NuGet 依存ゼロ）のアプリケーションに、別プロセス分離された型安全 Python プラグイン実行基盤・ゼロコピー共有メモリ（DLPack）・外部 VS Code / Jupyter 接続を組み込むライブラリです。

## 解決する問題

C# アプリケーションへ Python をインプロセス埋め込み（`libpython` リンク）すると、次の 5 つの問題が発生します。

1. **GIL と UI スレッドの競合**: Python のネイティブコードや C 拡張がスレッドを占有し、WPF や WinUI の UI 応答性が低下します。
2. **障害波及**: C 拡張のセグメンテーション違反や `abort()` がホストアプリケーション全体を即終了させます。
3. **Python バージョン固定**: アプリ本体と `libpython` の ABI が結合し、利用者の仮想環境や別バージョン Python を選べません。
4. **大容量データのコピー負荷**: 画像や数値配列を JSON へ Base64 エンコードすると、メモリ消費とシリアライズ時間が増大します。
5. **NativeAOT 非互換**: リフレクションベースの JSON 変換や動的シンボル解決は `PublishAot=true` と Trimming で警告や実行時欠落を起こします。

VivariumSharp は、OS 標準の IPC と共有メモリで Python を別プロセスに分離し、Roslyn Source Generator がビルド時にリフレクションゼロの C# コーデックと依存ゼロ Python ゲスト SDK を同時生成することで、これら 5 つを解決します。

## 動作要件と OS 別バックエンド

| 項目 | Windows | Linux | macOS |
| --- | --- | --- | --- |
| ホストランタイム | `.NET 10.0`（JIT / NativeAOT） | `.NET 10.0`（JIT / NativeAOT） | `.NET 10.0`（JIT / NativeAOT） |
| ゲスト Python | CPython 3.11+ | CPython 3.11+ | CPython 3.11+ |
| 同梱バンドラ対応バージョン | CPython `3.14.11` / `3.15.3` | CPython `3.14.11` / `3.15.3` | CPython `3.14.11` / `3.15.3` |
| 同梱バンドラ対応 RID | `win-x64` / `win-arm64`（`embed`, `standalone`） | `linux-x64` / `linux-arm64`（`standalone`） | `osx-x64` / `osx-arm64`（`standalone`） |
| IPC トランスポート | Named Pipe（`PipeOptions.CurrentUserOnly`） | Unix Domain Socket（親 `0700` / ソケット `0600`） | Unix Domain Socket（親 `0700` / ソケット `0600`） |
| 共有メモリバックエンド | 名前付きページファイル（`Local\vivarium-<hex>`） | `0600` ファイルバックド `mmap` | `0600` ファイルバックド `mmap` |
| Python ゲスト依存 | 標準ライブラリのみ（NumPy / PyTorch は任意） | 標準ライブラリのみ（NumPy / PyTorch は任意） | 標準ライブラリのみ（NumPy / PyTorch は任意） |

## インストール

NuGet パッケージを追加します。`VivariumSharp.Generator`（Roslyn Incremental Source Generator）はアナライザとして自動的に同梱されます。

```bash
dotnet add package VivariumSharp --version 0.1.0
```

## ビルド時生成と実行時アーキテクチャ

```mermaid
flowchart LR
  subgraph Host["C# ホスト (.NET 10 / NativeAOT)"]
    Contract["VivariumContract partial class"]
    Gen["VivariumSharp.Generator"]
    Runtime["VivariumHost"]
    Contract --> Gen
    Gen --> Runtime
  end

  subgraph Boundary["OS IPC と共有メモリ境界"]
    Pipe["Named Pipe / Unix Domain Socket (JSON-RPC 2.0)"]
    Shm["MemoryMappedFile (1 リース = 1 マッピング)"]
  end

  subgraph Guest["Python 3.11+ (内蔵 / VS Code / Jupyter)"]
    Sdk["自動生成 Python SDK (標準ライブラリのみ)"]
    View["memoryview / NumPy / DLPack"]
    Sdk --> View
  end

  Runtime <--> Pipe
  Pipe <--> Sdk
  Runtime <--> Shm
  Shm <--> View
```

ビルド時に `VivariumSharp.Generator` は契約クラスに対して `CreateHost`、`Publish<Event>`、`ExportPythonSdk` と UTF-8 JSON コーデックを生成します。外部 IDL ファイルやコード生成 CLI は不要です。

## 目的別ナビゲーション

このドキュメントサイトは Diátaxis の 4 区分で構成しています。

### チュートリアル（順に手を動かして学ぶ）

| ページ | 到達目標 |
| --- | --- |
| [最初の Python プラグインをゼロから動かす](tutorials/getting-started.md) | 新規コンソールアプリで RPC・イベント・型付きドメインエラーを動作させる |
| [トランザクション・進捗キャンセル・ゼロコピー共有メモリを追加する](tutorials/transactions-and-tensors.md) | ロールバック、進捗通知、協調キャンセル、`SharedTensor<float>` を統合する |
| [WPF デスクトップアプリに組み込む](tutorials/wpf-desktop-plugin.md) | UI スレッド同期、Undo/Redo、2D ヒートマップ、外部接続を実装する |

### ハウツーガイド（特定の実装課題を解決する）

| ページ | 解決する課題 |
| --- | --- |
| [UI スレッドへ安全にマーシャリングする](how-to/marshal-ui-thread.md) | WPF / WinUI / Avalonia / 非 UI アクターでスレッド親和性を保つ |
| [ゼロコピーテンソルとバイナリを送受信する](how-to/zero-copy-tensors.md) | Host ↔ Guest 双方向の `SharedTensor<T>` / `SharedBlob` とクォータを制御する |
| [トランザクションと自動ロールバックを実装する](how-to/transactions-and-rollback.md) | バッチ・対話型トランザクションと Undo/Redo 連携を組む |
| [型付きドメインエラー・進捗通知・キャンセルを実装する](how-to/errors-progress-cancellation.md) | 判別共用体エラー、`$/progress`、`$/cancelRequest` と強制停止を使い分ける |
| [Python スクリプトを監視実行・ストリーミングする](how-to/supervise-and-stream-scripts.md) | `RunScriptAsync`、`StreamScriptAsync`、`SpawnScript` と Python 探索を制御する |
| [稼働中のアプリへ VS Code / Jupyter から接続する](how-to/attach-vscode-jupyter.md) | セッションディスカバリ、複数ウィンドウ選択、Pylance / `ty` 補完を設定する |
| [ポータブル CPython を同梱・配布する](how-to/bundle-portable-python.md) | オンライン・オフライン・CI ビルドでの CPython 3.14 / 3.15 同梱を自動化する |
| [NativeAOT 単一バイナリとして公開する](how-to/publish-nativeaot.md) | Trimming / AOT 警告ゼロで公開し、`NETSDK1207` を回避する |

### リファレンス（正確な仕様・全公開 API を引く）

| ページ | 収録内容 |
| --- | --- |
| [属性・契約・Roslyn 診断](reference/csharp-attributes-and-contracts.md) | 属性 4 種、生成メンバー、戻り値・特殊引数、`VIV001`〜`VIV008`（NG/OK 例付き） |
| [Host・Options・Context・Transaction](reference/csharp-host-and-context.md) | `VivariumHost`、`VivariumHostOptions`、`VivariumRequestContext` 等 7 型 |
| [共有メモリ（Blob / Tensor）](reference/csharp-shared-memory.md) | `BlobRef`、`TensorRef`、`TensorDtypes`、`SharedBlob`、`SharedTensor<T>` |
| [Python 解決・バンドラ・スクリプト監視](reference/csharp-python-and-bundler.md) | `VivariumPython`、オプション、結果型、テンプレート定数、内蔵マニフェスト |
| [エラー型とエラーコード](reference/csharp-errors.md) | `VivariumErrorCodes` 全 9 定数と C# 例外 3 型 |
| [Python ゲスト SDK](reference/python-guest-sdk.md) | `Client` / `AsyncClient`、`_shm.py`、`_errors.py` 全例外、環境変数 |
| [型マッピング・ワイヤプロトコル](reference/type-mapping-and-wire-protocol.md) | C# ↔ JSON ↔ Python 型対応、DLPack 13 種、予約 RPC JSON 例、ディスカバリ仕様 |

### 解説（設計判断と内部不変条件を理解する）

| ページ | テーマ |
| --- | --- |
| [アウトオブプロセス分離と Pure C# 設計](explanation/out-of-process-architecture.md) | インプロセスや C99 FFI との比較、ライフサイクル、OS セキュリティ境界 |
| [ゼロリフレクション Source Generator](explanation/zero-reflection-source-generator.md) | 増分パイプライン、シンボル非保持キャッシュ、双方向ワイヤ検証 |
| [並行実行ゲートと共有メモリ所有権](explanation/concurrency-and-shared-memory.md) | FIFO チケットゲート、単一送信チャネル、二重スレッド分離、参照カウント管理 |
