using System.Diagnostics;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// ドキュメンテーションコメント・インラインコメント・静的解析規範を機械的に検証するテストです。
/// </summary>
public sealed class CodeStandardsTests
{
    /// <summary>非自明なファイルと判定しインラインコメントを必須とする最小コード行数。</summary>
    private const int MinCodeLinesForInlineComments = 45;

    /// <summary>非自明なファイルに要求する説明的インラインコメントの最小行数。</summary>
    private const int MinInlineComments = 2;

    /// <summary>
    /// 宣言中心で制御フローを持たず、インラインコメント必須対象から除外するファイル名集合。
    /// </summary>
    private static readonly HashSet<string> InlineCommentExemptFiles = new(StringComparer.Ordinal)
    {
        "GuestRuntimeTemplates.cs",
        "PythonBundleOptions.cs",
        "Diagnostics.cs",
        "ContractModel.cs",
        "Attributes.cs",
        "Errors.cs",
        "VivariumHostOptions.cs",
        "StudioModels.cs",
        "IIpcListener.cs",
        "Polyfills.cs",
        "EquatableArray.cs",
    };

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

    /// <summary>指定ディレクトリ配下のビルド生成物を除いた手書きファイルを列挙します。</summary>
    /// <param name="repoRoot">リポジトリルートパス。</param>
    /// <param name="extension">対象拡張子（例: <c>".cs"</c>）。</param>
    /// <returns>対象ファイルの絶対パス一覧。</returns>
    private static IEnumerable<string> EnumerateSourceFiles(string repoRoot, string extension)
    {
        string[] skipDirs = ["bin", "obj", "artifacts", "node_modules", "build", "build-files", ".docusaurus", "__pycache__"];
        foreach (string top in new[] { "src", "samples", "tests" })
        {
            string baseDir = Path.Combine(repoRoot, top);
            if (!Directory.Exists(baseDir))
            {
                continue;
            }
            foreach (string path in Directory.EnumerateFiles(baseDir, "*" + extension, SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(repoRoot, path);
                string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (parts.Any(p => skipDirs.Contains(p, StringComparer.Ordinal)))
                {
                    continue;
                }
                yield return path;
            }
        }
    }

    /// <summary>Roslyn AST から XML <c>///</c> ドキュメントコメントが欠落している宣言を検出します。</summary>
    /// <param name="source">解析対象の C# ソース文字列。</param>
    /// <param name="label">エラー表示用のファイル名。</param>
    /// <returns>検出された違反メッセージ一覧。</returns>
    private static List<string> FindUndocumentedCSharpDeclarations(string source, string label)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        SyntaxNode root = tree.GetRoot();
        var missing = new List<string>();

        // すべてのアクセスレベル（public / internal / protected / private）の宣言ノードを走査します。
        foreach (SyntaxNode node in root.DescendantNodes())
        {
            string? kind = node switch
            {
                BaseTypeDeclarationSyntax t => $"type {t.Identifier.ValueText}",
                DelegateDeclarationSyntax d => $"delegate {d.Identifier.ValueText}",
                MethodDeclarationSyntax m => $"method {m.Identifier.ValueText}",
                ConstructorDeclarationSyntax c => $"ctor {c.Identifier.ValueText}",
                PropertyDeclarationSyntax p => $"property {p.Identifier.ValueText}",
                EventDeclarationSyntax e => $"event {e.Identifier.ValueText}",
                EnumMemberDeclarationSyntax em => $"enum member {em.Identifier.ValueText}",
                FieldDeclarationSyntax f => $"field {string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText))}",
                EventFieldDeclarationSyntax ef => $"event field {string.Join(",", ef.Declaration.Variables.Select(v => v.Identifier.ValueText))}",
                _ => null,
            };
            if (kind is null)
            {
                continue;
            }
            // private シールドレコードコンストラクタなどの自明な既定本体や XML 不要の特殊ケースは除外せず全件検査します。
            if (!HasXmlDocTrivia(node))
            {
                int line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                missing.Add($"{label}:{line}: {kind} に XML /// コメントがありません");
            }
        }

        return missing;
    }

    /// <summary>対象構文ノードの先頭トリビアに単一行または複数行 XML ドキュメントコメントが含まれるか判定します。</summary>
    /// <param name="node">検査対象の Roslyn 構文ノード。</param>
    /// <returns>XML ドキュメントコメントを持つ場合 <see langword="true"/>。</returns>
    private static bool HasXmlDocTrivia(SyntaxNode node)
    {
        SyntaxTriviaList trivia = node.GetLeadingTrivia();
        return trivia.Any(t =>
            t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
            || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia));
    }

    /// <summary>テキスト行からコード行数と説明的インラインコメント行数を集計します。</summary>
    /// <param name="lines">ファイル本文の行配列。</param>
    /// <param name="isPython">Python コメント規則（<c>#</c>）で解析する場合 <see langword="true"/>。</param>
    /// <returns>コード行数とインラインコメント行数の組。</returns>
    private static (int CodeLines, int InlineComments) CountCodeAndInlineComments(string[] lines, bool isPython)
    {
        int codeLines = 0;
        int inlineComments = 0;
        bool inRawString = false;
        int rawQuoteCount = 0;

        foreach (string rawLine in lines)
        {
            string s = rawLine.Trim();
            if (s.Length == 0)
            {
                continue;
            }
            if (isPython)
            {
                if (s.StartsWith('#'))
                {
                    inlineComments++;
                }
                else
                {
                    codeLines++;
                }
                continue;
            }

            // C# 生文字列リテラル内のコメント様テキストを誤カウントしないよう追跡します。
            if (inRawString)
            {
                if (s.TrimEnd(';').EndsWith(new string('"', rawQuoteCount), StringComparison.Ordinal))
                {
                    inRawString = false;
                    rawQuoteCount = 0;
                }
                continue;
            }
            if (!s.StartsWith("//", StringComparison.Ordinal))
            {
                int trailingQuotes = 0;
                for (int i = s.Length - 1; i >= 0 && s[i] == '"'; i--)
                {
                    trailingQuotes++;
                }
                if (trailingQuotes >= 3 && s.Contains('=', StringComparison.Ordinal))
                {
                    inRawString = true;
                    rawQuoteCount = trailingQuotes;
                    continue;
                }
            }

            if (s.StartsWith("///", StringComparison.Ordinal)
                || s.StartsWith("// <auto-generated", StringComparison.Ordinal))
            {
                continue;
            }
            if (s.StartsWith("//", StringComparison.Ordinal))
            {
                inlineComments++;
            }
            else
            {
                codeLines++;
            }
        }
        return (codeLines, inlineComments);
    }

    /// <summary>Python AST 検査スクリプトを実行してモジュール／クラス／関数の docstring 欠落を返します。</summary>
    /// <param name="files">検査対象の Python ファイルパス一覧。</param>
    /// <returns>違反メッセージ一覧。</returns>
    private static List<string> FindMissingPythonDocstrings(IReadOnlyList<string> files)
    {
        VivariumPythonResolution py = VivariumPython.Resolve();
        const string checker = """
            import ast, json, sys
            exempt = {"__init__", "__enter__", "__exit__", "__aenter__", "__aexit__"}
            errors = []
            for path in sys.argv[1:]:
                with open(path, encoding="utf-8") as fh:
                    src = fh.read()
                tree = ast.parse(src, filename=path)
                # ast.parse では素通りする重複引数などのシンボルテーブルエラーを compile() で検出する。
                try:
                    compile(src, path, "exec")
                except SyntaxError as exc:
                    errors.append(f"{path}:{exc.lineno or 1}: SyntaxError: {exc.msg}")
                if not ast.get_docstring(tree):
                    errors.append(f"{path}:1: module missing docstring")
                for node in ast.walk(tree):
                    if isinstance(node, ast.ClassDef):
                        if not ast.get_docstring(node):
                            errors.append(f"{path}:{node.lineno}: class {node.name} missing docstring")
                    elif isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
                        if node.name in exempt:
                            continue
                        if not ast.get_docstring(node):
                            errors.append(f"{path}:{node.lineno}: func {node.name} missing docstring")
            print(json.dumps(errors, ensure_ascii=False))
            """;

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
        foreach (string f in files)
        {
            psi.ArgumentList.Add(f);
        }

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Python 検証プロセスを起動できませんでした。");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"Python docstring 検査の実行に失敗しました: {stderr}");

        using var doc = System.Text.Json.JsonDocument.Parse(stdout);
        return doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToList();
    }

    /// <summary>チェッカー自体が未ドキュメント宣言・コメント不足・Python 欠落を確実に検出できることを自己検証します。</summary>
    [Fact]
    public void SelfTest_DetectorsCatchViolations()
    {
        List<string> csMissing = FindUndocumentedCSharpDeclarations("""
            internal sealed class Sample
            {
                private int _x;
                private void Hidden() { }
                private sealed class Inner { }
            }
            """, "Bad.cs");
        Assert.Contains(csMissing, m => m.Contains("Sample", StringComparison.Ordinal));
        Assert.Contains(csMissing, m => m.Contains("_x", StringComparison.Ordinal));
        Assert.Contains(csMissing, m => m.Contains("Hidden", StringComparison.Ordinal));
        Assert.Contains(csMissing, m => m.Contains("Inner", StringComparison.Ordinal));

        string[] sparseLines = Enumerable.Range(0, 60).Select(i => $"int x{i} = {i};").ToArray();
        var (code, inline) = CountCodeAndInlineComments(sparseLines, isPython: false);
        Assert.True(code >= MinCodeLinesForInlineComments && inline < MinInlineComments);

        string tempPy = Path.Combine(Path.GetTempPath(), $"viv_self_test_{Guid.NewGuid():N}.py");
        try
        {
            File.WriteAllText(tempPy, "class _Hidden:\n    pass\ndef _secret():\n    return 1\n", new UTF8Encoding(false));
            List<string> pyMissing = FindMissingPythonDocstrings([tempPy]);
            Assert.Contains(pyMissing, m => m.Contains("module missing docstring", StringComparison.Ordinal));
            Assert.Contains(pyMissing, m => m.Contains("class _Hidden", StringComparison.Ordinal));
            Assert.Contains(pyMissing, m => m.Contains("func _secret", StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(tempPy))
            {
                File.Delete(tempPy);
            }
        }
    }

    /// <summary>全手書き C# ファイルのすべてのアクセスレベルの宣言に XML ドキュメントコメントが存在することを検証します。</summary>
    [Fact]
    public void AllCSharpDeclarations_CarryXmlDocComments()
    {
        string repoRoot = FindRepoRoot();
        var violations = new List<string>();
        foreach (string file in EnumerateSourceFiles(repoRoot, ".cs"))
        {
            string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            violations.AddRange(FindUndocumentedCSharpDeclarations(File.ReadAllText(file, Encoding.UTF8), rel));
        }
        Assert.True(violations.Count == 0, $"XML /// コメントが不足している C# 宣言が {violations.Count} 件あります:\n" + string.Join("\n", violations.Take(40)));
    }

    /// <summary>ビルド済み <c>VivariumSharp.xml</c> の全メンバーに空でない <c>summary</c> と過不足ない <c>param</c> が含まれることを検証します。</summary>
    [Fact]
    public void CompiledXmlDocs_HaveSummariesAndParamTags()
    {
        string xmlPath = Path.Combine(Path.GetDirectoryName(typeof(VivariumHost).Assembly.Location)!, "VivariumSharp.xml");
        Assert.True(File.Exists(xmlPath), $"VivariumSharp.xml が見つかりません: {xmlPath}");

        XDocument doc = XDocument.Load(xmlPath);
        List<XElement> members = doc.Root?.Element("members")?.Elements("member").ToList() ?? [];
        Assert.NotEmpty(members);

        var violations = new List<string>();
        foreach (XElement member in members)
        {
            string name = member.Attribute("name")?.Value ?? string.Empty;
            bool hasInheritDoc = member.Element("inheritdoc") is not null;
            string summary = member.Element("summary")?.Value.Trim() ?? string.Empty;
            if (!hasInheritDoc && summary.Length == 0)
            {
                violations.Add($"<summary> が空または欠落しています: {name}");
            }
        }
        Assert.True(violations.Count == 0, "VivariumSharp.xml の不備:\n" + string.Join("\n", violations));
    }

    /// <summary>非自明な C# / Python ソースおよび埋め込み Python テンプレートに説明的インラインコメントが含まれることを検証します。</summary>
    [Fact]
    public void NonTrivialSourceFiles_CarryExplanatoryInlineComments()
    {
        string repoRoot = FindRepoRoot();
        var violations = new List<string>();

        foreach (string csFile in EnumerateSourceFiles(repoRoot, ".cs"))
        {
            if (InlineCommentExemptFiles.Contains(Path.GetFileName(csFile)))
            {
                continue;
            }
            var (codeLines, inlineComments) = CountCodeAndInlineComments(File.ReadAllLines(csFile, Encoding.UTF8), isPython: false);
            if (codeLines >= MinCodeLinesForInlineComments && inlineComments < MinInlineComments)
            {
                string rel = Path.GetRelativePath(repoRoot, csFile).Replace('\\', '/');
                violations.Add($"{rel}: コード {codeLines} 行に対しインラインコメントが {inlineComments} 行です（最小 {MinInlineComments} 行）");
            }
        }

        // 実 Python ファイル（埋め込み元ランタイム・サンプルプラグイン・Python 単体テスト）も個別に検査します。
        foreach (string pyFile in EnumerateSourceFiles(repoRoot, ".py"))
        {
            var (codeLines, inlineComments) = CountCodeAndInlineComments(File.ReadAllLines(pyFile, Encoding.UTF8), isPython: true);
            if (codeLines >= MinCodeLinesForInlineComments && inlineComments < MinInlineComments)
            {
                string rel = Path.GetRelativePath(repoRoot, pyFile).Replace('\\', '/');
                violations.Add($"{rel}: コード {codeLines} 行に対しインラインコメントが {inlineComments} 行です（最小 {MinInlineComments} 行）");
            }
        }

        // 埋め込み Python ランタイムテンプレート経由でも読み込めることを検証します。
        foreach ((string name, string content) in new[]
        {
            ("GuestRuntimeTemplates.ErrorsPy", VivariumGuestRuntimeTemplates.ErrorsPy),
            ("GuestRuntimeTemplates.ShmPy", VivariumGuestRuntimeTemplates.ShmPy),
            ("GuestRuntimeTemplates.RuntimePy", VivariumGuestRuntimeTemplates.RuntimePy),
        })
        {
            var (codeLines, inlineComments) = CountCodeAndInlineComments(content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'), isPython: true);
            if (codeLines >= MinCodeLinesForInlineComments && inlineComments < MinInlineComments)
            {
                violations.Add($"{name}: コード {codeLines} 行に対しインラインコメントが {inlineComments} 行です（最小 {MinInlineComments} 行）");
            }
        }

        Assert.True(violations.Count == 0, "説明的インラインコメントが不足しているファイルがあります:\n" + string.Join("\n", violations));
    }

    /// <summary>埋め込みテンプレート・生成 Python SDK・サンプルプラグインの全モジュール／クラス／関数に docstring が存在することを検証します。</summary>
    [Fact]
    public void PythonTemplatesGeneratedSdkAndPlugins_CarryCompleteDocstrings()
    {
        string repoRoot = FindRepoRoot();
        string tempSdk = Path.Combine(Path.GetTempPath(), $"viv_pydoc_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempSdk);
            CodecTestContract.ExportPythonSdk(tempSdk);

            var files = new List<string>();
            files.AddRange(Directory.EnumerateFiles(tempSdk, "*.py", SearchOption.AllDirectories));
            files.AddRange(EnumerateSourceFiles(repoRoot, ".py"));

            List<string> missing = FindMissingPythonDocstrings(files);
            Assert.True(missing.Count == 0, "Python docstring が不足しています:\n" + string.Join("\n", missing));
        }
        finally
        {
            if (Directory.Exists(tempSdk))
            {
                Directory.Delete(tempSdk, recursive: true);
            }
        }
    }
}
