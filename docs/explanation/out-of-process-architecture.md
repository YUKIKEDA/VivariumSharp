---
sidebar_label: アウトオブプロセス分離の設計
sidebar_position: 1
---

# アウトオブプロセス分離と Pure C# 設計

VivariumSharp は `libpython` をプロセス内へリンクせず、Windows Named Pipe または Unix Domain Socket による別プロセス IPC に特化しています。

## インプロセス埋め込みとの比較

| 観点 | インプロセス埋め込み (`libpython`) | VivariumSharp（アウトオブプロセス IPC） |
| --- | --- | --- |
| 障害隔離 | C 拡張のクラッシュでホスト全体が終了 | Python 側だけ終了し、ホストは稼働継続 |
| GIL と UI 応答性 | ネイティブスレッドや UI と競合し得る | ホスト側の非同期処理や UI は影響を受けない |
| Python 環境の分離 | アプリ本体と ABI バージョンが結合 | 同梱 CPython 3.14 / 3.15 や外部 venv / Jupyter を選択可能 |
| 外部ツール連携 | 実行中アプリへのアタッチが困難 | 認証付き IPC へ VS Code / Jupyter から接続可能 |
| 大容量データ | メモリ直接参照 | OS 共有メモリ + DLPack によるゼロコピー参照 |

## なぜ C# 単一実装（P/Invoke ゼロ・外部依存ゼロ）なのか

従来の多言語統合型（C99 FFI 経由）では、言語ごとに別個のバインディングと動的ライブラリ同梱が必要になり、配布とデバッグの複雑さが増大します。VivariumSharp は `.NET 10` の標準ライブラリのみで次を実現しています。

- **通信**: `NamedPipeServerStream`（`PipeOptions.CurrentUserOnly`）および `Socket(AddressFamily.Unix, ...)`（ディレクトリ `0700` / ソケット `0600`）
- **共有メモリ**: `MemoryMappedFile` + `MemoryManager<T>`
- **バンドラ**: `HttpClient` + `SHA256` + `ZipArchive` + `GZipStream` + `TarReader`
- **シリアライズ**: Roslyn Source Generator が直接生成する `Utf8JsonReader` / `Utf8JsonWriter`

その結果、`AnyCPU` の NuGet パッケージ 1 本で Windows / Linux / macOS と NativeAOT のすべてに対応します。
