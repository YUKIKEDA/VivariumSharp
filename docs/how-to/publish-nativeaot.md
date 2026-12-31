---
sidebar_label: NativeAOT 単一バイナリとして公開する
sidebar_position: 8
---

# NativeAOT 単一バイナリとして公開する

VivariumSharp はランタイム・生成コーデックともにリフレクションを使用せず、`IsAotCompatible=true` と `EnableTrimAnalyzer=true` で検証済みです。`PublishAot=true` で単一ネイティブバイナリに公開できます。

## 前提知識

- [ゼロリフレクション Source Generator の設計](../explanation/zero-reflection-source-generator.md)
- [属性・契約・Roslyn 診断](../reference/csharp-attributes-and-contracts.md)

## 1. NuGet パッケージ参照時の `.csproj` 設定

NuGet パッケージ（`VivariumSharp`）を利用するコンシューマーアプリでは、追加の MSBuild ワークアラウンドは不要です。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <IsAotCompatible>true</IsAotCompatible>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="VivariumSharp" Version="0.1.0" />
  </ItemGroup>
</Project>
```

各プラットフォーム向けの公開コマンドは次のとおりです（対象 OS 上で実行します）。

```bash
# Windows (x64)
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o artifacts/publish-win

# Linux (x64)
dotnet publish -c Release -r linux-x64 -p:PublishAot=true -o artifacts/publish-linux

# macOS (Apple Silicon)
dotnet publish -c Release -r osx-arm64 -p:PublishAot=true -o artifacts/publish-osx
```

## 2. AOT 互換性を維持する契約設計チェックリスト

- 契約クラスはトップレベル・非ジェネリックの `partial class` にする（`VIV001`）。
- RPC ハンドラメソッドは非静的・非ジェネリックのインスタンスメソッドにする（`VIV004`）。
- DTO はプライマリコンストラクタ付き `record`、またはパブリック `get` / `set`（`init`・`required`）プロパティ付き `class` / `struct` を使う。
- 多態型は `[JsonPolymorphic]` と `[JsonDerivedType]` で全派生型をコンパイル時に列挙する（`VIV007`）。
- `JsonSerializer.Serialize` などのリフレクションベースシリアライズを契約外で混入させない。

## 3. リポジトリ内で `ProjectReference` を使う場合の `NETSDK1207` 回避

ソースリポジトリ内で `VivariumSharp.Generator`（`netstandard2.0` ターゲット）を `<ProjectReference>` で参照している場合、そのまま `dotnet publish -p:PublishAot=true` を実行すると `NETSDK1207` が発生します。

`samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj` と同じように、通常ビルド時は `ProjectReference`、AOT 公開時はビルド済み DLL を `<Analyzer>` として切り替えます。

```xml
<ItemGroup>
  <ProjectReference Include="..\..\src\VivariumSharp\VivariumSharp.csproj" />
  <ProjectReference Include="..\..\src\VivariumSharp.Generator\VivariumSharp.Generator.csproj"
                    OutputItemType="Analyzer"
                    ReferenceOutputAssembly="false"
                    Condition="'$(PublishAot)' != 'true'" />
  <Analyzer Include="..\..\src\VivariumSharp.Generator\bin\Release\netstandard2.0\VivariumSharp.Generator.dll"
            Condition="'$(PublishAot)' == 'true'" />
</ItemGroup>
```

AOT 公開前に `dotnet build src/VivariumSharp.Generator/VivariumSharp.Generator.csproj -c Release` でジェネレーター DLL が存在することを保証してください。

## 4. 公開バイナリの検証手順

CI（`.github/workflows/ci.yml`）では、毎回次の 2 段階で NativeAOT と NuGet 消費の健全性を検証しています。

1. `samples/VivariumSharp.Sample` を `win-x64` / `PublishAot=true` で公開し、生成された `.exe` を実行して `STUDIO_DEMO_OK` を確認する。
2. リポジトリツリー外の一時ディレクトリに新規コンシューマー `.csproj`（`GenerateDocumentationFile=true`、`TreatWarningsAsErrors=true`、`PackageReference Include="VivariumSharp"`）を作成し、JIT と NativeAOT の双方で `CONSUMER_SMOKE_OK` を確認する。

## 関連ページ

- [ゼロリフレクション Source Generator の設計](../explanation/zero-reflection-source-generator.md)
- [ポータブル CPython を同梱・配布する](bundle-portable-python.md)
