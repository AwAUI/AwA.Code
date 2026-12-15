# Chat compatibility baseline (phase A)

These are opt-in probes, not a way to enable proposed APIs in AwA.Code. They compare the **same unmodified VSIX bytes** against official VS Code and AwA.Code's normal admission policy. Only macOS arm64 is pinned. The archive is not redistributed in this repository.

## Run the comparison

Use Node.js 24 and .NET 11. Install official Visual Studio Code 1.150.0 at `/Applications/Visual Studio Code.app`, or set `AWA_CHAT_VSCODE_APP` to that exact build. Both probes reject a VSIX that differs from [`codex.lock.json`](codex.lock.json).

```sh
archive="$TMPDIR/openai.chatgpt-26.51212.32238-darwin-arm64.vsix"
curl -fL --compressed --max-time 600 "$(node -p "require('./scripts/chat-compat/codex.lock.json').archive.url")" -o "$archive"
node scripts/chat-compat/reference.mjs contract "$archive" reference-contract.json
dotnet run --project scripts/chat-compat/admission -- "$archive" awacode-admission.json
```

The expected difference is intentional: VS Code installs the locked build and fires a real third-party proxy registration event. It also registers legacy and native chat providers from the development probe. AwA.Code inspects the archive, refuses installation via `ProposedApiUnsupported`, and leaves the empty catalog unchanged. The registration smoke test does not certify refresh, native rendering or session/content parity.

## Exercise Codex over a third-party proxy

```sh
node scripts/chat-compat/reference.mjs fixture "$archive" reference-fixture.json
```

The runner opens an isolated VS Code window; send **one** harmless test prompt in the Codex conversation (e.g. `Reply with OK only`). If the panel does not open automatically, use **Codex: New Codex Agent** in the isolated window. If shown, select **Sign in with GitHub Copilot** in the Codex panel and then **Continue**. In the verified run this selected the registered third-party proxy without logging in to GitHub or ChatGPT. Stop if your run opens a real account flow. `fixture` has no upstream: the mock Responses stream emits `AWA_PROXY_FIXTURE_OK`. Check for that output in the UI separately; a completed HTTP stream is not evidence that the conversation rendered it. The runner seeds the locked Codex version's inference preference only in the temporary VS Code profile, never in the installed package or the user's profile. Built-in Copilot extensions are disabled so the proxy can only come from the probe. If the UI refuses a turn without its own login, record that separately; do not reuse an existing login silently.

For **real** inference, set `AWA_CHAT_RESPONSES_URL` (full HTTPS `/responses` URL), `AWA_CHAT_RESPONSES_MODEL`, and `AWA_CHAT_RESPONSES_KEY` privately, then run:

```sh
node scripts/chat-compat/reference.mjs responses "$archive" reference-live.json
```

This mode explicitly opts into sending test prompts to and incurring any charges from the configured backend. It is not a Copilot account or entitlement test. Only run with a test workspace and a test prompt, not secrets. The runner records only state transitions, package identity and counts; it does not persist requests, replies, keys or endpoint details. The temporary profile and Codex home are removed. A nonzero exit indicates the recorded mode did not reach its expected condition; open the JSON report to distinguish missing registration, no Codex lease, and no completed stream. Pass a new report filename on each run.

## Recorded result

macOS arm64, official VS Code `1.150.0`, Codex `26.51212.32238`, one Marketplace VSIX SHA-256 across all three reports:

| Evidence | Observed result |
| --- | --- |
| [AwA.Code admission](evidence/awacode-admission.json) | Inspection recognized both proposals; installation returned `ProposedApiUnsupported`; the catalog and activatable set stayed empty. |
| [VS Code API contract](evidence/reference-contract.json) | The independent probe tested absence, registration, availability events, acquisition, disposal and provider removal. It also registered a legacy list provider, a controller and a native content provider. |
| [VS Code with Codex and a local fixture](evidence/reference-fixture.json) | The unmodified Codex requested the third-party lease. The fixture accepted one authenticated Responses request and completed one stream. Separately, the Codex Webview DOM showed `AWA_PROXY_FIXTURE_OK` as the assistant reply. There was no live upstream and no GitHub or ChatGPT sign-in. |

This confirms the extension-to-third-party-proxy path and acceptance/rendering of a Responses stream for the pinned package. It does **not** establish live inference, model entitlement, native chat parity or support in AwA.Code. Live mode remains unverified until run with a user-configured endpoint and credentials.

Phase B has a separate [native Sessions and read-only editor probe](stage-b/README.md).
