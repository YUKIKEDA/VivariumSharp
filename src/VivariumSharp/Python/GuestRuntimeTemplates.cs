namespace VivariumSharp;

/// <summary>
/// 生成 Python ゲスト SDK（<c>ExportPythonSdk</c>）に同梱される外部依存ゼロの Python 3.11+ ランタイムテンプレートを保持します。
/// </summary>
public static class VivariumGuestRuntimeTemplates
{
    /// <summary>
    /// <c>_errors.py</c> のソースコードを取得します。
    /// </summary>
    public const string ErrorsPy = """"
        """VivariumSharp Python ゲスト SDK の例外階層定義。"""

        from __future__ import annotations

        from typing import Any


        class VivariumError(Exception):
            """VivariumSharp Python クライアント例外の基底クラス。"""


        class VivariumRpcError(VivariumError):
            """ホストから返却された構造化 JSON-RPC 2.0 エラー。

            Attributes:
                code: JSON-RPC 2.0 数値エラーコード。
                message: ホストが返却したエラーメッセージ。
                data: ``error.data`` に格納された任意の構造化データ。
            """

            def __init__(self, code: int, message: str, data: Any = None) -> None:
                super().__init__(f"[{code}] {message}")
                self.code = code
                self.message = message
                self.data = data


        class VivariumAuthError(VivariumRpcError):
            """ハンドシェイク認証失敗（-32001）。"""


        class VivariumValidationError(VivariumRpcError):
            """バリデーション失敗（-32002）。"""


        class VivariumCancelledError(VivariumRpcError):
            """協調キャンセル（-32003）。"""


        class VivariumTransactionError(VivariumRpcError):
            """トランザクション失敗またはロールバック（-32004）。"""


        class VivariumSharedMemoryError(VivariumRpcError):
            """共有メモリ確保・クォータ・所有権・DLPack 検証エラー（-32005）。"""


        class VivariumMethodNotFoundError(VivariumRpcError):
            """未知のメソッド呼び出し（-32601）。"""


        class VivariumInvalidParamsError(VivariumRpcError):
            """パラメータ不正（-32602）。"""


        class VivariumHostError(VivariumRpcError):
            """ホスト内部の未処理エラー（-32603）。"""


        class VivariumConnectionError(VivariumError):
            """IPC 接続またはセッションディスカバリ失敗。"""


        class VivariumDomainError(VivariumValidationError):
            """契約で宣言された型付きドメインエラーの基底クラス。

            Attributes:
                detail: ``error.data`` から復元された型付きエラー詳細。
            """

            def __init__(self, message: str, detail: Any, data: Any = None) -> None:
                # 型付きドメインエラーは -32002 番上に載せて汎用検証エラーと統一する。
                super().__init__(-32002, message, data)
                self.detail = detail


        def raise_for_rpc_error(code: int, message: str, data: Any = None) -> VivariumRpcError:
            """JSON-RPC エラーコードに対応する例外インスタンスを生成する。

            Args:
                code: ホストから返却された数値エラーコード。
                message: エラーメッセージ。
                data: 任意の ``error.data`` ペイロード。

            Returns:
                ``code`` に対応する ``VivariumRpcError`` サブクラス。
            """
            # 既知コードのみ専用サブクラスへ振り分け、拡張コードは基底クラスに落とす。
            if code == -32001:
                return VivariumAuthError(code, message, data)
            if code == -32002:
                return VivariumValidationError(code, message, data)
            if code == -32003:
                return VivariumCancelledError(code, message, data)
            if code == -32004:
                return VivariumTransactionError(code, message, data)
            if code == -32005:
                return VivariumSharedMemoryError(code, message, data)
            if code == -32601:
                return VivariumMethodNotFoundError(code, message, data)
            if code == -32602:
                return VivariumInvalidParamsError(code, message, data)
            if code == -32603:
                return VivariumHostError(code, message, data)
            return VivariumRpcError(code, message, data)

        """";

    /// <summary>
    /// <c>_shm.py</c> のソースコードを取得します。
    /// </summary>
    public const string ShmPy = """"
        """VivariumSharp Python ゲスト SDK のゼロコピー共有メモリ・DLPack 実装。"""

        from __future__ import annotations

        import contextlib
        import ctypes
        import importlib
        import mmap
        import sys
        import threading
        import weakref
        from collections.abc import Callable
        from dataclasses import dataclass
        from typing import Any, Self, cast

        from ._errors import VivariumSharedMemoryError

        # dtype: (itemsize, memoryview format, numpy typestr, dlpack code, dlpack bits)
        _DTYPE_INFO: dict[str, tuple[int, str, str, int, int]] = {
            "bool": (1, "?", "|b1", 6, 8),
            "i8": (1, "b", "|i1", 0, 8),
            "i16": (2, "h", "<i2", 0, 16),
            "i32": (4, "i", "<i4", 0, 32),
            "i64": (8, "q", "<i8", 0, 64),
            "u8": (1, "B", "|u1", 1, 8),
            "u16": (2, "H", "<u2", 1, 16),
            "u32": (4, "I", "<u4", 1, 32),
            "u64": (8, "Q", "<u8", 1, 64),
            "f16": (2, "e", "<f2", 2, 16),
            "bf16": (2, "H", "<u2", 4, 16),
            "f32": (4, "f", "<f4", 2, 32),
            "f64": (8, "d", "<f8", 2, 64),
        }


        @dataclass(slots=True)
        class BlobRef:
            """ゼロコピー共有メモリバイトバッファのワイヤ記述子。"""

            lease_id: str
            map_kind: str
            map_path: str
            offset_bytes: int
            byte_length: int
            read_only: bool
            session_owned: bool = False

            def to_wire(self) -> dict[str, Any]:
                """JSON-RPC 送信用の辞書へ変換する。

                Returns:
                    camelCase キーを持つ辞書。
                """
                return {
                    "leaseId": self.lease_id,
                    "mapKind": self.map_kind,
                    "mapPath": self.map_path,
                    "offsetBytes": self.offset_bytes,
                    "byteLength": self.byte_length,
                    "readOnly": self.read_only,
                    "sessionOwned": self.session_owned,
                }

            @classmethod
            def from_wire(cls, raw: dict[str, Any]) -> BlobRef:
                """JSON-RPC 辞書から BlobRef を復元する。

                Args:
                    raw: ホストまたは ``to_wire`` から得られた辞書。

                Returns:
                    復元された ``BlobRef`` インスタンス。
                """
                return cls(
                    lease_id=str(raw["leaseId"]),
                    map_kind=str(raw["mapKind"]),
                    map_path=str(raw["mapPath"]),
                    offset_bytes=int(raw["offsetBytes"]),
                    byte_length=int(raw["byteLength"]),
                    read_only=bool(raw["readOnly"]),
                    session_owned=bool(raw.get("sessionOwned", False)),
                )


        @dataclass(slots=True)
        class TensorRef:
            """DLPack 互換 N 次元共有メモリテンソルのワイヤ記述子。"""

            blob: BlobRef
            dtype: str
            shape: list[int]
            byte_strides: list[int]

            def to_wire(self) -> dict[str, Any]:
                """JSON-RPC 送信用の辞書へ変換する。

                Returns:
                    ``blob``, ``dtype``, ``shape``, ``byteStrides`` を含む辞書。
                """
                return {
                    "blob": self.blob.to_wire(),
                    "dtype": self.dtype,
                    "shape": list(self.shape),
                    "byteStrides": list(self.byte_strides),
                }

            @classmethod
            def from_wire(cls, raw: dict[str, Any]) -> TensorRef:
                """JSON-RPC 辞書から TensorRef を復元する。

                Args:
                    raw: ホストまたは ``to_wire`` から得られた辞書。

                Returns:
                    復元された ``TensorRef`` インスタンス。
                """
                return cls(
                    blob=BlobRef.from_wire(raw["blob"]),
                    dtype=str(raw["dtype"]),
                    shape=[int(x) for x in raw["shape"]],
                    byte_strides=[int(x) for x in raw["byteStrides"]],
                )


        class _PyBuffer(ctypes.Structure):
            """CPython ``Py_buffer`` 構造体ミラー。"""

            _fields_ = [
                ("buf", ctypes.c_void_p),
                ("obj", ctypes.py_object),
                ("len", ctypes.c_ssize_t),
                ("itemsize", ctypes.c_ssize_t),
                ("readonly", ctypes.c_int),
                ("ndim", ctypes.c_int),
                ("format", ctypes.c_char_p),
                ("shape", ctypes.POINTER(ctypes.c_ssize_t)),
                ("strides", ctypes.POINTER(ctypes.c_ssize_t)),
                ("suboffsets", ctypes.POINTER(ctypes.c_ssize_t)),
                ("internal", ctypes.c_void_p),
            ]


        _PyObject_GetBuffer = ctypes.pythonapi.PyObject_GetBuffer
        _PyObject_GetBuffer.argtypes = [ctypes.py_object, ctypes.POINTER(_PyBuffer), ctypes.c_int]
        _PyObject_GetBuffer.restype = ctypes.c_int
        _PyBuffer_Release = ctypes.pythonapi.PyBuffer_Release
        _PyBuffer_Release.argtypes = [ctypes.POINTER(_PyBuffer)]
        _PyBuffer_Release.restype = None


        def _memoryview_address(mv: memoryview) -> int:
            """読み取り専用・書き込み可能双方の memoryview から先頭アドレスを取得する。

            Args:
                mv: 生存中の共有メモリ ``memoryview``。

            Returns:
                先頭バイトの整数メモリアドレス。
            """
            pb = _PyBuffer()
            # PyBUF_SIMPLE (0) は ctypes.from_buffer が失敗する読み取り専用 mmap でも成功する。
            rc = _PyObject_GetBuffer(mv, ctypes.byref(pb), 0)
            if rc != 0:
                raise VivariumSharedMemoryError(-32005, "PyObject_GetBuffer に失敗しました。")
            try:
                addr = pb.buf
                if pb.len == 0 and not addr:
                    return 0
                if not addr:
                    raise VivariumSharedMemoryError(-32005, "共有メモリバッファアドレスが null です。")
                return int(addr)
            finally:
                _PyBuffer_Release(ctypes.byref(pb))


        class _DLDevice(ctypes.Structure):
            """DLPack ``DLDevice`` 構造体。"""

            _fields_ = [("device_type", ctypes.c_int32), ("device_id", ctypes.c_int32)]


        class _DLDataType(ctypes.Structure):
            """DLPack ``DLDataType`` 構造体。"""

            _fields_ = [
                ("code", ctypes.c_uint8),
                ("bits", ctypes.c_uint8),
                ("lanes", ctypes.c_uint16),
            ]


        class _DLTensor(ctypes.Structure):
            """DLPack ``DLTensor`` 構造体。"""

            _fields_ = [
                ("data", ctypes.c_void_p),
                ("device", _DLDevice),
                ("ndim", ctypes.c_int32),
                ("dtype", _DLDataType),
                ("shape", ctypes.POINTER(ctypes.c_int64)),
                ("strides", ctypes.POINTER(ctypes.c_int64)),
                ("byte_offset", ctypes.c_uint64),
            ]


        class _DLManagedTensor(ctypes.Structure):
            """DLPack ``DLManagedTensor`` 構造体。"""


        _DeleterFn = ctypes.CFUNCTYPE(None, ctypes.POINTER(_DLManagedTensor))
        _DLManagedTensor._fields_ = [
            ("dl_tensor", _DLTensor),
            ("manager_ctx", ctypes.c_void_p),
            ("deleter", _DeleterFn),
        ]

        _PYCAPSULE_DESTRUCTOR = ctypes.CFUNCTYPE(None, ctypes.c_void_p)
        _PyCapsule_New = ctypes.pythonapi.PyCapsule_New
        _PyCapsule_New.argtypes = [ctypes.c_void_p, ctypes.c_char_p, _PYCAPSULE_DESTRUCTOR]
        _PyCapsule_New.restype = ctypes.py_object
        _PyCapsule_IsValid = ctypes.pythonapi.PyCapsule_IsValid
        _PyCapsule_IsValid.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
        _PyCapsule_IsValid.restype = ctypes.c_int
        _PyCapsule_GetPointer = ctypes.pythonapi.PyCapsule_GetPointer
        _PyCapsule_GetPointer.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
        _PyCapsule_GetPointer.restype = ctypes.c_void_p

        # DLManagedTensor が解放されるまで ctypes バッファと memoryview ピンを生かす所有テーブル。
        _LIVE_DLPACK_LOCK = threading.Lock()
        _LIVE_DLPACK_OWNERS: dict[int, tuple[Any, Any, Any, memoryview]] = {}


        def _pop_dlpack_owner(addr: int) -> None:
            """指定アドレスの DLPack 所有エントリを外し、ロック外で memoryview を解放する。

            Args:
                addr: ``_DLManagedTensor`` 構造体の先頭アドレス。
            """
            with _LIVE_DLPACK_LOCK:
                entry = _LIVE_DLPACK_OWNERS.pop(addr, None)
            if entry is not None:
                _managed, _shape, _strides, mv = entry
                # mmap ファイナライザとのロック反転を避けるためロック外で解放する。
                mv.release()


        @_DeleterFn
        def _dlpack_deleter(ptr: Any) -> None:
            """DLPack 消費側がテンソルを破棄したときに呼ばれるデリータ。

            Args:
                ptr: 解放対象の ``_DLManagedTensor`` ポインタ。
            """
            if not ptr:
                return
            addr = ctypes.cast(ptr, ctypes.c_void_p).value
            if addr is not None:
                _pop_dlpack_owner(addr)


        @_PYCAPSULE_DESTRUCTOR
        def _pycapsule_destructor(capsule_ptr: int | None) -> None:
            """未消費のまま GC された ``dltensor`` PyCapsule を解放するデストラクタ。

            Args:
                capsule_ptr: 対象 PyCapsule の生ポインタ。
            """
            if not capsule_ptr:
                return
            # 消費済みカプセルは "used_dltensor" へ改名されるため、未消費時のみ解放する。
            if not _PyCapsule_IsValid(capsule_ptr, b"dltensor"):
                return
            ptr = _PyCapsule_GetPointer(capsule_ptr, b"dltensor")
            if ptr:
                _pop_dlpack_owner(int(ptr))


        def _finalize_deferred_blob(
            mm_ref: weakref.ReferenceType[mmap.mmap],
            file_obj: Any,
            release_fn: Callable[[str], object] | None,
            lease_id: str,
        ) -> None:
            """エクスポート済みビュー回収後にファイルハンドルとリースを遅延解放する。

            Args:
                mm_ref: 対象 ``mmap.mmap`` への弱参照。
                file_obj: ファイルバックドマッピングのファイルオブジェクト。
                release_fn: ホストへリース解放を通知する任意のコールバック。
                lease_id: 解放対象のリース識別子。
            """
            mm_obj = mm_ref()
            if mm_obj is not None:
                try:
                    mm_obj.close()
                except BufferError:
                    return
            if file_obj is not None:
                with contextlib.suppress(OSError):
                    file_obj.close()
            if release_fn is not None:
                release_fn(lease_id)


        def _validate_blob_ref(ref: BlobRef) -> None:
            """``BlobRef`` の境界値と OS マッピング種別を検証する。

            Args:
                ref: 検証対象の ``BlobRef``。
            """
            if ref.offset_bytes < 0 or ref.byte_length < 0:
                raise VivariumSharedMemoryError(-32005, "BlobRef の境界値が不正です。")
            if ref.map_kind == "win_named":
                if sys.platform != "win32":
                    raise VivariumSharedMemoryError(-32005, "win_named は Windows 専用です。")
            elif ref.map_kind != "file":
                raise VivariumSharedMemoryError(-32005, f"未対応の mapKind: '{ref.map_kind}'")


        def _validate_tensor_ref(ref: TensorRef) -> int:
            """``TensorRef`` の dtype・形状・ストライド・境界を検証する。

            Args:
                ref: 検証対象の ``TensorRef``。

            Returns:
                要素 1 個あたりのバイト幅（``itemsize``）。
            """
            info = _DTYPE_INFO.get(ref.dtype)
            if info is None:
                raise VivariumSharedMemoryError(-32005, f"未対応の dtype: '{ref.dtype}'")
            itemsize = info[0]
            _validate_blob_ref(ref.blob)
            if len(ref.byte_strides) != len(ref.shape):
                raise VivariumSharedMemoryError(
                    -32005,
                    "byte_strides と shape の次元数が一致しません。",
                )
            for dim in ref.shape:
                if dim < 0:
                    raise VivariumSharedMemoryError(-32005, f"負のテンソル次元: {dim}")
            for stride in ref.byte_strides:
                if stride < 0 or stride % itemsize != 0:
                    raise VivariumSharedMemoryError(-32005, f"不正な byte_stride: {stride}")
            if 0 not in ref.shape:
                max_offset = sum(
                    (dim - 1) * stride
                    for dim, stride in zip(ref.shape, ref.byte_strides, strict=True)
                    if dim > 1
                )
                if max_offset + itemsize > ref.blob.byte_length:
                    raise VivariumSharedMemoryError(
                        -32005,
                        "テンソル領域が BlobRef.byte_length を超過しています。",
                    )
            return itemsize


        def _open_mmap(ref: BlobRef) -> tuple[mmap.mmap, Any]:
            """``BlobRef`` が指す OS 共有メモリをマップする。

            Args:
                ref: マップ対象の ``BlobRef``。

            Returns:
                ``(mmap_object, optional_file_object)`` のタプル。
            """
            _validate_blob_ref(ref)
            total = ref.offset_bytes + ref.byte_length
            try:
                if ref.map_kind == "win_named":
                    if sys.platform != "win32":
                        raise VivariumSharedMemoryError(-32005, "win_named は Windows 専用です。")
                    access = mmap.ACCESS_READ if ref.read_only else mmap.ACCESS_WRITE
                    return mmap.mmap(-1, total, tagname=ref.map_path, access=access), None
                mode = "rb" if ref.read_only else "r+b"
                f = open(ref.map_path, mode)  # noqa: SIM115
                try:
                    access = mmap.ACCESS_READ if ref.read_only else mmap.ACCESS_WRITE
                    return mmap.mmap(f.fileno(), total, access=access), f
                except Exception:
                    f.close()
                    raise
            except VivariumSharedMemoryError:
                raise
            except (OSError, ValueError) as exc:
                raise VivariumSharedMemoryError(
                    -32005,
                    f"共有メモリのマップに失敗しました: {exc}",
                ) from exc


        def _is_c_contiguous(shape: list[int], byte_strides: list[int], itemsize: int) -> bool:
            """ストライド配列が C 連続（row-major）レイアウトかどうか判定する。

            Args:
                shape: テンソル形状。
                byte_strides: 各次元のバイトストライド。
                itemsize: 要素 1 個あたりのバイト幅。

            Returns:
                C 連続であれば ``True``。
            """
            expected = itemsize
            for dim, stride in zip(reversed(shape), reversed(byte_strides), strict=True):
                if dim > 1 and stride != expected:
                    return False
                expected *= dim
            return True


        class SharedBlob:
            """コンテキストマネージャー対応のゼロコピー共有メモリバイトビュー。"""

            def __init__(
                self,
                ref: BlobRef,
                release_fn: Callable[[str], object] | None = None,
                *,
                deferred_release_fn: Callable[[str], object] | None = None,
            ) -> None:
                _validate_blob_ref(ref)
                self.ref = ref
                self._release_fn = release_fn
                self._deferred_release_fn = (
                    deferred_release_fn if deferred_release_fn is not None else release_fn
                )
                # OS mmap は 0 バイト領域を拒否するため空バッファはマップせずに仮想管理する。
                if ref.byte_length == 0:
                    self._mm: mmap.mmap | None = None
                    self._file: Any = None
                else:
                    self._mm, self._file = _open_mmap(ref)
                self._closed = False
                self._release_on_exit = release_fn is not None

            def as_memoryview(self) -> memoryview:
                """論理範囲全体を指すゼロコピー memoryview を返す。

                Returns:
                    コピーなしの ``memoryview``。
                """
                if self._closed:
                    raise VivariumSharedMemoryError(-32005, "SharedBlob は既に閉じられています。")
                if self.ref.byte_length == 0:
                    return memoryview(b"") if self.ref.read_only else memoryview(bytearray())
                if self._mm is None:
                    raise VivariumSharedMemoryError(-32005, "SharedBlob は既に閉じられています。")
                mv = memoryview(self._mm)
                start = self.ref.offset_bytes
                return mv[start : start + self.ref.byte_length]

            def read_bytes(self) -> bytes:
                """バッファ全体を bytes として読み出す。

                Returns:
                    論理サイズ分のバイト列コピー。
                """
                with self.as_memoryview() as mv:
                    return mv.tobytes()

            def write_bytes(self, data: bytes | bytearray | memoryview) -> None:
                """先頭からバイト列を書き込む。

                Args:
                    data: 書き込むバイト列またはバッファ。
                """
                if self.ref.read_only:
                    raise VivariumSharedMemoryError(-32005, "SharedBlob は読み取り専用です。")
                with self.as_memoryview() as mv, memoryview(data) as src:
                    if src.nbytes > self.ref.byte_length:
                        raise VivariumSharedMemoryError(-32005, "書き込みサイズが上限を超えています。")
                    if src.nbytes == 0:
                        return
                    if src.c_contiguous:
                        if src.ndim == 1 and src.format == "B":
                            mv[: src.nbytes] = src
                        else:
                            with src.cast("B") as flat:
                                mv[: flat.nbytes] = flat
                    else:
                        raw = src.tobytes()
                        mv[: len(raw)] = raw

            def flush(self) -> None:
                """書き込み内容を OS マッピングへフラッシュする。"""
                if not self._closed and self._mm is not None and not self.ref.read_only:
                    self._mm.flush()

            def close(self, *, release: bool | None = None) -> None:
                """マッピングを閉じ、必要に応じてホストリースを解放する。

                Args:
                    release: 終了時にリース解放するかの上書きフラグ。
                """
                if self._closed:
                    return
                self._closed = True
                do_release = self._release_on_exit if release is None else release
                mm = self._mm
                file_obj = self._file
                release_fn = self._release_fn if do_release else None
                self._mm = None
                self._file = None
                self._release_fn = None
                if mm is None:
                    if file_obj is not None:
                        file_obj.close()
                    if release_fn is not None:
                        release_fn(self.ref.lease_id)
                    return
                try:
                    mm.close()
                except BufferError:
                    # NumPy / DLPack ビュー生存中は閉じずに GC 回収後へ遅延させる。
                    deferred_fn = self._deferred_release_fn if do_release else None
                    weakref.finalize(
                        mm,
                        _finalize_deferred_blob,
                        weakref.ref(mm),
                        file_obj,
                        deferred_fn,
                        self.ref.lease_id,
                    )
                    return
                if file_obj is not None:
                    file_obj.close()
                if release_fn is not None:
                    release_fn(self.ref.lease_id)

            def __enter__(self) -> Self:
                return self

            def __exit__(self, *_exc: object) -> None:
                self.close()

            async def __aenter__(self) -> Self:
                return self

            async def __aexit__(self, *_exc: object) -> None:
                self.close()


        class SharedTensor:
            """NumPy および DLPack ゼロコピー連携に対応した N 次元共有メモリテンソルビュー。"""

            def __init__(
                self,
                ref: TensorRef,
                release_fn: Callable[[str], object] | None = None,
                *,
                deferred_release_fn: Callable[[str], object] | None = None,
            ) -> None:
                _validate_tensor_ref(ref)
                self.ref = ref
                self._blob = SharedBlob(
                    ref.blob,
                    release_fn=release_fn,
                    deferred_release_fn=deferred_release_fn,
                )
                self._closed = False

            @property
            def __array_interface__(self) -> dict[str, Any]:
                """NumPy v3 array interface を返す。

                Returns:
                    形状・ストライド・typestr・バッファビューを含む辞書。
                """
                if self._closed:
                    raise VivariumSharedMemoryError(-32005, "SharedTensor は既に閉じられています。")
                _validate_tensor_ref(self.ref)
                _itemsize, _fmt, typestr, _dl_code, _dl_bits = _DTYPE_INFO[self.ref.dtype]
                return {
                    "version": 3,
                    "shape": tuple(self.ref.shape),
                    "strides": tuple(self.ref.byte_strides),
                    "typestr": typestr,
                    "data": self._blob.as_memoryview(),
                }

            def __dlpack_device__(self) -> tuple[int, int]:
                """DLPack デバイス情報 (kDLCPU, 0) を返す。

                Returns:
                    CPU デバイス識別タプル ``(1, 0)``。
                """
                return (1, 0)

            def __dlpack__(self, *, stream: Any = None) -> Any:
                """ゼロコピーの dltensor PyCapsule をエクスポートする。

                Args:
                    stream: DLPack 互換ストリーム引数（CPU 共有メモリでは未使用）。

                Returns:
                    ``b"dltensor"`` という名前の PyCapsule。
                """
                if self._closed:
                    raise VivariumSharedMemoryError(-32005, "SharedTensor は既に閉じられています。")
                itemsize = _validate_tensor_ref(self.ref)
                _itemsize, _fmt, _typestr, dl_code, dl_bits = _DTYPE_INFO[self.ref.dtype]
                ndim = len(self.ref.shape)
                c_shape = (ctypes.c_int64 * max(ndim, 1))(*self.ref.shape)
                elem_strides = [s // itemsize for s in self.ref.byte_strides]
                c_strides = (ctypes.c_int64 * max(ndim, 1))(*elem_strides)
                mv = self._blob.as_memoryview()
                addr_data = _memoryview_address(mv)
                managed = _DLManagedTensor()
                managed.dl_tensor = _DLTensor(
                    data=addr_data,
                    device=_DLDevice(1, 0),
                    ndim=ndim,
                    dtype=_DLDataType(dl_code, dl_bits, 1),
                    shape=(ctypes.cast(c_shape, ctypes.POINTER(ctypes.c_int64)) if ndim > 0 else None),
                    strides=(ctypes.cast(c_strides, ctypes.POINTER(ctypes.c_int64)) if ndim > 0 else None),
                    byte_offset=0,
                )
                managed.manager_ctx = None
                managed.deleter = _dlpack_deleter
                ptr = ctypes.byref(managed)
                addr = ctypes.addressof(managed)
                with _LIVE_DLPACK_LOCK:
                    _LIVE_DLPACK_OWNERS[addr] = (managed, c_shape, c_strides, mv)
                try:
                    return _PyCapsule_New(
                        ctypes.cast(ptr, ctypes.c_void_p),
                        b"dltensor",
                        _pycapsule_destructor,
                    )
                except Exception:
                    _pop_dlpack_owner(addr)
                    raise

            def as_memoryview(self) -> memoryview:
                """型・形状付きのゼロコピー memoryview を返す。

                Returns:
                    フォーマット済み（連続配列時は形状付き）の ``memoryview``。
                """
                if self._closed:
                    raise VivariumSharedMemoryError(-32005, "SharedTensor は既に閉じられています。")
                itemsize = _validate_tensor_ref(self.ref)
                _itemsize, fmt, _typestr, _dl_code, _dl_bits = _DTYPE_INFO[self.ref.dtype]
                raw = self._blob.as_memoryview()
                if fmt == "e" and sys.version_info < (3, 12):
                    return raw
                total_elems = 1
                for dim in self.ref.shape:
                    total_elems *= dim
                if total_elems * itemsize == raw.nbytes:
                    is_contig = _is_c_contiguous(self.ref.shape, self.ref.byte_strides, itemsize)
                    if self.ref.shape and fmt != "e" and is_contig:
                        try:
                            return cast(Any, raw).cast(fmt, shape=tuple(self.ref.shape))
                        except TypeError:
                            pass
                    return cast(Any, raw).cast(fmt)
                return raw

            def as_numpy(self) -> Any:
                """NumPy ndarray のゼロコピービューを生成する（numpy 導入時）。

                Returns:
                    読み取り専用設定を反映した NumPy ``ndarray``。
                """
                np: Any = importlib.import_module("numpy")

                if self._closed:
                    raise VivariumSharedMemoryError(-32005, "SharedTensor は既に閉じられています。")
                itemsize = _validate_tensor_ref(self.ref)
                _itemsize, _fmt, typestr, _dl_code, _dl_bits = _DTYPE_INFO[self.ref.dtype]
                mv = self._blob.as_memoryview()
                arr = np.frombuffer(mv, dtype=np.dtype(typestr), count=len(mv) // itemsize)
                return np.lib.stride_tricks.as_strided(
                    arr,
                    shape=tuple(self.ref.shape),
                    strides=tuple(self.ref.byte_strides),
                    writeable=not self.ref.blob.read_only,
                )

            def flush(self) -> None:
                """書き込み内容を OS マッピングへフラッシュする。"""
                self._blob.flush()

            def close(self, *, release: bool | None = None) -> None:
                """テンソルビューを閉じ、必要に応じてホストリースを解放する。

                Args:
                    release: 終了時にリース解放するかの上書きフラグ。
                """
                if self._closed:
                    return
                self._closed = True
                self._blob.close(release=release)

            def __enter__(self) -> Self:
                return self

            def __exit__(self, *_exc: object) -> None:
                self.close()

            async def __aenter__(self) -> Self:
                return self

            async def __aexit__(self, *_exc: object) -> None:
                self.close()

        """";

    /// <summary>
    /// <c>_runtime.py</c> のソースコードを取得します。
    /// </summary>
    public const string RuntimePy = """"
        """VivariumSharp Python ゲスト SDK 通信ランタイム（外部 PyPI 依存ゼロ）。"""

        from __future__ import annotations

        import asyncio
        import concurrent.futures
        import contextlib
        import contextvars
        import ctypes
        import getpass
        import json
        import logging
        import os
        import queue
        import socket
        import subprocess
        import sys
        import tempfile
        import threading
        import time
        import weakref
        from collections.abc import Callable
        from datetime import UTC, datetime
        from pathlib import Path
        from types import TracebackType
        from typing import Any, Self

        from ._errors import (
            VivariumConnectionError,
            VivariumSharedMemoryError,
            VivariumTransactionError,
            raise_for_rpc_error,
        )
        from ._shm import BlobRef, SharedBlob, SharedTensor, TensorRef

        PROTOCOL_VERSION = "1.0"
        _logger = logging.getLogger(__name__)
        DEFAULT_MAX_FRAME_BYTES = 64 * 1024 * 1024
        MAX_HEADER_BYTES = 16 * 1024
        DEFAULT_MAX_BUFFERED_EVENTS = 4096
        ProgressCallback = Callable[[float, str], None]
        EventCallback = Callable[[str, Any], None]
        _WIN32_KERNEL32_CACHE: Any = None
        _WIN32_KERNEL32_LOCK = threading.Lock()


        def _get_win32_kernel32() -> Any:
            """スレッドローカル GetLastError を保持する専用 kernel32 ハンドルを返す。

            Returns:
                設定済みの ``ctypes.WinDLL('kernel32', use_last_error=True)``。
            """
            global _WIN32_KERNEL32_CACHE
            if sys.platform != "win32":
                raise VivariumConnectionError("Windows 専用 API が非 Windows 環境で呼び出されました。")
            with _WIN32_KERNEL32_LOCK:
                if _WIN32_KERNEL32_CACHE is not None:
                    return _WIN32_KERNEL32_CACHE
                # グローバル windll を汚染しないよう専用インスタンスを生成する。
                k32 = ctypes.WinDLL("kernel32", use_last_error=True)
                k32.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
                k32.OpenProcess.restype = ctypes.c_void_p
                k32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32)]
                k32.GetExitCodeProcess.restype = ctypes.c_int
                k32.CreateFileW.argtypes = [
                    ctypes.c_wchar_p,
                    ctypes.c_uint32,
                    ctypes.c_uint32,
                    ctypes.c_void_p,
                    ctypes.c_uint32,
                    ctypes.c_uint32,
                    ctypes.c_void_p,
                ]
                k32.CreateFileW.restype = ctypes.c_void_p
                k32.CreateEventW.argtypes = [
                    ctypes.c_void_p,
                    ctypes.c_int,
                    ctypes.c_int,
                    ctypes.c_wchar_p,
                ]
                k32.CreateEventW.restype = ctypes.c_void_p
                k32.CloseHandle.argtypes = [ctypes.c_void_p]
                k32.CloseHandle.restype = ctypes.c_int
                k32.SetEvent.argtypes = [ctypes.c_void_p]
                k32.SetEvent.restype = ctypes.c_int
                k32.ResetEvent.argtypes = [ctypes.c_void_p]
                k32.ResetEvent.restype = ctypes.c_int
                k32.CancelIoEx.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
                k32.CancelIoEx.restype = ctypes.c_int
                k32.WaitForMultipleObjects.argtypes = [
                    ctypes.c_uint32,
                    ctypes.POINTER(ctypes.c_void_p),
                    ctypes.c_int,
                    ctypes.c_uint32,
                ]
                k32.WaitForMultipleObjects.restype = ctypes.c_uint32
                k32.ReadFile.argtypes = [
                    ctypes.c_void_p,
                    ctypes.c_void_p,
                    ctypes.c_uint32,
                    ctypes.POINTER(ctypes.c_uint32),
                    ctypes.POINTER(_Overlapped),
                ]
                k32.ReadFile.restype = ctypes.c_int
                k32.WriteFile.argtypes = [
                    ctypes.c_void_p,
                    ctypes.c_void_p,
                    ctypes.c_uint32,
                    ctypes.POINTER(ctypes.c_uint32),
                    ctypes.POINTER(_Overlapped),
                ]
                k32.WriteFile.restype = ctypes.c_int
                k32.GetOverlappedResult.argtypes = [
                    ctypes.c_void_p,
                    ctypes.POINTER(_Overlapped),
                    ctypes.POINTER(ctypes.c_uint32),
                    ctypes.c_int,
                ]
                k32.GetOverlappedResult.restype = ctypes.c_int
                k32.WaitNamedPipeW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32]
                k32.WaitNamedPipeW.restype = ctypes.c_int
                _WIN32_KERNEL32_CACHE = k32
                return k32


        def _is_process_alive(pid: int) -> bool:
            """指定 PID の OS プロセスが生存中かどうか確認する。

            Args:
                pid: 対象プロセス ID。

            Returns:
                生存中と判定された場合 ``True``。
            """
            if pid <= 0:
                return False
            if sys.platform == "win32":
                k32 = _get_win32_kernel32()
                handle = k32.OpenProcess(0x1000, False, pid)
                if not handle:
                    return False
                try:
                    code = ctypes.c_uint32(0)
                    ok = k32.GetExitCodeProcess(handle, ctypes.byref(code))
                    return bool(ok and code.value == 259)
                finally:
                    k32.CloseHandle(handle)
            try:
                os.kill(pid, 0)
                return True
            except PermissionError:
                return True
            except OSError:
                return False


        def _process_start_time(pid: int) -> int | None:
            """PID 再利用の誤検出を防ぐためプロセスの起動時刻トークンを取得する。

            Args:
                pid: 対象プロセス ID。

            Returns:
                正の起動時刻トークン。取得不可環境では ``None``。
            """
            if pid <= 0:
                return None
            if sys.platform == "win32":
                from ctypes import wintypes

                k32 = ctypes.WinDLL("kernel32", use_last_error=True)
                k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
                k32.OpenProcess.restype = wintypes.HANDLE
                k32.GetProcessTimes.argtypes = [
                    wintypes.HANDLE,
                    ctypes.POINTER(wintypes.FILETIME),
                    ctypes.POINTER(wintypes.FILETIME),
                    ctypes.POINTER(wintypes.FILETIME),
                    ctypes.POINTER(wintypes.FILETIME),
                ]
                k32.GetProcessTimes.restype = wintypes.BOOL
                k32.CloseHandle.argtypes = [wintypes.HANDLE]
                handle = k32.OpenProcess(0x1000, False, pid)
                if not handle:
                    return None
                try:
                    creation = wintypes.FILETIME()
                    exit_ft = wintypes.FILETIME()
                    kernel_ft = wintypes.FILETIME()
                    user_ft = wintypes.FILETIME()
                    ok = k32.GetProcessTimes(
                        handle,
                        ctypes.byref(creation),
                        ctypes.byref(exit_ft),
                        ctypes.byref(kernel_ft),
                        ctypes.byref(user_ft),
                    )
                    if not ok:
                        return None
                    return (int(creation.dwHighDateTime) << 32) | int(creation.dwLowDateTime)
                finally:
                    k32.CloseHandle(handle)
            if sys.platform.startswith("linux"):
                try:
                    stat = Path(f"/proc/{pid}/stat").read_text(encoding="ascii", errors="ignore")
                    rparen = stat.rfind(")")
                    if rparen < 0:
                        return None
                    fields = stat[rparen + 2 :].split()
                    return int(fields[19]) if len(fields) > 19 else None
                except (OSError, ValueError):
                    return None
            if sys.platform == "darwin":
                try:
                    proc = subprocess.run(
                        ["/bin/ps", "-o", "lstart=", "-p", str(pid)],
                        env={"LC_ALL": "C", "TZ": "UTC"},
                        capture_output=True,
                        text=True,
                        timeout=2.0,
                        check=False,
                    )
                    raw = proc.stdout.strip()
                    if proc.returncode != 0 or not raw:
                        return None
                    dt = datetime.strptime(raw, "%a %b %d %H:%M:%S %Y").replace(tzinfo=UTC)
                    return int(dt.timestamp())
                except (OSError, ValueError, subprocess.SubprocessError):
                    return None
            return None


        def _sanitize_segment(raw: str) -> str:
            """パスに安全な ASCII 識別子へ正規化する。

            Args:
                raw: 元のフォルダ名または識別子文字列。

            Returns:
                安全化された文字列。
            """
            if not raw:
                return "_"
            safe = "".join(ch if (ch.isascii() and (ch.isalnum() or ch in "-_.")) else "_" for ch in raw)
            if all(ch == "." for ch in safe):
                return "_" * len(safe)
            return safe


        def _session_dir(
            app_folder: str,
            session_base_dir: str | os.PathLike[str] | None = None,
        ) -> Path:
            """ホスト側のセッションディスカバリディレクトリを算出する。

            Args:
                app_folder: アプリケーション固有のフォルダ名。
                session_base_dir: OS 既定ディレクトリを上書きするルートパス。

            Returns:
                セッション JSON ファイルを格納するディレクトリパス。
            """
            safe_folder = _sanitize_segment(app_folder)
            if session_base_dir is not None:
                if sys.platform == "win32":
                    return Path(session_base_dir) / "sessions" / safe_folder
                safe_user = _sanitize_segment(getpass.getuser())
                return Path(session_base_dir) / f"vivarium-{safe_user}" / "sessions" / safe_folder
            if sys.platform == "win32":
                base = Path(os.environ.get("LOCALAPPDATA") or tempfile.gettempdir())
                return base / "Vivarium" / "sessions" / safe_folder
            xdg = os.environ.get("XDG_RUNTIME_DIR", "")
            if xdg:
                return Path(xdg) / "vivarium" / "sessions" / safe_folder
            safe_user = _sanitize_segment(getpass.getuser())
            return Path(tempfile.gettempdir()) / f"vivarium-{safe_user}" / "sessions" / safe_folder


        def _started_at_epoch(raw: Any) -> float:
            """ISO-8601 の ``startedAt`` 文字列を UTC エポック秒へ変換する。

            Args:
                raw: セッション JSON に記録された ``startedAt`` 値。

            Returns:
                UTC エポック秒。解析不能な場合は ``0.0``。
            """
            if not isinstance(raw, str) or not raw:
                return 0.0
            try:
                normalized = raw[:-1] + "+00:00" if raw.endswith("Z") else raw
                dt = datetime.fromisoformat(normalized)
                if dt.tzinfo is None:
                    dt = dt.replace(tzinfo=UTC)
                return dt.timestamp()
            except ValueError:
                return 0.0


        def discover_sessions(
            app_folder: str,
            package_name: str,
            *,
            pid: int | None = None,
            window_title: str | None = None,
            session_base_dir: str | os.PathLike[str] | None = None,
        ) -> list[dict[str, Any]]:
            """稼働中のホストセッションメタデータ一覧を返す。

            Args:
                app_folder: アプリケーション固有のセッションフォルダ名。
                package_name: 照合する契約パッケージ名。
                pid: 絞り込むホストプロセス ID。
                window_title: 部分一致で絞り込むウィンドウタイトル。
                session_base_dir: セッションディレクトリルートのオーバーライド。

            Returns:
                生存が確認されたセッションメタデータ辞書のリスト。
            """
            sdir = _session_dir(app_folder, session_base_dir=session_base_dir)
            if not sdir.is_dir() or sdir.is_symlink():
                return []
            if hasattr(os, "geteuid"):
                try:
                    if sdir.stat().st_uid != os.geteuid():
                        return []
                except OSError:
                    return []
            found: list[dict[str, Any]] = []
            for path in sorted(sdir.glob("*.json")):
                try:
                    info = json.loads(path.read_text(encoding="utf-8"))
                except (OSError, json.JSONDecodeError, ValueError):
                    continue
                if info.get("packageName") != package_name:
                    continue
                rec_pid = int(info.get("pid", 0))
                if pid is not None and rec_pid != pid:
                    continue
                if window_title is not None and window_title not in str(info.get("windowTitle") or ""):
                    continue
                if not _is_process_alive(rec_pid):
                    with contextlib.suppress(OSError):
                        path.unlink()
                    continue
                rec_start = int(info.get("processStartTime") or 0)
                if rec_start > 0:
                    cur_start = _process_start_time(rec_pid)
                    if cur_start is not None and cur_start > 0:
                        if sys.platform == "darwin":
                            if abs(cur_start - rec_start) > 2:
                                with contextlib.suppress(OSError):
                                    path.unlink()
                                continue
                        elif cur_start != rec_start:
                            with contextlib.suppress(OSError):
                                path.unlink()
                            continue
                found.append(info)
            found.sort(key=lambda item: _started_at_epoch(item.get("startedAt")), reverse=True)
            return found


        def resolve_connection(
            env_prefix: str,
            app_folder: str,
            package_name: str,
            endpoint: str | None = None,
            token: str | None = None,
            *,
            pid: int | None = None,
            window_title: str | None = None,
            session_base_dir: str | os.PathLike[str] | None = None,
        ) -> tuple[str, str]:
            """明示引数 → 環境変数 → セッションディスカバリの順で接続先を解決する。

            Args:
                env_prefix: 環境変数名の接頭辞。
                app_folder: セッションディスカバリ用フォルダ名。
                package_name: 照合する契約パッケージ名。
                endpoint: 明示指定の Named Pipe / Unix ソケットパス。
                token: 明示指定の認証トークン。
                pid: 探索絞り込み用ホスト PID。
                window_title: 探索絞り込み用ウィンドウタイトル。
                session_base_dir: セッションディレクトリルートのオーバーライド。

            Returns:
                ``(endpoint, auth_token)`` のタプル。
            """
            if endpoint is not None or token is not None:
                if not endpoint or not token:
                    raise VivariumConnectionError(
                        "endpoint と token は両方同時に非空文字列で指定してください。"
                    )
                return endpoint, token
            if pid is None and window_title is None and session_base_dir is None:
                env_ep = os.environ.get(f"{env_prefix}_PIPE")
                env_tok = os.environ.get(f"{env_prefix}_TOKEN")
                if env_ep and env_tok:
                    return env_ep, env_tok
            sessions = discover_sessions(
                app_folder,
                package_name,
                pid=pid,
                window_title=window_title,
                session_base_dir=session_base_dir,
            )
            if not sessions:
                sdir = _session_dir(app_folder, session_base_dir=session_base_dir)
                raise VivariumConnectionError(
                    f"稼働中の '{package_name}' ホストが見つかりません"
                    f"（探索先: env {env_prefix}_PIPE および {sdir}）。"
                )
            chosen = sessions[0]
            return str(chosen["endpoint"]), str(chosen["token"])


        class _Overlapped(ctypes.Structure):
            """Win32 非同期 Named Pipe I/O 用の ``OVERLAPPED`` 構造体。"""

            _fields_ = [
                ("Internal", ctypes.c_size_t),
                ("InternalHigh", ctypes.c_size_t),
                ("Offset", ctypes.c_uint32),
                ("OffsetHigh", ctypes.c_uint32),
                ("hEvent", ctypes.c_void_p),
            ]


        def _win_last_error() -> int:
            """Win32 のスレッドローカル最終エラーコードを取得する。

            Returns:
                ``ctypes.get_last_error()`` の戻り値。非 Windows 環境では ``0``。
            """
            getter = getattr(ctypes, "get_last_error", None)
            return int(getter()) if getter is not None else 0


        class _WinOverlappedPipe:
            """送受信の相互ブロックを避けるオーバーラップ I/O 版 Windows Named Pipe クライアント。"""

            def __init__(self, endpoint: str) -> None:
                k32 = _get_win32_kernel32()
                self._k32 = k32
                invalid_handle = ctypes.c_void_p(-1).value
                deadline = time.monotonic() + 3.0
                handle = None
                while True:
                    h = k32.CreateFileW(endpoint, 0x80000000 | 0x40000000, 0, None, 3, 0x40000000, None)
                    if h and h != invalid_handle:
                        handle = h
                        break
                    err = _win_last_error()
                    if err == 231 and time.monotonic() < deadline:
                        k32.WaitNamedPipeW(endpoint, 50)
                        continue
                    raise VivariumConnectionError(
                        f"Named Pipe '{endpoint}' を開けませんでした（Win32 error {err}）。"
                    )
                # 読み書きを独立した手動リセットイベントで待機し、close 時は cancel_ev で即解除する。
                cancel_ev = k32.CreateEventW(None, True, False, None)
                read_ev = k32.CreateEventW(None, True, False, None)
                write_ev = k32.CreateEventW(None, True, False, None)
                if not cancel_ev or not read_ev or not write_ev:
                    if cancel_ev:
                        k32.CloseHandle(cancel_ev)
                    if read_ev:
                        k32.CloseHandle(read_ev)
                    if write_ev:
                        k32.CloseHandle(write_ev)
                    k32.CloseHandle(handle)
                    raise VivariumConnectionError("Win32 イベント作成に失敗しました。")
                self._handle: int | None = int(handle)
                self._cancel_ev = int(cancel_ev)
                self._read_ev = int(read_ev)
                self._write_ev = int(write_ev)
                self._closed = False
                self._active_io = 0
                self._io_cond = threading.Condition()
                self._write_lock = threading.Lock()

            def read_some(self, max_bytes: int = 65536) -> bytes:
                """オーバーラップ I/O で最大 ``max_bytes`` バイトを読み取る。

                Args:
                    max_bytes: 1 回の読み取り上限バイト数。

                Returns:
                    読み取ったバイト列。切断・キャンセル時は ``b""``。
                """
                with self._io_cond:
                    if self._closed or self._handle is None:
                        return b""
                    handle = self._handle
                    self._active_io += 1
                try:
                    raw = (ctypes.c_char * max_bytes)()
                    ov = _Overlapped()
                    ov.hEvent = self._read_ev
                    self._k32.ResetEvent(self._read_ev)
                    read_n = ctypes.c_uint32(0)
                    if self._k32.ReadFile(handle, raw, max_bytes, ctypes.byref(read_n), ctypes.byref(ov)):
                        return bytes(raw[: read_n.value])
                    err = _win_last_error()
                    if err in (109, 995):
                        return b""
                    if err != 997:
                        raise VivariumConnectionError(f"Named Pipe ReadFile 失敗 ({err})")
                    handles = (ctypes.c_void_p * 2)(self._read_ev, self._cancel_ev)
                    wait = self._k32.WaitForMultipleObjects(2, handles, False, 0xFFFFFFFF)
                    if wait != 0 or self._closed:
                        self._k32.CancelIoEx(handle, ctypes.byref(ov))
                        self._k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(read_n), True)
                        return b""
                    if not self._k32.GetOverlappedResult(
                        handle, ctypes.byref(ov), ctypes.byref(read_n), False
                    ):
                        ov_err = _win_last_error()
                        if ov_err in (109, 995):
                            return b""
                        raise VivariumConnectionError(f"Named Pipe GetOverlappedResult 失敗 ({ov_err})")
                    return bytes(raw[: read_n.value])
                finally:
                    with self._io_cond:
                        self._active_io -= 1
                        if self._active_io == 0:
                            self._io_cond.notify_all()

            def write_all(self, data: bytes) -> None:
                """``_write_lock`` で直列化して ``data`` 全量を送信する。

                Args:
                    data: 送信するフレームバイト列。
                """
                with self._write_lock:
                    with self._io_cond:
                        if self._closed or self._handle is None:
                            raise VivariumConnectionError("Pipe は既に閉じられています。")
                        handle = self._handle
                        self._active_io += 1
                    try:
                        offset = 0
                        total = len(data)
                        while offset < total:
                            if self._closed:
                                raise VivariumConnectionError("書き込み中に Pipe が閉じられました。")
                            chunk = data[offset:]
                            raw = ctypes.create_string_buffer(chunk, len(chunk))
                            ov = _Overlapped()
                            ov.hEvent = self._write_ev
                            self._k32.ResetEvent(self._write_ev)
                            written = ctypes.c_uint32(0)
                            if not self._k32.WriteFile(
                                handle, raw, len(chunk), ctypes.byref(written), ctypes.byref(ov)
                            ):
                                err = _win_last_error()
                                if err != 997:
                                    raise VivariumConnectionError(f"Named Pipe WriteFile 失敗 ({err})")
                                handles = (ctypes.c_void_p * 2)(self._write_ev, self._cancel_ev)
                                wait = self._k32.WaitForMultipleObjects(2, handles, False, 0xFFFFFFFF)
                                if wait != 0 or self._closed:
                                    self._k32.CancelIoEx(handle, ctypes.byref(ov))
                                    self._k32.GetOverlappedResult(
                                        handle, ctypes.byref(ov), ctypes.byref(written), True
                                    )
                                    raise VivariumConnectionError("書き込み中に Pipe が閉じられました。")
                                if not self._k32.GetOverlappedResult(
                                    handle, ctypes.byref(ov), ctypes.byref(written), False
                                ):
                                    raise VivariumConnectionError(
                                        f"Named Pipe write 失敗 ({_win_last_error()})"
                                    )
                            offset += written.value
                    finally:
                        with self._io_cond:
                            self._active_io -= 1
                            if self._active_io == 0:
                                self._io_cond.notify_all()

            def close(self) -> None:
                """進行中 I/O の完了を待ってから全 Win32 ハンドルを安全に閉じる。"""
                with self._io_cond:
                    if self._closed:
                        return
                    self._closed = True
                    handle = self._handle
                self._k32.SetEvent(self._cancel_ev)
                if handle is not None:
                    self._k32.CancelIoEx(handle, None)
                with self._io_cond:
                    while self._active_io > 0:
                        self._io_cond.wait()
                    self._handle = None
                if handle is not None:
                    self._k32.CloseHandle(handle)
                self._k32.CloseHandle(self._cancel_ev)
                self._k32.CloseHandle(self._read_ev)
                self._k32.CloseHandle(self._write_ev)


        class _UnixSocketTransport:
            """POSIX ``AF_UNIX`` ストリームソケットトランスポート。"""

            def __init__(self, endpoint: str) -> None:
                af_unix = getattr(socket, "AF_UNIX", None)
                if af_unix is None:
                    raise VivariumConnectionError("このプラットフォームは AF_UNIX に未対応です。")
                sock = socket.socket(af_unix, socket.SOCK_STREAM)
                sock.connect(endpoint)
                self._sock: socket.socket = sock
                self._write_lock = threading.Lock()
                self._closed = False

            def read_some(self, max_bytes: int = 65536) -> bytes:
                """ソケットから最大 ``max_bytes`` バイトを受信する。

                Args:
                    max_bytes: 1 回の受信上限バイト数。

                Returns:
                    受信したバイト列。EOF・エラー時は ``b""``。
                """
                try:
                    return self._sock.recv(max_bytes)
                except OSError:
                    return b""

            def write_all(self, data: bytes) -> None:
                """``_write_lock`` で直列化してフレーム全量を送信する。

                Args:
                    data: 送信するフレームバイト列。
                """
                with self._write_lock:
                    if self._closed:
                        raise VivariumConnectionError("ソケットは既に閉じられています。")
                    self._sock.sendall(data)

            def close(self) -> None:
                """受信待機を解除してソケットを閉じる。"""
                if self._closed:
                    return
                self._closed = True
                with contextlib.suppress(OSError):
                    self._sock.shutdown(socket.SHUT_RDWR)
                self._sock.close()


        def _open_transport(endpoint: str) -> _WinOverlappedPipe | _UnixSocketTransport:
            """プラットフォームに応じた IPC トランスポートを開く。

            Args:
                endpoint: Named Pipe パスまたは Unix ソケットパス。

            Returns:
                接続済みトランスポートインスタンス。
            """
            return (
                _WinOverlappedPipe(endpoint) if sys.platform == "win32" else _UnixSocketTransport(endpoint)
            )


        def _read_lsp_frame(
            transport: _WinOverlappedPipe | _UnixSocketTransport,
            buf: bytearray,
            max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES,
        ) -> bytes | None:
            """``Content-Length`` ヘッダー付きフレーム本文を 1 件読み込む。

            Args:
                transport: 読み取り元トランスポート。
                buf: 未処理バイトを保持する受信バッファ。
                max_frame_bytes: 許可する最大ペイロード長（バイト）。

            Returns:
                フレーム本文バイト列。正常 EOF の場合は ``None``。
            """
            while True:
                sep = buf.find(b"\r\n\r\n")
                if sep != -1:
                    if sep > MAX_HEADER_BYTES:
                        raise VivariumConnectionError("LSP ヘッダーが上限を超えました。")
                    header_text = bytes(buf[:sep]).decode("ascii")
                    del buf[: sep + 4]
                    length: int | None = None
                    for line in header_text.split("\r\n"):
                        if ":" in line:
                            k, v = line.split(":", 1)
                            if k.strip().lower() == "content-length":
                                if length is not None:
                                    raise VivariumConnectionError(
                                        "重複する Content-Length ヘッダーが含まれています。"
                                    )
                                try:
                                    length = int(v.strip())
                                except ValueError as exc:
                                    raise VivariumConnectionError(
                                        "不正な Content-Length ヘッダーです。"
                                    ) from exc
                    if length is None or length < 0 or length > max_frame_bytes:
                        raise VivariumConnectionError("不正な Content-Length ヘッダーです。")
                    while len(buf) < length:
                        chunk = transport.read_some(min(max(65536, length - len(buf)), 1024 * 1024))
                        if not chunk:
                            raise VivariumConnectionError("フレーム本文受信中に切断されました。")
                        buf.extend(chunk)
                    body = bytes(buf[:length])
                    del buf[:length]
                    return body
                if len(buf) > MAX_HEADER_BYTES:
                    raise VivariumConnectionError("LSP ヘッダーが上限を超えました。")
                chunk = transport.read_some(65536)
                if not chunk:
                    if buf:
                        raise VivariumConnectionError("フレームヘッダー受信中に切断されました。")
                    return None
                buf.extend(chunk)


        class _PendingCall:
            """実行中 RPC 呼び出しの完了 Future とコールバックを保持する。"""

            def __init__(
                self,
                fut: concurrent.futures.Future[Any],
                on_progress: ProgressCallback | None,
                error_decoder: Callable[[str, Any], Exception] | None,
            ) -> None:
                self.fut = fut
                self.on_progress = on_progress
                self.error_decoder = error_decoder


        class _TxScope:
            """単一タスク／スレッドに紐づくトランザクションスコープ状態。"""

            def __init__(self, label: str, *, interactive: bool) -> None:
                self.label = label
                self.interactive = interactive
                self.tx_id: int | None = None
                self.starting = False
                self.ended = False
                self.batch_commands: list[dict[str, Any]] = []


        class RpcConnection:
            """同期 / asyncio クライアント共通の多重化 JSON-RPC 2.0 接続。"""

            def __init__(
                self,
                endpoint: str,
                token: str,
                package_name: str,
                *,
                max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES,
                max_buffered_events: int = DEFAULT_MAX_BUFFERED_EVENTS,
                event_decoders: dict[str, Callable[[Any], Any]] | None = None,
            ) -> None:
                self.endpoint = endpoint
                self.package_name = package_name
                self._max_frame_bytes = max_frame_bytes
                self._transport = _open_transport(endpoint)
                self._lock = threading.Lock()
                self._tx_cond = threading.Condition()
                self._async_tx_waiters: list[concurrent.futures.Future[None]] = []
                self._next_id = 1
                self._pending: dict[int, _PendingCall] = {}
                self._event_listeners: list[EventCallback] = []
                self._event_decoders: dict[str, Callable[[Any], Any]] = (
                    dict(event_decoders) if event_decoders is not None else {}
                )
                self._event_cond = threading.Condition()
                self._async_event_waiters: list[concurrent.futures.Future[None]] = []
                self._event_queue: queue.Queue[tuple[str, Any]] = queue.Queue(maxsize=max_buffered_events)
                # ユーザーコールバック内からの同期 RPC が _reader_thread を詰まらせないよう
                # 専用スレッドへ逃がす。
                self._cb_cond = threading.Condition()
                self._cb_next_seq = 0
                self._cb_active_seqs: set[int] = set()
                self._cb_waiters: list[tuple[int, concurrent.futures.Future[None]]] = []
                self._cb_closed = False
                self._callback_queue: queue.Queue[tuple[int, Callable[[], None]] | None] = queue.Queue(
                    maxsize=max(max_buffered_events, 256)
                )
                self._callback_sentinel_sent = False
                self._shm_sentinel_sent = False
                self._closed = False
                # GC ファイナライザからロック非取得で解放を依頼するため SimpleQueue を使用する。
                self._deferred_shm_queue: queue.SimpleQueue[str | None] = queue.SimpleQueue()
                # タスク／スレッドごとにバッチ状態を分離し、AsyncClient 並行実行での混入を防ぐ。
                self._tx_var: contextvars.ContextVar[_TxScope | None] = contextvars.ContextVar(
                    f"vivarium_tx_{id(self)}", default=None
                )
                self._active_interactive_scope: _TxScope | None = None
                self._manual_tx_tokens: dict[int, contextvars.Token[_TxScope | None]] = {}
                self._deferred_shm_thread = threading.Thread(target=self._deferred_shm_loop, daemon=True)
                self._deferred_shm_thread.start()
                self._callback_thread = threading.Thread(target=self._callback_loop, daemon=True)
                self._callback_thread.start()
                self._reader_thread = threading.Thread(target=self._read_loop, daemon=True)
                self._reader_thread.start()
                try:
                    self.call_raw(
                        "rpc.handshake",
                        {
                            "protocolVersion": PROTOCOL_VERSION,
                            "token": token,
                            "clientName": f"vivarium-sharp-python/{package_name}",
                            "clientPid": os.getpid(),
                        },
                    )
                except BaseException:
                    self.close()
                    raise

            def _send_json(self, obj: dict[str, Any]) -> None:
                """JSON-RPC オブジェクトを LSP フレーム化して送信する。

                Args:
                    obj: 送信するリクエストまたは通知辞書。
                """
                # NaN / Infinity は不正 JSON として拒否されるため送信前に即時エラー化する。
                body = json.dumps(obj, ensure_ascii=False, allow_nan=False, separators=(",", ":")).encode(
                    "utf-8"
                )
                frame = f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body
                self._transport.write_all(frame)

            def _notify_tx_waiters_locked(self) -> list[concurrent.futures.Future[None]]:
                """``_tx_cond`` 保持下で同期・非同期のトランザクション待機者を起床させる。

                Returns:
                    ロック外で ``set_result(None)`` を呼ぶべき Future 一覧。
                """
                self._tx_cond.notify_all()
                waiters = self._async_tx_waiters
                self._async_tx_waiters = []
                return waiters

            def _resolve_unit_futures(self, waiters: list[concurrent.futures.Future[None]]) -> None:
                """取り出した待機 Future 群をロック外で完了させる。

                Args:
                    waiters: 解決対象の Future 一覧。
                """
                for waiter in waiters:
                    if not waiter.done():
                        with contextlib.suppress(concurrent.futures.InvalidStateError):
                            waiter.set_result(None)

            def _notify_cb_waiters_locked(self) -> list[concurrent.futures.Future[None]]:
                """``_cb_cond`` 保持下で完了条件を満たしたコールバック待機者を抽出する。

                Returns:
                    ロック外で ``set_result(None)`` を呼ぶべき Future 一覧。
                """
                self._cb_cond.notify_all()
                if not self._cb_waiters:
                    return []
                ready: list[concurrent.futures.Future[None]] = []
                remaining: list[tuple[int, concurrent.futures.Future[None]]] = []
                min_active = min(self._cb_active_seqs) if self._cb_active_seqs else None
                for target, waiter in self._cb_waiters:
                    if self._cb_closed or min_active is None or min_active > target:
                        ready.append(waiter)
                    else:
                        remaining.append((target, waiter))
                self._cb_waiters = remaining
                return ready

            def _notify_event_waiters_locked(self) -> list[concurrent.futures.Future[None]]:
                """``_event_cond`` 保持下で非同期イベント待機者を抽出する。

                Returns:
                    ロック外で ``set_result(None)`` を呼ぶべき Future 一覧。
                """
                self._event_cond.notify_all()
                waiters = self._async_event_waiters
                self._async_event_waiters = []
                return waiters

            def _enqueue_callback(self, fn: Callable[[], None] | None) -> int:
                """専用コールバックワーカへ処理を投入する（満杯時は最古項目を破棄）。

                Args:
                    fn: 実行するコールバック。終了センチネルは ``None``。

                Returns:
                    割り当てたシーケンス番号（センチネル時は ``0``）。
                """
                cb_cond = self._cb_cond
                if fn is None:
                    while True:
                        try:
                            self._callback_queue.put_nowait(None)
                            return 0
                        except queue.Full:
                            with contextlib.suppress(queue.Empty):
                                evicted = self._callback_queue.get_nowait()
                                if evicted is not None:
                                    with cb_cond:
                                        self._cb_active_seqs.discard(evicted[0])
                                        ready = self._notify_cb_waiters_locked()
                                    self._resolve_unit_futures(ready)
                with cb_cond:
                    self._cb_next_seq += 1
                    seq = self._cb_next_seq
                    self._cb_active_seqs.add(seq)
                item = (seq, fn)
                while True:
                    try:
                        self._callback_queue.put_nowait(item)
                        return seq
                    except queue.Full:
                        with contextlib.suppress(queue.Empty):
                            evicted = self._callback_queue.get_nowait()
                            if evicted is not None:
                                with cb_cond:
                                    self._cb_active_seqs.discard(evicted[0])
                                    ready = self._notify_cb_waiters_locked()
                                self._resolve_unit_futures(ready)

            def _drain_enqueued_callbacks(self) -> None:
                """RPC 応答返却時点までに投入された進捗コールバックの完了を待機する。"""
                if threading.current_thread() is self._callback_thread:
                    return
                with self._cb_cond:
                    target = self._cb_next_seq
                    while (
                        not self._cb_closed and self._cb_active_seqs and min(self._cb_active_seqs) <= target
                    ):
                        self._cb_cond.wait()

            async def _drain_enqueued_callbacks_async(self) -> None:
                """スレッドプールを占有せずに投入済み進捗コールバック完了を待機する。"""
                if threading.current_thread() is self._callback_thread:
                    return
                with self._cb_cond:
                    target = self._cb_next_seq
                    if self._cb_closed or not self._cb_active_seqs or min(self._cb_active_seqs) > target:
                        return
                    waiter: concurrent.futures.Future[None] = concurrent.futures.Future()
                    self._cb_waiters.append((target, waiter))
                try:
                    await asyncio.wrap_future(waiter)
                finally:
                    with self._cb_cond:
                        self._cb_waiters = [entry for entry in self._cb_waiters if entry[1] is not waiter]

            def _callback_loop(self) -> None:
                """受信スレッド外で進捗／イベントコールバックを直列実行する。"""
                while True:
                    item = self._callback_queue.get()
                    if item is None:
                        with self._cb_cond:
                            self._cb_closed = True
                            ready = self._notify_cb_waiters_locked()
                        self._resolve_unit_futures(ready)
                        return
                    seq, task = item
                    try:
                        task()
                    except Exception:
                        _logger.debug("コールバック実行中に例外が発生しました。", exc_info=True)
                    finally:
                        with self._cb_cond:
                            self._cb_active_seqs.discard(seq)
                            ready = self._notify_cb_waiters_locked()
                        self._resolve_unit_futures(ready)

            def _deferred_shm_loop(self) -> None:
                """GC ファイナライザから投入された共有メモリリース ID を専用スレッドで解放する。"""
                while True:
                    lease_id = self._deferred_shm_queue.get()
                    if lease_id is None:
                        return
                    if not self._closed:
                        try:
                            self.release_shm(lease_id)
                        except (OSError, VivariumConnectionError, VivariumSharedMemoryError, RuntimeError):
                            _logger.debug(
                                "遅延共有メモリリース解放に失敗しました (lease_id=%s)。",
                                lease_id,
                                exc_info=True,
                            )

            def _read_loop(self) -> None:
                """受信フレームを応答・進捗・イベントへ振り分けるデーモンループ。"""
                buf = bytearray()
                try:
                    while not self._closed:
                        raw = _read_lsp_frame(self._transport, buf, max_frame_bytes=self._max_frame_bytes)
                        if raw is None:
                            break
                        msg = json.loads(raw.decode("utf-8"))
                        method = msg.get("method")
                        if method == "$/progress":
                            params = msg.get("params") or {}
                            req_id = params.get("id")
                            with self._lock:
                                pending = self._pending.get(req_id) if isinstance(req_id, int) else None
                            if pending is not None and pending.on_progress is not None:
                                cb = pending.on_progress
                                prog = float(params.get("progress", 0.0))
                                msg_text = str(params.get("message", ""))
                                self._enqueue_callback(lambda cb=cb, p=prog, m=msg_text: cb(p, m))
                            continue
                        if method == "rpc.event":
                            params = msg.get("params") or {}
                            topic = str(params.get("topic", ""))
                            raw_payload = params.get("payload")
                            decoder = self._event_decoders.get(topic)
                            if decoder is not None and raw_payload is not None:
                                try:
                                    payload = decoder(raw_payload)
                                except Exception:
                                    _logger.debug(
                                        "イベントペイロードのデコードに失敗しました (topic=%s)。",
                                        topic,
                                        exc_info=True,
                                    )
                                    payload = raw_payload
                            else:
                                payload = raw_payload
                            item = (topic, payload)
                            while True:
                                try:
                                    self._event_queue.put_nowait(item)
                                    break
                                except queue.Full:
                                    with contextlib.suppress(queue.Empty):
                                        self._event_queue.get_nowait()
                            with self._event_cond:
                                ev_waiters = self._notify_event_waiters_locked()
                            self._resolve_unit_futures(ev_waiters)
                            with self._lock:
                                listeners = list(self._event_listeners)
                            for cb in listeners:
                                self._enqueue_callback(lambda cb=cb, t=topic, p=payload: cb(t, p))
                            continue
                        msg_id = msg.get("id")
                        if isinstance(msg_id, int):
                            with self._lock:
                                pending = self._pending.pop(msg_id, None)
                            if pending is None or pending.fut.done():
                                continue
                            if "error" in msg and msg["error"] is not None:
                                err = msg["error"]
                                code = int(err.get("code", -32603))
                                em = str(err.get("message", "RPC error"))
                                data = err.get("data")
                                if (
                                    code == -32002
                                    and pending.error_decoder is not None
                                    and data is not None
                                ):
                                    try:
                                        decoded_exc = pending.error_decoder(em, data)
                                    except Exception:
                                        _logger.debug(
                                            "ドメインエラーのデコードに失敗しました (code=%s)。",
                                            code,
                                            exc_info=True,
                                        )
                                        decoded_exc = raise_for_rpc_error(code, em, data)
                                    pending.fut.set_exception(decoded_exc)
                                else:
                                    pending.fut.set_exception(raise_for_rpc_error(code, em, data))
                            else:
                                pending.fut.set_result(msg.get("result"))
                except Exception as exc:
                    self._fail_all(VivariumConnectionError(str(exc)))
                finally:
                    self._fail_all(VivariumConnectionError("接続が閉じられました。"))

            def _fail_all(self, exc: Exception) -> None:
                """接続を閉鎖状態にし、待機中の全 Future を例外で解決する。

                Args:
                    exc: 待機中呼び出し元へ伝播する例外。
                """
                with self._lock:
                    self._closed = True
                    sent = self._callback_sentinel_sent
                    self._callback_sentinel_sent = True
                    shm_sent = self._shm_sentinel_sent
                    self._shm_sentinel_sent = True
                    items = list(self._pending.values())
                    self._pending.clear()
                with self._tx_cond:
                    tx_waiters = self._notify_tx_waiters_locked()
                self._resolve_unit_futures(tx_waiters)
                with self._event_cond:
                    ev_waiters = self._notify_event_waiters_locked()
                self._resolve_unit_futures(ev_waiters)
                if not shm_sent:
                    self._deferred_shm_queue.put(None)
                if not sent:
                    self._enqueue_callback(None)
                for pending in items:
                    if not pending.fut.done():
                        pending.fut.set_exception(exc)

            def submit_raw(
                self,
                method: str,
                params: dict[str, Any],
                *,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
                tx_id: int | None = None,
            ) -> tuple[int, concurrent.futures.Future[Any]]:
                """JSON-RPC リクエストを送信し、ID と完了 Future を返す。

                Args:
                    method: ワイヤ RPC メソッド名。
                    params: パラメータ辞書。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。
                    tx_id: 対話型トランザクション実行時の関連トランザクション ID。

                Returns:
                    ``(request_id, result_future)`` のタプル。
                """
                fut: concurrent.futures.Future[Any] = concurrent.futures.Future()
                # _read_loop へ公開する前に RUNNING へ遷移させ、高速応答との set_running 競合を防ぐ。
                fut.set_running_or_notify_cancel()
                with self._lock:
                    if self._closed:
                        raise VivariumConnectionError("接続は既に閉じられています。")
                    req_id = self._next_id
                    self._next_id += 1
                    self._pending[req_id] = _PendingCall(fut, on_progress, error_decoder)
                payload: dict[str, Any] = {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "method": method,
                    "params": params,
                }
                if tx_id is not None:
                    payload["txId"] = tx_id
                try:
                    self._send_json(payload)
                except BaseException:
                    with self._lock:
                        self._pending.pop(req_id, None)
                    raise
                return req_id, fut

            def send_cancel(self, req_id: int) -> None:
                """実行中リクエストに対する協調キャンセル通知を送信する。

                Args:
                    req_id: キャンセル対象リクエスト ID。
                """
                if not self._closed:
                    with contextlib.suppress(OSError, VivariumConnectionError):
                        self._send_json(
                            {"jsonrpc": "2.0", "method": "$/cancelRequest", "params": {"id": req_id}}
                        )

            def call_raw(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
                tx_id: int | None = None,
            ) -> Any:
                """JSON-RPC メソッドを同期実行し、タイムアウト時はキャンセル通知を送る。

                Args:
                    method: ワイヤ RPC メソッド名。
                    params: パラメータ辞書。
                    timeout: 秒単位のタイムアウト。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。
                    tx_id: 対話型トランザクション実行時の関連トランザクション ID。

                Returns:
                    ホストから返却された ``result`` 値。
                """
                req_id, fut = self.submit_raw(
                    method,
                    params,
                    on_progress=on_progress,
                    error_decoder=error_decoder,
                    tx_id=tx_id,
                )
                try:
                    res = fut.result(timeout=timeout)
                except BaseException:
                    if not fut.done():
                        self.send_cancel(req_id)
                    raise
                if on_progress is not None:
                    self._drain_enqueued_callbacks()
                return res

            async def call_raw_async(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
                tx_id: int | None = None,
            ) -> Any:
                """スレッドプールを占有せずに JSON-RPC メソッドを非同期実行する。

                Args:
                    method: ワイヤ RPC メソッド名。
                    params: パラメータ辞書。
                    timeout: 秒単位のタイムアウト。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。
                    tx_id: 対話型トランザクション実行時の関連トランザクション ID。

                Returns:
                    ホストから返却された ``result`` 値。
                """
                req_id, fut = self.submit_raw(
                    method,
                    params,
                    on_progress=on_progress,
                    error_decoder=error_decoder,
                    tx_id=tx_id,
                )
                afut = asyncio.wrap_future(fut)
                try:
                    if timeout is not None:
                        res = await asyncio.wait_for(afut, timeout=timeout)
                    else:
                        res = await afut
                except BaseException:
                    # wait_for や task.cancel()（BaseException 派生）で即時キャンセルを送信する。
                    if not fut.done() or afut.cancelled():
                        self.send_cancel(req_id)
                    raise
                if on_progress is not None:
                    await self._drain_enqueued_callbacks_async()
                return res

            async def _wait_tx_cond_async(self, predicate: Callable[[], bool]) -> None:
                """スレッドを占有せず ``predicate`` が真になるまでトランザクション状態を待機する。

                Args:
                    predicate: ``_tx_cond`` 保持下で評価する継続解除条件。
                """
                while True:
                    with self._tx_cond:
                        if self._closed:
                            raise VivariumConnectionError("接続は既に閉じられています。")
                        if predicate():
                            return
                        waiter: concurrent.futures.Future[None] = concurrent.futures.Future()
                        self._async_tx_waiters.append(waiter)
                    try:
                        await asyncio.wrap_future(waiter)
                    finally:
                        with self._tx_cond:
                            if waiter in self._async_tx_waiters:
                                self._async_tx_waiters.remove(waiter)

            def _current_tx_scope(self) -> _TxScope | None:
                """現在のタスク／スレッドで有効なトランザクションスコープを返す。

                Returns:
                    アクティブな ``_TxScope``。スコープ外または終了済みは ``None``。
                """
                scope = self._tx_var.get()
                if scope is None or scope.ended:
                    return None
                return scope

            @property
            def in_batch_transaction(self) -> bool:
                """非対話型バッチトランザクションを記録中かどうかを返す。

                Returns:
                    バッチコマンドを記録中の場合 ``True``。
                """
                scope = self._current_tx_scope()
                return scope is not None and not scope.interactive

            def _attach_tx_scope(self, scope: _TxScope) -> contextvars.Token[_TxScope | None]:
                """現在のタスク／スレッドへトランザクションスコープを束縛する。

                Args:
                    scope: 束縛する新規スコープ。

                Returns:
                    終了時に ``_detach_tx_scope`` へ渡す ``ContextVar`` トークン。
                """
                if self._current_tx_scope() is not None:
                    raise VivariumTransactionError(-32004, "トランザクションのネストは許可されていません。")
                return self._tx_var.set(scope)

            def _detach_tx_scope(self, token: contextvars.Token[_TxScope | None]) -> None:
                """束縛していたトランザクションスコープを解除する。

                Args:
                    token: ``_attach_tx_scope`` が返したトークン。
                """
                self._tx_var.reset(token)

            def _release_aborted_tx_scope(self, scope: _TxScope) -> None:
                """開始中断された対話型トランザクションスコープを解放して待機者を起床させる。

                Args:
                    scope: 解放対象のトランザクションスコープ。
                """
                with self._tx_cond:
                    scope.starting = False
                    scope.ended = True
                    if self._active_interactive_scope is scope:
                        self._active_interactive_scope = None
                    tx_waiters = self._notify_tx_waiters_locked()
                self._resolve_unit_futures(tx_waiters)

            def _handle_aborted_tx_begin(
                self,
                scope: _TxScope,
                req_id: int,
                fut: concurrent.futures.Future[Any],
            ) -> None:
                """``rpc.tx.begin`` 中断時の協調キャンセルと入れ違い開始時の自動ロールバックを行う。

                Args:
                    scope: 中断された対話型トランザクションスコープ。
                    req_id: ``rpc.tx.begin`` のリクエスト ID。
                    fut: ``rpc.tx.begin`` の応答 Future。
                """
                self.send_cancel(req_id)

                def _on_begin_done(done_fut: concurrent.futures.Future[Any]) -> None:
                    """``rpc.tx.begin`` 応答確定後に必要に応じてロールバック完了を待ってロックを解放する。

                    Args:
                        done_fut: 完了した ``rpc.tx.begin`` の Future。
                    """
                    tx_id: int | None = None
                    with contextlib.suppress(BaseException):
                        res = done_fut.result()
                        if isinstance(res, dict) and "txId" in res:
                            tx_id = int(res["txId"])
                    if tx_id is not None and not self._closed:
                        try:
                            _, rb_fut = self.submit_raw("rpc.tx.rollback", {}, tx_id=tx_id)
                        except BaseException:
                            self._release_aborted_tx_scope(scope)
                            return
                        rb_fut.add_done_callback(lambda _f: self._release_aborted_tx_scope(scope))
                        return
                    self._release_aborted_tx_scope(scope)

                fut.add_done_callback(_on_begin_done)

            def _start_tx_scope(self, scope: _TxScope) -> None:
                """対話型トランザクションの場合にホストへ ``rpc.tx.begin`` を送信し ``txId`` を保存する。

                Args:
                    scope: 開始対象のトランザクションスコープ。
                """
                if not scope.interactive:
                    return
                with self._tx_cond:
                    while self._active_interactive_scope is not None:
                        self._tx_cond.wait()
                    scope.starting = True
                    self._active_interactive_scope = scope
                try:
                    req_id, fut = self.submit_raw("rpc.tx.begin", {"label": scope.label})
                except BaseException:
                    self._release_aborted_tx_scope(scope)
                    raise
                try:
                    raw = fut.result()
                    if isinstance(raw, dict) and "txId" in raw:
                        scope.tx_id = int(raw["txId"])
                except BaseException:
                    self._handle_aborted_tx_begin(scope, req_id, fut)
                    raise
                with self._tx_cond:
                    scope.starting = False
                    tx_waiters = self._notify_tx_waiters_locked()
                self._resolve_unit_futures(tx_waiters)

            async def _start_tx_scope_async(self, scope: _TxScope) -> None:
                """スレッドを占有せず対話型トランザクションを開始して ``txId`` を保存する。

                Args:
                    scope: 開始対象のトランザクションスコープ。
                """
                if not scope.interactive:
                    return
                while True:
                    await self._wait_tx_cond_async(lambda: self._active_interactive_scope is None)
                    with self._tx_cond:
                        if self._closed:
                            raise VivariumConnectionError("接続は既に閉じられています。")
                        if self._active_interactive_scope is None:
                            scope.starting = True
                            self._active_interactive_scope = scope
                            break
                try:
                    req_id, fut = self.submit_raw("rpc.tx.begin", {"label": scope.label})
                except BaseException:
                    self._release_aborted_tx_scope(scope)
                    raise
                try:
                    raw = await asyncio.wrap_future(fut)
                    if isinstance(raw, dict) and "txId" in raw:
                        scope.tx_id = int(raw["txId"])
                except BaseException:
                    self._handle_aborted_tx_begin(scope, req_id, fut)
                    raise
                with self._tx_cond:
                    scope.starting = False
                    tx_waiters = self._notify_tx_waiters_locked()
                self._resolve_unit_futures(tx_waiters)

            def _finish_tx_scope(self, scope: _TxScope, *, commit: bool) -> Any:
                """スコープを終了し、対話型 commit/rollback またはバッチ一括送信を行う。

                Args:
                    scope: 終了対象のトランザクションスコープ。
                    commit: コミットする場合 ``True``、ロールバックする場合 ``False``。

                Returns:
                    ホスト応答辞書または ``None``。
                """
                with self._tx_cond:
                    while scope.starting:
                        self._tx_cond.wait()
                    if scope.ended:
                        return None
                    scope.ended = True
                    tx_id = scope.tx_id
                    cmds = list(scope.batch_commands)
                    scope.batch_commands.clear()
                if scope.interactive:
                    try:
                        return self.call_raw(
                            "rpc.tx.commit" if commit else "rpc.tx.rollback",
                            {},
                            tx_id=tx_id,
                        )
                    finally:
                        with self._tx_cond:
                            if self._active_interactive_scope is scope:
                                self._active_interactive_scope = None
                            tx_waiters = self._notify_tx_waiters_locked()
                        self._resolve_unit_futures(tx_waiters)
                if commit and cmds:
                    return self.call_raw(
                        "rpc.batch_transaction",
                        {"label": scope.label, "commands": cmds},
                    )
                return None

            async def _finish_tx_scope_async(self, scope: _TxScope, *, commit: bool) -> Any:
                """スレッドを占有せずスコープを終了し、commit/rollback またはバッチ送信を行う。

                Args:
                    scope: 終了対象のトランザクションスコープ。
                    commit: コミットする場合 ``True``、ロールバックする場合 ``False``。

                Returns:
                    ホスト応答辞書または ``None``。
                """
                while True:
                    await self._wait_tx_cond_async(lambda: not scope.starting)
                    with self._tx_cond:
                        if scope.starting:
                            continue
                        if scope.ended:
                            return None
                        scope.ended = True
                        tx_id = scope.tx_id
                        cmds = list(scope.batch_commands)
                        scope.batch_commands.clear()
                        break
                if scope.interactive:
                    try:
                        return await self.call_raw_async(
                            "rpc.tx.commit" if commit else "rpc.tx.rollback",
                            {},
                            tx_id=tx_id,
                        )
                    finally:
                        with self._tx_cond:
                            if self._active_interactive_scope is scope:
                                self._active_interactive_scope = None
                            tx_waiters = self._notify_tx_waiters_locked()
                        self._resolve_unit_futures(tx_waiters)
                if commit and cmds:
                    return await self.call_raw_async(
                        "rpc.batch_transaction",
                        {"label": scope.label, "commands": cmds},
                    )
                return None

            def _wait_if_other_interactive_tx(self) -> None:
                """他タスク／他スレッドの対話型トランザクション完了を待機する。"""
                with self._tx_cond:
                    while self._active_interactive_scope is not None:
                        self._tx_cond.wait()

            def invoke_command(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                """コマンドを即時実行するか、バッチトランザクション中はバッファに積む。

                Args:
                    method: ワイヤコマンド名。
                    params: パラメータ辞書。
                    timeout: 秒単位のタイムアウト。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。

                Returns:
                    即時実行時は戻り値、バッチ記録中は ``None``。
                """
                scope = self._current_tx_scope()
                if scope is not None:
                    if not scope.interactive:
                        scope.batch_commands.append({"method": method, "params": params})
                        return None
                    with self._tx_cond:
                        while scope.starting:
                            self._tx_cond.wait()
                        tx_id = scope.tx_id
                    if tx_id is None:
                        raise VivariumTransactionError(
                            -32004, "対話型トランザクションは既に終了しています。"
                        )
                    return self.call_raw(
                        method,
                        params,
                        timeout=timeout,
                        on_progress=on_progress,
                        error_decoder=error_decoder,
                        tx_id=tx_id,
                    )

                self._wait_if_other_interactive_tx()
                return self.call_raw(
                    method,
                    params,
                    timeout=timeout,
                    on_progress=on_progress,
                    error_decoder=error_decoder,
                )

            def invoke_query(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                """読み取り専用クエリを実行する（バッチトランザクション中は拒否）。

                Args:
                    method: ワイヤクエリ名。
                    params: パラメータ辞書。
                    timeout: 秒単位のタイムアウト。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。

                Returns:
                    ホストから返却された ``result`` 値。
                """
                scope = self._current_tx_scope()
                if scope is not None:
                    if not scope.interactive:
                        raise VivariumTransactionError(
                            -32004,
                            "バッチトランザクション内ではクエリを実行できません。"
                            "interactive=True を使用してください。",
                        )
                    with self._tx_cond:
                        while scope.starting:
                            self._tx_cond.wait()
                        tx_id = scope.tx_id
                    if tx_id is None:
                        raise VivariumTransactionError(
                            -32004, "対話型トランザクションは既に終了しています。"
                        )
                    return self.call_raw(
                        method,
                        params,
                        timeout=timeout,
                        on_progress=on_progress,
                        error_decoder=error_decoder,
                        tx_id=tx_id,
                    )

                self._wait_if_other_interactive_tx()
                return self.call_raw(
                    method,
                    params,
                    timeout=timeout,
                    on_progress=on_progress,
                    error_decoder=error_decoder,
                )

            async def invoke_command_async(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                """スレッドを占有せずコマンドを非同期実行するか、バッチ中に記録する。

                Args:
                    method: ワイヤコマンド名。
                    params: パラメータ辞書。
                    timeout: 秒単位のタイムアウト。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。

                Returns:
                    即時実行時は戻り値、バッチ記録中は ``None``。
                """
                scope = self._current_tx_scope()
                if scope is not None:
                    if not scope.interactive:
                        scope.batch_commands.append({"method": method, "params": params})
                        return None
                    await self._wait_tx_cond_async(lambda: not scope.starting)
                    with self._tx_cond:
                        tx_id = scope.tx_id
                    if tx_id is None:
                        raise VivariumTransactionError(
                            -32004, "対話型トランザクションは既に終了しています。"
                        )
                    return await self.call_raw_async(
                        method,
                        params,
                        timeout=timeout,
                        on_progress=on_progress,
                        error_decoder=error_decoder,
                        tx_id=tx_id,
                    )

                await self._wait_tx_cond_async(lambda: self._active_interactive_scope is None)
                return await self.call_raw_async(
                    method,
                    params,
                    timeout=timeout,
                    on_progress=on_progress,
                    error_decoder=error_decoder,
                )

            async def invoke_query_async(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                """スレッドを占有せず読み取り専用クエリを非同期実行する。

                Args:
                    method: ワイヤクエリ名。
                    params: パラメータ辞書。
                    timeout: 秒単位のタイムアウト。
                    on_progress: 進捗通知コールバック。
                    error_decoder: 型付きドメインエラー復元関数。

                Returns:
                    ホストから返却された ``result`` 値。
                """
                scope = self._current_tx_scope()
                if scope is not None:
                    if not scope.interactive:
                        raise VivariumTransactionError(
                            -32004,
                            "バッチトランザクション内ではクエリを実行できません。"
                            "interactive=True を使用してください。",
                        )
                    await self._wait_tx_cond_async(lambda: not scope.starting)
                    with self._tx_cond:
                        tx_id = scope.tx_id
                    if tx_id is None:
                        raise VivariumTransactionError(
                            -32004, "対話型トランザクションは既に終了しています。"
                        )
                    return await self.call_raw_async(
                        method,
                        params,
                        timeout=timeout,
                        on_progress=on_progress,
                        error_decoder=error_decoder,
                        tx_id=tx_id,
                    )

                await self._wait_tx_cond_async(lambda: self._active_interactive_scope is None)
                return await self.call_raw_async(
                    method,
                    params,
                    timeout=timeout,
                    on_progress=on_progress,
                    error_decoder=error_decoder,
                )

            def begin_tx(self, label: str, *, interactive: bool) -> None:
                """バッチまたは対話型トランザクションを開始する。

                Args:
                    label: トランザクションラベル。
                    interactive: 対話型モードの場合 ``True``。
                """
                scope = _TxScope(label, interactive=interactive)
                token = self._attach_tx_scope(scope)
                try:
                    self._start_tx_scope(scope)
                except BaseException:
                    self._detach_tx_scope(token)
                    raise
                # 直接呼び出し（begin_tx / end_tx）用にスコープとトークンを紐づけておく。
                self._manual_tx_tokens[id(scope)] = token

            def end_tx(self, *, commit: bool) -> Any:
                """現在のトランザクションをコミットまたはロールバックする。

                Args:
                    commit: コミットする場合 ``True``、ロールバックする場合 ``False``。

                Returns:
                    ホスト応答辞書または ``None``。
                """
                scope = self._current_tx_scope()
                if scope is None:
                    return None
                token = self._manual_tx_tokens.pop(id(scope), None)
                try:
                    return self._finish_tx_scope(scope, commit=commit)
                finally:
                    if token is not None:
                        self._detach_tx_scope(token)

            def _make_shm_releaser(self) -> Callable[[str], bool]:
                """``self`` を循環参照で保持しない弱参照リース解放コールバックを返す。

                Returns:
                    リース ID を受け取って解放を試みる関数。
                """
                conn_ref = weakref.ref(self)

                def _release(lease_id: str) -> bool:
                    """接続生存中のみホストへリース解放要求を送る。

                    Args:
                        lease_id: 解放対象リース ID。

                    Returns:
                        解放に成功した場合 ``True``。
                    """
                    conn = conn_ref()
                    return False if conn is None else conn._auto_release_shm(lease_id)

                return _release

            def _make_deferred_shm_releaser(self) -> Callable[[str], bool]:
                """GC ファイナライザからロック非取得で呼べる遅延リース解放関数を作成する。

                Returns:
                    ``SimpleQueue`` へ解放対象リース ID を投入する弱参照クロージャ。
                """
                conn_ref = weakref.ref(self)
                q = self._deferred_shm_queue

                def _enqueue_release(lease_id: str) -> bool:
                    """接続生存中のみ遅延解放キューへリース ID を積む。

                    Args:
                        lease_id: 解放対象リース ID。

                    Returns:
                        投入に成功した場合 ``True``。
                    """
                    conn = conn_ref()
                    if conn is None or conn._closed:
                        return False
                    q.put(lease_id)
                    return True

                return _enqueue_release

            def alloc_blob(self, byte_length: int, *, read_only: bool = False) -> SharedBlob:
                """セッション所有の共有メモリバイトバッファを確保する。

                Args:
                    byte_length: 確保するバイト長。
                    read_only: 読み取り専用フラグ。

                Returns:
                    コンテキストマネージャー対応の ``SharedBlob``。
                """
                raw = self.call_raw(
                    "rpc.shm.alloc",
                    {"kind": "blob", "byteLength": int(byte_length), "readOnly": read_only},
                )
                return SharedBlob(
                    BlobRef.from_wire(raw),
                    release_fn=self._make_shm_releaser(),
                    deferred_release_fn=self._make_deferred_shm_releaser(),
                )

            def alloc_tensor(
                self,
                shape: list[int] | tuple[int, ...],
                dtype: str = "f32",
                *,
                read_only: bool = False,
            ) -> SharedTensor:
                """セッション所有の DLPack 共有メモリテンソルを確保する。

                Args:
                    shape: 各次元の要素数。
                    dtype: 標準要素型名。
                    read_only: 読み取り専用フラグ。

                Returns:
                    コンテキストマネージャー対応の ``SharedTensor``。
                """
                raw = self.call_raw(
                    "rpc.shm.alloc",
                    {
                        "kind": "tensor",
                        "dtype": dtype,
                        "shape": [int(d) for d in shape],
                        "readOnly": read_only,
                    },
                )
                return SharedTensor(
                    TensorRef.from_wire(raw),
                    release_fn=self._make_shm_releaser(),
                    deferred_release_fn=self._make_deferred_shm_releaser(),
                )

            async def alloc_blob_async(self, byte_length: int, *, read_only: bool = False) -> SharedBlob:
                """スレッドを占有せずセッション所有の共有メモリバイトバッファを確保する。

                Args:
                    byte_length: 確保するバイト長。
                    read_only: 読み取り専用フラグ。

                Returns:
                    コンテキストマネージャー対応の ``SharedBlob``。
                """
                raw = await self.call_raw_async(
                    "rpc.shm.alloc",
                    {"kind": "blob", "byteLength": int(byte_length), "readOnly": read_only},
                )
                return SharedBlob(
                    BlobRef.from_wire(raw),
                    release_fn=self._make_shm_releaser(),
                    deferred_release_fn=self._make_deferred_shm_releaser(),
                )

            async def alloc_tensor_async(
                self,
                shape: list[int] | tuple[int, ...],
                dtype: str = "f32",
                *,
                read_only: bool = False,
            ) -> SharedTensor:
                """スレッドを占有せずセッション所有の DLPack 共有メモリテンソルを確保する。

                Args:
                    shape: 各次元の要素数。
                    dtype: 標準要素型名。
                    read_only: 読み取り専用フラグ。

                Returns:
                    コンテキストマネージャー対応の ``SharedTensor``。
                """
                raw = await self.call_raw_async(
                    "rpc.shm.alloc",
                    {
                        "kind": "tensor",
                        "dtype": dtype,
                        "shape": [int(d) for d in shape],
                        "readOnly": read_only,
                    },
                )
                return SharedTensor(
                    TensorRef.from_wire(raw),
                    release_fn=self._make_shm_releaser(),
                    deferred_release_fn=self._make_deferred_shm_releaser(),
                )

            def open_blob(self, ref: BlobRef, *, release: bool | None = None) -> SharedBlob:
                """既存の ``BlobRef`` をゼロコピーで開く。

                Args:
                    ref: ホストから受け取った記述子。
                    release: クローズ時のリース解放有無。

                Returns:
                    コンテキストマネージャー対応の ``SharedBlob``。
                """
                should_release = ref.session_owned if release is None else release
                return SharedBlob(
                    ref,
                    release_fn=self._make_shm_releaser() if should_release else None,
                    deferred_release_fn=self._make_deferred_shm_releaser() if should_release else None,
                )

            def open_tensor(self, ref: TensorRef, *, release: bool | None = None) -> SharedTensor:
                """既存の ``TensorRef`` をゼロコピーで開く。

                Args:
                    ref: ホストから受け取ったテンソル記述子。
                    release: クローズ時のリース解放有無。

                Returns:
                    コンテキストマネージャー対応の ``SharedTensor``。
                """
                should_release = ref.blob.session_owned if release is None else release
                return SharedTensor(
                    ref,
                    release_fn=self._make_shm_releaser() if should_release else None,
                    deferred_release_fn=self._make_deferred_shm_releaser() if should_release else None,
                )

            def _auto_release_shm(self, lease_id: str) -> bool:
                """ファイナライザ経路でも安全に呼べるベストエフォートリース解放。

                Args:
                    lease_id: 解放対象リース ID。

                Returns:
                    解放要求を送信または完了した場合 ``True``、切断済みやエラー時 ``False``。
                """
                # _reader_thread 上や _lock 保持中の再入で自己デッドロックしないようキューへ逃がす。
                if threading.current_thread() is self._reader_thread or self._lock.locked():
                    if self._closed:
                        return False
                    self._deferred_shm_queue.put(lease_id)
                    return True
                try:
                    return self.release_shm(lease_id)
                except (OSError, VivariumConnectionError, VivariumSharedMemoryError, RuntimeError):
                    return False

            def release_shm(self, lease_id: str) -> bool:
                """ホスト側へセッション所有リースの解放を要求する。

                Args:
                    lease_id: 解放対象リース ID。

                Returns:
                    ホストが解放した場合 ``True``。
                """
                raw = self.call_raw("rpc.shm.release", {"leaseId": lease_id})
                return bool(raw.get("released", False)) if isinstance(raw, dict) else False

            def add_event_listener(self, cb: EventCallback) -> Callable[[], None]:
                """イベントコールバックを登録し、解除関数を返す。

                Args:
                    cb: ``(topic, payload)`` を受け取るコールバック。

                Returns:
                    登録解除用の関数。
                """
                with self._lock:
                    self._event_listeners.append(cb)

                def _unsubscribe() -> None:
                    """イベントリスナーの登録を解除する。"""
                    self.remove_event_listener(cb)

                return _unsubscribe

            def remove_event_listener(self, cb: EventCallback) -> bool:
                """登録済みイベントコールバックを解除する。

                Args:
                    cb: 解除対象のコールバック。

                Returns:
                    解除できた場合 ``True``。
                """
                with self._lock:
                    try:
                        self._event_listeners.remove(cb)
                        return True
                    except ValueError:
                        return False

            def poll_event(self, timeout: float | None = 0.0) -> tuple[str, Any] | None:
                """受信済みイベントを 1 件取り出す。

                Args:
                    timeout: 待機秒数（``0`` は非ブロッキング、``None`` は無期限）。

                Returns:
                    ``(topic, payload)`` タプル。未着時は ``None``。
                """
                try:
                    if timeout is None:
                        return self._event_queue.get()
                    if timeout <= 0:
                        return self._event_queue.get_nowait()
                    return self._event_queue.get(timeout=timeout)
                except queue.Empty:
                    return None

            async def poll_event_async(self, timeout: float | None = 0.0) -> tuple[str, Any] | None:
                """スレッドを占有せずに受信済みイベントを 1 件取り出す。

                Args:
                    timeout: 待機秒数（``0`` は非ブロッキング、``None`` は無期限）。

                Returns:
                    ``(topic, payload)`` タプル。タイムアウトまたは切断済み空キュー時は ``None``。
                """
                try:
                    return self._event_queue.get_nowait()
                except queue.Empty:
                    pass
                if timeout is not None and timeout <= 0:
                    return None
                deadline = None if timeout is None else time.monotonic() + timeout
                while True:
                    with self._event_cond:
                        try:
                            return self._event_queue.get_nowait()
                        except queue.Empty:
                            pass
                        if self._closed:
                            return None
                        waiter: concurrent.futures.Future[None] = concurrent.futures.Future()
                        self._async_event_waiters.append(waiter)
                    try:
                        if deadline is None:
                            await asyncio.wrap_future(waiter)
                        else:
                            remaining = deadline - time.monotonic()
                            if remaining <= 0:
                                return None
                            await asyncio.wait_for(asyncio.wrap_future(waiter), timeout=remaining)
                    except TimeoutError:
                        return None
                    finally:
                        with self._event_cond:
                            if waiter in self._async_event_waiters:
                                self._async_event_waiters.remove(waiter)

            def close(self) -> None:
                """トランスポートを閉じて待機中の呼び出しを失敗させる。"""
                with self._lock:
                    self._closed = True
                self._transport.close()
                self._fail_all(VivariumConnectionError("接続が閉じられました。"))


        class TransactionContext:
            """同期バッチ／対話型トランザクション用コンテキストマネージャー。"""

            def __init__(self, conn: RpcConnection, label: str, *, interactive: bool) -> None:
                self._conn = conn
                self._label = label
                self._interactive = interactive
                self._scope: _TxScope | None = None
                self._token: contextvars.Token[_TxScope | None] | None = None

            def __enter__(self) -> Self:
                scope = _TxScope(self._label, interactive=self._interactive)
                token = self._conn._attach_tx_scope(scope)
                try:
                    self._conn._start_tx_scope(scope)
                except BaseException:
                    self._conn._detach_tx_scope(token)
                    raise
                self._scope = scope
                self._token = token
                return self

            def __exit__(
                self,
                exc_type: type[BaseException] | None,
                _exc: BaseException | None,
                _tb: TracebackType | None,
            ) -> None:
                scope = self._scope
                token = self._token
                self._scope = None
                self._token = None
                if scope is None:
                    return
                try:
                    if exc_type is None:
                        self._conn._finish_tx_scope(scope, commit=True)
                    else:
                        # 元のユーザー例外をロールバック競合（-32004）や切断エラーで上書きしない。
                        with contextlib.suppress(VivariumTransactionError, VivariumConnectionError):
                            self._conn._finish_tx_scope(scope, commit=False)
                finally:
                    if token is not None:
                        self._conn._detach_tx_scope(token)


        class AsyncTransactionContext:
            """非同期（asyncio）バッチ／対話型トランザクション用コンテキストマネージャー。"""

            def __init__(self, conn: RpcConnection, label: str, *, interactive: bool) -> None:
                self._conn = conn
                self._label = label
                self._interactive = interactive
                self._scope: _TxScope | None = None
                self._token: contextvars.Token[_TxScope | None] | None = None

            async def __aenter__(self) -> Self:
                scope = _TxScope(self._label, interactive=self._interactive)
                token = self._conn._attach_tx_scope(scope)
                try:
                    await self._conn._start_tx_scope_async(scope)
                except BaseException:
                    self._conn._detach_tx_scope(token)
                    raise
                self._scope = scope
                self._token = token
                return self

            async def __aexit__(
                self,
                exc_type: type[BaseException] | None,
                _exc: BaseException | None,
                _tb: TracebackType | None,
            ) -> None:
                scope = self._scope
                token = self._token
                self._scope = None
                self._token = None
                if scope is None:
                    return
                try:
                    if exc_type is None:
                        await self._conn._finish_tx_scope_async(scope, commit=True)
                    else:
                        with contextlib.suppress(VivariumTransactionError, VivariumConnectionError):
                            await self._conn._finish_tx_scope_async(scope, commit=False)
                finally:
                    if token is not None:
                        self._conn._detach_tx_scope(token)

        """";
}
