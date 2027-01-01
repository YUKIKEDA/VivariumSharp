using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using IOPath = System.IO.Path;

namespace VivariumSharp.WpfSample;

/// <summary>WPF スタジオのメインウィンドウ。</summary>
public partial class MainWindow : Window
{
    /// <summary>UI スレッド所有のキャンバス状態。</summary>
    private readonly StudioDocument _document;
    /// <summary>WPF 契約ハンドラ。</summary>
    private readonly StudioContract _contract;
    /// <summary>稼働中の VivariumSharp ホスト。</summary>
    private readonly VivariumHost _host;
    /// <summary>一時出力された Python ゲスト SDK ディレクトリ。</summary>
    private readonly string _sdkDir;

    /// <summary>ホストを起動し、UI スレッド同期およびディスカバリを設定します。</summary>
    public MainWindow()
    {
        InitializeComponent();
        _sdkDir = IOPath.Combine(IOPath.GetTempPath(), $"vivarium_sharp_wpf_sdk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_sdkDir);
        StudioContract.ExportPythonSdk(_sdkDir);

        _document = new StudioDocument(Dispatcher);
        _contract = new StudioContract(_document);
        // UI スレッド上で SynchronizationContext を捕捉し、RPC からの UI 操作を安全化します。
        VivariumHostOptions options = new VivariumHostOptions
        {
            WindowTitle = "VivariumSharp WPF Studio",
            EnableSessionDiscovery = true,
            AllowInteractiveTransactions = true,
        }.CaptureUiSynchronizationContext(marshalQueries: true);

        _host = _contract.CreateHost(options);
        _host.Start();

        _document.Items.CollectionChanged += (_, _) => RedrawItems();
        _document.HeatmapChanged += UpdateHeatmapImage;
        StatusText.Text = $"接続待機中 (PID: {Environment.ProcessId})";
        AppendLog($"Endpoint: {_host.Endpoint}");
        AppendLog($"SDK: {_sdkDir}");
        Closed += async (_, _) =>
        {
            // UI スレッドをブロックしないよう非同期 DisposeAsync を使用します。
            await _host.DisposeAsync().ConfigureAwait(false);
            try { if (Directory.Exists(_sdkDir)) Directory.Delete(_sdkDir, recursive: true); } catch (IOException) { }
        };
    }

    /// <summary>スパイラル配置プラグインを実行します。</summary>
    private async void OnRunSpiralClick(object sender, RoutedEventArgs e) => await RunPluginAsync("01_spiral_layout.py");
    /// <summary>ゼロコピーヒートマッププラグインを実行します。</summary>
    private async void OnRunHeatmapClick(object sender, RoutedEventArgs e) => await RunPluginAsync("02_zero_copy_heatmap.py");
    /// <summary>直前のトランザクションを取り消します。</summary>
    private void OnUndoClick(object sender, RoutedEventArgs e) => _document.Undo();
    /// <summary>取り消した操作をやり直します。</summary>
    private void OnRedoClick(object sender, RoutedEventArgs e) => _document.Redo();

    /// <summary>指定ディレクトリ配下のプラグインを実行し、自動撮影・検証完了まで待機します。</summary>
    internal Task RunPluginForAutomationAsync(string scriptName, string pluginsDir) =>
        RunPluginFromPathAsync(IOPath.Combine(pluginsDir, scriptName), scriptName);

    /// <summary>指定プラグインスクリプトを監視付きで実行し、出力をログ欄へ反映します。</summary>
    private Task RunPluginAsync(string scriptName) =>
        RunPluginFromPathAsync(IOPath.Combine(AppContext.BaseDirectory, "Plugins", scriptName), scriptName);

    /// <summary>スクリプトパスと表示名を指定して監視実行し、出力をログ欄へ反映します。</summary>
    private async Task RunPluginFromPathAsync(string path, string scriptName)
    {
        StatusText.Text = $"実行中: {scriptName}";
        VivariumScriptResult result = await _host.RunScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = path,
            SdkDirectory = _sdkDir,
            Timeout = TimeSpan.FromSeconds(60),
            OnOutput = line => Dispatcher.InvokeAsync(() => AppendLog(line.Line)),
        }).ConfigureAwait(true);
        StatusText.Text = result.ExitCode == 0 ? $"完了: {scriptName}" : $"失敗 ({result.ExitCode}): {scriptName}";
    }

    /// <summary>キャンバス上の全図形をドキュメント状態から再描画します。</summary>
    private void RedrawItems()
    {
        while (StudioCanvas.Children.Count > 1)
        {
            StudioCanvas.Children.RemoveAt(StudioCanvas.Children.Count - 1);
        }
        foreach (CanvasItemDto item in _document.Items)
        {
            Brush fill = ParseBrushOrDefault(item.ColorHex);
            Shape shape = item.Kind == ShapeKind.Rect
                ? new Rectangle { Width = item.Size, Height = item.Size, Fill = fill }
                : new Ellipse { Width = item.Size, Height = item.Size, Fill = fill };
            Canvas.SetLeft(shape, item.X - item.Size / 2.0);
            Canvas.SetTop(shape, item.Y - item.Size / 2.0);
            StudioCanvas.Children.Add(shape);
        }
    }

    /// <summary>ヒートマップ画素配列から BGRA32 ビットマップを更新します。</summary>
    private void UpdateHeatmapImage(int width, int height, float[]? data)
    {
        if (data is null || width <= 0 || height <= 0)
        {
            HeatmapImage.Source = null;
            return;
        }
        byte[] bgra = new byte[width * height * 4];
        for (int i = 0; i < data.Length && i < width * height; i++)
        {
            byte v = (byte)Math.Clamp((int)(data[i] * 255.0f), 0, 255);
            bgra[i * 4 + 0] = (byte)(255 - v);
            bgra[i * 4 + 1] = v;
            bgra[i * 4 + 2] = (byte)(v / 2);
            bgra[i * 4 + 3] = 200;
        }
        HeatmapImage.Source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, width * 4);
    }

    /// <summary>色文字列をブラシへ変換し、不正時は既定色へフォールバックします。</summary>
    private static Brush ParseBrushOrDefault(string colorHex)
    {
        try
        {
            return new BrushConverter().ConvertFromString(colorHex) as Brush ?? Brushes.DeepSkyBlue;
        }
        catch (FormatException)
        {
            return Brushes.DeepSkyBlue;
        }
        catch (NotSupportedException)
        {
            return Brushes.DeepSkyBlue;
        }
    }

    /// <summary>ログテキストボックス末尾に 1 行追記します。</summary>
    private void AppendLog(string text)
    {
        LogBox.AppendText(text + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}
