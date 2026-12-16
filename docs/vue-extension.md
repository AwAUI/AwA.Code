# Vue extension compatibility

AwA Code supports Vue (Official) (`Vue.volar`) v3.4.2 in trusted workspaces. Install and trust the extension, then open a `.vue` file. No extension command is needed to start its language server. The first activation can open Volar's welcome tab.

AwA Code ships a pinned TypeScript SDK and a small compatibility extension that supplies Volar's TypeScript requests, member completion, and definition lookup. This is not the full VS Code JavaScript/TypeScript extension. The TypeScript process runs only for a trusted workspace with Vue language features enabled. Volar continues to provide its own template language server.

## Reproduce the integration test

Set `AWACODE_VOLAR_EXTENSION_DIR` to the `extension` directory from an extracted Vue (Official) v3.4.2 VSIX. The test repacks those extension files unchanged and installs them into a temporary profile. It does not access the market or modify existing installations.

```sh
node src/AwA.Code.ExtensionHost/build.mjs --out /tmp/awacode-extension-host --standalone
AWACODE_EXTHOST_DIR=/tmp/awacode-extension-host \
AWACODE_VOLAR_EXTENSION_DIR=/path/to/extracted/extension \
  dotnet test tests/AwA.Code.Tests -c Release \
  --filter 'FullyQualifiedName~OpeningVueStartsVolar|FullyQualifiedName~DocumentOpenDispatchesGeneric'
```

The tests open a file from a cold workbench, wait for a Vue template completion, check a TypeScript member completion, and follow its definition into a separate `.ts` file. The language activation regression also covers explicit `onLanguage:<id>`, unqualified `onLanguage`, and an event inferred from a language contribution.
