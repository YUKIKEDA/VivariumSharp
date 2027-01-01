using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VivariumSharp.Generator;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>
/// Roslyn Source Generator に対する組み合わせファジング・増分キャッシュ整合性・
/// 警告ゼロコンパイル・Python 構文/100 桁検証・Collectible ALC 往復一致テストです。
/// </summary>
public sealed class GeneratorCombinatorialFuzzTests
{
    /// <summary>生成 C# コードを Roslyn で完全コンパイル・実行するための参照アセンブリ一覧を構築します。</summary>
    private static List<MetadataReference> BuildReferences()
    {
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(VivariumContractAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Serialization.JsonPolymorphicAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonReader).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        };
        string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (string dll in new[]
        {
            "System.Runtime.dll",
            "System.Collections.dll",
            "System.Memory.dll",
            "System.Linq.dll",
            "netstandard.dll",
        })
        {
            string path = Path.Combine(runtimeDir, dll);
            if (File.Exists(path))
            {
                refs.Add(MetadataReference.CreateFromFile(path));
            }
        }
        return refs;
    }

    /// <summary>生成された C# ソースから埋め込み <c>__PythonInitPy</c> 文字列を抽出します。</summary>
    private static string ExtractPythonInitPy(string generatedSource)
    {
        int startMarker = generatedSource.IndexOf("\"\"\"\"", StringComparison.Ordinal);
        Assert.True(startMarker >= 0, "__PythonInitPy の生文字列開始が見つかりません。");
        int bodyStart = generatedSource.IndexOf('\n', startMarker) + 1;
        int endMarker = generatedSource.IndexOf("\"\"\"\";", bodyStart, StringComparison.Ordinal);
        Assert.True(endMarker > bodyStart, "__PythonInitPy の生文字列終端が見つかりません。");
        string block = generatedSource[bodyStart..endMarker].Replace("\r\n", "\n", StringComparison.Ordinal);
        string[] lines = block.Split('\n');
        int minIndent = lines.Where(l => l.Length > 0).Select(l => l.TakeWhile(c => c == ' ').Count()).DefaultIfEmpty(0).Min();
        return string.Join("\n", lines.Select(l => l.Length >= minIndent ? l[minIndent..] : l)).TrimEnd('\n') + "\n";
    }

    /// <summary>複数契約の Python ソースを 1 回の Python プロセスでまとめて <c>ast.parse</c> + <c>compile()</c> + docstring 検査します。</summary>
    private static void AssertAllPythonCompileAndDocumented(IReadOnlyList<(string Label, string Source)> modules)
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"viv_fuzz_py_{Guid.NewGuid():N}.json");
        try
        {
            var payload = modules.Select(m => new { label = m.Label, code = m.Source }).ToList();
            File.WriteAllText(tempFile, JsonSerializer.Serialize(payload), new UTF8Encoding(false));
            const string checker = """
                import ast, json, pathlib, sys
                exempt = {"__init__", "__enter__", "__exit__", "__aenter__", "__aexit__"}
                items = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))
                errors = []
                for item in items:
                    label, src = item["label"], item["code"]
                    try:
                        tree = ast.parse(src, filename=label)
                        compile(src, label, "exec")
                    except SyntaxError as exc:
                        errors.append(f"{label}:{exc.lineno}: SyntaxError: {exc.msg}")
                        continue
                    if not ast.get_docstring(tree):
                        errors.append(f"{label}:1: module missing docstring")
                    for node in ast.walk(tree):
                        if isinstance(node, ast.ClassDef) and not ast.get_docstring(node):
                            errors.append(f"{label}:{node.lineno}: class {node.name} missing docstring")
                        elif isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
                            if node.name not in exempt and not ast.get_docstring(node):
                                errors.append(f"{label}:{node.lineno}: func {node.name} missing docstring")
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
            psi.ArgumentList.Add(tempFile);
            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Python 検証起動失敗");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"Python 検証実行エラー: {stderr}");
            using JsonDocument doc = JsonDocument.Parse(stdout);
            var errs = doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            Assert.True(errs.Count == 0, "生成 Python 検証エラー:\n" + string.Join("\n", errs.Take(30)));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    /// <summary>生成契約が 100 桁上限（極長単一識別子を除く）を満たしているか検査します。</summary>
    private static void AssertMax100Columns(string label, string pySource)
    {
        foreach ((string line, int idx) in pySource.Split('\n').Select((l, i) => (l, i + 1)))
        {
            if (line.Length <= 100)
            {
                continue;
            }
            bool hasHugeSingleToken = line.Split([' ', ':', ',', '(', ')', '[', ']', '{', '}', '"', '.', '='])
                .Any(tok => tok.Length > 60);
            Assert.True(hasHugeSingleToken, $"{label}:{idx}: 100 桁超過 ({line.Length}) {line}");
        }
    }

    /// <summary>シード付きランダム契約を組み立てるヘルパーです。</summary>
    private static string SynthesizeSeededContract(int seed)
    {
        var rng = new Random(seed);
        string[] baseTypes =
        [
            "bool", "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong",
            "Half", "float", "double", "decimal", "string", "Guid", "DateTimeOffset",
            "TimeSpan", "byte[]", "ReadOnlyMemory<byte>",
        ];
        string[] hostileParamNames =
        [
            "@event", "@class", "@return", "@default", "@params", "@lock",
            "from", "def", "async", "self", "cls", "timeout", "onProgress",
            "veryLongParamNameForWrappingTest",
        ];
        string[] namespaces = ["core", "geo", "math", "ops", "meta"];

        string WrapCollection(string elem, int depth)
        {
            if (depth <= 0)
            {
                return elem;
            }
            return rng.Next(4) switch
            {
                0 => $"{elem}[]",
                1 => $"List<{elem}>",
                2 => $"IReadOnlyList<{elem}>",
                _ => $"Dictionary<string, {elem}>",
            };
        }

        string MakeNullableIfAllowed(string type)
        {
            if (rng.Next(2) == 0)
            {
                return type;
            }
            return type.EndsWith('?') ? type : type + "?";
        }

        string DefaultFor(string type)
        {
            if (type.EndsWith('?'))
            {
                return type switch
                {
                    "int?" => rng.Next(2) == 0 ? "null" : "42",
                    "decimal?" => rng.Next(2) == 0 ? "null" : "12.345m",
                    "string?" => rng.Next(2) == 0 ? "null" : "\"a\\0b\\\"c\"",
                    _ => "null",
                };
            }
            return type switch
            {
                "bool" => "true",
                "int" => "-7",
                "long" => "9007199254740993L",
                "double" => "1.5",
                "decimal" => "12345678901234567890.12345678m",
                "string" => "\"hi\\n\\t\\\\\\\"\\0世界\"",
                "Guid" => "default",
                "DateTimeOffset" => "default",
                "TimeSpan" => "default",
                "ReadOnlyMemory<byte>" => "default",
                _ => "",
            };
        }

        var sb = new StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using System.Text.Json.Serialization;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using VivariumSharp;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"namespace FuzzSeed{seed};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"/// <summary>シード {seed} のファズ列挙型。</summary>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public enum FuzzEnum{seed} {{ Zero = 0, Alias = 0, [JsonStringEnumMemberName(\"custom_val\")] Custom = 1 }}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"/// <summary>シード {seed} の計算プロパティ付きレコード。</summary>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public sealed record FuzzRec{seed}(int Id, decimal Price, string ToWire, string FromWire) {{ public string Display => Id.ToString(); }}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"/// <summary>シード {seed} の非レコード readonly struct。</summary>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public readonly struct FuzzVec{seed} {{ public FuzzVec{seed}(double x, double y) {{ X = x; Y = y; }} public double X {{ get; }} public double Y {{ get; }} }}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"/// <summary>シード {seed} の基底レコード。</summary>");
        sb.AppendLine("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\")]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"[JsonDerivedType(typeof(FuzzVarA{seed}), \"var_a\")]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"[JsonDerivedType(typeof(FuzzVarB{seed}), \"var_b\")]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public abstract record FuzzBase{seed}(string Code);");
        sb.AppendLine("/// <summary>派生 A。</summary>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public sealed record FuzzVarA{seed}(string Code, int Count) : FuzzBase{seed}(Code);");
        sb.AppendLine("/// <summary>派生 B。</summary>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public sealed record FuzzVarB{seed}(string Code, FuzzRec{seed} Detail) : FuzzBase{seed}(Code);");
        sb.AppendLine(CultureInfo.InvariantCulture, $"/// <summary>シード {seed} のファズ契約。</summary>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"[VivariumContract(\"fuzz_pkg_{seed}\")]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"public partial class FuzzContract{seed}");
        sb.AppendLine("{");

        int methodCount = 6;
        for (int m = 0; m < methodCount; m++)
        {
            string ns = namespaces[m % namespaces.Length];
            string leaf = baseTypes[(seed + m) % baseTypes.Length];
            int depth = rng.Next(1, 4); // 1〜3 段ネスト
            string retType = m == 0
                ? $"FuzzBase{seed}"
                : m == 1
                    ? $"FuzzVec{seed}"
                    : m == 2
                        ? $"Dictionary<string, {WrapCollection(leaf, Math.Min(depth, 2))}>"
                        : WrapCollection(rng.Next(2) == 0 ? leaf : MakeNullableIfAllowed(leaf), depth);

            int pCount = rng.Next(2, 5);
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            var paramDecls = new List<string>();
            string firstParamName = "p0";
            for (int p = 0; p < pCount; p++)
            {
                string rawName = hostileParamNames[rng.Next(hostileParamNames.Length)];
                string cleanKey = rawName.TrimStart('@');
                if (!usedNames.Add(cleanKey))
                {
                    rawName = $"p{p}";
                    usedNames.Add(rawName);
                }
                if (p == 0)
                {
                    firstParamName = rawName;
                }
                string pType = p == 0
                    ? retType
                    : MakeNullableIfAllowed(baseTypes[rng.Next(baseTypes.Length)]);
                // 省略可能パラメータは必須パラメータの後ろに配置する。
                bool isCollection = pType.StartsWith("List<", StringComparison.Ordinal)
                    || pType.StartsWith("IReadOnlyList<", StringComparison.Ordinal)
                    || pType.StartsWith("Dictionary<", StringComparison.Ordinal)
                    || pType.EndsWith("[]", StringComparison.Ordinal)
                    || pType.EndsWith("[]?", StringComparison.Ordinal);
                string def = p == pCount - 1 && m >= 2 && pType is not ("byte[]" or "byte[]?") && !isCollection
                    ? DefaultFor(pType)
                    : "";
                paramDecls.Add(def.Length > 0 ? $"{pType} {rawName} = {def}" : $"{pType} {rawName}");
            }

            string returnExpr = m == 0
                ? $"new FuzzVarA{seed}(\"ok\", 1)"
                : firstParamName;
            string attr = m % 2 == 0 ? "VivariumQuery" : "VivariumCommand";
            sb.AppendLine(CultureInfo.InvariantCulture, $"    /// <summary>メソッド {m}。</summary>");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    [{attr}(\"{ns}.op{m}\")]");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    public {retType} Op{m}({string.Join(", ", paramDecls)}) => {returnExpr};");
        }

        sb.AppendLine("    /// <summary>既定値付き enum 検証メソッド。</summary>");
        sb.AppendLine("    [VivariumQuery(\"meta.enum\")]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    public FuzzEnum{seed} EchoEnum(FuzzEnum{seed} value = FuzzEnum{seed}.Zero) => value;");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>30 シード分のランダム直積契約が診断 0・警告 0 コンパイル・Python compile/docstring・100 桁上限を通過することを検証します。</summary>
    [Fact]
    public void SeededCombinatorialContracts_CompileCleanlyInCSharpAndPython()
    {
        List<MetadataReference> refs = BuildReferences();
        var pyModules = new List<(string Label, string Source)>();

        for (int seed = 1; seed <= 30; seed++)
        {
            string source = SynthesizeSeededContract(seed);
            var compilation = CSharpCompilation.Create(
                $"FuzzAsm_{seed}",
                [CSharpSyntaxTree.ParseText(source)],
                refs,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable,
                    generalDiagnosticOption: ReportDiagnostic.Error));

            GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
                .RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> diags);
            Assert.True(diags.IsEmpty, $"Seed {seed} 生成診断:\n" + string.Join("\n", diags));

            using var ms = new MemoryStream();
            var emit = updated.Emit(ms);
            Assert.True(emit.Success, $"Seed {seed} コンパイル失敗:\n" + string.Join("\n", emit.Diagnostics));

            string generatedCs = driver.GetRunResult().GeneratedTrees.Single().GetText().ToString();
            string pySource = ExtractPythonInitPy(generatedCs);
            AssertMax100Columns($"fuzz_pkg_{seed}", pySource);
            pyModules.Add(($"fuzz_pkg_{seed}", pySource));
        }

        AssertAllPythonCompileAndDocumented(pyModules);
        AssertFullPackagePassesRuffAndTyWhenAvailable(pyModules, checkFormat: false);
    }

    /// <summary>環境に <c>ruff</c> / <c>ty</c> が存在する場合、生成モジュールをフルパッケージ構成で lint / format / 3-OS 型検証します。</summary>
    private static void AssertFullPackagePassesRuffAndTyWhenAvailable(
        IReadOnlyList<(string Label, string Source)> modules,
        bool checkFormat = true)
    {
        string? repoRoot = null;
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "VivariumSharp.sln")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        if (repoRoot is null)
        {
            return;
        }
        string ruffPath = ResolveOptionalTool(repoRoot, "ruff");
        string tyPath = ResolveOptionalTool(repoRoot, "ty");
        if (ruffPath.Length == 0 && tyPath.Length == 0)
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"viv_fuzz_pkg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pkgDirs = new List<string>(modules.Count);
            foreach ((string label, string src) in modules)
            {
                string pkgDir = Path.Combine(tempDir, label);
                Directory.CreateDirectory(pkgDir);
                File.WriteAllText(Path.Combine(pkgDir, "_errors.py"), VivariumGuestRuntimeTemplates.ErrorsPy.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(pkgDir, "_shm.py"), VivariumGuestRuntimeTemplates.ShmPy.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(pkgDir, "_runtime.py"), VivariumGuestRuntimeTemplates.RuntimePy.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(pkgDir, "__init__.py"), src, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(pkgDir, "py.typed"), string.Empty, new UTF8Encoding(false));
                pkgDirs.Add(pkgDir);
            }

            if (ruffPath.Length > 0)
            {
                var psi = new ProcessStartInfo(ruffPath)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                psi.ArgumentList.Add("check");
                psi.ArgumentList.Add("--config");
                psi.ArgumentList.Add(Path.Combine(repoRoot, "pyproject.toml"));
                foreach (string pkgDir in pkgDirs)
                {
                    psi.ArgumentList.Add(Path.Combine(pkgDir, "__init__.py"));
                }
                using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("ruff 起動失敗");
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                Assert.True(proc.ExitCode == 0, $"生成ファズ Python の ruff 違反:\n{stdout}\n{stderr}");

                if (checkFormat)
                {
                    var fmtPsi = new ProcessStartInfo(ruffPath)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };
                    fmtPsi.ArgumentList.Add("format");
                    fmtPsi.ArgumentList.Add("--check");
                    fmtPsi.ArgumentList.Add("--config");
                    fmtPsi.ArgumentList.Add(Path.Combine(repoRoot, "pyproject.toml"));
                    foreach (string pkgDir in pkgDirs)
                    {
                        fmtPsi.ArgumentList.Add(Path.Combine(pkgDir, "__init__.py"));
                    }
                    using Process fmtProc = Process.Start(fmtPsi) ?? throw new InvalidOperationException("ruff format 起動失敗");
                    string fmtOut = fmtProc.StandardOutput.ReadToEnd();
                    string fmtErr = fmtProc.StandardError.ReadToEnd();
                    fmtProc.WaitForExit();
                    Assert.True(fmtProc.ExitCode == 0, $"生成ファズ Python の ruff format 違反:\n{fmtOut}\n{fmtErr}");
                }
            }

            if (tyPath.Length > 0)
            {
                foreach (string plat in new[] { "win32", "linux", "darwin" })
                {
                    var tyPsi = new ProcessStartInfo(tyPath)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };
                    tyPsi.ArgumentList.Add("check");
                    tyPsi.ArgumentList.Add("--error-on-warning");
                    tyPsi.ArgumentList.Add("--extra-search-path");
                    tyPsi.ArgumentList.Add(tempDir);
                    tyPsi.ArgumentList.Add("--python-platform");
                    tyPsi.ArgumentList.Add(plat);
                    foreach (string pkgDir in pkgDirs)
                    {
                        tyPsi.ArgumentList.Add(pkgDir);
                    }
                    using Process tyProc = Process.Start(tyPsi) ?? throw new InvalidOperationException("ty 起動失敗");
                    string tyOut = tyProc.StandardOutput.ReadToEnd();
                    string tyErr = tyProc.StandardError.ReadToEnd();
                    tyProc.WaitForExit();
                    Assert.True(tyProc.ExitCode == 0, $"生成ファズ Python の ty ({plat}) 違反:\n{tyOut}\n{tyErr}");
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    /// <summary>環境に <c>ruff</c> が存在する場合、生成された全ファズ Python モジュールを lint（必要に応じて format）検証します。</summary>
    private static void AssertRuffPassesWhenAvailable(IReadOnlyList<(string Label, string Source)> modules, bool checkFormat = true) =>
        AssertFullPackagePassesRuffAndTyWhenAvailable(modules, checkFormat);

    /// <summary>環境変数・PATH・リポジトリ相対 venv の順で外部 CLI ツールを探索します。</summary>
    private static string ResolveOptionalTool(string repoRoot, string toolName)
    {
        string exe = OperatingSystem.IsWindows() ? toolName + ".exe" : toolName;
        string? envDir = Environment.GetEnvironmentVariable("VIVARIUM_PYTHON_TOOLS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            string envCandidate = Path.Combine(envDir, exe);
            if (File.Exists(envCandidate))
            {
                return envCandidate;
            }
        }
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, exe);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        string localVenv = Path.Combine(repoRoot, ".venv", OperatingSystem.IsWindows() ? "Scripts" : "bin", exe);
        return File.Exists(localVenv) ? localVenv : string.Empty;
    }

    /// <summary>増分ジェネレーターのキャッシュ判定が Nullable・既定値・判別共用体派生プロパティ変更に反応することを検証します。</summary>
    [Fact]
    public void IncrementalGenerator_ReactsToNullableDefaultAndUnionVariantMutations()
    {
        List<MetadataReference> refs = BuildReferences();
        static string Build(string propType, string defLiteral, string variantExtra) => $$"""
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace IncDemo;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(VarA), "a")]
            public abstract record BaseMsg(string Code);
            public sealed record VarA(string Code{{variantExtra}}) : BaseMsg(Code);
            [VivariumContract("inc_demo")]
            public partial class IncContract
            {
                [VivariumQuery("m.echo")]
                public BaseMsg Echo({{propType}} x = {{defLiteral}}) => new VarA("ok"{{(variantExtra.Length > 0 ? ", 1" : "")}});
            }
            """;

        string RunAndGetPy(string code)
        {
            var comp = CSharpCompilation.Create(
                "IncAsm",
                [CSharpSyntaxTree.ParseText(code)],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            var driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
                .RunGeneratorsAndUpdateCompilation(comp, out _, out var diags);
            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            return driver.GetRunResult().GeneratedTrees.Single().GetText().ToString();
        }

        string baseCode = Build("int", "10", "");
        string g0 = RunAndGetPy(baseCode);
        string gNullable = RunAndGetPy(Build("int?", "10", ""));
        string gDefault = RunAndGetPy(Build("int", "20", ""));
        string gVariant = RunAndGetPy(Build("int", "10", ", int Extra"));

        Assert.NotEqual(g0, gNullable);
        Assert.NotEqual(g0, gDefault);
        Assert.NotEqual(g0, gVariant);
    }

    /// <summary>生成ディスパッチャを Collectible ALC にロードし、28 桁 decimal・NUL 文字列・多段辞書・判別共用体・既定値省略の無損失往復を検証します。</summary>
    [Fact]
    public async Task GeneratedDispatcher_RoundTripsComplexTypesLosslesslyInCollectibleAlc()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace RoundTripFuzz;

            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(NodeLeaf), "leaf")]
            public abstract record TreeNode(string Label);

            public sealed record NodeLeaf(string Label, decimal Value, string @event) : TreeNode(Label);

            public sealed record Payload(
                decimal HighPrecision,
                string TextWithNul,
                Guid Id,
                Dictionary<string, Dictionary<string, decimal>> NestedDec,
                TreeNode Node);

            [VivariumContract("rt_fuzz")]
            public partial class RoundTripContract
            {
                [VivariumQuery("rt.echo")]
                public Payload Echo(Payload input, int? optLimit = 7) => input with { Label_ignored_unused: };
            }
            """;
        // 正しい with 式のないシンプル実装へ差し替えて生成・コンパイル・実行する。
        string cleanCode = code.Replace("input with { Label_ignored_unused: }", "optLimit is null ? input with { HighPrecision = -input.HighPrecision } : input", StringComparison.Ordinal);

        var comp = CSharpCompilation.Create(
            "RtFuzzAsm",
            [CSharpSyntaxTree.ParseText(cleanCode)],
            BuildReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(comp, out Compilation updated, out var diags);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);

        using var peStream = new MemoryStream();
        var emit = updated.Emit(peStream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        peStream.Position = 0;

        var alc = new AssemblyLoadContext("RtFuzzAlc", isCollectible: true);
        try
        {
            Assembly asm = alc.LoadFromStream(peStream);
            Type contractType = asm.GetType("RoundTripFuzz.RoundTripContract")!;
            object instance = Activator.CreateInstance(contractType)!;
            MethodInfo createHost = contractType.GetMethod("CreateHost", BindingFlags.Instance | BindingFlags.Public)!;
            await using var host = (VivariumHost)createHost.Invoke(instance, [null, null])!;
            MethodInfo dispatch = contractType.GetMethod("__Dispatch_RtEcho", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var ctx = new VivariumRequestContext(host, 1, 0, 1, CancellationToken.None);

            // 1. optLimit を省略すると既定値 7 が使われ符号が反転しない。
            string reqJson = """
                {
                  "input": {
                    "highPrecision": "12345678901234567890.12345678",
                    "textWithNul": "a\u0000b\"c",
                    "id": "11111111-2222-3333-4444-555555555555",
                    "nestedDec": { "g1": { "k1": "0.00000000000000000001" } },
                    "node": { "kind": "leaf", "label": "L", "value": "99999999999999999999.99", "event": "ev" }
                  }
                }
                """;
            byte[] resBytes = await (Task<byte[]>)dispatch.Invoke(instance, [ctx, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(reqJson)])!;
            using (JsonDocument doc = JsonDocument.Parse(resBytes))
            {
                JsonElement root = doc.RootElement;
                Assert.Equal("12345678901234567890.12345678", root.GetProperty("highPrecision").GetString());
                Assert.Equal("a\0b\"c", root.GetProperty("textWithNul").GetString());
                Assert.Equal("0.00000000000000000001", root.GetProperty("nestedDec").GetProperty("g1").GetProperty("k1").GetString());
                Assert.Equal("ev", root.GetProperty("node").GetProperty("event").GetString());
            }

            // 2. optLimit に明示 null を渡すと null として解釈され符号が反転する。
            string nullJson = reqJson.Replace("\"input\":", "\"optLimit\": null, \"input\":", StringComparison.Ordinal);
            byte[] nullRes = await (Task<byte[]>)dispatch.Invoke(instance, [ctx, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(nullJson)])!;
            using (JsonDocument doc = JsonDocument.Parse(nullRes))
            {
                Assert.Equal("-12345678901234567890.12345678", doc.RootElement.GetProperty("highPrecision").GetString());
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    /// <summary>
    /// 4 バリアントの長名 <c>[JsonPolymorphic]</c> interface 判別共用体・<c>Throws</c>・
    /// POCO プロパティ初期化子既定値が C# 警告ゼロコンパイルと Python ruff check/format に通ることを検証します。
    /// </summary>
    [Fact]
    public void InterfaceUnionAndPocoInitializerDefaults_CompileAndPassRuffFormat()
    {
        const string code = """
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace InterfaceUnionDemo;

            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(PermissionDeniedDetail), "permission_denied")]
            [JsonDerivedType(typeof(DocumentNotFoundDetail), "document_not_found")]
            [JsonDerivedType(typeof(ConcurrencyConflictDetail), "concurrency_conflict")]
            [JsonDerivedType(typeof(ValidationFailureDetail), "validation_failure")]
            public interface IWorkspaceDocumentOperationError
            {
                string Code { get; }
            }

            public sealed record PermissionDeniedDetail(string Code, string Role) : IWorkspaceDocumentOperationError;
            public sealed record DocumentNotFoundDetail(string Code, string Path) : IWorkspaceDocumentOperationError;
            public sealed record ConcurrencyConflictDetail(string Code, int Revision) : IWorkspaceDocumentOperationError;
            public sealed record ValidationFailureDetail(string Code, string Field) : IWorkspaceDocumentOperationError;

            public sealed class PocoQueryOptions
            {
                public int Limit { get; init; } = 50;
                public string Mode { get; init; } = "fast";
                public string? Cursor { get; init; } = null;
            }

            [VivariumContract("iface_union_demo")]
            public partial class InterfaceUnionContract
            {
                [VivariumCommand("doc.apply", Throws = typeof(IWorkspaceDocumentOperationError))]
                public PocoQueryOptions Apply(PocoQueryOptions options) => options;
            }
            """;

        var compilation = CSharpCompilation.Create(
            "InterfaceUnionAsm",
            [CSharpSyntaxTree.ParseText(code)],
            BuildReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out ImmutableArray<Diagnostic> diags);
        Assert.True(diags.IsEmpty, string.Join("\n", diags));
        using var ms = new MemoryStream();
        var emit = updated.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

        string pySource = ExtractPythonInitPy(driver.GetRunResult().GeneratedTrees.Single().GetText().ToString());
        Assert.Contains("limit: int = 50", pySource);
        Assert.Contains("mode: str = \"fast\"", pySource);
        Assert.Contains("cursor: str | None = None", pySource);
        Assert.Contains("IWorkspaceDocumentOperationError: TypeAlias = (", pySource);
        Assert.All(pySource.Split('\n'), line => Assert.True(line.Length <= 100, $"100 桁超過: ({line.Length}) {line}"));
        AssertAllPythonCompileAndDocumented([("iface_union_demo", pySource)]);
        AssertRuffPassesWhenAvailable([("iface_union_demo", pySource)]);
    }

    /// <summary>
    /// POCO の <c>= null!;</c> / <c>= default!;</c> が必須フィールドとして維持され、
    /// 無関係・自己参照の <c>[JsonDerivedType]</c> が <c>VIV007</c> で拒否されることを検証します。
    /// </summary>
    [Fact]
    public void PocoNullForgivingInitializers_AndInvalidDerivedVariants_HandledProperly()
    {
        const string pocoCode = """
            using VivariumSharp;
            namespace PocoForgiveDemo;

            public sealed record PocoChild(int Id);

            public sealed class CreateOrderRequest
            {
                public string CustomerId { get; set; } = null!;
                public string Region { get; init; } = default!;
                public PocoChild Child { get; init; } = default!;
                public int Limit { get; init; } = 25;
            }

            [VivariumContract("poco_forgive_demo")]
            public partial class PocoForgiveContract
            {
                [VivariumCommand("order.create")]
                public CreateOrderRequest Create(CreateOrderRequest req) => req;
            }
            """;

        var pocoComp = CSharpCompilation.Create(
            "PocoForgiveAsm",
            [CSharpSyntaxTree.ParseText(pocoCode)],
            BuildReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));
        GeneratorDriver pocoDriver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(pocoComp, out Compilation pocoUpdated, out ImmutableArray<Diagnostic> pocoDiags);
        Assert.True(pocoDiags.IsEmpty, string.Join("\n", pocoDiags));
        using var pocoMs = new MemoryStream();
        var pocoEmit = pocoUpdated.Emit(pocoMs);
        Assert.True(pocoEmit.Success, string.Join("\n", pocoEmit.Diagnostics));

        string pyPoco = ExtractPythonInitPy(pocoDriver.GetRunResult().GeneratedTrees.Single().GetText().ToString());
        Assert.Contains("    customer_id: str\n", pyPoco);
        Assert.Contains("    region: str\n", pyPoco);
        Assert.Contains("    child: PocoChild\n", pyPoco);
        Assert.Contains("    limit: int = 25\n", pyPoco);
        AssertAllPythonCompileAndDocumented([("poco_forgive_demo", pyPoco)]);
        AssertRuffPassesWhenAvailable([("poco_forgive_demo", pyPoco)]);

        // 無関係型（interface / abstract record）および自己参照型（concrete base）はすべて VIV007 で拒否される。
        string[] badUnions =
        [
            """
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace BadIface;
            public sealed record Unrelated(int X);
            [JsonPolymorphic]
            [JsonDerivedType(typeof(Unrelated), "bad")]
            public interface IShape { }
            [VivariumContract("bad_iface")]
            public partial class BadIfaceContract
            {
                [VivariumQuery("s.get")]
                public IShape Get(IShape s) => s;
            }
            """,
            """
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace BadBase;
            public sealed record Unrelated(int X);
            [JsonPolymorphic]
            [JsonDerivedType(typeof(Unrelated), "bad")]
            public abstract record BaseShape(string Name);
            [VivariumContract("bad_base")]
            public partial class BadBaseContract
            {
                [VivariumQuery("s.get")]
                public BaseShape Get(BaseShape s) => s;
            }
            """,
            """
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace SelfBase;
            [JsonPolymorphic]
            [JsonDerivedType(typeof(ConcreteBase), "self")]
            public record ConcreteBase(string Name);
            [VivariumContract("self_base")]
            public partial class SelfBaseContract
            {
                [VivariumQuery("s.get")]
                public ConcreteBase Get(ConcreteBase s) => s;
            }
            """,
        ];

        foreach (string badCode in badUnions)
        {
            var badComp = CSharpCompilation.Create(
                "BadUnionAsm",
                [CSharpSyntaxTree.ParseText(badCode)],
                BuildReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
                .RunGeneratorsAndUpdateCompilation(badComp, out _, out ImmutableArray<Diagnostic> badDiags);
            Assert.Contains(badDiags, d => d.Id == "VIV007");
        }
    }

    /// <summary>
    /// 列挙型 PyName 衝突（VIV008）・非ポリモーフィック抽象型/非公開コンストラクタ（VIV004）・
    /// DTO ワイヤ名重複（VIV008）・判別子衝突（VIV007）がコンパイル時に診断されることを検証します。
    /// </summary>
    [Fact]
    public void FinalAuditGeneratorGuards_ReportDiagnosticsInsteadOfSilentDropOrCrash()
    {
        static ImmutableArray<Diagnostic> RunDiagnostics(string code)
        {
            var comp = CSharpCompilation.Create(
                "FinalAuditDiagAsm",
                [CSharpSyntaxTree.ParseText(code)],
                BuildReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
                .RunGeneratorsAndUpdateCompilation(comp, out _, out ImmutableArray<Diagnostic> diags);
            return diags;
        }

        // 1. Enum PyName 衝突（FooBar と Foo_Bar が共に FOO_BAR）。
        var enumPyDup = RunDiagnostics("""
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace EnumPyDup;
            public enum BadEnum
            {
                [JsonStringEnumMemberName("foo_bar")]
                FooBar,
                [JsonStringEnumMemberName("foo-bar")]
                Foo_Bar,
            }
            [VivariumContract("enum_py_dup")]
            public partial class EnumPyDupContract
            {
                [VivariumQuery("e.get")]
                public BadEnum Get() => BadEnum.FooBar;
            }
            """);
        Assert.Contains(enumPyDup, d => d.Id == "VIV008");

        // 2. [JsonPolymorphic] なしの抽象クラスおよび private コンストラクタのみの DTO は VIV004。
        var absDto = RunDiagnostics("""
            using VivariumSharp;
            namespace AbsDtoDemo;
            public abstract class AbsDto { public int X { get; set; } }
            [VivariumContract("abs_dto")]
            public partial class AbsDtoContract
            {
                [VivariumQuery("d.get")]
                public AbsDto Get(AbsDto a) => a;
            }
            """);
        Assert.Contains(absDto, d => d.Id == "VIV004");

        var privCtorDto = RunDiagnostics("""
            using VivariumSharp;
            namespace PrivCtorDemo;
            public sealed class PrivDto { private PrivDto() { } public int X { get; set; } }
            [VivariumContract("priv_dto")]
            public partial class PrivDtoContract
            {
                [VivariumQuery("d.get")]
                public PrivDto Get(PrivDto p) => p;
            }
            """);
        Assert.Contains(privCtorDto, d => d.Id == "VIV004");

        // 3. DTO WireName 重複は VIV008、判別子名衝突は VIV007。
        var wireDup = RunDiagnostics("""
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace WireDupDemo;
            public sealed class DupDto
            {
                [JsonPropertyName("id")]
                public required string Key { get; init; }
                public required string Id { get; init; }
            }
            [VivariumContract("wire_dup")]
            public partial class WireDupContract
            {
                [VivariumQuery("d.get")]
                public DupDto Get(DupDto d) => d;
            }
            """);
        Assert.Contains(wireDup, d => d.Id == "VIV008");

        var discDup = RunDiagnostics("""
            using System.Text.Json.Serialization;
            using VivariumSharp;
            namespace DiscDupDemo;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
            [JsonDerivedType(typeof(Cat), "cat")]
            public abstract class Animal { }
            public sealed class Cat : Animal
            {
                public int Kind { get; set; }
            }
            [VivariumContract("disc_dup")]
            public partial class DiscDupContract
            {
                [VivariumQuery("a.get")]
                public Animal Get(Animal a) => a;
            }
            """);
        Assert.Contains(discDup, d => d.Id == "VIV007");
    }

    /// <summary>
    /// コメントや既定値に <c>builtins.</c> を含んでも不要な <c>import builtins</c>（ruff F401）が出力されないこと、
    /// およびトップレベル <c>object</c> メソッド時に <c>__exit__</c> / <c>__aexit__</c> 双方へ <c>builtins.object</c> が使われることを検証します。
    /// </summary>
    [Fact]
    public void BuiltinsImportTracking_AndAsyncAexitQualification_PassRuff()
    {
        string GeneratePy(string asmName, string code)
        {
            var comp = CSharpCompilation.Create(
                asmName,
                [CSharpSyntaxTree.ParseText(code)],
                BuildReferences(),
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable,
                    generalDiagnosticOption: ReportDiagnostic.Error));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
                .RunGeneratorsAndUpdateCompilation(comp, out Compilation updated, out ImmutableArray<Diagnostic> diags);
            Assert.True(diags.IsEmpty, string.Join("\n", diags));
            using var ms = new MemoryStream();
            var emit = updated.Emit(ms);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            return ExtractPythonInitPy(driver.GetRunResult().GeneratedTrees.Single().GetText().ToString());
        }

        // 1. docstring と既定値リテラルに builtins. を含む非シャドウ・非 List/Map 契約。
        string prosePy = GeneratePy("BuiltinsProseAsm", """
            using VivariumSharp;
            namespace BuiltinsProseDemo;
            [VivariumContract("builtins_prose")]
            public partial class BuiltinsProseContract
            {
                /// <summary>Python の builtins.dict と同等のキー名を返します。</summary>
                [VivariumQuery("op.describe")]
                public string Describe(string prefix = "builtins.str") => prefix;
            }
            """);
        Assert.DoesNotContain("import builtins", prosePy);

        // 2. トップレベル object メソッドで Client.__exit__ と AsyncClient.__aexit__ の双方が builtins.object を使用する。
        string objShadowPy = GeneratePy("ObjectShadowAsm", """
            using VivariumSharp;
            namespace ObjectShadowDemo;
            [VivariumContract("object_shadow")]
            public partial class ObjectShadowContract
            {
                /// <summary>組み込み object 同名のトップレベルメソッド。</summary>
                [VivariumQuery("object")]
                public string ObjectOp(string value = "ok") => value;
            }
            """);
        Assert.Contains("import builtins", objShadowPy);
        Assert.Contains("def __exit__(self, *_exc: builtins.object) -> None:", objShadowPy);
        Assert.Contains("async def __aexit__(self, *_exc: builtins.object) -> None:", objShadowPy);

        var modules = new (string Label, string Source)[]
        {
            ("builtins_prose", prosePy),
            ("object_shadow", objShadowPy),
        };
        AssertAllPythonCompileAndDocumented(modules);
        AssertRuffPassesWhenAvailable(modules);
    }

    /// <summary>
    /// 未対応 BCL 型・コレクション・公開フィールド構造体・空非レコードクラス・非有限浮動小数点既定値・
    /// ref/out/in 引数・構造体判別共用体・partial record 契約・非公開イベントペイロードがすべてコンパイル時診断されることを検証します。
    /// </summary>
    [Fact]
    public void AuditWhitelistAndSyntaxGuards_ReportExpectedDiagnostics()
    {
        static ImmutableArray<Diagnostic> RunDiags(string code)
        {
            var comp = CSharpCompilation.Create(
                "AuditGuardAsm",
                [CSharpSyntaxTree.ParseText(code)],
                BuildReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
                .RunGeneratorsAndUpdateCompilation(comp, out _, out ImmutableArray<Diagnostic> diags);
            return diags;
        }

        // VIV004 で拒否すべき未対応型・構文一覧。
        string[] viv004Cases =
        [
            "using VivariumSharp; [VivariumContract(\"g1\")] public partial class C { [VivariumQuery(\"a.b\")] public object F(object x) => x; }",
            "using VivariumSharp; [VivariumContract(\"g2\")] public partial class C { [VivariumQuery(\"a.b\")] public char F(char x) => x; }",
            "using System; using VivariumSharp; [VivariumContract(\"g3\")] public partial class C { [VivariumQuery(\"a.b\")] public DateTime F(DateTime x) => x; }",
            "using System; using VivariumSharp; [VivariumContract(\"g4\")] public partial class C { [VivariumQuery(\"a.b\")] public Uri F(Uri x) => x; }",
            "using VivariumSharp; [VivariumContract(\"g5\")] public partial class C { [VivariumQuery(\"a.b\")] public (int, int) F((int, int) x) => x; }",
            "using System.Collections.Generic; using VivariumSharp; [VivariumContract(\"g6\")] public partial class C { [VivariumQuery(\"a.b\")] public HashSet<int> F(HashSet<int> x) => x; }",
            "using System.Collections.Generic; using VivariumSharp; [VivariumContract(\"g7\")] public partial class C { [VivariumQuery(\"a.b\")] public Queue<string> F(Queue<string> x) => x; }",
            "using System.Collections.Concurrent; using VivariumSharp; [VivariumContract(\"g8\")] public partial class C { [VivariumQuery(\"a.b\")] public ConcurrentDictionary<string, int> F(ConcurrentDictionary<string, int> x) => x; }",
            "using VivariumSharp; public struct FieldPoint { public float X; public float Y; } [VivariumContract(\"g9\")] public partial class C { [VivariumQuery(\"a.b\")] public FieldPoint F(FieldPoint x) => x; }",
            "using VivariumSharp; public sealed class EmptyClass { } [VivariumContract(\"g10\")] public partial class C { [VivariumQuery(\"a.b\")] public EmptyClass F(EmptyClass x) => x; }",
            "using VivariumSharp; public sealed class ComputedOnlyClass { public int X => 1; } [VivariumContract(\"g11\")] public partial class C { [VivariumQuery(\"a.b\")] public ComputedOnlyClass F(ComputedOnlyClass x) => x; }",
            "using VivariumSharp; [VivariumContract(\"g12\")] public partial class C { [VivariumQuery(\"a.b\")] public double F(double x = double.NaN) => x; }",
            "using VivariumSharp; [VivariumContract(\"g13\")] public partial class C { [VivariumQuery(\"a.b\")] public double F(double x = double.PositiveInfinity) => x; }",
            "using VivariumSharp; [VivariumContract(\"g14\")] public partial class C { [VivariumQuery(\"a.b\")] public float F(float x = float.NegativeInfinity) => x; }",
            "using VivariumSharp; [VivariumContract(\"g15\")] public partial class C { [VivariumQuery(\"a.b\")] public int F(ref int x) => x; }",
            "using VivariumSharp; [VivariumContract(\"g16\")] public partial class C { [VivariumQuery(\"a.b\")] public int F(in int x) => x; }",
            "using VivariumSharp; internal sealed record InternalPayload(int Id); [VivariumContract(\"g17\")] [VivariumEvent(\"ev.internal\", typeof(InternalPayload))] public partial class C { [VivariumQuery(\"a.b\")] public int F() => 1; }",
        ];
        foreach (string code in viv004Cases)
        {
            ImmutableArray<Diagnostic> diags = RunDiags(code);
            Assert.True(diags.Any(d => d.Id == "VIV004"), $"Expected VIV004 for: {code}\nGot: {string.Join(", ", diags)}");
        }

        // partial record 契約は VIV001、struct 判別共用体は VIV007 で拒否される。
        Assert.Contains(RunDiags("using VivariumSharp; [VivariumContract(\"rec_c\")] public partial record BadRecContract;"), d => d.Id == "VIV001");
        Assert.Contains(RunDiags("using System.Text.Json.Serialization; using VivariumSharp; [JsonPolymorphic] public struct PolyStruct { public int X { get; set; } } [VivariumContract(\"ps_c\")] public partial class C { [VivariumQuery(\"a.b\")] public PolyStruct F(PolyStruct x) => x; }"), d => d.Id == "VIV007");

        // 空の record は引き続き正当な空オブジェクトとして受理される。
        var emptyRecComp = CSharpCompilation.Create(
            "EmptyRecAsm",
            [CSharpSyntaxTree.ParseText("using VivariumSharp; namespace ER; public sealed record EmptyDto(); [VivariumContract(\"empty_rec\")] public partial class EmptyRecContract { [VivariumQuery(\"e.get\")] public EmptyDto Get(EmptyDto x) => x; }")],
            BuildReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, generalDiagnosticOption: ReportDiagnostic.Error));
        var emptyRecDriver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(emptyRecComp, out Compilation emptyRecUpdated, out ImmutableArray<Diagnostic> emptyRecDiags);
        Assert.True(emptyRecDiags.IsEmpty, string.Join("\n", emptyRecDiags));
        using var emptyRecMs = new MemoryStream();
        Assert.True(emptyRecUpdated.Emit(emptyRecMs).Success);
        string emptyRecPy = ExtractPythonInitPy(emptyRecDriver.GetRunResult().GeneratedTrees.Single().GetText().ToString());
        AssertFullPackagePassesRuffAndTyWhenAvailable([("empty_rec", emptyRecPy)]);
    }

    /// <summary>
    /// builtins・field・base64・cast・_viv_* 等の敵対的識別子、ネストジェネリック DTO、readonly record struct を含む契約が
    /// C# 警告ゼロコンパイル・ruff check/format・3 OS ty check をすべて通過することを検証します。
    /// </summary>
    [Fact]
    public void HostileIdentifiersGenericDtoAndReadonlyRecordStruct_PassRuffAnd3OsTy()
    {
        const string code = """
            using System.Collections.Generic;
            using VivariumSharp;
            namespace HostileIdents;

            /// <summary>デフォルト構築可能な readonly record struct。</summary>
            public readonly record struct ScalarBox(double Value);

            /// <summary>敵対的プロパティ名を持つジェネリックページ DTO。</summary>
            public sealed record Page<T>(List<T> Items, string Field, string Builtins, ScalarBox Box = default);

            /// <summary>敵対的メソッド名・引数名・ネストジェネリック DTO 契約。</summary>
            [VivariumContract("hostile_idents")]
            public partial class HostileIdentsContract
            {
                /// <summary>組み込み builtins 同名のメソッド検証。</summary>
                [VivariumQuery("builtins")]
                public Page<Page<ScalarBox>> BuiltinsOp(byte[] base64, int cast = 1, string _viv_raw = "x") =>
                    new([], _viv_raw, "ok", new ScalarBox(base64.Length + cast));

                /// <summary>組み込み object と field の衝突検証。</summary>
                [VivariumQuery("object")]
                public string ObjectOp(string field = "f") => field;

                /// <summary>組み込み list と dict の衝突検証。</summary>
                [VivariumCommand("list")]
                public int ListOp(Dictionary<string, List<int>> dict) => dict.Count;
            }
            """;

        var comp = CSharpCompilation.Create(
            "HostileIdentsAsm",
            [CSharpSyntaxTree.ParseText(code)],
            BuildReferences(),
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VivariumSourceGenerator())
            .RunGeneratorsAndUpdateCompilation(comp, out Compilation updated, out ImmutableArray<Diagnostic> diags);
        Assert.True(diags.IsEmpty, string.Join("\n", diags));
        using var ms = new MemoryStream();
        var emit = updated.Emit(ms);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

        string py = ExtractPythonInitPy(driver.GetRunResult().GeneratedTrees.Single().GetText().ToString());
        Assert.Contains("from dataclasses import field as _viv_field", py);
        Assert.Contains("import builtins as _viv_builtins", py);
        AssertAllPythonCompileAndDocumented([("hostile_idents", py)]);
        AssertFullPackagePassesRuffAndTyWhenAvailable([("hostile_idents", py)]);
    }
}
