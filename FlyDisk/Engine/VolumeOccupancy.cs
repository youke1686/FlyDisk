// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FlyDisk.Engine.HandleScan;
using FlyDisk.Localization;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 「占用查询」的引擎入口：**盘号 → 该盘各卷的设备路径前缀 → 全系统句柄扫描**。
    ///
    /// 为什么不用盘符 / 挂载点：卷可能没有盘符，甚至没有挂载点；而句柄名里始终是
    /// `\Device\HarddiskVolumeN\…`，按它匹配既完整又与盘符无关。
    /// </summary>
    internal static class VolumeOccupancy
    {
        private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

        /// <summary>一次扫描的完整入口。取消粒度：每 256 个句柄 / 每个进程。</summary>
        public static OccupancyScanResult Scan(int diskNumber, Action<int, int>? onProgress, CancellationToken ct)
        {
            List<VolumePrefix> volumes = GetVolumePrefixes(diskNumber, out string? locateError, out string trace);
            if (volumes.Count == 0)
            {
                // 定位失败时把中间事实一并落盘并显示：枚举到几个卷、每个卷打开/IOCTL/反查的结果。
                // 这句诊断只在定位失败时出现，正常路径看不到。
                LogService.DebugFile($"占用查询：定位磁盘 {diskNumber} 的卷失败。{Environment.NewLine}{trace}");

                return new OccupancyScanResult
                {
                    Error = (locateError ?? Locale.T("occupy.err.noVolume"))
                            + Environment.NewLine + Environment.NewLine + trace,
                };
            }

            var prefixes = new List<string>(volumes.Count);
            var displayRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (VolumePrefix volume in volumes)
            {
                prefixes.Add(volume.DevicePrefix);
                displayRoots[volume.DevicePrefix] = volume.DisplayRoot;
            }

            return HandleInfoRetriever.FindOccupants(prefixes, displayRoots, onProgress, ct);
        }

        /// <summary>一个卷：句柄里出现的前缀 + 给人看的根路径</summary>
        private readonly record struct VolumePrefix(string DevicePrefix, string DisplayRoot);

        /// <summary>
        /// 找出属于 <paramref name="diskNumber"/> 的所有卷，返回 `\Device\HarddiskVolumeN\` 形式的前缀
        /// 以及它对应的可读根路径（`E:\`，没有挂载点时用卷 GUID 路径）。
        /// 定位不到时返回空表，并通过 <paramref name="trace"/> 给出逐卷的中间事实（便于排障）。
        /// </summary>
        private static List<VolumePrefix> GetVolumePrefixes(int diskNumber, out string? error, out string trace)
        {
            error = null;
            var prefixes = new List<VolumePrefix>();
            var notes = new List<string>();
            var volumeName = new StringBuilder(260);

            using SafeFindVolumeHandle find = FindFirstVolumeW(volumeName, volumeName.Capacity);
            if (find.IsInvalid)
            {
                error = Locale.T("occupy.err.enumerateVolumes", Marshal.GetLastWin32Error());
                trace = "FindFirstVolume 失败，错误码 " + Marshal.GetLastWin32Error();
                return prefixes;
            }

            notes.Add($"目标盘号：{diskNumber}");

            do
            {
                string volumePath = volumeName.ToString();
                volumeName.Clear();

                // 1) 这个卷里有没有落在目标盘上的 extent
                bool belongs = VolumeBelongsToDisk(volumePath, diskNumber, notes);
                if (!belongs) continue;

                // 2) \?\Volume{GUID}\ → Volume{GUID} → \Device\HarddiskVolumeN
                string dosName = volumePath.TrimEnd('\\');
                if (dosName.StartsWith(@"\\?\", StringComparison.Ordinal)) dosName = dosName.Substring(4);

                var target = new StringBuilder(260);
                uint rc = QueryDosDeviceW(dosName, target, (uint)target.Capacity);
                if (rc == 0)
                {
                    notes.Add($"  反查设备名失败：{dosName}，错误码 {Marshal.GetLastWin32Error()}");
                    continue;
                }

                string device = target.ToString();
                if (device.Length == 0)
                {
                    notes.Add($"  反查设备名为空：{dosName}");
                    continue;
                }

                notes.Add($"  命中：{volumePath} → {device}");
                prefixes.Add(new VolumePrefix(device.TrimEnd('\\') + "\\", GetDisplayRoot(volumePath)));
            }
            while (FindNextVolumeW(find, volumeName, volumeName.Capacity));

            if (prefixes.Count == 0) error = Locale.T("occupy.err.noVolume");
            if (notes.Count > 60)
            {
                notes.RemoveRange(60, notes.Count - 60);
                notes.Add("…（其余卷省略）");
            }
            trace = string.Join(Environment.NewLine, notes);
            return prefixes;
        }

        /// <summary>
        /// 【关机收尾增强】尽力刷新属于 <paramref name="diskNumber"/> 的所有卷的写缓冲（FlushFileBuffers）。
        ///
        /// 背景：关机路径（<c>TargetService.TryStopForShutdown</c>）会在 Windows 刷 NTFS 卷之前把
        /// iSCSI 克隆盘摘掉，理论上可能丢掉尚未下发的写。这里在摘会话之前尽量把克隆盘上各卷的缓冲刷一遍，
        /// **只是降风险的增强**：任何失败只落诊断日志，不抛、不阻塞关机。
        /// </summary>
        internal static void FlushVolumesForShutdown(int diskNumber)
        {
            try
            {
                List<VolumePrefix> volumes = GetVolumePrefixes(diskNumber, out _, out string trace);
                if (volumes.Count == 0)
                {
                    LogService.DebugFile($"关机刷卷：磁盘 {diskNumber} 没定位到卷，跳过。{trace}");
                    return;
                }

                foreach (VolumePrefix volume in volumes)
                {
                    using SafeFileHandle? handle = OpenVolumeDevice(volume, out string devicePath, out int openError);
                    if (handle == null || handle.IsInvalid)
                    {
                        LogService.DebugFile($"关机刷卷：打开 {devicePath}（磁盘 {diskNumber}）失败（错误码 {openError}），跳过该卷。");
                        continue;
                    }

                    if (FlushFileBuffers(handle))
                    {
                        LogService.DebugFile($"关机刷卷：{devicePath}（磁盘 {diskNumber}）已刷新。");
                    }
                    else
                    {
                        int err = Marshal.GetLastWin32Error();
                        LogService.DebugFile($"关机刷卷：{devicePath}（磁盘 {diskNumber}）刷新失败（错误码 {err}），继续关机。");
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"关机刷卷失败（忽略，继续关机）：{ex.Message}");
            }
        }

        /// <summary>
        /// 【自动安全停止】尽力刷写并卸载属于 <paramref name="diskNumber"/> 的所有卷。
        ///
        /// 先 FlushFileBuffers 把 NTFS 缓冲落下，再 FSCTL_LOCK_VOLUME + FSCTL_DISMOUNT_VOLUME 让文件系统退场
        /// （盘符消失、卷不再可写）。这样即便 iSCSI 会话因仍有程序打开着 F: 上的文件而登不出去，
        /// 强制收尾前也已经把能落的写落盘、把卷干净地摘下来了。
        /// 全程 best-effort：任何失败只落诊断日志，不抛异常（调用方随后仍会走强制收尾）。
        /// </summary>
        internal static void FlushAndDismountVolumesForStop(int diskNumber)
        {
            try
            {
                List<VolumePrefix> volumes = GetVolumePrefixes(diskNumber, out _, out string trace);
                if (volumes.Count == 0)
                {
                    LogService.DebugFile($"自动安全停止：磁盘 {diskNumber} 没定位到卷，跳过刷写/卸载。{trace}");
                    return;
                }

                foreach (VolumePrefix volume in volumes)
                {
                    using SafeFileHandle? handle = OpenVolumeDevice(volume, out string devicePath, out int openError);
                    if (handle == null || handle.IsInvalid)
                    {
                        LogService.DebugFile($"自动安全停止：打开 {devicePath}（磁盘 {diskNumber}）失败（错误码 {openError}），跳过该卷。");
                        continue;
                    }

                    bool flushed = FlushFileBuffers(handle);
                    int flushError = flushed ? 0 : Marshal.GetLastWin32Error();
                    LogService.DebugFile(flushed
                        ? $"自动安全停止：{devicePath}（磁盘 {diskNumber}）写缓冲已刷新。"
                        : $"自动安全停止：{devicePath}（磁盘 {diskNumber}）刷新写缓冲失败（错误码 {flushError}），继续尝试卸载。");

                    bool locked = DeviceIoControlNoBuffers(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    int lockError = locked ? 0 : Marshal.GetLastWin32Error();
                    if (locked)
                    {
                        LogService.DebugFile($"自动安全停止：{devicePath}（磁盘 {diskNumber}）已锁定卷。");
                    }
                    else
                    {
                        LogService.DebugFile($"自动安全停止：{devicePath}（磁盘 {diskNumber}）锁定卷失败（错误码 {lockError}，通常是有程序仍打开着其中的文件）。");
                    }

                    // 即使锁定失败也尝试卸载：卸载成功时卷会干净退场，登出 iSCSI 往往就能成功。
                    bool dismounted = DeviceIoControlNoBuffers(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    int dismountError = dismounted ? 0 : Marshal.GetLastWin32Error();
                    if (dismounted)
                    {
                        LogService.DebugFile($"自动安全停止：{devicePath}（磁盘 {diskNumber}）已卸载卷。");
                    }
                    else
                    {
                        LogService.DebugFile($"自动安全停止：{devicePath}（磁盘 {diskNumber}）卸载卷失败（错误码 {dismountError}）。");
                    }

                    if (locked)
                    {
                        if (!DeviceIoControlNoBuffers(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                        {
                            int unlockError = Marshal.GetLastWin32Error();
                            LogService.DebugFile($"自动安全停止：{devicePath}（磁盘 {diskNumber}）解锁卷失败（错误码 {unlockError}），关闭句柄时系统会处理。");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"自动安全停止：刷写/卸载磁盘 {diskNumber} 的卷失败（继续强制收尾）：{ex.Message}");
            }
        }

        /// <summary>占用者的简短摘要（用于自动安全停止前的诊断日志）</summary>
        internal static string DescribeOccupants(int diskNumber, int timeoutMs)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeoutMs);
                OccupancyScanResult scan = Scan(diskNumber, null, cts.Token);
                if (!string.IsNullOrEmpty(scan.Error)) return "占用扫描失败：" + scan.Error;
                if (scan.Processes.Count == 0) return "未发现占用该盘卷上文件的用户进程";

                var parts = new List<string>();
                scan.Processes.Sort((a, b) => b.HandleCount.CompareTo(a.HandleCount));
                foreach (OccupantInfo p in scan.Processes)
                {
                    if (parts.Count >= 6) break;
                    parts.Add($"{p.Name}(PID {string.Join("/", p.Pids)}，句柄 {p.HandleCount})");
                }
                string suffix = scan.UnreadableHandles > 0 ? $"；另有 {scan.UnreadableHandles} 个句柄无法读取" : string.Empty;
                return string.Join("；", parts) + suffix;
            }
            catch (Exception ex)
            {
                return "占用扫描异常：" + ex.Message;
            }
        }

        /// <summary>
        /// 打开卷的设备对象（带读写权限，供 FlushFileBuffers / FSCTL_LOCK/DISMOUNT 使用）。
        ///
        /// **必须加 `\\?\GLOBALROOT` 前缀**：直接 `CreateFileW(@"\Device\HarddiskVolume3")` 在 Win32 层
        /// 是非法路径（打开必定失败；之前关机刷卷就是这么静默失灵的），`\\.\HarddiskVolume3` 也不等价。
        /// </summary>
        private static SafeFileHandle? OpenVolumeDevice(VolumePrefix volume, out string devicePath, out int error)
        {
            devicePath = @"\\?\GLOBALROOT" + volume.DevicePrefix.TrimEnd('\\');
            error = 0;
            try
            {
                SafeFileHandle handle = CreateFileW(devicePath, GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    return null;
                }
                return handle;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"打开卷设备 {devicePath} 异常：{ex.Message}");
                return null;
            }
        }

        private static bool VolumeBelongsToDisk(string volumePath, int diskNumber, List<string> notes)
        {
            using SafeFileHandle volume = OpenVolume(volumePath, out int openError);
            if (volume.IsInvalid)
            {
                notes.Add($"{volumePath}：打开卷失败，错误码 {openError}");
                return false;
            }

            // 一块盘可能有多个 extent；给 8 个的余量（每个 extent 24 字节）
            var buffer = new byte[8 + 24 * 8];
            if (!DeviceIoControl(volume, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                    IntPtr.Zero, 0, buffer, buffer.Length, out int returned, IntPtr.Zero))
            {
                notes.Add($"{volumePath}：IOCTL 失败，错误码 {Marshal.GetLastWin32Error()}");
                return false;
            }

            if (returned < 8)
            {
                notes.Add($"{volumePath}：IOCTL 返回长度 {returned}，不足 8 字节");
                return false;
            }

            uint count = BitConverter.ToUInt32(buffer, 0);
            var found = new List<uint>();
            for (int i = 0; i < count; i++)
            {
                // DISK_EXTENT 的字段顺序是 **DiskNumber 在最前**，之后才是 StartingOffset / ExtentLength：
                //   ULONG DiskNumber (0) | 4 字节对齐填充 | LARGE_INTEGER StartingOffset (8) | LARGE_INTEGER ExtentLength (16)
                // 每个 extent 占 24 字节。之前误按"偏移/长度/盘号"解析，读到的是 ExtentLength 的低 32 位，永远匹配不上。
                int offset = 8 + i * 24;
                if (offset + 24 > returned) break;
                found.Add(BitConverter.ToUInt32(buffer, offset));
            }

            bool matches = found.Contains((uint)diskNumber);
            notes.Add($"{volumePath}：IOCTL 返回 {returned} 字节，extent 数 {count}，盘号 [{string.Join(",", found)}]"
                      + (matches ? " ← 命中" : string.Empty));
            return matches;
        }

        /// <summary>
        /// 卷 → 给人看的根路径（`E:\`）。没有挂载点时退回卷 GUID 路径 `\\?\Volume{…}\`，
        /// 这样结果里仍然能看出"打开的是哪个卷"。
        /// </summary>
        private static string GetDisplayRoot(string volumePath)
        {
            var buffer = new char[512];
            if (GetVolumePathNamesForVolumeNameW(volumePath, buffer, (uint)buffer.Length, out uint length) && length > 0)
            {
                int end = Array.IndexOf(buffer, '\0');
                if (end > 0) return new string(buffer, 0, end);
            }
            return volumePath;
        }

        /// <summary>
        /// 打开卷句柄（只需要"能发 IOCTL"，所以访问权限给 0）。
        ///
        /// **必须去掉 `FindFirstVolume` 返回名字的尾反斜杠**：在 `\\?\` 前缀下，带尾反斜杠的
        /// `\\?\Volume{GUID}\` 会返回 `ERROR_PATH_NOT_FOUND (3)`，去掉后可正常打开。
        /// </summary>
        private static SafeFileHandle OpenVolume(string volumePath, out int error)
        {
            SafeFileHandle handle = CreateFileW(volumePath.TrimEnd('\\'), 0,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero,
                OPEN_EXISTING, 0, IntPtr.Zero);
            error = Marshal.GetLastWin32Error();
            return handle;
        }

        // ===== 克隆盘盘符兜底 =====

        /// <summary>等 Windows 还原克隆盘盘符的时长（毫秒）与轮询间隔</summary>
        private const int CloneLetterWaitMs = 5000;
        private const int CloneLetterPollMs = 250;

        /// <summary>
        /// 【克隆盘盘符兜底】等 Windows 给克隆盘的数据卷还原盘符；等不到就替它分配一个。
        ///
        /// 背景（实测）：iSCSI 登录 + 克隆盘联机成功，但 Windows 挂载数据库里的盘符映射损坏 / 被别的
        /// 设备（如 U 盘）占用时，卷会以"无盘符"状态挂上——引擎一切正常、iSCSI 也在监听，唯独
        /// 「此电脑」里看不到这块盘。这里在克隆盘就绪后等一小会儿：
        ///   · 数据卷已有盘符 ⇒ 直接返回它（Windows 正常还原）；
        ///   · 等满 <see cref="CloneLetterWaitMs"/> 仍无盘符 ⇒ 按 <paramref name="preferredLetter"/>（上次记忆
        ///     的盘符 / 源盘原盘符）优先，其次从 F: 起找第一个空闲盘符，用 SetVolumeMountPoint 挂上。
        /// 任何一个环节失败都只落诊断日志、不拦启动（尽力而为）。返回实际盘符（如 <c>"F:"</c>），失败返回空串。
        /// </summary>
        internal static string EnsureCloneVolumeDriveLetter(int diskNumber, string preferredLetter)
        {
            try
            {
                long deadline = Environment.TickCount64 + CloneLetterWaitMs;
                List<DiskVolume> volumes;
                while (true)
                {
                    volumes = EnumerateDiskVolumes(diskNumber);
                    DiskVolume? current = PickDataVolume(volumes);
                    if (current != null && current.DriveLetter.Length > 0) return current.DriveLetter;
                    if (Environment.TickCount64 >= deadline) break;
                    Thread.Sleep(CloneLetterPollMs);
                }

                DiskVolume? data = PickDataVolume(volumes);
                if (data == null)
                {
                    LogService.DebugFile($"克隆盘盘符：磁盘 {diskNumber} 没找到数据卷（共 {volumes.Count} 个卷），跳过盘符检查。");
                    return string.Empty;
                }

                string letter = ChooseFreeDriveLetter(preferredLetter);
                if (letter.Length == 0)
                {
                    LogService.DebugFile($"克隆盘盘符：磁盘 {diskNumber} 的卷 {data.VolumePath} 无盘符，且找不到可用盘符未分配。");
                    return string.Empty;
                }

                string root = letter + "\\";
                if (!SetVolumeMountPointW(root, data.VolumePath))
                {
                    int err = Marshal.GetLastWin32Error();
                    LogService.DebugFile(
                        $"克隆盘盘符：磁盘 {diskNumber} 的卷 {data.VolumePath} 无盘符，分配 {letter} 失败（错误码 {err}）。");
                    return string.Empty;
                }

                // 等挂载点生效（一般立刻可见），再确认一次
                for (int i = 0; i < 20; i++)
                {
                    if (string.Equals(GetDisplayRoot(data.VolumePath), root, StringComparison.OrdinalIgnoreCase)) break;
                    Thread.Sleep(100);
                }
                LogService.DebugFile(
                    $"克隆盘盘符：Windows 未给磁盘 {diskNumber} 的克隆卷还原盘符，已自动分配 {letter}" +
                    $"（卷 {data.VolumePath}）。");
                return letter;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"克隆盘盘符：检查/分配磁盘 {diskNumber} 的盘符异常（忽略）：{ex.Message}");
                return string.Empty;
            }
        }

        private sealed record DiskVolume(string VolumePath, string DriveLetter, long TotalBytes);

        /// <summary>枚举属于指定磁盘的全部卷：卷 GUID 路径、盘符（无则空串）、容量</summary>
        private static List<DiskVolume> EnumerateDiskVolumes(int diskNumber)
        {
            var list = new List<DiskVolume>();
            var volumeName = new StringBuilder(260);
            using SafeFindVolumeHandle find = FindFirstVolumeW(volumeName, volumeName.Capacity);
            if (find.IsInvalid) return list;

            do
            {
                string volumePath = volumeName.ToString();
                volumeName.Clear();
                if (!VolumeBelongsToDisk(volumePath, diskNumber, new List<string>())) continue;

                string letter = string.Empty;
                var buffer = new char[512];
                if (GetVolumePathNamesForVolumeNameW(volumePath, buffer, (uint)buffer.Length, out uint length) && length > 0)
                {
                    int start = 0;
                    while (start < buffer.Length)
                    {
                        int end = Array.IndexOf(buffer, '\0', start);
                        if (end < 0) end = buffer.Length;
                        if (end == start) break;
                        string path = new string(buffer, start, end - start);
                        if (path.Length >= 3 && path[1] == ':' && path[2] == '\\' && char.IsLetter(path[0]))
                        {
                            letter = char.ToUpperInvariant(path[0]) + ":";
                            break;
                        }
                        start = end + 1;
                    }
                }

                long totalBytes = 0;
                if (GetDiskFreeSpaceExW(volumePath, out _, out ulong total, out _)) totalBytes = (long)total;
                list.Add(new DiskVolume(volumePath, letter, totalBytes));
            }
            while (FindNextVolumeW(find, volumeName, volumeName.Capacity));

            return list;
        }

        /// <summary>数据卷 = 该磁盘上容量最大的卷（跳过 16MB 的 ESP 之类小分区）</summary>
        private static DiskVolume? PickDataVolume(List<DiskVolume> volumes)
        {
            if (volumes.Count == 0) return null;
            DiskVolume best = volumes[0];
            foreach (DiskVolume v in volumes)
            {
                if (v.TotalBytes > best.TotalBytes) best = v;
            }
            return best;
        }

        /// <summary>
        /// 选一个空闲盘符：优先 <paramref name="preferredLetter"/>（记忆的 / 源盘原盘符），
        /// 否则从 F: 起往后找。判定空闲 = DriveInfo 里没有 且 内核没有同名 DOS 设备。
        /// </summary>
        private static string ChooseFreeDriveLetter(string preferredLetter)
        {
            var used = new HashSet<char>();
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (drive.Name.Length >= 2 && drive.Name[1] == ':' && char.IsLetter(drive.Name[0]))
                    {
                        used.Add(char.ToUpperInvariant(drive.Name[0]));
                    }
                }
            }
            catch { /* 枚举失败就按空集合处理，后面的 DosDevice 检查仍会兜底 */ }

            var candidates = new List<char>();
            if (TryParseDriveLetter(preferredLetter, out char preferred)) candidates.Add(preferred);
            for (char c = 'F'; c <= 'Z'; c++)
            {
                if (!candidates.Contains(c)) candidates.Add(c);
            }

            foreach (char c in candidates)
            {
                if (used.Contains(c)) continue;
                if (DosDeviceExists(c)) continue;
                return c + ":";
            }
            return string.Empty;
        }

        private static bool TryParseDriveLetter(string? text, out char letter)
        {
            letter = '\0';
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim().TrimEnd('\\').TrimEnd(':');
            if (t.Length != 1) return false;
            char c = char.ToUpperInvariant(t[0]);
            if (c < 'A' || c > 'Z') return false;
            letter = c;
            return true;
        }

        private static bool DosDeviceExists(char letter)
        {
            var buffer = new StringBuilder(260);
            return QueryDosDeviceW(letter + ":", buffer, (uint)buffer.Capacity) != 0;
        }

        #region Win32

        private const uint FILE_SHARE_READ = 0x1;
        private const uint FILE_SHARE_WRITE = 0x2;
        private const uint FILE_SHARE_DELETE = 0x4;
        private const uint OPEN_EXISTING = 3;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
        private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;

        private sealed class SafeFindVolumeHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafeFindVolumeHandle() : base(true) { }
            protected override bool ReleaseHandle() => FindVolumeClose(handle);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFindVolumeHandle FindFirstVolumeW(StringBuilder lpszVolumeName, int cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextVolumeW(SafeFindVolumeHandle hFindVolume,
            StringBuilder lpszVolumeName, int cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, int nInBufferSize, byte[] lpOutBuffer, int nOutBufferSize,
            out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, EntryPoint = "DeviceIoControl")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControlNoBuffers(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize,
            out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint QueryDosDeviceW(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathNamesForVolumeNameW(string lpszVolumeName,
            [Out] char[] lpszVolumePathNames, uint cchBufferLength, out uint lpcchReturnLength);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(SafeFileHandle hFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetVolumeMountPointW(string lpszVolumeMountPoint, string lpszVolumeName);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName,
            out ulong lpFreeBytesAvailableToCaller, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

        #endregion
    }
}
