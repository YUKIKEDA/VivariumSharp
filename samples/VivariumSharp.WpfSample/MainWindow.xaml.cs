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
    private readonly StudioDocument _document;
    private readonly StudioContract _contract;
    private readonly VivariumHost _host;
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
        VivariumHostOptions options = new VivariumHostOptions
        {
            WindowTitle = "VivariumSharp WPF Studio",
            EnableSessionDiscovery = true,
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
            await _host.DisposeAsync().ConfigureAwait(false);
            try { if (Directory.Exists(_sdkDir)) Directory.Delete(_sdkDir, recursive: true); } catch (IOException) { }
        };
    }

    private async void OnRunSpiralClick(object sender, RoutedEventArgs e) => await RunPluginAsync("01_spiral_layout.py");
    private async void OnRunHeatmapClick(object sender, RoutedEventArgs e) => await RunPluginAsync("02_zero_copy_heatmap.py");
    private void OnUndoClick(object sender, RoutedEventArgs e) => _document.Undo();
    private void OnRedoClick(object sender, RoutedEventArgs e) => _document.Redo();

    private async Task RunPluginAsync(string scriptName)
    {
        string path = IOPath.Combine(AppContext.BaseDirectory, "Plugins", scriptName);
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

    private void RedrawItems()
    {
        while (StudioCanvas.Children.Count > 1)
        {
            StudioCanvas.Children.RemoveAt(StudioCanvas.Children.Count - 1);
        }
        foreach (CanvasItemDto item in _document.Items)
        {
            Brush fill = (Brush)(new BrushConverter().ConvertFromString(item.ColorHex) ?? Brushes.DeepSkyBlue);
            Shape shape = item.Kind == ShapeKind.Rect
                ? new Rectangle { Width = item.Size, Height = item.Size, Fill = fill }
                : new Ellipse { Width = item.Size, Height = item.Size, Fill = fill };
            Canvas.SetLeft(shape, item.X - item.Size / 2.0);
            Canvas.SetTop(shape, item.Y - item.Size / 2.0);
            StudioCanvas.Children.Add(shape);
        }
    }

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

    private void AppendLog(string text)
    {
        LogBox.AppendText(text + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}
