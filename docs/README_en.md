<div align="center">

# FlyDisk

### Give your HDD a two-level memory + SSD cache

**No new drive. No reinstall. Your drive letters stay exactly where they are.**

[![Release](https://img.shields.io/github/v/release/XuanJade/HDD-Supercharger?include_prereleases&label=release&style=for-the-badge)](https://github.com/XuanJade/HDD-Supercharger/releases)
[![License](https://img.shields.io/badge/license-GPL--3.0--or--later-blue?style=for-the-badge)](../LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D4?style=for-the-badge)](https://github.com/XuanJade/HDD-Supercharger/releases)

[简体中文](../README.md) | **English** · [5-minute tutorial (Chinese)](教程_5分钟上手.md) · [Interactive demo](<../原理演示.html>)

</div>

> [!WARNING]
> This is **Beta** software. It takes over a whole physical disk at the block level and includes write-back caching. **Back up important data first** and do not use it as the only copy of anything valuable. See [Before you start](#before-you-start).

---

## At a glance

The same PC and the same HDD, CrystalDiskMark 9.0.3 x64, 128 MiB test file, before and after:

| Before (HDD directly) | After (FlyDisk) |
| :---: | :---: |
| ![Before](res/HDD-normal.png) | ![After](res/HDD-accelerated.png) |
| 4K random read 0.73 MB/s · write 2.42 MB/s | 4K random read 63.17 MB/s · write 45.93 MB/s |

| CrystalDiskMark | Before (MB/s) | After (MB/s) | Change |
| :--- | ---: | ---: | ---: |
| SEQ1M Q8T1 read | 149.10 | **700.81** | 4.7× |
| SEQ1M Q8T1 write | 141.30 | **401.90** | 2.8× |
| SEQ1M Q1T1 read | 143.81 | **664.68** | 4.6× |
| SEQ1M Q1T1 write | 140.35 | 119.04 | 0.85× (slightly slower) |
| RND4K Q32T1 read | 2.40 | **260.73** | **108.6×** |
| RND4K Q32T1 write | 2.39 | **115.24** | **48.2×** |
| RND4K Q1T1 read | 0.73 | **63.17** | **86.5×** |
| RND4K Q1T1 write | 2.42 | **45.93** | **19.0×** |

> These are **cache-hit microbenchmark** numbers. A 128 MiB test file is small enough for the Windows file cache and FlyDisk's L1/L2 cache to dominate reads. Real-world gains depend on your working set, cache size and hit rate. Sequential writes cannot exceed the raw HDD bandwidth — the small drop above is the honest example. These are measurements from this project, not a promise for every machine.

---

## What it is

**FlyDisk** is a **block-level cache accelerator for hard disk drives on Windows**. It takes over an entire HDD and places a cache made of **system memory (L1)** and **another drive (L2, SSD recommended)** in front of it, keeping frequently accessed hot data on the faster tier and easing the HDD's classic weaknesses: slow seeks and slow random I/O.

The takeover is **block-level and whole-disk**:

1. After you click "Start acceleration", the target disk is set **offline** and opened **exclusively**.
2. FlyDisk re-exposes it to Windows through its own local iSCSI target, listening **only on `127.0.0.1`**.
3. Windows mounts the existing NTFS volume(s) as usual and **the original drive letters come back**.
4. All reads and writes to that disk pass through the cache layer before reaching the original HDD.

To games and Windows itself it remains a normal local disk enumerated by `disk.sys`. That is why FlyDisk does not use a WinFsp file-system layer: game launchers must not mistake the accelerated disk for "not a real local volume".

---

## Features

- **L1 memory cache (off by default, can be enabled)** — unmanaged memory pool with LRU eviction; when enabled, the default hard cap is 25% of physical RAM (minimum 256 MiB, adjustable via `L1MaxBytes` in `config.json`). By default FlyDisk uses only the L2 read cache plus the RAM write-back buffer/journal; existing configs are migrated to SchemaVersion 4 with L1/preheat turned off and a one-time notice.
- **L2 SSD cache** — stored on another drive, **survives reboots**; v5 checkpoint + append-only metadata log allow incremental crash replay (still gated by offline/SMART write-counter trust; otherwise verify/clear/abort), never blindly trusting old cache.
- **Three write modes per disk** — Safe (write-through), Speed (RAM write-back with 2-second coalescing window), and Speed · Power-loss protection (write-ahead journal on L2). See [Which mode to choose](#which-mode-to-choose).
- **Parallel iSCSI path** — multiple read workers, strictly ordered writes and FLUSH, and a lock-free fast path for pure L1 hits.
- **Startup preheat (off by default)** — when L1 and preheat are manually enabled, Speed mode reads hot L2 blocks back into L1 about 10 s after start at roughly 100 MB/s.
- **Safety valves** — stop safety gate, dual-write guard, write-back journal, fail-closed L2 ledger checks, dirty-ledger marking on force stop, and a shutdown flush fallback. Beta software is not bug-free, but the design prefers "refuse when unsure" over silent corruption.
- **Modern desktop UI** — AntdUI, light/dark themes, Chinese/English UI; disk temperature / SMART cards, quick benchmark, detailed report, re-online page, per-disk mode manager, L2 manager, open-handle scan, and optional auto-start on sign-in (starts the app only, not acceleration).

---

## Which mode to choose

Each accelerated disk has its own setting, applied on the **next** start:

| Mode | Write policy | Power-loss / kill risk | Needs L2 | Good for |
| :--- | :--- | :--- | :---: | :--- |
| **Safe** (default) | Write-through; source disk is committed first | Lowest | No | Everyday and important data |
| **Speed** | Acknowledged to RAM first, coalesced to disk after the default 2 s window | Writes acknowledged within the window may be lost | No | Games, caches, re-downloadable data |
| **Speed · Power-loss protection** | Appended to the L2 `wb.journal` and `fsync`ed before acknowledgment | Journal replay after a crash | **Yes** | Speed plus protection for acknowledged writes |

- Speed and Speed · Protection use more aggressive read-side policies (L1 watermarks 85% / 95%, L2 conservative threshold 95%, sequential-stream sampling).
- Using Speed without L2 or without protection requires a red-text confirmation before start. Please read it.
- The write-back window defaults to 2000 ms and is adjustable from 500 to 10000 ms in the mode manager.
- At the next start any non-empty write-back journal triggers a **mandatory** warning with three choices: replay, ignore (with a second confirmation), or abort.

---

## How it works (one minute)

```text
   Games / apps / Explorer
              │  ordinary reads & writes, drive letters unchanged
              ▼
   Windows storage stack (sees a normal local disk)
              │  local iSCSI, 127.0.0.1 only
              ▼
        FlyDisk cache layer
        ├─ L1: RAM cache (fastest, lost on power-off)
        ├─ L2: SSD cache (survives reboots, needs trust proof)
        ├─ write-back buffer / journal (Speed modes)
        └─ parallel read path (ordered writes and FLUSH)
              │  read-miss / write-back
              ▼
   Original HDD (offline + exclusive; no second writer)
```

- **Reads**: L1 → L2 → source disk. Only full blocks read from the source enter the cache; sequential streams are sampled so one huge copy does not flush all hot data.
- **Safe writes**: written through to the source disk; full-block overwrites refresh cached copies, and partial writes do not evict the whole cached block.
- **Speed writes**: coalesced in the write-back buffer and acknowledged early; reads check the buffer first; FLUSH/FUA drain synchronously.
- **Protected writes**: persisted to `wb.journal` before acknowledgment and replayed after a crash.

Open [原理演示.html](../原理演示.html) for the interactive explanation (Chinese), or jump to the [5-minute tutorial](教程_5分钟上手.md).

---

## Quick start

> Requirements: Windows 10/11 x64, administrator rights, and an HDD that is **not** the system disk, the program disk, or the page-file disk. Try it on data you can afford to lose first.

Two packages are published. They are **functionally identical**; only the .NET 10 runtime packaging differs:

| Package | File | Size | Runtime needed first? | Best for |
| :--- | :--- | :---: | :--- | :--- |
| **Full (self-contained)** | `FlyDisk-v0.9.0-beta-win-x64.zip` | ~56 MB | **No** — runtime included | Plug and play, easy to share |
| **Lite (framework-dependent)** | `FlyDisk-v0.9.0-beta-win-x64-lite.zip` | ~4 MB | **Yes** — .NET 10 Desktop Runtime (x64) | Already installed / happy to install it |

For the lite package, install the runtime from Microsoft's official page: [dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0) (choose **.NET Desktop Runtime 10.0.x → Windows x64**). The full package needs no extra install.

1. Open [Releases](https://github.com/XuanJade/HDD-Supercharger/releases) and download the package you chose above.
2. Extract it anywhere and run `FlyDisk.exe` **as administrator**.
3. Click **Start acceleration**, select the HDD and confirm the occupancy/risk prompts.
4. Optionally add an **L2 cache** on an SSD; L1 works without it.
5. When the button reads **Stop acceleration**, open This PC and confirm the original drive letters are back.
6. To stop, click **Stop acceleration**. If files on the disk are still open, FlyDisk refuses to stop and lists the holders; close them, or force stop (which discards unflushed writes and marks the ledger dirty).
7. Disks using L2 stay offline after stopping **by design**; use the **Re-online disks** page, or enable auto-reonline after stop.

The Chinese [5-minute tutorial](教程_5分钟上手.md) has the same steps with more detail, FAQ and "do not do this" notes.

---

## Before you start

- **Beta; back up important data.** No guarantee against hardware, file-system, power-loss, BSOD or kill scenarios.
- **Speed mode has a loss window** for acknowledged writes on power loss, BSOD or process kill. Choose Safe or Speed · Protection if that matters.
- **Game anti-cheat**: there is a very small theoretical risk. Verify with a throwaway account for at least a week of intensive play before using it on an account you care about.
- **Administrator rights required** (the exe manifest declares `requireAdministrator`).
- **L2 disk boundary**: with L2 the disk stays offline after stop; manual re-online, another PC, or a dual-boot OS can make the cache stale. Verify L2 before trusting it.
- **Local iSCSI has no authentication yet** (W8.4 not done): any local process could connect to the loopback target. Use only on a trusted single-user machine.
- **Not supported**: system disk, program disk, page-file disk, disks without a stable identity. 4Kn / 520 / 528-byte sectors and SMR drives are not fully validated yet.
- **Sequential writes do not beat the source disk.** Expect gains in random I/O and hot-data access, not higher numbers across the board.
- **Close programs holding files before stopping**; the stop gate locks the clone volumes and refuses busy stops.

---

## Real-world results

Application-level measurements from an early version (machine, version and cache configuration vary; reference only):

| Method | Genshin Impact launch | Teleport |
| :--- | ---: | ---: |
| Before / cold start | ~4 min | ~12 s |
| L2 warm start | ~1 min 58 s | ~10 s |
| L1 warm start | ~1 min 08 s | — |

The microbenchmark and iSCSI path have changed a lot since then. Download the current build and measure your own workload; share results in Issues.

---

## Build from source

Requires the **.NET 10 SDK** on Windows and a reachable NuGet source:

```powershell
# Build
dotnet build FlyDisk\FlyDisk\FlyDisk.csproj -c Release

# Self-contained publish (no .NET runtime needed on the target machine)
dotnet publish FlyDisk\FlyDisk\FlyDisk.csproj -c Release -r win-x64 --self-contained true -o publish
```

The app/engine and the iSCSI fork live in the same repository: `FlyDisk/FlyDisk` and `FlyDisk/FlyDisk.ISCSI` (LGPL-3.0). Developer constraints are in [AGENTS.md](../AGENTS.md).

---

## Documentation

- [5-minute tutorial (Chinese)](教程_5分钟上手.md)
- [Interactive demo (Chinese)](<../原理演示.html>)
- [Release notes v0.9.0-beta](发布说明_v0.9.0-beta.md)
- [Documentation index (Chinese)](README.md)

---

## License and credits

Released under **GNU GPL v3 or later** (GPL-3.0-or-later). See [LICENSE](../LICENSE). Third-party notices and license texts: [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) and `FlyDisk/Licenses/`.

FlyDisk was started by [youke1686](https://github.com/youke1686); the original repository is [youke1686/FlyDisk](https://github.com/youke1686/FlyDisk). [XuanJade/HDD-Supercharger](https://github.com/XuanJade/HDD-Supercharger) is the mirror / release repository.

Copyright (C) 2026 youke1686
