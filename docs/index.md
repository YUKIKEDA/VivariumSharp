---
slug: /
sidebar_label: はじめに
sidebar_position: 1
---

# VivariumSharp ドキュメント

**VivariumSharp** は、Pure C#（`net10.0` / NativeAOT 対応 / P/Invoke ゼロ / 外部 NuGet 依存ゼロ）のアプリケーションに、アウトオブプロセス分離された型安全 Python プラグイン実行基盤・ゼロコピー共有メモリ（DLPack）・外部 VS Code / Jupyter 接続を追加するフレームワークです。

## 4 つのドキュメント区分（Diátaxis）

このサイトは目的に応じて 4 つの区分で構成しています。

| 区分 | 読むタイミング | 入口 |
| --- | --- | --- |
| **チュートリアル** | 初めて VivariumSharp を動かすとき | [最初の Python プラグインを作る](tutorials/getting-started.md) |
| **ハウツーガイド** | 特定の実装課題を解決したいとき | [WPF UI スレッド同期](how-to/marshal-ui-thread.md) / [ゼロコピーテンソル](how-to/zero-copy-tensors.md) |
| **リファレンス** | 公開 API・診断コード・ワイヤ仕様を調べたいとき | [Host と Context](reference/csharp-host-and-context.md) / [Python ゲスト SDK](reference/python-guest-sdk.md) |
| **解説** | 設計判断・スレッド制御・所有権モデルを理解したいとき | [アウトオブプロセス分離](explanation/out-of-process-architecture.md) |

## 全体アーキテクチャ

```mermaid
flowchart TB
  subgraph Host["C# ホスト (.NET 10 / NativeAOT)"]
    Contract["[VivariumContract] partial class"]
    Gen["VivariumSharp.Generator\n(UTF-8 JSON コーデック + Python SDK 生成)"]
    Runtime["VivariumHost\n(AsyncExecutionGate / SharedMemoryManager / ScriptSupervisor)"]
    Contract --> Gen --> Runtime
  end

  subgraph Boundary["OS IPC・共有メモリ境界"]
    Pipe["Named Pipe / Unix Domain Socket\n(Content-Length JSON-RPC 2.0)"]
    Shm["MemoryMappedFile\n(1 リース = 1 OS マッピング)"]
  end

  subgraph Guest["Python 3.11+ プロセス (内蔵 / VS Code / Jupyter)"]
    Sdk["生成 Python SDK\n(標準ライブラリのみ / Sync・asyncio)"]
    View["memoryview / NumPy / PyTorch\n(DLPack PyCapsule)"]
    Sdk --> View
  end

  Runtime <--> Pipe <--> Sdk
  Runtime <--> Shm <--> View
```
