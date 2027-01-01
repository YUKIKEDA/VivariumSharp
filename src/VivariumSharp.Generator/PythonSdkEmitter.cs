using System.Text;

namespace VivariumSharp.Generator;

/// <summary>
/// <see cref="ContractModel"/> から直接、外部 PyPI 依存ゼロの Python 3.11+ ゲスト SDK（<c>__init__.py</c>）を生成します。
/// </summary>
internal static class PythonSdkEmitter
{
    /// <summary>クラス本体内のメソッド名／フィールド名でシャドウされ得る Python 組み込み型名一覧。</summary>
    private static readonly HashSet<string> ShadowableBuiltins = new(StringComparer.Ordinal)
    {
        "bool", "int", "float", "str", "bytes", "list", "dict", "tuple", "object",
    };

    /// <summary>対象クラススコープでシャドウされる組み込み型名を <c>builtins.</c> 修飾し、使用履歴を記録します。</summary>
    private static string QualifyBuiltin(string name, ISet<string>? shadowed, PyCodecHelperCollector helpers)
    {
        if (shadowed is not null && shadowed.Contains(name))
        {
            helpers.MarkBuiltinsUsed();
            return "builtins." + name;
        }
        return name;
    }

    /// <summary>契約モデル全体から <c>__init__.py</c> ソース文字列を生成します。</summary>
    public static string EmitInitPy(ContractModel model)
    {
        bool needsBase64 = ModelUsesKind(model, ModelTypeKind.Bytes);
        bool needsDecimal = ModelUsesKind(model, ModelTypeKind.Decimal);
        bool needsEnum = model.Enums.Count > 0 || ModelUsesKind(model, ModelTypeKind.Enum);
        bool needsDataclass = model.Objects.Count > 0 || model.Unions.Count > 0;
        bool needsDataclassField = model.Objects.Any(o => o.Properties.Any(p => p.UsesDefaultFactory))
            || model.Unions.Any(u => u.Variants.Any(v => v.ObjectModel.Properties.Any(p => p.UsesDefaultFactory)));
        bool needsTypeAlias = model.Unions.Count > 0;
        bool needsCast = model.Methods.Any(static m => !m.IsQuery && m.ReturnType is not null && !m.ReturnType.IsNullable);

        var sb = new StringBuilder(16 * 1024);
        sb.AppendLine("\"\"\"VivariumSharp 自動生成 Python ゲスト SDK（直接編集しないでください）。\"\"\"");
        sb.AppendLine();
        sb.AppendLine("from __future__ import annotations");
        sb.AppendLine();
        sb.AppendLine("import asyncio");
        if (needsBase64)
        {
            sb.AppendLine("import base64");
        }
        int builtinsImportPos = sb.Length;
        sb.AppendLine("import os");
        sb.AppendLine("from collections.abc import Callable");
        if (needsDataclass)
        {
            sb.AppendLine(needsDataclassField
                ? "from dataclasses import dataclass, field"
                : "from dataclasses import dataclass");
        }
        if (needsDecimal)
        {
            sb.AppendLine("from decimal import Decimal");
        }
        if (needsEnum)
        {
            sb.AppendLine("from enum import Enum, StrEnum");
        }
        var typingImports = new List<string> { "Any", "Self" };
        if (needsTypeAlias)
        {
            typingImports.Add("TypeAlias");
        }
        if (needsCast)
        {
            typingImports.Add("cast");
        }
        typingImports.Sort(StringComparer.Ordinal);
        sb.Append("from typing import ").AppendLine(string.Join(", ", typingImports));
        sb.AppendLine();
        sb.AppendLine("from ._errors import (");
        sb.AppendLine("    VivariumAuthError,");
        sb.AppendLine("    VivariumCancelledError,");
        sb.AppendLine("    VivariumConnectionError,");
        sb.AppendLine("    VivariumDomainError,");
        sb.AppendLine("    VivariumError,");
        sb.AppendLine("    VivariumHostError,");
        sb.AppendLine("    VivariumInvalidParamsError,");
        sb.AppendLine("    VivariumMethodNotFoundError,");
        sb.AppendLine("    VivariumRpcError,");
        sb.AppendLine("    VivariumSharedMemoryError,");
        sb.AppendLine("    VivariumTransactionError,");
        sb.AppendLine("    VivariumValidationError,");
        sb.AppendLine(")");
        sb.AppendLine("from ._runtime import (");
        sb.AppendLine("    AsyncTransactionContext,");
        sb.AppendLine("    EventCallback,");
        sb.AppendLine("    ProgressCallback,");
        sb.AppendLine("    RpcConnection,");
        sb.AppendLine("    TransactionContext,");
        sb.AppendLine("    resolve_connection,");
        sb.AppendLine(")");
        sb.AppendLine("from ._runtime import discover_sessions as _discover_sessions");
        sb.AppendLine("from ._shm import BlobRef, SharedBlob, SharedTensor, TensorRef");
        sb.AppendLine();
        sb.Append("PACKAGE_NAME = ").AppendLine(NamingHelpers.EscapePythonString(model.PackageName));
        sb.Append("ENV_PREFIX = ").AppendLine(NamingHelpers.EscapePythonString(model.EnvPrefix));
        sb.Append("APP_FOLDER = ").AppendLine(NamingHelpers.EscapePythonString(model.AppFolder));

        var allExports = new List<string>
        {
            "APP_FOLDER",
            "ENV_PREFIX",
            "PACKAGE_NAME",
            "AsyncClient",
            "BlobRef",
            "Client",
            "Events",
            "SharedBlob",
            "SharedTensor",
            "TensorRef",
            "VivariumAuthError",
            "VivariumCancelledError",
            "VivariumConnectionError",
            "VivariumDomainError",
            "VivariumError",
            "VivariumHostError",
            "VivariumInvalidParamsError",
            "VivariumMethodNotFoundError",
            "VivariumRpcError",
            "VivariumSharedMemoryError",
            "VivariumTransactionError",
            "VivariumValidationError",
            "connect",
            "connect_async",
            "discover_sessions",
        };

        // Enums
        foreach (EnumDefModel en in model.Enums)
        {
            string pyName = NamingHelpers.ToPascalCase(en.Id);
            allExports.Add(pyName);
            sb.AppendLine();
            sb.AppendLine();
            sb.Append("class ").Append(pyName).AppendLine("(StrEnum):");
            sb.Append("    \"\"\"").Append(NamingHelpers.FormatPythonDocstring(en.Summary, $"{pyName} 列挙型。")).AppendLine("\"\"\"");
            sb.AppendLine();
            foreach (EnumMemberModel m in en.Members)
            {
                sb.Append("    ").Append(m.PyName).Append(" = ").Append(NamingHelpers.EscapePythonString(m.WireName)).AppendLine();
            }
        }

        // ネストしたコレクション変換は 100 桁上限と ruff 整形を保つためヘルパー関数へ退避する。
        var codecHelpers = new PyCodecHelperCollector();
        var bodySb = new StringBuilder(12 * 1024);

        // Objects
        foreach (ObjectDefModel obj in model.Objects)
        {
            string clsName = NamingHelpers.ToPascalCase(obj.Id);
            allExports.Add(clsName);
            EmitDataclass(bodySb, clsName, obj, extraDiscriminator: null, codecHelpers);
        }

        // Unions
        foreach (UnionDefModel union in model.Unions)
        {
            string unionName = NamingHelpers.ToPascalCase(union.Id);
            allExports.Add(unionName);
            foreach (UnionVariantModel v in union.Variants)
            {
                allExports.Add(v.PyClassName);
                EmitDataclass(bodySb, v.PyClassName, v.ObjectModel, extraDiscriminator: (union.DiscriminatorProperty, v.TagName), codecHelpers);
            }
            string variantNames = string.Join(" | ", union.Variants.Select(v => v.PyClassName));
            bodySb.AppendLine();
            bodySb.AppendLine();
            string aliasSingleLine = $"{unionName}: TypeAlias = {variantNames}";
            if (aliasSingleLine.Length <= 100 || union.Variants.Count <= 1)
            {
                bodySb.AppendLine(aliasSingleLine);
            }
            else
            {
                bodySb.Append(unionName).AppendLine(": TypeAlias = (");
                for (int vi = 0; vi < union.Variants.Count; vi++)
                {
                    bodySb.Append(vi == 0 ? "    " : "    | ").AppendLine(union.Variants[vi].PyClassName);
                }
                bodySb.AppendLine(")");
            }

            bodySb.AppendLine();
            bodySb.AppendLine();
            string fromWireHeader = $"def _from_wire_{union.Id}(raw: dict[str, Any]) -> {unionName}:";
            if (fromWireHeader.Length <= 100)
            {
                bodySb.AppendLine(fromWireHeader);
            }
            else
            {
                bodySb.Append("def _from_wire_").Append(union.Id).AppendLine("(");
                bodySb.AppendLine("    raw: dict[str, Any],");
                bodySb.Append(") -> ").Append(unionName).AppendLine(":");
            }
            string fromWireDoc = $"    \"\"\"ワイヤ辞書から判別共用体 {unionName} を復元する。\"\"\"";
            if (fromWireDoc.Length <= 100)
            {
                bodySb.AppendLine(fromWireDoc);
            }
            else
            {
                bodySb.AppendLine("    \"\"\"ワイヤ辞書から判別共用体を復元する。\"\"\"");
            }
            bodySb.Append("    tag = raw.get(").Append(NamingHelpers.EscapePythonString(union.DiscriminatorProperty)).AppendLine(")");
            foreach (UnionVariantModel v in union.Variants)
            {
                bodySb.Append("    if tag == ").Append(NamingHelpers.EscapePythonString(v.TagName)).AppendLine(":");
                string retLine = $"        return {v.PyClassName}.from_wire(raw)";
                if (retLine.Length <= 100)
                {
                    bodySb.AppendLine(retLine);
                }
                else
                {
                    bodySb.Append("        return ").Append(v.PyClassName).AppendLine(".from_wire(");
                    bodySb.AppendLine("            raw,");
                    bodySb.AppendLine("        )");
                }
            }
            bodySb.AppendLine("    raise ValueError(f\"未知の判別子です: {tag!r}\")");
        }

        // Typed Domain Errors
        var thrownIds = model.Methods
            .Where(m => m.ThrowsTypeId is not null)
            .Select(m => m.ThrowsTypeId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (string tid in thrownIds)
        {
            string errClass = NamingHelpers.ToPascalCase(tid) + "Error";
            string detailPy = NamingHelpers.ToPascalCase(tid);
            allExports.Add(errClass);
            string decodeExpr = model.Unions.Any(u => u.Id == tid)
                ? $"_from_wire_{tid}(data)"
                : $"{detailPy}.from_wire(data)";
            bodySb.AppendLine();
            bodySb.AppendLine();
            string errClassHeader = $"class {errClass}(VivariumDomainError):";
            if (errClassHeader.Length <= 100)
            {
                bodySb.AppendLine(errClassHeader);
            }
            else
            {
                bodySb.Append("class ").Append(errClass).AppendLine("(");
                bodySb.AppendLine("    VivariumDomainError,");
                bodySb.AppendLine("):");
            }
            string errDoc = $"    \"\"\"{detailPy} 型のドメインエラー。\"\"\"";
            if (errDoc.Length <= 100)
            {
                bodySb.AppendLine(errDoc);
            }
            else
            {
                bodySb.AppendLine("    \"\"\"型付きドメインエラー。\"\"\"");
            }
            bodySb.AppendLine();
            bodySb.Append("    detail: ").AppendLine(detailPy);
            bodySb.AppendLine();
            bodySb.AppendLine("    @classmethod");
            string decodeHeader = $"    def _decode(cls, message: str, data: Any) -> {errClass}:";
            if (decodeHeader.Length <= 100)
            {
                bodySb.AppendLine(decodeHeader);
            }
            else
            {
                bodySb.AppendLine("    def _decode(");
                bodySb.AppendLine("        cls,");
                bodySb.AppendLine("        message: str,");
                bodySb.AppendLine("        data: Any,");
                bodySb.Append("    ) -> ").Append(errClass).AppendLine(":");
            }
            bodySb.AppendLine("        \"\"\"ワイヤエラー詳細から例外インスタンスを復元する。\"\"\"");
            string decodeReturn = $"        return cls(message, {decodeExpr}, data)";
            if (decodeReturn.Length <= 100)
            {
                bodySb.AppendLine(decodeReturn);
            }
            else
            {
                bodySb.AppendLine("        return cls(");
                bodySb.AppendLine("            message,");
                bodySb.Append("            ").Append(decodeExpr).AppendLine(",");
                bodySb.AppendLine("            data,");
                bodySb.AppendLine("        )");
            }
        }

        // Events
        bodySb.AppendLine();
        bodySb.AppendLine();
        bodySb.AppendLine("class Events:");
        bodySb.AppendLine("    \"\"\"ホストから配信されるイベントトピック定数。\"\"\"");
        bodySb.AppendLine();
        if (model.Events.Count == 0)
        {
            bodySb.AppendLine("    pass");
        }
        else
        {
            foreach (EventModel ev in model.Events)
            {
                bodySb.Append("    ").Append(ev.PyConstName).Append(" = ").Append(NamingHelpers.EscapePythonString(ev.Topic)).AppendLine();
            }
        }

        // イベントペイロードの自動型付けデコーダー
        foreach (EventModel ev in model.Events)
        {
            bodySb.AppendLine();
            bodySb.AppendLine();
            string evHint = PyTypeHint(ev.PayloadType, codecHelpers);
            string evSig = $"def _decode_event_{ev.CsPascalName}(_viv_raw: Any) -> {evHint}:";
            if (evSig.Length <= 100)
            {
                bodySb.AppendLine(evSig);
            }
            else
            {
                bodySb.Append("def _decode_event_").Append(ev.CsPascalName).AppendLine("(");
                bodySb.AppendLine("    _viv_raw: Any,");
                bodySb.Append(") -> ").Append(evHint).AppendLine(":");
            }
            bodySb.Append("    \"\"\"イベント ").Append(ev.Topic).AppendLine(" のペイロードを復元する。\"\"\"");
            if (ev.PayloadType.IsNullable)
            {
                bodySb.AppendLine("    if _viv_raw is None:");
                bodySb.AppendLine("        return None");
            }
            AppendWrappedReturn(bodySb, "    ", FromWireNonNull(ev.PayloadType, "_viv_raw", codecHelpers));
        }
        bodySb.AppendLine();
        bodySb.AppendLine();
        if (model.Events.Count == 0)
        {
            bodySb.AppendLine("_EVENT_DECODERS: dict[str, Callable[[Any], Any]] = {}");
        }
        else
        {
            bodySb.AppendLine("_EVENT_DECODERS: dict[str, Callable[[Any], Any]] = {");
            foreach (EventModel ev in model.Events)
            {
                bodySb.Append("    Events.").Append(ev.PyConstName).Append(": _decode_event_").Append(ev.CsPascalName).AppendLine(",");
            }
            bodySb.AppendLine("}");
        }

        // Group methods by namespace
        var nsGroups = model.Methods
            .GroupBy(m => m.Namespace, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        foreach (IGrouping<string, MethodModel> group in nsGroups)
        {
            if (string.IsNullOrEmpty(group.Key)) continue;
            string syncNs = NamingHelpers.ToPascalCase(group.Key) + "Namespace";
            EmitNamespaceClass(bodySb, syncNs, group, isAsync: false, codecHelpers);
            string asyncNs = "Async" + syncNs;
            EmitNamespaceClass(bodySb, asyncNs, group, isAsync: true, codecHelpers);
        }

        // Sync Client（トップレベルメソッドで追加されるヘルパーも含め、最終組み立て時にヘッダー直後へ配置する）
        var clientSb = new StringBuilder(4096);
        var clientShadowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (IGrouping<string, MethodModel> group in nsGroups)
        {
            if (string.IsNullOrEmpty(group.Key)) continue;
            string nsAttr = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(group.Key));
            if (ShadowableBuiltins.Contains(nsAttr))
            {
                clientShadowed.Add(nsAttr);
            }
        }
        foreach (MethodModel m in model.Methods.Where(x => string.IsNullOrEmpty(x.Namespace)))
        {
            string topPy = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(m.Name));
            if (ShadowableBuiltins.Contains(topPy))
            {
                clientShadowed.Add(topPy);
            }
        }
        string cDict = QualifyBuiltin("dict", clientShadowed, codecHelpers);
        string cList = QualifyBuiltin("list", clientShadowed, codecHelpers);
        string cTuple = QualifyBuiltin("tuple", clientShadowed, codecHelpers);
        string cStr = QualifyBuiltin("str", clientShadowed, codecHelpers);
        string cInt = QualifyBuiltin("int", clientShadowed, codecHelpers);
        string cFloat = QualifyBuiltin("float", clientShadowed, codecHelpers);
        string cBool = QualifyBuiltin("bool", clientShadowed, codecHelpers);
        string cObject = QualifyBuiltin("object", clientShadowed, codecHelpers);

        clientSb.AppendLine();
        clientSb.AppendLine();
        clientSb.AppendLine("class Client:");
        clientSb.AppendLine("    \"\"\"同期（スレッドセーフ）VivariumSharp クライアント。\"\"\"");
        clientSb.AppendLine();
        clientSb.AppendLine("    def __init__(self, conn: RpcConnection) -> None:");
        clientSb.AppendLine("        self._conn = conn");
        foreach (IGrouping<string, MethodModel> group in nsGroups)
        {
            if (string.IsNullOrEmpty(group.Key)) continue;
            string attr = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(group.Key));
            string cls = NamingHelpers.ToPascalCase(group.Key) + "Namespace";
            clientSb.Append("        self.").Append(attr).Append(" = ").Append(cls).AppendLine("(conn)");
        }
        foreach (MethodModel m in model.Methods.Where(x => string.IsNullOrEmpty(x.Namespace)))
        {
            clientSb.AppendLine();
            EmitMethodDef(clientSb, m, isAsync: false, codecHelpers, clientShadowed);
        }
        int clientInsertPos = sb.Length;
        sb.AppendLine();
        sb.Append("    def ping(self) -> ").Append(cDict).Append('[').Append(cStr).AppendLine(", Any]:");
        sb.AppendLine("        \"\"\"ホストの生存確認情報を取得します。\"\"\"");
        sb.AppendLine("        return self._conn.call_raw(\"rpc.ping\", {})");
        sb.AppendLine();
        sb.AppendLine("    def transaction(");
        sb.AppendLine("        self,");
        sb.Append("        label: ").Append(cStr).AppendLine(" = \"Transaction\",");
        sb.AppendLine("        *,");
        sb.Append("        interactive: ").Append(cBool).AppendLine(" = False,");
        sb.AppendLine("    ) -> TransactionContext:");
        sb.AppendLine("        \"\"\"バッチまたは対話型トランザクションスコープを開始します。\"\"\"");
        sb.AppendLine("        return TransactionContext(self._conn, label, interactive=interactive)");
        sb.AppendLine();
        string cAllocBlobSig = $"    def alloc_blob(self, byte_length: {cInt}, *, read_only: {cBool} = False) -> SharedBlob:";
        if (cAllocBlobSig.Length <= 100)
        {
            sb.AppendLine(cAllocBlobSig);
        }
        else
        {
            sb.AppendLine("    def alloc_blob(");
            sb.AppendLine("        self,");
            sb.Append("        byte_length: ").Append(cInt).AppendLine(",");
            sb.AppendLine("        *,");
            sb.Append("        read_only: ").Append(cBool).AppendLine(" = False,");
            sb.AppendLine("    ) -> SharedBlob:");
        }
        sb.AppendLine("        \"\"\"セッション所有の共有メモリバイトバッファを確保します。\"\"\"");
        sb.AppendLine("        return self._conn.alloc_blob(byte_length, read_only=read_only)");
        sb.AppendLine();
        sb.AppendLine("    def alloc_tensor(");
        sb.AppendLine("        self,");
        sb.Append("        shape: ").Append(cList).Append('[').Append(cInt).Append("] | ").Append(cTuple).Append('[').Append(cInt).AppendLine(", ...],");
        sb.Append("        dtype: ").Append(cStr).AppendLine(" = \"f32\",");
        sb.AppendLine("        *,");
        sb.Append("        read_only: ").Append(cBool).AppendLine(" = False,");
        sb.AppendLine("    ) -> SharedTensor:");
        sb.AppendLine("        \"\"\"セッション所有の DLPack 共有メモリテンソルを確保します。\"\"\"");
        sb.AppendLine("        return self._conn.alloc_tensor(shape, dtype, read_only=read_only)");
        sb.AppendLine();
        string cOpenBlobSig = $"    def open_blob(self, ref: BlobRef, *, release: {cBool} | None = None) -> SharedBlob:";
        if (cOpenBlobSig.Length <= 100)
        {
            sb.AppendLine(cOpenBlobSig);
        }
        else
        {
            sb.AppendLine("    def open_blob(");
            sb.AppendLine("        self,");
            sb.AppendLine("        ref: BlobRef,");
            sb.AppendLine("        *,");
            sb.Append("        release: ").Append(cBool).AppendLine(" | None = None,");
            sb.AppendLine("    ) -> SharedBlob:");
        }
        sb.AppendLine("        \"\"\"ホストから受け取った BlobRef をゼロコピーで開きます。\"\"\"");
        sb.AppendLine("        return self._conn.open_blob(ref, release=release)");
        sb.AppendLine();
        string cOpenTensorSig = $"    def open_tensor(self, ref: TensorRef, *, release: {cBool} | None = None) -> SharedTensor:";
        if (cOpenTensorSig.Length <= 100)
        {
            sb.AppendLine(cOpenTensorSig);
        }
        else
        {
            sb.AppendLine("    def open_tensor(");
            sb.AppendLine("        self,");
            sb.AppendLine("        ref: TensorRef,");
            sb.AppendLine("        *,");
            sb.Append("        release: ").Append(cBool).AppendLine(" | None = None,");
            sb.AppendLine("    ) -> SharedTensor:");
        }
        sb.AppendLine("        \"\"\"ホストから受け取った TensorRef をゼロコピーで開きます。\"\"\"");
        sb.AppendLine("        return self._conn.open_tensor(ref, release=release)");
        sb.AppendLine();
        sb.AppendLine("    def add_event_listener(self, cb: EventCallback) -> Callable[[], None]:");
        sb.AppendLine("        \"\"\"イベント受信リスナーを登録します。戻り値を呼ぶと解除されます。\"\"\"");
        sb.AppendLine("        return self._conn.add_event_listener(cb)");
        sb.AppendLine();
        sb.Append("    def remove_event_listener(self, cb: EventCallback) -> ").Append(cBool).AppendLine(":");
        sb.AppendLine("        \"\"\"登録済みイベント受信リスナーを解除します。\"\"\"");
        sb.AppendLine("        return self._conn.remove_event_listener(cb)");
        sb.AppendLine();
        string cPollSig = $"    def poll_event(self, timeout: {cFloat} | None = 0.0) -> {cTuple}[{cStr}, Any] | None:";
        if (cPollSig.Length <= 100)
        {
            sb.AppendLine(cPollSig);
        }
        else
        {
            sb.AppendLine("    def poll_event(");
            sb.AppendLine("        self,");
            sb.Append("        timeout: ").Append(cFloat).AppendLine(" | None = 0.0,");
            sb.Append("    ) -> ").Append(cTuple).Append('[').Append(cStr).AppendLine(", Any] | None:");
        }
        sb.AppendLine("        \"\"\"受信済みイベントを 1 件取り出します。\"\"\"");
        sb.AppendLine("        return self._conn.poll_event(timeout)");
        sb.AppendLine();
        sb.AppendLine("    def close(self) -> None:");
        sb.AppendLine("        \"\"\"接続を閉じます。\"\"\"");
        sb.AppendLine("        self._conn.close()");
        sb.AppendLine();
        sb.AppendLine("    def __enter__(self) -> Self:");
        sb.AppendLine("        return self");
        sb.AppendLine();
        sb.Append("    def __exit__(self, *_exc: ").Append(cObject).AppendLine(") -> None:");
        sb.AppendLine("        self.close()");

        // Async Client
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("class AsyncClient:");
        sb.AppendLine("    \"\"\"非同期（asyncio）対応の VivariumSharp クライアント。\"\"\"");
        sb.AppendLine();
        sb.AppendLine("    def __init__(self, conn: RpcConnection) -> None:");
        sb.AppendLine("        self._conn = conn");
        foreach (IGrouping<string, MethodModel> group in nsGroups)
        {
            if (string.IsNullOrEmpty(group.Key)) continue;
            string attr = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(group.Key));
            string cls = "Async" + NamingHelpers.ToPascalCase(group.Key) + "Namespace";
            sb.Append("        self.").Append(attr).Append(" = ").Append(cls).AppendLine("(conn)");
        }
        foreach (MethodModel m in model.Methods.Where(x => string.IsNullOrEmpty(x.Namespace)))
        {
            sb.AppendLine();
            EmitMethodDef(sb, m, isAsync: true, codecHelpers, clientShadowed);
        }
        sb.AppendLine();
        sb.Append("    async def ping(self) -> ").Append(cDict).Append('[').Append(cStr).AppendLine(", Any]:");
        sb.AppendLine("        \"\"\"ホストの生存確認情報を取得します。\"\"\"");
        sb.AppendLine("        return await self._conn.call_raw_async(\"rpc.ping\", {})");
        sb.AppendLine();
        sb.AppendLine("    def transaction(");
        sb.AppendLine("        self,");
        sb.Append("        label: ").Append(cStr).AppendLine(" = \"Transaction\",");
        sb.AppendLine("        *,");
        sb.Append("        interactive: ").Append(cBool).AppendLine(" = False,");
        sb.AppendLine("    ) -> AsyncTransactionContext:");
        sb.AppendLine("        \"\"\"非同期トランザクションスコープを開始します。\"\"\"");
        sb.AppendLine("        return AsyncTransactionContext(self._conn, label, interactive=interactive)");
        sb.AppendLine();
        sb.AppendLine("    async def alloc_blob(");
        sb.AppendLine("        self,");
        sb.Append("        byte_length: ").Append(cInt).AppendLine(",");
        sb.AppendLine("        *,");
        sb.Append("        read_only: ").Append(cBool).AppendLine(" = False,");
        sb.AppendLine("    ) -> SharedBlob:");
        sb.AppendLine("        \"\"\"セッション所有の共有メモリバイトバッファを確保する。\"\"\"");
        sb.AppendLine("        return await self._conn.alloc_blob_async(byte_length, read_only=read_only)");
        sb.AppendLine();
        sb.AppendLine("    async def alloc_tensor(");
        sb.AppendLine("        self,");
        sb.Append("        shape: ").Append(cList).Append('[').Append(cInt).Append("] | ").Append(cTuple).Append('[').Append(cInt).AppendLine(", ...],");
        sb.Append("        dtype: ").Append(cStr).AppendLine(" = \"f32\",");
        sb.AppendLine("        *,");
        sb.Append("        read_only: ").Append(cBool).AppendLine(" = False,");
        sb.AppendLine("    ) -> SharedTensor:");
        sb.AppendLine("        \"\"\"セッション所有の DLPack 共有メモリテンソルを確保する。\"\"\"");
        sb.AppendLine("        return await self._conn.alloc_tensor_async(shape, dtype, read_only=read_only)");
        sb.AppendLine();
        string aOpenBlobSig = $"    def open_blob(self, ref: BlobRef, *, release: {cBool} | None = None) -> SharedBlob:";
        if (aOpenBlobSig.Length <= 100)
        {
            sb.AppendLine(aOpenBlobSig);
        }
        else
        {
            sb.AppendLine("    def open_blob(");
            sb.AppendLine("        self,");
            sb.AppendLine("        ref: BlobRef,");
            sb.AppendLine("        *,");
            sb.Append("        release: ").Append(cBool).AppendLine(" | None = None,");
            sb.AppendLine("    ) -> SharedBlob:");
        }
        sb.AppendLine("        \"\"\"ホストから受け取った BlobRef をゼロコピーで開く。\"\"\"");
        sb.AppendLine("        return self._conn.open_blob(ref, release=release)");
        sb.AppendLine();
        string aOpenTensorSig = $"    def open_tensor(self, ref: TensorRef, *, release: {cBool} | None = None) -> SharedTensor:";
        if (aOpenTensorSig.Length <= 100)
        {
            sb.AppendLine(aOpenTensorSig);
        }
        else
        {
            sb.AppendLine("    def open_tensor(");
            sb.AppendLine("        self,");
            sb.AppendLine("        ref: TensorRef,");
            sb.AppendLine("        *,");
            sb.Append("        release: ").Append(cBool).AppendLine(" | None = None,");
            sb.AppendLine("    ) -> SharedTensor:");
        }
        sb.AppendLine("        \"\"\"ホストから受け取った TensorRef をゼロコピーで開く。\"\"\"");
        sb.AppendLine("        return self._conn.open_tensor(ref, release=release)");
        sb.AppendLine();
        sb.AppendLine("    def add_event_listener(self, cb: EventCallback) -> Callable[[], None]:");
        sb.AppendLine("        \"\"\"イベント受信リスナーを登録する。\"\"\"");
        sb.AppendLine("        return self._conn.add_event_listener(cb)");
        sb.AppendLine();
        sb.Append("    def remove_event_listener(self, cb: EventCallback) -> ").Append(cBool).AppendLine(":");
        sb.AppendLine("        \"\"\"登録済みイベント受信リスナーを解除する。\"\"\"");
        sb.AppendLine("        return self._conn.remove_event_listener(cb)");
        sb.AppendLine();
        string aPollSig = $"    async def poll_event(self, timeout: {cFloat} | None = 0.0) -> {cTuple}[{cStr}, Any] | None:";
        if (aPollSig.Length <= 100)
        {
            sb.AppendLine(aPollSig);
        }
        else
        {
            sb.AppendLine("    async def poll_event(");
            sb.AppendLine("        self,");
            sb.Append("        timeout: ").Append(cFloat).AppendLine(" | None = 0.0,");
            sb.Append("    ) -> ").Append(cTuple).Append('[').Append(cStr).AppendLine(", Any] | None:");
        }
        sb.AppendLine("        \"\"\"スレッドを占有せずに受信済みイベントを 1 件取り出す。\"\"\"");
        sb.AppendLine("        return await self._conn.poll_event_async(timeout)");
        sb.AppendLine();
        sb.AppendLine("    def close(self) -> None:");
        sb.AppendLine("        \"\"\"接続を閉じる。\"\"\"");
        sb.AppendLine("        self._conn.close()");
        sb.AppendLine();
        sb.AppendLine("    async def __aenter__(self) -> Self:");
        sb.AppendLine("        return self");
        sb.AppendLine();
        sb.Append("    async def __aexit__(self, *_exc: ").Append(cObject).AppendLine(") -> None:");
        sb.AppendLine("        self.close()");

        // Top-level helpers
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def discover_sessions(");
        sb.AppendLine("    *,");
        sb.AppendLine("    pid: int | None = None,");
        sb.AppendLine("    window_title: str | None = None,");
        sb.AppendLine("    session_base_dir: str | os.PathLike[str] | None = None,");
        sb.AppendLine(") -> list[dict[str, Any]]:");
        sb.AppendLine("    \"\"\"稼働中のホストセッション一覧を検索します。\"\"\"");
        sb.AppendLine("    return _discover_sessions(");
        sb.AppendLine("        APP_FOLDER,");
        sb.AppendLine("        PACKAGE_NAME,");
        sb.AppendLine("        pid=pid,");
        sb.AppendLine("        window_title=window_title,");
        sb.AppendLine("        session_base_dir=session_base_dir,");
        sb.AppendLine("    )");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("def connect(");
        sb.AppendLine("    endpoint: str | None = None,");
        sb.AppendLine("    token: str | None = None,");
        sb.AppendLine("    *,");
        sb.AppendLine("    pid: int | None = None,");
        sb.AppendLine("    window_title: str | None = None,");
        sb.AppendLine("    session_base_dir: str | os.PathLike[str] | None = None,");
        sb.AppendLine(") -> Client:");
        sb.AppendLine("    \"\"\"同期クライアントでホストへ接続します。\"\"\"");
        sb.AppendLine("    ep, tok = resolve_connection(");
        sb.AppendLine("        ENV_PREFIX,");
        sb.AppendLine("        APP_FOLDER,");
        sb.AppendLine("        PACKAGE_NAME,");
        sb.AppendLine("        endpoint=endpoint,");
        sb.AppendLine("        token=token,");
        sb.AppendLine("        pid=pid,");
        sb.AppendLine("        window_title=window_title,");
        sb.AppendLine("        session_base_dir=session_base_dir,");
        sb.AppendLine("    )");
        sb.AppendLine("    return Client(RpcConnection(ep, tok, PACKAGE_NAME, event_decoders=_EVENT_DECODERS))");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("async def connect_async(");
        sb.AppendLine("    endpoint: str | None = None,");
        sb.AppendLine("    token: str | None = None,");
        sb.AppendLine("    *,");
        sb.AppendLine("    pid: int | None = None,");
        sb.AppendLine("    window_title: str | None = None,");
        sb.AppendLine("    session_base_dir: str | os.PathLike[str] | None = None,");
        sb.AppendLine(") -> AsyncClient:");
        sb.AppendLine("    \"\"\"非同期（asyncio）クライアントでホストへ接続します。\"\"\"");
        sb.AppendLine("    ep, tok = resolve_connection(");
        sb.AppendLine("        ENV_PREFIX,");
        sb.AppendLine("        APP_FOLDER,");
        sb.AppendLine("        PACKAGE_NAME,");
        sb.AppendLine("        endpoint=endpoint,");
        sb.AppendLine("        token=token,");
        sb.AppendLine("        pid=pid,");
        sb.AppendLine("        window_title=window_title,");
        sb.AppendLine("        session_base_dir=session_base_dir,");
        sb.AppendLine("    )");
        sb.AppendLine("    conn = await asyncio.to_thread(");
        sb.AppendLine("        RpcConnection,");
        sb.AppendLine("        ep,");
        sb.AppendLine("        tok,");
        sb.AppendLine("        PACKAGE_NAME,");
        sb.AppendLine("        event_decoders=_EVENT_DECODERS,");
        sb.AppendLine("    )");
        sb.AppendLine("    return AsyncClient(conn)");

        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("__all__ = [");
        foreach (string exportName in allExports
            .Distinct(StringComparer.Ordinal)
            .OrderBy(GetAllSortBucket)
            .ThenBy(static n => n, StringComparer.Ordinal))
        {
            sb.Append("    ").Append(NamingHelpers.EscapePythonString(exportName)).AppendLine(",");
        }
        sb.AppendLine("]");

        var tail = new StringBuilder(bodySb.Length + clientSb.Length + (sb.Length - clientInsertPos) + 1024);
        codecHelpers.AppendAll(tail);
        tail.Append(bodySb);
        tail.Append(clientSb);
        tail.Append(sb.ToString(clientInsertPos, sb.Length - clientInsertPos));
        string tailText = tail.ToString();

        var finalPrefix = new StringBuilder(sb.Length + tailText.Length + 32);
        finalPrefix.Append(sb.ToString(0, builtinsImportPos));
        // 型注釈で builtins. 修飾を実際に発行した場合のみ import builtins を出力し ruff F401 を防ぐ。
        if (codecHelpers.UsedBuiltins)
        {
            finalPrefix.AppendLine("import builtins");
        }
        finalPrefix.Append(sb.ToString(builtinsImportPos, clientInsertPos - builtinsImportPos));
        finalPrefix.Append(tailText);
        return finalPrefix.ToString().Replace("\r\n", "\n").TrimEnd('\n') + "\n";
    }

    /// <summary><c>__all__</c> 要素を isort / ruff RUF022 の標準順序バケットへ分類します。</summary>
    private static int GetAllSortBucket(string name)
    {
        if (name.All(static c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
        {
            return 0;
        }
        return name.Length > 0 && char.IsUpper(name[0]) ? 1 : 2;
    }

    /// <summary>契約モデル内のいずれかの型参照が指定種別を含むか再帰的に判定します。</summary>
    private static bool ModelUsesKind(ContractModel model, ModelTypeKind target)
    {
        static bool RefUses(TypeRefModel? r, ModelTypeKind k) =>
            r is not null && (r.Kind == k || RefUses(r.ElementType, k) || RefUses(r.ValueType, k));

        foreach (MethodModel m in model.Methods)
        {
            if (RefUses(m.ReturnType, target)) return true;
            if (m.Parameters.Any(p => RefUses(p.Type, target))) return true;
        }
        foreach (ObjectDefModel o in model.Objects)
        {
            if (o.Properties.Any(p => RefUses(p.Type, target))) return true;
        }
        foreach (UnionDefModel u in model.Unions)
        {
            if (u.Variants.Any(v => v.ObjectModel.Properties.Any(p => RefUses(p.Type, target)))) return true;
        }
        return model.Events.Any(e => RefUses(e.PayloadType, target));
    }

    /// <summary>DTO / バリアント用の <c>@dataclass(slots=True)</c> 定義を出力します。</summary>
    private static void EmitDataclass(
        StringBuilder sb,
        string className,
        ObjectDefModel obj,
        (string Prop, string Tag)? extraDiscriminator,
        PyCodecHelperCollector helpers)
    {
        var shadowed = new HashSet<string>(
            obj.Properties.Select(static p => p.PyName).Where(ShadowableBuiltins.Contains),
            StringComparer.Ordinal);
        string dictT = QualifyBuiltin("dict", shadowed, helpers);
        string strT = QualifyBuiltin("str", shadowed, helpers);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("@dataclass(slots=True)");
        sb.Append("class ").Append(className).AppendLine(":");
        sb.Append("    \"\"\"").Append(NamingHelpers.FormatPythonDocstring(obj.Summary, $"{className} データモデル。")).AppendLine("\"\"\"");
        sb.AppendLine();
        List<PropertyDefModel> required = obj.Properties.Where(p => !p.HasDefault && !p.Type.IsNullable).ToList();
        List<PropertyDefModel> optional = obj.Properties.Where(p => p.HasDefault || p.Type.IsNullable).ToList();
        if (required.Count == 0 && optional.Count == 0)
        {
            sb.AppendLine("    pass");
        }
        else
        {
            foreach (PropertyDefModel p in required)
            {
                sb.Append("    ").Append(p.PyName).Append(": ").AppendLine(PyTypeHint(p.Type, helpers, shadowed));
            }
            foreach (PropertyDefModel p in optional)
            {
                string typeHint = PyTypeHint(p.Type, helpers, shadowed);
                if (p.UsesDefaultFactory && p.PyDefaultLiteral is not null)
                {
                    string line = $"    {p.PyName}: {typeHint} = field(default_factory=lambda: {p.PyDefaultLiteral})";
                    if (line.Length <= 100)
                    {
                        sb.AppendLine(line);
                    }
                    else
                    {
                        sb.Append("    ").Append(p.PyName).Append(": ").Append(typeHint).AppendLine(" = field(");
                        sb.Append("        default_factory=lambda: ").Append(p.PyDefaultLiteral).AppendLine();
                        sb.AppendLine("    )");
                    }
                }
                else
                {
                    string def = p.HasDefault && p.PyDefaultLiteral is not null ? p.PyDefaultLiteral : "None";
                    AppendWrappedAssign(sb, "    ", $"{p.PyName}: {typeHint}", def);
                }
            }
        }
        sb.AppendLine();

        sb.Append("    def to_wire(self) -> ").Append(dictT).Append('[').Append(strT).AppendLine(", Any]:");
        sb.AppendLine("        \"\"\"JSON-RPC 送信用の辞書へ変換します。\"\"\"");
        sb.AppendLine("        return {");
        if (extraDiscriminator is { } disc)
        {
            sb.Append("            ").Append(NamingHelpers.EscapePythonString(disc.Prop)).Append(": ")
                .Append(NamingHelpers.EscapePythonString(disc.Tag)).AppendLine(",");
        }
        foreach (PropertyDefModel p in obj.Properties)
        {
            string kLit = NamingHelpers.EscapePythonString(p.WireName);
            string expr = ToWireExpr(p.Type, "self." + p.PyName, helpers);
            string entryLine = $"            {kLit}: {expr},";
            if (entryLine.Length <= 100)
            {
                sb.AppendLine(entryLine);
            }
            else
            {
                sb.Append("            ").Append(kLit).AppendLine(": (");
                sb.Append("                ").Append(expr).AppendLine();
                sb.AppendLine("            ),");
            }
        }
        sb.AppendLine("        }");
        sb.AppendLine();

        sb.AppendLine("    @classmethod");
        string fromWireSig = $"    def from_wire(cls, _viv_raw: {dictT}[{strT}, Any]) -> {className}:";
        if (fromWireSig.Length <= 100)
        {
            sb.AppendLine(fromWireSig);
        }
        else
        {
            sb.AppendLine("    def from_wire(");
            sb.AppendLine("        cls,");
            sb.Append("        _viv_raw: ").Append(dictT).Append('[').Append(strT).AppendLine(", Any],");
            sb.Append("    ) -> ").Append(className).AppendLine(":");
        }
        sb.AppendLine("        \"\"\"JSON-RPC 辞書からインスタンスを復元します。\"\"\"");
        var localVars = new Dictionary<PropertyDefModel, string>();
        foreach (PropertyDefModel p in obj.Properties)
        {
            string keyLit = NamingHelpers.EscapePythonString(p.WireName);
            bool hasNonNullDefault = p.HasDefault && p.PyDefaultLiteral is not null && p.PyDefaultLiteral != "None";
            if (p.Type.IsNullable && hasNonNullDefault)
            {
                string tmp = $"_viv_r_{p.PyName}";
                string local = $"_viv_v_{p.PyName}";
                localVars[p] = local;
                sb.Append("        if ").Append(keyLit).AppendLine(" in _viv_raw:");
                AppendWrappedAssign(sb, "            ", tmp, $"_viv_raw[{keyLit}]");
                AppendWrappedAssign(sb, "            ", local, $"None if {tmp} is None else {FromWireNonNull(p.Type, tmp, helpers)}");
                sb.AppendLine("        else:");
                AppendWrappedAssign(sb, "            ", local, p.PyDefaultLiteral!);
            }
            else if (p.Type.IsNullable)
            {
                string tmp = $"_viv_r_{p.PyName}";
                string local = $"_viv_v_{p.PyName}";
                localVars[p] = local;
                AppendWrappedAssign(sb, "        ", tmp, $"_viv_raw.get({keyLit})");
                AppendWrappedAssign(sb, "        ", local, $"None if {tmp} is None else {FromWireNonNull(p.Type, tmp, helpers)}");
            }
            else if (p.HasDefault && p.PyDefaultLiteral is not null)
            {
                string local = $"_viv_v_{p.PyName}";
                localVars[p] = local;
                string decoded = FromWireNonNull(p.Type, $"_viv_raw[{keyLit}]", helpers);
                string ternary = $"        {local} = {decoded} if {keyLit} in _viv_raw else {p.PyDefaultLiteral}";
                if (ternary.Length <= 100)
                {
                    // 単一行の三項式にして ruff SIM108 警告を避けつつキー省略と既定値を厳密に区別する。
                    sb.AppendLine(ternary);
                }
                else
                {
                    sb.Append("        if ").Append(keyLit).AppendLine(" in _viv_raw:");
                    AppendWrappedAssign(sb, "            ", local, decoded);
                    sb.AppendLine("        else:");
                    AppendWrappedAssign(sb, "            ", local, p.PyDefaultLiteral);
                }
            }
        }
        sb.AppendLine("        return cls(");
        foreach (PropertyDefModel p in obj.Properties)
        {
            if (localVars.TryGetValue(p, out string? local))
            {
                string argLine = $"            {p.PyName}={local},";
                if (argLine.Length <= 100)
                {
                    sb.AppendLine(argLine);
                }
                else
                {
                    sb.Append("            ").Append(p.PyName).AppendLine("=(");
                    sb.Append("                ").AppendLine(local);
                    sb.AppendLine("            ),");
                }
            }
            else
            {
                string keyLit = NamingHelpers.EscapePythonString(p.WireName);
                string expr = FromWireNonNull(p.Type, $"_viv_raw[{keyLit}]", helpers);
                string argLine = $"            {p.PyName}={expr},";
                if (argLine.Length <= 100)
                {
                    sb.AppendLine(argLine);
                }
                else
                {
                    sb.Append("            ").Append(p.PyName).AppendLine("=(");
                    sb.Append("                ").Append(expr).AppendLine();
                    sb.AppendLine("            ),");
                }
            }
        }
        sb.AppendLine("        )");
    }

    /// <summary>名前空間ごとの同期 / asyncio ラッパークラスを出力します。</summary>
    private static void EmitNamespaceClass(
        StringBuilder sb,
        string className,
        IEnumerable<MethodModel> methods,
        bool isAsync,
        PyCodecHelperCollector helpers)
    {
        List<MethodModel> methodList = methods.ToList();
        var shadowed = new HashSet<string>(
            methodList
                .Select(static m => NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(m.Name)))
                .Where(ShadowableBuiltins.Contains),
            StringComparer.Ordinal);
        sb.AppendLine();
        sb.AppendLine();
        sb.Append("class ").Append(className).AppendLine(":");
        sb.Append("    \"\"\"").Append(className).AppendLine(" 名前空間の RPC メソッド群。\"\"\"");
        sb.AppendLine();
        sb.AppendLine("    def __init__(self, conn: RpcConnection) -> None:");
        sb.AppendLine("        self._conn = conn");
        foreach (MethodModel m in methodList)
        {
            sb.AppendLine();
            EmitMethodDef(sb, m, isAsync, helpers, shadowed);
        }
    }

    /// <summary>単一 RPC メソッドの Python ラッパー関数を出力します。</summary>
    private static void EmitMethodDef(
        StringBuilder sb,
        MethodModel m,
        bool isAsync,
        PyCodecHelperCollector helpers,
        ISet<string>? shadowedBuiltins = null)
    {
        string pyMethod = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(m.Name));
        List<ParamModel> wireParams = m.Parameters.Where(p => p.SpecialKind == SpecialParamKind.None).ToList();
        List<ParamModel> required = wireParams.Where(p => !p.HasDefault && !p.Type!.IsNullable).ToList();
        List<ParamModel> optional = wireParams.Where(p => p.HasDefault || p.Type!.IsNullable).ToList();

        var sigParts = new List<string> { "self" };
        foreach (ParamModel p in required)
        {
            sigParts.Add($"{p.PyName}: {PyTypeHint(p.Type!, helpers, shadowedBuiltins)}");
        }
        foreach (ParamModel p in optional)
        {
            if (p.OmitWhenNone)
            {
                sigParts.Add($"{p.PyName}: {PyTypeHint(p.Type!, helpers, shadowedBuiltins)} | None = None");
            }
            else
            {
                string def = p.HasDefault && p.PyDefaultLiteral is not null ? p.PyDefaultLiteral : "None";
                sigParts.Add($"{p.PyName}: {PyTypeHint(p.Type!, helpers, shadowedBuiltins)} = {def}");
            }
        }
        sigParts.Add("*");
        sigParts.Add($"timeout: {QualifyBuiltin("float", shadowedBuiltins, helpers)} | None = None");
        sigParts.Add("on_progress: ProgressCallback | None = None");

        string retHint = m.ReturnType is null ? "None" : PyTypeHint(m.ReturnType, helpers, shadowedBuiltins);
        string prefix = isAsync ? "async def " : "def ";
        string singleLineSig = $"    {prefix}{pyMethod}({string.Join(", ", sigParts)}) -> {retHint}:";
        if (singleLineSig.Length <= 100)
        {
            sb.AppendLine(singleLineSig);
        }
        else
        {
            sb.Append("    ").Append(prefix).Append(pyMethod).AppendLine("(");
            foreach (string part in sigParts)
            {
                sb.Append("        ").Append(part).AppendLine(",");
            }
            sb.Append("    ) -> ").Append(retHint).AppendLine(":");
        }

        string summary = NamingHelpers.FormatPythonDocstring(m.Summary, $"RPC メソッド {m.WireName} を呼び出す。");
        sb.Append("        \"\"\"").Append(summary).AppendLine("\"\"\"");

        sb.AppendLine("        _viv_params: dict[str, Any] = {}");
        foreach (ParamModel p in wireParams)
        {
            string key = NamingHelpers.EscapePythonString(p.WireName);
            string expr = ToWireNonNull(p.Type!, p.PyName, helpers);
            bool hasNonNullDefault = p.HasDefault && p.PyDefaultLiteral is not null && p.PyDefaultLiteral != "None";
            if (p.Type!.IsNullable && hasNonNullDefault)
            {
                // 非 null 既定値を持つ Nullable 引数で明示的な None を渡した際はキーを省略せず null 送信する。
                string nullExpr = $"None if {p.PyName} is None else {expr}";
                string assignLine = $"        _viv_params[{key}] = {nullExpr}";
                if (assignLine.Length <= 100)
                {
                    sb.AppendLine(assignLine);
                }
                else
                {
                    sb.Append("        _viv_params[").Append(key).AppendLine("] = (");
                    sb.Append("            ").AppendLine(nullExpr);
                    sb.AppendLine("        )");
                }
            }
            else if (p.Type!.IsNullable || p.OmitWhenNone)
            {
                string assignLine = $"            _viv_params[{key}] = {expr}";
                sb.Append("        if ").Append(p.PyName).AppendLine(" is not None:");
                if (assignLine.Length <= 100)
                {
                    sb.AppendLine(assignLine);
                }
                else
                {
                    sb.Append("            _viv_params[").Append(key).AppendLine("] = (");
                    sb.Append("                ").AppendLine(expr);
                    sb.AppendLine("            )");
                }
            }
            else
            {
                string assignLine = $"        _viv_params[{key}] = {expr}";
                if (assignLine.Length <= 100)
                {
                    sb.AppendLine(assignLine);
                }
                else
                {
                    sb.Append("        _viv_params[").Append(key).AppendLine("] = (");
                    sb.Append("            ").AppendLine(expr);
                    sb.AppendLine("        )");
                }
            }
        }

        string invoke = m.IsQuery ? "invoke_query" : "invoke_command";
        string errArg = m.ThrowsPyErrorClass is not null ? $"{m.ThrowsPyErrorClass}._decode" : "None";
        string methodLit = NamingHelpers.EscapePythonString(m.WireName);
        if (isAsync)
        {
            sb.Append("        _viv_res = await self._conn.").Append(invoke).AppendLine("_async(");
        }
        else
        {
            sb.Append("        _viv_res = self._conn.").Append(invoke).AppendLine("(");
        }
        sb.Append("            ").Append(methodLit).AppendLine(",");
        sb.AppendLine("            _viv_params,");
        sb.AppendLine("            timeout=timeout,");
        sb.AppendLine("            on_progress=on_progress,");
        sb.Append("            error_decoder=").Append(errArg).AppendLine(",");
        sb.AppendLine("        )");

        if (m.ReturnType is null)
        {
            sb.AppendLine("        return None");
        }
        else if (m.ReturnType.IsNullable)
        {
            sb.AppendLine("        if _viv_res is None:");
            sb.AppendLine("            return None");
            AppendWrappedReturn(sb, "        ", FromWireNonNull(m.ReturnType, "_viv_res", helpers));
        }
        else if (!m.IsQuery)
        {
            sb.AppendLine("        if _viv_res is None:");
            sb.AppendLine("            if self._conn.in_batch_transaction:");
            sb.AppendLine("                return cast(Any, None)");
            sb.AppendLine("            raise VivariumValidationError(-32002, \"ホストから予期しない null 応答を受信しました。\")");
            AppendWrappedReturn(sb, "        ", FromWireNonNull(m.ReturnType, "_viv_res", helpers));
        }
        else
        {
            sb.AppendLine("        if _viv_res is None:");
            sb.AppendLine("            raise VivariumValidationError(-32002, \"ホストから予期しない null 応答を受信しました。\")");
            AppendWrappedReturn(sb, "        ", FromWireNonNull(m.ReturnType, "_viv_res", helpers));
        }
    }

    /// <summary>100 文字を超える代入式を括弧で折り返して出力します。</summary>
    private static void AppendWrappedAssign(StringBuilder sb, string indent, string lhs, string expr)
    {
        string single = $"{indent}{lhs} = {expr}";
        if (single.Length <= 100)
        {
            sb.AppendLine(single);
            return;
        }
        sb.Append(indent).Append(lhs).AppendLine(" = (");
        sb.Append(indent).Append("    ").AppendLine(expr);
        sb.Append(indent).AppendLine(")");
    }

    /// <summary>100 文字を超える <c>return</c> 式を括弧で折り返して出力します。</summary>
    private static void AppendWrappedReturn(StringBuilder sb, string indent, string expr)
    {
        string single = $"{indent}return {expr}";
        if (single.Length <= 100)
        {
            sb.AppendLine(single);
            return;
        }
        sb.Append(indent).AppendLine("return (");
        sb.Append(indent).Append("    ").AppendLine(expr);
        sb.Append(indent).AppendLine(")");
    }

    /// <summary>null 許容性を反映した Python 型ヒント文字列を返します。</summary>
    private static string PyTypeHint(TypeRefModel t, PyCodecHelperCollector helpers, ISet<string>? shadowedBuiltins = null)
    {
        string core = PyTypeNonNull(t, helpers, shadowedBuiltins);
        return t.IsNullable ? $"{core} | None" : core;
    }

    /// <summary>非 null Python 型ヒント文字列を返します。</summary>
    private static string PyTypeNonNull(TypeRefModel t, PyCodecHelperCollector helpers, ISet<string>? shadowedBuiltins = null)
    {
        switch (t.Kind)
        {
            case ModelTypeKind.Bool:
                return QualifyBuiltin("bool", shadowedBuiltins, helpers);
            case ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16
                or ModelTypeKind.Int32 or ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64:
                return QualifyBuiltin("int", shadowedBuiltins, helpers);
            case ModelTypeKind.Half or ModelTypeKind.Float or ModelTypeKind.Double or ModelTypeKind.TimeSpan:
                return QualifyBuiltin("float", shadowedBuiltins, helpers);
            case ModelTypeKind.Decimal:
                return "Decimal";
            case ModelTypeKind.String or ModelTypeKind.Guid or ModelTypeKind.DateTimeOffset:
                return QualifyBuiltin("str", shadowedBuiltins, helpers);
            case ModelTypeKind.Bytes:
                return QualifyBuiltin("bytes", shadowedBuiltins, helpers);
            case ModelTypeKind.BlobRef:
                return "BlobRef";
            case ModelTypeKind.TensorRef:
                return "TensorRef";
            case ModelTypeKind.Enum or ModelTypeKind.Object or ModelTypeKind.Union:
                return NamingHelpers.ToPascalCase(t.NamedTypeId);
            // メソッド名やフィールド名による組み込み型シャドウを防ぐため builtins 経由で修飾します。
            case ModelTypeKind.List:
                helpers.MarkBuiltinsUsed();
                return $"builtins.list[{PyTypeHint(t.ElementType!, helpers, shadowedBuiltins)}]";
            case ModelTypeKind.Map:
                helpers.MarkBuiltinsUsed();
                return $"builtins.dict[{QualifyBuiltin("str", shadowedBuiltins, helpers)}, {PyTypeHint(t.ValueType!, helpers, shadowedBuiltins)}]";
            default:
                return "Any";
        }
    }

    /// <summary>null 許容性を反映したワイヤ辞書変換式を返します。</summary>
    private static string ToWireExpr(TypeRefModel t, string v, PyCodecHelperCollector helpers, int depth = 0) =>
        t.IsNullable ? $"(None if {v} is None else {ToWireNonNull(t, v, helpers, depth)})" : ToWireNonNull(t, v, helpers, depth);

    /// <summary>非 null 値のワイヤ辞書変換式を返します。</summary>
    private static string ToWireNonNull(TypeRefModel t, string v, PyCodecHelperCollector helpers, int depth = 0)
    {
        switch (t.Kind)
        {
            case ModelTypeKind.Bytes:
                return $"base64.b64encode({v}).decode(\"ascii\")";
            case ModelTypeKind.Decimal:
                return $"{helpers.GetOrAddDecimalEncoder()}({v})";
            case ModelTypeKind.Enum:
                return $"{v}.value if isinstance({v}, Enum) else {v}";
            case ModelTypeKind.BlobRef or ModelTypeKind.TensorRef or ModelTypeKind.Object or ModelTypeKind.Union:
                return $"{v}.to_wire()";
            case ModelTypeKind.List:
                if (depth > 0 || t.ElementType!.Kind is ModelTypeKind.List or ModelTypeKind.Map)
                {
                    return $"{helpers.GetOrAddEncoder(t)}({v})";
                }
                string listExpr = $"[{ToWireExpr(t.ElementType!, $"_it{depth}", helpers, depth + 1)} for _it{depth} in {v}]";
                return listExpr.Length > 64 ? $"{helpers.GetOrAddEncoder(t)}({v})" : listExpr;
            case ModelTypeKind.Map:
                if (depth > 0 || t.ValueType!.Kind is ModelTypeKind.List or ModelTypeKind.Map)
                {
                    return $"{helpers.GetOrAddEncoder(t)}({v})";
                }
                string mapExpr = $"{{_k{depth}: {ToWireExpr(t.ValueType!, $"_v{depth}", helpers, depth + 1)} for _k{depth}, _v{depth} in {v}.items()}}";
                return mapExpr.Length > 64 ? $"{helpers.GetOrAddEncoder(t)}({v})" : mapExpr;
            default:
                return v;
        }
    }

    /// <summary>非 null ワイヤ値から Python 値へ復元する式を返します。</summary>
    private static string FromWireNonNull(TypeRefModel t, string v, PyCodecHelperCollector helpers, int depth = 0)
    {
        switch (t.Kind)
        {
            case ModelTypeKind.Bytes:
                return $"base64.b64decode({v}, validate=True)";
            case ModelTypeKind.Bool:
                return $"bool({v})";
            case ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16
                or ModelTypeKind.Int32 or ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64:
                return $"int({v})";
            case ModelTypeKind.Half or ModelTypeKind.Float or ModelTypeKind.Double or ModelTypeKind.TimeSpan:
                return $"float({v})";
            case ModelTypeKind.Decimal:
                return $"{helpers.GetOrAddDecimalDecoder()}({v})";
            case ModelTypeKind.String or ModelTypeKind.Guid or ModelTypeKind.DateTimeOffset:
                return $"str({v})";
            case ModelTypeKind.BlobRef:
                return $"BlobRef.from_wire({v})";
            case ModelTypeKind.TensorRef:
                return $"TensorRef.from_wire({v})";
            case ModelTypeKind.Enum:
                return $"{NamingHelpers.ToPascalCase(t.NamedTypeId)}({v})";
            case ModelTypeKind.Object:
                return $"{NamingHelpers.ToPascalCase(t.NamedTypeId)}.from_wire({v})";
            case ModelTypeKind.Union:
                return $"_from_wire_{t.NamedTypeId}({v})";
            case ModelTypeKind.List:
                if (depth > 0 || t.ElementType!.Kind is ModelTypeKind.List or ModelTypeKind.Map)
                {
                    return $"{helpers.GetOrAddDecoder(t)}({v})";
                }
                string listElem = t.ElementType!.IsNullable
                    ? $"(None if _it{depth} is None else {FromWireNonNull(t.ElementType!, $"_it{depth}", helpers, depth + 1)})"
                    : FromWireNonNull(t.ElementType!, $"_it{depth}", helpers, depth + 1);
                string listExpr = $"[{listElem} for _it{depth} in {v}]";
                return listExpr.Length > 64 ? $"{helpers.GetOrAddDecoder(t)}({v})" : listExpr;
            case ModelTypeKind.Map:
                if (depth > 0 || t.ValueType!.Kind is ModelTypeKind.List or ModelTypeKind.Map)
                {
                    return $"{helpers.GetOrAddDecoder(t)}({v})";
                }
                string mapVal = t.ValueType!.IsNullable
                    ? $"(None if _v{depth} is None else {FromWireNonNull(t.ValueType!, $"_v{depth}", helpers, depth + 1)})"
                    : FromWireNonNull(t.ValueType!, $"_v{depth}", helpers, depth + 1);
                string mapExpr = $"{{str(_k{depth}): {mapVal} for _k{depth}, _v{depth} in {v}.items()}}";
                return mapExpr.Length > 64 ? $"{helpers.GetOrAddDecoder(t)}({v})" : mapExpr;
            default:
                return v;
        }
    }

    /// <summary>ネストした List / Map および有限 Decimal 変換を短い Python ヘルパー関数へ分解して保持します。</summary>
    private sealed class PyCodecHelperCollector
    {
        /// <summary>重複排除用エンコーダーキー表。</summary>
        private readonly Dictionary<string, string> _encoderNames = new(StringComparer.Ordinal);
        /// <summary>重複排除用デコーダーキー表。</summary>
        private readonly Dictionary<string, string> _decoderNames = new(StringComparer.Ordinal);
        /// <summary>有限 Decimal エンコーダー生成済みフラグ。</summary>
        private bool _hasDecimalEncoder;
        /// <summary>有限 Decimal デコーダー生成済みフラグ。</summary>
        private bool _hasDecimalDecoder;
        /// <summary>型注釈で <c>builtins.</c> 修飾を実際に発行したかどうかを示します。</summary>
        public bool UsedBuiltins { get; private set; }

        /// <summary>出力順に保持したヘルパー関数ソース一覧。</summary>
        private readonly List<string> _defs = [];

        /// <summary>型注釈で <c>builtins.</c> 修飾を発行したことを記録します。</summary>
        public void MarkBuiltinsUsed() => UsedBuiltins = true;

        /// <summary>非有限 Decimal（NaN / Infinity）を拒否して 10 進文字列化するヘルパー関数名を取得または登録します。</summary>
        public string GetOrAddDecimalEncoder()
        {
            const string name = "_viv_enc_dec";
            if (_hasDecimalEncoder)
            {
                return name;
            }
            _hasDecimalEncoder = true;
            _defs.Add(
                "def _viv_enc_dec(_viv_val: Decimal) -> str:\n"
                + "    \"\"\"有限の Decimal を 10 進文字列へ変換する。\"\"\"\n"
                + "    if not _viv_val.is_finite():\n"
                + "        raise ValueError(\"非有限の Decimal (NaN / Infinity) は送信できません。\")\n"
                + "    return str(_viv_val)");
            return name;
        }

        /// <summary>非有限 Decimal（NaN / Infinity）を拒否して Decimal へ復元するヘルパー関数名を取得または登録します。</summary>
        public string GetOrAddDecimalDecoder()
        {
            const string name = "_viv_dec_dec";
            if (_hasDecimalDecoder)
            {
                return name;
            }
            _hasDecimalDecoder = true;
            _defs.Add(
                "def _viv_dec_dec(_viv_val: Any) -> Decimal:\n"
                + "    \"\"\"ワイヤ値から有限の Decimal を復元する。\"\"\"\n"
                + "    _viv_d = Decimal(str(_viv_val))\n"
                + "    if not _viv_d.is_finite():\n"
                + "        raise ValueError(\"非有限の Decimal (NaN / Infinity) は受信できません。\")\n"
                + "    return _viv_d");
            return name;
        }

        /// <summary>指定コレクション型をワイヤ形式へ変換する 1 階層ヘルパー関数名を取得または登録します。</summary>
        public string GetOrAddEncoder(TypeRefModel t)
        {
            string key = BuildTypeKey(t);
            if (_encoderNames.TryGetValue(key, out string? existing))
            {
                return existing;
            }
            string name = $"_viv_enc_{_encoderNames.Count}";
            _encoderNames[key] = name;
            var helperSb = new StringBuilder(256);
            helperSb.Append("def ").Append(name).AppendLine("(_viv_val: Any) -> Any:");
            helperSb.AppendLine("    \"\"\"コレクションをワイヤ形式へ変換する。\"\"\"");
            if (t.Kind == ModelTypeKind.List)
            {
                // depth=1 で再帰呼び出しし、内側 List/Map が必ず別ヘルパーへ分離されることを保証する。
                string elemExpr = ToWireExpr(t.ElementType!, "_it", this, 1);
                string single = $"    return [{elemExpr} for _it in _viv_val]";
                if (single.Length <= 100)
                {
                    helperSb.AppendLine(single);
                }
                else
                {
                    helperSb.AppendLine("    return [");
                    helperSb.Append("        ").AppendLine(elemExpr);
                    helperSb.AppendLine("        for _it in _viv_val");
                    helperSb.AppendLine("    ]");
                }
            }
            else
            {
                string valExpr = ToWireExpr(t.ValueType!, "_v", this, 1);
                string single = $"    return {{_k: {valExpr} for _k, _v in _viv_val.items()}}";
                if (single.Length <= 100)
                {
                    helperSb.AppendLine(single);
                }
                else
                {
                    helperSb.AppendLine("    return {");
                    helperSb.Append("        _k: ").AppendLine(valExpr);
                    helperSb.AppendLine("        for _k, _v in _viv_val.items()");
                    helperSb.AppendLine("    }");
                }
            }
            _defs.Add(helperSb.ToString().TrimEnd());
            return name;
        }

        /// <summary>指定コレクション型をワイヤ形式から復元する 1 階層ヘルパー関数名を取得または登録します。</summary>
        public string GetOrAddDecoder(TypeRefModel t)
        {
            string key = BuildTypeKey(t);
            if (_decoderNames.TryGetValue(key, out string? existing))
            {
                return existing;
            }
            string name = $"_viv_dec_{_decoderNames.Count}";
            _decoderNames[key] = name;
            var helperSb = new StringBuilder(256);
            helperSb.Append("def ").Append(name).AppendLine("(_viv_val: Any) -> Any:");
            helperSb.AppendLine("    \"\"\"ワイヤ形式からコレクションを復元する。\"\"\"");
            if (t.Kind == ModelTypeKind.List)
            {
                string elemExpr = t.ElementType!.IsNullable
                    ? $"None if _it is None else {FromWireNonNull(t.ElementType!, "_it", this, 1)}"
                    : FromWireNonNull(t.ElementType!, "_it", this, 1);
                string single = $"    return [{elemExpr} for _it in _viv_val]";
                if (single.Length <= 100)
                {
                    helperSb.AppendLine(single);
                }
                else
                {
                    helperSb.AppendLine("    return [");
                    helperSb.Append("        ").AppendLine(elemExpr);
                    helperSb.AppendLine("        for _it in _viv_val");
                    helperSb.AppendLine("    ]");
                }
            }
            else
            {
                string valExpr = t.ValueType!.IsNullable
                    ? $"None if _v is None else {FromWireNonNull(t.ValueType!, "_v", this, 1)}"
                    : FromWireNonNull(t.ValueType!, "_v", this, 1);
                string single = $"    return {{str(_k): {valExpr} for _k, _v in _viv_val.items()}}";
                if (single.Length <= 100)
                {
                    helperSb.AppendLine(single);
                }
                else
                {
                    helperSb.AppendLine("    return {");
                    helperSb.Append("        str(_k): ").AppendLine(valExpr);
                    helperSb.AppendLine("        for _k, _v in _viv_val.items()");
                    helperSb.AppendLine("    }");
                }
            }
            _defs.Add(helperSb.ToString().TrimEnd());
            return name;
        }

        /// <summary>収集済みの全ヘルパー関数定義を出力先へ書き込みます。</summary>
        public void AppendAll(StringBuilder sb)
        {
            foreach (string def in _defs)
            {
                sb.AppendLine();
                sb.AppendLine();
                sb.AppendLine(def);
            }
        }

        /// <summary>重複排除用の再帰型シグネチャキーを生成します。</summary>
        private static string BuildTypeKey(TypeRefModel t) =>
            $"{t.Kind}:{(t.IsNullable ? '?' : '!')}:{t.NamedTypeId}:"
            + (t.ElementType is not null ? $"[{BuildTypeKey(t.ElementType)}]" : "")
            + (t.ValueType is not null ? $"{{{BuildTypeKey(t.ValueType)}}}" : "");
    }
}
