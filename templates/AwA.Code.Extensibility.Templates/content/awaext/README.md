# AwaExtension Display Name

An [AwA.Code](https://github.com/AwAUI/AwA.Code) extension written in C# and compiled with NativeAOT.
It runs on the native extension host as its own process, with no Node.js involved.

## Develop

1. Build and install the VSIX once (see **Package**), then trust and enable it in the Extensions view.
2. Start AwA.Code with `--native-extension-dev <this folder>`. It then launches `awa.nativeMain.dev`
   (`dotnet run`) instead of the packaged executable, so edits take effect on the next host start without
   repackaging.
3. Run **AwaExtension Display Name: Hello World** from the Command Palette.

## Package

```sh
dotnet publish -c Release -r osx-arm64 -p:PackVsix=true
```

This writes `bin/Release/net11.0/<rid>/vsix/<publisher>.<name>-<version>-<platform>.vsix`.
NativeAOT does not cross-compile between operating systems, so publish each RID on its own OS:

| RID | VS Code target platform |
| --- | --- |
| `osx-arm64` / `osx-x64` | `darwin-arm64` / `darwin-x64` |
| `linux-x64` / `linux-arm64` | `linux-x64` / `linux-arm64` |
| `win-x64` / `win-arm64` | `win32-x64` / `win32-arm64` |

Upload each platform VSIX to Open VSX with `ovsx publish <file>.vsix`; the target platform is read from the package.

## Build against an AwA.Code checkout

```sh
dotnet build -p:AwaCodeExtensibilityProject=/path/to/AwA.Code/src/AwA.Code.Extensibility/AwA.Code.Extensibility.csproj
```
