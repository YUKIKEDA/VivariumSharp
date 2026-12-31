---
sidebar_label: ゼロコピーテンソルを転送する
sidebar_position: 2
---

# ゼロコピーテンソルを転送する

大容量の数値配列や画像バッファは、JSON ではなく `SharedTensor<T>` / `SharedBlob` を使用して OS 共有メモリ上で直接受け渡します。

## ホスト側でテンソルを確保して Python に渡す

`VivariumRequestContext.AllocTensor<T>` は、`T` から DLPack `dtype` を自動導出し、呼び出し元セッションが所有するリースとして確保します。

```csharp compile
using VivariumSharp;

namespace TensorGuide;

[VivariumContract("vision")]
public sealed partial class VisionContract
{
    [VivariumCommand("frame.alloc")]
    public TensorRef AllocFrame(VivariumRequestContext ctx, int height, int width)
    {
        using SharedTensor<float> tensor = ctx.AllocTensor<float>([height, width], clientReadOnly: false);
        tensor.AsSpan().Fill(0.0f);
        return tensor.Descriptor;
    }

    [VivariumQuery("frame.sum")]
    public double SumFrame(VivariumRequestContext ctx, TensorRef tensor)
    {
        using SharedTensor<float> view = ctx.PinTensor<float>(tensor);
        double total = 0.0;
        foreach (float v in view.AsReadOnlySpan())
        {
            total += v;
        }
        return total;
    }
}
```

## Python 側でゼロコピーアクセスする

`open_tensor` のコンテキストマネージャー内では、標準ライブラリの `as_memoryview()`、NumPy の `as_numpy()`、および PyTorch 等の DLPack（`__dlpack__`）がすべてコピーなしで同じ物理メモリを参照します。

```python
import vision

with vision.connect() as app:
    ref = app.frame.alloc(height=64, width=64)
    with app.open_tensor(ref) as tensor:
        # 標準ライブラリのみで利用可能
        mv = tensor.as_memoryview()
        mv[0, 0] = 10.0
        del mv

        # NumPy 導入時は as_numpy() も利用可能
        # arr = tensor.as_numpy()
        # arr[:] = 1.0

        # DLPack 対応フレームワーク（PyTorch / JAX / CuPy など）
        # import torch
        # pt = torch.from_dlpack(tensor)

        tensor.flush()
    print(app.frame.sum(tensor=ref))
```

## 読み取り専用保護と自動解放

- `clientReadOnly: true` で確保した領域は、Python 側の `write_bytes` や `as_numpy()` で書き込み不可として保護されます。
- `with app.open_tensor(ref)` を抜けると、DLPack カプセルや NumPy ビューの参照が切れた時点でリースが自動解放されます。
- セッションが予期せず切断された場合も、ホスト側で未解放リースを回収します。
