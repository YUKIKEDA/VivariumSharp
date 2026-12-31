using System.Text.Json.Serialization;
using VivariumSharp;

namespace VivariumSharp.Sample;

/// <summary>ノートエンティティを表します。</summary>
/// <param name="Id">ノート識別子。</param>
/// <param name="Text">ノート本文。</param>
public sealed record Note(int Id, string Text);

/// <summary>ノート操作で発生し得る型付きドメインエラー（判別共用体）。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(InvalidText), "invalid_text")]
public abstract record StudioError
{
    private StudioError()
    {
    }

    /// <summary>空または空白のみのテキストが渡された場合のエラー。</summary>
    /// <param name="Reason">拒否理由。</param>
    public sealed record InvalidText(string Reason) : StudioError;
}

/// <summary>
/// コンソールホストの RPC 契約定義と実行エントリポイントです。
/// </summary>
[VivariumContract("studio")]
[VivariumEvent("note.added", typeof(Note), Summary = "新しいノートが追加されたときに発火します。")]
public sealed partial class StudioContract : IVivariumTransactionHandler
{
    private readonly object _gate = new();
    private int _nextId;
    private List<Note> _notes = [];
    private (int NextId, List<Note> Notes)? _snapshot;

    /// <summary>ノートを追加し、接続中の全 Python ゲストへイベントをブロードキャストします。</summary>
    /// <param name="text">追加するノート本文。</param>
    /// <returns>作成されたノート。</returns>
    [VivariumCommand("note.add", Throws = typeof(StudioError))]
    public Note AddNote(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new VivariumDomainException<StudioError>(
                new StudioError.InvalidText("ノート本文は空にできません。"),
                "不正なテキストです");
        }

        Note note;
        lock (_gate)
        {
            _nextId++;
            note = new Note(_nextId, text);
            _notes.Add(note);
        }

        PublishNoteAdded(note);
        return note;
    }

    /// <summary>現在登録されているノート一覧を返します。</summary>
    [VivariumQuery("note.list")]
    public List<Note> ListNotes()
    {
        lock (_gate)
        {
            return [.. _notes];
        }
    }

    /// <summary>進捗通知と協調キャンセルに対応した非同期タスクを実行します。</summary>
    /// <param name="steps">繰り返し回数。</param>
    /// <param name="progress">進捗レポーター（自動注入）。</param>
    /// <param name="cancellationToken">協調キャンセルトークン（自動注入）。</param>
    [VivariumQuery("task.compute")]
    public async Task<int> ComputeAsync(
        int steps,
        IProgress<VivariumProgress> progress,
        CancellationToken cancellationToken)
    {
        for (int i = 1; i <= steps; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            progress.Report(new VivariumProgress((double)i / steps, $"step {i}/{steps}"));
        }
        return steps;
    }

    /// <summary>1 次元 float32 共有メモリテンソルを確保し、初期値で埋めて返却します。</summary>
    /// <param name="ctx">リクエストコンテキスト（自動注入）。</param>
    /// <param name="count">要素数。</param>
    /// <param name="fill">初期値。</param>
    [VivariumCommand("tensor.alloc_f32")]
    public TensorRef AllocFloatTensor(VivariumRequestContext ctx, long count, float fill)
    {
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([count], clientReadOnly: false);
        tensor.AsSpan().Fill(fill);
        return tensor.Descriptor;
    }

    /// <summary>共有メモリテンソル上の全要素の合計値をゼロコピーで算出します。</summary>
    /// <param name="ctx">リクエストコンテキスト（自動注入）。</param>
    /// <param name="tensor">合計対象の float32 テンソル記述子。</param>
    [VivariumQuery("tensor.sum_f32")]
    public double SumFloatTensor(VivariumRequestContext ctx, TensorRef tensor)
    {
        using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
        double sum = 0.0;
        foreach (float value in view.AsReadOnlySpan())
        {
            sum += value;
        }
        return sum;
    }

    /// <inheritdoc />
    public Task BeginAsync(ulong txId, string label, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _snapshot = (_nextId, [.. _notes]);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CommitAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _snapshot = null;
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RollbackAsync(ulong txId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_snapshot is { } snap)
            {
                _nextId = snap.NextId;
                _notes = [.. snap.Notes];
                _snapshot = null;
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>サンプルアプリの起動エントリポイントです。</summary>
internal static class Program
{
    public static async Task<int> Main()
    {
        string demoScript = Path.Combine(AppContext.BaseDirectory, "Plugins", "demo.py");
        if (!File.Exists(demoScript))
        {
            demoScript = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Plugins", "demo.py"));
        }

        string sdkDir = Path.Combine(Path.GetTempPath(), $"vivarium_sharp_sample_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sdkDir);
            StudioContract.ExportPythonSdk(sdkDir);

            var contract = new StudioContract();
            await using VivariumHost host = contract.CreateHost(
                new VivariumHostOptions { WindowTitle = "VivariumSharp Console Sample" });
            host.Start();

            VivariumScriptResult result = await host.RunScriptAsync(new VivariumScriptOptions
            {
                ScriptPath = demoScript,
                SdkDirectory = sdkDir,
                Timeout = TimeSpan.FromSeconds(60),
                OnOutput = static line =>
                {
                    if (line.IsStderr) Console.Error.WriteLine(line.Line);
                    else Console.WriteLine(line.Line);
                },
            }).ConfigureAwait(false);

            await host.StopAsync().ConfigureAwait(false);
            if (result.TimedOut || result.Cancelled)
            {
                await Console.Error.WriteLineAsync($"demo.py aborted (timedOut={result.TimedOut}, cancelled={result.Cancelled})").ConfigureAwait(false);
                return 1;
            }
            return result.ExitCode;
        }
        finally
        {
            if (Directory.Exists(sdkDir))
            {
                try { Directory.Delete(sdkDir, recursive: true); } catch (IOException) { }
            }
        }
    }
}
