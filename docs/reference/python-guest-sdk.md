---
sidebar_label: Python ゲスト SDK
sidebar_position: 6
---

# Python ゲスト SDK リファレンス

`ExportPythonSdk(outputDirectory)` が出力する Python 3.11+ パッケージは、外部 PyPI 依存ゼロ（標準ライブラリのみ）で動作します。利用手順は [最初の Python プラグインをゼロから動かす](../tutorials/getting-started.md) および [稼働中のアプリへ VS Code / Jupyter から接続する](../how-to/attach-vscode-jupyter.md) を参照してください。

## 出力ファイル構成

```text
<outputDirectory>/<package_name>/
├── __init__.py     # 契約固有の Client / AsyncClient / DTO / Enum / 例外 / Events
├── _errors.py      # 例外階層と raise_for_rpc_error
├── _runtime.py     # IPC トランスポート、LSP フレーミング、RpcConnection、ディスカバリ
├── _shm.py         # BlobRef / TensorRef / SharedBlob / SharedTensor / DLPack
└── py.typed        # PEP 561 型情報マーカー
```

すべての `.py` ファイルは UTF-8（BOM なし）・LF 改行で出力されます。

## トップレベル定数・関数（`__init__.py`）

| シンボル | 型 / シグネチャ | 説明 |
| --- | --- | --- |
| `PACKAGE_NAME` | `str` | 契約で指定した Python パッケージ名。 |
| `ENV_PREFIX` | `str` | 環境変数接頭辞（例: `"STUDIO"`）。 |
| `APP_FOLDER` | `str` | セッションディスカバリディレクトリ名。 |
| `Events` | `class Events` | ホストが宣言したイベントトピック定数を保持するクラス。 |
| `__all__` | `list[str]` | 公開シンボル一覧（isort 順）。 |

### `discover_sessions`

```python
def discover_sessions(
    *,
    pid: int | None = None,
    window_title: str | None = None,
    session_base_dir: str | os.PathLike[str] | None = None,
) -> list[dict[str, Any]]: ...
```

稼働中ホストのセッションディスカバリ JSON 一覧を返します。PID の生存確認と起動時刻照合により、クラッシュ残骸ファイルを自動除外します。

### `connect` / `connect_async`

```python
def connect(
    endpoint: str | None = None,
    token: str | None = None,
    *,
    pid: int | None = None,
    window_title: str | None = None,
    session_base_dir: str | os.PathLike[str] | None = None,
) -> Client: ...

async def connect_async(
    endpoint: str | None = None,
    token: str | None = None,
    *,
    pid: int | None = None,
    window_title: str | None = None,
    session_base_dir: str | os.PathLike[str] | None = None,
) -> AsyncClient: ...
```

接続先は `resolve_connection` が次の優先順位で解決します。

1. 明示引数 `endpoint` と `token`
2. 環境変数 `<ENV_PREFIX>_PIPE` と `<ENV_PREFIX>_TOKEN`
3. セッションディスカバリ JSON（`discover_sessions` で絞り込んだ先頭要素）

## `Client` / `AsyncClient`

`Client` は `with` コンテキストマネージャー対応の同期（スレッドセーフ）クライアント、`AsyncClient` は `async with` 対応の `asyncio` クライアントです。名前空間付き RPC メソッドは `app.<namespace>.<method>(...)` に配置されます。

| メソッド | 同期 / 非同期 | 戻り値 | 説明 |
| --- | --- | --- | --- |
| `<namespace>.<method>(..., *, timeout=None, on_progress=None)` | 同期 / `async` | 契約戻り値型 | 生成されたコマンドまたはクエリ呼び出し。非 null 戻り値の非バッチ時に `null` を受信した場合は `VivariumValidationError` を送出。 |
| `ping()` | 同期 / `async` | `dict[str, Any]` | `rpc.ping` でホスト生存確認とメタデータを取得。 |
| `transaction(label="Transaction", *, interactive=False)` | 同期（両方） | `TransactionContext` / `AsyncTransactionContext` | バッチまたは対話型（Experimental / Opt-in: ホスト側 `AllowInteractiveTransactions = true` 必須、既定アイドル期限 `30s`）トランザクションスコープを開始。 |
| `alloc_blob(byte_length, *, read_only=False)` | 同期 / `async` | `SharedBlob` | セッション所有の共有メモリバイトバッファを確保。 |
| `alloc_tensor(shape, dtype="f32", *, read_only=False)` | 同期 / `async` | `SharedTensor` | セッション所有の DLPack テンソルを確保。 |
| `open_blob(ref, *, release=None)` | 同期（両方） | `SharedBlob` | 既存 `BlobRef` をゼロコピーでマップ。`release=None` 時は `ref.session_owned` に従う。 |
| `open_tensor(ref, *, release=None)` | 同期（両方） | `SharedTensor` | 既存 `TensorRef` をゼロコピーでマップ。 |
| `add_event_listener(cb)` | 同期（両方） | `Callable[[], None]` | `(topic, payload)` を受け取るコールバックを登録（`[VivariumEvent]` 宣言型へ自動復元済み）。戻り値の関数を呼ぶと解除。 |
| `remove_event_listener(cb)` | 同期（両方） | `bool` | 登録済みイベントリスナーを解除。 |
| `poll_event(timeout=0.0)` | 同期 / `async` | `tuple[str, Any] \| None` | イベントキューから 1 件取得（`0` は非ブロッキング、`None` は無期限。`AsyncClient` 版はスレッドプール非占有）。 |
| `close()` | 同期（両方） | `None` | 接続を閉じ、待機中の全リクエストへ `VivariumConnectionError` を伝播。 |

## 低レベルランタイム（`_runtime.py`）

- `resolve_connection(env_prefix, app_folder, package_name, endpoint=None, token=None, *, pid=None, window_title=None, session_base_dir=None) -> tuple[str, str]`
- `RpcConnection(..., *, max_frame_bytes=..., max_buffered_events=..., event_decoders=None)`:
  - `submit_raw(method, params, *, on_progress=None, error_decoder=None, tx_id=None) -> tuple[int, Future[Any]]`
  - `send_cancel(req_id) -> None`
  - `call_raw(method, params, *, timeout=None, on_progress=None, error_decoder=None, tx_id=None) -> Any`
  - `call_raw_async(method, params, *, timeout=None, on_progress=None, error_decoder=None, tx_id=None) -> Any`（`asyncio.wrap_future` ベースでスレッドプール非占有・`wait_for` / `cancel()` 時に即時 `$/cancelRequest` 送信）
  - `in_batch_transaction` (`@property -> bool`)
  - `invoke_command(method, params, *, timeout=None, on_progress=None, error_decoder=None) -> Any` / `invoke_command_async(...) -> Any`
  - `invoke_query(method, params, *, timeout=None, on_progress=None, error_decoder=None) -> Any` / `invoke_query_async(...) -> Any`
  - `begin_tx(label, *, interactive) -> None` / `end_tx(*, commit) -> Any`
  - `alloc_blob` / `alloc_blob_async` / `alloc_tensor` / `alloc_tensor_async` / `open_blob` / `open_tensor` / `release_shm(lease_id) -> bool`
  - `add_event_listener(cb)` / `remove_event_listener(cb) -> bool` / `poll_event(timeout=0.0)` / `poll_event_async(timeout=0.0)` / `close()`
- `TransactionContext` / `AsyncTransactionContext`: `with` / `async with` 終了時に例外がなければコミット、例外があればロールバック。

## 共有メモリ・DLPack（`_shm.py`）

### `BlobRef` / `TensorRef`

```python
@dataclass(slots=True)
class BlobRef:
    lease_id: str
    map_kind: str
    map_path: str
    offset_bytes: int
    byte_length: int
    read_only: bool
    session_owned: bool = False
    def to_wire(self) -> dict[str, Any]: ...
    @classmethod
    def from_wire(cls, raw: dict[str, Any]) -> BlobRef: ...

@dataclass(slots=True)
class TensorRef:
    blob: BlobRef
    dtype: str
    shape: list[int]
    byte_strides: list[int]
    def to_wire(self) -> dict[str, Any]: ...
    @classmethod
    def from_wire(cls, raw: dict[str, Any]) -> TensorRef: ...
```

### `SharedBlob`

| メソッド | シグネチャ | 説明 |
| --- | --- | --- |
| `as_memoryview` | `as_memoryview(self) -> memoryview` | 論理範囲のゼロコピー `memoryview` を取得。 |
| `read_bytes` | `read_bytes(self) -> bytes` | 論理サイズ分の `bytes` コピーを読み出し。 |
| `write_bytes` | `write_bytes(self, data: bytes \| bytearray \| memoryview) -> None` | 先頭から書き込み。`read_only=True` またはサイズ超過時は `VivariumSharedMemoryError`。 |
| `flush` | `flush(self) -> None` | OS マッピングへフラッシュ。 |
| `close` | `close(self, *, release: bool \| None = None) -> None` | マッピングを閉じ、必要に応じて `rpc.shm.release` を送信。 |

### `SharedTensor`

| メソッド | シグネチャ | 説明 |
| --- | --- | --- |
| `__dlpack_device__` | `__dlpack_device__(self) -> tuple[int, int]` | CPU デバイス `(1, 0)` を返却。 |
| `__dlpack__` | `__dlpack__(self, *, stream: Any = None) -> Any` | `"dltensor"` `PyCapsule` を生成。 |
| `as_memoryview` | `as_memoryview(self) -> memoryview` | 形状・型付きゼロコピー `memoryview` を取得。 |
| `as_numpy` | `as_numpy(self) -> Any` | NumPy 導入時に `writeable=not read_only` のゼロコピー `ndarray` を返却。 |
| `flush` | `flush(self) -> None` | OS マッピングへフラッシュ。 |
| `close` | `close(self, *, release: bool \| None = None) -> None` | ビューを閉じ、必要に応じてリースを解放。 |

## 例外階層（`_errors.py`）

```text
VivariumError(Exception)
├── VivariumConnectionError
└── VivariumRpcError (.code: int, .message: str, .data: Any)
    ├── VivariumAuthError (-32001)
    ├── VivariumValidationError (-32002)
    │   └── VivariumDomainError (.detail: Any)
    │       └── <ContractErrorType>Error
    ├── VivariumCancelledError (-32003)
    ├── VivariumTransactionError (-32004)
    ├── VivariumSharedMemoryError (-32005)
    ├── VivariumMethodNotFoundError (-32601)
    ├── VivariumInvalidParamsError (-32602)
    └── VivariumHostError (-32603)
```

エラーコードから対応例外を生成するヘルパー関数:

```python
def raise_for_rpc_error(code: int, message: str, data: Any = None) -> VivariumRpcError: ...
```

## 生成データモデル

- **列挙型**: `StrEnum`（Python 3.11+）。C# メンバ名は `UPPER_SNAKE_CASE`、ワイヤ値は既定 `snake_case` または `[JsonStringEnumMemberName]`。
- **オブジェクト**: `@dataclass(slots=True)`。`to_wire()` と `from_wire(raw)` を備える。
- **判別共用体**: バリアントごとに `@dataclass(slots=True)` を生成し、`TypeAlias` で `Union` 化。
- **ドメインエラー**: `VivariumDomainError` を継承した `<ErrorType>Error` を生成し、`.detail` にデコード済みエラーオブジェクトを格納。

## 環境変数一覧

| 変数名 | 設定元 / 利用先 | 説明 |
| --- | --- | --- |
| `<ENV_PREFIX>_PIPE` | ホスト → 子プロセス | アクティブな Named Pipe / Unix Domain Socket パス。 |
| `<ENV_PREFIX>_TOKEN` | ホスト → 子プロセス | 256-bit 認証トークン文字列。 |
| `<ENV_PREFIX>_SESSION_DIR` | 任意（利用者設定） | セッションディスカバリ探索ベースディレクトリの上書き。 |
| `PYTHONPATH` | ホスト → 子プロセス | `SdkDirectory` を先頭に追加して自動生成パッケージを参照させる。 |
| `VIRTUAL_ENV` | ホスト探索時 | `VivariumPython.Resolve()` の優先度 3 探索先。 |
| `XDG_RUNTIME_DIR` | Linux / macOS | ソケットとディスカバリ JSON の既定親ディレクトリ。 |
