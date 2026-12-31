using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VivariumSharp.Generator;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// ドキュメント（<c>docs/reference/*.md</c>）が全公開 API を網羅していること、および
/// コンパイル検証対象の C# コード例が最新ソースでビルドできることを検証します。
/// </summary>
public sealed class DocumentationIntegrityTests
{
    /// <summary>ソリューションルートディレクトリを探索します。</summary>
    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "VivariumSharp.sln")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("VivariumSharp.sln が見つかりませんでした。");
    }

    /// <summary><c>docs/reference/*.md</c> が公開アセンブリの全型・全メンバーを網羅していることを検証します。</summary>
    [Fact]
    public void ReferenceDocs_CoverEveryPublicExportAndMember()
    {
        string repoRoot = FindRepoRoot();
        string refDir = Path.Combine(repoRoot, "docs", "reference");
        Assert.True(Directory.Exists(refDir), $"docs/reference が存在しません: {refDir}");

        // リファレンス配下全体を結合し、リフレクションで列挙した全公開シンボルと照合します。
        string allRefText = string.Join("\n", Directory.EnumerateFiles(refDir, "*.md").Select(File.ReadAllText));
        var missing = new List<string>();

        Type[] exported = typeof(VivariumHost).Assembly.GetExportedTypes()
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        foreach (Type type in exported)
        {
            string baseTypeName = type.IsGenericType
                ? type.Name[..type.Name.IndexOf('`')]
                : type.Name;
            if (!allRefText.Contains(baseTypeName, StringComparison.Ordinal))
            {
                missing.Add($"Type: {type.FullName}");
            }

            if (type.IsEnum)
            {
                foreach (string name in Enum.GetNames(type))
                {
                    if (!allRefText.Contains(name, StringComparison.Ordinal))
                    {
                        missing.Add($"Enum value: {type.Name}.{name}");
                    }
                }
                continue;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (MemberInfo member in type.GetMembers(flags))
            {
                if (member is MethodInfo mi)
                {
                    if (mi.IsSpecialName) continue;
                    if (mi.Name is "Deconstruct" or "PrintMembers" or "<Clone>$" or "Equals" or "GetHashCode" or "ToString") continue;
                    if (mi.GetCustomAttribute<CompilerGeneratedAttribute>() is not null) continue;
                }
                if (member is PropertyInfo pi && pi.Name == "EqualityContract") continue;
                if (member is ConstructorInfo) continue;

                if (!allRefText.Contains(member.Name, StringComparison.Ordinal))
                {
                    missing.Add($"Member: {type.Name}.{member.Name}");
                }
            }
        }

        Assert.True(missing.Count == 0, "docs/reference/*.md に未記載の公開 API があります:\n" + string.Join("\n", missing));
    }

    /// <summary>ドキュメント内の <c>csharp compile</c> コード例が最新ソースに対してコンパイル可能であることを検証します。</summary>
    [Fact]
    public void DocCodeBlocks_MarkedCompile_BuildCleanlyWithRoslyn()
    {
        string repoRoot = FindRepoRoot();
        var mdFiles = new List<string> { Path.Combine(repoRoot, "README.md") };
        string docsDir = Path.Combine(repoRoot, "docs");
        if (Directory.Exists(docsDir))
        {
            mdFiles.AddRange(Directory.EnumerateFiles(docsDir, "*.md", SearchOption.AllDirectories));
        }

        // ```csharp compile ブロックをすべて抽出してコンパイル検証します。
        var fenceRegex = new Regex(@"```csharp[^\n]*\bcompile\b[^\n]*\r?\n(.*?)\r?\n```", RegexOptions.Singleline);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumHost).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonPolymorphicAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[] { "System.Runtime.dll", "System.Memory.dll", "System.Collections.dll", "System.Collections.Concurrent.dll", "System.Threading.dll", "System.Threading.Tasks.dll", "netstandard.dll" })
        {
            string p = Path.Combine(runtimeDir, dll);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }

        int verifiedCount = 0;
        var failures = new List<string>();
        foreach (string file in mdFiles)
        {
            string content = File.ReadAllText(file);
            int idx = 0;
            foreach (Match match in fenceRegex.Matches(content))
            {
                idx++;
                verifiedCount++;
                string code = match.Groups[1].Value;
                var tree = CSharpSyntaxTree.ParseText(code);
                var compilation = CSharpCompilation.Create(
                    $"DocSnippet_{idx}",
                    [tree],
                    refs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

                GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator());
                driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out var genDiags);
                var errors = updated.GetDiagnostics().Concat(genDiags)
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .ToList();
                if (errors.Count > 0)
                {
                    failures.Add($"{Path.GetRelativePath(repoRoot, file)} snippet #{idx}:\n" +
                                 string.Join("\n", errors.Select(e => "  " + e)));
                }
            }
        }

        Assert.True(verifiedCount > 0, "compile タグ付き C# コードブロックが 1 件も見つかりませんでした。");
        Assert.True(failures.Count == 0, "ドキュメント内の C# コード例でコンパイルエラーが発生しました:\n" + string.Join("\n", failures));
    }
}
