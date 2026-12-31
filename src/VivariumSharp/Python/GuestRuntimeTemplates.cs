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
        # 生成ファイル: VivariumSharp Python ゲスト SDK エラー定義
        from __future__ import annotations

        from typing import Any


        class VivariumError(Exception):
            """VivariumSharp Python クライアント例外の基底クラス。"""


        class VivariumRpcError(VivariumError):
            """ホストから返却された構造化 JSON-RPC 2.0 エラー。"""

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
            """契約で宣言された型付きドメインエラーの基底クラス。"""

            def __init__(self, message: str, detail: Any, data: Any = None) -> None:
                super().__init__(-32002, message, data)
                self.detail = detail


        def raise_for_rpc_error(code: int, message: str, data: Any = None) -> VivariumRpcError:
            """JSON-RPC エラーコードに対応する例外インスタンスを生成します。"""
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
        # 生成ファイル: VivariumSharp Python ゲスト SDK ゼロコピー共有メモリ・DLPack 実装
        from __future__ import annotations

        import ctypes
        import mmap
        import sys
        import threading
        import weakref
        from collections.abc import Callable
        from dataclasses import dataclass
        from typing import Any, Self, cast

        from ._errors import VivariumSharedMemoryError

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
                """JSON-RPC 送信用の辞書へ変換します。"""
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
                """JSON-RPC 辞書から BlobRef を復元します。"""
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
                """JSON-RPC 送信用の辞書へ変換します。"""
                return {
                    "blob": self.blob.to_wire(),
                    "dtype": self.dtype,
                    "shape": list(self.shape),
                    "byteStrides": list(self.byte_strides),
                }

            @classmethod
            def from_wire(cls, raw: dict[str, Any]) -> TensorRef:
                """JSON-RPC 辞書から TensorRef を復元します。"""
                return cls(
                    blob=BlobRef.from_wire(raw["blob"]),
                    dtype=str(raw["dtype"]),
                    shape=[int(x) for x in raw["shape"]],
                    byte_strides=[int(x) for x in raw["byteStrides"]],
                )


        class _PyBuffer(ctypes.Structure):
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
            pb = _PyBuffer()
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
            _fields_ = [("device_type", ctypes.c_int32), ("device_id", ctypes.c_int32)]


        class _DLDataType(ctypes.Structure):
            _fields_ = [("code", ctypes.c_uint8), ("bits", ctypes.c_uint8), ("lanes", ctypes.c_uint16)]


        class _DLTensor(ctypes.Structure):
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
            pass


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

        _LIVE_DLPACK_LOCK = threading.Lock()
        _LIVE_DLPACK_OWNERS: dict[int, tuple[Any, Any, Any, memoryview]] = {}


        def _pop_dlpack_owner(addr: int) -> None:
            with _LIVE_DLPACK_LOCK:
                entry = _LIVE_DLPACK_OWNERS.pop(addr, None)
            if entry is not None:
                _managed, _shape, _strides, mv = entry
                mv.release()


        @_DeleterFn
        def _dlpack_deleter(ptr: Any) -> None:
            if not ptr:
                return
            addr = ctypes.cast(ptr, ctypes.c_void_p).value
            if addr is not None:
                _pop_dlpack_owner(addr)


        @_PYCAPSULE_DESTRUCTOR
        def _pycapsule_destructor(capsule_ptr: int | None) -> None:
            if not capsule_ptr:
                return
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
            mm_obj = mm_ref()
            if mm_obj is not None:
                try:
                    mm_obj.close()
                except BufferError:
                    return
            if file_obj is not None:
                try:
                    file_obj.close()
                except OSError:
                    pass
            if release_fn is not None:
                release_fn(lease_id)


        def _validate_blob_ref(ref: BlobRef) -> None:
            if ref.offset_bytes < 0 or ref.byte_length < 0:
                raise VivariumSharedMemoryError(-32005, "BlobRef の境界値が不正です。")
            if ref.map_kind == "win_named":
                if sys.platform != "win32":
                    raise VivariumSharedMemoryError(-32005, "win_named は Windows 専用です。")
            elif ref.map_kind != "file":
                raise VivariumSharedMemoryError(-32005, f"未対応の mapKind: '{ref.map_kind}'")


        def _validate_tensor_ref(ref: TensorRef) -> int:
            info = _DTYPE_INFO.get(ref.dtype)
            if info is None:
                raise VivariumSharedMemoryError(-32005, f"未対応の dtype: '{ref.dtype}'")
            itemsize = info[0]
            _validate_blob_ref(ref.blob)
            if len(ref.byte_strides) != len(ref.shape):
                raise VivariumSharedMemoryError(-32005, "byte_strides と shape の次元数が一致しません。")
            for dim in ref.shape:
                if dim < 0:
                    raise VivariumSharedMemoryError(-32005, f"負のテンソル次元: {dim}")
            for stride in ref.byte_strides:
                if stride < 0 or stride % itemsize != 0:
                    raise VivariumSharedMemoryError(-32005, f"不正な byte_stride: {stride}")
            if 0 not in ref.shape:
                max_offset = sum((dim - 1) * stride for dim, stride in zip(ref.shape, ref.byte_strides, strict=True) if dim > 1)
                if max_offset + itemsize > ref.blob.byte_length:
                    raise VivariumSharedMemoryError(-32005, "テンソル領域が BlobRef.byte_length を超過しています。")
            return itemsize


        def _open_mmap(ref: BlobRef) -> tuple[mmap.mmap, Any]:
            _validate_blob_ref(ref)
            total = ref.offset_bytes + ref.byte_length
            try:
                if ref.map_kind == "win_named":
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
                raise VivariumSharedMemoryError(-32005, f"共有メモリのマップに失敗しました: {exc}") from exc


        def _is_c_contiguous(shape: list[int], byte_strides: list[int], itemsize: int) -> bool:
            expected = itemsize
            for dim, stride in zip(reversed(shape), reversed(byte_strides), strict=True):
                if dim > 1 and stride != expected:
                    return False
                expected *= dim
            return True


        class SharedBlob:
            """コンテキストマネージャー対応のゼロコピー共有メモリバイトビュー。"""

            def __init__(self, ref: BlobRef, release_fn: Callable[[str], object] | None = None) -> None:
                _validate_blob_ref(ref)
                self.ref = ref
                self._release_fn = release_fn
                if ref.byte_length == 0:
                    self._mm: mmap.mmap | None = None
                    self._file: Any = None
                else:
                    self._mm, self._file = _open_mmap(ref)
                self._closed = False
                self._release_on_exit = release_fn is not None

            def as_memoryview(self) -> memoryview:
                """論理範囲全体を指すゼロコピー memoryview を返します。"""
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
                """バッファ全体を bytes として読み出します。"""
                with self.as_memoryview() as mv:
                    return mv.tobytes()

            def write_bytes(self, data: bytes | bytearray | memoryview) -> None:
                """先頭からバイト列を書き込みます。"""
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
                """書き込み内容を OS マッピングへフラッシュします。"""
                if not self._closed and self._mm is not None and not self.ref.read_only:
                    self._mm.flush()

            def close(self, *, release: bool | None = None) -> None:
                """マッピングを閉じ、必要に応じてホストリースを解放します。"""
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
                    weakref.finalize(
                        mm,
                        _finalize_deferred_blob,
                        weakref.ref(mm),
                        file_obj,
                        release_fn,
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

            def __init__(self, ref: TensorRef, release_fn: Callable[[str], object] | None = None) -> None:
                _validate_tensor_ref(ref)
                self.ref = ref
                self._blob = SharedBlob(ref.blob, release_fn=release_fn)
                self._closed = False

            @property
            def __array_interface__(self) -> dict[str, Any]:
                """NumPy v3 array interface を返します。"""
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
                """DLPack デバイス情報 (kDLCPU, 0) を返します。"""
                return (1, 0)

            def __dlpack__(self, *, stream: Any = None) -> Any:
                """ゼロコピーの dltensor PyCapsule をエクスポートします。"""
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
                    shape=ctypes.cast(c_shape, ctypes.POINTER(ctypes.c_int64)) if ndim > 0 else None,
                    strides=ctypes.cast(c_strides, ctypes.POINTER(ctypes.c_int64)) if ndim > 0 else None,
                    byte_offset=0,
                )
                managed.manager_ctx = None
                managed.deleter = _dlpack_deleter
                ptr = ctypes.byref(managed)
                addr = ctypes.addressof(managed)
                with _LIVE_DLPACK_LOCK:
                    _LIVE_DLPACK_OWNERS[addr] = (managed, c_shape, c_strides, mv)
                try:
                    return _PyCapsule_New(ctypes.cast(ptr, ctypes.c_void_p), b"dltensor", _pycapsule_destructor)
                except Exception:
                    _pop_dlpack_owner(addr)
                    raise

            def as_memoryview(self) -> memoryview:
                """型・形状付きのゼロコピー memoryview を返します。"""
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
                """NumPy ndarray のゼロコピービューを生成します（numpy 導入時）。"""
                import numpy as np  # type: ignore[import-not-found]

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
                """書き込み内容を OS マッピングへフラッシュします。"""
                self._blob.flush()

            def close(self, *, release: bool | None = None) -> None:
                """テンソルビューを閉じ、必要に応じてホストリースを解放します。"""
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
        # 生成ファイル: VivariumSharp Python ゲスト SDK 通信ランタイム（外部 PyPI 依存ゼロ）
        from __future__ import annotations

        import asyncio
        import concurrent.futures
        import contextlib
        import ctypes
        import getpass
        import json
        import os
        import queue
        import socket
        import sys
        import tempfile
        import threading
        import time
        import weakref
        from collections.abc import Callable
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
        DEFAULT_MAX_FRAME_BYTES = 64 * 1024 * 1024
        MAX_HEADER_BYTES = 16 * 1024
        DEFAULT_MAX_BUFFERED_EVENTS = 4096
        ProgressCallback = Callable[[float, str], None]
        EventCallback = Callable[[str, Any], None]
        _WIN32_KERNEL32_CACHE: Any = None
        _WIN32_KERNEL32_LOCK = threading.Lock()


        def _get_win32_kernel32() -> Any:
            global _WIN32_KERNEL32_CACHE
            if sys.platform != "win32":
                raise VivariumConnectionError("Windows 専用 API が非 Windows 環境で呼び出されました。")
            with _WIN32_KERNEL32_LOCK:
                if _WIN32_KERNEL32_CACHE is not None:
                    return _WIN32_KERNEL32_CACHE
                k32 = ctypes.WinDLL("kernel32", use_last_error=True)
                k32.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
                k32.OpenProcess.restype = ctypes.c_void_p
                k32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32)]
                k32.GetExitCodeProcess.restype = ctypes.c_int
                k32.CreateFileW.argtypes = [
                    ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
                    ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p,
                ]
                k32.CreateFileW.restype = ctypes.c_void_p
                k32.CreateEventW.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_int, ctypes.c_wchar_p]
                k32.CreateEventW.restype = ctypes.c_void_p
                k32.CloseHandle.argtypes = [ctypes.c_void_p]
                k32.CloseHandle.restype = ctypes.c_int
                k32.SetEvent.argtypes = [ctypes.c_void_p]
                k32.SetEvent.restype = ctypes.c_int
                k32.ResetEvent.argtypes = [ctypes.c_void_p]
                k32.ResetEvent.restype = ctypes.c_int
                k32.CancelIoEx.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
                k32.CancelIoEx.restype = ctypes.c_int
                k32.WaitForMultipleObjects.argtypes = [ctypes.c_uint32, ctypes.POINTER(ctypes.c_void_p), ctypes.c_int, ctypes.c_uint32]
                k32.WaitForMultipleObjects.restype = ctypes.c_uint32
                k32.ReadFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32), ctypes.POINTER(_Overlapped)]
                k32.ReadFile.restype = ctypes.c_int
                k32.WriteFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32), ctypes.POINTER(_Overlapped)]
                k32.WriteFile.restype = ctypes.c_int
                k32.GetOverlappedResult.argtypes = [ctypes.c_void_p, ctypes.POINTER(_Overlapped), ctypes.POINTER(ctypes.c_uint32), ctypes.c_int]
                k32.GetOverlappedResult.restype = ctypes.c_int
                k32.WaitNamedPipeW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32]
                k32.WaitNamedPipeW.restype = ctypes.c_int
                _WIN32_KERNEL32_CACHE = k32
                return k32


        def _is_process_alive(pid: int) -> bool:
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
                    if not k32.GetProcessTimes(handle, ctypes.byref(creation), ctypes.byref(exit_ft), ctypes.byref(kernel_ft), ctypes.byref(user_ft)):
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
            return None


        def _sanitize_segment(raw: str) -> str:
            return "".join(ch if (ch.isascii() and (ch.isalnum() or ch in "-_.")) else "_" for ch in raw)


        def _session_dir(app_folder: str, session_base_dir: str | os.PathLike[str] | None = None) -> Path:
            safe_folder = _sanitize_segment(app_folder)
            if session_base_dir is not None:
                return Path(session_base_dir) / "sessions" / safe_folder
            if sys.platform == "win32":
                base = Path(os.environ.get("LOCALAPPDATA") or tempfile.gettempdir())
                return base / "Vivarium" / "sessions" / safe_folder
            xdg = os.environ.get("XDG_RUNTIME_DIR", "")
            if xdg:
                return Path(xdg) / "vivarium" / "sessions" / safe_folder
            return Path(tempfile.gettempdir()) / f"vivarium-{getpass.getuser()}" / "sessions" / safe_folder


        def discover_sessions(
            app_folder: str,
            package_name: str,
            *,
            pid: int | None = None,
            window_title: str | None = None,
            session_base_dir: str | os.PathLike[str] | None = None,
        ) -> list[dict[str, Any]]:
            """稼働中のホストセッションメタデータ一覧を返します。"""
            sdir = _session_dir(app_folder, session_base_dir=session_base_dir)
            if not sdir.is_dir():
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
                    continue
                rec_start = int(info.get("processStartTime") or 0)
                if rec_start > 0:
                    cur_start = _process_start_time(rec_pid)
                    if cur_start is not None and cur_start > 0 and cur_start != rec_start:
                        continue
                found.append(info)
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
            """明示引数 → 環境変数 → セッションディスカバリの順で接続先を解決します。"""
            if endpoint and token:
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
                    f"稼働中の '{package_name}' ホストが見つかりません（探索先: env {env_prefix}_PIPE および {sdir}）。"
                )
            chosen = sessions[0]
            return str(chosen["endpoint"]), str(chosen["token"])


        class _Overlapped(ctypes.Structure):
            _fields_ = [
                ("Internal", ctypes.c_size_t),
                ("InternalHigh", ctypes.c_size_t),
                ("Offset", ctypes.c_uint32),
                ("OffsetHigh", ctypes.c_uint32),
                ("hEvent", ctypes.c_void_p),
            ]


        class _WinOverlappedPipe:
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
                    err = ctypes.get_last_error()
                    if err == 231 and time.monotonic() < deadline:
                        k32.WaitNamedPipeW(endpoint, 50)
                        continue
                    raise VivariumConnectionError(f"Named Pipe '{endpoint}' を開けませんでした（Win32 error {err}）。")
                cancel_ev = k32.CreateEventW(None, True, False, None)
                read_ev = k32.CreateEventW(None, True, False, None)
                write_ev = k32.CreateEventW(None, True, False, None)
                if not cancel_ev or not read_ev or not write_ev:
                    if cancel_ev: k32.CloseHandle(cancel_ev)
                    if read_ev: k32.CloseHandle(read_ev)
                    if write_ev: k32.CloseHandle(write_ev)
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
                    err = ctypes.get_last_error()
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
                    if not self._k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(read_n), False):
                        ov_err = ctypes.get_last_error()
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
                            if not self._k32.WriteFile(handle, raw, len(chunk), ctypes.byref(written), ctypes.byref(ov)):
                                err = ctypes.get_last_error()
                                if err != 997:
                                    raise VivariumConnectionError(f"Named Pipe WriteFile 失敗 ({err})")
                                handles = (ctypes.c_void_p * 2)(self._write_ev, self._cancel_ev)
                                wait = self._k32.WaitForMultipleObjects(2, handles, False, 0xFFFFFFFF)
                                if wait != 0 or self._closed:
                                    self._k32.CancelIoEx(handle, ctypes.byref(ov))
                                    self._k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(written), True)
                                    raise VivariumConnectionError("書き込み中に Pipe が閉じられました。")
                                if not self._k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(written), False):
                                    raise VivariumConnectionError(f"Named Pipe write 失敗 ({ctypes.get_last_error()})")
                            offset += written.value
                    finally:
                        with self._io_cond:
                            self._active_io -= 1
                            if self._active_io == 0:
                                self._io_cond.notify_all()

            def close(self) -> None:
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
            def __init__(self, endpoint: str) -> None:
                sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                sock.connect(endpoint)
                self._sock = sock
                self._write_lock = threading.Lock()
                self._closed = False

            def read_some(self, max_bytes: int = 65536) -> bytes:
                try:
                    return self._sock.recv(max_bytes)
                except OSError:
                    return b""

            def write_all(self, data: bytes) -> None:
                with self._write_lock:
                    if self._closed:
                        raise VivariumConnectionError("ソケットは既に閉じられています。")
                    self._sock.sendall(data)

            def close(self) -> None:
                if self._closed:
                    return
                self._closed = True
                with contextlib.suppress(OSError):
                    self._sock.shutdown(socket.SHUT_RDWR)
                self._sock.close()


        def _open_transport(endpoint: str) -> _WinOverlappedPipe | _UnixSocketTransport:
            return _WinOverlappedPipe(endpoint) if sys.platform == "win32" else _UnixSocketTransport(endpoint)


        def _read_lsp_frame(
            transport: _WinOverlappedPipe | _UnixSocketTransport,
            buf: bytearray,
            max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES,
        ) -> bytes | None:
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
                                length = int(v.strip())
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
            def __init__(
                self,
                fut: concurrent.futures.Future[Any],
                on_progress: ProgressCallback | None,
                error_decoder: Callable[[str, Any], Exception] | None,
            ) -> None:
                self.fut = fut
                self.on_progress = on_progress
                self.error_decoder = error_decoder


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
            ) -> None:
                self.endpoint = endpoint
                self.package_name = package_name
                self._max_frame_bytes = max_frame_bytes
                self._transport = _open_transport(endpoint)
                self._lock = threading.Lock()
                self._tx_cond = threading.Condition()
                self._next_id = 1
                self._pending: dict[int, _PendingCall] = {}
                self._event_listeners: list[EventCallback] = []
                self._event_queue: queue.Queue[tuple[str, Any]] = queue.Queue(maxsize=max_buffered_events)
                self._cb_cond = threading.Condition()
                self._cb_next_seq = 0
                self._cb_active_seqs: set[int] = set()
                self._cb_closed = False
                self._callback_queue: queue.Queue[tuple[int, Callable[[], None]] | None] = queue.Queue(
                    maxsize=max(max_buffered_events, 256)
                )
                self._callback_sentinel_sent = False
                self._closed = False
                self._tx_active = False
                self._tx_starting = False
                self._tx_interactive = False
                self._batch_commands: list[dict[str, Any]] = []
                self._batch_label = ""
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
                except Exception:
                    self.close()
                    raise

            def _send_json(self, obj: dict[str, Any]) -> None:
                body = json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
                frame = f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body
                self._transport.write_all(frame)

            def _enqueue_callback(self, fn: Callable[[], None] | None) -> int:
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
                                        cb_cond.notify_all()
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
                                    cb_cond.notify_all()

            def _drain_enqueued_callbacks(self) -> None:
                if threading.current_thread() is self._callback_thread:
                    return
                with self._cb_cond:
                    target = self._cb_next_seq
                    while not self._cb_closed and self._cb_active_seqs and min(self._cb_active_seqs) <= target:
                        self._cb_cond.wait()

            def _callback_loop(self) -> None:
                while True:
                    item = self._callback_queue.get()
                    if item is None:
                        with self._cb_cond:
                            self._cb_closed = True
                            self._cb_cond.notify_all()
                        return
                    seq, task = item
                    try:
                        with contextlib.suppress(Exception):
                            task()
                    finally:
                        with self._cb_cond:
                            self._cb_active_seqs.discard(seq)
                            self._cb_cond.notify_all()

            def _read_loop(self) -> None:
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
                            payload = params.get("payload")
                            item = (topic, payload)
                            while True:
                                try:
                                    self._event_queue.put_nowait(item)
                                    break
                                except queue.Full:
                                    with contextlib.suppress(queue.Empty):
                                        self._event_queue.get_nowait()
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
                                if code == -32002 and pending.error_decoder is not None and data is not None:
                                    try:
                                        decoded_exc = pending.error_decoder(em, data)
                                    except Exception:  # noqa: BLE001
                                        decoded_exc = raise_for_rpc_error(code, em, data)
                                    pending.fut.set_exception(decoded_exc)
                                else:
                                    pending.fut.set_exception(raise_for_rpc_error(code, em, data))
                            else:
                                pending.fut.set_result(msg.get("result"))
                except Exception as exc:  # noqa: BLE001
                    self._fail_all(VivariumConnectionError(str(exc)))
                finally:
                    self._fail_all(VivariumConnectionError("接続が閉じられました。"))

            def _fail_all(self, exc: Exception) -> None:
                with self._lock:
                    self._closed = True
                    sent = self._callback_sentinel_sent
                    self._callback_sentinel_sent = True
                    items = list(self._pending.values())
                    self._pending.clear()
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
            ) -> tuple[int, concurrent.futures.Future[Any]]:
                fut: concurrent.futures.Future[Any] = concurrent.futures.Future()
                with self._lock:
                    if self._closed:
                        raise VivariumConnectionError("接続は既に閉じられています。")
                    req_id = self._next_id
                    self._next_id += 1
                    self._pending[req_id] = _PendingCall(fut, on_progress, error_decoder)
                try:
                    self._send_json({"jsonrpc": "2.0", "id": req_id, "method": method, "params": params})
                except Exception:
                    with self._lock:
                        self._pending.pop(req_id, None)
                    raise
                return req_id, fut

            def send_cancel(self, req_id: int) -> None:
                if not self._closed:
                    with contextlib.suppress(OSError, VivariumConnectionError):
                        self._send_json({"jsonrpc": "2.0", "method": "$/cancelRequest", "params": {"id": req_id}})

            def call_raw(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                req_id, fut = self.submit_raw(method, params, on_progress=on_progress, error_decoder=error_decoder)
                try:
                    res = fut.result(timeout=timeout)
                except concurrent.futures.TimeoutError:
                    self.send_cancel(req_id)
                    raise
                if on_progress is not None:
                    self._drain_enqueued_callbacks()
                return res

            def invoke_command(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                with self._tx_cond:
                    while self._tx_starting:
                        self._tx_cond.wait()
                    if self._tx_active and not self._tx_interactive:
                        self._batch_commands.append({"method": method, "params": params})
                        return None
                return self.call_raw(method, params, timeout=timeout, on_progress=on_progress, error_decoder=error_decoder)

            def invoke_query(
                self,
                method: str,
                params: dict[str, Any],
                *,
                timeout: float | None = None,
                on_progress: ProgressCallback | None = None,
                error_decoder: Callable[[str, Any], Exception] | None = None,
            ) -> Any:
                with self._tx_cond:
                    while self._tx_starting:
                        self._tx_cond.wait()
                    if self._tx_active and not self._tx_interactive:
                        raise VivariumTransactionError(-32004, "バッチトランザクション内ではクエリを実行できません。interactive=True を使用してください。")
                return self.call_raw(method, params, timeout=timeout, on_progress=on_progress, error_decoder=error_decoder)

            def begin_tx(self, label: str, *, interactive: bool) -> None:
                with self._tx_cond:
                    if self._tx_active:
                        raise VivariumTransactionError(-32004, "トランザクションのネストは許可されていません。")
                    self._tx_active = True
                    self._tx_interactive = interactive
                    self._tx_starting = interactive
                    self._batch_label = label
                    self._batch_commands = []
                if interactive:
                    try:
                        self.call_raw("rpc.tx.begin", {"label": label})
                    except Exception:
                        with self._tx_cond:
                            self._tx_active = False
                            self._tx_interactive = False
                            self._tx_starting = False
                            self._batch_label = ""
                            self._batch_commands = []
                            self._tx_cond.notify_all()
                        raise
                    with self._tx_cond:
                        self._tx_starting = False
                        self._tx_cond.notify_all()

            def end_tx(self, *, commit: bool) -> Any:
                with self._tx_cond:
                    while self._tx_starting:
                        self._tx_cond.wait()
                    if not self._tx_active:
                        return None
                    interactive = self._tx_interactive
                    label = self._batch_label
                    cmds = list(self._batch_commands)
                    self._tx_active = False
                    self._tx_interactive = False
                    self._batch_label = ""
                    self._batch_commands = []
                if interactive:
                    return self.call_raw("rpc.tx.commit" if commit else "rpc.tx.rollback", {})
                if commit and cmds:
                    return self.call_raw("rpc.batch_transaction", {"label": label, "commands": cmds})
                return None

            def _make_shm_releaser(self) -> Callable[[str], bool]:
                conn_ref = weakref.ref(self)

                def _release(lease_id: str) -> bool:
                    conn = conn_ref()
                    return False if conn is None else conn._auto_release_shm(lease_id)

                return _release

            def alloc_blob(self, byte_length: int, *, read_only: bool = False) -> SharedBlob:
                raw = self.call_raw("rpc.shm.alloc", {"kind": "blob", "byteLength": int(byte_length), "readOnly": read_only})
                return SharedBlob(BlobRef.from_wire(raw), release_fn=self._make_shm_releaser())

            def alloc_tensor(self, shape: list[int] | tuple[int, ...], dtype: str = "f32", *, read_only: bool = False) -> SharedTensor:
                raw = self.call_raw(
                    "rpc.shm.alloc",
                    {"kind": "tensor", "dtype": dtype, "shape": [int(d) for d in shape], "readOnly": read_only},
                )
                return SharedTensor(TensorRef.from_wire(raw), release_fn=self._make_shm_releaser())

            def open_blob(self, ref: BlobRef, *, release: bool | None = None) -> SharedBlob:
                should_release = ref.session_owned if release is None else release
                return SharedBlob(ref, release_fn=self._make_shm_releaser() if should_release else None)

            def open_tensor(self, ref: TensorRef, *, release: bool | None = None) -> SharedTensor:
                should_release = ref.blob.session_owned if release is None else release
                return SharedTensor(ref, release_fn=self._make_shm_releaser() if should_release else None)

            def _auto_release_shm(self, lease_id: str) -> bool:
                try:
                    return self.release_shm(lease_id)
                except (OSError, VivariumConnectionError, VivariumSharedMemoryError, RuntimeError):
                    return False

            def release_shm(self, lease_id: str) -> bool:
                raw = self.call_raw("rpc.shm.release", {"leaseId": lease_id})
                return bool(raw.get("released", False)) if isinstance(raw, dict) else False

            def add_event_listener(self, cb: EventCallback) -> Callable[[], None]:
                with self._lock:
                    self._event_listeners.append(cb)
                return lambda: self.remove_event_listener(cb)

            def remove_event_listener(self, cb: EventCallback) -> bool:
                with self._lock:
                    try:
                        self._event_listeners.remove(cb)
                        return True
                    except ValueError:
                        return False

            def poll_event(self, timeout: float | None = 0.0) -> tuple[str, Any] | None:
                try:
                    if timeout is None:
                        return self._event_queue.get()
                    if timeout <= 0:
                        return self._event_queue.get_nowait()
                    return self._event_queue.get(timeout=timeout)
                except queue.Empty:
                    return None

            def close(self) -> None:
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

            def __enter__(self) -> Self:
                self._conn.begin_tx(self._label, interactive=self._interactive)
                return self

            def __exit__(self, exc_type: type[BaseException] | None, _exc: BaseException | None, _tb: TracebackType | None) -> None:
                self._conn.end_tx(commit=exc_type is None)


        class AsyncTransactionContext:
            """非同期（asyncio）バッチ／対話型トランザクション用コンテキストマネージャー。"""

            def __init__(self, conn: RpcConnection, label: str, *, interactive: bool) -> None:
                self._conn = conn
                self._label = label
                self._interactive = interactive

            async def __aenter__(self) -> Self:
                await asyncio.to_thread(self._conn.begin_tx, self._label, interactive=self._interactive)
                return self

            async def __aexit__(self, exc_type: type[BaseException] | None, _exc: BaseException | None, _tb: TracebackType | None) -> None:
                await asyncio.to_thread(self._conn.end_tx, commit=exc_type is None)
        """";
}
