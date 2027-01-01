using System.Reflection;
using System.Text;

namespace VivariumSharp;

/// <summary>
/// 生成 Python ゲスト SDK（<c>ExportPythonSdk</c>）に同梱される外部依存ゼロの Python 3.11+ ランタイムテンプレートを提供します。
/// 実ソースは <c>src/VivariumSharp/Python/vivarium_guest_runtime/</c> に配置され、埋め込みリソースとして同梱されます。
/// </summary>
public static class VivariumGuestRuntimeTemplates
{
    /// <summary>埋め込みリソースの読み込み元アセンブリ。</summary>
    private static readonly Assembly ResourceAssembly = typeof(VivariumGuestRuntimeTemplates).Assembly;

    /// <summary>
    /// <c>_errors.py</c> のソースコードを取得します。
    /// </summary>
    public static string ErrorsPy { get; } = LoadEmbeddedUtf8("VivariumSharp.Python._errors.py");

    /// <summary>
    /// <c>_shm.py</c> のソースコードを取得します。
    /// </summary>
    public static string ShmPy { get; } = LoadEmbeddedUtf8("VivariumSharp.Python._shm.py");

    /// <summary>
    /// <c>_runtime.py</c> のソースコードを取得します。
    /// </summary>
    public static string RuntimePy { get; } = LoadEmbeddedUtf8("VivariumSharp.Python._runtime.py");

    /// <summary>指定された埋め込み Python ソースを UTF-8 / LF 正規化で読み込みます。</summary>
    /// <param name="logicalName">アセンブリに埋め込まれた論理リソース名。</param>
    /// <returns>改行コードを LF に統一した Python ソース文字列。</returns>
    private static string LoadEmbeddedUtf8(string logicalName)
    {
        // リフレクションを使わず静的マニフェストストリームから読むため NativeAOT / トリムに安全です。
        using Stream? stream = ResourceAssembly.GetManifestResourceStream(logicalName);
        if (stream is null)
        {
            throw new InvalidOperationException($"埋め込み Python ランタイムリソース '{logicalName}' が見つかりませんでした。");
        }
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
