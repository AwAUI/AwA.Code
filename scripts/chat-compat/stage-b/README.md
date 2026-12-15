# Sessions and read-only custom editor probe (phase B)

The native **Sessions** view uses the Workbench's auxiliary side bar. The default probe view shows the original Codex provider, Refresh and New. `--fixture-controls` reveals the synthetic session provider and the fixed Codex fixture-step action; they are not part of the ordinary view. Neither the auxiliary tab nor its runtime is enabled in the normal desktop app. The VSIX admission policy is unchanged.

## Run

Build into disposable paths and use the exact archive from the [phase A lock](../codex.lock.json). On macOS arm64, after warming the pinned Code OSS source cache:

```sh
bundle=$(mktemp -d "${TMPDIR%/}/awa-chat-bundle.XXXXXX")
desktop=$(mktemp -d "${TMPDIR%/}/awa-chat-desktop.XXXXXX")
node src/AwA.Code.ExtensionHost/build.mjs --offline --chat-stage-b-probe --out "$bundle"
node scripts/chat-compat/stage-b/bridge-smoke.mjs "$bundle" src/AwA.Code.ExtensionHost/obj/dist
dotnet build src/AwA.Code.Desktop/AwA.Code.Desktop.csproj -c Release -m:1 \
  -p:AwACodeChatStageBProbe=true -p:AwAUIDesktopTargetOS=macOS -o "$desktop"
root=$(node scripts/chat-compat/stage-b/prepare.mjs "$archive" "$bundle")
node scripts/chat-compat/stage-b/launch.mjs "$root" "$desktop/AwA Code.dll" --agent
```

The optional second argument to `bridge-smoke.mjs` must be a **normal** bundle; it asserts that normal bundles reject probe initialization. The desktop launcher creates no installed extension entries. It opens only the private workspace and extension directories from `prepare.mjs`, uses a disposable Codex home, and does not forward account credentials. Quit the test window normally before removing its prepared directory. Use a new prepared directory for simultaneous tests.

For synthetic coverage, add `--fixture-controls`, select **Test sessions**, click **New session**, then **Refresh sessions**. Open the **Fixture conversation** row, close the tab, then open the same row again. The bridge smoke test additionally checks canonical URI preservation, actual `TabInputCustom` open/close events, duplicate-open reuse, and disposal of both documents. No Codex account or real upstream model is needed for this synthetic path.

For Codex, select **OpenAI Codex** if the internal test provider is visible, then use **New session**. Do not enter real credentials in the probe. The loopback fixture is optional test infrastructure, not an OpenAI or GitHub backend. A completed Codex turn must be independently observed as a row returned by the real provider, then opened and reopened. A new editor tab alone does not count as a persisted session.

## Observed on macOS arm64

- **Native layout:** inspected the running auxiliary side bar. Sessions is an actual selected tab in the existing tab strip, with the regular resize sash, close control, and toolbar icons. With `--fixture-controls` omitted, neither Test sessions nor the fixture action was present. A custom editor no longer shows a fabricated file path in breadcrumbs.
- **Synthetic lifecycle:** native creation, list update, open, close and reopen passed. The separate real Code OSS bridge smoke also observed two document disposals and matching custom tab URIs.
- **Unmodified Codex VSIX:** the real legacy provider activates and refreshes. The contributed `New session` command opens the original `chatgpt.conversationEditor` Webview. A full new turn returning a persisted row, followed by opening and reopening that row in AwA.Code, was **not verified**. The official VS Code fixture evidence from phase A does not substitute for this run.
- **Admission:** the identical hash-locked VSIX is still rejected by normal AwA.Code with `ProposedApiUnsupported`; the normal bridge also refuses `chatStageBProbe`.

## Performance checks

The Sessions client caches each host generation's type catalog and uses revision-based reads. An unchanged refresh returns no item array; a changed list is projected to URI and label before crossing the bridge. Controller deltas validate their final budget before mutating only the affected rows. Item count and combined row text are bounded (4,096 rows and 256 Ki UTF-16 code units). Hidden Sessions views mark their snapshot dirty without requesting a new list until shown again.

The normal bridge smoke also generates 600 console messages and a 512 KiB stderr burst. The diagnostic snapshot retains 256 console entries, reports 344 omitted entries, keeps the final 65,536 UTF-16 code units of stderr and stores the repeated console RPC signature only once. This checks retention limits, not whole-process RSS. The ring tests (`node --test src/AwA.Code.ExtensionHost/diagnostic-buffers.test.mjs`) additionally exercise 100,000 records, oversized input and Unicode tail handling.

### Native list and Codex editor benchmark

Run serially with a new prepared profile per binary. Do not run builds or interact with the test window during a timed run. The same hash-locked VSIX is used for each run. The benchmark opens and closes the original Codex editor eight times without sending a message, then publishes three distinct 2,048-row lists from the synthetic provider. The optional final check is for the windowed build: reach the last row, open and reopen its read-only fixture editor, then return to the first row.

```sh
root=$(node scripts/chat-compat/stage-b/prepare.mjs "$archive" "$bundle")
node scripts/chat-compat/stage-b/benchmark.mjs "$root" "$desktop/AwA Code.dll" ./new-report.json 2048 8 --verify-windowed
```

The native render metric is the maximum frame duration captured by AwAUI replay from the New click to the first row appearing, not the click-to-row wall time. Report the median of three such peaks, not a population percentile from three samples. The separate scroll replay runs six steps down and six up each time. The desktop element count is for the whole window after scrolling, not just the Sessions subtree.

RSS is sampled with macOS `ps`, approximately 350 ms after observing a mounted native WebView, 450 ms after its removal, and again after four seconds closed. Mounting is not a guarantee of full page load. Desktop, descendant processes, and WebKit XPC candidates are separate: the latter are new WebKit PIDs absent at startup, correlated to open/close samples and checked again at exit, not definitively attributed by PPID. RSS includes shared pages and is not private footprint. An eight-cycle run is not proof of leak freedom.

#### Measured comparison

Apple M5, 32 GiB, macOS 27.2.1 arm64. Three serial runs; [samples and binary hashes](../evidence/stage-b-performance.json). Both full-list builds still mounted every native row. Earlier transport changes reduced retained data but were not a reliable native speedup: the first pass measured 210.8 vs 198.0 ms median creation peak, and the controlled rerun below went in the other direction. The second and third columns share the same bridge binary.

| Metric | Baseline | Bounded transport | + Native row windowing |
| --- | ---: | ---: | ---: |
| Peak native frame, median of three list builds | 198.5 ms | 242.4 ms | 5.8 ms |
| Click to first row, median wall time including automation | 366.6 ms | 440.6 ms | 410.1 ms |
| Peak native scroll frame, median of three replays | 12.7 ms | 16.7 ms | 11.4 ms |
| Live native elements, whole window | 4,459 | 4,459 | 469 |
| Managed heap after scrolling, median | 68.5 MiB | 54.8 MiB | 33.1 MiB |
| Desktop RSS with large list, median | 337.7 MiB | 318.4 MiB | 285.3 MiB |
| Desktop RSS before WebView → 4 s after last close | 229.6 → 297.8 MiB | 227.9 → 278.2 MiB | 230.5 → 281.2 MiB |
| Descendant RSS before WebView → 4 s after last close (two Node processes and Codex) | 320.9 → 324.8 MiB | 342.0 → 323.9 MiB | 315.4 → 319.8 MiB |
| WebContent candidate RSS while open | 228.6–334.3 MiB | 227.5–342.6 MiB | 249.4–344.6 MiB |

WebContent and Networking candidates were absent at every closed sample. One roughly 19 MiB GPU candidate stayed resident while the desktop was open; it also disappeared on exit. All 17 observed WebKit candidates per run were gone at exit. Desktop RSS remained above initial idle after the last close, but those snapshots do not identify how much was cache, runtime warmup, allocator retention or other state. No WebView lifetime or GC policy was changed.

The Sessions list now mounts only viewport rows plus overscan above 128 items, and spacers preserve the logical scroll range. Windowing applies only to Phase B probe builds and does not change the snapshot transport or the install gate. In the fresh probe build the replay scrolled to row 2,048, opened, closed and reopened its read-only fixture editor, then returned to row 1. This was not a hot reload or a Codex session persistence test.

### Desktop memory profiling on macOS

Use `--desktop-memory` with a fresh `prepare.mjs` profile per run. Pass the Release DLL to run under `dotnet` or the `AwA Code` executable built with `-r osx-arm64 -p:PublishAot=true -p:AwAUIDesktopTargetOS=macOS -p:AwACodeChatStageBProbe=true` to measure Native AOT. Use the same source, bridge and fixture and run serially. The normal release workflow already publishes Native AOT.

```sh
root=$(node scripts/chat-compat/stage-b/prepare.mjs "$archive" "$bundle")
node scripts/chat-compat/stage-b/benchmark.mjs "$root" "$desktop/AwA Code" ./desktop-memory.json 2048 16 --desktop-memory
```

The probe waits 6.5 seconds after catalog discovery before recording idle memory, then samples the first open, each close, and approximately 4 and 30 seconds after the last close. `desktopMemory` comes from AwAUI metrics; `allocatedBytes` is cumulative allocation traffic, not live objects. `desktopFootprintKiB` is the rounded physical footprint from `vmmap -summary` at idle, first open, power-of-two closes, final close and both idle checkpoints. It measures memory charged to the desktop PID, not the whole process tree. Do not add it to RSS or the managed heap. Collection finishes before the synthetic list workload. The extra metrics and delays are opt-in to keep the original frame test separate.

[Desktop samples](../evidence/stage-b-desktop-memory.json) compare the Release DLL (`control`) with a Native AOT probe (`native`) from the same source, in separate fresh profiles. Each run used the original locked Codex editor for 16 open/close cycles. These are single-run measurements with the Sessions catalog loaded, not a bare-IDE baseline or a heap retention analysis.
