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
    private static (ImmutableArray<Diagnostic> Diagnostics, GeneratorDriverRunResult RunResult) RunGenerator(string source)
    {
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

        var generator = new VivariumSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out ImmutableArray<Diagnostic> diags);
        return (diags, driver.GetRunResult());
    }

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
}
