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
        foreach (string dll in new[] { "System.Runtime.dll", "System.Collections.dll", "netstandard.dll" })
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
                [VivariumQuery("op.run")]
                public string Run(int timeout = 30, string onProgress = "ok", string self = "me") =>
                    $"{timeout}:{onProgress}:{self}";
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
}
