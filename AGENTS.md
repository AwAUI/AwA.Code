# AwA.Code Agent Guide

Native cross-platform VS Code-class desktop IDE built with **.NET 11 / C# 15**, **AwAUI**, and **AwAUI.Arc** (`src/AwA.Code.Core`, `src/AwA.Code.Desktop`, `src/AwA.Code.ExtensionHost`, `tests/AwA.Code.Tests`).

## Native AOT & Trimming Requirements (Mandatory)

`AwA.Code.Core` and `AwA.Code.Desktop` must remain **100% Native AOT (`PublishAot=true`) and Trimming safe** at all times, targeting **0 `IL2026`, 0 `IL3050`, and 0 `IL2070`–`IL2095` analyzer warnings**.

### Prohibited Patterns in `src/`
- **No runtime reflection or dynamic codegen**: do not use `System.Reflection` member discovery, `Activator.CreateInstance`, `Type.GetType`, `Expression.Compile`, or `System.Reflection.Emit`.
- **No reflection-based `System.Text.Json`**:
  - Do NOT call `JsonSerializer.Serialize(object)`, `JsonSerializer.Serialize<T>(value, options)`, `JsonSerializer.SerializeToElement<T>(value)`, `JsonSerializer.SerializeToUtf8Bytes<T>(value, options)`, `JsonSerializer.Deserialize<T>(...)`, `JsonSerializer.DeserializeAsync<T>(...)`, or `JsonElement.Deserialize<T>()` without a source-generated `JsonTypeInfo<T>` / `JsonSerializerContext`.
  - Do NOT serialize anonymous types (`new { ... }`).
  - Do NOT call the generic `JsonArray.Add<T>(T)` overload (which carries `[RequiresUnreferencedCode]` / `[RequiresDynamicCode]`).
- **No fake suppressions**: never hide real reflection or dynamic codegen behind `#pragma warning disable IL2026/IL3050` or `[UnconditionalSuppressMessage]`.

### Required AOT-Safe Patterns
- Use `AotJson.Element(...)` (`AwA.Code.Core.Foundation.AotJson`) for primitive, array, or `JsonNode` to `JsonElement` conversions.
- Use `Utf8JsonWriter` + `JsonDocument` for protocol wire payloads (Extension Host, DAP, LSP, configuration, `.code-workspace`, trust/history stores).
- Use the non-generic `JsonArray.Add((JsonNode?)node)` / `JsonArray.Add(JsonValue.Create(value))` overloads when building `JsonArray` instances.
- Register persisted DTOs in a source-generated `[JsonSerializable]` `JsonSerializerContext` (`AwACodeCoreJsonContext`) and pass the concrete `JsonTypeInfo<T>` overload to `JsonSerializer`.
- Keep all external/interop bindings (`DllImport` / `LibraryImport` / `[UnmanagedCallersOnly]`) blittable and AOT-compatible.

### Native AOT Verification & Publish
Run the AOT & trim analyzers before finishing any non-trivial change in `src/`:

```bash
dotnet build src/AwA.Code.Desktop/AwA.Code.Desktop.csproj -c Release \
  -p:EnableAotAnalyzer=true -p:EnableTrimAnalyzer=true -m:1 --nologo
```

When publishing a real Native AOT binary (e.g. `win-x64`), **`-p:PublishAot=true` and `AwAUIDesktopTargetOS` must be passed during `dotnet restore`** (otherwise NuGet skips `Microsoft.DotNet.ILCompiler` and the platform backend assets):

```powershell
# Windows win-x64 Native AOT publish example
dotnet restore ..\AwAUI\src\Windows\AwAUI.Win32\AwAUI.Win32.csproj -r win-x64
dotnet restore ..\AwAUI\src\Rhi\AwAUI.Rhi.D3D11\AwAUI.Rhi.D3D11.csproj -r win-x64
dotnet restore src\AwA.Code.Desktop\AwA.Code.Desktop.csproj -r win-x64 -p:AwAUIDesktopTargetOS=Windows -p:PublishAot=true
dotnet publish src\AwA.Code.Desktop\AwA.Code.Desktop.csproj -c Release -r win-x64 --no-restore -m:1 `
  -p:AwAUIDesktopTargetOS=Windows -p:PublishAot=true `
  -p:ServerGarbageCollection=false -p:RetainVMGarbageCollection=false -p:StripSymbols=true `
  -o artifacts\publish\win-x64-aot
```

## C# 15 (.NET 11) & Performance / Memory Standards

- Follow `.agents/skills/csharp-15/SKILL.md`: prefer non-boxing `[Union] readonly struct : IUnion` on hot value types, `closed record class` with `sealed` leaves for exhaustive AST/ADT hierarchies, `[with(capacity: ...)]` / `[with(comparer)]` collection expression arguments, labeled `break`/`continue` (`IDE0410`), `ReadOnlySpan<char>` + `AlternateLookup`, `SearchValues<char>`, `FrozenSet`/`FrozenDictionary`, and `ArrayPool<T>` / `stackalloc` on hot loops.
- Preserve `src/AwA.Code.Desktop/runtimeconfig.template.json` GC memory conservation settings (`System.GC.ConserveMemory=9`, `Server=false`, `RetainVM=false`, `HeapCount=1`, `DynamicAdaptationMode=1`), bounded LRU mounted editor panes per group, and `UIHost.TrimMemory` reclamation hooks.

## Release Notes (Mandatory)

- Write every new version's release notes in English, both in its `CHANGELOG.md` section and in the published GitHub Release body. Do not mix in localized headings or translated notes; place translations in separate documentation if needed.

## General Rules

- Do not commit without an explicit user request.
- Keep `AwAUI.Arc.*` dependencies in `src/AwA.Code.Desktop/AwA.Code.Desktop.csproj` as NuGet `PackageReference`s unless explicitly instructed otherwise.
- For AwAUI desktop UI changes, use `.agents/skills/awaui-debug/SKILL.md` to visually verify the live UI.
- Verify with zero build warnings, zero errors, and zero leaked child processes (`node`, `testhost`, LSP/DAP adapters).
