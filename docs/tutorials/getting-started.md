---
sidebar_label: 最初のプラグインを動かす
sidebar_position: 1
---

# 最初の Python プラグインをゼロから動かす

このチュートリアルでは、新規 `.NET 10` コンソールプロジェクトを作成し、C# ホストと Python プラグイン間で次の 4 つを動かします。

1. コマンド呼び出し（`greeting.hello`）とクエリ呼び出し（`greeting.count`）
2. ホストから Python へのイベントブロードキャスト（`greeting.sent`）
3. 型付きドメインエラー（`GreeterError`）の送出と捕捉
4. 自動生成された Python ゲストパッケージの構造確認

設計理由や内部動作は解説セクションで扱います。ここではまず動くコードを手元で確認します。

## 前提条件を確認する

シェルで .NET 10 SDK と Python 3.11 以降が利用できることを確認します。

```bash
dotnet --version
python --version
```

`10.0.x` および `Python 3.11` 以降が表示されていれば準備完了です。

## 1. プロジェクトを作成する

コンソールアプリを作成し、`VivariumSharp` パッケージを追加します。

```bash
dotnet new console -n FirstPlugin
cd FirstPlugin
dotnet add package VivariumSharp --version 0.1.0
```

作成するファイル構成は次のとおりです。

```text
FirstPlugin/
├── FirstPlugin.csproj
├── Program.cs      # 契約定義とホスト起動処理
└── hello.py        # 実行する Python プラグイン
```

`FirstPlugin.csproj` では `hello.py` が出力ディレクトリへコピーされるように `<None>` 項目を追加します。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="VivariumSharp" Version="0.1.0" />
  </ItemGroup>
  <ItemGroup>
    <None Update="hello.py" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
```

## 2. 契約クラスとホスト起動処理を `Program.cs` に書く

次のコード全体を `Program.cs` にそのまま貼り付けてください。このコードブロックは `DocumentationIntegrityTests` によって実際にコンパイル検証されています。

```csharp compile
using System;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using VivariumSharp;

namespace FirstPlugin;

/// <summary>挨拶 API が返す DTO。</summary>
public sealed record Greeting(string Message, int Count);

/// <summary>挨拶 API で発生し得る型付きドメインエラー。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EmptyName), "empty_name")]
public abstract record GreeterError
{
    private GreeterError() { }
    public sealed record EmptyName(string Reason) : GreeterError;
}

/// <summary>ホストが公開する RPC 契約。</summary>
[VivariumContract("greeter")]
[VivariumEvent("greeting.sent", typeof(Greeting), Summary = "挨拶を送信したときに通知します。")]
public sealed partial class GreeterContract
{
    private int _count;

    [VivariumCommand("greeting.hello", Throws = typeof(GreeterError))]
    public Greeting SayHello(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new VivariumDomainException<GreeterError>(
                new GreeterError.EmptyName("name は空にできません。"),
                "入力検証エラー");
        }

        _count++;
        var result = new Greeting($"こんにちは、{name} さん。", _count);
        PublishGreetingSent(result);
        return result;
    }

    [VivariumQuery("greeting.count")]
    public int GetCount() => _count;
}

internal static class Program
{
    public static async Task<int> Main()
    {
        string sdkDir = Path.Combine(AppContext.BaseDirectory, "sdk");
        string scriptPath = Path.Combine(AppContext.BaseDirectory, "hello.py");

        // 1. ビルド時に生成された依存ゼロ Python SDK を書き出す。
        Directory.CreateDirectory(sdkDir);
        GreeterContract.ExportPythonSdk(sdkDir);

        // 2. 契約からホストを生成して IPC リスナーを開始する。
        var contract = new GreeterContract();
        await using VivariumHost host = contract.CreateHost(new VivariumHostOptions
        {
            WindowTitle = "FirstPlugin Tutorial",
        });
        host.Start();

        // 3. 監視付きで Python スクリプトを実行する。
        VivariumScriptResult result = await host.RunScriptAsync(new VivariumScriptOptions
        {
            ScriptPath = scriptPath,
            SdkDirectory = sdkDir,
            Timeout = TimeSpan.FromSeconds(30),
            OnOutput = static line =>
            {
                if (line.IsStderr) Console.Error.WriteLine(line.Line);
                else Console.WriteLine(line.Line);
            },
        }).ConfigureAwait(false);

        Console.WriteLine($"ExitCode={result.ExitCode}");
        return result.ExitCode;
    }
}
```

このファイルには 3 つのポイントがあります。

- `GreeterContract` を `partial` クラスにすることで、`VivariumSharp.Generator` が `CreateHost`、`PublishGreetingSent`、`ExportPythonSdk` を自動生成します（詳細は [属性・契約・Roslyn 診断](../reference/csharp-attributes-and-contracts.md) を参照してください）。
- `GreeterError` に `[JsonPolymorphic]` と `[JsonDerivedType]` を付けると、Python 側にも同じ構造の `@dataclass` と `GreeterErrorError` 例外が生成されます。
- `await using VivariumHost host` により、終了時に IPC リスナー・実行中スクリプト・共有メモリがまとめて解放されます。

## 3. Python プラグイン `hello.py` を書く

プロジェクト直下に `hello.py` を作成します。

```python
import greeter

with greeter.connect() as app:
    # ホストからのイベント通知を受け取るコールバックを登録する。
    app.add_event_listener(lambda topic, payload: print(f"[EVENT] {topic}: {payload}"))

    res = app.greeting.hello(name="World")
    print(res.message, f"(count={app.greeting.count()})")

    # 型付きドメインエラーを受け取り、detail を型で分岐する。
    try:
        app.greeting.hello(name="   ")
    except greeter.GreeterErrorError as exc:
        match exc.detail:
            case greeter.GreeterErrorEmptyName(reason=reason):
                print(f"[DOMAIN_ERROR] {reason}")
```

`with greeter.connect() as app:` は、ホストが子プロセス環境変数に設定した `GREETER_PIPE` と `GREETER_TOKEN` を自動で読み取って接続・認証します。

## 4. 実行して出力と生成 SDK を確認する

次のコマンドでビルドと実行を行います。

```bash
dotnet run -c Release
```

次の 4 行が表示されれば成功です。

```text
[EVENT] greeting.sent: {'message': 'こんにちは、World さん。', 'count': 1}
こんにちは、World さん。 (count=1)
[DOMAIN_ERROR] name は空にできません。
ExitCode=0
```

あわせて `bin/Release/net10.0/sdk/greeter/` の中身を確認すると、次の 5 ファイルが出力されています。

```text
sdk/greeter/
├── __init__.py     # 契約固有の Client / AsyncClient / DTO / 例外 / Events
├── _errors.py      # 共通 RPC 例外階層
├── _runtime.py     # Named Pipe / Unix Domain Socket + LSP フレーミング通信
├── _shm.py         # 共有メモリ・DLPack ビュー
└── py.typed        # PEP 561 型情報マーカー（Pylance / Pyright / ty 対応）
```

これらのファイルはすべて Python 標準ライブラリのみで動作するため、`pip install` は不要です。

## 振り返りと次のステップ

このチュートリアルで、契約クラス 1 つから C# コーデックと Python SDK を同時生成し、型安全な双方向通信を動かしました。

- トランザクション、進捗通知、協調キャンセル、ゼロコピー共有メモリを追加するには [トランザクション・進捗キャンセル・ゼロコピー共有メモリを追加する](transactions-and-tensors.md) に進んでください。
- WPF デスクトップアプリに組み込むには [WPF デスクトップアプリに組み込む](wpf-desktop-plugin.md) を参照してください。
- なぜリフレクションなしで C# と Python の両方を生成できるのかは [ゼロリフレクション Source Generator の設計](../explanation/zero-reflection-source-generator.md) を参照してください。
