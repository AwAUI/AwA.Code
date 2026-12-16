# Sessions scroll budget (isolated Native AOT experiment)

The earlier 1.81 ms and 11.00 ms were medians of three **replay peaks** in separate processes. They were not frame percentiles or GPU timestamps. The control in this test is the same Native AOT binary as the 11.00 ms run, including the previous memory patch. See [raw summaries and individual block peaks](../evidence/stage-b-scroll.json).

## Shadow control

An extra diagnostic Native AOT build counted box shadows and timed host phases on rendered frames. It alternated normal rendering, skipping all shadow commands, and skipping just the large outer shadows rejected by the atlas. The mode rotated with each list replacement. The first frame after a mode switch was excluded to avoid attributing the previous mode to the next one. This diagnostic used two editor cycles. The timed comparison below has no diagnostic counters, overrides or extra logging.

| Mode | Frames | Total P95 (ms) | Raster P95 (ms) | Worst (ms) |
| --- | ---: | ---: | ---: | ---: |
| normal | 100 | 2.32 | 0.63 | 4.33 |
| noShadows | 99 | 2.45 | 0.58 | 6.88 |
| skipLargeFallback | 99 | 2.28 | 0.59 | 4.31 |

Only 3 of 100 normal samples used the large-shadow fallback. The slowest normal frame spent 2.40 ms in layout and 0.58 ms in raster; a 6.88 ms frame with shadows disabled spent 5.00 ms in layout. This does not establish a shadow-caused regression. Host raster includes submission/presentation and is not GPU execution time. The original isolated 11 ms peak has no per-phase trace.

## Scroll window and comparison

The [desktop probe patch](session-scroll.patch) keeps both spacers mounted and updates the contents of a bounded sequence of native buttons. The [companion UI experiment](session-scroll-ui.patch) avoids marking style dirty for title and aria-label changes on those tagged buttons. Accessibility and inspector change notifications still run. This is valid only for the fixed probe styles, which do not select those attributes. Recheck all stylesheet dependencies before any reuse elsewhere. Keyboard focus and holding a pointer across a scroll need separate validation before adopting recycled identities.

Build in disposable sibling source copies at the recorded commits using the [Stage B publish flags](heap-investigation.md#reproduction). Apply the previous [memory patch](awaui-memory.patch) to both AwAUI copies. For M only, also apply the companion patch to its AwAUI copy and the desktop patch to its AwA.Code copy. Use a new profile per run, serially:

```sh
root=$(node scripts/chat-compat/stage-b/prepare.mjs "$archive" "$bundle")
node scripts/chat-compat/stage-b/benchmark.mjs "$root" "$desktop/AwA Code" "$report" 2048 16 --desktop-memory --verify-windowed --scroll-series
```

B = prior memory control, C = overlapping row descriptors, S = rotating slot keys, W = expanded row buffer, K = stable button order, M = K plus the metadata style experiment. Each trial opens and closes a locked Codex editor 16 times and measures the desktop PID after 30 seconds idle, before creating three synthetic 2,048-row lists. Each list is scrolled in five blocks of six wheel events down and six up. `historicalMetricMs` retains the first block per list. All accepted trials verified opening, closing and reopening the last row and scrolling back to the top. The JSON records completion order, catalog retries and excluded attempts. Overlapping attempts were excluded using elapsed times and report timestamps. No completed serial trial was discarded for a high peak.

| Run | Median peak ms | P95 peak ms | Worst ms | Over 8.33 ms | MiB/cycle | Footprint +30s MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| b1 | 6.40 | 8.63 | 8.63 | 2/15 | 3.74 | 133.6 |
| c2 | 1.70 | 4.94 | 4.94 | 0/15 | 3.16 | 120.3 |
| b2 | 2.74 | 17.33 | 17.33 | 5/15 | 3.39 | 125.3 |
| b3 | 2.85 | 6.39 | 6.39 | 0/15 | 3.96 | 125.3 |
| c3 | 6.17 | 181.03 | 181.03 | 2/15 | 2.93 | 128.5 |
| c1 | 7.47 | 313.24 | 313.24 | 6/15 | 2.74 | 128.8 |
| s1 | 6.16 | 11.23 | 11.23 | 2/15 | 3.00 | 129.7 |
| s2 | 6.34 | 16.88 | 16.88 | 4/15 | 2.94 | 133.8 |
| s3 | 6.03 | 75.18 | 75.18 | 7/15 | 3.23 | 128.6 |
| w1 | 9.76 | 20.23 | 20.23 | 12/15 | 2.99 | 127.6 |
| w2 | 7.96 | 16.56 | 16.56 | 6/15 | 2.95 | 130.0 |
| w3 | 8.65 | 15.96 | 15.96 | 9/15 | 2.98 | 141.1 |
| k1 | 5.49 | 9.65 | 9.65 | 1/15 | 2.87 | 130.4 |
| k2 | 4.86 | 6.13 | 6.13 | 0/15 | 3.95 | 136.4 |
| k3 | 5.74 | 14.34 | 14.34 | 2/15 | 3.31 | 128.8 |
| m1 | 4.29 | 7.34 | 7.34 | 0/15 | 3.02 | 125.0 |
| m2 | 4.91 | 13.18 | 13.18 | 1/15 | 3.77 | 132.1 |
| m3 | 4.49 | 7.94 | 7.94 | 0/15 | 3.14 | 132.3 |

P95 uses nearest rank on **block maxima**, not individual frame durations. More than 8.33 ms in a block means one or more slow frames. Additional redraws were included: the first five blocks of B2 had 26 frames each, all near 17 ms at peak. C1 and C3 had 313 ms and 181 ms outliers. No per-stage timing was collected for those specific frames. These are host timings, not display refresh measurements. Different runs may have different system load. The memory checkpoints precede the synthetic list; they cannot show memory savings caused by the list change itself.

A separate instrumented S run sampled 180 rendered frames. The longest Metal `nextDrawable` wait was 0.088 ms. No diagnostic shadow switches or per-frame logging were present in any timed binary.

## Aggregate results

| Variant | Frames | Median block peak ms | P95 block peak ms | Maximum ms | Over budget /45 | Median MiB/cycle | Median +30s MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| guarded | 611 | 3.39 | 17.17 | 17.33 | 7 | 3.74 | 125.3 |
| overlapOnly | 540 | 5.71 | 181.03 | 313.24 | 8 | 2.93 | 128.5 |
| slotReuse | 540 | 6.18 | 28.09 | 75.18 | 13 | 3.00 | 129.7 |
| buffered | 540 | 8.74 | 16.56 | 20.23 | 27 | 2.98 | 130.0 |
| stableOrder | 540 | 5.55 | 8.64 | 14.34 | 3 | 3.31 | 130.4 |
| metadata | 540 | 4.56 | 7.85 | 13.18 | 1 | 3.14 | 132.1 |
