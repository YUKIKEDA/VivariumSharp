"""vivarium_guest_runtime の単体・並行競合・DLPack ライフサイクルテスト。"""

from __future__ import annotations

import asyncio
import contextlib
import ctypes
import gc
import json
import os
import socket
import tempfile
import threading
import time
import unittest
from collections.abc import Callable
from typing import Any

from vivarium_guest_runtime import _runtime, _shm
from vivarium_guest_runtime._errors import VivariumConnectionError


class _SocketTransport:
    """``socket.socketpair()`` をラップする単体テスト用トランスポート。"""

    def __init__(self, sock: socket.socket) -> None:
        self._sock = sock
        self._write_lock = threading.Lock()
        self._closed = False

    def read_some(self, max_bytes: int = 65536) -> bytes:
        """ソケットから最大 ``max_bytes`` バイトを受信する。

        Args:
            max_bytes: 1 回の受信上限バイト数。

        Returns:
            受信バイト列。EOF・エラー時は ``b""``。
        """
        try:
            return self._sock.recv(max_bytes)
        except OSError:
            return b""

    def write_all(self, data: bytes) -> None:
        """``data`` 全量をスレッド安全に送信する。

        Args:
            data: 送信バイト列。
        """
        with self._write_lock:
            if self._closed:
                raise VivariumConnectionError("テストトランスポートは既に閉じられています。")
            self._sock.sendall(data)

    def close(self) -> None:
        """ソケットを閉じる。"""
        if self._closed:
            return
        self._closed = True
        with contextlib.suppress(OSError):
            self._sock.shutdown(socket.SHUT_RDWR)
        self._sock.close()


def _encode_frame(payload: dict[str, Any]) -> bytes:
    """辞書を LSP ``Content-Length`` フレームへエンコードする。

    Args:
        payload: JSON 化するオブジェクト。

    Returns:
        ヘッダー付き UTF-8 フレームバイト列。
    """
    body = json.dumps(payload).encode("utf-8")
    return f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body


class _FakeRpcPeer:
    """``socket.socketpair()`` の反対端で動作するテスト用擬似ホスト。"""

    def __init__(self, handler: Callable[[dict[str, Any], _FakeRpcPeer], None]) -> None:
        self._client_sock, self._server_sock = socket.socketpair()
        self._transport = _SocketTransport(self._client_sock)
        self._handler = handler
        self._closed = False
        self._write_lock = threading.Lock()
        self.received: list[dict[str, Any]] = []
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._thread.start()

    @property
    def client_transport(self) -> _SocketTransport:
        """``RpcConnection`` に注入するクライアント側トランスポート。"""
        return self._transport

    def send(self, payload: dict[str, Any]) -> None:
        """クライアント側へ JSON-RPC フレームを送信する。

        Args:
            payload: 送信する JSON オブジェクト。
        """
        frame = _encode_frame(payload)
        with self._write_lock:
            if not self._closed:
                with contextlib.suppress(OSError):
                    self._server_sock.sendall(frame)

    def _serve(self) -> None:
        """受信フレームを読み取りハンドラへディスパッチする。"""
        buf = bytearray()
        server_tx = _SocketTransport(self._server_sock)
        try:
            while not self._closed:
                body = _runtime._read_lsp_frame(server_tx, buf)
                if body is None:
                    break
                msg: dict[str, Any] = json.loads(body.decode("utf-8"))
                self.received.append(msg)
                if msg.get("method") == "rpc.handshake" and "id" in msg:
                    self.send({"jsonrpc": "2.0", "id": msg["id"], "result": {"ok": True}})
                    continue
                self._handler(msg, self)
        except Exception:
            pass
        finally:
            server_tx.close()

    def close(self) -> None:
        """擬似ホストソケットと受信スレッドを終了する。"""
        self._closed = True
        self._transport.close()
        with contextlib.suppress(OSError):
            self._server_sock.shutdown(socket.SHUT_RDWR)
        self._server_sock.close()
        self._thread.join(timeout=2.0)


class GuestRuntimeUnitTests(unittest.TestCase):
    """``_runtime`` および ``_shm`` の直接単体・並行競合テスト。"""

    def test_fast_response_race_against_submit_raw(self) -> None:
        """即座に応答が返る高速 IPC で Future 状態競合が起きないことを検証する。"""

        def handler(msg: dict[str, Any], peer: _FakeRpcPeer) -> None:
            """受信と同時に最小遅延で応答を返す。"""
            if "id" in msg:
                peer.send({"jsonrpc": "2.0", "id": msg["id"], "result": msg["params"]["n"] * 2})

        peer = _FakeRpcPeer(handler)
        try:
            conn = _runtime.RpcConnection(
                "mem://test",
                "tok",
                "unit_pkg",
                _transport=peer.client_transport,
            )
            try:
                # 150 回連続の即応答で Future 状態遷移の競合がないことを確認する。
                for i in range(150):
                    self.assertEqual(conn.call_raw("math.double", {"n": i}), i * 2)
            finally:
                conn.close()
        finally:
            peer.close()

    def test_async_tx_begin_cancel_rolls_back_crossed_tx_id(self) -> None:
        """``__aenter__`` キャンセルと ``txId`` 応答が入れ違った際に自動ロールバックする。"""
        begin_seen = threading.Event()
        release_begin = threading.Event()
        rollback_tx_ids: list[int] = []
        rollback_event = threading.Event()

        def handler(msg: dict[str, Any], peer: _FakeRpcPeer) -> None:
            """``rpc.tx.begin`` を一時保留し、ロールバックと通常 RPC を記録する。"""
            method = msg.get("method")
            if method == "rpc.tx.begin":
                begin_seen.set()
                release_begin.wait(timeout=2.0)
                peer.send({"jsonrpc": "2.0", "id": msg["id"], "result": {"txId": 7}})
            elif method == "rpc.tx.rollback":
                if isinstance(msg.get("txId"), int):
                    rollback_tx_ids.append(msg["txId"])
                rollback_event.set()
                peer.send({"jsonrpc": "2.0", "id": msg["id"], "result": {"rolledBack": True}})
            elif method == "echo.ping" and "id" in msg:
                peer.send({"jsonrpc": "2.0", "id": msg["id"], "result": "pong"})

        peer = _FakeRpcPeer(handler)
        try:
            conn = _runtime.RpcConnection(
                "mem://tx",
                "tok",
                "unit_pkg",
                _transport=peer.client_transport,
            )
            try:

                async def scenario() -> str:
                    """開始中にキャンセルした直後に別 RPC がデッドロックしないことを確認する。"""
                    ctx = _runtime.AsyncTransactionContext(conn, "RaceTx", interactive=True)
                    task = asyncio.create_task(ctx.__aenter__())
                    while not begin_seen.is_set():
                        await asyncio.sleep(0.002)
                    task.cancel()
                    with contextlib.suppress(asyncio.CancelledError):
                        await task
                    # キャンセル直後にホストから {"txId": 7} が遅れて到着するケースを再現する。
                    release_begin.set()
                    return str(await conn.call_raw_async("echo.ping", {}))

                result = asyncio.run(scenario())
                self.assertEqual(result, "pong")
                self.assertTrue(rollback_event.wait(timeout=2.0))
                self.assertEqual(rollback_tx_ids, [7])
                self.assertIsNone(conn._active_interactive_scope)
            finally:
                conn.close()
        finally:
            peer.close()

    def test_auto_release_shm_defers_while_lock_held(self) -> None:
        """``_lock`` 保持中に ``_auto_release_shm`` が再入デッドロックせず遅延解放する。"""
        released_ids: list[str] = []
        released_event = threading.Event()

        def handler(msg: dict[str, Any], peer: _FakeRpcPeer) -> None:
            """``rpc.shm.release`` を記録して応答する。"""
            if msg.get("method") == "rpc.shm.release":
                released_ids.append(str(msg["params"]["leaseId"]))
                released_event.set()
                peer.send({"jsonrpc": "2.0", "id": msg["id"], "result": {"released": True}})

        peer = _FakeRpcPeer(handler)
        try:
            conn = _runtime.RpcConnection(
                "mem://shm",
                "tok",
                "unit_pkg",
                _transport=peer.client_transport,
            )
            try:
                # 非再入 _lock 保持中でも SimpleQueue 経由で即座に戻ることを検証する。
                conn._lock.acquire()
                try:
                    queued = conn._auto_release_shm("lease-gc-1")
                finally:
                    conn._lock.release()
                self.assertTrue(queued)
                self.assertTrue(released_event.wait(timeout=2.0))
                self.assertEqual(released_ids, ["lease-gc-1"])
            finally:
                conn.close()
        finally:
            peer.close()

    def test_duplicate_content_length_rejected(self) -> None:
        """重複する ``Content-Length`` ヘッダーを含むフレームを拒否する。"""

        class _StaticTransport:
            """固定バイト列を一度だけ返すテスト用トランスポート。"""

            def __init__(self, raw: bytes) -> None:
                self._raw = raw
                self._sent = False

            def read_some(self, max_bytes: int = 65536) -> bytes:
                """初回のみ全バイト列を返す。"""
                if self._sent:
                    return b""
                self._sent = True
                return self._raw[:max_bytes]

            def write_all(self, data: bytes) -> None:
                """テスト用ダミー実装。"""
                _ = data

            def close(self) -> None:
                """テスト用ダミー実装。"""

        raw = b"Content-Length: 2\r\nContent-Length: 4\r\n\r\n{}"
        with self.assertRaises(VivariumConnectionError):
            _runtime._read_lsp_frame(_StaticTransport(raw), bytearray())

    def test_non_finite_float_rejected_before_wire_send(self) -> None:
        """``NaN`` / ``Infinity`` は送信前に ``ValueError`` で拒否される。"""

        def handler(msg: dict[str, Any], peer: _FakeRpcPeer) -> None:
            """通常要求のみ応答する。"""
            if "id" in msg:
                peer.send({"jsonrpc": "2.0", "id": msg["id"], "result": None})

        peer = _FakeRpcPeer(handler)
        try:
            conn = _runtime.RpcConnection(
                "mem://nan",
                "tok",
                "unit_pkg",
                _transport=peer.client_transport,
            )
            try:
                for bad in (float("nan"), float("inf"), float("-inf")):
                    with self.assertRaises(ValueError):
                        conn.call_raw("math.bad", {"x": bad})
            finally:
                conn.close()
        finally:
            peer.close()

    def test_started_at_epoch_mixed_timezones(self) -> None:
        """オフセット表記と UTC ``Z`` 表記が混在しても時刻順にソートされる。"""
        items = [
            {"startedAt": "2026-01-01T10:00:00+09:00", "name": "older_jst"},
            {"startedAt": "2026-01-01T02:00:00Z", "name": "newer_utc"},
            {"startedAt": "not-a-date", "name": "invalid"},
        ]
        items.sort(key=lambda x: _runtime._started_at_epoch(x.get("startedAt")), reverse=True)
        self.assertEqual([x["name"] for x in items], ["newer_utc", "older_jst", "invalid"])

    def test_shared_tensor_dlpack_capsule_and_deferred_release(self) -> None:
        """DLPack ``PyCapsule`` の消費と ``memoryview`` 保持中の遅延解放を検証する。"""
        with tempfile.NamedTemporaryFile(delete=False) as tmp:
            tmp.write(bytes(16))
            path = tmp.name
        released: list[str] = []
        try:
            blob_ref = _shm.BlobRef("lease-dl", "file", path, 0, 16, False)
            tensor_ref = _shm.TensorRef(blob_ref, "f32", [4], [4])
            tensor = _shm.SharedTensor(tensor_ref, release_fn=released.append)
            capsule = tensor.__dlpack__()
            name_fn = ctypes.pythonapi.PyCapsule_GetName
            name_fn.argtypes = [ctypes.py_object]
            name_fn.restype = ctypes.c_char_p
            self.assertEqual(name_fn(capsule), b"dltensor")
            # memoryview 保持中に close() しても解放が遅延されることを確認する。
            del capsule
            gc.collect()

            mv = tensor.as_memoryview()
            mv[0] = 3.25
            tensor.close()
            self.assertEqual(released, [])
            del mv
            gc.collect()
            # 遅延解放ファイナライザの完了を短時間だけ待つ。
            deadline = time.monotonic() + 1.0
            while not released and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertEqual(released, ["lease-dl"])
        finally:
            with contextlib.suppress(OSError):
                os.unlink(path)


if __name__ == "__main__":
    unittest.main()
