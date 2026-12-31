"""環境変数なしでセッションディスカバリ経由の外部アタッチを検証します。"""

from __future__ import annotations

import os

import vivarium_studio


def main() -> None:
    """稼働中ホストを発見して接続し、図形を 1 件追加する。"""
    session_dir = os.environ.get("VIVARIUM_STUDIO_SESSION_DIR")
    # 明示的な環境変数がない外部 VS Code / Jupyter と同じ探索経路を使う。
    sessions = vivarium_studio.discover_sessions(session_base_dir=session_dir)
    assert sessions, "稼働中セッションが見つかりません。"
    with vivarium_studio.connect(session_base_dir=session_dir) as app:
        before = len(app.canvas.list_items())
        app.canvas.add_item(
            name="FromExternalAttach",
            kind=vivarium_studio.ShapeKind.DIAMOND,
            x=120.0,
            y=120.0,
        )
        after = len(app.canvas.list_items())
        assert after == before + 1
    print(f"External attach OK ({before} -> {after}).")


if __name__ == "__main__":
    main()
