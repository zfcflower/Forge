# Forge Performance Optimization Progress Log

## Batch 1

### ITEM-01 — `Forge.Workspace` (`SpecSearch.cs`, `SpecGraph.cs`)
- **Commit**: `680f3da0` (`perf(Forge.Workspace): optimize SpecSearch tokenization, stemming, indexing and query allocations`)
- **Scope**: `src/Forge.Workspace/Specs/SpecSearch.cs`, `src/Forge.Workspace/Specs/SpecGraph.cs`, `tools/Forge.Bench/SpecSearchScenarios.cs`, `tools/Forge.Bench/Program.cs`
- **Changes**:
  - Replaced regex-based tokenization and string-slicing Porter stemmer with single-pass `ReadOnlySpan<char>` scanner, stackalloc scratch buffers with `ArrayPool<char>.Shared` fallback (`try/finally`), `FrozenSet<string>.GetAlternateLookup<ReadOnlySpan<char>>()` stopwords, and in-place Span stemming.
  - Added zero-allocation `CountTerms` (via `Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>>()`), `CollectMatchingSpans`, `ContainsFlattenedPhrase`, and single-pass `FlattenSectionWithLeadingSpace`.
  - Converted `SpecSearchIndex` regexes to `[GeneratedRegex]`, guarded `DisplayLine`/`CleanInline` regexes with fast character checks, converted `ScoredSection`/`Fused`/`SpecTermOption`/`SpecQueryTerm` to structs/arrays to eliminate `IReadOnlyList` enumerator boxing, and made `SpecGraph.Index` cache-hit path zero-allocation.
- **Verification**:
  - Release build (`Forge.Workspace`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (`SpecSearchTests` + 6 `SpecGraph*`/`Spec*` test classes): **55/55 passed** (0.260s).
  - Benchmark (`Forge.Bench.exe specsearch`, exclusive CPU, `hits=10 total=280`):
    - `specsearch.build` (n=20): p50 **30.931 ms → 17.388 ms (-43.8%)**, p95 **39.484 ms → 20.235 ms (-48.8%)**, alloc **14,778,158 → 3,130,288 B/op (-78.8%)**, GC **16/10/1 → 3/1/0**.
    - `specsearch.query` (n=100): p50 **1.004 ms → 0.756 ms (-24.7%)**, p95 **1.064 ms → 0.825 ms (-22.5%)**, alloc **648,683 → 118,856 B/op (-81.7%)**, GC **3/1/0 → 1/0/0**.

### ITEM-02 — `Forge.Core` (`ChunkedBuffer.cs`, `ModelCatalogFetcher.cs`, `CatalogReader.cs`, `ModelCatalogParser.cs`, `ModelCatalogJson.cs`)
- **Commit**: `6b6b502c` (`perf(Forge.Core): pool catalog download buffer and fast-dispatch UTF-8 JSON parsing`)
- **Scope**: `src/Forge.Core/Providers/ChunkedBuffer.cs`, `ModelCatalogFetcher.cs`, `CatalogReader.cs`, `ModelCatalogParser.cs`, `ModelCatalogJson.cs`
- **Changes**:
  - Added strictly-scoped pooled mode `ChunkedBuffer.CreatePooled()` (`IDisposable`, 64 KiB `ArrayPool<byte>.Shared` chunks below the LOH threshold, guarded against `ToContent()` escape and use-after-dispose) while keeping default `new ChunkedBuffer()` unpooled for `HttpContent` safety.
  - Switched `ModelCatalogFetcher.FetchAsync` to `using var payload = ChunkedBuffer.CreatePooled();` so the ~5.7 MiB download buffer is returned immediately after synchronous parsing on all return/exception paths.
  - Replaced UTF-16 `ValueTextEquals("...")` with UTF-8 `"..."u8` literals, added length + first-byte `ValueSpan` fast-path dispatch in `ModelCatalogParser.ReadModel`, `ModelCatalogJson.ReadModel`, `CatalogReader.Inputs`, and `CatalogReader.Efforts`, switched `ModelCatalogJson.Write` to UTF-8 literals, added `CatalogReader.SkipIfContainer` to skip ~80K no-op `reader.Skip()` calls on primitives, and pre-sized provider/model dictionaries.
- **Verification**:
  - Release build (`Forge.Core`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (`ModelCatalogReadTests`, `ModelCatalogStoreTests`, `ModelCatalogViewTests`): **18/18 passed** (0.162s).
  - Benchmark (`Forge.Bench.exe catalog` / `catalog.cache`, exclusive CPU, `9600 models`):
    - `catalog.fetch` (n=10): p50 **42.669 ms → 28.324 ms (-33.6%)**, p95 **85.860 ms → 30.858 ms (-64.1%)**, alloc **8,699,568 → 2,754,584 B/op (-68.3%)**, GC **6/6/1 → 1/1/0**.
    - `catalog.cache` (n=20, isolated): p50 **10.797 ms → 10.193 ms (-5.6%)**, p95 **29.382 ms → 16.641 ms (-43.4%)**, alloc **2,786,112 → 2,744,232 B/op (-1.5%)** (at ~2.7 MB live model-object floor).

## Batch 2

### ITEM-03 — `Forge.Workspace` (`UnifiedDiffParser.cs`)
- **Commit**: `2ada8675` (`perf(Forge.Workspace): stream UnifiedDiffParser lines and parse via ReadOnlySpan`)
- **Scope**: `src/Forge.Workspace/Diff/UnifiedDiffParser.cs`, `tools/Forge.Bench/UnifiedDiffScenarios.cs`, `tools/Forge.Bench/Program.cs`
- **Changes**:
  - Added dedicated `Forge.Bench` scenarios (`diffparse.string`, `diffparse.stream`) to measure 50 files × 4 hunks (~593 KiB, 7,600 lines) unified diff parsing.
  - Replaced `ParseAsync`'s `ReadToEndAsync` whole-string buffering + `SplitLines` with direct `StreamReader.ReadLineAsync` streaming into the line parser.
  - Rewrote `UnifiedDiffParser` to slice lines via `ReadOnlySpan<char>` without intermediate line lists or `yield return` iterator state machines, pre-size `HunkBuilder` buffers, track line counts incrementally, and return finalized lists directly without `ToArray()` copies.
- **Verification**:
  - Release build (`Forge.Workspace`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (`DiffSideMappingTests`, `GitDiffToolTests`): **14/14 passed**.
  - Benchmark (`Forge.Bench.exe diffparse`, exclusive CPU, `files=50 lines=7600`, 593 KiB):
    - `diffparse.string` (n=50): p50 **0.757 ms → 0.366 ms (-51.7%)**, p95 **1.852 ms → 1.521 ms (-17.9%)**, throughput **66.1k → 136.5k items/s**, alloc **3,452,720 → 1,835,384 B/op (-46.8%)**, GC **9/7/1 → 5/4/2**.
    - `diffparse.stream` (n=40, `alloc=process-wide`): p50 **1.103 ms → 0.719 ms (-34.8%)**, p95 **12.752 ms → 1.274 ms (-90.0%)**, p99 **13.519 ms → 1.440 ms (-89.3%)**, throughput **45.4k → 69.5k items/s**, alloc **5,902,115 → 3,821,136 B/op (-35.3%)**, GC **20/20/10 → 8/8/0** (zero Gen2 GC), peak dMB **1.2 → 0.0**.

### ITEM-04 — `Forge.Core` (`ProviderJson.cs`, `AnthropicProvider.cs`, `IdleTimeoutStream.cs`)
- **Commit**: `4182566f` (`perf(Forge.Core): reduce provider JSON chunk slack and fast-path Anthropic SSE deltas`)
- **Scope**: `src/Forge.Core/Providers/ProviderJson.cs`, `src/Forge.Core/Providers/AnthropicProvider.cs`, `src/Forge.Core/Providers/IdleTimeoutStream.cs`
- **Changes**:
  - Lowered `ProviderJson.StringSegmentChars` from `12 * 1024` to `2 * 1024` so `Utf8JsonWriter`'s worst-case 6x span request drops from ~72 KiB to ~12 KiB, raising `ChunkedBuffer` 80 KiB chunk packing from ~55% to ~85–90% without pooling `HttpContent` buffers.
  - Added a stack-allocated `Utf8JsonReader` fast path (`TryParseContentBlockDelta`) in `AnthropicProvider.ParseAsync` for `content_block_delta` frames, eliminating per-token `JsonDocument` and transient `"type"` string allocations while falling back to `ParseUtf8Chunk` on any unexpected shape or malformed JSON to preserve exact error semantics.
  - Added a synchronous-completion fast path in `IdleTimeoutStream.ReadAsync` for `TimeProvider.System` (skipping `CancelAfter` timer queue lock churn when buffered bytes are immediately available), while preserving pre-read timer registration for custom `TimeProvider` instances.
- **Verification**:
  - Release build (`Forge.Core`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (11 Provider & Anthropic test classes including `ProviderCredentialAndTimeoutTests`): **112/112 passed** (2.254s).
  - Benchmark (`Forge.Bench.exe provider`, exclusive CPU, n=40, `alloc=process-wide`):
    - `provider.sse.stream` (`1001 events, 118 KiB`): p50 **2.098 ms → 1.119 ms (-46.7%)**, p95 **2.353 ms → 1.417 ms (-39.8%)**, throughput **477.2k → 894.6k items/s (+87.5%)**, alloc **265,304 → 81,208 B/op (-69.4%)**, GC **0/0/0 → 0/0/0**.
    - `provider.request.multimodal` (`body 512 KiB`): p50 **0.065 ms → 0.058 ms (-10.8%)**, p95 **0.111 ms → 0.101 ms (-9.0%)**, alloc **919,464 → 591,336 B/op (-35.7%)**, GC **2/0/0 → 1/0/0**, peak dMB **1.1 → 0.1**.
    - `provider.request.1MiB` (`body 1025 KiB`): alloc **1,363,472 → 1,199,512 B/op (-12.0%)**, p99 **1.983 ms → 1.741 ms (-12.2%)**, p50 **0.196 ms → 0.230 ms** (within ~34 µs noise on 160-message segmentation tradeoff).
    - `provider.request.small` (`body 1 KiB`): p50 **0.013 ms → 0.013 ms**, p99 **0.026 ms → 0.019 ms**, alloc **18,152 → 18,056 B/op**.

## Batch 3

### ITEM-05 — `Forge.Editor` (`RuleScanner.cs`, `Tokenizer.cs`, `IHighlightSource.cs`, `ScopeTable.cs`, `TextSearch.cs`)
- **Commit**: `fd2df6c5` (`perf(Forge.Editor): reduce TextMate capture/line allocations and make caches bounded`)
- **Scope**: `src/Forge.Editor/TextMate/Internal/Regexes/RuleScanner.cs`, `src/Forge.Editor/TextMate/Internal/Tokenizer.cs`, `src/Forge.Editor/Highlighting/IHighlightSource.cs`, `src/Forge.Editor/Highlighting/ScopeTable.cs`, `src/Forge.Editor/Text/TextSearch.cs`, `tools/Forge.Bench/EditorTokenizerScenarios.cs`, `tools/Forge.Bench/Program.cs`
- **Changes**:
  - Added dedicated `Forge.Bench` scenarios (`editor.tokenize.cs`, `editor.tokenize.fresh`) to directly benchmark `Forge.Editor.Highlighting.Tokenizer` on a 928-line (33 KiB) C# source file.
  - Replaced whole-scanner `_startSensitive` flag in `RuleScanner` with per-pattern `_patternStartSensitive`, allowing line-level `Lookup` caching for sibling non-`\G` patterns; updated `CollectCaptures` to reuse `.Current` compiled `Regex` and start at `_captures[0].Index` for non-`\G` patterns.
  - Updated `Tokenizer.HasAnyCapture` to start at group `i = 1` (group 0 is already captured on the span path), changed `StringHighlightSource` to index `(Start, Length)` line spans instead of allocating per-line substrings, switched `ScopeTable` to geometric 2× array growth with acquire/release `_count` publishing, and replaced `TextSearch.RegexCache.Clear()` full-cache flush with incremental FIFO eviction via `ConcurrentQueue`.
- **Verification**:
  - Release build (`Forge.Editor`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (Editor/Highlight test suite): **16/16 passed**.
  - Benchmark (`Forge.Bench.exe editor.tokenize` & `editor`, exclusive CPU, `lines=928 tokens=9354 scopes=66`):
    - `editor.tokenize.cs` (n=20): alloc **2,921,348 → 2,415,004 B/op (-17.3%)**, GC **3/1/0 → 2/1/0**, p95 **91.952 → 87.579 ms (-4.8%)**, p99 **122.648 → 102.374 ms (-16.5%)**.
    - `editor.tokenize.fresh` (n=15): p50 **91.725 → 86.405 ms (-5.8%)**, p95 **98.232 → 94.691 ms (-3.6%)**, alloc **3,105,164 → 2,584,280 B/op (-16.8%)**, GC **3/2/1 → 3/2/1**.
    - `editor.preview-open.cs-64KiB` (n=5, UI thread): `deferred` **40.1 → 25.4 ms (-36.7%)**, alloc **12,271,940 → 10,987,744 B/op (-10.5% / -1.28 MB)**.
    - `editor.preview-open.cs-4KiB` (n=5, UI thread): `deferred` **25.2 → 10.7 ms (-57.5%)**, p50 **51.295 → 47.918 ms (-6.6%)**, alloc **7,913,720 → 7,432,176 B/op (-6.1%)**.

### ITEM-08 — `Forge.Core` (`Compaction.cs`, `SqliteSessionStore.SessionSearch.cs`)
- **Commit**: `40dc2418` (`perf(Forge.Core): eliminate Compaction text/clip copies and SessionSearch closure allocations`)
- **Scope**: `src/Forge.Core/Agents/Compaction.cs`, `src/Forge.Core/Storage/SqliteSessionStore.SessionSearch.cs`
- **Changes**:
  - Added single-block fast paths in `SessionRecentText.UserText`, `AssistantText`, `ToolText`, and `SerializeToolContent` to avoid `StringBuilder` + `List<string>` + `string.Join` double copies on single-block messages.
  - Updated `CompactionTokens.EstimateBlock` and `EstimateTool` to use `CountLength(...)` instead of `Count(string.Concat(...))`, and replaced `mime.ToLowerInvariant()` in `EstimateMedia` with `StringComparison.OrdinalIgnoreCase`.
  - Refactored `CompactionTokens.FlattenMessage` with a single-block fast path and extracted `FlattenBlock`, `ConcatClipped`, and `FormatClipped` using single-allocation `string.Create` plus a SIMD `!span.ContainsAnyInRange('\uD800', '\uDFFF')` fast path for BMP/ASCII strings (preserving exact surrogate-safe rune clipping when surrogates are present).
  - Pre-sized `grouped`, `order`, `matches`, and `results` in `SqliteSessionStore.SessionSearch.cs` and replaced the `matches.Exists(existing => ...)` closure with a static `ContainsSourceId` loop.
- **Verification**:
  - Release build (`Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (11 Compaction & SessionSearch test classes): **161/161 passed** (9.616s).
  - Benchmark (`Forge.Bench.exe compaction`, exclusive CPU, 7/7 acceptance checks passed):
    - `compaction.recent-text` (n=50, `4004200 chars`, 400 messages): p50 **0.639 → 0.286 ms (-55.2%, 2.23×)**, p95 **0.803 → 0.358 ms (-55.4%)**, p99 **0.981 → 0.399 ms (-59.3%)**, throughput **626.0k → 1.4 Mitems/s**, alloc **16,105,696 → 8,017,696 B/op (-50.2% / -8.09 MB)**, GC **43/0/0 → 22/0/0**, peak dMB **0.5 → 0.0**.
    - `compaction.flatten` (n=2000, `10205 chars`, 8k-char tool exchange): p50 **0.036 → 0.002 ms (-94.4%, ~18×)**, p95 **0.045 → 0.002 ms (-95.6%)**, p99 **0.065 → 0.004 ms (-93.8%)**, throughput **56.2k → 1.3 Mitems/s**, alloc **93,880 → 20,744 B/op (-77.9%)**, GC **10/0/0 → 2/0/0**.
    - `compaction.ceiling`, `compaction.wire`, `compaction.estimate.*`: zero regression, exact token & char counts preserved.

## Batch 4

### ITEM-07 — `Forge.IO` (`FileWalker.cs`, `GitIgnore.cs`, `SearchFilter.cs`, `GrepEngine.cs`)
- **Commit**: `6c348e5d` (`perf(Forge.IO): eliminate per-entry FileWalker/GitIgnore allocations and pool GrepEngine worker buffers`)
- **Scope**: `src/Forge.IO/Files/FileWalker.cs`, `src/Forge.IO/Search/GitIgnore.cs`, `src/Forge.IO/Search/SearchFilter.cs`, `src/Forge.IO/Search/GrepEngine.cs`
- **Changes**:
  - Subclassed `FileSystemEnumerator<bool>` directly inside `FileWalker.Classify` so `FileName` is inspected as `ReadOnlySpan<char>`, `.git` and ignored entries are filtered before allocating `RelativePath`/`FullPath`, and per-entry `Entry.Name` string allocations on nested files are eliminated.
  - Added `internal interface IScopedPathFilter` implemented by `GitIgnore` and `SearchFilter` to resolve directory rule chains once per directory instead of acquiring locks and hashing directory paths on every file; compressed empty `.gitignore` nodes out of `GitIgnore.RuleNode` parent chains; skipped constructing `GitIgnore` when `SearchFilter.includeIgnored` is true.
  - Raised `GrepEngine`'s bounded channel capacity from `concurrency * 2` (16) to `concurrency * 64` (512) with `TryWrite` fast path, removed the extra `Enumerate()` iterator state machine, rented one reusable 64 KiB read buffer per worker task with a single-read fast path (eliminating per-file `RandomAccess.GetLength` syscalls and `ArrayPool` churn), made `FileScan` a `struct`, batched per-worker counters, and enabled UTF-8 byte prefiltering even when `ContextLines > 0`.
- **Verification**:
  - Release build (`Forge.IO`, `Forge.App`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (9 IO / FileWalker / GitIgnore / SearchFilter / Grep / Find / RepoMap / SpecGraphScope / WorkingTreeEvents test classes): **86/86 passed** (1.832s).
  - Benchmark (`Forge.Bench.exe walk` & `grep`, exclusive CPU, 3/3 walk & 4/4 grep acceptance checks passed):
    - `walk.plain.1k` (n=20): p50 **0.540 → 0.503 ms** (impl/base **1.43× → 1.19×**), alloc **385,872 → 337,768 B/op (-12.5%)**.
    - `walk.plain.10k` (n=20): p50 **3.785 → 3.248 ms (-14.2%)** (impl/base **1.46× → 1.15×**), alloc **3,461,184 → 2,980,856 B/op (-13.9% / -480 KB)**.
    - `walk.plain.100k` (n=10): impl/base vs `Directory.EnumerateFileSystemEntries` **1.12× (+14.0%) → 0.84× (-14.3% faster than BCL)**, alloc **33,730,656 → 28,927,808 B/op (-14.2% / -4.80 MB)**, GC0 **20 → 15 (-25%)**.
    - `walk.gitignore.10k` (n=20): impl/base vs unfiltered `FileWalker` **1.36× → 1.18×**, alloc **3,464,840 → 2,984,232 B/op (-13.9%)**, GC **5/0/0 → 4/0/0**.
    - `grep.literal.hit.10k` (n=20): alloc **5,811,080 → 4,677,380 B/op (-19.5% / -1.13 MB)**, GC **6/3/2 → 2/0/0** (zero Gen1/Gen2).
    - `grep.literal.miss.10k` (n=20): p50 **1,137.296 → 942.311 ms (-17.1%)** (impl/base vs rg **4.16× → 3.48×**), alloc **5,008,748 → 4,092,912 B/op (-18.3%)**.
    - `grep.literal.hit-over-limit.10k` (n=20): p50 **1,085.803 → 967.680 ms (-10.9%)** (impl/base vs rg **4.03× → 3.67×**), alloc **5,319,425 → 4,093,307 B/op (-23.1% / -1.23 MB)**, GC **4/1/1 → 4/0/0** (zero Gen1/Gen2).

## Batch 5

### ITEM-09a — `Forge.Mcp` (`RpcJson.cs`, `SseEventStream.cs`, `JsonRpcPeer.cs`, `StdioTransport.cs`)
- **Commit**: `454057d2` (`perf(Forge.Mcp): pool RpcJson writers, optimize SseEventStream and StdioTransport framing`)
- **Scope**: `src/Forge.Mcp/Forge.Mcp.csproj`, `src/Forge.Mcp/RpcJson.cs`, `src/Forge.Mcp/SseEventStream.cs`, `src/Forge.Mcp/JsonRpcPeer.cs`, `src/Forge.Mcp/StdioTransport.cs`
- **Changes**:
  - Pooled a `[ThreadStatic]` reusable `ArrayBufferWriter<byte>` + `Utf8JsonWriter` in `RpcJson` (dropping retained buffers > 64 KiB), eliminated per-frame `Build(Action<Utf8JsonWriter>)` closures across `Request`/`Notification`/`Result`/`Error`, switched JSON property names to UTF-8 `u8` literals, and reused the thread-static writer in `JsonText.ToUtf8`.
  - Replaced per-line `Substring` allocations in `SseEventStream` with `ReadOnlySpan<char>` field/value parsing, shared a static `UTF8Encoding`, and added a single-`data:` line fast path bypassing `StringBuilder` copy.
  - Switched `JsonRpcPeer` property lookups to UTF-8 `u8` literals and avoided allocating a deadline `CancellationTokenSource` when `Timeout.InfiniteTimeSpan` or a 3-token array when `!ct.CanBeCanceled`.
  - Pooled a 16 KiB `ArrayPool<byte>.Shared` read buffer in `StdioTransport.ReadStdoutAsync`, added SIMD `IndexOf((byte)'\n')` scanning, and delivered complete lines directly via zero-copy `buffer.AsMemory(start, rel)` when `line.Length == 0`.
- **Verification**:
  - Release build (`Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (`McpPeerMemoryTests`, `McpToolAnnotationTests`): **5/5 passed**.
  - Benchmark (`Forge.Bench.exe protocol`, exclusive CPU):
    - `protocol.mcp.rpc-encode` (n=40, `frames=2000 bytes=245679`): p50 **0.912 → 0.898 ms (-1.5%)**, p95 **1.602 → 1.060 ms (-33.8%)**, alloc **1,432,200 → 352,200 B/op (-75.4% / -1.08 MB)**, GC **3/1/0 → 0/0/0** (zero GC).
    - `protocol.mcp.sse-parse` (n=40, `events=1000 chars=80780`): p50 **0.439 → 0.395 ms (-10.0%)**, p95 **0.674 → 0.612 ms (-9.2%)**, throughput **2.3 → 2.5 Mitems/s (+8.7%)**, alloc **1,432,160 → 880,008 B/op (-38.6% / -552 KB)**.

### ITEM-09b — `Forge.Acp` (`AcpLinePump.cs`, `AcpJsonRpcTransport.cs`, `AcpSegmentMapper.cs`)
- **Commit**: `d5c4abce` (`perf(Forge.Acp): zero-copy AcpLinePump, reuse transport writer, UTF-8 segment dispatch`)
- **Scope**: `src/Forge.Acp/Forge.Acp.csproj`, `src/Forge.Acp/Protocol/AcpLinePump.cs`, `src/Forge.Acp/Protocol/AcpJsonRpcTransport.cs`, `src/Forge.Acp/Segments/AcpSegmentMapper.cs`, `tools/Forge.Bench/Program.cs`, `tools/Forge.Bench/ProtocolScenarios.cs`
- **Changes**:
  - Added a zero-copy `readBuffer.AsMemory(offset, segLen)` fast path in `AcpLinePump` when a complete line fits inside the current read chunk, with lazy `ArrayPool<byte>.Shared` fallback for multi-chunk lines.
  - Reused a single `Utf8JsonWriter` field under `writeLock` in `AcpJsonRpcTransport`, switched `buffer.Clear()` to `buffer.ResetWrittenCount()`, eliminated per-frame closures via generic `WriteFrameAsync<TState>` with `static` lambdas across `RequestAsync`/`NotifyAsync`/`RespondAsync`/`RespondErrorAsync`, switched property names to UTF-8 `u8` literals, checked `Message is not { } handler` before `paramsElement.Clone()`, and added an uncontended `writeLock.Wait(0, cancellationToken)` fast path.
  - Replaced string-allocating `GetString()` dispatch in `AcpSegmentMapper.OnUpdate` and `TryGetTextChunk` with UTF-8 `ValueEquals("..."u8)` comparisons, and guarded `openCalls.ToArray()` with `if (openCalls.Count > 0)`.
- **Verification**:
  - Release build (`Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (`AcpAppTests`, `AcpAuthTests`, `AcpCoreTests`, `AcpLocalCommandsTests`, `AcpProviderLoopTests`, `AcpTranscriptSummaryTests`, `AcpUiTests`): **145/145 passed** (MCP + ACP combined **150/150 passed**).
  - Benchmark (`Forge.Bench.exe protocol`, exclusive CPU):
    - `protocol.acp.pump-dispatch` (n=40, `frames=1000 chars=9890`): p50 **2.514 → 2.276 ms (-9.5%)**, p95 **2.942 → 2.616 ms (-11.1%)**, throughput **397.8k → 439.4k items/s (+10.5%)**, alloc **869,616 → 765,544 B/op (-12.0% / -104 KB)**.
    - `protocol.acp.transport-write` (n=40, `frames=1000`): p50 **0.395 → 0.394 ms (-0.3%)**, p95 **0.483 → 0.462 ms (-4.3%)**, alloc **290,400 → 66,544 B/op (-77.1% / -224 KB)**, GC **1/0/0 → 0/0/0** (zero GC).

## Batch 6

### ITEM-11b — `Forge.Approval` (`Hashing.cs`, `ApprovalEngine.cs`, `ApprovalDatabase.cs`, `ApprovalStore.cs`)
- **Commit**: `36df7d78` (`perf(Forge.Approval): eliminate duplicate fingerprint hashing, pool UTF-8 buffers, reuse data_version command`)
- **Scope**: `src/Forge.Approval/Hashing.cs`, `src/Forge.Approval/ApprovalEngine.cs`, `src/Forge.Approval/ApprovalDatabase.cs`, `src/Forge.Approval/ApprovalStore.cs`
- **Changes**:
  - Replaced `string.Concat` / `Encoding.UTF8.GetBytes` / `SHA256.HashData` heap allocations in `Hashing.SourceHash`, `DependencyHash`, and `ApprovalFingerprint` with stackalloc / `ArrayPool<byte>` UTF-8 encoding, vectorized `IndexOf('\r')` + `CopyTo` single-pass CRLF normalization into `ArrayPool<char>`, and stackalloc 32-byte SHA-256 digests.
  - Eliminated the redundant second `Hashing.ApprovalFingerprint(candidate.*)` SHA-256 computation in `ApprovalEngine.Evaluate` after all three inputs were already verified ordinal-equal to the validated record.
  - Replaced `FormatTimestamp(parsed)` string allocation in `ApprovalDatabase.ParseTimestamp` with stackalloc `TryFormat` round-trip validation, replaced enum `.ToString()` boxing in `Write` with static switches, reused a single `PRAGMA data_version` `SqliteCommand` in `ApprovalStore`, and pre-sized snapshot dictionaries on reload.
- **Verification**:
  - Release build (`Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Unit tests (`ApprovalStoreTests`, `ToolApprovalLifecycleTests`): **17/17 passed**.
  - Benchmark (`Forge.Bench.exe approval`, exclusive CPU):
    - `approval.store.evaluate` (n=30, `allowed=500`): p50 **2.397 → 1.686 ms (-29.7%, best 1.488 ms -37.9%)**, p95 **3.757 → 1.872 ms (-50.2%)**, alloc **1,128,144 → 388,144 B/op (-65.6% / -740 KB)**, GC **2/1/0 → 0/0/0**.
    - `approval.store.reload` (n=25, `records=200`): alloc **256,488 → 200,856 B/op (-21.7%)**, GC **0/0/0 → 0/0/0**.
    - `approval.hashing` (n=30, `ops=500 fp=475703fd2f9b`): p50 **2.990 → 2.195 ms (-26.6%)**, p95 **3.463 → 2.701 ms (-22.0%)**, alloc **8,008,216 → 292,216 B/op (-96.4% / -7.72 MB)**, GC **13/0/0 → 0/0/0**.

### ITEM-11a — `Forge.Verification` (`WorkspaceFiles.cs`, `StaticAudit.cs`)
- **Commit**: `d026e0bc` (`perf(Forge.Verification): reuse FileWalker, stream SHA-256 fingerprint, GeneratedRegex and single-read audit cache`)
- **Scope**: `src/Forge.Verification/WorkspaceFiles.cs`, `src/Forge.Verification/StaticAudit.cs`, `tools/Forge.Bench/Program.cs`, `tools/Forge.Bench/VerificationApprovalScenarios.cs`
- **Changes**:
  - Replaced `DirectoryInfo`/`FileInfo` stack traversal in `WorkspaceFiles.Enumerate` with `FileWalker.Walk` (`FileSystemEnumerator` + directory-scoped `SearchFilter`).
  - Rewrote `VerificationPaths.Classify` as a single-pass `ReadOnlySpan<char>` scanner (eliminating `Split('/')` and 5× `GetFileNameWithoutExtension` allocations) and eliminated `prefix + "/"` allocations in `IsUnderDirectory` and `WorkspaceFiles.ProjectFiles`.
  - Streamed `WorkspaceFiles.HashFile` and `WorkspaceFiles.Fingerprint` via `File.OpenRead`, pooled 64 KiB read buffer, reusable `IncrementalHash`, and stackalloc path/digest buffers (zero per-file `byte[]` allocations).
  - Pooled `ArrayPool<char>` buffers with fast no-op exits in `SourceText.StripComments` and `StripNonCode`.
  - Converted all 7 `StaticAudit` regexes to `[GeneratedRegex]`, added single-read file text caching for layered/build files, cached `TestMethods` results across `CheckFormalProject` and `ScanBindings`, and added a fast exit when neither `Fact` nor `Theory` is present.
- **Verification**:
  - Release build (`Forge.Verification.UnitTests`, `FormalTests`, `E2ETests`, `Forge.App.Tests`, `Forge.Bench`): 0 warnings, 0 errors.
  - Tests: `UnitTests` (1/1), `FormalTests` (4/4 incl. Coyote), `E2ETests` (5/5), and 6 `Forge.App.Tests` Verification classes (40/40) — **50/50 passed** (Verification + Approval combined **67/67 passed**).
  - Benchmark (`Forge.Bench.exe verification`, exclusive CPU):
    - `verification.enumerate` (n=25, `files=157`): p50 **1.743 → 1.152 ms (-33.9%)**, p95 **2.331 → 1.350 ms (-42.1%)**, alloc **136,528 → 92,688 B/op (-32.1%)**.
    - `verification.fingerprint` (n=15, `files=157 sha=b3d1c2e25bd5`): p50 **9.587 → 9.549 ms (-0.4%)**, p95 **10.657 → 10.248 ms (-3.8%)**, alloc **215,320 → 132,184 B/op (-38.6%)**.
    - `verification.static-audit` (n=15, `bindings=40 cov=20/20 diag=0 cls=875`): p50 **18.593 → 12.166 ms (-34.6%)**, p95 **21.663 → 16.292 ms (-24.8%)**, alloc **3,310,812 → 1,719,752 B/op (-48.1% / -1.59 MB)**.

## Batch 7 — `ITEM-06` (`Forge.App` Cleanup) & `ITEM-10` (`Forge.WorkerHost` Refactor)

### ITEM-06 — `Forge.App` (`Agents/PluginToolCatalog.cs`)
- **Commit**: `a68a25cb` (`cleanup(Forge.App): reuse Forge.RunCodeHost.TextBounds.Truncate in PluginToolCatalog`)
- **Scope**: `src/Forge.App/Agents/PluginToolCatalog.cs` (`2+, 20-`, net **-18 lines**)
- **Changes**:
  - Verified all 3 `Truncate(string text, int maxBytes, string what)` implementations across `Forge.RunCodeHost/TextBounds.cs`, `Forge.ScriptRuntime/ScriptOutput.cs`, and `Forge.App/Agents/PluginToolCatalog.cs` have identical semantics.
  - Preserved `Forge.ScriptRuntime.TextBounds` (public API, avoiding coupling `Forge.ScriptRuntime` to `Forge.RunCodeHost` since `Forge.Abstractions` is excluded).
  - Removed the private duplicate `Truncate` helper in `PluginToolCatalog.cs` and routed both call sites to `Forge.RunCodeHost.TextBounds.Truncate`.

### ITEM-10 — `Forge.WorkerHost` (`WorkerSupervisorSupport.cs`, `PluginWorkerSupervisor.cs`, `ScriptWorkerSupervisor.cs`)
- **Commit**: `2bff8ac9` (`refactor(Forge.WorkerHost): extract shared HostToolRelay, CompileWorkerSlot and WorkerDisposal`)
- **Scope**: `src/Forge.WorkerHost/WorkerSupervisorSupport.cs` (new, 261 lines), `src/Forge.WorkerHost/PluginWorkerSupervisor.cs` (`-210/+34`), `src/Forge.WorkerHost/ScriptWorkerSupervisor.cs` (`-227/+32`) — total `327+, 371-`, net **-44 lines** while eliminating 3 duplicated concurrency/lifecycle implementations.
- **Changes**:
  - Extracted `HostToolRelay` (run-scoped `ConcurrentDictionary` registration, `OperationHostToolCall` validation/deserialization, error handling, and response framing) used by both supervisors.
  - Extracted `CompileWorkerSlot : IAsyncDisposable` (serialized lazy start, reuse, failure drop, idle eviction, remaining-time query, and synchronized gate disposal) used by both supervisors.
  - Extracted `WorkerDisposal.SafeDisposeAsync` to replace 4 duplicated idle-disposal try/catch blocks.
  - Removed unused private `hostToolCall` parameter from `PluginWorkerSupervisor.ExecuteToolCoreAsync` and `ExecuteCommandCoreAsync`.
- **Verification (Batch 7)**:
  - Release build (`Forge.App.Tests`, covering `Forge.WorkerHost`, `Forge.RunCodeHost`, `Forge.App` with `TreatWarningsAsErrors=true`, `AnalysisMode=Recommended`): **0 warnings, 0 errors**.
  - In-process tests (`RunCodeApiWhitelistTests`, `RunCodeSurfaceTests`, `WorkerProtocolContractTests`): **14/14 passed**; `WorkerHostTests` non-spawn tests: **4/4 passed**.
  - Environment note: All out-of-process tests spawning `forge-clrworker.exe` (`WorkerHostTests` spawn cases, `PluginRuntimeTests`, `PluginRuntimeLifecycleTests`, `RunCodeEndToEndTests`, and 1 spawn case in `PluginToolCatalogTests`) failed uniformly with `forge-clrworker: UnauthorizedAccessException: Access to the path is denied.` (including `WorkerHandle_starts_a_script_worker_handshakes_executes_and_reaps_it_on_dispose`, which bypasses both supervisors) due to the Windows command sandbox restricting named-pipe IPC (`\\.\pipe\...`). Recommended to run those out-of-process tests once in an unsandboxed local terminal.

## Batch 8 — `ITEM-12` (`Forge.App` L3 Hot Paths)

### ITEM-12 — `Forge.App` (`TerminalSearch.cs`, `ScriptReport.cs`, `ChangedFileTree.cs`)
- **Commit**: `6f1d4363` (`perf(Forge.App): cut allocations in TerminalSearch, ScriptReport and ChangedFileTree`)
- **Scope**: `src/Forge.App/Terminal/TerminalSearch.cs`, `src/Forge.App/ViewModels/ScriptReport.cs`, `src/Forge.App/ViewModels/ChangedFileTree.cs`
- **Changes**:
  - `TerminalSearch.SnapshotLine`: eliminated per-line `new StringBuilder(cells.Length)` allocation on the simple-line fast path using `stackalloc char[length]` (≤256 cols) / `ArrayPool<char>.Shared` (>256 cols); `TerminalSearch.Find`: added direct array / `CollectionsMarshal.AsSpan` fast paths and `ReadOnlySpan<char>.IndexOf` scanning.
  - `ScriptReport.Parse`: replaced full-text `Replace("\r\n", "\n")` + `Split('\n')` + `string.Join('\n', ...)` with SIMD `IndexOf(FactStart)` + tail-only `LineSlice` scanning (`stackalloc LineSlice[64]` / `ArrayPool`), single-char SIMD `IndexOf('\r')` body normalization check, and zero-split `ReadOnlySpan<char>` parsing in `CallsHeader` and `Call` (reusing literal outcome strings).
  - `ChangedFileTree`: made `Trie.Folders` and `Trie.Files` lazy to eliminate empty `Dictionary` allocations on leaf folders, cached small signed count strings (`+0..+63`, `−0..−63`) with `< 1000` fast path in `SetAggregate`, and pruned `picked` in place via `RemoveWhere` instead of allocating a second `HashSet`.
- **Verification**:
  - Release build (`Forge.App`, `Forge.App.Tests`, `Forge.Bench`): **0 warnings, 0 errors**.
  - Unit tests (`ScriptReportTests`, `ChangedFilePickTests`, `ChangedFileTreeRowTests`, `ChangedRowMenuTests`, `ChangedRowViewedTests`, `TerminalScrollbackBudgetTests`, `TerminalScrollbackResizeTests`): **24/24 passed**.
  - Benchmark (`Forge.Bench.exe`, exclusive CPU):
    - `terminal.search` (n=10, 5000 lines × 100 cols): p50 **1.874 → 1.591 ms (-15.1%)**, alloc **2,731,424 → 1,371,424 B/op (-49.8% / -1.36 MB/op)**, peak dMB **15.9 → 10.0 MB (-37.1%)**, GC **2/1/1 → 1/1/1**.
    - `script.report` (n=100, 10× plain + 10× markers): p95 **0.102 → 0.091 ms (-10.8%)**, alloc **295,376 → 176,176 B/op (-40.4% / -119.2 KB/op)**.
    - `sidebar.changed-tree` (n=50, 400 changed files): alloc **335,696 → 270,320 B/op (-19.5% / -65.4 KB/op)**, GC **1/1/0 → 1/0/0 (zero Gen1)**.
