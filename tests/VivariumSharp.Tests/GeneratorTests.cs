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
        var (diags, run) = RunGenerator(""""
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
            }
            """");
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        string generated = run.GeneratedTrees[0].GetText().ToString();
        const string marker = "private static readonly string __PythonInitPy = ";
        int start = generated.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);

        // 生成 C# ソースから動的長さの raw string literal 本文を抽出して Python ast.parse に通す。
        int firstLineEnd = generated.IndexOf('\n', start);
        string openQuotes = generated[(start + marker.Length)..firstLineEnd].Trim();
        int closeIdx = generated.LastIndexOf(openQuotes + ";", StringComparison.Ordinal);
        string body = generated[(firstLineEnd + 1)..closeIdx];
        string[] lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string pySource = string.Join("\n", lines.Select(l => l.Length >= 8 ? l[8..] : l));

        string tempPy = Path.Combine(Path.GetTempPath(), $"viv_doc_esc_{Guid.NewGuid():N}.py");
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
            psi.ArgumentList.Add("import ast, pathlib, sys; ast.parse(pathlib.Path(sys.argv[1]).read_text(encoding='utf-8'))");
            psi.ArgumentList.Add(tempPy);
            using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi)!;
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"Python docstring 構文エラー: {stderr}\n---SOURCE---\n{pySource}");
        }
        finally
        {
            if (File.Exists(tempPy))
            {
                File.Delete(tempPy);
            }
        }
    }
}
