"""単一トランザクションでスパイラル状の図形をキャンバスへ追加します。"""

from __future__ import annotations

import math

import vivarium_studio


def main() -> None:
    """12 個の図形を対話型トランザクション内で一括配置する。"""
    with vivarium_studio.connect() as app:
        # 対話型トランザクションで囲むことで Undo 1 回分にまとめる。
        with app.transaction("Spiral Layout", interactive=True):
            for i in range(12):
                angle = i * 0.55
                radius = 40.0 + i * 16.0
                x = 340.0 + math.cos(angle) * radius
                y = 280.0 + math.sin(angle) * radius
                kind = (
                    vivarium_studio.ShapeKind.CIRCLE
                    if i % 2 == 0
                    else vivarium_studio.ShapeKind.RECT
                )
                app.canvas.add_item(
                    name=f"Node-{i}",
                    kind=kind,
                    x=x,
                    y=y,
                    size=24.0,
                    color_hex="#38BDF8",
                )
        print("Added 12 spiral items in one transaction.")


if __name__ == "__main__":
    main()
