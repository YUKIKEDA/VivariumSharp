---
sidebar_label: Python ゲスト SDK
sidebar_position: 6
---

# Python ゲスト SDK リファレンス

`ExportPythonSdk(outputDirectory)` が出力する Python 3.11+ パッケージは、標準ライブラリのみで動作します。

## トップレベル関数・定数

| シンボル | 説明 |
| --- | --- |
| `PACKAGE_NAME` / `ENV_PREFIX` / `APP_FOLDER` | 契約から生成されたメタデータ定数。 |
| `Events` | ホストが宣言したイベントトピック名定数クラス。 |
| `discover_sessions(*, pid=None, window_title=None, session_base_dir=None)` | 稼働中ホストセッションメタデータ一覧を返します。 |
| `connect(endpoint=None, token=None, *, pid=None, window_title=None, session_base_dir=None)` | 同期 `Client` を返します（`with` 対応）。 |
| `connect_async(...)` | `asyncio` 対応 `AsyncClient` を返します（`async with` 対応）。 |

## `Client` / `AsyncClient` メソッド

| メソッド | 説明 |
| --- | --- |
| `<namespace>.<method>(..., *, timeout=None, on_progress=None)` | 生成された RPC コマンド／クエリ呼び出し。 |
| `ping()` | ホスト生存確認情報（`protocolVersion`, `packageName`, `hostPid`, `instanceId`, `windowTitle`）を取得。 |
| `transaction(label="Transaction", *, interactive=False)` | バッチまたは対話型トランザクションコンテキスト。 |
| `alloc_blob(byte_length, *, read_only=False)` | セッション所有 `SharedBlob` を確保。 |
| `alloc_tensor(shape, dtype="f32", *, read_only=False)` | セッション所有 `SharedTensor` を確保。 |
| `open_blob(ref, *, release=None)` | `BlobRef` をゼロコピーで開く。 |
| `open_tensor(ref, *, release=None)` | `TensorRef` をゼロコピーで開く。 |
| `add_event_listener(cb)` | イベントコールバック登録（解除用関数を返却）。 |
| `poll_event(timeout=0.0)` | キューからイベント `(topic, payload)` を 1 件取得（同期 `Client`）。 |
| `close()` | 接続を切断。 |

## `SharedBlob` / `SharedTensor`

| メソッド / プロパティ | 説明 |
| --- | --- |
| `SharedBlob.as_memoryview()` | ゼロコピー `memoryview` を取得。 |
| `SharedBlob.read_bytes()` / `write_bytes(data)` | バイト読み書き（`read_only=True` 時は書き込みを拒否）。 |
| `SharedTensor.as_memoryview()` | 形状・型付きゼロコピー `memoryview` を取得。 |
| `SharedTensor.as_numpy()` | ゼロコピー NumPy `ndarray` ビューを生成（NumPy 導入時）。 |
| `SharedTensor.__dlpack__()` / `__dlpack_device__()` | DLPack `dltensor` PyCapsule をエクスポート。 |
| `flush()` / `close(*, release=None)` | OS マッピングへのフラッシュ・クローズ・リース解放。 |

## 例外階層（`_errors.py`）

- `VivariumError`
  - `VivariumConnectionError`
  - `VivariumRpcError`（`.code`, `.message`, `.data`）
    - `VivariumAuthError`（`-32001`）
    - `VivariumValidationError`（`-32002`）
      - `VivariumDomainError`（`.detail`）→ 各契約の `<ErrorType>Error`
    - `VivariumCancelledError`（`-32003`）
    - `VivariumTransactionError`（`-32004`）
    - `VivariumSharedMemoryError`（`-32005`）
    - `VivariumMethodNotFoundError`（`-32601`）
    - `VivariumInvalidParamsError`（`-32602`）
    - `VivariumHostError`（`-32603`）
