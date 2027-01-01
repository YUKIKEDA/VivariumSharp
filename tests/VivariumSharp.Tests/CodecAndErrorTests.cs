using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization;
using Xunit;

namespace VivariumSharp.Tests;

/// <summary>列挙メンバー名カスタマイズテスト用 enum。</summary>
public enum CustomMode
{
    /// <summary>高速モード。</summary>
    [JsonStringEnumMemberName("fast_lane")]
    Fast,
    /// <summary>厳密モード。</summary>
    Strict,
}

/// <summary>空バリアントを含む判別共用体テスト型。</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EmptyError), "empty")]
[JsonDerivedType(typeof(DetailError), "detail")]
public abstract record ComplexUnion
{
    /// <summary>外部派生を禁止する非公開コンストラクタ。</summary>
    private ComplexUnion() { }
    /// <summary>フィールドを持たないバリアント。</summary>
    public sealed record EmptyError() : ComplexUnion;
    /// <summary>複数フィールドを持つバリアント。</summary>
    public sealed record DetailError(int Code, string Reason) : ComplexUnion;
}

/// <summary>全サポート型を網羅する DTO。</summary>
public sealed record RichPayload(
    bool Flag,
    sbyte I8,
    byte U8,
    short I16,
    ushort U16,
    int I32,
    uint U32,
    long I64,
    ulong U64,
    Half F16,
    float F32,
    double F64,
    decimal Dec,
    string Text,
    byte[] RawBytes,
    ReadOnlyMemory<byte> MemBytes,
    Guid Id,
    DateTimeOffset Timestamp,
    TimeSpan Duration,
    CustomMode Mode,
    ComplexUnion Detail,
    IReadOnlyList<int?> NullableNums,
    IReadOnlyDictionary<string, byte[]> ByteMap,
    [property: JsonPropertyName("custom_tag")] string Tag = "default_tag");

/// <summary>Codec と型変換エッジケース検証用契約。</summary>
[VivariumContract("codec_test")]
public sealed partial class CodecTestContract
{
    /// <summary>リッチペイロードをそのまま返却します。</summary>
    [VivariumQuery("codec.echo")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public RichPayload Echo(RichPayload payload) => payload;

    /// <summary>既定値付きパラメータを検証します。</summary>
    [VivariumQuery("codec.defaults")]
    [SuppressMessage("Performance", "CA1822", Justification = "VivariumSharp RPC ハンドラはインスタンスメソッドである必要があります。")]
    public string Defaults(string name, CustomMode mode = CustomMode.Strict, int count = 7) =>
        $"{name}:{mode}:{count}";
}

/// <summary>
/// 生成されたゼロリフレクション JSON コーデックの境界値と異常系を検証します。
/// </summary>
public sealed class CodecAndErrorTests
{
    /// <summary>64-bit 整数精度・Base64・日時・判別共用体・既定値の往復を検証します。</summary>
    [Fact]
    public async Task RichPayload_RoundTripsWithFullPrecisionAndBase64()
    {
        var contract = new CodecTestContract();
        using var host = contract.CreateHost();
        var ctx = new VivariumRequestContext(host, 1, 0, 0, CancellationToken.None);

        // 生成ディスパッチャを直接呼び出してワイヤ JSON 往復の境界精度を検証します。
        var method = typeof(CodecTestContract)
            .GetMethod("__Dispatch_CodecEcho", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        string json = """
            {
              "payload": {
                "flag": true,
                "i8": -128,
                "u8": 255,
                "i16": -32768,
                "u16": 65535,
                "i32": -2147483648,
                "u32": 4294967295,
                "i64": 9223372036854775807,
                "u64": 18446744073709551615,
                "f16": 1.5,
                "f32": 3.25,
                "f64": 6.125,
                "dec": 12345.6789,
                "text": "日本語テスト",
                "rawBytes": "AQIDBA==",
                "memBytes": "BQYH",
                "id": "11111111-2222-3333-4444-555555555555",
                "timestamp": "2026-12-31T08:00:00.0000000+00:00",
                "duration": 12.5,
                "mode": "fast_lane",
                "detail": { "kind": "empty" },
                "nullableNums": [1, null, 3],
                "byteMap": { "k": "CAk=" }
              }
            }
            """;

        byte[] result = await (Task<byte[]>)method.Invoke(contract, [ctx, new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(json))])!;
        string outStr = Encoding.UTF8.GetString(result);
        Assert.Contains("9223372036854775807", outStr);
        Assert.Contains("18446744073709551615", outStr);
        Assert.Contains("\"custom_tag\":\"default_tag\"", outStr);
        Assert.Contains("\"mode\":\"fast_lane\"", outStr);
        Assert.Contains("\"kind\":\"empty\"", outStr);
        Assert.Contains("AQIDBA==", outStr);
        Assert.Contains("BQYH", outStr);
        Assert.Contains("CAk=", outStr);
    }

    /// <summary>非オブジェクト params・必須欠落・型不一致が -32602 を返すことを検証します。</summary>
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"payload\":\"not_an_object\"}")]
    public async Task InvalidParams_ReturnMinus32602(string rawJson)
    {
        var contract = new CodecTestContract();
        using var host = contract.CreateHost();
        var ctx = new VivariumRequestContext(host, 1, 0, 0, CancellationToken.None);
        // 生成ディスパッチャ経由でパラメータ検証失敗が InvalidParams に変換されることを確認します。
        var method = typeof(CodecTestContract)
            .GetMethod("__Dispatch_CodecEcho", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        VivariumRpcException ex = await Assert.ThrowsAsync<VivariumRpcException>(
            () => (Task<byte[]>)method.Invoke(contract, [ctx, new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(rawJson))])!);
        Assert.Equal(VivariumErrorCodes.InvalidParams, ex.RpcCode);
    }

    /// <summary>不正 JSON フレームのトップレベル id 抽出デリゲート。</summary>
    private delegate byte[] RescueIdDelegate(ReadOnlySpan<byte> utf8Frame);

    /// <summary>不正 JSON フレーム（NaN 等）でもトップレベル id が救出され null にならないことを検証します。</summary>
    [Fact]
    public void TryExtractRawJsonId_RescuesIntegerAndStringIdsFromMalformedJson()
    {
        var mi = typeof(VivariumHost).GetMethod(
            "TryExtractRawJsonId",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var rescueFn = mi.CreateDelegate<RescueIdDelegate>();

        string Rescue(string raw)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            byte[] res = rescueFn(bytes);
            return Encoding.UTF8.GetString(res);
        }

        Assert.Equal("77", Rescue("{\"jsonrpc\":\"2.0\",\"id\":77,\"method\":\"ping\",\"params\":{\"x\":NaN}}"));
        Assert.Equal("\"abc-1\"", Rescue("{\"jsonrpc\":\"2.0\",\"id\":\"abc-1\",\"params\":{\"x\":Infinity}}"));
        Assert.Equal("null", Rescue("{\"jsonrpc\":\"2.0\",\"method\":\"ping\",\"params\":{\"nested\":{\"id\":99},\"x\":NaN}}"));
        Assert.Equal("null", Rescue("{not-json"));
    }

    /// <summary>decimal の 28 桁精度が 10 進文字列経由で欠落せず往復することを検証します。</summary>
    [Fact]
    public async Task Decimal_RoundTripsWithoutPrecisionLoss()
    {
        var contract = new CodecTestContract();
        using var host = contract.CreateHost();
        var ctx = new VivariumRequestContext(host, 1, 0, 0, CancellationToken.None);
        var method = typeof(CodecTestContract)
            .GetMethod("__Dispatch_CodecEcho", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        const string exactDec = "12345678901234567890.12345678";
        string json = $$"""
            {
              "payload": {
                "flag": true,
                "i8": 0, "u8": 0, "i16": 0, "u16": 0, "i32": 0, "u32": 0, "i64": 0, "u64": 0,
                "f16": 1.0, "f32": 1.0, "f64": 1.0,
                "dec": "{{exactDec}}",
                "text": "ok", "rawBytes": "", "memBytes": "",
                "id": "11111111-2222-3333-4444-555555555555",
                "timestamp": "2026-12-31T08:00:00.0000000+00:00",
                "duration": 1.0,
                "mode": "strict",
                "detail": { "kind": "empty" },
                "nullableNums": [],
                "byteMap": {}
              }
            }
            """;
        byte[] result = await (Task<byte[]>)method.Invoke(contract, [ctx, new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(json))])!;
        string outStr = Encoding.UTF8.GetString(result);
        Assert.Contains($"\"dec\":\"{exactDec}\"", outStr);
    }

    /// <summary>SessionDiscovery が相対セグメント（. / ..）を無害化し、PosixDirectorySecurity が脱出を拒否することを検証します。</summary>
    [Fact]
    public void SessionDiscovery_SanitizesDotSegments_And_PosixDirectorySecurityRejectsTraversal()
    {
        Assert.Equal("_", VivariumSharp.Transport.SessionDiscovery.SanitizeSegment("."));
        Assert.Equal("__", VivariumSharp.Transport.SessionDiscovery.SanitizeSegment(".."));
        Assert.Equal("___", VivariumSharp.Transport.SessionDiscovery.SanitizeSegment("..."));
        Assert.Equal("my_app.1", VivariumSharp.Transport.SessionDiscovery.SanitizeSegment("my/app.1"));

        string root = Path.Combine(Path.GetTempPath(), $"viv_trav_{Guid.NewGuid():N}");
        try
        {
            Assert.Throws<VivariumException>(() => VivariumSharp.Transport.PosixDirectorySecurity.EnsurePrivateSubtree(root, "sessions", ".."));
            Assert.Throws<VivariumException>(() => VivariumSharp.Transport.PosixDirectorySecurity.EnsurePrivateSubtree(root, "sessions", "."));
            Assert.Throws<VivariumException>(() => VivariumSharp.Transport.PosixDirectorySecurity.EnsurePrivateSubtree(root, "a/b"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>LspFrameStream が重複 Content-Length ヘッダーを拒否することを検証します。</summary>
    [Fact]
    public async Task LspFrameStream_RejectsDuplicateContentLengthHeader()
    {
        byte[] raw = Encoding.ASCII.GetBytes("Content-Length: 2\r\nContent-Length: 2\r\n\r\n{}");
        await using var ms = new MemoryStream(raw);
        await using var frameStream = new VivariumSharp.Transport.LspFrameStream(ms, 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => frameStream.ReadFrameAsync(CancellationToken.None).AsTask());
    }

    /// <summary>VivariumHost コンストラクタが重複登録された契約メソッドを拒否することを検証します。</summary>
    [Fact]
    public void VivariumHost_RejectsDuplicateMethodDescriptors()
    {
        VivariumMethodDescriptor dup = new("dup.op", true, (_, _) => Task.FromResult("null"u8.ToArray()));
        var desc = new VivariumContractDescriptor("dup_pkg", "DUP", "Dup", [dup, dup]);
        Assert.Throws<ArgumentException>(() => new VivariumHost(desc));
    }

    /// <summary>非有限 decimal 文字列（NaN / Infinity）が FormatException ではなく InvalidParams (-32602) になることを検証します。</summary>
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("not-a-decimal")]
    public async Task NonFiniteDecimalString_ReturnsInvalidParams(string badDecimal)
    {
        var contract = new CodecTestContract();
        using var host = contract.CreateHost();
        var ctx = new VivariumRequestContext(host, 1, 0, 0, CancellationToken.None);
        var method = typeof(CodecTestContract)
            .GetMethod("__Dispatch_CodecEcho", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        string json = $$"""
            {
              "payload": {
                "flag": true,
                "i8": 0, "u8": 0, "i16": 0, "u16": 0, "i32": 0, "u32": 0, "i64": 0, "u64": 0,
                "f16": 1.0, "f32": 1.0, "f64": 1.0,
                "dec": "{{badDecimal}}",
                "text": "ok", "rawBytes": "", "memBytes": "",
                "id": "11111111-2222-3333-4444-555555555555",
                "timestamp": "2026-12-31T08:00:00.0000000+00:00",
                "duration": 1.0,
                "mode": "strict",
                "detail": { "kind": "empty" },
                "nullableNums": [],
                "byteMap": {}
              }
            }
            """;
        VivariumRpcException ex = await Assert.ThrowsAsync<VivariumRpcException>(
            () => (Task<byte[]>)method.Invoke(contract, [ctx, new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(json))])!);
        Assert.Equal(VivariumErrorCodes.InvalidParams, ex.RpcCode);
    }
}
