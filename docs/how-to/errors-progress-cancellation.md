---
sidebar_label: エラー・進捗通知・キャンセル
sidebar_position: 4
---

# 型付きドメインエラー・進捗通知・キャンセルを実装する

型付きドメインエラー（判別共用体 / 単一レコード）を Python 例外へそのまま写像し、`IProgress<VivariumProgress>` による進捗通知と 2 段階キャンセルを組み合わせます。

## 前提知識

- [属性・契約・Roslyn 診断](../reference/csharp-attributes-and-contracts.md)
- [エラー型とエラーコード](../reference/csharp-errors.md)
- [Python 例外階層](../reference/python-guest-sdk.md#例外階層_errorspy)

## 1. 型付きドメインエラーを定義する

`[VivariumCommand]` または `[VivariumQuery]` の `Throws = typeof(...)` に `record` / `class` または `[JsonPolymorphic]` 判別共用体を指定します。

```csharp compile
using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using VivariumSharp;

namespace FlowGuide;

/// <summary>複数バリアントを持つ判別共用体ドメインエラー。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(OutOfRange), "out_of_range")]
[JsonDerivedType(typeof(QuotaExceeded), "quota_exceeded")]
public abstract record CalcError
{
    private CalcError() { }
    public sealed record OutOfRange(int Value, int MinValue) : CalcError;
    public sealed record QuotaExceeded() : CalcError;
}

/// <summary>単一レコード型のドメインエラー。</summary>
public sealed record SimpleReason(string Code, string Hint);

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
        {
            throw new VivariumDomainException<CalcError>(
                new CalcError.OutOfRange(steps, 1),
                "steps は 1 以上にしてください。");
        }
        if (steps > 10_000)
        {
            throw new VivariumDomainException<CalcError>(
                new CalcError.QuotaExceeded(),
                "steps の上限を超えています。");
        }

        for (int i = 1; i <= steps; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            progress.Report(new VivariumProgress((double)i / steps, $"step {i}/{steps}"));
        }
        return steps;
    }

    [VivariumCommand("calc.validate", Throws = typeof(SimpleReason))]
    public void Validate(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new VivariumDomainException<SimpleReason>(
                new SimpleReason("EMPTY", "式を入力してください。"));
        }
    }
}
```

### Python 側で `detail` を型安全に受け取る

生成される例外クラス名は `<C#エラー型名>Error` です（`CalcError` なら `CalcErrorError`）。

```python
import calc

with calc.connect() as app:
    try:
        app.calc.run(steps=0)
    except calc.CalcErrorError as exc:
        match exc.detail:
            case calc.CalcErrorOutOfRange(value=val, min_value=min_val):
                print(f"範囲外: {val} < {min_val}")
            case calc.CalcErrorQuotaExceeded():
                print("上限超過")

    try:
        app.calc.validate(expression="")
    except calc.SimpleReasonError as exc:
        print(exc.detail.code, exc.detail.hint)
```

型付きドメインエラー以外のプロトコル／実行時エラーは [`VivariumRpcException`](../reference/csharp-errors.md#vivariumrpcexception) を送出します。たとえば `VivariumErrorCodes.InvalidParams`（`-32602`）を送出すると、Python 側では `VivariumInvalidParamsError` として送出されます。

## 2. 進捗通知を送受信する

ハンドラへ `IProgress<VivariumProgress>` または `VivariumRequestContext` を引数宣言するだけで、ワイヤ引数から除外されて自動注入されます。

- `progress.Report(new VivariumProgress(0.5, "半分完了"))` または `ctx.ReportProgress(0.5, "半分完了")` で通知します。
- 進捗率はホスト側で `0.0` 〜 `1.0` にクランプされ、`NaN` は `0.0` として扱われます。
- 同一セッションの `ClientSession` は通知と RPC 応答を単一 FIFO チャネルで送出するため、最後の `1.0` 通知が戻り値に追い越されません。

Python の同期クライアントと `asyncio` クライアントのどちらでも `on_progress=` を渡せます。

```python
import asyncio
import calc


def run_sync() -> None:
    with calc.connect() as app:
        app.calc.run(steps=3, on_progress=lambda p, msg: print(f"[sync] {p:.0%} {msg}"))


async def run_async() -> None:
    async with await calc.connect_async() as app:
        await app.calc.run(steps=3, on_progress=lambda p, msg: print(f"[async] {p:.0%} {msg}"))


run_sync()
asyncio.run(run_async())
```

## 3. 2 段階キャンセルを使い分ける

| 手段 | 対象範囲 | 動作 | 使いどころ |
| --- | --- | --- | --- |
| Python の `timeout=` | 単一 RPC リクエスト | Python が `$/cancelRequest` を送信し、C# の `CancellationToken` を発火する。Python 側には `concurrent.futures.TimeoutError` が送出される。 | 正常稼働中の計算だけを打ち切り、接続は維持したい場合 |
| ホストの `KillScript` / `RunScriptAsync(..., ct)` | Python プロセスツリー全体 | 子プロセスおよび孫プロセスツリーごと強制終了する。 | 無限ループや C 拡張ブロックで `$/cancelRequest` に応答できない場合 |

協調キャンセルを受けたハンドラが `OperationCanceledException` を投げると、ホストは `-32003`（`VivariumErrorCodes.OperationCancelled`）で応答し、リクエストスロットを安全に破棄します。

```python
import concurrent.futures
import calc

with calc.connect() as app:
    try:
        app.calc.run(steps=100, timeout=0.05)
    except concurrent.futures.TimeoutError:
        print("キャンセルを送信しました。同じ接続で次の RPC を呼べます。")
    assert app.ping()["protocolVersion"] == "1.0"
```
