; Unshipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
VIV001 | VivariumSharp | Error | 契約クラスはトップレベルの非ジェネリック partial クラスである必要があります。
VIV002 | VivariumSharp | Error | 契約メタデータ（パッケージ名、環境変数接頭辞、フォルダ名）が不正です。
VIV003 | VivariumSharp | Error | ワイヤ RPC メソッド名またはイベントトピック名が不正または重複しています。
VIV004 | VivariumSharp | Error | 未対応の CLR 型またはハンドラシグネチャです。
VIV005 | VivariumSharp | Error | [VivariumQuery] メソッドは戻り値を返す必要があります。
VIV006 | VivariumSharp | Error | Throws に指定された型はレコード、クラス、または判別共用体である必要があります。
VIV007 | VivariumSharp | Error | [JsonPolymorphic] 型には 1 つ以上の [JsonDerivedType] が必要です。
VIV008 | VivariumSharp | Error | 同一契約内で型名または Python 識別子が衝突しています。
