using System.Globalization;
using System.Text;
using System.Text.Json;

namespace VivariumSharp.Transport;

/// <summary>
/// JSON-RPC 2.0 ワイヤフレームのゼロコピー解析・エラー救出・フレーム生成を行う内部コーデックです。
/// </summary>
internal static class JsonRpcWireCodec
{
    /// <summary>JSON <c>null</c> の事前エンコード済み UTF-8 バイト列。</summary>
    public static readonly byte[] NullJsonBytes = "null"u8.ToArray();

    /// <summary>空 JSON オブジェクト <c>{}</c> の事前エンコード済み UTF-8 バイト列。</summary>
    public static readonly byte[] EmptyObjectJsonBytes = "{}"u8.ToArray();

    /// <summary>解析済み JSON-RPC 2.0 セッションフレームのメタデータです。</summary>
    internal readonly record struct ParsedSessionFrame(
        string Method,
        byte[]? WireIdJson,
        string? WireIdKey,
        ReadOnlyMemory<byte> ParamsJson,
        ulong? TxId);

    /// <summary>
    /// 認証済みセッションフレームをゼロコピーで解析します。
    /// </summary>
    /// <param name="frame">受信した UTF-8 JSON フレーム。</param>
    /// <param name="parsed">成功時の解析結果。</param>
    /// <param name="errorIdJson">エラー応答に付与する救出済み <c>id</c> JSON。</param>
    /// <param name="errorMessage">失敗時のエラーメッセージ。</param>
    /// <returns>解析に成功した場合 <see langword="true"/>。</returns>
    public static bool TryParseSessionFrame(
        byte[] frame,
        out ParsedSessionFrame parsed,
        out byte[] errorIdJson,
        out string errorMessage)
    {
        string method = string.Empty;
        bool sawMethod = false;
        bool sawJsonRpc = false;
        bool invalidMethod = false;
        bool invalidId = false;
        bool invalidTxId = false;
        bool invalidJsonRpc = false;
        byte[]? wireIdJson = null;
        string? wireIdKey = null;
        ReadOnlyMemory<byte> paramsJson = EmptyObjectJsonBytes;
        ulong? reqTxId = null;

        try
        {
            var reader = new Utf8JsonReader(frame);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                parsed = default;
                errorIdJson = NullJsonBytes;
                errorMessage = "JSON-RPC オブジェクトが必要です。";
                return false;
            }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new JsonException("プロパティ名が期待されます。");
                }
                if (reader.ValueTextEquals("jsonrpc"u8))
                {
                    sawJsonRpc = true;
                    if (!reader.Read()) throw new JsonException("jsonrpc 値が欠落しています。");
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals("2.0"u8))
                    {
                        invalidJsonRpc = true;
                    }
                    reader.Skip();
                }
                else if (reader.ValueTextEquals("method"u8))
                {
                    sawMethod = true;
                    if (!reader.Read()) throw new JsonException("method 値が欠落しています。");
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        method = reader.GetString() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(method))
                        {
                            invalidMethod = true;
                        }
                    }
                    else
                    {
                        invalidMethod = true;
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("id"u8))
                {
                    if (!reader.Read()) throw new JsonException("id 値が欠落しています。");
                    if (reader.TokenType == JsonTokenType.Null)
                    {
                        // 明示的な "id": null は JSON-RPC 2.0 では応答必須の Request として扱う。
                        wireIdJson = NullJsonBytes;
                        wireIdKey = "null";
                    }
                    else if (reader.TokenType is not (JsonTokenType.Number or JsonTokenType.String))
                    {
                        invalidId = true;
                        reader.Skip();
                    }
                    else
                    {
                        long idStart = reader.TokenStartIndex;
                        reader.Skip();
                        long idEnd = reader.BytesConsumed;
                        int idLen = checked((int)(idEnd - idStart));
                        wireIdJson = frame.AsSpan((int)idStart, idLen).ToArray();
                        wireIdKey = Encoding.UTF8.GetString(wireIdJson);
                    }
                }
                else if (reader.ValueTextEquals("params"u8))
                {
                    if (!reader.Read()) throw new JsonException("params 値が欠落しています。");
                    long pStart = reader.TokenStartIndex;
                    reader.Skip();
                    long pEnd = reader.BytesConsumed;
                    // params を再シリアライズせずフレーム配列のスライスとして下流ディスパッチャへ渡す。
                    paramsJson = frame.AsMemory((int)pStart, checked((int)(pEnd - pStart)));
                }
                else if (reader.ValueTextEquals("txId"u8))
                {
                    if (!reader.Read()) throw new JsonException("txId 値が欠落しています。");
                    if (reader.TokenType != JsonTokenType.Null)
                    {
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong parsedTxId))
                        {
                            invalidTxId = true;
                            reader.Skip();
                        }
                        else
                        {
                            reqTxId = parsedTxId;
                        }
                    }
                }
                else
                {
                    if (!reader.Read()) throw new JsonException("プロパティ値が欠落しています。");
                    reader.Skip();
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
            {
                throw new JsonException("JSON オブジェクトの終端が不正です。");
            }
        }
        catch (JsonException ex)
        {
            parsed = default;
            errorIdJson = wireIdJson ?? TryExtractRawJsonId(frame.AsSpan());
            errorMessage = $"JSON 解析エラー: {ex.Message}";
            return false;
        }

        // キー順序に依存せず後続の id も回収してから検証エラーを返す。
        if (invalidId)
        {
            parsed = default;
            errorIdJson = NullJsonBytes;
            errorMessage = "id は数値、文字列、または null である必要があります。";
            return false;
        }
        if (!sawJsonRpc || invalidJsonRpc)
        {
            parsed = default;
            errorIdJson = wireIdJson ?? NullJsonBytes;
            errorMessage = "jsonrpc バージョンは '2.0' である必要があります。";
            return false;
        }
        if (!sawMethod || invalidMethod || string.IsNullOrWhiteSpace(method))
        {
            parsed = default;
            errorIdJson = wireIdJson ?? NullJsonBytes;
            errorMessage = "method は空でない文字列である必要があります。";
            return false;
        }
        if (invalidTxId)
        {
            parsed = default;
            errorIdJson = wireIdJson ?? NullJsonBytes;
            errorMessage = "txId は符号なし整数である必要があります。";
            return false;
        }

        parsed = new ParsedSessionFrame(method, wireIdJson, wireIdKey, paramsJson, reqTxId);
        errorIdJson = NullJsonBytes;
        errorMessage = string.Empty;
        return true;
    }

    /// <summary>JSON-RPC 成功応答フレームの UTF-8 バイト列を生成します。</summary>
    public static byte[] BuildOkResponse(byte[] wireIdJson, ReadOnlySpan<byte> resultJson)
    {
        using var ms = new MemoryStream(resultJson.Length + wireIdJson.Length + 48);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            writer.WriteRawValue(wireIdJson, skipInputValidation: true);
            writer.WritePropertyName("result");
            writer.WriteRawValue(resultJson, skipInputValidation: true);
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>JSON-RPC エラー応答フレームの UTF-8 バイト列を生成します。</summary>
    public static byte[] BuildErrorResponse(byte[] wireIdJson, int code, string message, ReadOnlySpan<byte> dataJson = default)
    {
        using var ms = new MemoryStream(message.Length + dataJson.Length + wireIdJson.Length + 96);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            writer.WriteRawValue(wireIdJson, skipInputValidation: true);
            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            if (!dataJson.IsEmpty)
            {
                writer.WritePropertyName("data");
                writer.WriteRawValue(dataJson, skipInputValidation: true);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>イベントブロードキャスト通知フレームを生成します。</summary>
    public static byte[] BuildEventNotification(string topic, ReadOnlySpan<byte> payloadJson)
    {
        using var ms = new MemoryStream(topic.Length + payloadJson.Length + 96);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", "rpc.event");
            writer.WriteStartObject("params");
            writer.WriteString("topic", topic);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payloadJson, skipInputValidation: true);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>進捗通知（<c>$/progress</c>）フレームを生成します。</summary>
    public static byte[] BuildProgressNotification(byte[] wireIdJson, double progress, string? message)
    {
        using var ms = new MemoryStream((message?.Length ?? 0) + wireIdJson.Length + 96);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", "$/progress");
            writer.WriteStartObject("params");
            writer.WritePropertyName("id");
            writer.WriteRawValue(wireIdJson, skipInputValidation: true);
            writer.WriteNumber("progress", double.Parse(progress.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            if (message is not null)
            {
                writer.WriteString("message", message);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>不正な JSON フレームからトップレベル <c>"id"</c> トークンを可能な限り救出します。</summary>
    internal static byte[] TryExtractRawJsonId(ReadOnlySpan<byte> utf8Frame)
    {
        int i = 0;
        int depth = 0;
        while (i < utf8Frame.Length)
        {
            byte b = utf8Frame[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                i++;
                continue;
            }
            if (b is (byte)'{' or (byte)'[')
            {
                depth++;
                i++;
                continue;
            }
            if (b is (byte)'}' or (byte)']')
            {
                depth--;
                i++;
                continue;
            }
            if (b == (byte)'"')
            {
                int strStart = i;
                int strEnd = SkipJsonString(utf8Frame, i);
                if (strEnd < 0)
                {
                    return NullJsonBytes;
                }
                i = strEnd;
                // ネスト内の "id" を誤救出しないようルートオブジェクト直下のみ検査する。
                if (depth != 1)
                {
                    continue;
                }
                ReadOnlySpan<byte> keyBytes = utf8Frame.Slice(strStart + 1, strEnd - strStart - 2);
                if (!keyBytes.SequenceEqual("id"u8))
                {
                    continue;
                }
                while (i < utf8Frame.Length && utf8Frame[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    i++;
                }
                if (i >= utf8Frame.Length || utf8Frame[i] != (byte)':')
                {
                    continue;
                }
                i++;
                while (i < utf8Frame.Length && utf8Frame[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    i++;
                }
                if (i >= utf8Frame.Length)
                {
                    return NullJsonBytes;
                }
                int valStart = i;
                int valEnd;
                if (utf8Frame[i] == (byte)'"')
                {
                    valEnd = SkipJsonString(utf8Frame, i);
                    if (valEnd < 0)
                    {
                        return NullJsonBytes;
                    }
                }
                else
                {
                    valEnd = i;
                    while (valEnd < utf8Frame.Length
                        && utf8Frame[valEnd] is not ((byte)',' or (byte)'}' or (byte)']' or (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                    {
                        valEnd++;
                    }
                }
                ReadOnlySpan<byte> tokenSlice = utf8Frame.Slice(valStart, valEnd - valStart);
                return ValidateRescuedIdToken(tokenSlice);
            }
            i++;
        }
        return NullJsonBytes;
    }

    /// <summary>JSON 文字列リテラルの終端直後インデックスを返します。</summary>
    private static int SkipJsonString(ReadOnlySpan<byte> utf8, int startQuote)
    {
        int i = startQuote + 1;
        while (i < utf8.Length)
        {
            byte b = utf8[i];
            if (b == (byte)'\\')
            {
                i += 2;
                continue;
            }
            if (b == (byte)'"')
            {
                return i + 1;
            }
            i++;
        }
        return -1;
    }

    /// <summary>抽出した <c>id</c> トークンを <see cref="Utf8JsonReader"/> で厳密検証してバイト配列へコピーします。</summary>
    private static byte[] ValidateRescuedIdToken(ReadOnlySpan<byte> tokenSlice)
    {
        if (tokenSlice.IsEmpty)
        {
            return NullJsonBytes;
        }
        try
        {
            var reader = new Utf8JsonReader(tokenSlice);
            if (!reader.Read() || reader.BytesConsumed != tokenSlice.Length)
            {
                return NullJsonBytes;
            }
            if (reader.TokenType == JsonTokenType.String || reader.TokenType == JsonTokenType.Null)
            {
                return tokenSlice.ToArray();
            }
            if (reader.TokenType == JsonTokenType.Number && (reader.TryGetInt64(out _) || reader.TryGetUInt64(out _)))
            {
                return tokenSlice.ToArray();
            }
        }
        catch (JsonException)
        {
        }
        return NullJsonBytes;
    }
}
