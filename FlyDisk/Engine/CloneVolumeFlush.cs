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
using System.Threading;
using System.Threading.Tasks;
using FlyDisk.Localization;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 【W8.0 停止安全门】克隆卷刷写的结果分类。
    ///
    /// 判定为什么必须由"刷写结果 + 静默窗口"两段组成：<see cref="Ok"/> 只说明**这一刻**系统缓存已经写完，
    /// 仍可能有程序紧接着继续写；<see cref="Timeout"/> / <see cref="OpenFailed"/> / <see cref="Busy"/>
    /// 则连"这一刻写完了"都无法确认。两者合起来才够格摘设备。
    /// </summary>
    internal enum CloneVolumeFlushKind
    {
        /// <summary>卷已刷写完成</summary>
        Ok = 0,
        /// <summary>这块盘上没有任何已挂载的卷：没有文件系统缓存可丢，无需刷写</summary>
        NoVolume = 1,
        /// <summary>卷句柄打不开（被独占 / 权限 / 卷状态异常）：**无法确认**写入是否完成</summary>
        OpenFailed = 2,
        /// <summary><c>FlushFileBuffers</c> 返回失败</summary>
        FlushFailed = 3,
        /// <summary>超过等待预算仍未返回：**无法确认**写入是否完成</summary>
        Timeout = 4,
        /// <summary>上一次刷写还没退出（单飞闸），本轮不再叠一个线程</summary>
        Busy = 5,
    }

    /// <summary>一次克隆盘刷写的结果（<see cref="Detail"/> 已本地化，可直接交界面展示）</summary>
    internal sealed class CloneVolumeFlushResult
    {
        public CloneVolumeFlushResult(CloneVolumeFlushKind kind, string detail, long elapsedMs)
        {
            Kind = kind;
            Detail = detail;
            ElapsedMs = elapsedMs;
        }

        public CloneVolumeFlushKind Kind { get; }

        /// <summary>失败原因（已本地化的一句话）；成功时为空串</summary>
        public string Detail { get; }

        /// <summary>本次刷写等掉的毫秒数（超时退出的那一刻也记着，供界面日志说明"停止为什么变慢"）</summary>
        public long ElapsedMs { get; }
    }

    /// <summary>
    /// 【W8.0】把**克隆盘上的卷**刷写一遍：让 NTFS 把还没下发的脏页真正写进盘。
    ///
    /// **为什么非做不可**：2026-12-07 真机事故——测速（CDM）正在往加速盘写的时候点「停止加速」，
    /// 程序按原顺序先登出 iSCSI 会话（= 把设备从设备栈里摘掉），Windows 那边还压着一批脏页，
    /// 于是系统日志报「磁盘 2 被意外移除」+「F:\$Mft 延迟写入失败」，卷损坏、之后测速只剩 3 MB/s。
    /// 原判据 <c>CachedPhysicalDisk.IsIdle</c> 数的只是**我们 SCSI 层的在途命令**，对 Windows
    /// 文件系统缓存里的脏页完全无感——所以必须用 <c>FlushFileBuffers</c> 打卷句柄（见
    /// https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-flushfilebuffers ：
    /// 对卷句柄调用即刷该卷的所有打开文件，需管理员 + <c>GENERIC_WRITE</c>；PowerShell 的
    /// <c>Write-VolumeCache</c> 就是它）。
    ///
    /// **刷写之后还要"静默窗口"**：刷写只代表某一刻已经写完，程序下一秒还能继续写。窗口判定在
    /// <see cref="CloneVolumeStopGate"/> 里，本类只负责把"这一刻写完 / 写不完"如实报出来。
    ///
    /// **超时只放弃等待，不杀线程**：<c>FlushFileBuffers</c> 没有取消机制。等不到就让那个线程继续跑
    /// （它自己释放句柄、刷完后数据反而更安全），调用方按"无法确认"拒绝停止。单飞闸保证不会为了
    /// 重试再叠一个线程；上一个还没退出时一律返回 <see cref="CloneVolumeFlushKind.Busy"/>。
    ///
    /// **只刷克隆盘，绝不刷源盘**：源盘此刻已被整盘脱机 + 独占，没有卷可以刷。
    /// </summary>
    internal static class CloneVolumeFlush
    {
        /// <summary>单飞闸：0 = 空闲，1 = 有一轮刷写（可能已被超时放弃，但线程仍在跑）</summary>
        private static int _inFlight;

        /// <summary>
        /// 刷写 <paramref name="diskNumber"/> 这块盘上的**所有卷**；最多等 <paramref name="timeoutMs"/> 毫秒。
        /// 不抛异常：所有失败都折成 <see cref="CloneVolumeFlushResult"/> 的分类。
        /// </summary>
        /// <param name="waitForThreadExit">
        /// W8.2-4（B-1）：为 true 时超时后继续等刷写线程真正退出再返回（关机路径不得与仍在
        /// 持卷句柄的刷写线程并发拆 target）。返回值仍按超时分类（保守落脏账本）。
        /// </param>
        public static CloneVolumeFlushResult FlushDisk(int diskNumber, int timeoutMs, bool waitForThreadExit = false)
        {
            if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            {
                LogService.DebugFile($"停止前刷写：磁盘 {diskNumber} 的上一次刷写还没退出，本轮直接按「无法确认」处理");
                return new CloneVolumeFlushResult(CloneVolumeFlushKind.Busy,
                    Locale.T("stop.fail.flushBusy"), 0);
            }

            long begin = Environment.TickCount64;
            var holder = new ResultHolder();

            // 用 LongRunning 单独开一条线程：刷写可能要几秒，而调用方正**阻塞**在下面的 Wait 上，
            // 丢进共享线程池容易和其他阻塞等待互相拖住（线程池注入有节流）。
            Task task = Task.Factory.StartNew(() =>
            {
                try
                {
                    holder.Value = FlushDiskCore(diskNumber);
                }
                catch (Exception ex)
                {
                    holder.Value = new CloneVolumeFlushResult(CloneVolumeFlushKind.FlushFailed,
                        Locale.T("stop.fail.volumeFlushException", ex.Message), Environment.TickCount64 - begin);
                }
                finally
                {
                    // 只有**线程真的结束**才放开单飞闸：超时被放弃的那一轮仍可能握着卷句柄在刷。
                    Interlocked.Exchange(ref _inFlight, 0);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            bool finished;
            try
            {
                finished = task.Wait(timeoutMs);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"停止前刷写：磁盘 {diskNumber} 等待刷写任务时异常：{ex.Message}");
                finished = false;
            }

            if (!finished)
            {
                long waited = Environment.TickCount64 - begin;
                if (waitForThreadExit)
                {
                    LogService.DebugFile($"关机刷写：磁盘 {diskNumber} 超过 {timeoutMs} 毫秒仍未返回，" +
                                         "等待刷写线程真正退出后再拆 target");
                    try { task.Wait(); }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"关机刷写：等待刷写线程退出时异常：{ex.Message}");
                    }
                    long total = Environment.TickCount64 - begin;
                    LogService.DebugFile($"关机刷写：磁盘 {diskNumber} 刷写线程已退出（共等待 {total} 毫秒）；" +
                                         "仍按超时处理并落脏账本");
                    return new CloneVolumeFlushResult(CloneVolumeFlushKind.Timeout,
                        Locale.T("stop.fail.volumeFlushTimeout", timeoutMs / 1000.0), total);
                }
                LogService.DebugFile($"停止前刷写：磁盘 {diskNumber} 超过 {timeoutMs} 毫秒仍未返回，按超时处理" +
                                     "（刷写线程继续跑，结束后自行释放句柄）");
                return new CloneVolumeFlushResult(CloneVolumeFlushKind.Timeout,
                    Locale.T("stop.fail.volumeFlushTimeout", timeoutMs / 1000.0), waited);
            }

            return holder.Value ?? new CloneVolumeFlushResult(CloneVolumeFlushKind.FlushFailed,
                Locale.T("stop.fail.volumeFlushException", "no result"), Environment.TickCount64 - begin);
        }

        /// <summary>刷写的实际动作：列卷 → 逐卷打开 → <c>FlushFileBuffers</c>。跑在独立线程上</summary>
        private static CloneVolumeFlushResult FlushDiskCore(int diskNumber)
        {
            long begin = Environment.TickCount64;

            List<VolumeOccupancy.VolumeRef> volumes = VolumeOccupancy.GetVolumePaths(diskNumber,
                out string? locateError, out _);
            if (volumes.Count == 0)
            {
                // 没有卷 = 这块盘上没有任何文件系统在跑（未格式化 / 没挂载）：没有缓存可丢，放行。
                LogService.DebugFile($"停止前刷写：磁盘 {diskNumber} 上没有已挂载的卷，无需刷写" +
                                     (string.IsNullOrEmpty(locateError) ? string.Empty : $"（{locateError}）"));
                return new CloneVolumeFlushResult(CloneVolumeFlushKind.NoVolume, string.Empty,
                    Environment.TickCount64 - begin);
            }

            var flushed = new List<string>(volumes.Count);
            foreach (VolumeOccupancy.VolumeRef volume in volumes)
            {
                using SafeFileHandle handle = OpenVolume(volume.VolumePath, out int openError);
                if (handle.IsInvalid)
                {
                    LogService.DebugFile($"停止前刷写：{volume.DisplayRoot}（{volume.VolumePath}）打开失败，" +
                                         $"错误码 {openError}");
                    return new CloneVolumeFlushResult(CloneVolumeFlushKind.OpenFailed,
                        Locale.T("stop.fail.volumeNoHandle", volume.DisplayRoot, openError),
                        Environment.TickCount64 - begin);
                }

                if (!FlushFileBuffers(handle))
                {
                    int flushError = Marshal.GetLastWin32Error();
                    LogService.DebugFile($"停止前刷写：{volume.DisplayRoot} 刷写失败，错误码 {flushError}");
                    return new CloneVolumeFlushResult(CloneVolumeFlushKind.FlushFailed,
                        Locale.T("stop.fail.volumeFlushFailed", volume.DisplayRoot, flushError),
                        Environment.TickCount64 - begin);
                }

                flushed.Add(volume.DisplayRoot);
            }

            long elapsed = Environment.TickCount64 - begin;
            LogService.DebugFile($"停止前刷写：磁盘 {diskNumber} 的 {flushed.Count} 个卷已刷写完成" +
                                 $"（{elapsed} 毫秒）：{string.Join("、", flushed)}");
            return new CloneVolumeFlushResult(CloneVolumeFlushKind.Ok, string.Empty, elapsed);
        }

        /// <summary>
        /// 打开卷句柄：需要 <c>GENERIC_WRITE</c>（<c>FlushFileBuffers</c> 对只读句柄会失败）。
        /// 共享方式沿用在用的口径（读/写/删全共享），**去掉名字尾部的反斜杠**——
        /// 在 <c>\\?\</c> 前缀下带尾反斜杠会返回错误码 3（见 VolumeOccupancy.OpenVolume 的注释）。
        /// </summary>
        private static SafeFileHandle OpenVolume(string volumePath, out int error)
        {
            SafeFileHandle handle = CreateFileW(volumePath.TrimEnd('\\'),
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            error = Marshal.GetLastWin32Error();
            return handle;
        }

        /// <summary>线程里回填结果的容器（<see cref="Task"/> 没有返回值可用：要支持"超时但线程继续跑"）</summary>
        private sealed class ResultHolder
        {
            public CloneVolumeFlushResult? Value;
        }

        #region Win32 API

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x1;
        private const uint FILE_SHARE_WRITE = 0x2;
        private const uint FILE_SHARE_DELETE = 0x4;
        private const uint OPEN_EXISTING = 3;
        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityParameters, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(SafeFileHandle hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize,
            out int lpBytesReturned, IntPtr lpOverlapped);

        #endregion
    }

    internal enum CloneVolumeLockKind
    {
        Ok = 0,
        NoVolume = 1,
        OpenFailed = 2,
        LockFailed = 3,
    }

    /// <summary>
    /// W8.2-4 候选 K：批量锁定克隆卷（GENERIC_READ|WRITE，共享读写，FSCTL_LOCK_VOLUME）。
    /// 锁成功 ⇒ 卷被 NTFS 刷空并卸载、拒绝新打开；失败不抛异常，由调用方按 VolumeBusy 拒绝停止。
    /// 任何失败路径都会把此前已锁住的卷解锁关句柄。
    /// </summary>
    internal sealed class CloneVolumeLock
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x1;
        private const uint FILE_SHARE_WRITE = 0x2;
        private const uint OPEN_EXISTING = 3;
        private const uint FSCTL_LOCK_VOLUME = 0x00090018;
        private const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityParameters, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize,
            out int lpBytesReturned, IntPtr lpOverlapped);

        // 仅测试注入：null = 真实系统调用
        internal static Func<int, List<(string DisplayRoot, string VolumePath)>>? VolumesHook;
        internal static Func<string, (SafeFileHandle Handle, int Error)>? OpenHook;
        internal static Func<SafeFileHandle, int>? LockHook;
        internal static Func<SafeFileHandle, int>? UnlockHook;

        private readonly List<SafeFileHandle> _handles;
        private bool _closed;

        private CloneVolumeLock(CloneVolumeLockKind kind, string problem, long elapsedMs,
            List<SafeFileHandle> handles)
        {
            Kind = kind;
            Problem = problem;
            ElapsedMs = elapsedMs;
            _handles = handles;
        }

        public CloneVolumeLockKind Kind { get; }
        public string Problem { get; }
        public long ElapsedMs { get; }
        public bool Success => Kind == CloneVolumeLockKind.Ok || Kind == CloneVolumeLockKind.NoVolume;
        public int LockedCount => _handles.Count;

        public static CloneVolumeLock Acquire(IReadOnlyList<int> diskNumbers)
        {
            long begin = Environment.TickCount64;
            var handles = new List<SafeFileHandle>();
            try
            {
                foreach (int diskNumber in diskNumbers)
                {
                    List<(string DisplayRoot, string VolumePath)> volumes;
                    if (VolumesHook != null)
                    {
                        volumes = VolumesHook(diskNumber) ?? new List<(string, string)>();
                    }
                    else
                    {
                        try
                        {
                            List<VolumeOccupancy.VolumeRef> found =
                                VolumeOccupancy.GetVolumePaths(diskNumber, out _, out _);
                            volumes = new List<(string, string)>(found.Count);
                            foreach (VolumeOccupancy.VolumeRef v in found)
                                volumes.Add((v.DisplayRoot, v.VolumePath));
                        }
                        catch (Exception ex)
                        {
                            return new CloneVolumeLock(CloneVolumeLockKind.OpenFailed,
                                Locale.T("stop.fail.volumeLockPrepare", ex.Message),
                                Environment.TickCount64 - begin, handles);
                        }
                    }

                    foreach ((string displayRoot, string volumePath) in volumes)
                    {
                        SafeFileHandle handle;
                        int openError = 0;
                        if (OpenHook != null)
                        {
                            (handle, openError) = OpenHook(volumePath);
                        }
                        else
                        {
                            handle = OpenVolume(volumePath);
                            if (handle.IsInvalid) openError = Marshal.GetLastWin32Error();
                        }

                        if (handle == null || handle.IsInvalid)
                        {
                            if (handle != null)
                            {
                                try { handle.Dispose(); } catch { }
                            }
                            ReleaseHandles(handles);
                            return new CloneVolumeLock(CloneVolumeLockKind.OpenFailed,
                                Locale.T("stop.fail.volumeNoHandle", displayRoot, openError),
                                Environment.TickCount64 - begin, handles);
                        }

                        int lockError = LockHook != null ? LockHook(handle) : LockHandle(handle);
                        if (lockError != 0)
                        {
                            try { handle.Dispose(); } catch { }
                            ReleaseHandles(handles);
                            return new CloneVolumeLock(CloneVolumeLockKind.LockFailed,
                                Locale.T("stop.fail.volumeLockFailed", displayRoot, lockError),
                                Environment.TickCount64 - begin, handles);
                        }
                        handles.Add(handle);
                    }
                }

                if (handles.Count == 0)
                {
                    return new CloneVolumeLock(CloneVolumeLockKind.NoVolume, string.Empty,
                        Environment.TickCount64 - begin, handles);
                }
                return new CloneVolumeLock(CloneVolumeLockKind.Ok, string.Empty,
                    Environment.TickCount64 - begin, handles);
            }
            catch (Exception ex)
            {
                ReleaseHandles(handles);
                return new CloneVolumeLock(CloneVolumeLockKind.OpenFailed,
                    Locale.T("stop.fail.volumeLockPrepare", ex.Message),
                    Environment.TickCount64 - begin, handles);
            }
        }

        public void UnlockAndClose()
        {
            if (_closed) return;
            _closed = true;
            ReleaseHandles(_handles);
            _handles.Clear();
        }

        private static void ReleaseHandles(List<SafeFileHandle> handles)
        {
            for (int i = handles.Count - 1; i >= 0; i--)
            {
                SafeFileHandle handle = handles[i];
                try
                {
                    int error = UnlockHook != null ? UnlockHook(handle) : UnlockHandle(handle);
                    if (error != 0)
                        LogService.DebugFile($"停止前锁卷：解锁卷句柄失败，错误码 {error}");
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"停止前锁卷：解锁卷句柄异常：{ex.Message}");
                }
                finally
                {
                    try { handle.Dispose(); } catch { }
                }
            }
        }

        private static SafeFileHandle OpenVolume(string volumePath)
            => CreateFileW(volumePath.TrimEnd('\\'), GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

        private static int LockHandle(SafeFileHandle handle)
            => DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0,
                out _, IntPtr.Zero) ? 0 : Marshal.GetLastWin32Error();

        private static int UnlockHandle(SafeFileHandle handle)
            => DeviceIoControl(handle, FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0,
                out _, IntPtr.Zero) ? 0 : Marshal.GetLastWin32Error();
    }

    /// <summary>
    /// W8.2-4 候选 K：锁卷后的“克隆盘临时脱机 → 登出 → 解锁”事务状态。
    /// Commit = 登出成功（设备随会话消失），只解锁/关句柄；Rollback/Dispose = 解锁并把已脱机的克隆盘恢复联机。
    /// </summary>
    internal sealed class CloneVolumeStopGuard : IDisposable
    {
        private readonly CloneVolumeLock _volumeLock;
        private readonly List<int> _offlined = new();
        private Func<int, string?>? _restoreOnline;
        private bool _closed;

        public CloneVolumeStopGuard(CloneVolumeLock volumeLock)
        {
            _volumeLock = volumeLock;
        }

        public bool TryOffline(IReadOnlyList<int> diskNumbers,
            Func<int, (bool Ok, string Error)> offline,
            Func<int, string?> restoreOnline,
            out string problem)
        {
            _restoreOnline = restoreOnline;
            _offlined.Clear();
            problem = string.Empty;
            foreach (int diskNumber in diskNumbers)
            {
                bool ok;
                string error;
                try { (ok, error) = offline(diskNumber); }
                catch (Exception ex) { ok = false; error = ex.Message; }
                if (!ok)
                {
                    problem = Locale.T("stop.fail.cloneOfflineFailed", diskNumber, error);
                    string rollbackError = Rollback();
                    if (rollbackError.Length > 0) problem += " " + rollbackError;
                    return false;
                }
                _offlined.Add(diskNumber);
            }
            return true;
        }

        public string Rollback()
        {
            UnlockAndClose();
            var errors = new List<string>();
            if (_restoreOnline != null)
            {
                for (int i = _offlined.Count - 1; i >= 0; i--)
                {
                    int diskNumber = _offlined[i];
                    string? error;
                    try { error = _restoreOnline(diskNumber); }
                    catch (Exception ex) { error = ex.Message; }
                    if (!string.IsNullOrEmpty(error))
                        errors.Add(Locale.T("stop.fail.cloneOnlineRollbackFailed", diskNumber, error));
                }
            }
            _offlined.Clear();
            return errors.Count == 0 ? string.Empty : string.Join(" ", errors);
        }

        public void Commit()
        {
            UnlockAndClose();
            _offlined.Clear();
            _restoreOnline = null;
        }

        public void UnlockAndClose()
        {
            if (_closed) return;
            _closed = true;
            _volumeLock.UnlockAndClose();
        }

        public void Dispose()
        {
            if (_offlined.Count > 0)
            {
                string error = Rollback();
                if (error.Length > 0) LogService.DebugFile($"停止加速：回滚克隆卷时出错：{error}");
            }
            else
            {
                UnlockAndClose();
            }
        }
    }

    /// <summary>
    /// 【W8.0 停止安全门】账本提交判定（W8.2-4 K 后只剩 DecideStoppedLedger；旧 IsQuiet 判定已删除）。
    ///
    /// 单独拎出来是为了能被 <c>_测试\PR1</c> 直接覆盖：真正的刷写只能在真机上验，
    /// 但"什么情况允许摘盘"这条规则本身必须能在没有磁盘的机器上回归。
    /// </summary>
    internal static class CloneVolumeStopGate
    {
        /// <summary>
        /// 本次停止提交什么账本。
        ///
        /// * 没有 L2 ⇒ <see cref="LedgerCommit.None"/>；
        /// * **强制停止一律脏**（W8.0）：强制 = 用户明知可能丢数据仍要立刻摘盘，此时即便某一瞬间
        ///   "看着空闲"，也不能把 L2 标成可信——容器与索引未必自洽，宁可下次启动多校验一次；
        /// * 其余沿用原口径：没等到空闲 / 双写守卫冻结 / 重放过写回日志 ⇒ 脏。
        /// </summary>
        public static LedgerCommit DecideStoppedLedger(bool forceDirtyLedger, bool hasCache, bool idle,
            bool sourceFaulted, bool journalReplayed)
        {
            if (!hasCache) return LedgerCommit.None;
            if (forceDirtyLedger || !idle || sourceFaulted || journalReplayed) return LedgerCommit.Dirty;
            return LedgerCommit.Clean;
        }
    }
}
