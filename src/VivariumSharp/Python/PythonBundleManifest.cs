using System.Runtime.InteropServices;

namespace VivariumSharp.Python;

/// <summary>サポートする CPython 配布アーカイブ種別。</summary>
internal enum PythonDistributionKind
{
    /// <summary>Windows 専用の軽量 embeddable 配布。</summary>
    Embed,
    /// <summary>pip を含む python-build-standalone 配布。</summary>
    Standalone,
}

/// <summary>サポートするアーカイブコンテナ形式。</summary>
internal enum PythonArchiveFormat
{
    /// <summary>ZIP アーカイブ。</summary>
    Zip,
    /// <summary>gzip 圧縮 tar アーカイブ。</summary>
    TarGz,
}

/// <summary>
/// 内蔵マニフェストにピン留めされた CPython 配布エントリ。
/// </summary>
internal sealed record PythonManifestEntry(
    string Version,
    PythonDistributionKind Distribution,
    string Rid,
    string Url,
    string Sha256,
    PythonArchiveFormat Format,
    string FileName);

/// <summary>
/// CPython 3.14.11 および 3.15.3 の内蔵配布マニフェストとプラットフォーム解決ロジックを提供します。
/// </summary>
internal static class PythonBundleManifest
{
    /// <summary>既定の CPython バージョン。</summary>
    public const string DefaultVersion = "3.14.11";
    /// <summary>マニフェスト内の最新 CPython バージョン。</summary>
    public const string LatestVersion = "3.15.3";

    /// <summary>ピン留め済み配布エントリ一覧。</summary>
    public static readonly PythonManifestEntry[] AllEntries =
    [
        // CPython 3.14.11
        new("3.14.11", PythonDistributionKind.Embed, "win-x64",
            "https://www.python.org/ftp/python/3.14.11/python-3.14.11-embed-amd64.zip",
            "52b9775fe08eb7344068fb2ea161482cd78fdccbbe921603271cd60aaaec5964",
            PythonArchiveFormat.Zip, "python-3.14.11-embed-amd64.zip"),
        new("3.14.11", PythonDistributionKind.Embed, "win-arm64",
            "https://www.python.org/ftp/python/3.14.11/python-3.14.11-embed-arm64.zip",
            "e3468b4af2bec7dd6390a271f347213b1a18658b0bf33a9d2b73554a2fba536e",
            PythonArchiveFormat.Zip, "python-3.14.11-embed-arm64.zip"),
        new("3.14.11", PythonDistributionKind.Standalone, "win-x64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-x86_64-pc-windows-msvc-install_only_stripped.tar.gz",
            "2f672c11688b2da2978d8cdad544ae6b8260e015a913f0890b57855da0d7a69d",
            PythonArchiveFormat.TarGz, "cpython-3.14.11+20261215-x86_64-pc-windows-msvc-install_only_stripped.tar.gz"),
        new("3.14.11", PythonDistributionKind.Standalone, "win-arm64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-aarch64-pc-windows-msvc-install_only_stripped.tar.gz",
            "4293429d2be4d04c44dfa43310d4e58a96a4c15e57209285837b92fdf5bc04a6",
            PythonArchiveFormat.TarGz, "cpython-3.14.11+20261215-aarch64-pc-windows-msvc-install_only_stripped.tar.gz"),
        new("3.14.11", PythonDistributionKind.Standalone, "linux-x64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz",
            "af8720bd1e0d71d84f3da6cbf0d8ac93fc1bc381e868f173c880a3f134bd0b19",
            PythonArchiveFormat.TarGz, "cpython-3.14.11+20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz"),
        new("3.14.11", PythonDistributionKind.Standalone, "linux-arm64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-aarch64-unknown-linux-gnu-install_only_stripped.tar.gz",
            "0d5e1d3b73331d78d11d2d8653f20fb6efb1ac2fac62845cd7fdd87dc2da2758",
            PythonArchiveFormat.TarGz, "cpython-3.14.11+20261215-aarch64-unknown-linux-gnu-install_only_stripped.tar.gz"),
        new("3.14.11", PythonDistributionKind.Standalone, "osx-x64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-x86_64-apple-darwin-install_only_stripped.tar.gz",
            "9e108fdb39f20ebcd1e618c3ece8d34e9b98731429e5f81729c867e94604b191",
            PythonArchiveFormat.TarGz, "cpython-3.14.11+20261215-x86_64-apple-darwin-install_only_stripped.tar.gz"),
        new("3.14.11", PythonDistributionKind.Standalone, "osx-arm64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.14.11%2B20261215-aarch64-apple-darwin-install_only_stripped.tar.gz",
            "31560ea435133f1f81691492e56a84471e618ce242a835eb87e24c79c57c993c",
            PythonArchiveFormat.TarGz, "cpython-3.14.11+20261215-aarch64-apple-darwin-install_only_stripped.tar.gz"),

        // CPython 3.15.3
        new("3.15.3", PythonDistributionKind.Embed, "win-x64",
            "https://www.python.org/ftp/python/3.15.3/python-3.15.3-embed-amd64.zip",
            "7a81e95e5d28752c0a22b3eb6511738ce22749c78d58785bcd41678477b1be50",
            PythonArchiveFormat.Zip, "python-3.15.3-embed-amd64.zip"),
        new("3.15.3", PythonDistributionKind.Embed, "win-arm64",
            "https://www.python.org/ftp/python/3.15.3/python-3.15.3-embed-arm64.zip",
            "6f31ac98574250e30522ca0e09fce5b1489ac89857b84091c0ec7955afee87d2",
            PythonArchiveFormat.Zip, "python-3.15.3-embed-arm64.zip"),
        new("3.15.3", PythonDistributionKind.Standalone, "win-x64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.15.3%2B20261215-x86_64-pc-windows-msvc-install_only_stripped.tar.gz",
            "54093039080d089b12c3f769ce81cbe7f5b1508de1b228acd9f336d5d41d01ae",
            PythonArchiveFormat.TarGz, "cpython-3.15.3+20261215-x86_64-pc-windows-msvc-install_only_stripped.tar.gz"),
        new("3.15.3", PythonDistributionKind.Standalone, "win-arm64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.15.3%2B20261215-aarch64-pc-windows-msvc-install_only_stripped.tar.gz",
            "a42d463c7183f29fcdcacae8ffec343afd54d2479e0e756e60dae9b54e223254",
            PythonArchiveFormat.TarGz, "cpython-3.15.3+20261215-aarch64-pc-windows-msvc-install_only_stripped.tar.gz"),
        new("3.15.3", PythonDistributionKind.Standalone, "linux-x64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.15.3%2B20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz",
            "8b24d2ebd7326059c68fabc9101526523421fc54b3a56e89e77b113111677da5",
            PythonArchiveFormat.TarGz, "cpython-3.15.3+20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz"),
        new("3.15.3", PythonDistributionKind.Standalone, "linux-arm64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.15.3%2B20261215-aarch64-unknown-linux-gnu-install_only_stripped.tar.gz",
            "f3cc37a6c2bc9e6e7b1dbae6c4b831a9c40721e06030b8421d0dc1669057e46d",
            PythonArchiveFormat.TarGz, "cpython-3.15.3+20261215-aarch64-unknown-linux-gnu-install_only_stripped.tar.gz"),
        new("3.15.3", PythonDistributionKind.Standalone, "osx-x64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.15.3%2B20261215-x86_64-apple-darwin-install_only_stripped.tar.gz",
            "db6b7cd50c3ef04829f2d188d1ca78c4c3a5779f3dc9818229d83d08686ad198",
            PythonArchiveFormat.TarGz, "cpython-3.15.3+20261215-x86_64-apple-darwin-install_only_stripped.tar.gz"),
        new("3.15.3", PythonDistributionKind.Standalone, "osx-arm64",
            "https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.15.3%2B20261215-aarch64-apple-darwin-install_only_stripped.tar.gz",
            "84b278fa787bc1df60ca98b94e717170ac663718e63e0babaa5777d152578646",
            PythonArchiveFormat.TarGz, "cpython-3.15.3+20261215-aarch64-apple-darwin-install_only_stripped.tar.gz"),
    ];

    /// <summary>拡張子からアーカイブ形式を推定します。</summary>
    public static PythonArchiveFormat InferFormat(string path)
    {
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return PythonArchiveFormat.Zip;
        }
        if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return PythonArchiveFormat.TarGz;
        }
        throw new VivariumException(
            $"アーカイブ形式を判別できません: '{path}'（.zip, .tar.gz, .tgz のいずれかを指定してください）。");
    }

    /// <summary>実行中の OS と CPU アーキテクチャから RID を判定します。</summary>
    public static string DetectHostRid()
    {
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? "linux"
            : throw new VivariumException($"未対応の OS です: {RuntimeInformation.OSDescription}");
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var other => throw new VivariumException($"未対応の CPU アーキテクチャです: {other}"),
        };
        return $"{os}-{arch}";
    }

    /// <summary>指定 RID を正規化します。未指定時はホスト RID を返します。</summary>
    public static string NormalizeRid(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return DetectHostRid();
        }
        return requested.Trim().ToLowerInvariant() switch
        {
            "win10-x64" or "win-x64" => "win-x64",
            "win10-arm64" or "win-arm64" => "win-arm64",
            "linux-x64" => "linux-x64",
            "linux-arm64" => "linux-arm64",
            "osx-x64" => "osx-x64",
            "osx-arm64" => "osx-arm64",
            var other => throw new VivariumException($"未対応のターゲット RID です: '{other}'。"),
        };
    }

    /// <summary>指定 RID が Windows 向けかどうか判定します。</summary>
    public static bool IsWindowsRid(string rid) => rid.StartsWith("win-", StringComparison.Ordinal);

    /// <summary>短縮エイリアス（<c>"3.14"</c>, <c>"3.15"</c>）を厳密バージョンへ解決します。</summary>
    public static string ResolveVersion(string? requested) => requested?.Trim() switch
    {
        null or "" => DefaultVersion,
        "3.14" => DefaultVersion,
        "3.15" => LatestVersion,
        var other => other,
    };

    /// <summary>対象 RID とパッケージ要件に応じた配布種別を決定します。</summary>
    public static PythonDistributionKind ResolveDistribution(string? requested, string rid, bool hasPackages)
    {
        bool isWin = IsWindowsRid(rid);
        if (string.IsNullOrWhiteSpace(requested))
        {
            return hasPackages || !isWin ? PythonDistributionKind.Standalone : PythonDistributionKind.Embed;
        }
        PythonDistributionKind dist = requested.Trim().ToLowerInvariant() switch
        {
            "embed" => PythonDistributionKind.Embed,
            "standalone" => PythonDistributionKind.Standalone,
            var other => throw new VivariumException($"未対応の distribution です: '{other}'（'embed' または 'standalone'）。"),
        };
        if (dist == PythonDistributionKind.Embed && !isWin)
        {
            throw new VivariumException($"distribution 'embed' は Windows 専用です（指定 RID: '{rid}'）。");
        }
        if (dist == PythonDistributionKind.Embed && hasPackages)
        {
            throw new VivariumException("distribution 'embed' には pip が含まれないため、追加パッケージ導入時は 'standalone' を指定してください。");
        }
        return dist;
    }

    /// <summary>配布種別列挙値を正規の小文字名へ変換します。</summary>
    public static string DistributionName(PythonDistributionKind kind) =>
        kind == PythonDistributionKind.Embed ? "embed" : "standalone";

    /// <summary>条件に一致する内蔵マニフェストエントリを検索します。</summary>
    public static PythonManifestEntry FindEntry(string version, PythonDistributionKind distribution, string rid) =>
        AllEntries.FirstOrDefault(e => e.Version == version && e.Distribution == distribution && e.Rid == rid)
        ?? throw new VivariumException(
            $"CPython '{version}' ({DistributionName(distribution)}, {rid}) の内蔵マニフェストが見つかりません。ArchivePath または ArchiveUrl を指定してください。");
}
