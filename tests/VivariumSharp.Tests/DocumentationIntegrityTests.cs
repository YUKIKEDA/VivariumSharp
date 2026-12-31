using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VivariumSharp.Generator;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// ドキュメント（<c>README.md</c> および <c>docs/**/*.md</c>）の API 網羅性・双方向整合性・
/// C#/Python コード例検証・内部リンク整合性・ページ充実度を機械的に検証します。
/// </summary>
public sealed class DocumentationIntegrityTests
{
    /// <summary>ドキュメント各ページに要求する最小行数（極端なスタブ化を防止）。</summary>
    private const int MinDocPageLines = 80;

    /// <summary><c>csharp compile</c> タグ付きコードブロックの最小検証件数。</summary>
    private const int MinCompiledCSharpSnippets = 15;

    /// <summary>ソリューションルートディレクトリを探索します。</summary>
    /// <returns><c>VivariumSharp.sln</c> を含む絶対パス。</returns>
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

    /// <summary>C# リファレンス各ページの <c>## `TypeName`</c> 見出しとセクション本文を抽出します。</summary>
    /// <param name="refDir"><c>docs/reference</c> ディレクトリの絶対パス。</param>
    /// <returns>型見出し名から該当セクション本文への辞書。</returns>
    private static Dictionary<string, string> ParseCSharpReferenceSections(string refDir)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        var h2Regex = new Regex(@"^##\s+`([^`]+)`\s*$", RegexOptions.Multiline);
        var anyH2Regex = new Regex(@"^##\s+", RegexOptions.Multiline);

        foreach (string file in Directory.EnumerateFiles(refDir, "csharp-*.md").OrderBy(f => f, StringComparer.Ordinal))
        {
            string text = File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
            MatchCollection matches = h2Regex.Matches(text);
            for (int i = 0; i < matches.Count; i++)
            {
                Match current = matches[i];
                string heading = current.Groups[1].Value.Trim();
                int bodyStart = current.Index;
                // 次の H2 見出し直前までをこの型のセクション範囲とみなす。
                Match nextAny = anyH2Regex.Match(text, current.Index + current.Length);
                int bodyEnd = nextAny.Success ? nextAny.Index : text.Length;
                sections[heading] = text[bodyStart..bodyEnd];
            }
        }
        return sections;
    }

    /// <summary>リフレクション型オブジェクトからドキュメント見出し名（例: <c>SharedTensor&lt;T&gt;</c>）を導出します。</summary>
    /// <param name="type">検査対象の公開型。</param>
    /// <returns>見出し表記に一致する正規化型名。</returns>
    private static string FormatReferenceHeadingName(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }
        string baseName = type.Name[..type.Name.IndexOf('`')];
        string typeArgs = string.Join(", ", type.GetGenericArguments().Select(a => a.Name));
        return $"{baseName}<{typeArgs}>";
    }

    /// <summary><c>docs/reference/csharp-*.md</c> と公開アセンブリが型単位・メンバー単位で双方向一致することを検証します。</summary>
    [Fact]
    public void ReferenceDocs_MatchEveryPublicExportSectionBidirectionally()
    {
        string repoRoot = FindRepoRoot();
        string refDir = Path.Combine(repoRoot, "docs", "reference");
        Assert.True(Directory.Exists(refDir), $"docs/reference が存在しません: {refDir}");

        Dictionary<string, string> sections = ParseCSharpReferenceSections(refDir);
        Type[] exported = typeof(VivariumHost).Assembly.GetExportedTypes()
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        var expectedHeadings = new HashSet<string>(StringComparer.Ordinal);
        var missing = new List<string>();

        foreach (Type type in exported)
        {
            string heading = FormatReferenceHeadingName(type);
            expectedHeadings.Add(heading);
            if (!sections.TryGetValue(heading, out string? sectionBody))
            {
                missing.Add($"Missing H2 section: ## `{heading}` ({type.FullName})");
                continue;
            }

            if (type.IsEnum)
            {
                foreach (string name in Enum.GetNames(type))
                {
                    if (!sectionBody.Contains(name, StringComparison.Ordinal))
                    {
                        missing.Add($"Enum value missing in `{heading}`: {name}");
                    }
                }
                continue;
            }

            // メンバーは型全体のどこでもなく、必ず当該型のセクション内に記載されていることを検証する。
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

                if (!sectionBody.Contains(member.Name, StringComparison.Ordinal))
                {
                    missing.Add($"Member missing in `{heading}`: {member.Name}");
                }
            }
        }

        // 削除・リネーム済みの幽霊型見出しがリファレンスに残っていないか逆方向検証する。
        var staleHeadings = sections.Keys
            .Where(k => !expectedHeadings.Contains(k))
            .Select(k => $"Stale H2 section (not a public export): ## `{k}`")
            .ToList();

        var allIssues = missing.Concat(staleHeadings).ToList();
        Assert.True(allIssues.Count == 0, "C# リファレンスの双方向整合性エラー:\n" + string.Join("\n", allIssues));
    }

    /// <summary>Roslyn 診断コード <c>VIV001</c>〜<c>VIV008</c> がすべて属性リファレンスに記載されていることを検証します。</summary>
    [Fact]
    public void ReferenceDocs_CoverAllRoslynDiagnosticCodes()
    {
        string repoRoot = FindRepoRoot();
        string attrRefPath = Path.Combine(repoRoot, "docs", "reference", "csharp-attributes-and-contracts.md");
        string content = File.ReadAllText(attrRefPath, Encoding.UTF8);

        var missing = new List<string>();
        for (int i = 1; i <= 8; i++)
        {
            string code = $"VIV00{i}";
            if (!content.Contains($"### `{code}`", StringComparison.Ordinal))
            {
                missing.Add(code);
            }
        }
        Assert.True(missing.Count == 0, "未記載の Roslyn 診断コード: " + string.Join(", ", missing));
    }

    /// <summary>Python ゲスト SDK の共通公開クラス・関数・メソッドがリファレンスに網羅されていることを検証します。</summary>
    [Fact]
    public void PythonReference_CoversEveryCommonRuntimeExport()
    {
        string repoRoot = FindRepoRoot();
        string pyRefPath = Path.Combine(repoRoot, "docs", "reference", "python-guest-sdk.md");
        string pyRefText = File.ReadAllText(pyRefPath, Encoding.UTF8);

        string tempSdk = Path.Combine(Path.GetTempPath(), $"viv_pyref_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempSdk);
            CodecTestContract.ExportPythonSdk(tempSdk);
            string pkgDir = Directory.GetDirectories(tempSdk).Single();

            const string extractor = """
                import ast, json, pathlib, sys
                pkg = pathlib.Path(sys.argv[1])
                symbols = []
                for fname in ("_errors.py", "_shm.py", "_runtime.py"):
                    tree = ast.parse((pkg / fname).read_text(encoding="utf-8"))
                    for node in tree.body:
                        if isinstance(node, ast.ClassDef) and not node.name.startswith("_"):
                            symbols.append(f"{fname}:{node.name}")
                            for sub in node.body:
                                if isinstance(sub, (ast.FunctionDef, ast.AsyncFunctionDef)):
                                    if (not sub.name.startswith("_")) or sub.name in ("__dlpack__", "__dlpack_device__"):
                                        symbols.append(f"{fname}:{node.name}.{sub.name}")
                        elif isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and not node.name.startswith("_"):
                            symbols.append(f"{fname}:{node.name}")
                print(json.dumps(sorted(set(symbols)), ensure_ascii=False))
                """;

            VivariumPythonResolution py = VivariumPython.Resolve();
            var psi = new ProcessStartInfo(py.ExecutablePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(extractor);
            psi.ArgumentList.Add(pkgDir);

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Python 検証プロセスを起動できませんでした。");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"Python シンボル抽出失敗: {stderr}");

            using JsonDocument doc = JsonDocument.Parse(stdout);
            var missing = new List<string>();
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                string entry = el.GetString() ?? string.Empty;
                string rawSymbol = entry[(entry.IndexOf(':') + 1)..];
                string leaf = rawSymbol.Contains('.') ? rawSymbol[(rawSymbol.IndexOf('.') + 1)..] : rawSymbol;
                if (!pyRefText.Contains(leaf, StringComparison.Ordinal))
                {
                    missing.Add(entry);
                }
            }
            Assert.True(missing.Count == 0, "python-guest-sdk.md に未記載の Python API:\n" + string.Join("\n", missing));
        }
        finally
        {
            if (Directory.Exists(tempSdk))
            {
                Directory.Delete(tempSdk, recursive: true);
            }
        }
    }

    /// <summary>ドキュメント内の全 <c>csharp compile</c> コード例が最新ソースに対してコンパイル可能であることを検証します。</summary>
    [Fact]
    public void DocCodeBlocks_MarkedCompile_BuildCleanlyWithRoslyn()
    {
        string repoRoot = FindRepoRoot();
        var mdFiles = new List<string> { Path.Combine(repoRoot, "README.md") };
        mdFiles.AddRange(Directory.EnumerateFiles(Path.Combine(repoRoot, "docs"), "*.md", SearchOption.AllDirectories));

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
            string content = File.ReadAllText(file, Encoding.UTF8);
            int idx = 0;
            foreach (Match match in fenceRegex.Matches(content))
            {
                idx++;
                verifiedCount++;
                string code = match.Groups[1].Value;
                // Main メソッドを含む自己完結プログラムは ConsoleApplication として検証する。
                OutputKind kind = code.Contains("Main(", StringComparison.Ordinal)
                    ? OutputKind.ConsoleApplication
                    : OutputKind.DynamicallyLinkedLibrary;

                SyntaxTree tree = CSharpSyntaxTree.ParseText(code);
                var compilation = CSharpCompilation.Create(
                    $"DocSnippet_{verifiedCount}",
                    [tree],
                    refs,
                    new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Enable));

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

        Assert.True(verifiedCount >= MinCompiledCSharpSnippets, $"compile タグ付き C# コード例が不足しています（{verifiedCount} < {MinCompiledCSharpSnippets}）。");
        Assert.True(failures.Count == 0, "ドキュメント内の C# コード例でコンパイルエラーが発生しました:\n" + string.Join("\n", failures));
    }

    /// <summary><c>README.md</c> および <c>docs/**/*.md</c> 内の全 Python コードブロックに構文エラーがないことを検証します。</summary>
    [Fact]
    public void DocPythonCodeBlocks_ParseCleanlyWithPythonAst()
    {
        string repoRoot = FindRepoRoot();
        var mdFiles = new List<string> { Path.Combine(repoRoot, "README.md") };
        mdFiles.AddRange(Directory.EnumerateFiles(Path.Combine(repoRoot, "docs"), "*.md", SearchOption.AllDirectories));

        var pyFenceRegex = new Regex(@"```python\r?\n(.*?)\r?\n```", RegexOptions.Singleline);
        var snippets = new List<object>();
        foreach (string file in mdFiles)
        {
            string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string content = File.ReadAllText(file, Encoding.UTF8);
            int idx = 0;
            foreach (Match match in pyFenceRegex.Matches(content))
            {
                idx++;
                snippets.Add(new { label = $"{rel}#{idx}", code = match.Groups[1].Value });
            }
        }
        Assert.NotEmpty(snippets);

        string payloadFile = Path.Combine(Path.GetTempPath(), $"viv_py_snippets_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(payloadFile, JsonSerializer.Serialize(snippets), new UTF8Encoding(false));
            const string checker = """
                import ast, json, pathlib, sys
                items = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))
                errors = []
                for item in items:
                    code = item["code"]
                    try:
                        ast.parse(code, filename=item["label"])
                        compile(code, item["label"], "exec")
                    except SyntaxError:
                        # Jupyter セル例のトップレベル await は async def 内で構文・シンボル確認する。
                        wrapped = "async def _jupyter_cell():\n" + "\n".join(
                            ("    " + line if line.strip() else "") for line in code.splitlines()
                        )
                        try:
                            ast.parse(wrapped, filename=item["label"])
                            compile(wrapped, item["label"], "exec")
                        except SyntaxError as exc:
                            errors.append(f"{item['label']}: {exc}")
                print(json.dumps(errors, ensure_ascii=False))
                """;

            VivariumPythonResolution py = VivariumPython.Resolve();
            var psi = new ProcessStartInfo(py.ExecutablePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(checker);
            psi.ArgumentList.Add(payloadFile);

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Python 検証プロセスを起動できませんでした。");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"Python 構文検査実行失敗: {stderr}");

            using JsonDocument doc = JsonDocument.Parse(stdout);
            List<string> errors = doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToList();
            Assert.True(errors.Count == 0, "ドキュメント内 Python コード例に構文エラーがあります:\n" + string.Join("\n", errors));
        }
        finally
        {
            if (File.Exists(payloadFile))
            {
                File.Delete(payloadFile);
            }
        }
    }

    /// <summary>相対 Markdown リンクの実在性と、各ドキュメントページの極端なスタブ化防止を検証します。</summary>
    [Fact]
    public void DocPages_HaveValidRelativeLinksAndSufficientDepth()
    {
        string repoRoot = FindRepoRoot();
        var mdFiles = new List<string> { Path.Combine(repoRoot, "README.md") };
        string[] docFiles = Directory.EnumerateFiles(Path.Combine(repoRoot, "docs"), "*.md", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        mdFiles.AddRange(docFiles);

        var linkRegex = new Regex(@"\[[^\]]+\]\(([^)#]+)(?:#[^)]+)?\)");
        var issues = new List<string>();

        foreach (string file in docFiles)
        {
            int lineCount = File.ReadAllLines(file, Encoding.UTF8).Length;
            if (lineCount < MinDocPageLines)
            {
                string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                issues.Add($"Stub page ({lineCount} < {MinDocPageLines} lines): {rel}");
            }
        }

        foreach (string file in mdFiles)
        {
            string dir = Path.GetDirectoryName(file)!;
            string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            string content = File.ReadAllText(file, Encoding.UTF8);
            foreach (Match m in linkRegex.Matches(content))
            {
                string target = m.Groups[1].Value.Trim();
                if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string resolved = Path.GetFullPath(Path.Combine(dir, target));
                if (!File.Exists(resolved))
                {
                    issues.Add($"Broken link in {rel}: {target}");
                }
            }
        }

        Assert.True(issues.Count == 0, "ドキュメント品質／リンク検査エラー:\n" + string.Join("\n", issues));
    }
}
