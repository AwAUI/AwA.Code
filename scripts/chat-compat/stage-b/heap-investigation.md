# Stage B desktop heap investigation

The [measurements](../evidence/stage-b-heap.json) cover one locked macOS arm64 Codex editor workload, not a bare IDE. The [AwAUI experiment](awaui-memory.patch) is **not** applied to the shared framework or release builds. It changes three things in a disposable source copy:

* Let the renderer use the existing analytic GPU path for large shadow patches. The atlas keeps only a weak identity link to its CPU mask, so eviction from the CPU cache can free those pixels. This trades CPU memory for possible additional GPU work.
* Keep up to 24 lazily populated fast glyph buckets instead of eight. Each table has 2,048 reference slots. The larger cap trades up to 256 KiB of additional slots for fewer replacements.
* Clear the three native view scratch lists when the last host disappears. In the baseline heap graph a path from `UIHost` through its native view list still reached `WebviewPane` and `WebViewController`.

## Reproduction

Use sibling disposable copies of AwA.Code and AwAUI at the commits recorded in the JSON. Build the original pair first. Only inside the second disposable AwAUI copy, run `git apply --check` then `git apply` with the absolute path of the patch. Use the same pinned Stage B bridge and archive for both. Do not apply the patch to the normal framework checkout.

Build both variants with Release, `AwACodeChatStageBProbe=true`, `AwACodeBuildExtensionHost=false`, `AwAUIDesktopTargetOS=macOS`, and the AOT and trim analyzers. Publish `osx-arm64` with `PublishAot=true`, `StripSymbols=true`, `ServerGarbageCollection=false`, and `RetainVMGarbageCollection=false`. Use the [desktop memory benchmark](README.md#desktop-memory-profiling-on-macos) with `2048 16 --desktop-memory --verify-windowed` once per binary. Allow the catalog to settle before selector polling (4.5 seconds in this run). A missing catalog invalidates the entire run. Use a fresh profile and record the final memory sample before running the synthetic list. No diagnostic tools attach to these timed runs other than the normal AwAUI agent and `vmmap` samples.

For separate object attribution, use the corresponding Release DLL and another prepared profile. Collect `dotnet-gcdump` on the isolated desktop PID at idle. Between the two heap captures, record `dotnet-trace collect -p <desktop-pid> --providers Microsoft-Windows-DotNETRuntime:0x1:5` over 12 open/close cycles; stop with rundown, wait at least four seconds, then take the second GC dump. Group `GCAllocationTick` by matching stack frames in order: `ShadowRasterizer.Coverage`, `GlyphCache.GetOrCreateBucket`, `MacWebViewInstance.HandleSchemeTaskAsync`, `AtlasPage..ctor`, other. Sum `AllocationAmount64` (sample weights), not `ObjectSize`. In the GC dump graph, sum actual node sizes for objects at least 85,000 bytes, following one referrer path per object to group by owner. Different paths may reach the same object. Count controller and editor instances separately. Keep raw traces, dumps and paths local.

## Results

| Native AOT desktop | Before | Experiment |
| --- | ---: | ---: |
| Allocated per cycle, MiB | 16.80 | 2.79 |
| Idle physical footprint, MiB | 124.30 | 124.40 |
| Physical footprint at +30 s, MiB | 151.60 | 127.40 |
| Physical footprint change from idle, MiB | 27.30 | 3.00 |
| Managed change from idle, MiB | 12.68 | 9.01 |
| RSS at +30 s, MiB | 213.23 | 155.30 |
| Median list creation frame peak, ms | 2.23 | 7.82 |
| Median scroll frame peak, ms | 1.81 | 11.00 |

| Release DLL diagnostics | Before | Experiment |
| --- | ---: | ---: |
| Shadow coverage, sampled MiB/cycle | 12.14 | 0.00 |
| Glyph buckets, sampled MiB/cycle | 6.76 | 0.30 |
| WebView resource delivery, sampled MiB/cycle | 0.96 | 0.46 |
| Atlas pages, sampled MiB/cycle | 0.42 | 0.09 |
| Other, sampled MiB/cycle | 3.62 | 2.84 |
| Post-GC live heap growth, MiB | 19.22 | 5.92 |
| Large shadow masks at close, MiB | 8.98 | 0.00 |
| Closed ExtensionWebview instances | 1.00 | 0.00 |
| Closed WebViewController instances | 1.00 | 0.00 |

The [prior run](../evidence/stage-b-desktop-memory.json) measured 23.4 MiB allocated per cycle and a 30.6 MiB footprint increase. The same binary varies with timing and frame count, so compare against the fresh baseline in this table. The DLL heap snapshots force collections and describe the managed subset only. They cannot assign the entire Native AOT physical footprint delta to objects. These single runs do not establish a steady-state leak rate or pixel parity across backends.

### Why the patch has a lower atlas budget

The first trial (128 Ki pixels) stopped retaining large masks, but `TryComputeAtlasPatch` can create a full canonical mask before the final size check. The trace still attributed 11.44 MiB/cycle to shadow coverage. Reducing the limit to 64 Ki pixels alone did not solve this. The selected variant restores the 128 Ki pixel limit and checks the padded full extent before falling through to canonical rasterization. Both trials use the existing GPU shader for rejected atlas patches. The workload does not isolate GPU time or guarantee identical pixels, so compare frame times as well as memory before promoting the change.

### Retained objects

In the baseline DLL heap graph, large shadow masks accounted for 8.98 MiB (6.93 MiB reached through atlas slots and 2.06 MiB through the raster cache). Other large buffers included 3.38 MiB in a configurable byte-array pool, 3.00 MiB of atlas pages, 1.00 MiB in a bounded byte pool and another 0.69 MiB of GPU quad instances. For the pool, the graph identifies the pool type, not a unique caller. The live object totals include smaller objects too. The native view scratch-list path explains the final closed controller, not one retained controller per cycle.
