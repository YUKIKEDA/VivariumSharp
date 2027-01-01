using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VivariumSharp.Generator;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// <see cref="VivariumSourceGenerator"/> の診断ルール（VIV001..VIV007）とコード生成結果を検証します。
/// </summary>
public sealed class GeneratorTests
{
    /// <summary>指定ソースに対して Roslyn Source Generator を実行し診断と出力を取得します。</summary>
    private static (ImmutableArray<Diagnostic> Diagnostics, GeneratorDriverRunResult RunResult) RunGenerator(string source)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        // .NET ランタイムの最小参照セットを構築し、生成コードの完全な型解決を確認します。
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonPolymorphicAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Memory.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }

        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            [syntaxTree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        // C# ソース生成と診断出力をインメモリで完結させてテストを高速化します。
        var generator = new VivariumSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diags);
        return (diags, driver.GetRunResult());
    }

    /// <summary>非 partial 契約が VIV001 を報告することを検証します。</summary>
    [Fact]
    public void NonPartialContract_ReportsViv001()
    {
        var (diags, _) = RunGenerator("""
            using VivariumSharp;
            [VivariumContract("demo")]
            public class BadContract { }
            """);
        Assert.Contains(diags, d => d.Id == "VIV001");
    }

    /// <summary>不正パッケージ名が VIV002 を報告することを検証します。</summary>
    [Fact]
    public void InvalidPackageName_ReportsViv002()
    {
        var (diags, _) = RunGenerator("""
            using VivariumSharp;
            [VivariumContract("Bad-Pkg")]
            public partial class BadContract { }
            """);
        Assert.Contains(diags, d => d.Id == "VIV002");
    }

    /// <summary>予約接頭辞・重複ワイヤ名が VIV003 を報告することを検証します。</summary>
    [Fact]
    public void ReservedAndDuplicateWireNames_ReportViv003()
    {
        var (diags, _) = RunGenerator("""
            using VivariumSharp;
            [VivariumContract("demo")]
            public partial class BadContract
            {
                [VivariumCommand("rpc.ping")]
                public void Reserved() { }
                [VivariumCommand("a.b")]
                public void One() { }
                [VivariumCommand("a.b")]
                public void Two() { }
            }
            """);
        Assert.Equal(2, diags.Count(d => d.Id == "VIV003"));
    }

    /// <summary>戻り値を持たないクエリが VIV005 を報告することを検証します。</summary>
    [Fact]
    public void VoidOrTaskQuery_ReportsViv005()
    {
        var (diags, _) = RunGenerator("""
            using System.Threading.Tasks;
            using VivariumSharp;
            [VivariumContract("demo")]
            public partial class BadContract
            {
                [VivariumQuery("q.void")]
                public void VoidQ() { }
                [VivariumQuery("q.task")]
                public Task TaskQ() => Task.CompletedTask;
            }
            """);
        Assert.Equal(2, diags.Count(d => d.Id == "VIV005"));
    }

    /// <summary>プリミティブ Throws 型が VIV006 を報告することを検証します。</summary>
    [Fact]
    public void PrimitiveThrows_ReportsViv006()
    {
        var (diags, _) = RunGenerator("""
            using VivariumSharp;
            [VivariumContract("demo")]
            public partial class BadContract
            {
                [VivariumCommand("cmd.fail", Throws = typeof(int))]
                public void Fail() { }
            }
            """);
        Assert.Contains(diags, d => d.Id == "VIV006");
    }

    /// <summary>DerivedType のない判別共用体が VIV007 を報告することを検証します。</summary>
    [Fact]
    public void PolymorphicWithoutDerivedType_ReportsViv007()
    {
        var (diags, _) = RunGenerator("""
            using System.Text.Json.Serialization;
            using VivariumSharp;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            public abstract record EmptyUnion;
            [VivariumContract("demo")]
            public partial class BadContract
            {
                [VivariumCommand("cmd.union")]
                public void Take(EmptyUnion u) { }
            }
            """);
        Assert.Contains(diags, d => d.Id == "VIV007");
    }

    /// <summary>正常契約から C# ホスト拡張と Python SDK の双方が生成されることを検証します。</summary>
    [Fact]
    public void ValidContract_EmitsCSharpAndPythonSdk()
    {
        var (diags, run) = RunGenerator("""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using VivariumSharp;
            namespace Demo;
            public record Item(int Id, string Name);
            [VivariumContract("demo_app")]
            [VivariumEvent("item.created", typeof(Item))]
            public partial class DemoContract
            {
                [VivariumQuery("item.get")]
                public ValueTask<Item> GetAsync(int id, CancellationToken ct) => ValueTask.FromResult(new Item(id, "ok"));
            }
            """);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Single(run.GeneratedTrees);
        string text = run.GeneratedTrees[0].GetText().ToString();
        Assert.Contains("ExportPythonSdk", text);
        Assert.Contains("PublishItemCreated", text);
        Assert.Contains("CreateHost", text);
        Assert.Contains("def connect(", text);
        Assert.Contains("async def connect_async(", text);
    }

    /// <summary>XML summary にバックスラッシュ・三重クォート・末尾クォートが含まれても Python docstring 構文が壊れないことを検証します。</summary>
    [Fact]
    public void DocstringSpecialCharacters_EmitValidPythonSyntax()
    {
        var (diags, run) = RunGenerator("""""
            using VivariumSharp;
            namespace DocEdge;
            /// <summary>Path C:\Users\admin\u0000 and """triple""" end "quote"</summary>
            public record TrickyDto(string Value);
            [VivariumContract("doc_edge")]
            public partial class DocEdgeContract
            {
                /// <summary>Calls with """quotes""" and trailing \"</summary>
                [VivariumQuery("edge.get")]
                public TrickyDto Get(TrickyDto input) => input;
                /// <summary>Ends with triple """</summary>
                [VivariumQuery("edge.triple")]
                public string Triple() => "ok";
                /// <summary>Ends with quad """"</summary>
                [VivariumQuery("edge.quad")]
                public string Quad() => "ok";
            }
            """"");
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        string generated = run.GeneratedTrees[0].GetText().ToString();

        // 生成 C# ソースから動的長さの raw string literal 本文を抽出して Python ast.parse / compile に通す。
        string pySource = ExtractPythonInitPy(generated);
        AssertPythonCompiles(pySource, "docstring_edge");
    }

    /// <summary>生成 C# ソース内の <c>__PythonInitPy</c> 生文字列リテラル本文を抽出します。</summary>
    private static string ExtractPythonInitPy(string generated)
    {
        const string marker = "private static readonly string __PythonInitPy = ";
        int start = generated.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int firstLineEnd = generated.IndexOf('\n', start);
        string openQuotes = generated[(start + marker.Length)..firstLineEnd].Trim();
        int closeIdx = generated.LastIndexOf(openQuotes + ";", StringComparison.Ordinal);
        string body = generated[(firstLineEnd + 1)..closeIdx];
        string[] lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return string.Join("\n", lines.Select(l => l.Length >= 8 ? l[8..] : l));
    }

    /// <summary>Python の <c>ast.parse</c> と <c>compile(..., "exec")</c> で重複引数等のシンボルエラーまで検証します。</summary>
    private static void AssertPythonCompiles(string pySource, string label)
    {
        string tempPy = Path.Combine(Path.GetTempPath(), $"viv_{label}_{Guid.NewGuid():N}.py");
        try
        {
            File.WriteAllText(tempPy, pySource, new System.Text.UTF8Encoding(false));
            VivariumPythonResolution py = VivariumPython.Resolve();
            var psi = new System.Diagnostics.ProcessStartInfo(py.ExecutablePath)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import ast, pathlib, sys; p = sys.argv[1]; s = pathlib.Path(p).read_text(encoding='utf-8'); ast.parse(s, filename=p); compile(s, p, 'exec')");
            psi.ArgumentList.Add(tempPy);
            using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi)!;
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"Python 構文／コンパイルエラー: {stderr}\n---SOURCE---\n{pySource}");
        }
        finally
        {
            if (File.Exists(tempPy))
            {
                File.Delete(tempPy);
            }
        }
    }

    /// <summary>計算プロパティ付き record・継承 DTO／判別共用体・非 record readonly struct が警告・エラーなしで往復することを検証します。</summary>
    [Fact]
    public async Task DtoExtraction_HandlesComputedPropsInheritanceAndReadonlyStruct()
    {
        const string source = """
            using System.Text.Json.Serialization;
            using System.Threading.Tasks;
            using VivariumSharp;
            namespace DtoCases;
            public sealed record UserDto(int Id, string Name)
            {
                public string Display => $"{Id}:{Name}";
            }
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(ValErr), "val")]
            public abstract record BaseErr(string Code);
            public sealed record ValErr(string Code, string Field) : BaseErr(Code);
            public class BaseEntity
            {
                public string Id { get; set; } = string.Empty;
            }
            public sealed class DerivedEntity : BaseEntity
            {
                public int Score { get; set; }
            }
            public readonly struct Vec2
            {
                public Vec2(double x, double y) { X = x; Y = y; }
                public double X { get; }
                public double Y { get; }
            }
            [VivariumContract("dto_cases")]
            public partial class DtoContract
            {
                [VivariumQuery("dto.user")]
                public UserDto EchoUser(UserDto u) => u;
                [VivariumQuery("dto.err")]
                public BaseErr EchoErr(BaseErr e) => e;
                [VivariumQuery("dto.entity")]
                public DerivedEntity EchoEntity(DerivedEntity e) => e;
                [VivariumQuery("dto.vec")]
                public Vec2 EchoVec(Vec2 v) => v;
            }
            """;

        var syntaxTree = CSharpSyntaxTree.ParseText(source);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonPolymorphicAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Memory.dll", "System.Threading.Tasks.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }

        var compilation = CSharpCompilation.Create(
            "DtoCasesAsm",
            [syntaxTree],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> diags);
        var allErrors = diags.Concat(updated.GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(allErrors.Count == 0, string.Join("\n", allErrors));

        using var ms = new MemoryStream();
        var emitResult = updated.Emit(ms);
        Assert.True(emitResult.Success, string.Join("\n", emitResult.Diagnostics));
        ms.Position = 0;
        var asm = System.Reflection.Assembly.Load(ms.ToArray());
        Type contractType = asm.GetType("DtoCases.DtoContract")!;
        object contract = Activator.CreateInstance(contractType)!;
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;

        async Task<string> InvokeAsync(string methodName, string json)
        {
            var mi = contractType.GetMethod(methodName, flags)!;
            byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
            var task = (Task<byte[]>)mi.Invoke(contract, [null!, new ReadOnlyMemory<byte>(payload)])!;
            return System.Text.Encoding.UTF8.GetString(await task);
        }

        string userJson = await InvokeAsync("__Dispatch_DtoUser", "{\"u\":{\"id\":7,\"name\":\"Alice\"}}");
        Assert.Equal("{\"id\":7,\"name\":\"Alice\"}", userJson);

        string errJson = await InvokeAsync("__Dispatch_DtoErr", "{\"e\":{\"kind\":\"val\",\"code\":\"E1\",\"field\":\"name\"}}");
        Assert.Contains("\"code\":\"E1\"", errJson);
        Assert.Contains("\"field\":\"name\"", errJson);

        string entJson = await InvokeAsync("__Dispatch_DtoEntity", "{\"e\":{\"id\":\"x-1\",\"score\":99}}");
        Assert.Contains("\"id\":\"x-1\"", entJson);
        Assert.Contains("\"score\":99", entJson);

        string vecJson = await InvokeAsync("__Dispatch_DtoVec", "{\"v\":{\"x\":1.5,\"y\":2.5}}");
        Assert.Equal("{\"x\":1.5,\"y\":2.5}", vecJson);
    }

    /// <summary>List/Map 未使用時の import builtins 除去と、予約引数名（timeout/onProgress/self）のエスケープおよび compile() 成功を検証します。</summary>
    [Fact]
    public void NoListOrMapAndReservedParamNames_EmitCleanCompilablePython()
    {
        var (diags, run) = RunGenerator("""
            using VivariumSharp;
            namespace CleanPy;
            [VivariumContract("clean_py")]
            public partial class CleanPyContract
            {
                /// <summary>Python の builtins.dict と同等のキー名を返します。</summary>
                [VivariumQuery("op.run")]
                public string Run(
                    int timeout = 30,
                    string onProgress = "ok",
                    string self = "me",
                    string prefix = "builtins.str") =>
                    $"{timeout}:{onProgress}:{self}:{prefix}";
            }
            """);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        string pySource = ExtractPythonInitPy(run.GeneratedTrees[0].GetText().ToString());
        Assert.DoesNotContain("import builtins", pySource);
        Assert.Contains("timeout_: int = 30", pySource);
        Assert.Contains("on_progress_: str = \"ok\"", pySource);
        Assert.Contains("self_: str = \"me\"", pySource);
        AssertPythonCompiles(pySource, "clean_py");
    }

    /// <summary>ディスパッチャ名衝突・Python メソッド名衝突・Client 予約メンバー名衝突がすべて VIV008 を報告することを検証します。</summary>
    [Fact]
    public void NameCollisions_ReportViv008()
    {
        var (diags, _) = RunGenerator("""
            using VivariumSharp;
            namespace Collide;
            [VivariumContract("collide_app")]
            public partial class CollideContract
            {
                [VivariumQuery("a.b_c")]
                public int First() => 1;
                [VivariumQuery("a_b.c")]
                public int Second() => 2;
                [VivariumQuery("note.getId")]
                public int GetId1() => 3;
                [VivariumQuery("note.get_id")]
                public int GetId2() => 4;
                [VivariumQuery("ping")]
                public int BadPing() => 5;
                [VivariumQuery("close")]
                public int BadClose() => 6;
                [VivariumQuery("close.now")]
                public int BadCloseNs() => 7;
            }
            """);
        Assert.True(diags.Count(d => d.Id == "VIV008") >= 5, string.Join("\n", diags));
    }

    /// <summary>ネストした List/配列/Dictionary が CS0136 や Python シャドウを起こさずコンパイル成功することを検証します。</summary>
    [Fact]
    public void NestedCollections_CompileInCSharpAndPython()
    {
        const string code = """
            using System.Collections.Generic;
            using VivariumSharp;
            namespace NestedDemo;
            [VivariumContract("nested_demo")]
            public partial class NestedContract
            {
                [VivariumQuery("matrix.echo")]
                public List<List<int>> EchoMatrix(List<List<int>> m) => m;
                [VivariumQuery("jagged.echo")]
                public int[][] EchoJagged(int[][] arr) => arr;
                [VivariumQuery("map.echo")]
                public Dictionary<string, Dictionary<string, List<int>>> EchoMap(
                    Dictionary<string, Dictionary<string, List<int>>> map) => map;
            }
            """;
        var (diags, run) = RunGenerator(code);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);

        // 生成 C# コードを含めて実際に Emit 検証する。
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Memory.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }
        var comp = CSharpCompilation.Create(
            "NestedTestAsm",
            [CSharpSyntaxTree.ParseText(code)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(comp, out Compilation updated, out ImmutableArray<Diagnostic> genDiags);
        Assert.DoesNotContain(genDiags, d => d.Severity == DiagnosticSeverity.Error);
        using var ms = new MemoryStream();
        var emit = updated.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

        string pySource = ExtractPythonInitPy(run.GeneratedTrees[0].GetText().ToString());
        Assert.Contains("def _viv_enc_0(", pySource);
        Assert.Contains("def _viv_dec_0(", pySource);
        Assert.All(pySource.Split('\n'), line => Assert.True(line.Length <= 100, $"100 桁超過: ({line.Length}) {line}"));
        AssertPythonCompiles(pySource, "nested_demo");
    }

    /// <summary>値型の default 既定値（Guid/ReadOnlyMemory&lt;byte&gt;/TimeSpan/Half/struct）が非 None 型安全な Python と C# を生成することを検証します。</summary>
    [Fact]
    public void ValueTypeDefaults_EmitTypeSafeCSharpAndPython()
    {
        const string code = """
            using System;
            using VivariumSharp;
            namespace ValDefDemo;
            public readonly record struct Vec2(double X, double Y);
            public sealed record ValContainer(Vec2 Origin = default, Guid Id = default);
            [VivariumContract("val_def")]
            public partial class ValDefContract
            {
                [VivariumQuery("val.echo")]
                public ValContainer Echo(
                    Guid id = default,
                    ReadOnlyMemory<byte> data = default,
                    TimeSpan span = default,
                    Half weight = default,
                    Vec2 origin = default) => new(origin, id);
            }
            """;
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Memory.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }
        var comp = CSharpCompilation.Create(
            "ValDefTestAsm",
            [CSharpSyntaxTree.ParseText(code)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(comp, out Compilation updated, out ImmutableArray<Diagnostic> diags);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        using var ms = new MemoryStream();
        var emit = updated.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

        string pySource = ExtractPythonInitPy(driver.GetRunResult().GeneratedTrees[0].GetText().ToString());
        Assert.Contains("id: str = \"00000000-0000-0000-0000-000000000000\"", pySource);
        Assert.Contains("data: bytes = b\"\"", pySource);
        Assert.Contains("span: float = 0.0", pySource);
        Assert.Contains("weight: float = 0.0", pySource);
        Assert.Contains("origin: Vec2 | None = None", pySource);
        Assert.Contains("default_factory=lambda: Vec2(x=0.0, y=0.0)", pySource);
        Assert.Contains("from dataclasses import dataclass, field", pySource);
        AssertPythonCompiles(pySource, "val_def");
    }

    /// <summary>判別共用体バリアントのプロパティ変更と Null 許容性変更が増分生成キャッシュを正しく更新することを検証します。</summary>
    [Fact]
    public void IncrementalGenerator_UpdatesOnVariantPropertyAndNullabilityChanges()
    {
        const string sourceA = """
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace IncDemo;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(VarA), "a")]
            public abstract record MyUnion
            {
                public sealed record VarA(string Code) : MyUnion;
            }
            [VivariumContract("inc_demo")]
            public partial class IncContract
            {
                [VivariumQuery("u.get")]
                public MyUnion Get(string label) => new MyUnion.VarA(label);
            }
            """;
        const string sourceB = """
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace IncDemo;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(VarA), "a")]
            public abstract record MyUnion
            {
                public sealed record VarA(string Code, int Detail) : MyUnion;
            }
            [VivariumContract("inc_demo")]
            public partial class IncContract
            {
                [VivariumQuery("u.get")]
                public MyUnion Get(string? label) => new MyUnion.VarA(label ?? "x", 1);
            }
            """;

        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonPolymorphicAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Memory.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }

        SyntaxTree treeA = CSharpSyntaxTree.ParseText(sourceA);
        var compA = CSharpCompilation.Create(
            "IncTestAsm",
            [treeA],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compA, out Compilation outA, out ImmutableArray<Diagnostic> diagsA);
        Assert.DoesNotContain(diagsA, d => d.Severity == DiagnosticSeverity.Error);
        using (var msA = new MemoryStream())
        {
            Assert.True(outA.Emit(msA).Success);
        }

        SyntaxTree treeB = CSharpSyntaxTree.ParseText(sourceB);
        Compilation compB = compA.ReplaceSyntaxTree(treeA, treeB);
        driver = driver.RunGeneratorsAndUpdateCompilation(compB, out Compilation outB, out ImmutableArray<Diagnostic> diagsB);
        Assert.DoesNotContain(diagsB, d => d.Severity == DiagnosticSeverity.Error);
        using (var msB = new MemoryStream())
        {
            var emitB = outB.Emit(msB);
            Assert.True(emitB.Success, string.Join("\n", emitB.Diagnostics));
        }
        string pyB = ExtractPythonInitPy(driver.GetRunResult().GeneratedTrees[0].GetText().ToString());
        Assert.Contains("detail: int", pyB);
        Assert.Contains("label: str | None = None", pyB);
        AssertPythonCompiles(pyB, "inc_demo");
    }

    /// <summary>Python トップレベル予約名（Client）および名前空間内 _conn 衝突の VIV008 検出と、PascalCase 型 ID 重複回避を検証します。</summary>
    [Fact]
    public void ReservedPythonTopLevelAndConnCollisions_ReportViv008_And_Item2IsUnique()
    {
        var (reservedDiags, _) = RunGenerator("""
            using VivariumSharp;
            namespace ReservedDemo;
            public sealed record Client(int Id);
            [VivariumContract("reserved_demo")]
            public partial class ReservedContract
            {
                [VivariumQuery("note._conn")]
                public int Conn() => 1;
                [VivariumQuery("client.get")]
                public Client GetClient() => new(1);
            }
            """);
        Assert.True(reservedDiags.Count(d => d.Id == "VIV008") >= 2, string.Join("\n", reservedDiags));

        var (dedupDiags, dedupRun) = RunGenerator("""
            using VivariumSharp;
            namespace NsOne { public sealed record Item(int A); }
            namespace NsTwo { public sealed record Item(int B); }
            namespace NsMain
            {
                public sealed record Item2(int C);
                [VivariumContract("dedup_demo")]
                public partial class DedupContract
                {
                    [VivariumQuery("d.one")]
                    public NsOne.Item One() => new(1);
                    [VivariumQuery("d.two")]
                    public NsTwo.Item Two() => new(2);
                    [VivariumQuery("d.three")]
                    public Item2 Three() => new(3);
                }
            }
            """);
        Assert.DoesNotContain(dedupDiags, d => d.Severity == DiagnosticSeverity.Error);
        string pyDedup = ExtractPythonInitPy(dedupRun.GeneratedTrees[0].GetText().ToString());
        Assert.Contains("class Item:", pyDedup);
        Assert.Contains("class Item2:", pyDedup);
        Assert.Contains("class Item22:", pyDedup);
        AssertPythonCompiles(pyDedup, "dedup_demo");
    }

    /// <summary>to_wire/from_wire 予約回避・同一値エイリアス enum・C# キーワード識別子・NUL 文字エスケープ・decimal 型・100 桁折り返しを検証します。</summary>
    [Fact]
    public void DeepAuditGeneratorFixes_EmitValidCSharpAnd100ColPython()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace DeepAuditGen;

            public enum AliasStatus
            {
                Ok = 0,
                [JsonStringEnumMemberName("success_alias")]
                Success = 0,
                Fail = 1,
            }

            public sealed record ReservedFieldDto(string ToWire, string FromWire, decimal Amount, string @event, string @class);

            [VivariumContract("deep_audit_gen")]
            public partial class DeepAuditContract
            {
                [VivariumQuery("audit.echo")]
                public ReservedFieldDto Echo(ReservedFieldDto dto, AliasStatus status = AliasStatus.Ok, string nulText = "a\0b", decimal price = 12.34m) => dto;

                [VivariumQuery("audit.nested")]
                public Dictionary<string, Dictionary<string, List<int>>> Nested(
                    Dictionary<string, Dictionary<string, List<int>>> data) => data;
            }
            """;
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "System.Memory.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }

        var comp = CSharpCompilation.Create(
            "DeepAuditGenAsm",
            [CSharpSyntaxTree.ParseText(code)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(comp, out Compilation updated, out ImmutableArray<Diagnostic> diags);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        using var ms = new MemoryStream();
        var emit = updated.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

        string pySource = ExtractPythonInitPy(driver.GetRunResult().GeneratedTrees[0].GetText().ToString());
        Assert.Contains("from decimal import Decimal", pySource);
        Assert.Contains("to_wire_: str", pySource);
        Assert.Contains("from_wire_: str", pySource);
        Assert.Contains("amount: Decimal", pySource);
        Assert.Contains("\"a\\x00b\"", pySource);
        Assert.All(pySource.Split('\n'), line => Assert.True(line.Length <= 100, $"100 桁超過: ({line.Length}) {line}"));
        AssertPythonCompiles(pySource, "deep_audit_gen");

        // 重複ワイヤ名を持つ enum は VIV008 で拒否される。
        var (dupWireDiags, _) = RunGenerator("""
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace DupWireEnum;
            public enum BadEnum
            {
                [JsonStringEnumMemberName("same")]
                A = 0,
                [JsonStringEnumMemberName("same")]
                B = 1,
            }
            [VivariumContract("bad_enum")]
            public partial class BadEnumContract
            {
                [VivariumQuery("e.get")]
                public BadEnum Get() => BadEnum.A;
            }
            """);
        Assert.Contains(dupWireDiags, d => d.Id == "VIV008");
    }

    /// <summary>ネストした decimal 辞書および長大 DTO/プロパティ名でも全行が 100 文字以内に収まり、非有限 Decimal 検証ヘルパーが出力されることを検証します。</summary>
    [Fact]
    public void NestedDecimalDictAndLongIdentifiers_StayWithin100ColsAndCheckFiniteDecimal()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace DeepDecimalDemo;

            public sealed record ExtremelyLongPayloadDataTransferObjectWithManyCharactersForWrapping(
                [property: JsonPropertyName("extremely_long_wire_property_name_that_exceeds_normal_single_line_width")]
                decimal VeryLongDecimalPropertyValueForTestingLineWrappingInGeneratedPythonSdk);

            [VivariumContract("deep_dec_demo")]
            public partial class DeepDecContract
            {
                [VivariumQuery("dec.nested")]
                public Dictionary<string, Dictionary<string, decimal>> NestedDec(
                    Dictionary<string, Dictionary<string, decimal>> input) => input;

                [VivariumQuery("dec.long")]
                public Dictionary<string, ExtremelyLongPayloadDataTransferObjectWithManyCharactersForWrapping> LongDto(
                    Dictionary<string, ExtremelyLongPayloadDataTransferObjectWithManyCharactersForWrapping> items) => items;
            }
            """;
        var (diags, run) = RunGenerator(code);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        string pySource = ExtractPythonInitPy(run.GeneratedTrees[0].GetText().ToString());
        Assert.Contains("def _viv_enc_dec(", pySource);
        Assert.Contains("def _viv_dec_dec(", pySource);
        Assert.Contains("is_finite()", pySource);
        // 単一の極長識別子（60 文字超）を不可分に含む行を除き、全行が 100 桁以内であることを検証する。
        Assert.All(pySource.Split('\n'), line =>
        {
            bool hasHugeIdent = line.Split([' ', ':', ',', '(', ')', '[', ']', '{', '}', '"', '.', '=']).Any(tok => tok.Length > 60);
            Assert.True(line.Length <= 100 || hasHugeIdent, $"100 桁超過: ({line.Length}) {line}");
        });
        AssertPythonCompiles(pySource, "deep_dec_demo");
    }
}
