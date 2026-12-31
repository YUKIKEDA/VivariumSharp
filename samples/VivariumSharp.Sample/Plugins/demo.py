"""VivariumSharp コンソールサンプル用 Python プラグイン。"""

from __future__ import annotations

import studio


def main() -> None:
    """ホストへ接続し、RPC・イベント・トランザクション・共有メモリを検証する。"""
    with studio.connect() as app:
        events: list[str] = []
        app.add_event_listener(lambda topic, _payload: events.append(topic))

        app.note.add(text="Hello from Python")
        app.note.add(text="Zero-copy IPC works")

        # 空文字入力はホストの型付きドメインエラー（StudioErrorError）として返る。
        try:
            app.note.add(text="   ")
            raise AssertionError("expected StudioErrorError")
        except studio.StudioErrorError as exc:
            assert isinstance(exc.detail, studio.StudioErrorInvalidText)

        # バッチトランザクションで複数操作を 1 回の RPC にまとめてコミットする。
        with app.transaction("BatchOk"):
            app.note.add(text="In tx")
        notes = app.note.list()
        assert len(notes) == 3, notes

        progress_steps: list[float] = []
        done = app.task.compute(steps=3, on_progress=lambda p, _m: progress_steps.append(p))
        assert done == 3
        assert progress_steps and progress_steps[-1] == 1.0

        # ゼロコピー共有メモリ上の float32 テンソルを Python 側から直接更新して反映を確認する。
        tref = app.tensor.alloc_f32(count=8, fill=2.5)
        total = app.tensor.sum_f32(tensor=tref)
        assert abs(total - 20.0) < 1e-6, total
        with app.open_tensor(tref) as view:
            mv = view.as_memoryview()
            mv[0] = 10.5
            del mv
            view.flush()
            updated = app.tensor.sum_f32(tensor=tref)
            assert abs(updated - 28.0) < 1e-6, updated

        print(f"STUDIO_DEMO_OK notes={len(notes)} sum={total:.1f} updated={updated:.1f}")


if __name__ == "__main__":
    main()
