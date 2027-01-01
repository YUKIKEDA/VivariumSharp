using System.Text.Json;

namespace VivariumSharp;

/// <summary>
/// 任意のゼロコピー共有メモリバイトバッファを表すワイヤ記述子です。
/// </summary>
/// <param name="LeaseId">所有権と生存期間を管理するホスト発行のリース識別子。</param>
/// <param name="MapKind">OS バッキング種別（Windows は <c>"win_named"</c>、Linux/macOS は <c>"file"</c>）。</param>
/// <param name="MapPath">名前付きマッピング名またはファイルパス。</param>
/// <param name="OffsetBytes">バッキング領域先頭からのバイトオフセット。</param>
/// <param name="ByteLength">論理データのバイト長。</param>
/// <param name="ReadOnly">Python ゲスト側で書き込みを禁止する場合 <see langword="true"/>。</param>
/// <param name="SessionOwned">ゲストセッション所有リースで <c>with</c> 終了時に自動解放対象となる場合 <see langword="true"/>。</param>
public sealed record BlobRef(
    string LeaseId,
    string MapKind,
    string MapPath,
    long OffsetBytes,
    long ByteLength,
    bool ReadOnly,
    bool SessionOwned = false)
{
    /// <summary>
    /// リフレクションを使用せずに UTF-8 JSON へ記述子を書き込みます。
    /// </summary>
    /// <param name="writer">出力先の <see cref="Utf8JsonWriter"/>。</param>
    public void WriteJson(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartObject();
        writer.WriteString("leaseId", LeaseId);
        writer.WriteString("mapKind", MapKind);
        writer.WriteString("mapPath", MapPath);
        writer.WriteNumber("offsetBytes", OffsetBytes);
        writer.WriteNumber("byteLength", ByteLength);
        writer.WriteBoolean("readOnly", ReadOnly);
        writer.WriteBoolean("sessionOwned", SessionOwned);
        writer.WriteEndObject();
    }

    /// <summary>
    /// リフレクションを使用せずに UTF-8 JSON から <see cref="BlobRef"/> を復元します。
    /// </summary>
    /// <param name="reader">オブジェクト開始トークンを指す <see cref="Utf8JsonReader"/>。</param>
    /// <returns>復元された <see cref="BlobRef"/> インスタンス。</returns>
    /// <exception cref="JsonException">JSON 構造が不正な場合。</exception>
    public static BlobRef ReadJson(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("BlobRef には JSON オブジェクトが必要です。");
        }

        string? leaseId = null;
        string? mapKind = null;
        string? mapPath = null;
        long? offset = null;
        long? length = null;
        bool? readOnly = null;
        bool sessionOwned = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("BlobRef のプロパティ名が不正です。");
            }
            string prop = reader.GetString() ?? string.Empty;
            if (!reader.Read())
            {
                throw new JsonException("BlobRef のプロパティ値が欠落しています。");
            }

            switch (prop)
            {
                case "leaseId":
                    leaseId = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new JsonException("BlobRef.leaseId は文字列である必要があります。");
                    break;
                case "mapKind":
                    mapKind = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new JsonException("BlobRef.mapKind は文字列である必要があります。");
                    break;
                case "mapPath":
                    mapPath = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new JsonException("BlobRef.mapPath は文字列である必要があります。");
                    break;
                case "offsetBytes":
                    offset = reader.GetInt64();
                    break;
                case "byteLength":
                    length = reader.GetInt64();
                    break;
                case "readOnly":
                    readOnly = reader.GetBoolean();
                    break;
                case "sessionOwned":
                    sessionOwned = reader.GetBoolean();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (leaseId is null || mapKind is null || mapPath is null || offset is null || length is null || readOnly is null)
        {
            throw new JsonException("BlobRef の必須フィールドが不足しています。");
        }

        return new BlobRef(leaseId, mapKind, mapPath, offset.Value, length.Value, readOnly.Value, sessionOwned);
    }
}

/// <summary>
/// DLPack 互換の N 次元ゼロコピー共有メモリテンソルを表すワイヤ記述子です。
/// </summary>
/// <param name="Blob">バッキング共有メモリバッファの記述子。</param>
/// <param name="Dtype">標準要素型名（例: <c>"f32"</c>, <c>"i64"</c>）。</param>
/// <param name="Shape">各次元の要素数。</param>
/// <param name="ByteStrides">各次元のバイトストライド。</param>
public sealed record TensorRef(
    BlobRef Blob,
    string Dtype,
    long[] Shape,
    long[] ByteStrides)
{
    /// <summary>
    /// リフレクションを使用せずに UTF-8 JSON へ記述子を書き込みます。
    /// </summary>
    /// <param name="writer">出力先の <see cref="Utf8JsonWriter"/>。</param>
    public void WriteJson(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartObject();
        writer.WritePropertyName("blob");
        Blob.WriteJson(writer);
        writer.WriteString("dtype", Dtype);
        writer.WriteStartArray("shape");
        foreach (long dim in Shape)
        {
            writer.WriteNumberValue(dim);
        }
        writer.WriteEndArray();
        writer.WriteStartArray("byteStrides");
        foreach (long stride in ByteStrides)
        {
            writer.WriteNumberValue(stride);
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// リフレクションを使用せずに UTF-8 JSON から <see cref="TensorRef"/> を復元します。
    /// </summary>
    /// <param name="reader">オブジェクト開始トークンを指す <see cref="Utf8JsonReader"/>。</param>
    /// <returns>復元された <see cref="TensorRef"/> インスタンス。</returns>
    /// <exception cref="JsonException">JSON 構造または必須フィールドが不正な場合。</exception>
    public static TensorRef ReadJson(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("TensorRef には JSON オブジェクトが必要です。");
        }

        BlobRef? blob = null;
        string? dtype = null;
        List<long>? shape = null;
        List<long>? strides = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("TensorRef のプロパティ名が不正です。");
            }
            string prop = reader.GetString() ?? string.Empty;
            if (!reader.Read())
            {
                throw new JsonException("TensorRef のプロパティ値が欠落しています。");
            }

            switch (prop)
            {
                case "blob":
                    blob = BlobRef.ReadJson(ref reader);
                    break;
                case "dtype":
                    dtype = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new JsonException("TensorRef.dtype は文字列である必要があります。");
                    break;
                case "shape":
                    shape = ReadLongArray(ref reader, "shape");
                    break;
                case "byteStrides":
                    strides = ReadLongArray(ref reader, "byteStrides");
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (blob is null || dtype is null || shape is null || strides is null)
        {
            throw new JsonException("TensorRef の必須フィールドが不足しています。");
        }

        return new TensorRef(blob, dtype, [.. shape], [.. strides]);
    }

    /// <summary>JSON 配列から 64-bit 整数リストを読み取ります。</summary>
    private static List<long> ReadLongArray(ref Utf8JsonReader reader, string fieldName)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"TensorRef.{fieldName} は配列である必要があります。");
        }
        List<long> list = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            list.Add(reader.GetInt64());
        }
        return list;
    }
}

/// <summary>
/// CLR アンマネージ型と VivariumSharp / DLPack 標準要素型名の相互変換を提供します。
/// </summary>
public static class TensorDtypes
{
    /// <summary>
    /// サポートする CLR スカラー型から標準 <c>dtype</c> 名を取得します。
    /// </summary>
    /// <typeparam name="T">アンマネージ要素型。</typeparam>
    /// <returns>標準要素型名（例: <c>"f32"</c>）。</returns>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> が未対応の型である場合。</exception>
    public static string FromType<T>() where T : unmanaged
    {
        // bf16 は標準 CLR プリミティブを持たないため 12 種のアンマネージ型に対応します。
        if (typeof(T) == typeof(bool)) return "bool";
        if (typeof(T) == typeof(sbyte)) return "i8";
        if (typeof(T) == typeof(byte)) return "u8";
        if (typeof(T) == typeof(short)) return "i16";
        if (typeof(T) == typeof(ushort)) return "u16";
        if (typeof(T) == typeof(int)) return "i32";
        if (typeof(T) == typeof(uint)) return "u32";
        if (typeof(T) == typeof(long)) return "i64";
        if (typeof(T) == typeof(ulong)) return "u64";
        if (typeof(T) == typeof(Half)) return "f16";
        if (typeof(T) == typeof(float)) return "f32";
        if (typeof(T) == typeof(double)) return "f64";
        throw new NotSupportedException($"未対応のテンソル要素型です: '{typeof(T).Name}'。");
    }

    /// <summary>
    /// 標準 <c>dtype</c> 名から要素 1 個あたりのバイト幅を取得します。
    /// </summary>
    /// <param name="dtype">標準要素型名。</param>
    /// <returns>要素バイト幅。</returns>
    /// <exception cref="VivariumRpcException"><paramref name="dtype"/> が未対応の場合。</exception>
    public static int GetElementSize(string dtype) => dtype switch
    {
        "bool" or "i8" or "u8" => 1,
        "i16" or "u16" or "f16" or "bf16" => 2,
        "i32" or "u32" or "f32" => 4,
        "i64" or "u64" or "f64" => 8,
        _ => throw new VivariumRpcException(
            VivariumErrorCodes.SharedMemoryError,
            $"未対応のテンソル dtype です: '{dtype}'。"),
    };

    /// <summary>
    /// 形状と要素サイズから C 連続（row-major）バイトストライドと合計バイト数を検証付きで算出します。
    /// </summary>
    /// <param name="shape">各次元の要素数。</param>
    /// <param name="elementSize">要素 1 個あたりのバイト幅。</param>
    /// <returns>算出されたバイトストライド配列と総バイト数。</returns>
    /// <exception cref="VivariumRpcException">負の次元またはオーバーフローが発生した場合。</exception>
    public static (long[] ByteStrides, long TotalBytes) ComputeContiguousLayout(
        ReadOnlySpan<long> shape,
        int elementSize)
    {
        long[] strides = new long[shape.Length];
        bool hasZero = false;
        for (int i = 0; i < shape.Length; i++)
        {
            if (shape[i] < 0)
            {
                throw new VivariumRpcException(
                    VivariumErrorCodes.SharedMemoryError,
                    $"テンソル次元 {i} に負の値（{shape[i]}）は指定できません。");
            }
            if (shape[i] == 0)
            {
                hasZero = true;
            }
        }

        if (hasZero)
        {
            // 0 要素テンソルは外側次元の乗算オーバーフローで失敗させず 0 バイトへ短絡評価します。
            long currentZeroStride = elementSize;
            bool overflowed = false;
            for (int i = shape.Length - 1; i >= 0; i--)
            {
                strides[i] = overflowed ? 0 : currentZeroStride;
                if (shape[i] == 0)
                {
                    currentZeroStride = 0;
                }
                else if (!overflowed && shape[i] > 1 && i > 0)
                {
                    try
                    {
                        checked
                        {
                            currentZeroStride *= shape[i];
                        }
                    }
                    catch (OverflowException)
                    {
                        overflowed = true;
                        currentZeroStride = 0;
                    }
                }
            }
            return (strides, 0);
        }

        try
        {
            long currentStride = elementSize;
            for (int i = shape.Length - 1; i >= 0; i--)
            {
                long dim = shape[i];
                strides[i] = currentStride;
                if (dim > 1 && i > 0)
                {
                    checked
                    {
                        currentStride *= dim;
                    }
                }
            }

            long totalBytes = shape.Length == 0 ? elementSize : checked(currentStride * shape[0]);
            return (strides, totalBytes);
        }
        catch (OverflowException ex)
        {
            throw new VivariumRpcException(
                VivariumErrorCodes.SharedMemoryError,
                "テンソルサイズ計算でオーバーフローが発生しました。",
                innerException: ex);
        }
    }
}
