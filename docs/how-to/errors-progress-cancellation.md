---
sidebar_label: エラー・進捗通知・キャンセル
sidebar_position: 4
---

# 型付きドメインエラー・進捗通知・キャンセルを実装する

VivariumSharp は `.NET` 標準の `IProgress<VivariumProgress>`、`CancellationToken`、`[JsonPolymorphic]` をそのままハンドラで利用できます。

## ホスト側の実装

`VivariumRequestContext`、`CancellationToken`、`IProgress<VivariumProgress>` は、ハンドラメソッドの任意の引数位置に記述できます。ワイヤ JSON パラメータからは自動的に除外されます。

```csharp compile
using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace FlowGuide;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(OutOfRange), "out_of_range")]
public abstract record CalcError
{
    private CalcError() { }
    public sealed record OutOfRange(int Value) : CalcError;
}

[VivariumContract("calc")]
public sealed partial class CalcContract
{
    [VivariumQuery("calc.run", Throws = typeof(CalcError))]
    public async Task<int> RunAsync(
        int steps,
        IProgress<VivariumProgress> progress,
        CancellationToken cancellationToken)
    {
        if (steps <= 0)
            throw new VivariumDomainException<CalcError>(new CalcError.OutOfRange(steps), "steps は 1 以上にしてください。");

        for (int i = 1; i <= steps; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            progress.Report(new VivariumProgress((double)i / steps, $"step {i}/{steps}"));
        }
        return steps;
    }
}
```

## Python 側での受け取り方

```python
import concurrent.futures
import calc

with calc.connect() as app:
    # 進捗コールバック
    app.calc.run(steps=5, on_progress=lambda p, msg: print(f"{p:.0%} {msg}"))

    # タイムアウト時の協調キャンセル（$/cancelRequest を送信）
    try:
        app.calc.run(steps=100, timeout=0.05)
    except concurrent.futures.TimeoutError:
        print("キャンセルを送信しました")

    # 型付きドメインエラー
    try:
        app.calc.run(steps=0)
    except calc.CalcErrorError as exc:
        print(exc.detail)  # CalcErrorOutOfRange(value=0)
```
