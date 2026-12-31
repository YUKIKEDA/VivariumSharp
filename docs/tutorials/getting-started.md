---
sidebar_label: 最初のプラグインを作る
sidebar_position: 1
---

# 最初の Python プラグインを作る

このチュートリアルでは、コンソールアプリに `[VivariumContract]` を定義し、Python プラグインから RPC 呼び出し・イベント受信・ゼロコピー共有メモリ読み書きを実行します。

## 前提条件

- .NET 10 SDK
- Python 3.11 以降

## 1. 契約クラスを定義する

`Program.cs` に `partial` クラスを作成し、`[VivariumContract]`・`[VivariumCommand]`・`[VivariumQuery]`・`[VivariumEvent]` を付与します。

```csharp compile
using System.Collections.Generic;
using VivariumSharp;

namespace TutorialApp;

public sealed record Greeting(string Message, int Count);

[VivariumContract("greeter")]
[VivariumEvent("greeting.sent", typeof(Greeting), Summary = "挨拶を送信したときに通知します。")]
public sealed partial class GreeterContract
{
    private int _count;

    [VivariumCommand("greeting.hello")]
    public Greeting SayHello(string name)
    {
        _count++;
        var result = new Greeting($"こんにちは、{name} さん。", _count);
        PublishGreetingSent(result);
        return result;
    }

    [VivariumQuery("greeting.count")]
    public int GetCount() => _count;
}
```

ビルドすると、同梱の Roslyn Source Generator が `CreateHost`、`PublishGreetingSent`、および `ExportPythonSdk` を生成します。

## 2. ホストを起動し、Python SDK を出力して実行する

`Main` メソッドで `ExportPythonSdk` を呼び出して Python パッケージを書き出し、`VivariumHost.RunScriptAsync` でプラグインを実行します。

```csharp
using VivariumSharp;
using TutorialApp;

string sdkDir = Path.Combine(AppContext.BaseDirectory, "sdk");
GreeterContract.ExportPythonSdk(sdkDir);

var contract = new GreeterContract();
await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
{
    WindowTitle = "Greeter Tutorial",
});
host.Start();

VivariumScriptResult result = await host.RunScriptAsync(new VivariumScriptOptions
{
    ScriptPath = Path.Combine(AppContext.BaseDirectory, "hello.py"),
    SdkDirectory = sdkDir,
    Timeout = TimeSpan.FromSeconds(30),
    OnOutput = line => Console.WriteLine(line.Line),
});

Console.WriteLine($"ExitCode={result.ExitCode}");
```

## 3. Python スクリプトを作成する

`hello.py` を作成し、生成された `greeter` パッケージからホストへ接続します。

```python
import greeter

with greeter.connect() as app:
    app.add_event_listener(lambda topic, payload: print(f"[EVENT] {topic}: {payload}"))
    res = app.greeting.hello(name="World")
    print(res.message, f"(count={app.greeting.count()})")
```

## 4. 実行結果を確認する

```bash
dotnet run -c Release
```

次の出力が表示されれば成功です。

```text
[EVENT] greeting.sent: {'message': 'こんにちは、World さん。', 'count': 1}
こんにちは、World さん。 (count=1)
ExitCode=0
```

## 次のステップ

- デスクトップ GUI アプリと組み合わせる場合は [WPF デスクトップアプリに組み込む](wpf-desktop-plugin.md) を参照してください。
- 大容量配列をゼロコピーでやり取りする場合は [ゼロコピーテンソルを転送する](../how-to/zero-copy-tensors.md) を参照してください。
