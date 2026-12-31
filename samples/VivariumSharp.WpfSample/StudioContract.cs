namespace VivariumSharp.WpfSample;

/// <summary>
/// WPF スタジオの RPC 契約。UI スレッド上で実行され、Undo/Redo トランザクションとゼロコピーヒートマップを提供します。
/// </summary>
[VivariumContract("vivarium_studio", EnvPrefix = "VIVARIUM_STUDIO", AppFolder = "VivariumStudio")]
[VivariumEvent("canvas.selection_changed", typeof(SelectionChangedPayload), Summary = "キャンバス選択状態が変化したときに発火します。")]
public sealed partial class StudioContract : IVivariumTransactionHandler
{
    /// <summary>操作対象の UI スレッド所有ドキュメント。</summary>
    private readonly StudioDocument _document;
    /// <summary>進行中トランザクションの ID と開始前スナップショット。</summary>
    private (ulong TxId, StudioDocument.Snapshot Before)? _activeTx;

    /// <summary>UI スレッド所有のドキュメントを受け取って契約を初期化します。</summary>
    public StudioContract(StudioDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _document = document;
    }

    /// <summary>キャンバスに図形を追加します。</summary>
    [VivariumCommand("canvas.add_item", Throws = typeof(StudioError))]
    public CanvasItemDto AddItem(
        string name,
        ShapeKind kind = ShapeKind.Circle,
        double x = 100.0,
        double y = 100.0,
        double size = 36.0,
        string colorHex = "#38BDF8")
    {
        _document.EnsureUiThread();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new VivariumDomainException<StudioError>(
                new StudioError.ValidationFailed("図形名は空にできません。"));
        }
        // UI 再描画時の FormatException を防ぐため、色文字列を RPC 境界で事前検証します。
        if (!TryValidateColorHex(colorHex))
        {
            throw new VivariumDomainException<StudioError>(
                new StudioError.ValidationFailed($"不正な colorHex です: '{colorHex}'。"));
        }
        return RunMutating(() => _document.AddItemCore(name, kind, x, y, size, colorHex));
    }

    /// <summary>colorHex 文字列が WPF の <see cref="System.Windows.Media.Color"/> として解析可能か検証します。</summary>
    private static bool TryValidateColorHex(string colorHex)
    {
        if (string.IsNullOrWhiteSpace(colorHex))
        {
            return false;
        }
        try
        {
            return System.Windows.Media.ColorConverter.ConvertFromString(colorHex) is System.Windows.Media.Color;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>既存図形を相対移動します。</summary>
    [VivariumCommand("canvas.move_item", Throws = typeof(StudioError))]
    public void MoveItem(int id, double dx, double dy)
    {
        _document.EnsureUiThread();
        bool moved = RunMutating(() => _document.MoveItemCore(id, dx, dy));
        if (!moved)
        {
            throw new VivariumDomainException<StudioError>(new StudioError.ItemNotFound(id));
        }
    }

    /// <summary>キャンバスをクリアします。</summary>
    [VivariumCommand("canvas.clear")]
    public void ClearCanvas()
    {
        _document.EnsureUiThread();
        RunMutating(_document.ClearCore);
    }

    /// <summary>キャンバス上の図形一覧を返します。</summary>
    [VivariumQuery("canvas.list_items")]
    public List<CanvasItemDto> ListItems(ShapeKind? filterKind = null)
    {
        _document.EnsureUiThread();
        return _document.ListItems(filterKind);
    }

    /// <summary>直前のトランザクションを Undo します。</summary>
    [VivariumCommand("canvas.undo")]
    public bool Undo()
    {
        _document.EnsureUiThread();
        return _document.Undo();
    }

    /// <summary>直前の Undo を Redo します。</summary>
    [VivariumCommand("canvas.redo")]
    public bool Redo()
    {
        _document.EnsureUiThread();
        return _document.Redo();
    }

    /// <summary>ゼロコピーの float32 ヒートマップ共有メモリテンソルを確保します。</summary>
    [VivariumCommand("heatmap.allocate", Throws = typeof(StudioError))]
    public TensorRef AllocateHeatmap(VivariumRequestContext ctx, int width = 128, int height = 128)
    {
        _document.EnsureUiThread();
        if (width is < 4 or > 2048 || height is < 4 or > 2048)
        {
            throw new VivariumDomainException<StudioError>(
                new StudioError.ValidationFailed("ヒートマップサイズは 4 〜 2048 の範囲で指定してください。"));
        }
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([height, width], clientReadOnly: false);
        return tensor.Descriptor;
    }

    /// <summary>Python 側で書き込んだヒートマップテンソルをキャンバスに反映します。</summary>
    [VivariumCommand("heatmap.commit", Throws = typeof(StudioError))]
    public void CommitHeatmap(VivariumRequestContext ctx, TensorRef tensor)
    {
        _document.EnsureUiThread();
        if (tensor.Shape.Length != 2)
        {
            throw new VivariumDomainException<StudioError>(
                new StudioError.ValidationFailed("2 次元 [height, width] テンソルを指定してください。"));
        }
        int height = checked((int)tensor.Shape[0]);
        int width = checked((int)tensor.Shape[1]);
        using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
        float[] copy = view.AsReadOnlySpan().ToArray();
        RunMutating(() => _document.SetHeatmapCore(width, height, copy));
    }

    /// <inheritdoc />
    public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken)
    {
        _document.EnsureUiThread();
        _activeTx = (txId, _document.CaptureSnapshot());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
    {
        _document.EnsureUiThread();
        if (_activeTx is { } tx && tx.TxId == txId)
        {
            _document.PushUndo(tx.Before);
            _activeTx = null;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
    {
        _document.EnsureUiThread();
        if (_activeTx is { } tx && tx.TxId == txId)
        {
            _document.Restore(tx.Before);
            _activeTx = null;
        }
        return Task.CompletedTask;
    }

    /// <summary>トランザクション外では 1 操作を 1 Undo 単位として包み、内側ではそのまま実行します。</summary>
    private T RunMutating<T>(Func<T> action)
    {
        // トランザクション中は CommitAsync 時にまとめて 1 つの Undo 履歴として積みます。
        if (_activeTx is not null)
        {
            return action();
        }
        StudioDocument.Snapshot before = _document.CaptureSnapshot();
        T result = action();
        _document.PushUndo(before);
        return result;
    }

    /// <summary>戻り値を持たない変更操作を <see cref="RunMutating{T}"/> で実行します。</summary>
    private void RunMutating(Action action) => RunMutating(() =>
    {
        // void 操作を汎用ヘルパーへ委譲してスナップショット管理を 1 箇所に集約します。
        action();
        return 0;
    });
}
