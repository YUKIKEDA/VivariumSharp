// netstandard2.0 向け C# モダン構文ポリフィル
namespace System.Runtime.CompilerServices
{
    /// <summary><see langword="init"/> アクセサ用のコンパイラポリフィル。</summary>
    internal static class IsExternalInit
    {
    }

    /// <summary><see langword="required"/> メンバー用のコンパイラポリフィル。</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
    internal sealed class RequiredMemberAttribute : Attribute
    {
    }

    /// <summary>言語機能要件を示すコンパイラポリフィル属性。</summary>
    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    internal sealed class CompilerFeatureRequiredAttribute : Attribute
    {
        /// <summary>機能名を指定して初期化します。</summary>
        public CompilerFeatureRequiredAttribute(string featureName)
        {
            FeatureName = featureName;
        }

        /// <summary>必須言語機能名を取得します。</summary>
        public string FeatureName { get; }

        /// <summary>機能が任意かどうかを取得または設定します。</summary>
        public bool IsOptional { get; init; }

        /// <summary>ref 構造体機能識別子。</summary>
        public const string RefStructs = nameof(RefStructs);

        /// <summary>required メンバー機能識別子。</summary>
        public const string RequiredMembers = nameof(RequiredMembers);
    }
}

namespace System.Diagnostics.CodeAnalysis
{
    /// <summary>全必須メンバー初期化済みコンストラクタを示すポリフィル属性。</summary>
    [AttributeUsage(AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    internal sealed class SetsRequiredMembersAttribute : Attribute
    {
    }
}
