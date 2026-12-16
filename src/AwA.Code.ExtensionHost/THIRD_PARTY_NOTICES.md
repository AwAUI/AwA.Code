# Third-Party Notices — AwA.Code Extension Host

`AwA.Code.ExtensionHost` bundles unmodified open-source Extension Host and RPC
protocol sources from MIT-licensed Code OSS (`microsoft/vscode`) at a locked
commit, together with AwA.Code's TypeScript compatibility bridge (`bridge.ts`).

No commercial Visual Studio Code distribution files, proprietary icons/branding,
marketplace services, or user-installed VS Code binaries are used or launched.

## Code OSS (`microsoft/vscode`)

- Repository: `https://github.com/microsoft/vscode.git`
- Locked Release / Commit: `1.150.0` (`c1c08d4bc39acf595a956a93846b9cd257d466af`)
- License: MIT License (copied verbatim as `CODE_OSS_LICENSE.txt` alongside built artifacts by `build.mjs`)

## Minimal Runtime Dependencies (installed in isolated build/runtime directory)

- `minimist` (MIT)
- `vscode-regexpp` (MIT)
- `@vscode/proxy-agent` (MIT)
- `esbuild` (MIT, build-time bundler only)

- `typescript` (Apache-2.0; license and notices included with the SDK)
