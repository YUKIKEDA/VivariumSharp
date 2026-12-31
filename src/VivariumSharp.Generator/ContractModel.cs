using System.Text;

namespace VivariumSharp.Generator;

internal enum ModelTypeKind
{
    Bool,
    SByte,
    Byte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Half,
    Float,
    Double,
    Decimal,
    String,
    Bytes,
    Guid,
    DateTimeOffset,
    TimeSpan,
    BlobRef,
    TensorRef,
    List,
    Map,
    Enum,
    Object,
    Union,
}

internal enum ListStorageKind
{
    Array,
    List,
    IReadOnlyList,
}

internal enum MapStorageKind
{
    Dictionary,
    IReadOnlyDictionary,
}

internal enum BytesStorageKind
{
    Array,
    ReadOnlyMemory,
}

internal enum ReturnShape
{
    Void,
    SyncValue,
    TaskVoid,
    TaskValue,
    ValueTaskVoid,
    ValueTaskValue,
}

internal enum SpecialParamKind
{
    None,
    Context,
    CancellationToken,
    Progress,
}

internal sealed class TypeRefModel
{
    public required ModelTypeKind Kind { get; init; }
    public required string CsFullName { get; init; }
    public bool IsNullable { get; init; }
    public bool IsValueType { get; init; }
    public string NamedTypeId { get; init; } = string.Empty;
    public TypeRefModel? ElementType { get; init; }
    public TypeRefModel? ValueType { get; init; }
    public ListStorageKind ListStorage { get; init; }
    public MapStorageKind MapStorage { get; init; }
    public BytesStorageKind BytesStorage { get; init; }
}

internal sealed class EnumMemberModel
{
    public required string CsName { get; init; }
    public required string WireName { get; init; }
    public required string PyName { get; init; }
    public object? ConstantValue { get; init; }
}

internal sealed class EnumDefModel
{
    public required string Id { get; init; }
    public required string CsFullName { get; init; }
    public required string ShortName { get; init; }
    public string Summary { get; init; } = string.Empty;
    public List<EnumMemberModel> Members { get; } = [];
}

internal sealed class PropertyDefModel
{
    public required string CsName { get; init; }
    public required string WireName { get; init; }
    public required string PyName { get; init; }
    public required TypeRefModel Type { get; init; }
    public bool HasDefault { get; init; }
    public string? CsDefaultLiteral { get; init; }
    public string? PyDefaultLiteral { get; init; }
    public bool IsRequired { get; init; }
    public bool FromConstructor { get; init; }
    public int ConstructorOrder { get; init; }
    public string Summary { get; init; } = string.Empty;
}

internal sealed class ObjectDefModel
{
    public required string Id { get; init; }
    public required string CsFullName { get; init; }
    public required string ShortName { get; init; }
    public bool UsePositionalCtor { get; init; }
    public bool IsValueType { get; init; }
    public string Summary { get; init; } = string.Empty;
    public List<PropertyDefModel> Properties { get; } = [];
}

internal sealed class UnionVariantModel
{
    public required string TagName { get; init; }
    public required string CsFullName { get; init; }
    public required string ShortName { get; init; }
    public required string PyClassName { get; init; }
    public required ObjectDefModel ObjectModel { get; init; }
}

internal sealed class UnionDefModel
{
    public required string Id { get; init; }
    public required string CsFullName { get; init; }
    public required string ShortName { get; init; }
    public string DiscriminatorProperty { get; init; } = "kind";
    public string Summary { get; init; } = string.Empty;
    public List<UnionVariantModel> Variants { get; } = [];
}

internal sealed class ParamModel
{
    public required string CsName { get; init; }
    public required string WireName { get; init; }
    public required string PyName { get; init; }
    public required SpecialParamKind SpecialKind { get; init; }
    public TypeRefModel? Type { get; init; }
    public bool HasDefault { get; init; }
    public string? CsDefaultLiteral { get; init; }
    public string? PyDefaultLiteral { get; init; }
    public string Summary { get; init; } = string.Empty;
}

internal sealed class MethodModel
{
    public required string WireName { get; init; }
    public required string Namespace { get; init; }
    public required string Name { get; init; }
    public required bool IsQuery { get; init; }
    public required string CsMethodName { get; init; }
    public required ReturnShape ReturnShape { get; init; }
    public TypeRefModel? ReturnType { get; init; }
    public string? ThrowsTypeId { get; init; }
    public string? ThrowsCsFullName { get; init; }
    public string? ThrowsPyErrorClass { get; init; }
    public string Summary { get; init; } = string.Empty;
    public List<ParamModel> Parameters { get; } = [];
}

internal sealed class EventModel
{
    public required string Topic { get; init; }
    public required string Namespace { get; init; }
    public required string Name { get; init; }
    public required string CsPascalName { get; init; }
    public required string PyConstName { get; init; }
    public required TypeRefModel PayloadType { get; init; }
    public string Summary { get; init; } = string.Empty;
}

internal sealed class ContractModel
{
    public string Namespace { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string Accessibility { get; set; } = "public";
    public string PackageName { get; set; } = string.Empty;
    public string EnvPrefix { get; set; } = string.Empty;
    public string AppFolder { get; set; } = string.Empty;
    public List<EventModel> Events { get; } = [];
    public List<MethodModel> Methods { get; } = [];
    public List<EnumDefModel> Enums { get; } = [];
    public List<ObjectDefModel> Objects { get; } = [];
    public List<UnionDefModel> Unions { get; } = [];

    public string Fingerprint { get; set; } = string.Empty;
}

internal sealed class EquatableContractResult : IEquatable<EquatableContractResult>
{
    public EquatableContractResult(ContractModel? model, EquatableArray<DiagnosticInfo> diagnostics)
    {
        Model = model;
        Diagnostics = diagnostics;
    }

    public ContractModel? Model { get; }
    public EquatableArray<DiagnosticInfo> Diagnostics { get; }

    public bool Equals(EquatableContractResult? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return string.Equals(Model?.Fingerprint, other.Model?.Fingerprint, StringComparison.Ordinal)
            && Diagnostics.Equals(other.Diagnostics);
    }

    public override bool Equals(object? obj) => obj is EquatableContractResult r && Equals(r);

    public override int GetHashCode()
    {
        unchecked
        {
            return ((Model?.Fingerprint?.GetHashCode() ?? 0) * 397) ^ Diagnostics.GetHashCode();
        }
    }
}

internal static class NamingHelpers
{
    private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class",
        "continue", "def", "del", "elif", "else", "except", "finally", "for", "from", "global",
        "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return",
        "try", "while", "with", "yield", "match", "case", "type",
    };

    public static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length + 8);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c is '-' or '.' or ' ')
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
                continue;
            }
            if (char.IsUpper(c))
            {
                if (i > 0 && sb.Length > 0 && sb[sb.Length - 1] != '_')
                {
                    char prev = input[i - 1];
                    bool nextLower = i + 1 < input.Length && char.IsLower(input[i + 1]);
                    if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextLower))
                    {
                        sb.Append('_');
                    }
                }
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    public static string ToCamelCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        if (input.Contains('_'))
        {
            string pascal = ToPascalCase(input);
            return pascal.Length == 0 ? string.Empty : char.ToLowerInvariant(pascal[0]) + pascal.Substring(1);
        }
        if (input.Length == 1) return input.ToLowerInvariant();
        if (char.IsUpper(input[0]) && char.IsUpper(input[1]))
        {
            int i = 0;
            while (i + 1 < input.Length && char.IsUpper(input[i]) && char.IsUpper(input[i + 1]))
            {
                i++;
            }
            return input.Substring(0, i).ToLowerInvariant() + input.Substring(i);
        }
        return char.ToLowerInvariant(input[0]) + input.Substring(1);
    }

    public static string ToPascalCase(string input)
    {
        var sb = new StringBuilder(input.Length);
        bool upperNext = true;
        foreach (char c in input)
        {
            if (c is '_' or '-' or '.' or ' ')
            {
                upperNext = true;
                continue;
            }
            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }
        return sb.ToString();
    }

    public static string EscapePythonIdent(string name)
    {
        string safe = string.IsNullOrEmpty(name) ? "value" : name;
        if (char.IsDigit(safe[0]))
        {
            safe = "_" + safe;
        }
        return PythonKeywords.Contains(safe) ? safe + "_" : safe;
    }

    public static string EscapeCSharpString(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static string EscapePythonString(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static bool IsValidPackageName(string name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsLower(name[0]) || name[0] == '_')) return false;
        foreach (char c in name)
        {
            if (!(char.IsLower(c) || char.IsDigit(c) || c == '_')) return false;
        }
        return true;
    }

    public static bool IsValidEnvPrefix(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (char c in name)
        {
            if (!(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')) return false;
        }
        return true;
    }

    public static bool IsValidAppFolder(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return false;
        return name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']) < 0;
    }
}
