using System.Text;

namespace VivariumSharp.Generator;

/// <summary>
/// <see cref="ContractModel"/> から直接、外部 PyPI 依存ゼロの Python 3.11+ ゲスト SDK（<c>__init__.py</c>）を生成します。
/// </summary>
internal static class PythonSdkEmitter
{
    public static string EmitInitPy(ContractModel model)
    {
        var sb = new StringBuilder(12 * 1024);
        sb.AppendLine("# 生成ファイル: VivariumSharp Python ゲスト SDK（直接編集しないでください）");
        sb.AppendLine("from __future__ import annotations");
        sb.AppendLine();
        sb.AppendLine("import asyncio");
        sb.AppendLine("import base64");
        sb.AppendLine("import os");
        sb.AppendLine("from collections.abc import Callable");
        sb.AppendLine("from dataclasses import dataclass");
        sb.AppendLine("from enum import Enum");
        sb.AppendLine("from types import TracebackType");
        sb.AppendLine("from typing import Any, Self, TypeAlias");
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
        sb.AppendLine("    discover_sessions as _discover_sessions,");
        sb.AppendLine("    resolve_connection,");
        sb.AppendLine(")");
        sb.AppendLine("from ._shm import BlobRef, SharedBlob, SharedTensor, TensorRef");
        sb.AppendLine();
        sb.Append("PACKAGE_NAME = ").AppendLine(NamingHelpers.EscapePythonString(model.PackageName));
        sb.Append("ENV_PREFIX = ").AppendLine(NamingHelpers.EscapePythonString(model.EnvPrefix));
        sb.Append("APP_FOLDER = ").AppendLine(NamingHelpers.EscapePythonString(model.AppFolder));
        sb.AppendLine();

        // Enums
        foreach (EnumDefModel en in model.Enums)
        {
            string pyName = NamingHelpers.ToPascalCase(en.Id);
            sb.Append("class ").Append(pyName).AppendLine("(str, Enum):");
            if (!string.IsNullOrEmpty(en.Summary))
            {
                sb.Append("    \"\"\"").Append(en.Summary).AppendLine("\"\"\"");
            }
            foreach (EnumMemberModel m in en.Members)
            {
                sb.Append("    ").Append(m.PyName).Append(" = ").Append(NamingHelpers.EscapePythonString(m.WireName)).AppendLine();
            }
            sb.AppendLine();
        }

        // Objects
        foreach (ObjectDefModel obj in model.Objects)
        {
            EmitDataclass(sb, NamingHelpers.ToPascalCase(obj.Id), obj, extraDiscriminator: null);
        }

        // Unions
        foreach (UnionDefModel union in model.Unions)
        {
            string unionName = NamingHelpers.ToPascalCase(union.Id);
            foreach (UnionVariantModel v in union.Variants)
            {
                EmitDataclass(sb, v.PyClassName, v.ObjectModel, extraDiscriminator: (union.DiscriminatorProperty, v.TagName));
            }
            string variantNames = string.Join(" | ", union.Variants.Select(v => v.PyClassName));
            sb.Append(unionName).Append(": TypeAlias = ").AppendLine(variantNames);
            sb.AppendLine();

            sb.Append("def _from_wire_").Append(union.Id).Append("(raw: dict[str, Any]) -> ").Append(unionName).AppendLine(":");
            sb.Append("    tag = raw.get(").Append(NamingHelpers.EscapePythonString(union.DiscriminatorProperty)).AppendLine(")");
            foreach (UnionVariantModel v in union.Variants)
            {
                sb.Append("    if tag == ").Append(NamingHelpers.EscapePythonString(v.TagName)).Append(": return ").Append(v.PyClassName).AppendLine(".from_wire(raw)");
            }
            sb.AppendLine("    raise ValueError(f\"未知の判別子です: {tag!r}\")");
            sb.AppendLine();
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
            string decodeExpr = model.Unions.Any(u => u.Id == tid)
                ? $"_from_wire_{tid}(data)"
                : $"{detailPy}.from_wire(data)";
            sb.Append("class ").Append(errClass).AppendLine("(VivariumDomainError):");
            sb.Append("    \"\"\"").Append(detailPy).AppendLine(" 型のドメインエラー。\"\"\"");
            sb.Append("    detail: ").AppendLine(detailPy);
            sb.AppendLine();
            sb.Append("    @classmethod");
            sb.AppendLine();
            sb.Append("    def _decode(cls, message: str, data: Any) -> ").Append(errClass).AppendLine(":");
            sb.Append("        return cls(message, ").Append(decodeExpr).AppendLine(", data)");
            sb.AppendLine();
        }

        // Events
        sb.AppendLine("class Events:");
        sb.AppendLine("    \"\"\"ホストから配信されるイベントトピック定数。\"\"\"");
        if (model.Events.Count == 0)
        {
            sb.AppendLine("    pass");
        }
        else
        {
            foreach (EventModel ev in model.Events)
            {
                sb.Append("    ").Append(ev.PyConstName).Append(" = ").Append(NamingHelpers.EscapePythonString(ev.Topic)).AppendLine();
            }
        }
        sb.AppendLine();

        // Group methods by namespace
        var nsGroups = model.Methods
            .GroupBy(m => m.Namespace, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        foreach (IGrouping<string, MethodModel> group in nsGroups)
        {
            if (string.IsNullOrEmpty(group.Key)) continue;
            string syncNs = NamingHelpers.ToPascalCase(group.Key) + "Namespace";
            EmitNamespaceClass(sb, syncNs, group, isAsync: false);
            string asyncNs = "Async" + syncNs;
            EmitNamespaceClass(sb, asyncNs, group, isAsync: true);
        }

        // Sync Client
        sb.AppendLine("class Client:");
        sb.AppendLine("    \"\"\"同期（スレッドセーフ）VivariumSharp クライアント。\"\"\"");
        sb.AppendLine();
        sb.AppendLine("    def __init__(self, conn: RpcConnection) -> None:");
        sb.AppendLine("        self._conn = conn");
        foreach (IGrouping<string, MethodModel> group in nsGroups)
        {
            if (string.IsNullOrEmpty(group.Key)) continue;
            string attr = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(group.Key));
            string cls = NamingHelpers.ToPascalCase(group.Key) + "Namespace";
            sb.Append("        self.").Append(attr).Append(" = ").Append(cls).AppendLine("(conn)");
        }
        sb.AppendLine();
        foreach (MethodModel m in model.Methods.Where(x => string.IsNullOrEmpty(x.Namespace)))
        {
            EmitMethodDef(sb, m, isAsync: false);
        }
        sb.AppendLine("    def ping(self) -> dict[str, Any]:");
        sb.AppendLine("        \"\"\"ホストの生存確認情報を取得します。\"\"\"");
        sb.AppendLine("        return self._conn.call_raw(\"rpc.ping\", {})");
        sb.AppendLine();
        sb.AppendLine("    def transaction(self, label: str = \"Transaction\", *, interactive: bool = False) -> TransactionContext:");
        sb.AppendLine("        \"\"\"バッチまたは対話型トランザクションスコープを開始します。\"\"\"");
        sb.AppendLine("        return TransactionContext(self._conn, label, interactive=interactive)");
        sb.AppendLine();
        sb.AppendLine("    def alloc_blob(self, byte_length: int, *, read_only: bool = False) -> SharedBlob:");
        sb.AppendLine("        \"\"\"セッション所有の共有メモリバイトバッファを確保します。\"\"\"");
        sb.AppendLine("        return self._conn.alloc_blob(byte_length, read_only=read_only)");
        sb.AppendLine();
        sb.AppendLine("    def alloc_tensor(self, shape: list[int] | tuple[int, ...], dtype: str = \"f32\", *, read_only: bool = False) -> SharedTensor:");
        sb.AppendLine("        \"\"\"セッション所有の DLPack 共有メモリテンソルを確保します。\"\"\"");
        sb.AppendLine("        return self._conn.alloc_tensor(shape, dtype, read_only=read_only)");
        sb.AppendLine();
        sb.AppendLine("    def open_blob(self, ref: BlobRef, *, release: bool | None = None) -> SharedBlob:");
        sb.AppendLine("        \"\"\"ホストから受け取った BlobRef をゼロコピーで開きます。\"\"\"");
        sb.AppendLine("        return self._conn.open_blob(ref, release=release)");
        sb.AppendLine();
        sb.AppendLine("    def open_tensor(self, ref: TensorRef, *, release: bool | None = None) -> SharedTensor:");
        sb.AppendLine("        \"\"\"ホストから受け取った TensorRef をゼロコピーで開きます。\"\"\"");
        sb.AppendLine("        return self._conn.open_tensor(ref, release=release)");
        sb.AppendLine();
        sb.AppendLine("    def add_event_listener(self, cb: EventCallback) -> Callable[[], None]:");
        sb.AppendLine("        \"\"\"イベント受信リスナーを登録します。戻り値を呼ぶと解除されます。\"\"\"");
        sb.AppendLine("        return self._conn.add_event_listener(cb)");
        sb.AppendLine();
        sb.AppendLine("    def poll_event(self, timeout: float | None = 0.0) -> tuple[str, Any] | None:");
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
        sb.AppendLine("    def __exit__(self, *_exc: object) -> None:");
        sb.AppendLine("        self.close()");
        sb.AppendLine();

        // Async Client
        sb.AppendLine("class AsyncClient:");
        sb.AppendLine("    \"\"\"asyncio 対応の VivariumSharp クライアント。\"\"\"");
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
        sb.AppendLine();
        foreach (MethodModel m in model.Methods.Where(x => string.IsNullOrEmpty(x.Namespace)))
        {
            EmitMethodDef(sb, m, isAsync: true);
        }
        sb.AppendLine("    async def ping(self) -> dict[str, Any]:");
        sb.AppendLine("        \"\"\"ホストの生存確認情報を取得します。\"\"\"");
        sb.AppendLine("        return await asyncio.to_thread(self._conn.call_raw, \"rpc.ping\", {})");
        sb.AppendLine();
        sb.AppendLine("    def transaction(self, label: str = \"Transaction\", *, interactive: bool = False) -> AsyncTransactionContext:");
        sb.AppendLine("        \"\"\"非同期トランザクションスコープを開始します。\"\"\"");
        sb.AppendLine("        return AsyncTransactionContext(self._conn, label, interactive=interactive)");
        sb.AppendLine();
        sb.AppendLine("    async def alloc_blob(self, byte_length: int, *, read_only: bool = False) -> SharedBlob:");
        sb.AppendLine("        return await asyncio.to_thread(self._conn.alloc_blob, byte_length, read_only=read_only)");
        sb.AppendLine();
        sb.AppendLine("    async def alloc_tensor(self, shape: list[int] | tuple[int, ...], dtype: str = \"f32\", *, read_only: bool = False) -> SharedTensor:");
        sb.AppendLine("        return await asyncio.to_thread(self._conn.alloc_tensor, shape, dtype, read_only=read_only)");
        sb.AppendLine();
        sb.AppendLine("    def open_blob(self, ref: BlobRef, *, release: bool | None = None) -> SharedBlob:");
        sb.AppendLine("        return self._conn.open_blob(ref, release=release)");
        sb.AppendLine();
        sb.AppendLine("    def open_tensor(self, ref: TensorRef, *, release: bool | None = None) -> SharedTensor:");
        sb.AppendLine("        return self._conn.open_tensor(ref, release=release)");
        sb.AppendLine();
        sb.AppendLine("    def add_event_listener(self, cb: EventCallback) -> Callable[[], None]:");
        sb.AppendLine("        return self._conn.add_event_listener(cb)");
        sb.AppendLine();
        sb.AppendLine("    def close(self) -> None:");
        sb.AppendLine("        self._conn.close()");
        sb.AppendLine();
        sb.AppendLine("    async def __aenter__(self) -> Self:");
        sb.AppendLine("        return self");
        sb.AppendLine();
        sb.AppendLine("    async def __aexit__(self, *_exc: object) -> None:");
        sb.AppendLine("        self.close()");
        sb.AppendLine();

        // Top-level helpers
        sb.AppendLine("def discover_sessions(*, pid: int | None = None, window_title: str | None = None, session_base_dir: str | os.PathLike[str] | None = None) -> list[dict[str, Any]]:");
        sb.AppendLine("    \"\"\"稼働中のホストセッション一覧を検索します。\"\"\"");
        sb.AppendLine("    return _discover_sessions(APP_FOLDER, PACKAGE_NAME, pid=pid, window_title=window_title, session_base_dir=session_base_dir)");
        sb.AppendLine();
        sb.AppendLine("def connect(endpoint: str | None = None, token: str | None = None, *, pid: int | None = None, window_title: str | None = None, session_base_dir: str | os.PathLike[str] | None = None) -> Client:");
        sb.AppendLine("    \"\"\"同期クライアントでホストへ接続します。\"\"\"");
        sb.AppendLine("    ep, tok = resolve_connection(ENV_PREFIX, APP_FOLDER, PACKAGE_NAME, endpoint=endpoint, token=token, pid=pid, window_title=window_title, session_base_dir=session_base_dir)");
        sb.AppendLine("    return Client(RpcConnection(ep, tok, PACKAGE_NAME))");
        sb.AppendLine();
        sb.AppendLine("async def connect_async(endpoint: str | None = None, token: str | None = None, *, pid: int | None = None, window_title: str | None = None, session_base_dir: str | os.PathLike[str] | None = None) -> AsyncClient:");
        sb.AppendLine("    \"\"\"asyncio クライアントでホストへ接続します。\"\"\"");
        sb.AppendLine("    ep, tok = resolve_connection(ENV_PREFIX, APP_FOLDER, PACKAGE_NAME, endpoint=endpoint, token=token, pid=pid, window_title=window_title, session_base_dir=session_base_dir)");
        sb.AppendLine("    conn = await asyncio.to_thread(RpcConnection, ep, tok, PACKAGE_NAME)");
        sb.AppendLine("    return AsyncClient(conn)");

        return sb.ToString();
    }

    private static void EmitDataclass(StringBuilder sb, string className, ObjectDefModel obj, (string Prop, string Tag)? extraDiscriminator)
    {
        sb.AppendLine("@dataclass(slots=True)");
        sb.Append("class ").Append(className).AppendLine(":");
        if (!string.IsNullOrEmpty(obj.Summary))
        {
            sb.Append("    \"\"\"").Append(obj.Summary).AppendLine("\"\"\"");
        }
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
                sb.Append("    ").Append(p.PyName).Append(": ").AppendLine(PyTypeHint(p.Type));
            }
            foreach (PropertyDefModel p in optional)
            {
                string def = p.HasDefault && p.PyDefaultLiteral is not null ? p.PyDefaultLiteral : "None";
                sb.Append("    ").Append(p.PyName).Append(": ").Append(PyTypeHint(p.Type)).Append(" = ").AppendLine(def);
            }
        }
        sb.AppendLine();

        sb.AppendLine("    def to_wire(self) -> dict[str, Any]:");
        sb.AppendLine("        \"\"\"JSON-RPC 送信用の辞書へ変換します。\"\"\"");
        sb.AppendLine("        return {");
        if (extraDiscriminator is { } disc)
        {
            sb.Append("            ").Append(NamingHelpers.EscapePythonString(disc.Prop)).Append(": ")
                .Append(NamingHelpers.EscapePythonString(disc.Tag)).AppendLine(",");
        }
        foreach (PropertyDefModel p in obj.Properties)
        {
            sb.Append("            ").Append(NamingHelpers.EscapePythonString(p.WireName)).Append(": ")
                .Append(ToWireExpr(p.Type, "self." + p.PyName)).AppendLine(",");
        }
        sb.AppendLine("        }");
        sb.AppendLine();

        sb.AppendLine("    @classmethod");
        sb.Append("    def from_wire(cls, raw: dict[str, Any]) -> ").Append(className).AppendLine(":");
        sb.AppendLine("        \"\"\"JSON-RPC 辞書からインスタンスを復元します。\"\"\"");
        sb.AppendLine("        return cls(");
        foreach (PropertyDefModel p in obj.Properties)
        {
            string keyLit = NamingHelpers.EscapePythonString(p.WireName);
            string getExpr = p.Type.IsNullable
                ? $"raw.get({keyLit})"
                : p.HasDefault
                    ? $"raw.get({keyLit}, {p.PyDefaultLiteral ?? "None"})"
                    : $"raw[{keyLit}]";
            if (p.Type.IsNullable || p.HasDefault)
            {
                sb.Append("            ").Append(p.PyName).Append("=(None if ").Append(getExpr).Append(" is None else ")
                    .Append(FromWireNonNull(p.Type, getExpr)).AppendLine("),");
            }
            else
            {
                sb.Append("            ").Append(p.PyName).Append('=').Append(FromWireNonNull(p.Type, getExpr)).AppendLine(",");
            }
        }
        sb.AppendLine("        )");
        sb.AppendLine();
    }

    private static void EmitNamespaceClass(StringBuilder sb, string className, IEnumerable<MethodModel> methods, bool isAsync)
    {
        sb.Append("class ").Append(className).AppendLine(":");
        sb.AppendLine("    def __init__(self, conn: RpcConnection) -> None:");
        sb.AppendLine("        self._conn = conn");
        sb.AppendLine();
        foreach (MethodModel m in methods)
        {
            EmitMethodDef(sb, m, isAsync);
        }
    }

    private static void EmitMethodDef(StringBuilder sb, MethodModel m, bool isAsync)
    {
        string pyMethod = NamingHelpers.EscapePythonIdent(NamingHelpers.ToSnakeCase(m.Name));
        List<ParamModel> wireParams = m.Parameters.Where(p => p.SpecialKind == SpecialParamKind.None).ToList();
        List<ParamModel> required = wireParams.Where(p => !p.HasDefault && !p.Type!.IsNullable).ToList();
        List<ParamModel> optional = wireParams.Where(p => p.HasDefault || p.Type!.IsNullable).ToList();

        var sigParts = new List<string> { "self" };
        foreach (ParamModel p in required)
        {
            sigParts.Add($"{p.PyName}: {PyTypeHint(p.Type!)}");
        }
        foreach (ParamModel p in optional)
        {
            string def = p.HasDefault && p.PyDefaultLiteral is not null ? p.PyDefaultLiteral : "None";
            sigParts.Add($"{p.PyName}: {PyTypeHint(p.Type!)} = {def}");
        }
        sigParts.Add("*");
        sigParts.Add("timeout: float | None = None");
        sigParts.Add("on_progress: ProgressCallback | None = None");

        string retHint = m.ReturnType is null ? "None" : PyTypeHint(m.ReturnType);
        string prefix = isAsync ? "async def " : "def ";
        sb.Append("    ").Append(prefix).Append(pyMethod).Append('(').Append(string.Join(", ", sigParts)).Append(") -> ").Append(retHint).AppendLine(":");
        if (!string.IsNullOrEmpty(m.Summary))
        {
            sb.Append("        \"\"\"").Append(m.Summary).AppendLine("\"\"\"");
        }

        sb.AppendLine("        _params: dict[str, Any] = {}");
        foreach (ParamModel p in wireParams)
        {
            string key = NamingHelpers.EscapePythonString(p.WireName);
            if (p.Type!.IsNullable)
            {
                sb.Append("        if ").Append(p.PyName).Append(" is not None: _params[").Append(key).Append("] = ")
                    .Append(ToWireNonNull(p.Type!, p.PyName)).AppendLine();
            }
            else
            {
                sb.Append("        _params[").Append(key).Append("] = ").Append(ToWireNonNull(p.Type!, p.PyName)).AppendLine();
            }
        }

        string invoke = m.IsQuery ? "invoke_query" : "invoke_command";
        string errArg = m.ThrowsPyErrorClass is not null ? $"{m.ThrowsPyErrorClass}._decode" : "None";
        string methodLit = NamingHelpers.EscapePythonString(m.WireName);
        if (isAsync)
        {
            sb.Append("        _res = await asyncio.to_thread(self._conn.").Append(invoke)
                .Append(", ").Append(methodLit)
                .Append(", _params, timeout=timeout, on_progress=on_progress, error_decoder=").Append(errArg).AppendLine(")");
        }
        else
        {
            sb.Append("        _res = self._conn.").Append(invoke)
                .Append('(').Append(methodLit)
                .Append(", _params, timeout=timeout, on_progress=on_progress, error_decoder=").Append(errArg).AppendLine(")");
        }

        if (m.ReturnType is null)
        {
            sb.AppendLine("        return None");
        }
        else
        {
            sb.AppendLine("        if _res is None: return None  # type: ignore[return-value]");
            sb.Append("        return ").AppendLine(FromWireNonNull(m.ReturnType, "_res"));
        }
        sb.AppendLine();
    }

    private static string PyTypeHint(TypeRefModel t)
    {
        string core = PyTypeNonNull(t);
        return t.IsNullable ? $"{core} | None" : core;
    }

    private static string PyTypeNonNull(TypeRefModel t) => t.Kind switch
    {
        ModelTypeKind.Bool => "bool",
        ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16
            or ModelTypeKind.Int32 or ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64 => "int",
        ModelTypeKind.Half or ModelTypeKind.Float or ModelTypeKind.Double or ModelTypeKind.Decimal or ModelTypeKind.TimeSpan => "float",
        ModelTypeKind.String or ModelTypeKind.Guid or ModelTypeKind.DateTimeOffset => "str",
        ModelTypeKind.Bytes => "bytes",
        ModelTypeKind.BlobRef => "BlobRef",
        ModelTypeKind.TensorRef => "TensorRef",
        ModelTypeKind.Enum or ModelTypeKind.Object or ModelTypeKind.Union => NamingHelpers.ToPascalCase(t.NamedTypeId),
        ModelTypeKind.List => $"list[{PyTypeHint(t.ElementType!)}]",
        ModelTypeKind.Map => $"dict[str, {PyTypeHint(t.ValueType!)}]",
        _ => "Any",
    };

    private static string ToWireExpr(TypeRefModel t, string v) =>
        t.IsNullable ? $"(None if {v} is None else {ToWireNonNull(t, v)})" : ToWireNonNull(t, v);

    private static string ToWireNonNull(TypeRefModel t, string v) => t.Kind switch
    {
        ModelTypeKind.Bytes => $"base64.b64encode({v}).decode(\"ascii\")",
        ModelTypeKind.Enum => $"{v}.value if isinstance({v}, Enum) else {v}",
        ModelTypeKind.BlobRef or ModelTypeKind.TensorRef or ModelTypeKind.Object or ModelTypeKind.Union => $"{v}.to_wire()",
        ModelTypeKind.List => $"[{ToWireExpr(t.ElementType!, "_it")} for _it in {v}]",
        ModelTypeKind.Map => $"{{_k: {ToWireExpr(t.ValueType!, "_v")} for _k, _v in {v}.items()}}",
        _ => v,
    };

    private static string FromWireNonNull(TypeRefModel t, string v) => t.Kind switch
    {
        ModelTypeKind.Bytes => $"base64.b64decode({v}, validate=True)",
        ModelTypeKind.Bool => $"bool({v})",
        ModelTypeKind.SByte or ModelTypeKind.Byte or ModelTypeKind.Int16 or ModelTypeKind.UInt16
            or ModelTypeKind.Int32 or ModelTypeKind.UInt32 or ModelTypeKind.Int64 or ModelTypeKind.UInt64 => $"int({v})",
        ModelTypeKind.Half or ModelTypeKind.Float or ModelTypeKind.Double or ModelTypeKind.Decimal or ModelTypeKind.TimeSpan => $"float({v})",
        ModelTypeKind.String or ModelTypeKind.Guid or ModelTypeKind.DateTimeOffset => $"str({v})",
        ModelTypeKind.BlobRef => $"BlobRef.from_wire({v})",
        ModelTypeKind.TensorRef => $"TensorRef.from_wire({v})",
        ModelTypeKind.Enum => $"{NamingHelpers.ToPascalCase(t.NamedTypeId)}({v})",
        ModelTypeKind.Object => $"{NamingHelpers.ToPascalCase(t.NamedTypeId)}.from_wire({v})",
        ModelTypeKind.Union => $"_from_wire_{t.NamedTypeId}({v})",
        ModelTypeKind.List => $"[{(t.ElementType!.IsNullable ? $"(None if _it is None else {FromWireNonNull(t.ElementType!, "_it")})" : FromWireNonNull(t.ElementType!, "_it"))} for _it in {v}]",
        ModelTypeKind.Map => $"{{str(_k): {(t.ValueType!.IsNullable ? $"(None if _v is None else {FromWireNonNull(t.ValueType!, "_v")})" : FromWireNonNull(t.ValueType!, "_v"))} for _k, _v in {v}.items()}}",
        _ => v,
    };
}
