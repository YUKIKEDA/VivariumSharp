# VivariumSharp リポジトリ開発ガイド（エージェント向け）

各規範・契約・検証ルールを **単一情報源** に集約し、手作業のレビューではなくコンパイラ・アナライザ・フォーマッタ・自動テストで機械的に強制します。

## 単一情報源（Single Sources of Truth）

| 関心事 | 正本 | 生成物 / 利用先 |
| --- | --- | --- |
| RPC 契約・DTO・イベント・エラー | `[VivariumContract]` を付けた C# `partial` クラス | `VivariumSharp.Generator` → `*.Vivarium.g.cs`（JSON コーデック + `__PythonInitPy`） |
| 依存ゼロ Python ゲストランタイム | `src/VivariumSharp/Python/vivarium_guest_runtime/{_errors,_shm,_runtime}.py` | `VivariumGuestRuntimeTemplates`（埋め込みリソース）→ `ExportPythonSdk()` |
| API リファレンスドキュメント | 公開アセンブリ `VivariumSharp.dll` + 手書き解説 | `docs/reference/*.md`（`DocumentationIntegrityTests` が網羅率 100% とコンパイルを検証） |

## 強制される開発規範・不変条件

| 規範 | 強制手段 |
| --- | --- |
| C# の全アクセスレベル（`public` / `internal` / `protected` / `private`）への XML `///` ドキュメントコメント | `CS1591` + `GenerateDocumentationFile=true` + `TreatWarningsAsErrors=true` + `CodeStandardsTests.AllCSharpDeclarations_CarryXmlDocComments` + `CompiledXmlDocs_HaveSummariesAndParamTags` |
| Python テンプレート・生成 SDK・サンプルプラグインのモジュール / クラス / 関数（`_private` 含む）Google スタイル docstring | `pyproject.toml`（`ruff` `D` ルール、`convention = "google"`）+ `CodeStandardsTests.PythonTemplatesGeneratedSdkAndPlugins_CarryCompleteDocstrings` |
| 非自明な手書きソース（45 行以上）への意図・不変条件・境界制約を説明するインラインコメント（`//` / `#`） | `CodeStandardsTests.NonTrivialSourceFiles_CarryExplanatoryInlineComments` |
| C# 静的解析・AOT / Trim 安全性・コードスタイル | `Directory.Build.props`（`AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild=true`, `TreatWarningsAsErrors=true`）、`IsAotCompatible=true`、`EnableTrimAnalyzer=true`、`.editorconfig`（`IDE0005` 等） |
| Python 静的解析・3 OS 型チェック | `ruff check` + `ty check --error-on-warning --python-platform {win32,linux,darwin}` |
| コードフォーマット・改行コード統一 | `dotnet format --verify-no-changes`、`ruff format --check`、`.editorconfig`、`.gitattributes` |
| Wire / 並行性 / SHM / 敵対的エッジケース不変条件 | `VivariumSharp.Tests` + `VivariumSharp.E2ETests`（実 Python 3.15） |
| Out-of-tree NuGet 消費（JIT + NativeAOT）・ドキュメントリンク切れ防止 | `.github/workflows/ci.yml`（NuGet コンシューマー検証）+ `npm --prefix website run typecheck` / `build:all` |

## プッシュ前チェック

1. `dotnet format VivariumSharp.sln --verify-no-changes`
2. `dotnet build VivariumSharp.sln -c Release -warnaserror`
3. `dotnet test VivariumSharp.sln -c Release --no-build`（`CodeStandardsTests`・`DocumentationIntegrityTests`・E2E 適合テストを含む）
4. エクスポートした Python SDK と `samples/**/Plugins` に対して `ruff check`、`ruff format --check`、`ty check --error-on-warning --python-platform {win32,linux,darwin}`
5. `dotnet publish samples/VivariumSharp.Sample/VivariumSharp.Sample.csproj -c Release -r win-x64 -p:PublishAot=true` とバイナリ実行
6. `dotnet run --project samples/VivariumSharp.WpfSample/VivariumSharp.WpfSample.csproj -c Release -- --headless-smoke`（Windows）
7. `npm --prefix website run typecheck` および `npm --prefix website run build:all`（`docs/**` / `website/**` 変更時）
