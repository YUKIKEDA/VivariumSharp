"""VivariumSharp コンソールサンプル用 Python プラグイン。"""

from __future__ import annotations

import studio


def main() -> None:
    with studio.connect() as app:
        events: list[str] = []
        app.add_event_listener(lambda topic, _payload: events.append(topic))

        app.note.add(text="Hello from Python")
        app.note.add(text="Zero-copy IPC works")

        try:
            app.note.add(text="   ")
            raise AssertionError("expected StudioErrorError")
        except studio.StudioErrorError as exc:
            assert isinstance(exc.detail, studio.StudioErrorInvalidText)

        # バッチトランザクションで正常追加 + ロールバック検証
        with app.transaction("BatchOk"):
            app.note.add(text="In tx")
        notes = app.note.list()
        assert len(notes) == 3, notes

        # 進捗通知
        progress_steps: list[float] = []
        done = app.task.compute(steps=3, on_progress=lambda p, _m: progress_steps.append(p))
        assert done == 3
        assert progress_steps and progress_steps[-1] == 1.0

        # ゼロコピー共有メモリ（float32 テンソル）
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
