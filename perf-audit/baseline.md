# Forge 黄金基线报告（Phase 0 Baseline）

- **采集时间**：2026-12-21
- **基线 Commit**：`5d7fa26c` (`修复bug`，工作区干净)
- **环境**：`.NET 11.0.101` / Runtime `.NET 11.0.1` / Windows 10.0.26300 / x64 32 逻辑核 / InvariantGlobalization
- **构建命令（本地离线）**：
  ```powershell
  $env:NuGetPackageRoot = 'C:\Users\zfcfl\.nuget\packages\'
  $env:NUGET_PACKAGES = 'C:\Users\zfcfl\.nuget\packages'
  dotnet build Forge.slnx -c Release --no-restore -p:EnableSourceControlManagerQueries=false -m:1 -v minimal
  ```

## 1. 全量 Release 构建与测试基线

| 门禁项 | 状态 | 详情 |
| :--- | :--- | :--- |
| **全量 Release 构建 (`Forge.slnx`)** | **PASS (0 warnings, 0 errors)** | 全部 29 个项目（22 `src/` + 5 `tests/` + 2 `tools/`）构建成功 |
| **`Forge.Verification.UnitTests`** | **PASS** | 1 / 1 通过（0.085s） |
| **`Forge.Verification.E2ETests`** | **PASS** | 5 / 5 通过（0.319s） |
| **`Forge.App.Tests` (SpecSearch 样本验证)** | **PASS** | `SpecSearchTests`: 15 / 15 通过（0.355s）；共 432 个测试文件（98,425 行） |
| **Profiling 工具链** | 未安装全局 `dotnet-trace` / `dotnet-counters` | 仓内自带高精度无依赖 `tools/Forge.Bench`（支持 p50/p95/p99、吞吐、精确堆分配 B/op、GC 0/1/2、峰值工作集与配对基线判定） |

## 2. 核心链路性能与内存基线（`Forge.Bench --quick`，独占 CPU 实测）

### 2.1 `Forge.IO` 文件、遍历、搜索与进程层

| 场景 | n | p50 (ms) | p99 (ms) | 吞吐 | Alloc (B/op) | GC 0/1/2 | 备注 |
| :--- | ---: | ---: | ---: | :--- | ---: | :--- | :--- |
| `read.whole.1KiB` | 20 | 0.090 | 0.586 | 10.9 MB/s | 3,190 | 0/0/0 | process-wide |
| `read.whole.64KiB` | 20 | 0.153 | 1.457 | 408.0 MB/s | 132,203 | 2/2/2 | process-wide |
| `read.whole.1MiB` | 20 | 0.440 | 0.749 | 2.22 GB/s | 2,098,515 | 7/7/7 | process-wide |
| `read.window100lines.1MiB` | 20 | 0.086 | 0.165 | 11.6k/s | 18,291 | 0/0/0 | 8KiB probe |
| `shaping.grep.totalBytes` | 20 | 3.332 | 4.205 | 1.1 MB/s | 124,067 | 0/0/0 | process-wide |
| `write.atomic.1KiB` | 20 | 2.636 | 3.575 | 0.4 MB/s | 5,832 | 0/0/0 | temp+fsync+rename |
| `write.atomic.1MiB` | 20 | 3.132 | 3.602 | 319.3 MB/s | 2,363 | 0/0/0 | temp+fsync+rename |
| `approval.scope.write.1KiB` | 20 | 0.002 | 0.007 | 560.0 MB/s | 352 | 0/0/0 | JSON path + containment |
| `approval.scope.shell` | 20 | 0.004 | 0.006 | 23.3 MB/s | 904 | 0/0/0 | shell arg parse |
| `ledger.read.4KiB` | 100 | 55.712 | 93.614 | 359.0/s | 2,641,995 | 11/8/8 | 20 reads/sample |
| `ledger.read.1MiB` | 40 | 29.828 | 63.681 | 335.3/s | 5,031,851 | 11/4/4 | 10 reads/sample |
| `ledger.write.4KiB` | 40 | 97.905 | 163.827 | 0.8 MB/s | 408,568 | 0/0/0 | 20 writes/sample |
| `copy.tree` (600 files) | 15 | 144.986 | 162.721 | 16.2 MB/s | 486,624 | 0/0/0 | process-wide |
| `walk.plain.10k` | 20 | 4.822 | 12.487 | 2.1M/s | 3,461,184 | 3/1/0 | 10,000 files |
| `walk.gitignore.10k` | 20 | 7.832 | 9.262 | 1.3M/s | 3,464,840 | 4/0/0 | 10,000 files + GitIgnore |
| `grep.literal.hit.10k` | 20 | 1,037.222 | 1,069.031 | 9.6k/s | 5,420,211 | 6/1/1 | 420 matches / 10k files |
| `grep.literal.miss.10k` | 20 | 1,032.793 | 1,101.226 | 9.7k/s | 5,311,603 | 5/0/0 | 0 matches / 10k files |
| `process.short` | 20 | 19.040 | 26.291 | 52.5 ops/s | 91,124 | 0/0/0 | `cmd.exe /d /c echo hi` |

### 2.2 `Forge.Core` 目录、Provider、Usage 与 Compaction 层

| 场景 | n | p50 (ms) | p99 (ms) | 吞吐 | Alloc (B/op) | GC 0/1/2 | 备注 |
| :--- | ---: | ---: | ---: | :--- | ---: | :--- | :--- |
| `catalog.fetch` | 10 | 42.669 | 85.860 | 23.4/s | **8,699,568** | 6/6/1 | 9,600 models, 5,707 KiB upstream |
| `catalog.cache` | 20 | 10.797 | 32.138 | 92.6/s | **2,786,112** | 3/2/0 | 9,600 models, 1,609 KiB cache |
| `provider.request.1MiB` | 40 | 0.199 | 1.658 | 5.0k/s | **1,363,464** | 3/1/0 | 160 msgs × 6,500 chars |
| `provider.request.small` | 40 | 0.013 | 0.033 | 78.1k/s | 18,144 | 0/0/0 | 4 msgs × 200 chars |
| `provider.request.multimodal` | 40 | 0.052 | 0.328 | 19.1k/s | **919,456** | 2/0/0 | 512 KiB base64 image |
| `provider.sse.stream` | 40 | 2.306 | 4.624 | 434.0k/s | **265,296** | 0/0/0 | 1,000 SSE text_delta events |
| `usage.messagejson.plain` | 2000 | 0.002 | 0.006 | 666.7k/s | 992 | 0/0/0 | serialize+parse |
| `usage.recorder.enqueue` | 100k | 0.000 | 0.001 | 5.0M/s | **0** | 0/0/0 | 已达零分配最优 |
| `compaction.ceiling` | 1M | 0.000 | 0.000 | 10.0M/s | **0** | 0/0/0 | 已达零分配最优 |
| `compaction.estimate.history` | 200 | 0.032 | 0.038 | 12.7M/s | 136 | 0/0/0 | 400 msgs × 10k chars |

### 2.3 `Forge.Editor` + `Forge.App` 编辑器预览与 Hover 层

| 场景 | n | p50 (ms) | p99 (ms) | 吞吐 | Alloc (B/op) | GC 0/1/2 | 备注 |
| :--- | ---: | ---: | ---: | :--- | ---: | :--- | :--- |
| `editor.preview-open.cs-4KiB` | 5 | 49.690 | 61.761 | 20.1/s | **8,106,715** | 2/2/1 | load 1.0 / xaml 13.9 / template 15.4 / bridge 7.8 / deferred 12.2 ms |
| `editor.preview-open.cs-64KiB` | 5 | 59.963 | 100.542 | 16.7/s | **9,547,964** | 2/2/0 | load 2.7 / xaml 2.2 / template 9.5 / bridge 6.4 / deferred 13.6 ms |
| `editor.preview-open.txt-64KiB` | 5 | 24.290 | 42.446 | 41.2/s | **5,129,560** | 2/2/1 | 64 KiB txt |
| `editor.preview-open.cs-64KiB-second` | 5 | 59.252 | 62.656 | 16.9/s | **11,415,147** | 3/2/0 | 第二次打开仍分配 11.4 MB |
| `editor.hover-card` | 30 | 0.100 | 0.173 | 10.0k/s | 899 | 0/0/0 | -16.9% vs baseline |
| `editor.hover-open-long` | 30 | 5.094 | 7.560 | 196.3/s | 165,523 | 0/0/0 | Show + Measure + Arrange |

## 3. 基准覆盖缺口
- **`Forge.Workspace`**：目前 `Forge.Bench` **无** `SpecSearch`、`UnifiedDiffParser`、`GitStatusParser` 基准场景，需在优化 `ITEM-01`/`ITEM-02` 前先在 `Forge.Bench` 中补充对应场景锁定数据。
- **`Forge.Mcp` / `Forge.Acp` / `Forge.WorkerHost` / `Forge.Verification`**：暂无专用微基准，可在对应迭代时补充局部基准或以 `Forge.App.Tests` + 分配统计验证。
