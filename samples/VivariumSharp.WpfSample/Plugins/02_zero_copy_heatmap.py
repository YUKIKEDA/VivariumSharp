"""2 次元 float32 ヒートマップを OS 共有メモリへゼロコピー書き込みします。"""

from __future__ import annotations

import importlib
import math
import vivarium_studio

WIDTH = 64
HEIGHT = 64


def main() -> None:
    with vivarium_studio.connect() as app:
        ref = app.heatmap.allocate(width=WIDTH, height=HEIGHT)
        with app.open_tensor(ref) as tensor:
            try:
                np = importlib.import_module("numpy")
            except ModuleNotFoundError:
                mv = tensor.as_memoryview()
                for y in range(HEIGHT):
                    ny = (y / HEIGHT) * 2.0 - 1.0
                    for x in range(WIDTH):
                        nx = (x / WIDTH) * 2.0 - 1.0
                        mv[y, x] = 0.5 + 0.25 * math.sin(math.hypot(nx + 0.35, ny) * 14.0) + 0.25 * math.cos(math.hypot(nx - 0.35, ny) * 14.0)
                del mv
                backend = "memoryview"
            else:
                arr = tensor.as_numpy()
                ys = np.linspace(-1.0, 1.0, HEIGHT, dtype=np.float32)[:, None]
                xs = np.linspace(-1.0, 1.0, WIDTH, dtype=np.float32)[None, :]
                arr[:] = 0.5 + 0.25 * np.sin(np.hypot(xs + 0.35, ys) * 14.0) + 0.25 * np.cos(np.hypot(xs - 0.35, ys) * 14.0)
                del arr
                backend = "numpy"
            tensor.flush()
            app.heatmap.commit(tensor=ref)
        print(f"Committed {WIDTH}x{HEIGHT} heatmap via {backend}.")


if __name__ == "__main__":
    main()
