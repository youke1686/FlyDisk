<div align="center">

# FlyDisk

### Give your HDD a two-level memory + SSD read cache

**No new drive. No reinstall. Your drive letters stay exactly where they are.**

[![Release](https://img.shields.io/github/v/release/XuanJade/HDD-Supercharger?include_prereleases&label=release&style=for-the-badge)](https://github.com/XuanJade/HDD-Supercharger/releases)
[![License](https://img.shields.io/badge/license-GPL--3.0--or--later-blue?style=for-the-badge)](../LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-0078D4?style=for-the-badge&logo=windows)](https://github.com/XuanJade/HDD-Supercharger/releases)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet)](https://dotnet.microsoft.com/)

[简体中文](../README.md) | **English** · [5-minute tutorial (Chinese)](教程_5分钟上手.md) · [Interactive demo](<../原理演示.html>)

</div>

> [!WARNING]
> This is **Beta** software, currently version **0.2.0-beta**. It takes over a whole physical disk at the block level. **Back up important data first** and do not use it as the only copy of anything valuable. See [Before you start](#before-you-start).

---

## What it is

**FlyDisk** is a **block-level cache accelerator for hard disk drives on Windows**. It takes over an entire HDD and places a **read-only cache** made of **system memory (L1)** and **another drive (L2, SSD recommended)** in front of it, keeping frequently read hot data on the faster tier and easing the HDD's classic weaknesses: slow seeks and slow random reads.

The takeover is **block-level and whole-disk**:

1. After you click "Start acceleration", the target disk is set **offline** and opened **exclusively**. Even if other programs are currently using the disk, you can start acceleration directly without closing them first.
2. FlyDisk re-exposes it to Windows through its own local iSCSI target, listening **only on the loopback address** (default `127.0.0.1:3260`).
3. Windows mounts the existing NTFS volume(s) as usual and **the original drive letters come back**.
4. All reads to that disk go through the L1 / L2 cache; writes go **straight through to the source disk**.

To games and Windows itself it remains a normal local disk enumerated by `disk.sys`. That is why FlyDisk does not use a WinFsp file-system layer: game launchers must not mistake the accelerated disk for "not a real local volume".

---

## Features

- **L1 memory cache (enabled by default)** — unmanaged memory pool with LRU eviction; driven by overall system memory usage (eviction starts at 80% by default, new caching stops at 90%, adjustable in Settings). Slabs are returned to the system when memory is reclaimable.
- **L2 SSD cache (configured per disk)** — use "Settings -> L2 Management" to choose the cache volume, capacity limit and enable state for each disk separately. The container grows on demand by slabs instead of preallocating the whole limit; capacity can be shrunk or grown while keeping the cache; old layouts and old ledger versions are detected and offered for cleanup at startup.
- **Cross-reboot L2 trust checks** — an L2 ledger is trusted only when the disk was offline at start, the previous shutdown was clean, the ledger is self-consistent, and the source disk's SMART write counter has not changed. Otherwise you choose **Verify / Clear / Abort**; old cache is never silently trusted. The hidden `AllowRiskBypass` option can add "Start anyway" for removable / hot-plug disks, but never overrides dirty, stale, corrupt or remote ledgers.
- **Read cache only, write-through** — writes go directly to the source disk; full-block overwrites refresh existing cached copies, while partial head/tail blocks only invalidate the affected block. No write-back buffer is used.
- **Multiple disks at once** — the disk picker supports checking several disks. Each disk gets its own engine, port (configured port + index) and target IQN, and its own L2 configuration. Startup is all-or-nothing: if one disk fails, already-started sessions are stopped and the reasons are reported together.
- **Disk Usage query** — use the menu to see which programs hold files on an online disk at any time. Startup acceleration no longer blocks on an occupancy check before taking disks offline; "Verify L2" still performs the check before verification.
- **Inspector** — the brief page shows accelerated / source read speeds, L1 / L2 hit distribution and L1 / L2 watermarks; the detailed page lists full statistics for every disk and is easy to copy for troubleshooting. Minimizing turns it into a small always-on-top tile.
- **Verify L2** — compares L2 cache blocks against the source disk block by block and repairs mismatches by writing back to the L2 container only; source data is never modified.
- **Re-online a disk** — disks using L2 stay **offline** after stopping by design (the disk stays owned by FlyDisk so the cross-reboot cache can be trusted); disks without L2 are auto-onlined once after a successful stop. You can always give a disk back to Windows through the "Re-online disk" menu.
- **Remote acceleration (experimental)** — after pairing, borrow a physical disk from another machine for acceleration, or lend a local disk to the peer. The entry shows an experimental / unencrypted warning and is disabled by default.
- **Auto / manual iSCSI login** — automatic login and drive-letter restoration are enabled by default; you can disable auto-login in Settings and connect manually through Windows "iSCSI Initiator".
- **UI and languages** — light / dark theme follows the system, Chinese / English switch immediately; closing the main window while acceleration is running minimizes to the notification tray instead of exiting.

---

## How it works (one minute)

```text
   Games / apps / Explorer
              │  ordinary reads & writes, drive letters unchanged
              ▼
   Windows storage stack (sees a normal local disk)
              │  local iSCSI, loopback only (default 127.0.0.1:3260)
              ▼
        FlyDisk cache layer
        ├─ L1: RAM cache (fastest, lost on power-off)
        └─ L2: SSD cache (survives reboots, needs trust checks)
              │  read miss / write-through
              ▼
   Original HDD (offline + exclusive; no second writer)
```

- **Reads**: L1 → L2 → source disk. Only full blocks read from the source enter the cache; L1 hits are completely silent to L2 so the two tiers stay independent.
- **Writes**: written through directly to the source disk (no write-back cache); full-block writes refresh existing cached copies, partial writes only invalidate the affected range.

Open [原理演示.html](../原理演示.html) for the interactive explanation (Chinese), or jump to the [5-minute tutorial](教程_5分钟上手.md).

---

## Quick start

> Requirements: Windows 10/11 x64, administrator rights, and an HDD that is **not** the system disk, the program disk, or the page-file disk, with a stable disk identity (model + serial). Try it on data you can afford to lose first.

Two packages are published. They are **functionally identical**; only the .NET 10 runtime packaging differs:

| Package | File | Runtime needed first? | Best for |
| :--- | :--- | :--- | :--- |
| **Full (self-contained)** | `FlyDisk-v0.2.0-beta-win-x64.zip` | **No** — runtime included | Plug and play, easy to share |
| **Lite (framework-dependent)** | `FlyDisk-v0.2.0-beta-win-x64-lite.zip` | **Yes** — .NET 10 Desktop Runtime (x64) | Already installed / happy to install it |

For the lite package, install the runtime from Microsoft's official page: [dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0) (choose **.NET Desktop Runtime 10.0.x → Windows x64**). The full package needs no extra install.

1. Open [Releases](https://github.com/XuanJade/HDD-Supercharger/releases) and download the package you chose above.
2. Extract it anywhere and run `FlyDisk.exe` **as administrator**.
3. On first launch, read the "Please read before use" notice and click **Agree and continue**.
4. Click **Start acceleration**, select one or more disks in the picker, and confirm the risk prompts.
5. When startup finishes, open This PC and confirm the original drive letters are back; reads to those disks now go through the cache.
6. To use L2, open "Settings -> **L2 Management**" and choose a cache volume and limit for each disk; L1 works without L2.
7. To stop, click **Stop acceleration**. If files on the disk are still open, FlyDisk refuses to stop and lists the holders; close them, or force stop (which abandons in-flight commands and marks the ledger dirty, requiring verification next time).
8. Disks using L2 stay offline after stopping **by design**; use the "**Re-online disk**" menu to give them back. Disks without L2 are auto-onlined once after a successful stop.

The Chinese [5-minute tutorial](教程_5分钟上手.md) has the same steps with more detail, FAQ and "do not do this" notes; the built-in help document is also available from the program.

---

## Before you start

- **Beta; back up important data.** No guarantee against hardware, file-system, power-loss, BSOD or kill scenarios.
- **Writes are write-through**: FlyDisk currently caches reads only and has no write-back cache; write speed depends on the source disk, and sequential writes cannot beat the raw HDD bandwidth.
- **Game anti-cheat**: there is a very small theoretical risk. Verify with a throwaway account for at least a week of intensive play before using it on an account you care about.
- **Administrator rights required** (the exe manifest declares `requireAdministrator`).
- **L2 disk boundary**: with L2 the disk stays offline after stop; manual re-online, another PC, or a dual-boot OS can make the cache stale. Verify L2 before trusting it.
- **Local iSCSI has no authentication yet**: the target listens on loopback only (default `127.0.0.1`, enforced by Settings), but any local process could still connect to it. Use only on a trusted single-user machine.
- **Not supported as targets**: system disk, program disk, page-file disk, read-only disks, and disks without a stable identity. Mechanical / removable media only warn; 4Kn / 520 / 528-byte sectors and SMR drives are not fully validated yet.
- **Disk usage limits**: when a disk is **not being accelerated**, other programs holding files on it do **not** prevent starting acceleration — no need to close them first, and they should keep working normally by design. The **only usage-related limitation** is that while the disk **is accelerated**, you cannot stop acceleration if programs still hold files/folders on it (FlyDisk refuses and lists the holders; close them and retry).

---

## Benchmarks (early version, reference only)

| HDD before acceleration | HDD after acceleration | SSD comparison |
| :---: | :---: | :---: |
| ![HDD before acceleration](res/HDD-normal.png) | ![HDD after acceleration](res/HDD-accelerated.png) | ![SSD](res/SSD.png) |

> The screenshots above are from an early public version. Machine, cache configuration, test file size and the Windows file cache all strongly affect results; they are not a promise for every machine. Real gains depend on your hot working set, cache size and hit rate; full-disk sequential reads/writes cannot exceed the raw HDD bandwidth.

Application-level measurements from an early public version (machine, version and cache configuration vary; reference only):

| Method | Genshin Impact launch | Teleport |
| :--- | ---: | ---: |
| Before / cold start | ~4 min | ~12 s |
| L2 warm start | ~1 min 58 s | ~10 s |
| L1 warm start | ~1 min 08 s | — |

---

## Build from source

Requires the **.NET 10 SDK** on Windows and a reachable NuGet source:

```powershell
# Build
dotnet build FlyDisk\FlyDisk.csproj -c Release

# Self-contained publish (no .NET runtime needed on the target machine)
dotnet publish FlyDisk\FlyDisk.csproj -c Release -r win-x64 --self-contained true -o publish
```

The app/engine and the iSCSI fork live in the same repository: `FlyDisk/` and `FlyDisk.ISCSI/` (LGPL-3.0-or-later). Developer constraints are in [AGENTS.md](../AGENTS.md).

---

## Documentation

- [5-minute tutorial (Chinese)](教程_5分钟上手.md)
- [Interactive demo (Chinese)](<../原理演示.html>)
- [Built-in help document (bilingual)](<../FlyDisk/帮助文档.html>)
- [Documentation index (Chinese)](README.md)
- [Chinese README](../README.md)

---

## License and credits

Released under **GNU GPL v3 or later** (GPL-3.0-or-later). See [LICENSE](../LICENSE). Third-party notices and license texts: [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) and `FlyDisk/Licenses/`.

FlyDisk was started by [youke1686](https://github.com/youke1686); the original repository is [youke1686/FlyDisk](https://github.com/youke1686/FlyDisk). [XuanJade/HDD-Supercharger](https://github.com/XuanJade/HDD-Supercharger) is the mirror / release repository, with packages published in Releases.

Copyright (C) 2026 youke1686
