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
using System.Diagnostics;
using System.IO;
using System.Threading;
using DiskAccessLibrary;
using FlyDisk.Localization;
using FlyDisk.Models;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>W8.2-6（A-4）：停止时写回 drain 的结果（界面/账本/审计依据）。</summary>
    public sealed class DrainResult
    {
        public int FlushedBlocks { get; init; }
        public int DroppedBlocks { get; init; }
        public long DroppedBytes { get; init; }
        public bool GuardFrozen { get; init; }
        public bool Incomplete { get; init; }
        public int RemainingBlocks { get; init; }
        public long RemainingBytes { get; init; }
    }

    /// <summary>
    /// LUN 后端：把"两级缓存 + 写策略（安全写透传 / 极速 RAM 写回）"插在 SCSI 命令与物理盘原始扇区之间。
    /// 只需实现大库 <see cref="Disk"/> 抽象类的 4 个成员（<see cref="ReadSectors"/> / <see cref="WriteSectors"/> /
    /// <see cref="BytesPerSector"/> / <see cref="Size"/>）——PDU 编解码、登录协商、SCSI 命令分发全部由 ISCSI 包负责。
    ///
    /// **读路径**：按块逐块查缓存（L1 → L2）；未命中才回源，回源读到整块就回填。
    /// 极速模式还会在"连续未命中段 ≥32 块且已到请求末尾"时 read-around 多读一段，只填 L1。
    /// 请求可能与块边界不对齐（MBR 那 512 字节就是一个典型），此时缓存照样可用（只拷需要的那一段），
    /// 未命中时读整块、只把请求覆盖的部分拷给上层。
    ///
    /// **写路径**：安全模式直透物理盘原始扇区，然后逐块处置缓存——整块被完整覆盖的块用写数据就地刷新
    /// （W1），残缺的首尾块才作废。极速模式走 <see cref="WriteBackBuffer"/>：写只拼块、立即返回，
    /// 读先查缓冲；后台按窗口合并落盘，FLUSH/FUA 同步落盘，停止时 <see cref="DrainWrites"/> 刷干净。
    /// 与阶段一"写一字节 ⇒ 整份文件缓存失效"相比，这是块设备形态带来的架构红利。
    ///
    /// 线程前提：SCSI 读写由库的 target 工作线程串行执行；写回模式下另有 <see cref="_flusher"/> 后台线程。
    /// 两者都通过 <see cref="_ioLock"/> 串行化，<see cref="_scratch"/> 与缓存/L2 不会并发访问。
    /// </summary>
    public sealed class CachedPhysicalDisk : Disk, IFlushableBlockDevice, IWriteGroupBlockDevice
    {
        private readonly int BlockSize;   // 本次会话的实际块大小（见 Models.BlockGeometry，不再固定 4096）

        /// <summary>
        /// 单条 SCSI READ/WRITE 的字节上限。协商的 MaxTransferLength 只有 32768 扇区（16MB），
        /// 这里给一个很宽的硬上限，只为挡住"异常长度把 int 搞溢出"——超了按越界拒绝，而不是崩线程。
        /// </summary>
        private const int MaxSingleRequestBytes = 256 * 1024 * 1024;

        /// <summary>
        /// 单次**合并回源**的字节上限。
        ///
        /// 逐块回源时，上层一个 64 KB 的读会变成 16 次源读——机械盘上是 16 次寻道，
        /// 远端形态下更是 16 次网络往返（见 后续待办.md 第一节的"回源粒度"）。
        /// 所以把**连续未命中的块合并成一次读**；这个上限同时约束中转缓冲的大小与单次读的延迟。
        /// </summary>
        private const int MaxMergedReadBytes = 1024 * 1024;
        private readonly int MaxMergedBlocks;

        // read-around：本次请求的连续未命中段够长、且已读到请求末尾时，再多读 K 块**只填 L1**。
        // 触发阈值 32 块 = 128 KiB @4K（评审报告 B3 的建议值）；read-around 本身只给极速模式。
        private const int ReadAroundTriggerBlocks = 32;
        private readonly bool _readAround;
        private readonly int _readAroundBlocks;

        private readonly IBlockSource _raw;
        private readonly CacheService _cache;
        private readonly byte[] _scratch;               // 单工作线程串行 ⇒ 可复用
        private readonly byte[] _readBuffer;            // 合并回源的中转缓冲（同上，可复用）

        private long _readCommands;
        private long _readSectors;
        private long _readFullHitCommands;
        private long _writeCommands;
        private long _writeSectors;
        private long _inFlight;
        private volatile bool _closed;
        // 双写守卫：源盘被系统联机 / 发现同签名盘同时在线时，由 TargetService 置上；
        // 之后所有写命令都以 IOException 拒绝（库会翻成 SCSI Medium Error），读继续放行。
        private string? _writeFault;
        private readonly object _lifecycleLock = new();
        private readonly ManualResetEventSlim _idle = new(true);
        // SCSI 读写与预热共用：预热是后台线程，必须在同一把锁内访问 CacheService/L2。
        private readonly object _ioLock = new();

        // ===== RAM 写回（W6-2）=====
        // 只有极速模式（Write=Deferred）才创建；安全模式保持写透传。
        private readonly WriteBackBuffer? _writeBack;
        private readonly int _writeBackWindowMs;
        private readonly ManualResetEventSlim? _flushSignal;
        private readonly Thread? _flusher;
        private volatile bool _flushStop;
        private readonly WriteBackJournal? _journal;
        private readonly object _journalLock = new object();

        // ===== W8.3 组提交（仅极速 + 写回 + 写回日志启用） =====
        [ThreadStatic] private static WriteGroupState? _threadWriteGroup;

        private sealed class GroupStagedWrite
        {
            public List<(long BlockIndex, byte[] Data)> Finals = new();
            public long SectorCount;
        }

        private sealed class WriteGroupState
        {
            public CachedPhysicalDisk Owner = null!;
            public List<GroupStagedWrite> Writes = new();
            /// <summary>组内同一块被多次写时，后一次准备必须看到前一次的结果（与逐条写顺序一致）</summary>
            public Dictionary<long, byte[]> Overlay = new();
            public long PendingBytes;
        }
        private readonly object _spaceLock = new object();
        private readonly object _writeGate = new object();
        private long _journalReservedBytes;
        private int _journalInFlight;
        private bool _journalDisposed;
        private bool _flusherJoined;
        private readonly int _drainTimeoutMs = 60000;
        private string? _writeBackDegradedReason;
        private readonly bool _journalReplayed;
        private readonly int _journalReplayedBlocks;
        private readonly bool _journalDirty;
        private volatile bool _journalFaulted;
        private long _writeBackFlushes;
        private long _writeBackReads;

        // ===== 源盘 I/O 计时（W8.1 P0）=====
        // 只用于回答"执行时间里有多少花在源盘上"；读写主路径本身不受影响。
        private long _sourceReads;
        private long _sourceReadTicks;
        private long _sourceReadBytes;
        private long _sourceWrites;
        private long _sourceWriteTicks;
        private long _sourceWriteBytes;

        // ===== W8.1 P1：读路径三分相 =====
        // _sourceIo <= 0 ⇒ 仍走 W7 那条"整条持锁"的串行读（回滚路径，可逐行对照）。
        // _sourceIo >= 1 ⇒ 读拆成"锁内查缓存 / 锁外回源 / 锁内回填"，源盘并发闸 = 该值。
        private readonly int _sourceIo;
        private readonly SemaphoreSlim _sourceGate;
        private readonly InFlightIoTable _hazards = new();
        private long _parallelReads;
        private long _staleFillSkips;
        private long _fastHits;

        // W8.1 诊断：并行读三相的耗时与回填块数（回答"1 MiB 读的 8 ms 花在哪"）
        private long _phase1Ticks, _phase2Ticks, _phase3Ticks, _fillBlocks;

        /// <summary>快路用的块缓冲：每个 worker 线程一份（SCSI 命令不会在一条线程上嵌套执行）</summary>
        [ThreadStatic] private static byte[]? _threadScratch;

        /// <summary>写源盘前等在途读的上限：超时说明有读卡死在设备里，不能再保证顺序</summary>
        private const int SourceIoWaitMs = 30000;

        /// <summary>单次落盘批量的上限（4 MiB）：连续块合并成一次源写，同时避免长时间占着 IO 锁。</summary>
        private const int MaxFlushBatchBytes = 4 * 1024 * 1024;

        /// <summary>A-2a：背压/等待上限默认 30 秒（小于 SCSI 超时）；可用测试钩子覆盖。</summary>
        internal const int WriteBackTimeoutMs = 30000;
        internal static int WriteBackTimeoutOverrideMs;
        private static int EffectiveWriteBackTimeoutMs
            => WriteBackTimeoutOverrideMs > 0 ? WriteBackTimeoutOverrideMs : WriteBackTimeoutMs;
        private const double JournalHighWaterFraction = 0.80;
        private enum SpaceWaitResult { Retry, Aborted, TimedOut }

        /// <param name="parallelSourceIo">
        /// W8.1：读路径的源盘并发度。**0 = 关闭**（走 W7 的整条持锁串行读，回滚用）；
        /// 大于 0 = 读拆成三相，并允许最多这么多个源盘请求同时在飞。
        /// 调用方必须已经按 <see cref="IBlockSource.MaxConcurrentIo"/> 夹过（缓存层不再替它判断）。
        /// </param>
        public CachedPhysicalDisk(IBlockSource raw, CacheService cache, int blockSize, CachePolicy policy,
            string? journalPath = null, int parallelSourceIo = 0, long journalIdentityHash = 0,
            int journalReplayedBlocks = 0, bool journalDirty = false)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));

            _raw = raw;
            _cache = cache;
            _sourceIo = Math.Max(0, parallelSourceIo);
            _sourceGate = new SemaphoreSlim(Math.Max(1, _sourceIo));
            BlockSize = blockSize;
            _readAround = policy.ReadAround;
            _readAroundBlocks = Math.Max(0, policy.ReadAroundBlocks);
            _journalReplayedBlocks = journalReplayedBlocks;
            _journalReplayed = journalReplayedBlocks > 0;
            _journalDirty = journalDirty;
            _drainTimeoutMs = policy.DrainTimeoutMs > 0 ? policy.DrainTimeoutMs : 60000;
            // 块可以大到 1 MiB：合并上限至少装得下一块，否则这类配置会退化成"永远不合并"
            MaxMergedBlocks = Math.Max(1, MaxMergedReadBytes / BlockSize);
            _scratch = new byte[blockSize];
            _readBuffer = new byte[MaxMergedBlocks * BlockSize];

            // W6-2：极速模式（Write=Deferred）才开写回；安全模式仍是写透传。
            // 写回窗口来自模式条目（默认 2000 ms），到期由后台线程把脏块按 LBA 顺序合并落盘。
            if (policy.Write == WritePolicy.Deferred)
            {
                _writeBack = new WriteBackBuffer(blockSize, ResolveDirtyCap(blockSize));
                _writeBackWindowMs = Math.Clamp(policy.DeferredWindowMs,
                    CachePolicy.MinDeferredWindowMs, CachePolicy.MaxDeferredWindowMs);
                _flushSignal = new ManualResetEventSlim(false);

                // W8.2-1：**重放已移出构造器**，由 TargetService 的显式启动链在 L1/L2 初始化之前完成
                // （见 JournalStartup.Prepare）。这里只在 JournalEnabled 时打开追加流；安全模式不打开。
                // 重放块数由启动链传入，停止时据此强制脏账本。
                if (!string.IsNullOrEmpty(journalPath))
                {
                    _journal = new WriteBackJournal(journalPath, blockSize, raw.SizeBytes,
                        journalIdentityHash, raw.BytesPerSector);
                    LogService.DebugFile($"掉电保护：已启用（{_journal.FilePath}）" +
                        (_journalReplayed ? $"，本次已重放 {journalReplayedBlocks} 块" : ""));
                }

                _flusher = new Thread(FlushLoop)
                {
                    IsBackground = true,
                    Name = "FlyDisk.WriteBack",
                };
                _flusher.Start();
                LogService.DebugFile($"写回：已启用（窗口 {_writeBackWindowMs} ms，脏上限 " +
                                     $"{_writeBack.MaxBytes / 1024 / 1024} MiB，" +
                                     $"掉电保护 {(_journal != null ? "开" : "关")}）");
            }
        }

        /// <summary>写回脏数据上限：min(物理内存 / 8, 2 GiB)，至少 64 块，避免小内存机器上一块都放不下。</summary>
        private static long ResolveDirtyCap(int blockSize)
        {
            const long MaxDirtyBytes = 2L * 1024 * 1024 * 1024;
            long cap = 512L * 1024 * 1024;
            if (SystemMemory.TryRead(out MemoryStatus memory) && memory.TotalPhysicalBytes > 0)
            {
                ulong eighth = memory.TotalPhysicalBytes / 8;
                cap = eighth > (ulong)MaxDirtyBytes ? MaxDirtyBytes : (long)eighth;
            }
            // 下限 64 MiB：单条 SCSI 写最大 16 MiB（MaxTransferLength=32768 扇区），
            // 否则小内存机器上一条大请求就会“容量不够、整条失败”。
            long minimum = Math.Max((long)blockSize * 64, 64L * 1024 * 1024);
            return Math.Max(minimum, Math.Min(cap, MaxDirtyBytes));
        }

        public override int BytesPerSector => _raw.BytesPerSector;

        public override long Size => _raw.SizeBytes;

        #region 统计

        public long ReadCommandsTotal => Interlocked.Read(ref _readCommands);
        public long ReadSectorsTotal => Interlocked.Read(ref _readSectors);

        /// <summary>整条 READ 命令全部命中缓存（一个扇区都没回源）的次数</summary>
        public long ReadFullHitCommandsTotal => Interlocked.Read(ref _readFullHitCommands);

        public long WriteCommandsTotal => Interlocked.Read(ref _writeCommands);
        public long WriteSectorsTotal => Interlocked.Read(ref _writeSectors);

        /// <summary>正在执行中的 SCSI 命令数（0 或 1：命令是串行执行的）</summary>
        public bool IsIdle => Interlocked.Read(ref _inFlight) == 0;

        /// <summary>
        /// 停服序列：之后的命令一律以 <see cref="IOException"/> 拒绝。
        /// **必须是库认识的异常类型**——<c>SCSITarget</c> 的工作线程没有兜底 catch，
        /// 而它只把 <see cref="IOException"/> 与 <see cref="ArgumentOutOfRangeException"/> 翻成 SCSI 错误码；
        /// 别的异常（例如盘句柄已释放时的 ObjectDisposedException）会直接顺着那条线程把进程带走。
        /// 这一步防的是"target 停了但命令还在队列里"的尾巴：那些命令会在盘句柄关闭之后才被执行。
        /// </summary>
        public void Close()
        {
            lock (_lifecycleLock) _closed = true;
            _flushStop = true;
            _flushSignal?.Set();   // 唤醒写回线程退出；剩余脏块由 DrainWrites 同步刷
            PulseSpace();          // 唤醒背压等待者立即失败（不能挂在停止门里）
        }

        /// <summary>
        /// SCSI SYNCHRONIZE CACHE / FUA 的落盘点：把**全部**未落盘的脏块同步写到源盘后才返回。
        /// 这是 Windows 眼里“数据已持久化”的那一刻，写回形态下必须真的落盘。
        /// 写透传形态没有缓冲，为空操作。
        /// </summary>
        public void Flush()
        {
            EnterCommand();
            try
            {
                if (_closed) throw new IOException(Locale.T("engine.disk.stopped"));
                if (_writeBack == null) return;
                // A-2a：开日志时每条已确认写都在确认前 Flush(true) 到日志；FLUSH/FUA 可直接成功。
                if (_journal != null) return;
                if (WritesBlocked)
                    throw new IOException(WriteBlockMessage ?? Locale.T("engine.guard.writeBlocked"));
                WaitForBufferDrain();
            }
            finally
            {
                ExitCommand();
            }
        }

        /// <summary>
        /// A-2a：删除范围刷写分支；接口仍保留，语义与 <see cref="Flush"/> 一致
        /// （有日志直接成功；无日志等后台搬运工排空）。
        /// </summary>
        public void FlushRange(long lba, long sectorCount)
        {
            Flush();
        }

        /// <summary>
        /// 停止 / 关机时的写回收尾：停掉后台线程后同步刷剩余脏块（W8.2-6 A-4 返回结果对象）。
        /// 单轮超时默认 60 s（可配置）/ 连续失败 3 次 ⇒ 返回 Incomplete（保留缓冲与日志，可再次调用继续等待）。
        /// 双写守卫冻结 ⇒ 放弃剩余脏块（GuardFrozen=true，不写回可能已联机的源盘）。
        /// </summary>
        public DrainResult DrainWrites()
        {
            WriteBackBuffer? buffer = _writeBack;
            if (buffer == null) return new DrainResult();
            _flushStop = true;
            _flushSignal?.Set();
            if (!_flusherJoined)
            {
                try { _flusher?.Join(); }
                catch (Exception ex) { LogService.DebugFile($"写回线程退出等待失败（继续同步刷）：{ex.Message}"); }
                _flusherJoined = true;
            }
            PulseSpace();

            // 双写守卫已冻结：源盘可能同时被 Windows 写，继续写回可能损坏数据。
            if (WritesBlocked)
            {
                DropAllPending(buffer, out int droppedNow, out long droppedBytesNow);
                DiscardJournalOnGuardDrop();
                DisposeJournalSafely();
                LogService.DebugFile($"写回 drain：双写守卫已冻结写路径，放弃 {droppedNow} 块未落盘数据（避免双写）");
                return new DrainResult
                {
                    DroppedBlocks = droppedNow,
                    DroppedBytes = droppedBytesNow,
                    GuardFrozen = true,
                };
            }

            int failures = 0;
            int flushed = 0;
            const int MaxConsecutiveFailures = 3;
            var sw = Stopwatch.StartNew();
            while (buffer.Count > 0)
            {
                if (sw.ElapsedMilliseconds >= _drainTimeoutMs || failures >= MaxConsecutiveFailures)
                {
                    int remaining = buffer.Count;
                    long remainingBytes = buffer.Bytes;
                    LogService.DebugFile(
                        $"写回 drain 未完成（剩余 {remaining} 块 / {remainingBytes} 字节；已用 {sw.ElapsedMilliseconds} ms，" +
                        $"限制 {_drainTimeoutMs} ms，连续失败 {failures}）");
                    return new DrainResult
                    {
                        FlushedBlocks = flushed,
                        Incomplete = true,
                        RemainingBlocks = remaining,
                        RemainingBytes = remainingBytes,
                    };
                }

                try
                {
                    List<KeyValuePair<long, byte[]>>? batch;
                    lock (_ioLock)
                    {
                        batch = TakeWriteBackBatchLocked(MaxFlushBatchBytes);
                    }
                    if (batch == null || batch.Count == 0) break;
                    if (!WriteBatchToSource(batch))
                    {
                        DropAllPending(buffer, out int droppedNow, out long droppedBytesNow);
                        DiscardJournalOnGuardDrop();
                        DisposeJournalSafely();
                        LogService.DebugFile($"写回 drain：写路径被冻结，放弃 {droppedNow} 块未落盘数据（避免双写）");
                        return new DrainResult
                        {
                            FlushedBlocks = flushed,
                            DroppedBlocks = droppedNow,
                            DroppedBytes = droppedBytesNow,
                            GuardFrozen = true,
                        };
                    }
                    lock (_ioLock) CommitWrittenBatchLocked(batch);
                    flushed += batch.Count;
                    PulseSpace();
                    TryResetJournalIfIdle("写回 drain");
                    failures = 0;
                }
                catch (Exception ex)
                {
                    if (WritesBlocked)
                    {
                        DropAllPending(buffer, out int droppedNow, out long droppedBytesNow);
                        DiscardJournalOnGuardDrop();
                        DisposeJournalSafely();
                        LogService.DebugFile($"写回 drain：写路径被冻结，放弃 {droppedNow} 块未落盘数据（避免双写）");
                        return new DrainResult
                        {
                            FlushedBlocks = flushed,
                            DroppedBlocks = droppedNow,
                            DroppedBytes = droppedBytesNow,
                            GuardFrozen = true,
                        };
                    }

                    failures++;
                    LogService.DebugFile($"写回 drain 第 {failures} 次失败（仍剩 {buffer.Count} 块）：{ex.Message}");
                    long remainingMs = _drainTimeoutMs - sw.ElapsedMilliseconds;
                    if (remainingMs > 0) Thread.Sleep((int)Math.Min(1000, remainingMs));
                }
            }

            TryResetJournalIfIdle("写回 drain 结束");
            DisposeJournalSafely();
            return new DrainResult { FlushedBlocks = flushed };
        }

        private void DropAllPending(WriteBackBuffer buffer, out int droppedBlocks, out long droppedBytes)
        {
            lock (_ioLock)
            {
                droppedBlocks = buffer.Count;
                droppedBytes = buffer.Bytes;
                buffer.Clear();
            }
            PulseSpace();
        }

        /// <summary>
        /// W8.2-6：用户在 drain 超时提示里选择强制停止时放弃剩余脏块（落脏账本）；
        /// 日志重置以尽量防止下次启动重放被放弃的写。
        /// </summary>
        public DrainResult AbandonPendingWrites(string reason)
        {
            WriteBackBuffer? buffer = _writeBack;
            if (buffer == null) return new DrainResult();
            _flushStop = true;
            _flushSignal?.Set();
            if (!_flusherJoined)
            {
                try { _flusher?.Join(); }
                catch (Exception ex) { LogService.DebugFile($"写回线程退出等待失败（继续放弃）：{ex.Message}"); }
                _flusherJoined = true;
            }
            DropAllPending(buffer, out int dropped, out long bytes);
            DiscardJournalOnGuardDrop();
            DisposeJournalSafely();
            LogService.DebugFile($"写回 drain：{reason}，放弃 {dropped} 块 / {bytes} 字节已确认写（落脏账本）");
            return new DrainResult { DroppedBlocks = dropped, DroppedBytes = bytes };
        }

        /// <summary>后台写回线程：每 <see cref="_writeBackWindowMs"/> 刷一批；失败保留脏块，稍后重试。</summary>
        private void FlushLoop()
        {
            while (!_flushStop)
            {
                try
                {
                    _flushSignal!.Wait(_writeBackWindowMs);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (_flushStop) return;

                // 双写守卫已冻结：绝不向可能同时被 Windows 写的源盘写回。留在 RAM 里，停止时按“放弃”处理。
                if (WritesBlocked) continue;

                // 一次窗口内尽量把积压刷完；每批之间放开 IO 锁 1 ms，让前台 SCSI 读写插队，
                // 避免一次 2 GiB 的积压把读延迟拖到秒级。批与批之间失败则留给下一拍。
                while (!_flushStop)
                {
                    // FlyDisk 增量（W8.1）：**源写放到锁外**。
                    // 之前整批 4 MiB 都在 _ioLock 里写（机械盘上 ~30 ms），期间所有读连"查缓存"
                    // 都进不来——真机实测 4K 随机 QD32 掉到 91 IOPS、排队 10–38 ms。
                    // 现在：锁内取批 → 锁外写源盘（hazard 表保证读写不交错）→ 锁内提交。
                    List<KeyValuePair<long, byte[]>>? batch;
                    try
                    {
                        lock (_ioLock)
                        {
                            if (_closed) return;
                            batch = TakeWriteBackBatchLocked(MaxFlushBatchBytes);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 取批失败（双写守卫冻结 / 缓冲异常）：脏块仍在缓冲里，稍后重试。
                        // **绝不能把异常漏出这条线程**——后台线程未捕获异常会带走整个进程。
                        LogService.DebugFile($"写回线程取批失败（保留脏块，稍后重试）：{ex.Message}");
                        Thread.Sleep(500);
                        break;
                    }
                    if (batch == null || batch.Count == 0) break;

                    try
                    {
                        if (!WriteBatchToSource(batch)) break;
                    }
                    catch (Exception ex)
                    {
                        // 源盘写失败：脏块已经在缓冲里保留，下一拍再试；绝不能在这里丢块。
                        LogService.DebugFile($"写回线程刷盘失败（保留脏块，稍后重试）：{ex.Message}");
                        Thread.Sleep(500);
                        break;
                    }

                    lock (_ioLock)
                    {
                        CommitWrittenBatchLocked(batch);
                    }
                    PulseSpace();
                    TryResetJournalIfIdle("写回提交后");
                    Thread.Sleep(1);
                }
                TryResetJournalIfIdle("写回空闲");
            }
        }

        /// <summary>锁内：从写回缓冲取一批脏块（引用，不复制）</summary>
        private List<KeyValuePair<long, byte[]>>? TakeWriteBackBatchLocked(long maxBytes)
        {
            WriteBackBuffer? buffer = _writeBack;
            if (buffer == null || buffer.Count == 0) return null;
            if (WritesBlocked)
            {
                throw new IOException(WriteBlockMessage ?? Locale.T("engine.guard.writeBlocked"));
            }

            int maxBlocks = Math.Max(1, (int)Math.Min(int.MaxValue, maxBytes / BlockSize));
            List<KeyValuePair<long, byte[]>> batch = buffer.Take(maxBlocks);
            return batch.Count == 0 ? null : batch;
        }

        /// <summary>
        /// **锁外**把一批脏块写进源盘（W8.1）。
        /// 每段连续块：先等在途读离开源盘 → 写 → 登记写区间（让并发读的回填作废）。
        /// 返回 false = 双写守卫已冻结，放弃本批（脏块留在缓冲里，停止时按"放弃"处理）。
        /// </summary>
        private bool WriteBatchToSource(List<KeyValuePair<long, byte[]>> batch)
        {
            if (WritesBlocked) return false;

            int index = 0;
            while (index < batch.Count)
            {
                long runStart = batch[index].Key;
                int runBlocks = 1;
                while (index + runBlocks < batch.Count &&
                       batch[index + runBlocks].Key == runStart + runBlocks &&
                       (long)(runBlocks + 1) * BlockSize <= MaxFlushBatchBytes)
                {
                    runBlocks++;
                }

                long runOffset = runStart * BlockSize;
                long runEndOffset = runOffset + (long)runBlocks * BlockSize;
                int runBytes = runEndOffset <= Size ? runBlocks * BlockSize : (int)(Size - runOffset);
                if (runBytes <= 0)
                {
                    index += runBlocks;
                    continue;
                }

                byte[] run = new byte[runBytes];
                int copied = 0;
                for (int i = 0; i < runBlocks && copied < runBytes; i++)
                {
                    int count = Math.Min(BlockSize, runBytes - copied);
                    Buffer.BlockCopy(batch[index + i].Value, 0, run, copied, count);
                    copied += count;
                }

                // 读写交错保护：写之前等与这段重叠的在途读离开（它们不持 _ioLock，等在锁外是安全的）
                WaitForOverlappingReads(runStart, runStart + runBlocks - 1);
                SourceWrite(runOffset, run, 0, runBytes);
                _hazards.RecordWrite(runStart, runStart + runBlocks - 1);
                Interlocked.Increment(ref _writeBackFlushes);
                index += runBlocks;
            }
            return true;
        }

        /// <summary>
        /// 锁内提交一批已落盘的脏块：从缓冲移除并刷新缓存副本。
        /// **只有"缓冲里还是我刚写下去的那一份"才刷新**——期间同一块若又被新的写替换过，
        /// 旧数据绝不能覆盖缓存（TryRemove 的返回值就是干这个的）。
        /// </summary>
        private void CommitWrittenBatchLocked(List<KeyValuePair<long, byte[]>> batch)
        {
            WriteBackBuffer? buffer = _writeBack;
            if (buffer == null) return;

            foreach ((long blockIndex, byte[] data) in batch)
            {
                if (!buffer.TryRemove(blockIndex, data)) continue;   // 期间被新写替换：留给下一批
                try
                {
                    _cache.UpdateBlock(blockIndex, data, 0);
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"写回落盘后刷新缓存失败（改为作废）：{ex.Message}");
                    try { _cache.InvalidateRange(blockIndex, 1); } catch { /* 缓存故障已记录 */ }
                }
            }

        }

        private void PulseSpace()
        {
            lock (_spaceLock) Monitor.PulseAll(_spaceLock);
        }

        /// <summary>
        /// W8.2-2/5：日志空闲时截断（缓冲空、且没有在途写记录），失败置故障态并拒绝新写。
        /// 需要同时拿 _journalLock 与检查缓冲计数；写路径持有 in-flight 时跳过，避免截掉刚追加的记录。
        /// </summary>
        private bool TryResetJournalIfIdle(string context)
        {
            if (_journal == null) return true;
            bool resetDone = false;
            lock (_journalLock)
            {
                if (_journalDisposed || _journalFaulted) return true;
                if (_journalInFlight > 0) return true;
                if (_writeBack != null && _writeBack.Count > 0) return true;
                if (!_journal.Reset(out string resetError))
                {
                    _journalFaulted = true;
                    LogService.DebugFile($"写回日志重置失败（{context}，置故障态拒绝新写；旧日志保留可恢复）：{resetError}");
                    PulseSpace();
                    return false;
                }
                resetDone = true;
            }
            if (resetDone) PulseSpace();
            return true;
        }

        private void DiscardJournalOnGuardDrop()
        {
            if (_journal == null) return;
            lock (_journalLock)
            {
                if (_journalDisposed) return;
                if (!_journal.Reset(out string err) && err.Length > 0)
                    LogService.DebugFile($"写回冻结丢弃后重置日志失败（保留文件）：{err}");
            }
            PulseSpace();
        }

        private void DisposeJournalSafely()
        {
            if (_journal == null) return;
            lock (_journalLock)
            {
                if (_journalDisposed) return;
                _journalDisposed = true;
                try { _journal.Dispose(); } catch { /* 已故障 */ }
            }
            PulseSpace();
        }

        /// <summary>W8.2-5：超时/等待失败时置健康降级并发出界面告警事件。</summary>
        private void MarkWriteBackDegraded(string reason)
        {
            if (Interlocked.CompareExchange(ref _writeBackDegradedReason, reason, null) == null)
            {
                LogService.DebugFile($"写回健康降级：{reason}");
                try { OnWriteBackDegraded?.Invoke(reason); }
                catch (Exception ex) { LogService.DebugFile($"写回降级回调异常（已忽略）：{ex.Message}"); }
            }
            PulseSpace();
        }

        /// <summary>拼整块用：L1 有就用 L1，否则从源读一整块（盘尾残块补零）。</summary>
        private byte[] LoadBlockForWrite(long blockIndex)
        {
            var block = new byte[BlockSize];
            if (_cache.TryPeekL1(blockIndex, block, 0)) return block;
            ReadWholeBlockFromDisk(blockIndex, block);
            return block;
        }

        /// <summary>写是否已被双写守卫冻结（源盘被联机 / 同签名盘在线）。</summary>
        public bool WritesBlocked => Volatile.Read(ref _writeFault) != null;

        /// <summary>本次会话是否启用了 RAM 写回。</summary>
        public bool WriteBackEnabled => _writeBack != null;

        /// <summary>本次会话是否启用了写回日志（掉电保护）。</summary>
        public bool JournalEnabled => _journal != null;

        /// <summary>启动时是否从写回日志重放过数据（重放过 ⇒ 停止时强制脏账本）。</summary>
        public bool JournalReplayed => _journalReplayed;

        /// <summary>写回路径健康降级（背压/排空等待超时）；触发时拒绝新写并已发告警。</summary>
        public bool WriteBackDegraded => Volatile.Read(ref _writeBackDegradedReason) != null;
        public string? WriteBackDegradedReason => Volatile.Read(ref _writeBackDegradedReason);
        /// <summary>当前已预留但尚未追加到日志的字节数（诊断/测试用）。</summary>
        public long JournalReservedBytes { get { lock (_journalLock) return _journalReservedBytes; } }
        /// <summary>写回健康降级事件（工作线程触发；界面自行切回 UI 线程）。</summary>
        public event Action<string>? OnWriteBackDegraded;

        /// <summary>本次启动从写回日志重放成功的块数（W8.2-1 暴露，主界面日志使用）。</summary>
        public int JournalReplayedBlocks => _journalReplayedBlocks;

        /// <summary>本次启动是否因日志重放/忽略而要求停止时强制脏账本。</summary>
        public bool JournalNeedsDirtyLedger => _journalReplayed || _journalDirty;

        #region W8.3 组提交接口

        /// <summary>是否启用组提交（只有极速 + 写回 + 写回日志同时满足时为 true）</summary>
        public bool WriteGroupEnabled => _writeBack != null && _journal != null;

        public void BeginWriteGroup()
        {
            if (!WriteGroupEnabled) throw new NotSupportedException("write group requires deferred + journal");
            if (_threadWriteGroup != null) throw new InvalidOperationException("nested write group");
            Monitor.Enter(_writeGate);
            try
            {
                if (TryGetWriteBackAbort(out string? abort)) throw new IOException(abort);
                _threadWriteGroup = new WriteGroupState { Owner = this };
            }
            catch
            {
                Monitor.Exit(_writeGate);
                throw;
            }
        }

        public void AbortWriteGroup()
        {
            WriteGroupState? group = _threadWriteGroup;
            if (group == null) return;
            _threadWriteGroup = null;
            group.Writes.Clear();
            group.Overlay.Clear();
            group.PendingBytes = 0;
            Monitor.Exit(_writeGate);
        }

        public void CommitWriteGroup()
        {
            WriteGroupState? group = _threadWriteGroup;
            if (group == null) throw new InvalidOperationException("no active write group");
            if (!ReferenceEquals(group.Owner, this)) throw new InvalidOperationException("write group belongs to another disk");
            _threadWriteGroup = null;
            long reserved = 0;
            bool inFlight = false;
            try
            {
                if (group.Writes.Count == 0) return;
                if (TryGetWriteBackAbort(out string? abort)) throw new IOException(abort);

                var records = new List<IReadOnlyList<(long BlockIndex, byte[] Data)>>(group.Writes.Count);
                long totalJournalBytes = 0;
                foreach (GroupStagedWrite write in group.Writes)
                {
                    records.Add(write.Finals);
                    totalJournalBytes += (long)write.Finals.Count * BlockSize + WriteBackJournal.RecordHeaderSize;
                }

                int timeoutMs = EffectiveWriteBackTimeoutMs;
                long deadline = Stopwatch.GetTimestamp() +
                                (long)(timeoutMs * (double)Stopwatch.Frequency / 1000.0);
                if (!ReserveJournalSpace(totalJournalBytes, deadline, out string? reserveError))
                    throw new IOException(reserveError ?? Locale.T("engine.writeback.degraded"));
                reserved = totalJournalBytes;
                inFlight = true;

                try
                {
                    lock (_journalLock)
                    {
                        _journal!.AppendGroup(records);
                        _journalReservedBytes -= reserved;
                        if (_journalReservedBytes < 0) _journalReservedBytes = 0;
                        reserved = 0;
                    }
                }
                catch
                {
                    _journalFaulted = true;
                    throw;
                }

                // 组 fsync 成功后才把整组放进 RAM 写回缓冲；此时才向 SCSI 层确认。
                WriteBackBuffer buffer = _writeBack!;
                lock (_ioLock)
                {
                    foreach (GroupStagedWrite write in group.Writes)
                    {
                        foreach ((long blockIndex, byte[] final) in write.Finals)
                        {
                            if (buffer.Contains(blockIndex)) buffer.Replace(blockIndex, final);
                            else buffer.Add(blockIndex, final);
                        }
                        Interlocked.Increment(ref _writeCommands);
                        Interlocked.Add(ref _writeSectors, write.SectorCount);
                    }
                }

                if (inFlight)
                {
                    lock (_journalLock) _journalInFlight--;
                    inFlight = false;
                }
                PulseSpace();
                if (IsJournalHighWater()) _flushSignal?.Set();
            }
            finally
            {
                if (reserved > 0 || inFlight)
                {
                    lock (_journalLock)
                    {
                        _journalReservedBytes -= reserved;
                        if (_journalReservedBytes < 0) _journalReservedBytes = 0;
                        if (inFlight) _journalInFlight--;
                    }
                }
                group.Writes.Clear();
                group.Overlay.Clear();
                group.PendingBytes = 0;
                PulseSpace();
                Monitor.Exit(_writeGate);
            }
        }

        private void StageWriteInGroup(WriteGroupState group, long offset, byte[] data,
            long firstBlock, long lastBlock, long sectorCount)
        {
            WriteBackBuffer buffer = _writeBack!;
            int timeoutMs = EffectiveWriteBackTimeoutMs;
            long deadline = Stopwatch.GetTimestamp() +
                            (long)(timeoutMs * (double)Stopwatch.Frequency / 1000.0);

            if (TryGetWriteBackAbort(out string? abort)) throw new IOException(abort);
            long rangeBlocks = lastBlock - firstBlock + 1;
            long neededBytes = rangeBlocks * BlockSize;
            if (!WaitForBufferSpace(group.PendingBytes + neededBytes, deadline, out string? bufferError))
                throw new IOException(bufferError ?? Locale.T("engine.writeback.degraded"));

            List<(long BlockIndex, byte[] Data)> finals;
            lock (_ioLock)
            {
                if (TryGetWriteBackAbort(out string? prepareAbort)) throw new IOException(prepareAbort);
                finals = PrepareWriteBackFinalsLocked(buffer, offset, data, firstBlock, lastBlock, group.Overlay);
                foreach ((long blockIndex, byte[] final) in finals)
                {
                    group.Overlay[blockIndex] = final;
                }
            }
            group.Writes.Add(new GroupStagedWrite { Finals = finals, SectorCount = sectorCount });
            group.PendingBytes += neededBytes;
        }

        #endregion

        /// <summary>尚未落盘的脏块数（UI 快照用；与写回线程并发读安全）。</summary>
        public int PendingWriteBlocks => _writeBack?.Count ?? 0;

        /// <summary>尚未落盘的脏字节数。</summary>
        public long PendingWriteBytes => _writeBack?.Bytes ?? 0;

        /// <summary>累计落盘批次数（诊断用）。</summary>
        public long WriteBackFlushesTotal => Interlocked.Read(ref _writeBackFlushes);

        /// <summary>冻结原因（已本地化）；未冻结时为 null。</summary>
        public string? WriteBlockMessage => Volatile.Read(ref _writeFault);

        /// <summary>
        /// 冻结写路径。**只置一次**：第一条原因保留下来，后续重复告警不覆盖现场。
        /// 返回 false = 之前已经冻结过。
        /// </summary>
        public bool BlockWrites(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) message = Locale.T("engine.guard.writeBlocked");
            // 注意：**不能**在这里唤醒写回线程。冻结的原因可能是源盘已被系统重新联机（双写），
            // 此时把缓冲里的写刷回源盘正是 W3 要防的事；FlushLoop / Flush / Drain 都会检查 WritesBlocked。
            return Interlocked.CompareExchange(ref _writeFault, message, null) == null;
        }

        private void EnterCommand()
        {
            lock (_lifecycleLock)
            {
                if (_closed) throw new IOException(Locale.T("engine.disk.stopped"));
                _idle.Reset();
                Interlocked.Increment(ref _inFlight);
            }
        }

        private void ExitCommand()
        {
            lock (_lifecycleLock)
            {
                if (Interlocked.Decrement(ref _inFlight) == 0) _idle.Set();
            }
        }

        /// <summary>
        /// 等所有在途命令跑完（停服序列用）。停 target 之后要靠它确认"没有命令正在跑"，
        /// 才敢把 L2 账本写出去——账本必须在缓存表不再变化的那一刻序列化。
        /// </summary>
        public bool WaitForIdle(int timeoutMs)
        {
            return _idle.Wait(timeoutMs);
        }

        #endregion

        #region 源盘 I/O 计时（W8.1 P0）

        /// <summary>累计回源读的次数（合并读算一次）</summary>
        public long SourceReadsTotal => Interlocked.Read(ref _sourceReads);

        /// <summary>累计回源读的字节数</summary>
        public long SourceReadBytesTotal => Interlocked.Read(ref _sourceReadBytes);

        /// <summary>累计源盘写的次数（写回批次按"连续段"计）</summary>
        public long SourceWritesTotal => Interlocked.Read(ref _sourceWrites);

        /// <summary>累计源盘写的字节数</summary>
        public long SourceWriteBytesTotal => Interlocked.Read(ref _sourceWriteBytes);

        /// <summary>回源读的平均微秒数</summary>
        public double AverageSourceReadMicroseconds => AverageMicroseconds(ref _sourceReadTicks, SourceReadsTotal);

        /// <summary>源盘写的平均微秒数</summary>
        public double AverageSourceWriteMicroseconds => AverageMicroseconds(ref _sourceWriteTicks, SourceWritesTotal);

        private static double AverageMicroseconds(ref long ticksField, long count)
        {
            if (count <= 0) return 0;
            return Interlocked.Read(ref ticksField) * 1_000_000.0 / Stopwatch.Frequency / count;
        }

        /// <summary>
        /// 回源读的**唯一出口**：顺带记次数、字节与耗时。
        /// 走一个包一层的方法而不是到处写 Stopwatch，是为了让"有没有漏掉某个 _raw.Read 调用点"
        /// 这件事在代码搜索上是可验证的（全文件只在这里碰 _raw.Read）。
        /// </summary>
        private void SourceRead(long byteOffset, byte[] buffer, int bufferOffset, int count)
        {
            // 并发闸：源盘实现声明能同时跑几个请求（本地现在是 1，将来 OVERLAPPED 通道池会 >1）。
            // 闸只包住**设备那一下**，不包缓存锁——读的相 2 不持 _ioLock，写也不会因为等的这段时间卡住缓存。
            _sourceGate.Wait();
            try
            {
                long begin = Stopwatch.GetTimestamp();
                _raw.Read(byteOffset, buffer, bufferOffset, count);
                Interlocked.Add(ref _sourceReadTicks, Stopwatch.GetTimestamp() - begin);
                Interlocked.Add(ref _sourceReadBytes, count);
                Interlocked.Increment(ref _sourceReads);
            }
            finally
            {
                _sourceGate.Release();
            }
        }

        /// <summary>源盘写的唯一出口（与 <see cref="SourceRead"/> 同一口径）</summary>
        private void SourceWrite(long byteOffset, byte[] data, int dataOffset, int count)
        {
            _sourceGate.Wait();
            try
            {
                long begin = Stopwatch.GetTimestamp();
                _raw.Write(byteOffset, data, dataOffset, count);
                Interlocked.Add(ref _sourceWriteTicks, Stopwatch.GetTimestamp() - begin);
                Interlocked.Add(ref _sourceWriteBytes, count);
                Interlocked.Increment(ref _sourceWrites);
            }
            finally
            {
                _sourceGate.Release();
            }
        }

        /// <summary>
        /// 写源盘**之前**的 hazard 检查（W8.1）：等同一片 LBA 上在锁外回源的读离开。
        /// 调用方必须持 <c>_ioLock</c>；读的注销路径不取那把锁，所以这里等不会死锁。
        /// </summary>
        /// <exception cref="IOException">超时（有读卡在设备里）：宁可让这条写失败，也不制造读写交错</exception>
        private void WaitForOverlappingReads(long firstBlock, long lastBlock)
        {
            if (!_hazards.WaitForOverlappingReads(firstBlock, lastBlock, SourceIoWaitMs))
            {
                LogService.DebugFile($"源盘写：等待在途读（块 {firstBlock}..{lastBlock}）超时 {SourceIoWaitMs} 毫秒，本次写按失败处理");
                throw new IOException("源盘写无法保证与在途读的顺序（等待超时）");
            }
        }

        #endregion

        #region 读

        /// <summary>
        /// 预热一块：**只查 L1/L2 并填 L1，绝不回源、绝不写 L2**。
        /// 与 SCSI 读写共用 _ioLock，避免后台线程与 target 工作线程同时碰非线程安全的 L2。
        /// </summary>
        public bool TryPreheatBlock(long blockIndex)
        {
            lock (_ioLock)
            {
                if (_closed) return false;
                return _cache.TryPreheatBlock(blockIndex, _scratch, 0);
            }
        }

        public override byte[] ReadSectors(long lba, int sectorCount)
        {
            // 并行开关关着 ⇒ 仍然走 W7 及以前那条**整条持锁**的老路，可逐行对照、回滚无歧义。
            if (_sourceIo <= 0) return ReadSectorsSerial(lba, sectorCount);
            return ReadSectorsParallel(lba, sectorCount);
        }

        /// <summary>
        /// 串行读：W7 及以前的实现**原样保留**。既是并行开关关闭时的路径，也是并行路径的对照基准。
        /// </summary>
        private byte[] ReadSectorsSerial(long lba, int sectorCount)
        {
            EnterCommand();
            lock (_ioLock)
            {
            try
            {
                int bytesPerSector = BytesPerSector;
                long totalSectors = Size / bytesPerSector;
                if (lba < 0 || sectorCount <= 0 || lba > totalSectors - sectorCount)
                    throw new ArgumentOutOfRangeException(nameof(lba), $"读越界：LBA {lba} + {sectorCount} 扇区，盘共 {totalSectors} 扇区");

                long requestStart = lba * bytesPerSector;
                // 先在 long 上算清楚再判上限，最后才转 int：绝不能让它溢出（OverflowException 不在
                // 库的 catch 名单里，会顺着 target 工作线程抛出去把进程带走）
                long totalBytesLong = sectorCount * (long)bytesPerSector;
                if (totalBytesLong > MaxSingleRequestBytes)
                    throw new ArgumentOutOfRangeException(nameof(sectorCount), $"单条读请求 {totalBytesLong} 字节超出上限");
                int totalBytes = (int)totalBytesLong;
                long requestEnd = requestStart + totalBytes;

                var result = new byte[totalBytes];
                long firstBlock = requestStart / BlockSize;
                long lastBlock = (requestEnd - 1) / BlockSize;
                bool fullHit = true;

                // 连续未命中的块**攒成一段、一次源读**（见 MaxMergedReadBytes 的说明）。
                long runStart = -1;
                int runBlocks = 0;

                for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
                {
                    // 写回缓冲里的块是权威值（可能还没落盘），必须排在 L1/L2 之前；
                    // 否则缓存里若还留着写之前的旧副本，会把旧数据返回给上层。
                    if (_writeBack != null && _writeBack.TryGet(blockIndex, _scratch, 0))
                    {
                        if (runBlocks > 0)
                        {
                            ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);
                            runBlocks = 0;
                        }
                        CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
                        Interlocked.Increment(ref _writeBackReads);
                        continue;
                    }

                    // 命中：只把请求真正覆盖的那一段拷回去（边界块也一样）
                    if (_cache.TryGetBlock(blockIndex, _scratch, 0))
                    {
                        if (runBlocks > 0)
                        {
                            ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);
                            runBlocks = 0;
                        }
                        CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
                        continue;
                    }

                    fullHit = false;
                    if (runBlocks == 0) runStart = blockIndex;
                    runBlocks++;

                    // 攒不下就先把这一段发出去（中转缓冲有上限）
                    if (runBlocks >= MaxMergedBlocks)
                    {
                        ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);
                        runBlocks = 0;
                    }
                }

                if (runBlocks > 0) ReadMissedRun(runStart, runBlocks, result, requestStart, requestEnd, lastBlock);

                Interlocked.Increment(ref _readCommands);
                Interlocked.Add(ref _readSectors, sectorCount);
                if (fullHit) Interlocked.Increment(ref _readFullHitCommands);
                return result;
            }
            finally
            {
                ExitCommand();
            }
            }
        }

        /// <summary>
        /// 把 <paramref name="runBlocks"/> 个**连续未命中**的块一次性从源读进来：
        /// 读到真值的块写进缓存、并把请求覆盖的那一段拷进结果；源上不存在的盘尾残块补零、**不回填**。
        ///
        /// 合并的前提是"这整段在源上都是完整块"——盘容量不是 4 KB 整数倍时最后一块只有一部分在源上，
        /// 所以先按 <c>Size / BlockSize</c> 裁掉尾部，剩下的（最多一块）退回单块处理。
        /// </summary>
        private void ReadMissedRun(long runStart, int runBlocks, byte[] result, long requestStart, long requestEnd,
                                   long requestLastBlock)
        {
            long wholeBlocks = Size / BlockSize;
            int readable = (int)Math.Min(runBlocks, Math.Max(0, wholeBlocks - runStart));

            if (readable > 0)
            {
                // 一次源读：本地形态 = 一次 ReadFile，远端形态 = 一次协议往返
                SourceRead(runStart * BlockSize, _readBuffer, 0, readable * BlockSize);

                for (int i = 0; i < readable; i++)
                {
                    long blockIndex = runStart + i;
                    _cache.SetBlock(blockIndex, _readBuffer, i * BlockSize);
                    CopyBlockToResult(_readBuffer, i * BlockSize, blockIndex, result, requestStart, requestEnd);
                }
            }

            // 尾部（只可能是盘尾那一块）：补零、不回填
            for (long blockIndex = runStart + readable; blockIndex < runStart + runBlocks; blockIndex++)
            {
                ReadWholeBlockFromDisk(blockIndex, _scratch);
                CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
            }

            // read-around：只在"这段未命中一直延伸到本次请求末尾"时预读，避免中途分段时
            // 与请求后面的块重复回源。预读块只进 L1（SetBlockL1Only），不进 L2。
            if (_readAround && runBlocks >= ReadAroundTriggerBlocks && runStart + runBlocks > requestLastBlock)
            {
                TryReadAround(runStart + runBlocks);
            }
        }

        /// <summary>
        /// 顺序读预读：从 <paramref name="startBlock"/> 起再多读一段，**只填 L1**。
        /// 失败只落诊断日志，绝不影响本次真实读请求——预读是猜测，不能把用户读拖下水。
        /// </summary>
        private void TryReadAround(long startBlock)
        {
            if (_readAroundBlocks <= 0) return;

            long wholeBlocks = Size / BlockSize;
            if (startBlock >= wholeBlocks) return;
            if (!_cache.CanCache()) return;   // L1 已停收（内存水位 / 被关闭）⇒ 预读没有意义

            try
            {
                int blocks = (int)Math.Min(wholeBlocks - startBlock, Math.Min(_readAroundBlocks, MaxMergedBlocks));
                if (blocks <= 0) return;

                SourceRead(startBlock * BlockSize, _readBuffer, 0, blocks * BlockSize);
                for (int i = 0; i < blocks; i++)
                {
                    _cache.SetBlockL1Only(startBlock + i, _readBuffer, i * BlockSize);
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"read-around 预读失败（已忽略，不影响本次读）：{ex.Message}");
            }
        }

        /// <summary>把一块里"请求真正覆盖的那一段"拷进结果缓冲（块与请求都可能只是部分重叠）</summary>
        private void CopyBlockToResult(byte[] buffer, int bufferOffset, long blockIndex,
                                              byte[] result, long requestStart, long requestEnd)
        {
            long blockStart = blockIndex * BlockSize;
            long copyStart = Math.Max(blockStart, requestStart);
            long copyEnd = Math.Min(blockStart + BlockSize, requestEnd);
            if (copyEnd <= copyStart) return;
            Buffer.BlockCopy(buffer, bufferOffset + (int)(copyStart - blockStart),
                             result, (int)(copyStart - requestStart), (int)(copyEnd - copyStart));
        }

        /// <summary>
        /// 从源读**一整块**到 <paramref name="buffer"/>——只用于**盘尾残块**（容量不是 4 KB 整数倍时的最后一块）。
        /// 返回 false 表示"这不是源上那一块的真值"（补了零），调用方据此不回填缓存——
        /// 回填一块掺了零的数据会让后续读到错内容。常规回源走 <see cref="ReadMissedRun"/>（合并读）。
        /// </summary>
        private bool ReadWholeBlockFromDisk(long blockIndex, byte[] buffer)
        {
            long offset = blockIndex * BlockSize;
            long remaining = Size - offset;
            if (remaining >= BlockSize)
            {
                SourceRead(offset, buffer, 0, BlockSize);
                return true;
            }

            // 盘容量不是 4KB 整数倍时，最后那一块只有一部分在盘上：多出来的部分补零、且不回填
            Array.Clear(buffer);
            if (remaining <= 0) return false;
            SourceRead(offset, buffer, 0, (int)remaining);
            return false;
        }


        #region 并行读（W8.1 P1）

        /// <summary>一段连续未命中的块（相 1 收集、相 2 回源）</summary>
        private readonly struct MissRun
        {
            public MissRun(long start, int blocks)
            {
                Start = start;
                Blocks = blocks;
            }

            public long Start { get; }
            public int Blocks { get; }
        }

        /// <summary>相 2 读到、留到相 3 才回填的数据（相 3 要与写代次比对后才敢写缓存）</summary>
        private sealed class FilledRun
        {
            public long Start;
            public int Blocks;
            public byte[] Data = Array.Empty<byte>();
            public bool L1Only;
        }


        /// <summary>
        /// 【W8.1 P1b-1】纯 L1 命中的**无 <c>_ioLock</c> 快路**。
        ///
        /// 真机数据：99.95% 的读是 L1 命中，但每条都要先拿 <c>_ioLock</c>（保护写回缓冲 + L2），
        /// 再拿块级 <c>_wheelLock</c>。一次 QD64 扫描里执行均 12.9 µs、排队均 13.4 µs，
        /// 而 G2（QD32 150 MB/s）要求 26.7 µs/命令——两把锁就是最显眼的那部分。
        ///
        /// 安全性靠三条：
        /// ① <c>TryPeekL1</c> 只查 L1，槽位在**拷贝期间**由 <c>_wheelLock</c> 保护，不会被淘汰/复用；
        /// ② 极速模式的写回缓冲里可能压着**比 L1 更新**的数据（写回不更新 L1），所以**缓冲非空就放弃快路**；
        ///    缓冲为空 ⇒ L1 就是权威值（写穿时源盘刚写完会 UpdateBlock；写回落盘后也会 UpdateBlock）；
        /// ③ 读-写顺序由 SCSI 层保证：读执行前，它之前入队的非读命令已经全部完成。
        /// </summary>
        private bool TryServeFromL1(byte[] result, long firstBlock, long lastBlock,
                                    long requestStart, long requestEnd)
        {
            // Count 是 Interlocked 维护的（见 WriteBackBuffer 注释），无锁读安全。
            if (_writeBack != null && _writeBack.Count > 0) return false;

            byte[] scratch = ThreadScratch();
            for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
            {
                if (!_cache.TryPeekL1(blockIndex, scratch, 0)) return false;
                CopyBlockToResult(scratch, 0, blockIndex, result, requestStart, requestEnd);
            }
            return true;
        }

        /// <summary>取本线程的块缓冲（快路用）；块大小最大 1 MiB，worker 数 ≤ 16</summary>
        private byte[] ThreadScratch()
        {
            byte[]? buffer = _threadScratch;
            if (buffer == null || buffer.Length < BlockSize)
            {
                buffer = new byte[BlockSize];
                _threadScratch = buffer;
            }
            return buffer;
        }

        /// <summary>
        /// 并行读：**锁内只做缓存查找与拷贝，源盘 I/O 在锁外**。
        ///
        /// 这是 P1 的全部意义所在——今天一次 20 ms 的源读会把整把 <c>_ioLock</c> 占住，
        /// 期间所有命中都得排队（QD 再高也没用）。拆开以后：
        /// * 命中只等"另一次内存级锁"（微秒级）；
        /// * 未命中在锁外回源，几个 worker 可以同时在飞；
        /// * 回填统一推迟到相 3，并与**写代次**比对：期间发生过源盘写就放弃回填，
        ///   宁可少一次命中，也不留陈旧副本。
        ///
        /// 与写的配合（写仍整条持锁，见 <see cref="WriteSectors"/>）：写在动源盘前会等所有与它重叠的
        /// 在途读离开（<see cref="WaitForOverlappingReads"/>），所以"读到的数据被写穿一半"不会发生。
        /// </summary>
        private byte[] ReadSectorsParallel(long lba, int sectorCount)
        {
            EnterCommand();
            try
            {
                int bytesPerSector = BytesPerSector;
                long totalSectors = Size / bytesPerSector;
                if (lba < 0 || sectorCount <= 0 || lba > totalSectors - sectorCount)
                    throw new ArgumentOutOfRangeException(nameof(lba),
                        $"读越界：LBA {lba} + {sectorCount} 扇区，盘共 {totalSectors} 扇区");

                long requestStart = lba * bytesPerSector;
                long totalBytesLong = sectorCount * (long)bytesPerSector;
                if (totalBytesLong > MaxSingleRequestBytes)
                    throw new ArgumentOutOfRangeException(nameof(sectorCount),
                        $"单条读请求 {totalBytesLong} 字节超出上限");
                int totalBytes = (int)totalBytesLong;
                long requestEnd = requestStart + totalBytes;

                Interlocked.Increment(ref _parallelReads);

                var result = new byte[totalBytes];
                long firstBlock = requestStart / BlockSize;
                long lastBlock = (requestEnd - 1) / BlockSize;

                // ── 快路：纯 L1 命中**一次 _ioLock 都不取**（真机上 99.9% 的读走这里）
                if (TryServeFromL1(result, firstBlock, lastBlock, requestStart, requestEnd))
                {
                    Interlocked.Increment(ref _readCommands);
                    Interlocked.Add(ref _readSectors, sectorCount);
                    Interlocked.Increment(ref _readFullHitCommands);
                    Interlocked.Increment(ref _fastHits);
                    return result;
                }

                var misses = new List<MissRun>();
                object? readToken = null;
                long generation;
                long tailRunStart = -1;
                int tailRunBlocks = 0;
                bool canCache;

                // ── 相 1（持锁）：查写回缓冲 → L1 → L2；命中就地拷；未命中攒成段
                long phaseBegin = Stopwatch.GetTimestamp();
                lock (_ioLock)
                {
                    if (_closed) throw new IOException(Locale.T("engine.disk.stopped"));

                    generation = _hazards.Generation;
                    canCache = _cache.CanCache();
                    long runStart = -1;
                    int runBlocks = 0;

                    for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
                    {
                        if (_writeBack != null && _writeBack.TryGet(blockIndex, _scratch, 0))
                        {
                            if (runBlocks > 0)
                            {
                                misses.Add(new MissRun(runStart, runBlocks));
                                runBlocks = 0;
                            }
                            CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
                            Interlocked.Increment(ref _writeBackReads);
                            continue;
                        }

                        if (_cache.TryGetBlock(blockIndex, _scratch, 0))
                        {
                            if (runBlocks > 0)
                            {
                                misses.Add(new MissRun(runStart, runBlocks));
                                runBlocks = 0;
                            }
                            CopyBlockToResult(_scratch, 0, blockIndex, result, requestStart, requestEnd);
                            continue;
                        }

                        if (runBlocks == 0) runStart = blockIndex;
                        runBlocks++;
                        if (runBlocks >= MaxMergedBlocks)
                        {
                            misses.Add(new MissRun(runStart, runBlocks));
                            runBlocks = 0;
                        }
                    }

                    if (runBlocks > 0)
                    {
                        misses.Add(new MissRun(runStart, runBlocks));
                        tailRunStart = runStart;
                        tailRunBlocks = runBlocks;
                    }

                    if (misses.Count == 0)
                    {
                        // 全命中（L1/L2/写回缓冲任一路径）：计时同样要累加——
                        // 否则"相 1 = 0.0 µs"会掩盖真实开销（这一版就踩过）。
                        Interlocked.Add(ref _phase1Ticks, Stopwatch.GetTimestamp() - phaseBegin);
                        Interlocked.Add(ref _phase2Ticks, 0);
                        Interlocked.Add(ref _phase3Ticks, 0);
                        Interlocked.Increment(ref _readCommands);
                        Interlocked.Add(ref _readSectors, sectorCount);
                        Interlocked.Increment(ref _readFullHitCommands);
                        return result;
                    }

                    // 登记**整个未命中区间**（含区间之间的命中空洞）：只会让写多等一点，绝不会漏保护。
                    MissRun firstMiss = misses[0];
                    MissRun lastMiss = misses[misses.Count - 1];
                    readToken = _hazards.BeginRead(firstMiss.Start, lastMiss.Start + lastMiss.Blocks - 1);
                }

                Interlocked.Add(ref _phase1Ticks, Stopwatch.GetTimestamp() - phaseBegin);
                phaseBegin = Stopwatch.GetTimestamp();

                var filled = new List<FilledRun>(misses.Count + 1);

                // ── 相 2（不持锁）：源盘读。登记必须在拿锁之前注销，见 InFlightIoTable 的说明。
                try
                {
                    foreach (MissRun run in misses)
                    {
                        ReadMissedRunParallel(run, result, requestStart, requestEnd, filled);
                    }

                    // read-around：只在"末尾那段未命中一直延伸到请求末尾"时预读。
                    // 预读数据**不返回给调用方**，只进 L1；真被并发写打断时相 3 的代次会把它丢掉。
                    if (_readAround && canCache && tailRunBlocks >= ReadAroundTriggerBlocks)
                    {
                        TryReadAroundParallel(tailRunStart + tailRunBlocks, filled);
                    }
                }
                finally
                {
                    _hazards.EndRead(readToken!);
                }

                Interlocked.Add(ref _phase2Ticks, Stopwatch.GetTimestamp() - phaseBegin);
                phaseBegin = Stopwatch.GetTimestamp();

                // ── 相 3（持锁）：代次没变才回填（变了 = 期间有源盘写，数据可能已过期）
                lock (_ioLock)
                {
                    // 只有"与本次读区间重叠"的写才让回填作废。
                    // 用全局代次会把其他 LBA 的写（例如写回线程正在落盘）也算进来，
                    // 结果是一有写在落盘，缓存就再也热不起来（真机实测顺序读掉到 53 MB/s）。
                    if (!_hazards.HasOverlappingWriteSince(generation, firstBlock, lastBlock))
                    {
                        foreach (FilledRun run in filled)
                        {
                            for (int i = 0; i < run.Blocks; i++)
                            {
                                if (run.L1Only) _cache.SetBlockL1Only(run.Start + i, run.Data, i * BlockSize);
                                else _cache.SetBlock(run.Start + i, run.Data, i * BlockSize);
                            }
                            Interlocked.Add(ref _fillBlocks, run.Blocks);
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _staleFillSkips);
                    }
                }

                Interlocked.Add(ref _phase3Ticks, Stopwatch.GetTimestamp() - phaseBegin);

                Interlocked.Increment(ref _readCommands);
                Interlocked.Add(ref _readSectors, sectorCount);
                return result;
            }
            finally
            {
                ExitCommand();
            }
        }

        /// <summary>
        /// 并行路径的合并回源：一段连续未命中**一次源读**（每段自带中转缓冲，不共享 <c>_readBuffer</c>）。
        /// 盘尾那一块（容量不是块大小整数倍）仍按单块补零处理，且不回填。
        /// </summary>
        private void ReadMissedRunParallel(MissRun run, byte[] result, long requestStart, long requestEnd,
            List<FilledRun> filled)
        {
            long wholeBlocks = Size / BlockSize;
            int readable = (int)Math.Min(run.Blocks, Math.Max(0, wholeBlocks - run.Start));

            if (readable > 0)
            {
                int bytes = readable * BlockSize;
                var buffer = new byte[bytes];
                SourceRead(run.Start * BlockSize, buffer, 0, bytes);

                for (int i = 0; i < readable; i++)
                {
                    CopyBlockToResult(buffer, i * BlockSize, run.Start + i, result, requestStart, requestEnd);
                }

                filled.Add(new FilledRun { Start = run.Start, Blocks = readable, Data = buffer });
            }

            // 尾部（只可能是盘尾那一块）：补零、不回填
            for (long blockIndex = run.Start + readable; blockIndex < run.Start + run.Blocks; blockIndex++)
            {
                var tail = new byte[BlockSize];
                ReadWholeBlockFromDisk(blockIndex, tail);
                CopyBlockToResult(tail, 0, blockIndex, result, requestStart, requestEnd);
            }
        }

        /// <summary>并行路径的顺序读预读：只填 L1，失败只落诊断，绝不影响本次读</summary>
        private void TryReadAroundParallel(long startBlock, List<FilledRun> filled)
        {
            if (_readAroundBlocks <= 0) return;

            long wholeBlocks = Size / BlockSize;
            if (startBlock >= wholeBlocks) return;

            try
            {
                int blocks = (int)Math.Min(wholeBlocks - startBlock, Math.Min(_readAroundBlocks, MaxMergedBlocks));
                if (blocks <= 0) return;

                var buffer = new byte[blocks * BlockSize];
                SourceRead(startBlock * BlockSize, buffer, 0, blocks * BlockSize);
                filled.Add(new FilledRun { Start = startBlock, Blocks = blocks, Data = buffer, L1Only = true });
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"read-around 预读失败（已忽略，不影响本次读）：{ex.Message}");
            }
        }

        /// <summary>走并行读路径的请求数（0 = 全走串行老路）</summary>
        public long ParallelReadsTotal => Interlocked.Read(ref _parallelReads);

        /// <summary>纯 L1 命中、且没取 <c>_ioLock</c> 的请求数</summary>
        public long FastPathHitsTotal => Interlocked.Read(ref _fastHits);

        /// <summary>因写代次变化而放弃回填的次数（诊断用）</summary>
        public long StaleFillSkipsTotal => Interlocked.Read(ref _staleFillSkips);

        /// <summary>并行读三相的平均耗时（微秒）</summary>
        public double AveragePhase1Microseconds => AverageMicroseconds(ref _phase1Ticks, ParallelReadsTotal);
        public double AveragePhase2Microseconds => AverageMicroseconds(ref _phase2Ticks, ParallelReadsTotal);
        public double AveragePhase3Microseconds => AverageMicroseconds(ref _phase3Ticks, ParallelReadsTotal);

        /// <summary>相 3 实际回填进缓存的块数</summary>
        public long FilledBlocksTotal => Interlocked.Read(ref _fillBlocks);

        #endregion

        /// <summary>
        /// W8.2-5（A-2a）写回路径：单写盘入口 <see cref="WriteBatchToSource"/>；日志/等待都不持 _ioLock。
        /// 流程：锁外等待并预留日志容量 → 准备整块（短暂持 _ioLock）→ 日志锁内 Append + Flush(true)
        /// → 持 _ioLock 入缓冲表。只有 fsync 与入表都成功后才向 SCSI 确认。
        /// </summary>
        private void WriteBackToBuffer(long offset, byte[] data, long firstBlock, long lastBlock)
        {
            WriteBackBuffer buffer = _writeBack!;
            long rangeBlocks = lastBlock - firstBlock + 1;
            long journalNeeded = rangeBlocks * BlockSize + 24;
            int timeoutMs = EffectiveWriteBackTimeoutMs;
            long deadline = Stopwatch.GetTimestamp() +
                            (long)(timeoutMs * (double)Stopwatch.Frequency / 1000.0);

            lock (_writeGate)
            {
                if (TryGetWriteBackAbort(out string? abort)) throw new IOException(abort);

                long reserved = 0;
                bool inFlight = false;
                try
                {
                    // 1) 锁外等待 + 预留日志容量（A-2a）
                    if (_journal != null)
                    {
                        if (!ReserveJournalSpace(journalNeeded, deadline, out string? reserveError))
                            throw new IOException(reserveError ?? Locale.T("engine.writeback.degraded"));
                        reserved = journalNeeded;
                        inFlight = true;
                    }

                    // 2) 锁外等待缓冲空间
                    if (!WaitForBufferSpace(rangeBlocks * BlockSize, deadline, out string? bufferError))
                        throw new IOException(bufferError ?? Locale.T("engine.writeback.degraded"));

                    // 3) 准备整块（只短暂持 _ioLock；源盘错误在这里抛出，尚未改缓冲/日志）
                    List<(long BlockIndex, byte[] Data)> finals;
                    lock (_ioLock)
                    {
                        if (TryGetWriteBackAbort(out string? prepareAbort)) throw new IOException(prepareAbort);
                        finals = PrepareWriteBackFinalsLocked(buffer, offset, data, firstBlock, lastBlock);
                    }

                    // 4) 日志锁内 Append + Flush(true)（fsync 不持 _ioLock）
                    if (_journal != null)
                    {
                        try
                        {
                            lock (_journalLock)
                            {
                                _journal.Append(finals);
                                _journalReservedBytes -= reserved;
                                if (_journalReservedBytes < 0) _journalReservedBytes = 0;
                                reserved = 0;
                            }
                        }
                        catch
                        {
                            _journalFaulted = true;
                            throw;
                        }
                        if (IsJournalHighWater()) _flushSignal?.Set();
                    }

                    // 5) 入缓冲表（短临界区）
                    lock (_ioLock)
                    {
                        foreach ((long blockIndex, byte[] final) in finals)
                        {
                            if (buffer.Contains(blockIndex)) buffer.Replace(blockIndex, final);
                            else buffer.Add(blockIndex, final);
                        }
                    }

                    if (inFlight)
                    {
                        lock (_journalLock) _journalInFlight--;
                        inFlight = false;
                    }
                    PulseSpace();
                    if (_journal != null && IsJournalHighWater()) _flushSignal?.Set();
                }
                finally
                {
                    if (reserved > 0 || inFlight)
                    {
                        lock (_journalLock)
                        {
                            _journalReservedBytes -= reserved;
                            if (_journalReservedBytes < 0) _journalReservedBytes = 0;
                            if (inFlight) _journalInFlight--;
                        }
                        PulseSpace();
                    }
                }
            }
        }

        private List<(long BlockIndex, byte[] Data)> PrepareWriteBackFinalsLocked(WriteBackBuffer buffer,
            long offset, byte[] data, long firstBlock, long lastBlock,
            Dictionary<long, byte[]>? overlay = null)
        {
            var prepared = new List<(long BlockIndex, byte[] Data, bool IsNew)>();
            for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
            {
                long blockStart = blockIndex * BlockSize;
                long copyStart = Math.Max(blockStart, offset);
                long copyEnd = Math.Min(blockStart + BlockSize, offset + data.Length);
                int count = (int)(copyEnd - copyStart);
                if (count <= 0) continue;

                if (overlay != null && overlay.TryGetValue(blockIndex, out byte[]? staged))
                {
                    prepared.Add((blockIndex, staged, false));
                }
                else if (buffer.TryGetBuffer(blockIndex, out byte[] existing))
                {
                    prepared.Add((blockIndex, existing, false));
                }
                else
                {
                    bool fullOverwrite = copyStart == blockStart && count == BlockSize;
                    byte[] block = fullOverwrite ? new byte[BlockSize] : LoadBlockForWrite(blockIndex);
                    prepared.Add((blockIndex, block, true));
                }
            }

            var finals = new List<(long BlockIndex, byte[] Data)>(prepared.Count);
            foreach ((long blockIndex, byte[] oldData, bool _) in prepared)
            {
                long blockStart = blockIndex * BlockSize;
                long copyStart = Math.Max(blockStart, offset);
                long copyEnd = Math.Min(blockStart + BlockSize, offset + data.Length);
                int count = (int)(copyEnd - copyStart);
                bool fullOverwrite = copyStart == blockStart && count == BlockSize;
                byte[] final = new byte[BlockSize];
                if (!fullOverwrite) Buffer.BlockCopy(oldData, 0, final, 0, BlockSize);
                Buffer.BlockCopy(data, (int)(copyStart - offset), final,
                    (int)(copyStart - blockStart), count);
                finals.Add((blockIndex, final));
            }
            return finals;
        }

        private bool TryGetWriteBackAbort(out string? error)
        {
            if (_closed) { error = Locale.T("engine.disk.stopped"); return true; }
            if (WritesBlocked)
            {
                error = WriteBlockMessage ?? Locale.T("engine.guard.writeBlocked");
                return true;
            }
            if (_journal != null && _journalFaulted)
            {
                error = Locale.T("engine.journal.faulted");
                return true;
            }
            string? degraded = Volatile.Read(ref _writeBackDegradedReason);
            if (degraded != null)
            {
                error = degraded;
                return true;
            }
            error = null;
            return false;
        }

        private bool IsJournalHighWater()
        {
            lock (_journalLock)
            {
                if (_journal == null) return false;
                long limit = WriteBackJournal.EffectiveMaxJournalBytes;
                return _journal.Length + _journalReservedBytes >= (long)(limit * JournalHighWaterFraction);
            }
        }

        private bool ReserveJournalSpace(long needed, long deadline, out string? failure)
        {
            failure = null;
            while (true)
            {
                if (TryGetWriteBackAbort(out failure)) return false;
                bool forceReset = false;
                lock (_journalLock)
                {
                    if (_journal == null) return true;
                    long limit = WriteBackJournal.EffectiveMaxJournalBytes;
                    if (_journal.Length + _journalReservedBytes + needed <= limit)
                    {
                        _journalReservedBytes += needed;
                        _journalInFlight++;
                        return true;
                    }
                    // C-2：日志超软上限且缓冲为空、无在途写时强制 Reset 并检查返回值
                    if (_writeBack != null && _writeBack.Count == 0 && _journalInFlight == 0 &&
                        _journal.Length + needed > limit)
                    {
                        if (!_journal.Reset(out string resetError))
                        {
                            _journalFaulted = true;
                            failure = Locale.T("engine.journal.faulted");
                            LogService.DebugFile(
                                $"写回日志超过软上限且强制截断失败（拒绝新写，旧日志保留可恢复）：{resetError}");
                            PulseSpace();
                            return false;
                        }
                        forceReset = true;
                    }
                }
                if (!forceReset)
                {
                    _flushSignal?.Set();
                    SpaceWaitResult wait = WaitForSpaceSignal(deadline, out failure);
                    if (wait == SpaceWaitResult.Aborted) return false;
                    if (wait == SpaceWaitResult.TimedOut)
                    {
                        failure = Locale.T("engine.writeback.backpressureTimeout", EffectiveWriteBackTimeoutMs);
                        MarkWriteBackDegraded(failure);
                        return false;
                    }
                }
            }
        }

        private bool WaitForBufferSpace(long needed, long deadline, out string? failure)
        {
            failure = null;
            WriteBackBuffer buffer = _writeBack!;
            while (true)
            {
                if (TryGetWriteBackAbort(out failure)) return false;
                if (buffer.Bytes + needed <= buffer.MaxBytes) return true;
                _flushSignal?.Set();
                SpaceWaitResult wait = WaitForSpaceSignal(deadline, out failure);
                if (wait == SpaceWaitResult.Aborted) return false;
                if (wait == SpaceWaitResult.TimedOut)
                {
                    failure = Locale.T("engine.writeback.backpressureTimeout", EffectiveWriteBackTimeoutMs);
                    MarkWriteBackDegraded(failure);
                    return false;
                }
            }
        }

        private SpaceWaitResult WaitForSpaceSignal(long deadline, out string? failure)
        {
            failure = null;
            lock (_spaceLock)
            {
                if (_closed) { failure = Locale.T("engine.disk.stopped"); return SpaceWaitResult.Aborted; }
                if (WritesBlocked)
                {
                    failure = WriteBlockMessage ?? Locale.T("engine.guard.writeBlocked");
                    return SpaceWaitResult.Aborted;
                }
                if (_journal != null && _journalFaulted)
                {
                    failure = Locale.T("engine.journal.faulted");
                    return SpaceWaitResult.Aborted;
                }
                string? degraded = Volatile.Read(ref _writeBackDegradedReason);
                if (degraded != null)
                {
                    failure = degraded;
                    return SpaceWaitResult.Aborted;
                }
                long remainingMs = (long)Math.Ceiling(
                    (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency);
                if (remainingMs <= 0) return SpaceWaitResult.TimedOut;
                Monitor.Wait(_spaceLock, (int)Math.Min(remainingMs, 1000));
                return SpaceWaitResult.Retry;
            }
        }

        private void WaitForBufferDrain()
        {
            WriteBackBuffer? buffer = _writeBack;
            if (buffer == null) return;
            int timeoutMs = EffectiveWriteBackTimeoutMs;
            long deadline = Stopwatch.GetTimestamp() +
                            (long)(timeoutMs * (double)Stopwatch.Frequency / 1000.0);
            while (true)
            {
                if (_closed) throw new IOException(Locale.T("engine.disk.stopped"));
                if (WritesBlocked)
                    throw new IOException(WriteBlockMessage ?? Locale.T("engine.guard.writeBlocked"));
                if (buffer.Count == 0) return;
                _flushSignal?.Set();
                SpaceWaitResult wait = WaitForSpaceSignal(deadline, out string? failure);
                if (wait == SpaceWaitResult.Aborted)
                    throw new IOException(failure ?? Locale.T("engine.writeback.degraded"));
                if (wait == SpaceWaitResult.TimedOut)
                {
                    string reason = Locale.T("engine.writeback.flushTimeout", timeoutMs);
                    MarkWriteBackDegraded(reason);
                    throw new IOException(reason);
                }
            }
        }

        #endregion

        #region 写

        public override void WriteSectors(long lba, byte[] data)
        {
            EnterCommand();
            try
            {
                // 双写守卫：源盘可能已经被系统联机（同签名盘同时在线）。任何写都不能再下发，
                // 否则卷会被两份页缓存/两个文件系统交叉覆盖，损坏级别远高于"写失败"。
                string? writeFault = Volatile.Read(ref _writeFault);
                if (writeFault != null) throw new IOException(writeFault);

                int bytesPerSector = BytesPerSector;
                if (data.Length == 0) return;
                if (data.Length % bytesPerSector != 0)
                    throw new IOException($"写长度 {data.Length} 字节不是扇区大小 {bytesPerSector} 的整数倍");

                long sectorCount = data.Length / bytesPerSector;
                long totalSectors = Size / bytesPerSector;
                if (lba < 0 || lba > totalSectors - sectorCount)
                    throw new ArgumentOutOfRangeException(nameof(lba), $"写越界：LBA {lba} + {sectorCount} 扇区，盘共 {totalSectors} 扇区");
                if (data.Length > MaxSingleRequestBytes)
                    throw new ArgumentOutOfRangeException(nameof(data), $"单条写请求 {data.Length} 字节超出上限");

                long offset = lba * bytesPerSector;
                long firstBlock = offset / BlockSize;
                long lastBlock = (offset + data.Length - 1) / BlockSize;

                // W6-2：极速模式先进 RAM 写回缓冲，命令立即返回；后台窗口到期 / Flush / 停止时再落盘。
                // 安全模式（WriteThrough）继续走下面的原路径。
                if (_writeBack != null)
                {
                    WriteGroupState? group = _threadWriteGroup;
                    if (group != null && ReferenceEquals(group.Owner, this))
                    {
                        // W8.3：组提交路径先暂存整块，等组 fsync 成功后由 CommitWriteGroup 入缓冲并计数
                        StageWriteInGroup(group, offset, data, firstBlock, lastBlock, sectorCount);
                    }
                    else
                    {
                        // A-2a：写回路径自己管理锁（等待/fsync 不持 _ioLock）
                        WriteBackToBuffer(offset, data, firstBlock, lastBlock);
                        Interlocked.Increment(ref _writeCommands);
                        Interlocked.Add(ref _writeSectors, sectorCount);
                    }
                    return;
                }

                lock (_ioLock)
                {
                // W7：写穿模式下，残缺块若已在缓存里，先在源写**之前**取出旧整块并打上本次补丁。
                // 源写成功后再 UpdateBlock；块不在缓存里就不新建，仍按“整块作废”处理（不降命中率）。
                List<(long BlockIndex, byte[] Data)>? partialMerges = null;
                for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
                {
                    long blockStart = blockIndex * BlockSize;
                    long copyStart = Math.Max(blockStart, offset);
                    long copyEnd = Math.Min(blockStart + BlockSize, offset + data.Length);
                    if (copyStart == blockStart && copyEnd == blockStart + BlockSize) continue;

                    var merged = new byte[BlockSize];
                    if (!_cache.TryPeekBlock(blockIndex, merged, 0)) continue;
                    Buffer.BlockCopy(data, (int)(copyStart - offset), merged,
                        (int)(copyStart - blockStart), (int)(copyEnd - copyStart));
                    (partialMerges ??= new List<(long, byte[])>()).Add((blockIndex, merged));
                }

                // ① 先落盘（写透传，不经缓存）
                //    W8.1：动源盘之前先等同一片 LBA 上的在途读离开（读的相 2 在锁外，可能正读到一半）
                WaitForOverlappingReads(firstBlock, lastBlock);
                try
                {
                    SourceWrite(offset, data, 0, data.Length);
                    _hazards.RecordWrite(firstBlock, lastBlock);
                }
                catch
                {
                    // 源写失败也可能已完成部分扇区（分段写/远程回复丢失）。
                    // 无法确认哪些字节变过，整个请求范围都必须作废，然后报告原错误。
                    // 作废自身若再抛（例如缓存已停服），绝不能把源写失败的原始异常盖掉——那才是上层要看到的错误码。
                    try { _cache.InvalidateRange(firstBlock, lastBlock - firstBlock + 1); }
                    catch (Exception ex) { LogService.DebugFile($"源写失败后作废缓存范围又出错（已忽略，保留源写错误）：{ex.Message}"); }
                    throw;
                }

                // ② 逐块处置被覆盖到的块。**必须在写盘之后**：刷新以"源盘已是新数据"为前提；
                //    若反过来，中间这段窗口里别的读可能把"写之前的旧块"又读回来。
                //    刷新与作废是同一位置的两个选择，两者都保证缓存里不留陈旧副本，区别只在下次读要不要回源：
                //    · 整块被完整覆盖 ⇒ 写数据就是盘上这一块的新值，直接刷进缓存（W1，省掉下次读的回源）；
                //    · 只被覆盖一部分（写请求未必块对齐，MBR 那 512 字节就是）⇒ 块内其余字节还是盘上旧值，
                //      拿写数据当整块填进去就是脏数据，因此退回作废。
                for (long blockIndex = firstBlock; blockIndex <= lastBlock; blockIndex++)
                {
                    long blockStart = blockIndex * BlockSize;
                    long copyStart = Math.Max(blockStart, offset);
                    long copyEnd = Math.Min(blockStart + BlockSize, offset + data.Length);
                    if (copyStart == blockStart && copyEnd == blockStart + BlockSize)
                    {
                        _cache.UpdateBlock(blockIndex, data, (int)(copyStart - offset));
                    }
                    else
                    {
                        // W7：源写前已经拼好的整块直接刷新；没拼到（块不在缓存）才作废。
                        bool merged = false;
                        if (partialMerges != null)
                        {
                            foreach ((long mergedBlock, byte[] mergedData) in partialMerges)
                            {
                                if (mergedBlock != blockIndex) continue;
                                _cache.UpdateBlock(blockIndex, mergedData, 0);
                                merged = true;
                                break;
                            }
                        }
                        if (!merged) _cache.InvalidateRange(blockIndex, 1);
                    }
                }

                Interlocked.Increment(ref _writeCommands);
                Interlocked.Add(ref _writeSectors, sectorCount);
                }
            }
            finally
            {
                ExitCommand();
            }
        }

        #endregion
    }
}
