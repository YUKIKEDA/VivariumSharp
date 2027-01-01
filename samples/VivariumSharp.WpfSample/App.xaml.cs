using System.IO;
using System.Windows;

namespace VivariumSharp.WpfSample;

/// <summary>WPF サンプルアプリケーションのエントリポイントです。</summary>
public partial class App : Application
{
    /// <inheritdoc />
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        int exportIdx = Array.FindIndex(e.Args, static a => string.Equals(a, "--export-sdk", StringComparison.OrdinalIgnoreCase));
        if (exportIdx >= 0)
        {
            if (exportIdx + 1 >= e.Args.Length || string.IsNullOrWhiteSpace(e.Args[exportIdx + 1]))
            {
                Console.Error.WriteLine("Usage: VivariumSharp.WpfSample --export-sdk <directory>");
                Shutdown(2);
                return;
            }
            string outDir = Path.GetFullPath(e.Args[exportIdx + 1]);
            Directory.CreateDirectory(outDir);
            StudioContract.ExportPythonSdk(outDir);
            Shutdown(0);
            return;
        }

        int screenshotIdx = Array.FindIndex(e.Args, static a => string.Equals(a, "--capture-screenshot", StringComparison.OrdinalIgnoreCase));
        if (screenshotIdx >= 0)
        {
            if (screenshotIdx + 1 >= e.Args.Length || string.IsNullOrWhiteSpace(e.Args[screenshotIdx + 1]))
            {
                Console.Error.WriteLine("Usage: VivariumSharp.WpfSample --capture-screenshot <pngPath>");
                Shutdown(2);
                return;
            }
            int code = await CaptureScreenshotAsync(Path.GetFullPath(e.Args[screenshotIdx + 1])).ConfigureAwait(true);
            Shutdown(code);
            return;
        }

        if (e.Args.Contains("--headless-smoke", StringComparer.OrdinalIgnoreCase))
        {
            int code = await RunHeadlessSmokeAsync().ConfigureAwait(true);
            Shutdown(code);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    /// <summary>ヘッドレスモードで WPF 連携と全サンプルプラグインを自動検証します。</summary>
    private async Task<int> RunHeadlessSmokeAsync()
    {
        string sdkDir = Path.Combine(Path.GetTempPath(), $"vivarium_sharp_wpf_smoke_{Guid.NewGuid():N}");
        string discoveryDir = Path.Combine(Path.GetTempPath(), $"vivarium_sharp_wpf_disc_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sdkDir);
            Directory.CreateDirectory(discoveryDir);
            StudioContract.ExportPythonSdk(sdkDir);

            var document = new StudioDocument(Dispatcher);
            var contract = new StudioContract(document);
            VivariumHostOptions options = new VivariumHostOptions
            {
                WindowTitle = "VivariumSharp WPF Smoke",
                EnableSessionDiscovery = true,
                SessionDiscoveryBaseDir = discoveryDir,
                AllowInteractiveTransactions = true,
            }.CaptureUiSynchronizationContext(marshalQueries: true);

            await using VivariumHost host = contract.CreateHost(options);
            host.Start();

            string pluginsDir = Path.Combine(AppContext.BaseDirectory, "Plugins");
            foreach (string script in new[] { "01_spiral_layout.py", "02_zero_copy_heatmap.py" })
            {
                VivariumScriptResult res = await host.RunScriptAsync(new VivariumScriptOptions
                {
                    ScriptPath = Path.Combine(pluginsDir, script),
                    SdkDirectory = sdkDir,
                    Timeout = TimeSpan.FromSeconds(60),
                    Environment = new Dictionary<string, string?> { ["VIVARIUM_STUDIO_SESSION_DIR"] = discoveryDir },
                }).ConfigureAwait(true);
                if (res.ExitCode != 0 || res.TimedOut || res.Cancelled)
                {
                    await Console.Error.WriteLineAsync($"Plugin {script} failed: exit={res.ExitCode} stderr={res.StandardError}").ConfigureAwait(true);
                    return 1;
                }
            }

            if (document.Items.Count < 10)
            {
                await Console.Error.WriteLineAsync($"Expected >=10 canvas items, got {document.Items.Count}").ConfigureAwait(true);
                return 1;
            }
            if (document.HeatmapData is null || document.HeatmapWidth != 64 || document.HeatmapHeight != 64)
            {
                await Console.Error.WriteLineAsync("Expected 64x64 heatmap data.").ConfigureAwait(true);
                return 1;
            }

            // 外部アタッチ（環境変数なしでセッションディスカバリから接続）
            VivariumScriptResult attachRes = await host.RunScriptAsync(new VivariumScriptOptions
            {
                ScriptPath = Path.Combine(pluginsDir, "03_external_attach_demo.py"),
                SdkDirectory = sdkDir,
                Timeout = TimeSpan.FromSeconds(60),
                Environment = new Dictionary<string, string?>
                {
                    ["VIVARIUM_STUDIO_PIPE"] = null,
                    ["VIVARIUM_STUDIO_TOKEN"] = null,
                    ["VIVARIUM_STUDIO_SESSION_DIR"] = discoveryDir,
                },
            }).ConfigureAwait(true);
            if (attachRes.ExitCode != 0 || attachRes.TimedOut || attachRes.Cancelled)
            {
                await Console.Error.WriteLineAsync($"External attach failed: {attachRes.StandardError}").ConfigureAwait(true);
                return 1;
            }

            // Undo/Redo 動作確認
            int countBeforeUndo = document.Items.Count;
            if (!document.Undo() || document.Items.Count >= countBeforeUndo)
            {
                await Console.Error.WriteLineAsync("Undo did not revert canvas state.").ConfigureAwait(true);
                return 1;
            }
            if (!document.Redo() || document.Items.Count != countBeforeUndo)
            {
                await Console.Error.WriteLineAsync("Redo did not restore canvas state.").ConfigureAwait(true);
                return 1;
            }

            await host.StopAsync().ConfigureAwait(true);
            Console.WriteLine($"WPF_HEADLESS_SMOKE_OK items={document.Items.Count} heatmap={document.HeatmapWidth}x{document.HeatmapHeight}");
            return 0;
        }
        finally
        {
            TryDelete(sdkDir);
            TryDelete(discoveryDir);
        }
    }

    /// <summary>サンプルプラグイン実行後のメインウィンドウ内容を PNG 画像として保存します。</summary>
    private static async Task<int> CaptureScreenshotAsync(string outputPath)
    {
        var window = new MainWindow();
        try
        {
            string pluginsDir = Path.Combine(AppContext.BaseDirectory, "Plugins");
            await window.RunPluginForAutomationAsync("01_spiral_layout.py", pluginsDir).ConfigureAwait(true);
            await window.RunPluginForAutomationAsync("02_zero_copy_heatmap.py", pluginsDir).ConfigureAwait(true);

            // 非表示ウィンドウでもレイアウト済みビジュアルツリーをオフスクリーン描画できるよう計測・配置します。
            if (window.Content is not FrameworkElement root)
            {
                Console.Error.WriteLine("MainWindow.Content is not a FrameworkElement.");
                return 1;
            }
            const int width = 980;
            const int height = 600;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();

            var dv = new System.Windows.Media.DrawingVisual();
            using (System.Windows.Media.DrawingContext dc = dv.RenderOpen())
            {
                var bg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0F, 0x17, 0x2A));
                dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));
                dc.DrawRectangle(new System.Windows.Media.VisualBrush(root), null, new Rect(0, 0, width, height));
            }

            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(dv);

            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (FileStream fs = File.Create(outputPath))
            {
                encoder.Save(fs);
            }

            Console.WriteLine($"WPF_SCREENSHOT_OK {outputPath}");
            return 0;
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>一時ディレクトリをベストエフォートで削除します。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
