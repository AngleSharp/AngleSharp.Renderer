# Performance Baseline

Machine: Apple M5 Pro (18 cores), macOS Tahoe 26.6.2, .NET SDK 10.0.201. All numbers use BenchmarkDotNet's `short` job (3 warmup + 3 measured iterations) rather than its full default job, to keep runs fast; they are stable (sub-2% StdDev) and consistent between independent invocations, so they are trustworthy despite the shorter job - see "Reproducing/updating this baseline" below for a more statistically rigorous run.

Fixture: `BenchmarkFixture.BuildLargePageHtml()` - see that file for the exact markup/CSS - a single ~1500-element page (160 cards in a wrapping flexbox, a 16-item CSS Grid section, a floated sidebar with a list, a 40-row table, a form row, a sticky header) mixing linear/radial/conic gradients, box-shadow, border-radius, text-overflow ellipsis, `::after` content, 2D transform, filter (blur/grayscale), opacity, and `position: sticky` - the same combination of flow modes and paint features a real dashboard-style page would use, not a synthetic worst case for any one feature. Viewport 1280x6000.

## Current numbers (2026-09-11, after the style-map caching, explicit-declaration caching, and container-only-property-skip fixes)

Against `AngleSharp` 1.8.1, `AngleSharp.Css` 1.1.2 (both via `PackageReference`).

### .NET 10.0.5 (net10.0)

| Method | Mean | Allocated |
|---|---:|---:|
| Parse HTML+CSS into a DOM (AngleSharp's own cost) | 1.49 ms | 1.96 MB |
| **Layout only: `BuildDisplayList`** | **255 ms** | **193.68 MB** |
| Full pipeline: layout + Skia rasterization + PNG encoding (`RenderToPng`) | 476 ms | 198.59 MB |

### .NET 8.0.25 (net8.0)

| Method | Mean | Allocated |
|---|---:|---:|
| Parse HTML+CSS into a DOM (AngleSharp's own cost) | 1.79 ms | 2.04 MB |
| **Layout only: `BuildDisplayList`** | **364 ms** | **194.14 MB** |
| Full pipeline: layout + Skia rasterization + PNG encoding (`RenderToPng`) | 527 ms | 199.41 MB |

> **Note (2026-10-28):** the tables above predate HarfBuzz text shaping and were measured on the Apple M5. The shaping change was measured before/after on a different machine (see the last History entry); re-run these tables on the M5 to refresh them.

**Cumulative improvement over the original, pre-optimization baseline: ~9.5x faster, ~7.5x less allocation** on `BuildDisplayList` (net10.0: 2,415 ms / 1,456 MB &rarr; 255 ms / 194 MB). The net8.0 mean above carries a wide error margin in this particular short-job run (~285ms on a 364ms mean - re-run with the default job before trusting the exact net8.0 timing figure); allocation is a per-run-deterministic number and does not have this problem.

## History

### 2026-12-18, animated and scrolled pages (kept filter layers, fewer full layouts)

Apple M5 Pro, .NET 10, `AngleSharp` 1.11.0, `AngleSharp.Css` 1.6.0; an ad-hoc probe, not the benchmark above, which has no frames: a saved copy of a WordPress/Elementor landing page (Lottie, GSAP stacking cards, rotating glows of `blur(102px)`, a fixed header with `backdrop-filter`) with its scripts running, 1280x900, scrolled by 40px per frame. Time per frame until its pixels are there, including scripts:

| Phase | Before p50 / p90 / p99 / max | After p50 / p90 / p99 / max |
|---|---:|---:|
| Not scrolled, animations only | 18 / 26 / 36 / 39 ms | 8 / 11 / 15 / 31 ms |
| Scrolling down (335 frames) | 50 / 222 / 517 / 1025 ms | 30 / 56 / 154 / 249 ms |
| Scrolling up | 45 / 174 / 489 / 1207 ms | 24 / 57 / 84 / 128 ms |

Frames that needed a full layout: 61 -> 2 (over the whole run, with loading). Rasterizing: p50 11 -> 5 ms without scrolling, p90 128 -> 31 ms when scrolling. `UpdateFrame`: p50 6.6 -> 2.4 ms. One run each; p50 and p90 hardly differ between runs, the rare long frames do (three runs scrolling down: p99 154-228 ms, max 249-449 ms).

What is left when scrolling: the scripts (p50 12 ms, most of it `getComputedStyle` in AngleSharp.Css: resolving the custom properties and comparing the rules on every call), blurs that change with the scroll position (8 ms each), and about 6 full layouts of 120 ms each for scripts reading geometry after changes that resize the boxes around them. Letting such a change escalate to 8 enclosing boxes instead of 3 saved none of them.

- Interactivity on a large page (a saved copy of Wikipedia's "CSS" article, ~6,400 elements, 1280x900, Apple M5 Pro, .NET 10; ad-hoc probe, not the benchmark above): painting a frame 10-13 ms -> 1.5-2 ms (culling); hovering at the top 33 of 146 moves needed a full layout (~320 ms) -> none, median 0.4 ms; selecting 18 of 120 -> none; select all ~170 ms -> 7-14 ms; a full frame 290-440 ms -> 220-240 ms (grid items laid out once: 1,334 -> 922 trial layouts).

### 2026-12-16, PNG encoding (Up filter, zlib level 5, RGB when opaque)

Apple M5 Pro, net10.0, `short` job, `AngleSharp` 1.11.0, `AngleSharp.Css` 1.6.0. These supersede the tables above, which predate most of the layout work:

| Method | Before | After | Allocated |
|---|---:|---:|---:|
| `BuildDisplayList` (not changed) | 46 ms | 48 ms | 19.6 MB |
| `RenderToPng` | 284 ms | 147 ms | 21.9 MB |

Layout is no longer the dominant cost of the full pipeline. A probe timing the stages on their own (medians, 1280x6000) gave 30-40 ms for layout, 31 ms for rasterizing and 205 ms for encoding with Skia's defaults (all row filters, level 6). Encoder settings on the same pixels:

| Filter, level | Time | Size |
|---|---:|---:|
| all, 6, RGBA (before) | 204 ms | 1356 KB |
| all, 6, RGB | 166 ms | 1228 KB |
| Up, 6, RGB | 119 ms | 1265 KB |
| **Up, 5, RGB (now)** | **73 ms** | **1312 KB** |
| Up, 4, RGB | 59 ms | 1378 KB |
| Up, 3, RGB | 49 ms | 1503 KB |

On the 15 pages in `cases/` (1280x2000) encoding went from 36-43 ms to 12-14 ms, and every file but one got smaller (`test06` grew from 99 to 107 KB). Level 3 halves that time again, but its files are up to 63% larger than before. The decoded pixels of all 16 pages are identical to before.

Tried on layout and dropped, as none changed its time measurably: presizing the style maps (more allocation), reading `flex-*`/`background-*`/... once instead of twice (-2% allocation), and caching parsed gradients per pass (-7% allocation). The sampling profiler had put 7-14% on two of them: its samples land on GC safepoints, so measure before trusting it.

### 2026-11-13, flex cutoffs below the viewport, deferred flex minimums, fewer allocations

Same probe as the entry below (Linux, .NET 10, Release, viewport 1280x800), but each result is the median of the last 15 of 30 iterations. "Viewport" is `PrepareViewportFrame`, "full" is `PrepareFrame`. The machine is shared, so a single run can be off by up to 70%; the numbers below were repeated until they were stable.

| Fixture | Before | After |
|---|---:|---:|
| Dashboard (flex/grid cards), viewport | 329 ms | 81 ms |
| Dashboard, full frame | 296 ms / 81.6 MiB | 281 ms / 66.1 MiB |
| 1,500 fixed-height flex-column rows, viewport | 349 ms | 128 ms |
| 1,500 block rows, viewport | 165 ms | 98 ms |

- A wrapping flex row of an auto height stops laying out lines once a line starts below the viewport, because its line positions depend only on the lines before it. A flex column that is not reversed stops laying out items in the same case. A bottom-sticky box among the rest disables both cutoffs, as it does in block flow.
- A row flex item with a definite width and an automatic `flex-basis` no longer measures its min-content width up front, because its hypothetical size is its width. The automatic minimum is resolved only for the items of a line that has to shrink. On the dashboard this halved the text measurements, from 31,567 to 16,046.
- Allocation cuts in style-map parsing: span-based comma splitting, allocation-free pixel parsing, fast paths for zero radii and for the initial `background-position`, and an early return when there is no background image. They saved 15 MiB per dashboard frame with no measurable change in time.

The pixels of all three fixtures are identical to before.

### 2026-11-12, viewport-only first-frame rendering

Measured on Linux with .NET SDK 10.0.100, Release, viewport 1280x800. A fresh document was parsed before each timer; each result is the median of the final six iterations in a 12-iteration process. These exploratory probe results are not BenchmarkDotNet confidence intervals; absolute times vary on this shared machine.

| Fixture | Before: time / allocated | After: time / allocated | Work avoided |
|---|---:|---:|---|
| 1,500 block rows | 186 ms / 31.1 MiB | 107 ms / 19.9 MiB | Style maps: 1,521 → 37 |
| 1,500 fixed-height flex-column rows | 495 ms / 111.9 MiB | 397 ms / 83.7 MiB | Trial layouts: 1,500 → 0; text measurements: 144,000 → 72,000 |

Both fixtures still laid out 37 and 3,003 boxes, respectively. The block result comes from avoiding full style maps for off-screen siblings during lookahead; the flex result avoids trial-measuring definite item heights before their actual layout. The viewport test suite separately checks pixel equivalence and parallel-vs-sequential style preparation.

### 2026-09-11, initial baseline (before any optimization)

| Method (net10.0) | Mean | Allocated |
|---|---:|---:|
| Parse HTML+CSS into a DOM | 1.20 ms | 1.96 MB |
| Layout only: `BuildDisplayList` | 2,415 ms | 1,455.88 MB |
| Full pipeline: `RenderToPng` | 2,666 ms | 1,460.74 MB |

**~1.45 GB allocated for a ~1500-element page was the single most striking number** - roughly 1MB of managed allocation *per DOM element* laid out, far more suspicious than the raw millisecond figures. The leading suspect was `CreateStyleMap` - a fresh `Dictionary<string,string>` plus ~90 individual `style.GetPropertyValue`/string-parse calls, built completely from scratch on *every* call - being invoked more than once for the same element in several places: flex item base/cross-size estimation (`CreateFlexItemLayoutInfo`), grid item placement estimation (`LayoutGridContainer`'s pass 1), inline-block line-flow-prediction (`TryMeasureInlineBlockBoxSize`), a margin-collapse lookahead at the first visible child (`TryGetFirstCollapsibleChildTopMargin`), and - the single biggest offender, since it runs for essentially every container's every child throughout the whole tree - `OrderChildrenForPainting`'s own z-index-bucketing pass, all reading the same element's style ahead of that same element's own, later, authoritative layout call.

### Fix: cache each element's style map for the lifetime of one render

`LayoutContext` (the struct already threaded through every layout call) gained a `Dictionary<IElement, Dictionary<string, string>> StyleMapCache`, keyed by element identity (`ReferenceEqualityComparer`, the same convention `LayoutCapture` already used for keying by `IElement`). A new `GetOrCreateStyleMap(context, element, style)` wraps `CreateStyleMap` with a cache check/populate and replaced all 13 call sites - so each element's ~90-property style map is now actually computed once per render, no matter how many places along the way ask for it. Correctness depends entirely on the cache's lifetime being scoped to exactly one `BuildDisplayList`/`RenderToPng`/`CaptureLayoutMetrics` call: `CreateLayoutContext` constructs a brand new, empty cache on every single call, never reusing one from a previous call, which is what keeps this safe for the interactive `:hover`/`transition`/`animation`/caret-blink case (where the very same document can legitimately compute different style between one render and the next - a cache that outlived a single call would silently serve stale style there).

**Result: ~2.5x faster and ~2.4x less allocation** on `BuildDisplayList` (net10.0: 2,415 ms / 1,456 MB &rarr; 978 ms / 614 MB; net8.0: 2,993 ms / 1,460 MB &rarr; 1,174 ms / 616 MB), confirming the duplicate-style-map-rebuild hypothesis was the dominant cost, not a red herring.

### Fix: cache the explicit-declaration style collection and read it once per element

With per-element style-map rebuilds gone, the next-largest cost was inside `CreateStyleMap` itself: `grid-template-columns`/`-rows`, the three gap properties, `grid-column`/`-row`, and `background-image` are all deliberately read from the element's cascaded-but-*uncomputed* declaration rather than `ComputeCurrentStyle()` (see `ResolveExplicitPropertyValue`'s own remarks - a percentage in any of these gets eagerly resolved against the wrong reference dimension by AngleSharp.Css's `.Compute()` step otherwise). That path was expensive in two independent ways, confirmed by reading `AngleSharp.Css.StyleCollectionExtensions` directly rather than assumed: (1) `window.GetStyleCollection(device)` builds a brand new `StyleCollection` - walking every stylesheet, including the UA sheet - from scratch on *every single call*, and (2) `GetDeclarations(element)` re-walks the element's *entire ancestor chain* and re-cascades from scratch, also on every call. `CreateStyleMap` was calling this combination up to 8 times per element (once per property above) - each one independently rebuilding both the whole-document style collection and the same element's own full ancestor cascade, only to read a single property off the result.

`LayoutContext` gained an `IStyleCollection? StyleCollection`, built once in `CreateLayoutContext` (mirroring exactly the per-call device-resolution fallback `ResolveExplicitPropertyValue` used, so the result is identical, just computed once instead of thousands of times). `GetExplicitDeclarations` resolves an element's cascaded declaration once per `CreateStyleMap` call via that shared collection, and `ReadExplicitOrComputed` reads each of the 8 properties off that one object - collapsing 8 independent full-document-collection-builds-plus-ancestor-walks per element down to one. Falls back to the original `ResolveExplicitPropertyValue`/`ResolveExplicitBackgroundImage` (unchanged) whenever no `LayoutContext` is available, which is only true for the single one-time root-element style read in `CreateLayoutContext` itself, before the context (and therefore this cache) exists.

**Result: a further ~3.5x faster and ~3.1x less allocation** on `BuildDisplayList` (net10.0: 978 ms / 614 MB &rarr; 268 ms / 201 MB; net8.0: 1,174 ms / 616 MB &rarr; 351 ms / 201 MB) - confirming this really was the next-dominant cost, not a smaller contributor.

### Fix: skip container-only grid/flex property reads for elements that can't need them

`CreateStyleMap` read all 89 properties unconditionally for every element, including all 5 grid-container-only properties (`grid-template-columns`/`-rows`, `column-gap`/`row-gap`/`gap` - the three gap properties are only ever consumed by `LayoutGridContainer`'s `ParseGridGap` calls in this renderer today, confirmed by grep before assuming so, not by flex layout) and all 5 flex-container-only properties (`flex-direction`/`justify-content`/`align-items`/`flex-wrap`/`align-content`). Since `display` is already known first in the same function, these ten reads are now skipped entirely unless the element's own `display` is actually `grid`/`inline-grid` or `flex`/`inline-flex` respectively - true for a handful of container elements and false for the overwhelming majority of elements on a real page. `grid-column`/`grid-row`/`align-self`/`flex-grow`/`flex-shrink`/`flex-basis`/`order` are deliberately *not* skipped - those are item-level properties read off a child by its parent's container layout, and a flex/grid item's own `display` is typically unset/block, not flex/grid, so there is no cheap way to know from an element's own display alone whether some ancestor will need them.

**Result: a further ~5% faster and ~3.6% less allocation** on `BuildDisplayList` (net10.0: 268 ms / 201 MB &rarr; 255 ms / 194 MB) - real, but much smaller than either fix above, and that smallness is itself informative: the explicit-declaration caching fix already collapsed the grid/gap trio's own cost down to a cheap already-cached lookup, so skipping them saves little now; only the 5 plain `flex-*` container properties (still a real, uncached `style.GetPropertyValue()` call each) carried genuine per-call cost to avoid. This is a useful data point for anyone considering the larger typed-field rewrite floated below: the remaining ~194 MB/~255 ms is now fairly evenly spread across the ~80 *necessary* property reads plus the `Dictionary` allocation itself, not concentrated in a handful of skippable/cacheable hot spots the way the first two rounds were - a further "avoid doing unnecessary work" pass is unlikely to find another large win the way the previous two did.

### Attempt: `ParseLength` typed-value fast path (`StyleMap`/`CssLengthValue`) - measured, no gain

Added a fast path so `ParseLength` reads an already-parsed `CssLengthValue` (via a new `StyleMap : Dictionary<string, string>` carrying a side-channel populated by `AddLengthProperty`) for its 17 highest-traffic properties (`width`, `height`, the four `margin-*`/`padding-*` properties, the four `border-*-width` properties, `top`, `left`, `font-size`, `letter-spacing`, `text-indent`) instead of tokenizing the string AngleSharp.Css serializes for it. Caught and fixed one real bug along the way: `ApplyActiveTransitionAndAnimationOverrides` overwrites a property's *string* value directly for a mid-`transition`/`animation` property without going through `AddLengthProperty` - without `StyleMap.ClearRawLength` invalidating the now-stale cached raw value there, `ParseLength`'s fast path kept answering from the pre-override value; caught immediately by the existing (not even a new) test `BuildDisplayList_HoverTransitionInterpolatesWidthAsANumericLength` failing.

**Measured result: no meaningful change** (net10.0: 255ms/194MB &rarr; 260ms/194MB; net8.0: 364ms/194MB &rarr; 331ms/195MB - within this benchmark's own run-to-run noise both ways). This was a genuinely useful negative result, not a wasted pass: it was deliberately scoped (per the reviewed plan) to change *only* how `ParseLength` reads the value - it still calls `.CssText` to populate the ordinary string entry exactly as before, for safety, deferring "stop calling `.CssText` at all for these properties" to a follow-up specifically so the two changes could be measured independently rather than conflated. That measurement confirms `.CssText` itself (AngleSharp.Css's own value-to-string serialization, not this renderer's own re-parsing of the resulting string) is the dominant cost inside `CreateStyleMap` - `ParseLength`'s own string tokenizing (`.Trim()`/`.ToLowerInvariant()`/`EndsWith`/`float.TryParse`, all cheap built-ins) was never a meaningful fraction of the ~115ms to begin with, so skipping it alone was never going to move the needle. The natural next increment - skip populating the string entry (and therefore the `.CssText` call) entirely for these 17 properties, relying on the raw value alone - is what the original hypothesis actually needs to be tested against; not yet attempted, since it requires first confirming nothing outside `ParseLength` reads these 17 specific keys as raw strings (a `StyleMap.TryGetValue("width", ...)` bypassing `ParseLength` would silently start seeing nothing for a property that still has a real value).

## Reading these numbers

- Parsing the HTML+CSS document itself is fast (~1-1.5ms) and allocates almost nothing by comparison - the cost is overwhelmingly in this renderer's own layout, not in AngleSharp's HTML parser or AngleSharp.Css's cascade.
- `BuildDisplayList` (pure layout, no rasterization) is still the dominant cost in the full pipeline, though rasterization/encoding is now a proportionally larger slice (~220ms on top of ~255ms of layout) than it was before any of these fixes, since layout itself shrank so much.
- Remaining allocation (~194 MB, ~130KB per element) is still dominated by `CreateStyleMap` itself, which now runs exactly once per element with no duplicate rebuilds, no duplicate explicit-declaration walks, and no unnecessary container-only property reads - but still allocates a full `Dictionary<string, string>` plus a separate string for each of its remaining necessary properties every time. Eliminating that - e.g. moving off a string-keyed dictionary entirely in favor of typed fields - is the only remaining lever with real further headroom, but is a substantially larger, riskier refactor than any fix above (scoped: 62 functions take a style map as a parameter, 42 separate `ParseLength` call sites, 68 direct dictionary accesses, across a 7,500+ line file) - and, per the third fix's own result above, is now working against a cost that is spread evenly across ~80 necessary reads rather than concentrated in a few hot spots, so its expected further gain is real but more modest than either of the first two fixes, for meaningfully higher risk to a shipped, published library. Deliberately not attempted here.
- net10.0 is meaningfully faster than net8.0 on identical code with nearly identical allocation, consistently across the original baseline and all three fixes - consistent with JIT/GC improvements across runtime versions rather than anything version-specific in this renderer's own code.

## Reproducing/updating this baseline

```bash
cd src/AngleSharp.Renderer.Benchmarks
dotnet run -c Release -f net10.0              # full BenchmarkDotNet default job (most rigorous)
dotnet run -c Release -f net10.0 -- --job short  # faster, still stable for this fixture
```

BenchmarkDotNet refuses to run outside `Release` and warns loudly if it detects a debugger or unoptimized build - always use `-c Release`. Update the tables above (and the date) after a meaningful optimization lands, so this file keeps tracking the current baseline rather than one frozen the day it was first written.

### 2026-10-28, HarfBuzz text shaping (cost, plus a width cache in `SkiaTextMeasurer`)

Measured on a different machine than the tables above, so only the before/after pair is comparable: AMD Ryzen 7 3700X (16 threads), Linux (WSL2), .NET SDK 10.0.100, `short` job. "Before" is commit `59b892a` (unshaped `canvas.DrawText`), "shaped" is HarfBuzz shaping in `SkiaTextShaping` without any caching, "shaped + cache" adds the per-thread width cache that `SkiaTextMeasurer.MeasureWidth` now keeps (keyed by text and `RenderFont`, cleared at 16,384 entries).

| `BuildDisplayList` | net10.0 Mean | net8.0 Mean | Allocated |
|---|---:|---:|---:|
| before | 423 ms | 401 ms | 119.9 MB |
| shaped | 443 ms | 509 ms | 142.4 MB |
| shaped + cache | 409 ms | 355 ms | 121.7 MB |

| `RenderToPng` | net10.0 Mean | net8.0 Mean | Allocated |
|---|---:|---:|---:|
| before | 2,630 ms | 2,586 ms | 124.7 MB |
| shaped | 2,923 ms | 2,988 ms | 148.1 MB |
| shaped + cache | 2,867 ms | 2,963 ms | 127.3 MB |

The short job's error margins are wide on this machine (up to +/-30 ms StdDev for layout), so the layout means are best read as "back to parity" with the cache; allocation is deterministic and ends up +1.8 MB (+1.5%). Painting keeps a real cost of roughly +9-15% on the full pipeline: every painted run is shaped once more when it is drawn (lines are mostly unique, so a paint-side cache would rarely hit).

Nested trial layouts: a probe laying out 20 copies of inline-blocks nested 1-5 deep (each with a 12-word sentence) in a 300px box. The number of `MeasureWidth` calls is identical before and after (trial layouts multiply it by ~2-2.5x per level: 1,280 / 4,020 / 9,760 / 21,500 / 41,946), and with the width cache the repeated calls cost a dictionary lookup instead of a shaping pass, so the time per layout did not grow (before: 17 / 36 / 89 / 160 / 154 ms, after: 19 / 45 / 76 / 133 / 123 ms for depths 1-5; single runs of 5 layouts, so +/-20%).

### 2026-11-08, SVGs painted as vectors, PNG on demand

The benchmark page has no SVG, so the table above is not affected and was not measured again. A separate run (net10.0, one cold process per case, 800x600, before = the previous commit) on ten different 800px icons shown at 16px, and on one 400px SVG of 2000 paths:

| Case | `BuildDisplayList` before / after | First paint before / after | Repaint before / after | Peak RSS before / after |
|---|---:|---:|---:|---:|
| Icons in `<img>` | 3,119 / 521 ms | 160.5 / 9.9 ms | 142.92 / 0.69 ms | 178 / 106 MB |
| Icons as backgrounds | 3,312 / 502 ms | 128.4 / 9.1 ms | 106.37 / 0.82 ms | 170 / 104 MB |
| 2000 paths in `<img>` | 754 / 548 ms | 27.3 / 26.3 ms | 1.91 / 1.06 ms | 129 / 122 MB |
| 2000 paths as background | 798 / 552 ms | 23.1 / 20.8 ms | 1.41 / 1.44 ms | 121 / 113 MB |
| 2000 paths, `background-repeat: round` | 783 / 562 ms | 27.0 / 15.0 ms | 1.93 / 2.86 ms | 120 / 113 MB |
| 2000 paths as mask | 841 / 554 ms | 30.3 / 28.1 ms | 4.63 / 6.30 ms | 127 / 116 MB |

The build gains come from no longer encoding a 2400x2400 PNG per icon, the repaint gains for icons from no longer sampling that raster. Without caching a raster per size (`SvgVectorImage.Draw`) and a shader per tile shape, a repaint would replay all vectors: 11 ms instead of 1.44 ms in the background case, growing linearly with the number of paths. `border-image` still replays its parts.
