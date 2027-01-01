using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace VivariumSharp.Generator;

/// <summary>
/// <c>[VivariumContract]</c> クラスを解析し、リフレクションゼロの C# コードと Python ゲスト SDK を同時生成する Roslyn 増分ジェネレーターです。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class VivariumSourceGenerator : IIncrementalGenerator
{
    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<EquatableContractResult> contracts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ContractExtractor.ContractAttr,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) =>
                {
                    if (ctx.TargetSymbol is not INamedTypeSymbol symbol)
                    {
                        return new EquatableContractResult(null, default);
                    }
                    var extractor = new ContractExtractor(ctx.SemanticModel.Compilation);
                    return extractor.Extract(symbol, ctx.TargetNode);
                });

        context.RegisterSourceOutput(contracts, static (spc, result) =>
        {
            foreach (DiagnosticInfo diag in result.Diagnostics)
            {
                spc.ReportDiagnostic(diag.ToDiagnostic());
            }
            if (result.Model is null)
            {
                return;
            }
            // エラー診断がある場合は不完全なコード生成を避けます。
            if (result.Diagnostics.AsSpan().Length > 0 && HasError(result.Diagnostics))
            {
                return;
            }

            string pythonInitPy = PythonSdkEmitter.EmitInitPy(result.Model);
            string csSource = CSharpContractEmitter.Emit(result.Model, pythonInitPy);
            string hintName = string.IsNullOrEmpty(result.Model.Namespace)
                ? $"{result.Model.TypeName}.Vivarium.g.cs"
                : $"{result.Model.Namespace}.{result.Model.TypeName}.Vivarium.g.cs";
            spc.AddSource(hintName, csSource);
        });
    }

    /// <summary>診断一覧に Error 重大度の診断が含まれるか判定します。</summary>
    private static bool HasError(EquatableArray<DiagnosticInfo> diags)
    {
        // エラー診断がある契約のコード生成を抑止し、壊れた partial 実装を出さないようにします。
        foreach (DiagnosticInfo d in diags.AsSpan())
        {
            if (d.Descriptor.DefaultSeverity == DiagnosticSeverity.Error)
            {
                return true;
            }
        }
        return false;
    }
}
