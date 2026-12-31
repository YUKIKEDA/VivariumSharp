---
sidebar_label: NativeAOT 単一バイナリとして公開する
sidebar_position: 7
---

# NativeAOT 単一バイナリとして公開する

`VivariumSharp` と `VivariumSharp.Generator` はリフレクションを一切使用しないため、`PublishAot=true` および IL Trimming 警告ゼロで単一ネイティブバイナリに公開できます。

## プロジェクト設定

コンシューマーアプリの `.csproj` に `PublishAot` を有効化します（NuGet パッケージ利用時は追加設定不要です）。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <IsAotCompatible>true</IsAotCompatible>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="VivariumSharp" Version="0.1.0" />
  </ItemGroup>
</Project>
```

## 公開コマンド

```bash
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o artifacts/publish
```

リポジトリ内のサンプルでは、次のコマンドでそのまま確認できます。

```bash
dotnet publish samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj -c Release -r win-x64 -p:PublishAot=true -o artifacts/sample-aot
./artifacts/sample-aot/VivariumSharp.Sample.exe
```

## ソースリポジトリ内で `ProjectReference` を使う場合

`VivariumSharp.Generator` は `netstandard2.0` ターゲットのため、`dotnet publish -p:PublishAot=true` を実行すると `NETSDK1207` が発生する場合があります。`samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj` と同様に、`Condition="'$(PublishAot)' != 'true'"` で `ProjectReference` を切り替え、AOT 公開時はビルド済み DLL を `<Analyzer>` として参照してください。
