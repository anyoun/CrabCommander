# Directory-listing benchmarks

Reproducible stage-by-stage benchmark suite for large directory listings (`10,000` and `100,000`
entries in a single directory) across filesystem enumeration, `LocalFileProvider`, client/UI
processing, local UDS gRPC, loopback TCP gRPC, and simulated slow-link TCP gRPC.

## Running them

### Standalone CLI (`Release` recommended)

```bash
dotnet run -c Release --project Benchmarks/Benchmarks.csproj -- \
  --counts 10000 --eviction --report docs/benchmark-runs/baseline-pre-opt-10k.json

dotnet run -c Release --project Benchmarks/Benchmarks.csproj -- \
  --counts 100000 --report docs/benchmark-runs/baseline-pre-opt-100k.json

# Or both in one combined report:
dotnet run -c Release --project Benchmarks/Benchmarks.csproj -- \
  --counts 10000,100000 --report docs/benchmark-runs/combined.json
```

### Opt-in xUnit `[BenchmarkFact]` tests

```bash
CRABCOMMANDER_BENCHMARKS=1 \
CRABCOMMANDER_BENCHMARK_REPORT=docs/benchmark-runs/ \
  dotnet test Tests/Tests.csproj -c Release --filter FullyQualifiedName~DirectoryListingBenchmarks

CRABCOMMANDER_BENCHMARKS=1 \
CRABCOMMANDER_BENCHMARK_REPORT=docs/benchmark-runs/remote-10k.json \
  dotnet test Tests/Tests.csproj -c Release --filter FullyQualifiedName~RemoteListingProbeTests
```

Without `CRABCOMMANDER_BENCHMARKS=1`, `[BenchmarkFact]` tests skip with a printed reason so ordinary
`dotnet test` runs stay fast. When `CRABCOMMANDER_BENCHMARK_REPORT` points to an existing directory
or ends with `/` (or `\`), the harness writes `listing-<timestamp>.json` inside it. Raw
`docs/benchmark-runs/*.json` output files are gitignored so new local runs are not committed.

## Corpus & Slow-Link Methodology

- **Exact corpus generation (`DirectoryTreeGenerator`)**: Deterministically generates `10,000` or
  `100,000` sparse files in a flat directory with mixed ASCII, Unicode, and long filenames and fixed
  UTC timestamps (`GeneratedCorpusIsDeterministicAndFlat` and
  `GeneratedCorpusProducesExactCountWithoutCollisionDropoff` guard these invariants).
- **Simulated slow-link proxy (`SimulatedSlowLinkProxy`)**: Unprivileged in-process loopback TCP
  proxy forwarding real mTLS + HTTP/2 + gRPC traffic with token-bucket bandwidth pacing and a
  per-direction propagation delay pipeline:
  - `10 Mbit/s, 40 ms RTT` (`20 ms` one-way): target VPN/bad-Wi-Fi/cellular link.
  - `2 Mbit/s, 100 ms RTT` (`50 ms` one-way): degraded remote link (run for 10k).
  - Records both serialized protobuf `PayloadBytes` and actual forwarded wire bytes
    (`WireBytesClientToServer`, `WireBytesServerToClient`, including TLS + HTTP/2 framing).

## Pre-Optimization Baseline (Release, Debian GNU/Linux 13, 4 cores, .NET 10.0.15)

### 10k corpus (`10,000` files, `35.1 MB` logical, `baseline-pre-opt-10k.json`)

| stage | median | payload | wire S->C | notes |
|---|---:|---:|---:|---|
| a. `EnumerateFileSystemInfos` (raw BCL) | 40.78 ms | - | - | fresh tree, warm page cache |
| b. `LocalFileProvider.GetDirectoryListing` | 53.78 ms | 1,386,632 B | - | enumerate + convert + sort |
| c1. Client/UI `FileViewModel` + `FileColumnSorter.Sort` | 30.35 ms | - | - | synchronous in-memory UI work |
| c2. Client/UI `FuzzyMatcher.Match` filter pass | 5.15 ms | - | - | `"report"` across 10k rows |
| d. local gRPC client over UDS | 117.48 ms | 1,386,632 B | - | default 4 MB channel OK |
| e. loopback TCP gRPC (unthrottled) | 111.60 ms | 1,386,632 B | - | direct mTLS + HTTP/2 |
| f1. simulated slow-link TCP gRPC (10 Mbit/s, 40 ms RTT) | 1,223.74 ms | 1,386,632 B | 1,396,167 B | real proxy over mTLS + HTTP/2 |
| f2. simulated degraded TCP gRPC (2 Mbit/s, 100 ms RTT) | 6,293.02 ms | 1,386,632 B | 1,397,037 B | real proxy over mTLS + HTTP/2 |
| b2. `LocalFileProvider.GetDirectoryListing` (after eviction attempt) | 51.88 ms | 1,386,632 B | - | eviction ratio 1.04x (warm) |

### 100k corpus (`100,000` files, `351.8 MB` logical, `baseline-pre-opt-100k.json`)

| stage | median | payload | wire S->C | vs `~700 ms` reference |
|---|---:|---:|---:|---:|
| Default 4 MB `FileGrpcClient` channel | **FAILED** | 14,062,168 B | - | hits `StatusCode.ResourceExhausted` (4 MB cap) |
| a. `EnumerateFileSystemInfos` (raw BCL) | 357.91 ms | - | - | 0.51x |
| b. `LocalFileProvider.GetDirectoryListing` | 814.74 ms | 14,062,168 B | - | 1.16x |
| c1. Client/UI `FileViewModel` + `FileColumnSorter.Sort` | 453.09 ms | - | - | 0.65x |
| c2. Client/UI `FuzzyMatcher.Match` filter pass | 33.88 ms | - | - | 0.05x |
| d. local gRPC client over UDS (uncapped channel) | 1,137.86 ms | 14,062,168 B | - | 1.63x (2.27x incl. UI = 1,590.95 ms) |
| e. loopback TCP gRPC (unthrottled) | 1,158.62 ms | 14,062,168 B | - | 1.66x |
| f1. simulated slow-link TCP gRPC (10 Mbit/s, 40 ms RTT) | 12,439.28 ms | 14,062,168 B | 14,154,729 B | 17.77x |

### Key Pre-Optimization Findings

1. **Default 100k unary gRPC fails outright**: `100,000` entries serialize to `14.06 MB`, exceeding
   `GrpcChannelOptions`'s default `4 MB` `MaxReceiveMessageSize` (`StatusCode.ResourceExhausted`).
2. **100k local path exceeds the `~700 ms` reference**: Even on an uncapped UDS channel, listing
   takes `1,137.86 ms` (`LocalFileProvider` alone is `814.74 ms`), and adding synchronous UI
   `FileViewModel` construction + sorting (`453.09 ms`) brings total local time to `1,590.95 ms`
   (`2.27x` of `700 ms`).
3. **Wire bloat dominates slow links**: At `10 Mbit/s, 40 ms RTT`, `100k` takes `12.44 s`
   (`14.15 MB` wire bytes) because every entry duplicates `FullPath` (`dir + name`) and responses are
   sent uncompressed.

## Post-Optimization Results (Streaming + Always-On Zstd, Release, Debian GNU/Linux 13, 4 cores, .NET 10.0.15)

Optimizations applied:
1. Raised `ChannelHelper` `MaxReceiveMessageSize` from 4 MB to 64 MB on local and remote channels.
2. Added chunked server-streaming `GetFilesStream` (`1,500` entries/chunk). Client and server are strictly paired releases (no cross-version legacy unary fallback).
3. Elided redundant per-entry `FullPath` on the wire in `FileGrpcServer` (using non-mutating wire DTOs) and reconstructed `FullPath` client-side via OS-aware `FileSystemPath.Combine`.
4. Always-on Zstandard (`zstd`, level 3 via pure-managed `ZstdSharp.Port`) response compression scoped exclusively to directory-listing RPCs (`GetFiles` / `GetFilesStream`), with no `gzip`/`deflate` fallback or toggle and no compression overhead on `GenerateThumbnail`, `ReadFileRange`, or `TransferFiles`.
5. Replaced culture-sensitive `OrderBy(f => f.Name)` with ordinal `List<FileOrDirectory>.Sort` in `LocalFileProvider` (plus shared empty `Directory`, pre-sized list, and Windows `FileSystemEnumerable`), zero-allocation `ReadOnlySpan<char>` / `AlternateLookup` extension lookups in `FileTypes`/`FileTyper`, lazy formatting cache in `FileViewModel`, and single-array `Span.Sort` with value-type comparers in `FileColumnSorter`.

### 10k corpus comparison (`10,000` files, `post-opt-10k.json` vs `baseline-pre-opt-10k.json`)

| stage | baseline median | post-opt median | delta | baseline wire / payload | post-opt wire / payload |
|---|---:|---:|---:|---:|---:|
| Default 4 MB / local UDS channel | OK | OK | - | - | - |
| a. `EnumerateFileSystemInfos` (raw BCL) | 40.78 ms | 36.07 ms | -11.5% | - | - |
| b. `LocalFileProvider.GetDirectoryListing` | 53.78 ms | 48.07 ms | -10.6% | 1,386,632 B | 1,386,632 B (in-memory DTO) |
| c1. Client/UI `FileViewModel` + `FileColumnSorter.Sort` | 30.35 ms | 17.76 ms | **-41.5%** | - | - |
| c2. Client/UI `FuzzyMatcher.Match` filter pass | 5.15 ms | 4.55 ms | -11.7% | - | - |
| d. local gRPC UDS (`zstd` level 3) | 117.48 ms | 111.53 ms | -5.1% | 1,386,632 B | 401,304 B raw / ~103 KB zstd |
| e. loopback TCP gRPC (unthrottled, `zstd`) | 111.60 ms | 99.30 ms | -11.0% | 1,386,632 B | 401,304 B raw / ~103 KB zstd |
| f1. slow-link TCP (10 Mbit/s, 40 ms RTT, `zstd`) | 1,223.74 ms | **208.75 ms** | **-82.9% (5.86x)** | 1,396,167 B S->C | **103,402 B S->C (-92.6%)** |
| f2. degraded TCP (2 Mbit/s, 100 ms RTT, `zstd`) | 6,293.02 ms | **615.37 ms** | **-90.2% (10.23x)** | 1,397,037 B S->C | **103,456 B S->C (-92.6%)** |

### 100k corpus comparison (`100,000` files, `post-opt-100k.json` vs `baseline-pre-opt-100k.json`)

| stage | baseline median | post-opt median | delta | post-opt vs `~700 ms` | wire / payload |
|---|---:|---:|---:|---:|---|
| Default `FileGrpcClient` UDS channel | **FAILED** (`ResourceExhausted`) | **OK** (`100,000` entries) | fixed | - | 64 MB cap + `GetFilesStream` |
| a. `EnumerateFileSystemInfos` (raw BCL) | 357.91 ms | 310.06 ms | -13.4% | 0.44x | - |
| b. `LocalFileProvider.GetDirectoryListing` | 814.74 ms | **514.64 ms** | **-36.8%** | **0.74x** | 14,062,168 B in-memory DTO |
| c1. Client/UI `FileViewModel` + `FileColumnSorter.Sort` | 453.09 ms | **363.09 ms** | **-19.9%** | **0.52x** | - |
| c2. Client/UI `FuzzyMatcher.Match` filter pass | 33.88 ms | 27.85 ms | -17.8% | 0.04x | - |
| d. local gRPC UDS (`zstd` level 3) | 1,137.86 ms (uncapped) | **791.79 ms** | **-30.4%** | **1.13x** (min 719.51 ms) | 4,056,472 B raw (-71.2%) / ~1.03 MB zstd |
| e. loopback TCP gRPC (unthrottled, `zstd`) | 1,158.62 ms | **801.88 ms** | **-30.8%** | **1.15x** | 4,056,472 B raw / ~1.03 MB zstd |
| f1. slow-link TCP (10 Mbit/s, 40 ms RTT, `zstd`) | 12,439.28 ms | **1,494.92 ms** | **-88.0% (8.32x)** | 2.14x | **1,031,995 B S->C (-92.7%)** |

### Fast-Link CPU Overhead & Why `zstd` Is Always Enabled

- **Wire size reduction**: Eliding `FullPath` alone shrinks the 100k protobuf payload from `14,062,168 B` to `4,056,472 B` (**71.2% smaller**). Adding `zstd` (level 3) shrinks total S->C wire bytes (including TLS + HTTP/2 framing) to **`1,031,995 B`** (**92.7% smaller** than the `14,154,729 B` baseline, a **13.7x** reduction — and **25.0% smaller** than `gzip Fastest` at `1,376,671 B`).
- **Pure `zstd` level 3 CPU cost**: On serialized 1,500-entry `GetFilesChunk` buffers (`ZstdCompressionProvider` level 3), pure compress + decompress takes **`7.58 ms` total** (`5.66 ms` compress / `1.92 ms` decompress) on 10k (`401,349 B` -> `102,458 B`) and **`32.67 ms` total** (`25.23 ms` compress @ `153.4 MB/s` + `7.44 ms` decompress @ `519.6 MB/s`) on 100k (`4,056,517 B` -> `1,023,860 B`).
- **Fast local links (4-core and single-core `taskset -c 0` UDS/loopback)**:
  - *4 cores*: On 100k UDS, `zstd` (`813.02 ms` median / `791.79 ms` in `post-opt-100k.json`) sits within ~9% of uncompressed (`746.87 ms`) and still beats the pre-opt baseline (`1,137.86 ms`) by >30%. On 10k UDS (`98.41 ms` vs `92.75 ms`), the difference is ~5.7 ms.
  - *Single-core contention (`taskset -c 0`)*: On 100k UDS pinned to 1 CPU core, `zstd` (**`864.58 ms` median**, `1,109.26 ms` p95) is **7.0% faster** than uncompressed (`929.32 ms` median, `1,530.83 ms` p95) because shrinking mTLS encryption + Unix socket writes by 3 MB outweighs the ~33 ms compression CPU. On 10k UDS pinned to 1 core, `zstd` is `104.22 ms` vs `95.07 ms` (+9.1 ms).
  - Because `zstd` has negligible CPU cost even when client and server share a single core on UDS/loopback and gives massive gains over slow links, listing compression is enabled unconditionally with `zstd` as the sole compression provider while non-listing RPCs (`GenerateThumbnail`, `ReadFileRange`, `TransferFiles`) stay uncompressed.
- **Remote / slow links**: On `10 Mbit/s, 40 ms RTT`, `zstd` cuts 100k transfer time from `12,439.28 ms` baseline (and `3,935.46 ms` uncompressed) to **`1,494.92 ms`** (**8.32x** faster than baseline, **2.63x** faster than uncompressed). On `2 Mbit/s, 100 ms RTT` (`10k`), `zstd` improves median latency from `6,293.02 ms` baseline to **`615.37 ms`** (**10.23x** faster).
- **Comparison vs. `~700 ms` 100k target**: `LocalFileProvider` (`514.64 ms`, `0.74x`) is well under `700 ms`, while local UDS gRPC (`791.79 ms`, `1.13x`) sits above the `~310 ms` raw `EnumerateFileSystemInfos` filesystem floor + per-entry `stat()` (`UnixFileMode`/`Length`/`LastWriteTimeUtc`) + protobuf serialization. Note that in the UI, `PaneViewModel` runs `GetDirectoryListing` + `FileViewModel` construction + `FileColumnSorter.Sort` off the UI thread with immediate cancellation and the ~500ms-delayed progress banner.
