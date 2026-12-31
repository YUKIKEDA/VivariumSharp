using System.Collections.ObjectModel;
using System.Windows.Threading;

namespace VivariumSharp.WpfSample;

/// <summary>
/// WPF UI スレッド専用のキャンバス状態と Undo/Redo スナップショットを保持します。
/// </summary>
public sealed class StudioDocument
{
    /// <summary>Undo/Redo 用スナップショット。</summary>
    public sealed record Snapshot(int NextId, List<CanvasItemDto> Items, int HeatmapWidth, int HeatmapHeight, float[]? Heatmap);

    /// <summary>ドキュメントを所有する WPF UI ディスパッチャ。</summary>
    private readonly Dispatcher _dispatcher;
    /// <summary>Undo 履歴スタック。</summary>
    private readonly Stack<Snapshot> _undoStack = new();
    /// <summary>Redo 履歴スタック。</summary>
    private readonly Stack<Snapshot> _redoStack = new();
    /// <summary>要素 ID 採番カウンタ。</summary>
    private int _nextId;
    /// <summary>現在選択中の要素 ID。</summary>
    private int? _selectedId;
    /// <summary>ヒートマップ幅（ピクセル）。</summary>
    private int _heatmapWidth;
    /// <summary>ヒートマップ高さ（ピクセル）。</summary>
    private int _heatmapHeight;
    /// <summary>ヒートマップ生データ。</summary>
    private float[]? _heatmapData;

    /// <summary>UI ディスパッチャに紐づくドキュメントを初期化します。</summary>
    public StudioDocument(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    /// <summary>UI バインディング用アイテムコレクション。</summary>
    public ObservableCollection<CanvasItemDto> Items { get; } = [];

    /// <summary>ヒートマップ更新時に発火するイベント。</summary>
    public event Action<int, int, float[]?>? HeatmapChanged;

    /// <summary>現在のヒートマップ幅。</summary>
    public int HeatmapWidth => _heatmapWidth;

    /// <summary>現在のヒートマップ高さ。</summary>
    public int HeatmapHeight => _heatmapHeight;

    /// <summary>現在のヒートマップ生画素データ。</summary>
    public float[]? HeatmapData => _heatmapData;

    /// <summary>現在の選択アイテム ID。</summary>
    public int? SelectedId
    {
        get => _selectedId;
        set => _selectedId = value;
    }

    /// <summary>呼び出し元が UI スレッド上であることを検証します。</summary>
    public void EnsureUiThread()
    {
        if (!_dispatcher.CheckAccess())
        {
            throw new InvalidOperationException("StudioDocument は WPF UI スレッド上でのみ操作できます。");
        }
    }

    /// <summary>現在状態のスナップショットを取得します。</summary>
    public Snapshot CaptureSnapshot() =>
        new(_nextId, [.. Items], _heatmapWidth, _heatmapHeight, _heatmapData is null ? null : [.. _heatmapData]);

    /// <summary>Undo スタックへスナップショットを積みます。</summary>
    public void PushUndo(Snapshot before)
    {
        _undoStack.Push(before);
        _redoStack.Clear();
    }

    /// <summary>スナップショットから状態を復元します。</summary>
    public void Restore(Snapshot snap)
    {
        _nextId = snap.NextId;
        Items.Clear();
        foreach (CanvasItemDto item in snap.Items)
        {
            Items.Add(item);
        }
        _heatmapWidth = snap.HeatmapWidth;
        _heatmapHeight = snap.HeatmapHeight;
        // 復元後の変更が履歴スナップショットを破壊しないよう配列を複製します。
        _heatmapData = snap.Heatmap is null ? null : [.. snap.Heatmap];
        HeatmapChanged?.Invoke(_heatmapWidth, _heatmapHeight, _heatmapData);
    }

    /// <summary>要素を追加します。</summary>
    public CanvasItemDto AddItemCore(string name, ShapeKind kind, double x, double y, double size, string colorHex)
    {
        _nextId++;
        var item = new CanvasItemDto(_nextId, name.Trim(), kind, x, y, size, colorHex);
        Items.Add(item);
        return item;
    }

    /// <summary>要素を相対移動します。</summary>
    public bool MoveItemCore(int id, double dx, double dy)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].Id == id)
            {
                Items[i] = Items[i] with { X = Items[i].X + dx, Y = Items[i].Y + dy };
                return true;
            }
        }
        return false;
    }

    /// <summary>全要素とヒートマップを消去します。</summary>
    public void ClearCore()
    {
        Items.Clear();
        _heatmapWidth = 0;
        _heatmapHeight = 0;
        _heatmapData = null;
        HeatmapChanged?.Invoke(0, 0, null);
    }

    /// <summary>条件に一致する要素一覧を返します。</summary>
    public List<CanvasItemDto> ListItems(ShapeKind? filterKind) =>
        filterKind is null
            ? [.. Items]
            : Items.Where(i => i.Kind == filterKind.Value).ToList();

    /// <summary>ヒートマップ画素を更新します。</summary>
    public void SetHeatmapCore(int width, int height, float[] values)
    {
        _heatmapWidth = width;
        _heatmapHeight = height;
        _heatmapData = values;
        HeatmapChanged?.Invoke(width, height, values);
    }

    /// <summary>直前の操作を取り消します。</summary>
    public bool Undo()
    {
        if (_undoStack.Count == 0) return false;
        // Undo 実行前の状態を Redo スタックへ退避して双方向移動を可能にします。
        _redoStack.Push(CaptureSnapshot());
        Restore(_undoStack.Pop());
        return true;
    }

    /// <summary>取り消した操作をやり直します。</summary>
    public bool Redo()
    {
        if (_redoStack.Count == 0) return false;
        _undoStack.Push(CaptureSnapshot());
        Restore(_redoStack.Pop());
        return true;
    }
}
