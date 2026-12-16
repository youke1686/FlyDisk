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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 【W8.1】SCSI 命令队列：**读并行 + 其余串行**，同时是可观测外壳。
    ///
    /// **P0 阶段**只做同构外壳（单 worker、严格 FIFO）与计时；**P1 起**按命令类型分流：
    ///
    /// * **READ（0x08/0x28/0xA8/0x88）** → K 个读 worker（K = <c>ParallelWorkers</c>，默认 4）。
    ///   读-读之间没有共享状态，可以真并行。
    /// * **其余一切（写、SYNCHRONIZE CACHE、INQUIRY…）** → **同一个串行 worker**（严格 FIFO）。
    ///   写序、FLUSH 屏障、登录期的杂项命令全部保持今天的语义，一条都不改。
    ///
    /// **read-after-write 保护**：读在入队时记下"此刻已经入队了几条非读命令"，执行前等到这些命令
    /// **全部完成**才动手（<see cref="WaitForWritesBefore"/>）。否则一条读可能越过它前面那条写，
    /// 从缓存里拿到写之前的旧值——那是数据正确性问题，不是性能问题。
    ///
    /// **队列不排空**：停止时仍靠 <see cref="CachedPhysicalDisk.Close"/> 让残余命令快速失败并正常递减
    /// <c>RunningSCSICommands</c>；若在这里 Stop 队列，未执行的命令永远不会回调，
    /// 登出时的 <c>WaitUntilZero</c> 会白等 10 秒（见 <c>TargetService.StopCore</c> 的注释）。
    /// <see cref="Stop"/> 只给测试与将来的受控收尾用。
    /// </summary>
    public sealed class ScsiParallelTarget : SCSITargetInterface
    {
        /// <summary>一条待执行命令：库的 <c>SCSICommand</c> 是私有的，这里另建一份同样的载荷</summary>
        private sealed class WorkItem
        {
            public byte[] CommandBytes = Array.Empty<byte>();
            public LUNStructure Lun;
            public byte[] Data = Array.Empty<byte>();
            public object? Task;
            public OnCommandCompleted? Callback;
            public long EnqueuedTicks;
            /// <summary>W8.2-6 范围栅栏：读依赖的最大重叠写序号（入队时只算一次）</summary>
            public long WaitForWriteSeq;
            /// <summary>写命令的序号（单写 worker 严格 FIFO）</summary>
            public long WriteSeq;
        }

        /// <summary>
        /// 多消费者安全的小队列。
        ///
        /// **不能用库里的 <c>BlockingQueue</c>**：它只在"空 → 非空"那一下 Pulse 一次，
        /// 一次压进 4 条命令只会唤醒 1 个 worker，其余 3 条躺在队列里等下一次入队——
        /// 读并行会被悄悄吃掉（W8.1 的回归测试逮到过：4 条 120 ms 的读花了 514 ms）。
        /// 这里用 PulseAll，空转醒来的 worker 发现队列空就继续睡，代价只是几次无谓唤醒。
        /// </summary>
        private sealed class CommandQueue
        {
            // **入队必须无锁**：接收线程是单线程，QD64 时它每秒要塞 8 万多条命令；
            // 旧实现在 lock 里 Enqueue + Pulse，4 个 worker 同时抢这把锁，形成锁车队——
            // 真机分段计时：接收 21.3 µs 里有 **19.6 µs 花在 QueueCommand（也就是这里）**，
            // 解析 0.8 + 校验 1.1 + 分发 1.4 加起来才 3.3 µs。
            // 现在入队是 ConcurrentQueue（无锁）+ 一个信号量，每次入队恰好放出一个名额，
            // 语义与"每条命令 pulse 一次"完全一致（不会惊群、也不会丢唤醒）。
            private readonly ConcurrentQueue<WorkItem> _queue = new ConcurrentQueue<WorkItem>();
            private readonly SemaphoreSlim _available = new SemaphoreSlim(0);
            private volatile bool _stopped;

            public void Enqueue(WorkItem item)
            {
                if (_stopped) return;
                _queue.Enqueue(item);
                _available.Release();
            }

            public bool TryDequeue(out WorkItem? item)
            {
                while (true)
                {
                    if (_queue.TryDequeue(out item)) return true;
                    if (_stopped)
                    {
                        item = null;
                        return false;
                    }
                    _available.Wait();
                }
            }

            public bool TryDequeueNow(out WorkItem? item) => _queue.TryDequeue(out item);
            public bool TryPeek(out WorkItem? item) => _queue.TryPeek(out item);

            public void Stop()
            {
                _stopped = true;
                // 叫醒所有 worker（数量有限，多放几个名额没有副作用：醒来发现队列空且已停就退出）
                _available.Release(64);
            }
        }

        private readonly VirtualSCSITarget _inner;
        private readonly CommandQueue _readQueue = new CommandQueue();
        private readonly CommandQueue _writeQueue = new CommandQueue();
        private readonly CommandQueue _otherQueue = new CommandQueue();
        private readonly List<Thread> _workers = new List<Thread>();
        private readonly int _readWorkers;

        // 计时
        private long _commands;
        private long _queueWaitTicks;
        private long _execTicks;
        private long _queueDepth;
        private long _peakQueueDepth;

        // W8.2-6 read-after-write 范围栅栏（在途写序号 → [firstLba,lastLba]）
        private readonly object _writeGate = new object();
        private readonly Dictionary<long, (long First, long Last)> _inFlightWriteRanges = new();
        private long _writeSeq;
        private long _writesCompleted;
        private long _workersFaulted;
        private volatile bool _stopped;
        private long _pendingFlushes;

        // W8.3：写回日志组提交。只按当前已排队的写成组，队空立即提交（QD1 不额外等待）。
        private const int MaxWriteGroupRecords = 64;
        private const int MaxWriteGroupBytes = 2 * 1024 * 1024;
        private long _writeGroups;
        private long _groupedWriteRecords;

        /// <summary>测试注入：命令执行前调用，可抛异常模拟 worker 异常（默认 null）</summary>
        internal static Action<byte[]>? CommandFaultHook;

        /// <summary>是否已有 worker 异常导致故障态（W8.2-7）</summary>
        public bool WorkersFaulted => Volatile.Read(ref _workersFaulted) != 0;

        /// <summary>当前存活 worker 数（W8.2-7 停止收尾测试用）</summary>
        public int AliveWorkerCount
        {
            get
            {
                int alive = 0;
                foreach (Thread worker in _workers)
                {
                    try { if (worker.IsAlive) alive++; } catch { }
                }
                return alive;
            }
        }

        /// <param name="inner">真正干活的 SCSI 目标（<see cref="VirtualSCSITarget"/> 在 FlyDisk 里就是 LUN 后端）</param>
        /// <param name="readWorkers">读 worker 数（1 = 退化成单 worker，与 P0 同构）</param>
        public ScsiParallelTarget(VirtualSCSITarget inner, int readWorkers = 1)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _readWorkers = Math.Clamp(readWorkers, 1, 16);

            // INQUIRY 三个事件由内层产生，这里原样转出去（ISCSITarget 会订这层）。
            _inner.OnStandardInquiry += (_, args) => OnStandardInquiry(this, args);
            _inner.OnUnitSerialNumberInquiry += (_, args) => OnUnitSerialNumberInquiry(this, args);
            _inner.OnDeviceIdentificationInquiry += (_, args) => OnDeviceIdentificationInquiry(this, args);

            for (int i = 0; i < _readWorkers; i++)
            {
                Thread worker = new Thread(() => ProcessReadQueue(i))
                {
                    IsBackground = true,
                    Name = _readWorkers == 1 ? "FlyDisk.ScsiTarget" : $"FlyDisk.ScsiRead{i}",
                };
                _workers.Add(worker);
                worker.Start();
            }

            Thread write = new Thread(ProcessWriteQueue)
            {
                IsBackground = true,
                Name = "FlyDisk.ScsiWrite",
            };
            _workers.Add(write);
            write.Start();

            Thread other = new Thread(ProcessOtherQueue)
            {
                IsBackground = true,
                Name = "FlyDisk.ScsiOther",
            };
            _workers.Add(other);
            other.Start();
        }

        #region 队列与执行

        /// <summary>READ(6/10/12/16) 的 CDB 首字节</summary>
        private static bool IsReadCommand(byte[] commandBytes)
        {
            if (commandBytes == null || commandBytes.Length == 0) return false;
            switch (commandBytes[0])
            {
                case 0x08: // READ(6)
                case 0x28: // READ(10)
                case 0xA8: // READ(12)
                case 0x88: // READ(16)
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>WRITE(6/10/12/16) 的 CDB 首字节（A-2a：读栅栏只由写推进）</summary>
        private static bool IsWriteCommand(byte[] commandBytes)
        {
            if (commandBytes == null || commandBytes.Length == 0) return false;
            switch (commandBytes[0])
            {
                case 0x0A: // WRITE(6)
                case 0x2A: // WRITE(10)
                case 0xAA: // WRITE(12)
                case 0x8A: // WRITE(16)
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsFlushCommand(byte[] commandBytes)
            => commandBytes != null && commandBytes.Length > 0 &&
               (commandBytes[0] == 0x35 || commandBytes[0] == 0x91);

        private static long ReadBe32(byte[] b, int offset)
            => ((long)b[offset] << 24) | ((long)b[offset + 1] << 16) |
               ((long)b[offset + 2] << 8) | b[offset + 3];

        private static ulong ReadBe64(byte[] b, int offset)
            => ((ulong)b[offset] << 56) | ((ulong)b[offset + 1] << 48) |
               ((ulong)b[offset + 2] << 40) | ((ulong)b[offset + 3] << 32) |
               ((ulong)b[offset + 4] << 24) | ((ulong)b[offset + 5] << 16) |
               ((ulong)b[offset + 6] << 8) | b[offset + 7];

        /// <summary>解析 READ/WRITE(6/10/12/16) 的 LBA 区间（单位：逻辑扇区/SCSI 块）</summary>
        private static bool TryGetCdbRange(byte[] cdb, out long firstLba, out long blocks)
        {
            firstLba = 0;
            blocks = 0;
            if (cdb == null || cdb.Length < 6) return false;
            switch (cdb[0])
            {
                case 0x08: // READ(6)
                case 0x0A: // WRITE(6)
                    firstLba = ((long)(cdb[1] & 0x1F) << 16) | ((long)cdb[2] << 8) | cdb[3];
                    blocks = cdb[4] == 0 ? 256 : cdb[4];
                    return true;
                case 0x28: // READ(10)
                case 0x2A: // WRITE(10)
                    if (cdb.Length < 10) return false;
                    firstLba = ReadBe32(cdb, 2);
                    blocks = ((long)cdb[7] << 8) | cdb[8];
                    return true;
                case 0xA8: // READ(12)
                case 0xAA: // WRITE(12)
                    if (cdb.Length < 12) return false;
                    firstLba = ReadBe32(cdb, 2);
                    blocks = ReadBe32(cdb, 6);
                    return true;
                case 0x88: // READ(16)
                case 0x8A: // WRITE(16)
                    if (cdb.Length < 16) return false;
                    firstLba = (long)ReadBe64(cdb, 2);
                    blocks = ReadBe32(cdb, 10);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 入队（由接收线程调用——**单线程**，所以这里的顺序就是 CmdSN 顺序）。
        /// W8.2-6：读 N worker / 写 1 worker 严格 FIFO / 其余 1 worker；FLUSH 不进队列；
        /// 写按 [firstLba,lastLba] 登记范围栅栏，读在入队时只算一次重叠写依赖。
        /// </summary>
        public void QueueCommand(byte[] commandBytes, LUNStructure lun, byte[] data, object task,
            OnCommandCompleted OnCommandCompleted)
        {
            var item = new WorkItem
            {
                CommandBytes = commandBytes,
                Lun = lun,
                Data = data,
                Task = task,
                Callback = OnCommandCompleted,
                EnqueuedTicks = Stopwatch.GetTimestamp(),
            };

            long depth = Interlocked.Increment(ref _queueDepth);
            NotePeakDepth(depth);

            if (IsReadCommand(commandBytes))
            {
                long dependency = 0;
                if (TryGetCdbRange(commandBytes, out long rFirst, out long rBlocks) && rBlocks > 0)
                {
                    long rLast = rFirst + rBlocks - 1;
                    lock (_writeGate)
                    {
                        foreach (KeyValuePair<long, (long First, long Last)> kv in _inFlightWriteRanges)
                        {
                            if (kv.Value.First <= rLast && kv.Value.Last >= rFirst && kv.Key > dependency)
                                dependency = kv.Key;
                        }
                    }
                }
                item.WaitForWriteSeq = dependency;
                _readQueue.Enqueue(item);
            }
            else if (IsWriteCommand(commandBytes))
            {
                long seq;
                lock (_writeGate)
                {
                    seq = ++_writeSeq;
                    if (TryGetCdbRange(commandBytes, out long wFirst, out long wBlocks) && wBlocks > 0)
                        _inFlightWriteRanges[seq] = (wFirst, wFirst + wBlocks - 1);
                }
                item.WriteSeq = seq;
                _writeQueue.Enqueue(item);
            }
            else if (IsFlushCommand(commandBytes))
            {
                // FLUSH 不进队列：记录写序号栅栏，等待此前写命令完成后直接执行
                long fence;
                lock (_writeGate) fence = _writeSeq;
                item.WaitForWriteSeq = fence;
                Interlocked.Increment(ref _pendingFlushes);
                _ = Task.Run(() => ExecuteFlushAfterFence(item));
            }
            else
            {
                _otherQueue.Enqueue(item);
            }
        }

        /// <summary>读 worker：重叠写依赖未完成时短暂等待后把命令退回队尾（不占住 worker 死等）</summary>
        private void ProcessReadQueue(int index)
        {
            while (true)
            {
                WorkItem? item;
                if (!_readQueue.TryDequeue(out item) || item == null) return;

                if (_stopped || WorkersFaulted)
                {
                    CompleteQueuedWithError(item);
                    return;
                }

                if (item.WaitForWriteSeq > 0 && !IsWriteDone(item.WaitForWriteSeq))
                {
                    lock (_writeGate)
                    {
                        if (!_stopped && !WorkersFaulted &&
                            Volatile.Read(ref _writesCompleted) < item.WaitForWriteSeq)
                            Monitor.Wait(_writeGate, 1);
                    }
                    if (_stopped || WorkersFaulted)
                    {
                        CompleteQueuedWithError(item);
                        return;
                    }
                    _readQueue.Enqueue(item);
                    continue;
                }
                if (!ExecuteOne(item)) return;
            }
        }

        private bool IsWriteDone(long writeSeq) => Volatile.Read(ref _writesCompleted) >= writeSeq;

        /// <summary>写 worker：严格 FIFO；W8.3 下把排队中的连续 WRITE 合成一个日志组</summary>
        private void ProcessWriteQueue()
        {
            while (true)
            {
                WorkItem? first;
                if (!_writeQueue.TryDequeue(out first) || first == null) return;

                if (_stopped || WorkersFaulted)
                {
                    CompleteQueuedWithError(first);
                    return;
                }

                if (!TryGetWriteGroupDevice(first, out IWriteGroupBlockDevice? device))
                {
                    if (!ExecuteOne(first)) return;
                    MarkWriteCompleted(first);
                    continue;
                }

                var group = new List<WorkItem> { first };
                long groupBytes = first.Data.Length;
                bool stopAfterFua = IsFuaWrite(first.CommandBytes);
                while (!stopAfterFua && group.Count < MaxWriteGroupRecords && groupBytes < MaxWriteGroupBytes)
                {
                    if (!_writeQueue.TryPeek(out WorkItem? next) || next == null) break;
                    if (next.Lun != first.Lun) break;
                    if (!IsWriteCommand(next.CommandBytes)) break;
                    if (!_writeQueue.TryDequeueNow(out next) || next == null) break;
                    group.Add(next);
                    groupBytes += next.Data.Length;
                    if (IsFuaWrite(next.CommandBytes)) stopAfterFua = true;
                }

                if (group.Count == 1)
                {
                    // QD1 / 队列里只有一条写：不额外套组提交外壳，走原单条路径（一次 fsync）
                    if (!ExecuteOne(first)) return;
                    MarkWriteCompleted(first);
                    continue;
                }

                if (!ExecuteWriteGroup(group, device!)) return;
            }
        }

        private bool TryGetWriteGroupDevice(WorkItem item, out IWriteGroupBlockDevice? device)
        {
            device = null;
            if (!IsWriteCommand(item.CommandBytes)) return false;
            try
            {
                var disk = _inner.GetDisk(item.Lun);
                if (disk is IWriteGroupBlockDevice groupDevice && groupDevice.WriteGroupEnabled)
                {
                    device = groupDevice;
                    return true;
                }
            }
            catch
            {
                // 取 LUN 后端失败时退回单条执行（由内层给出标准 SCSI 错误）
            }
            return false;
        }

        private static bool IsFuaWrite(byte[] cdb)
        {
            if (cdb == null || cdb.Length < 2) return false;
            switch (cdb[0])
            {
                case 0x2A: // WRITE(10)
                case 0xAA: // WRITE(12)
                case 0x8A: // WRITE(16)
                    return (cdb[1] & 0x08) != 0;
                default:
                    return false;
            }
        }

        private void MarkWriteCompleted(WorkItem item)
        {
            lock (_writeGate)
            {
                _inFlightWriteRanges.Remove(item.WriteSeq);
                if (item.WriteSeq > _writesCompleted) _writesCompleted = item.WriteSeq;
                Monitor.PulseAll(_writeGate);
            }
        }

        /// <summary>
        /// W8.3：执行一组 WRITE。Begin 后逐条交给内层（CachedPhysicalDisk 只暂存整块），
        /// 最后一次 Commit（组 fsync + 入缓冲）成功后才按原写序回调确认。
        /// </summary>
        private bool ExecuteWriteGroup(List<WorkItem> group, IWriteGroupBlockDevice device)
        {
            long begin = Stopwatch.GetTimestamp();
            foreach (WorkItem item in group)
            {
                Interlocked.Decrement(ref _queueDepth);
                Interlocked.Add(ref _queueWaitTicks, begin - item.EnqueuedTicks);
            }

            int count = group.Count;
            var statuses = new SCSIStatusCodeName[count];
            var responses = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                statuses[i] = SCSIStatusCodeName.CheckCondition;
                responses[i] = Array.Empty<byte>();
            }

            bool groupActive = false;
            try
            {
                device.BeginWriteGroup();
                groupActive = true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"[W8.3] 写回组开始失败（整组错误完成）：{ex.Message}");
                return CompleteWriteGroup(group, statuses, responses, begin);
            }

            try
            {
                for (int i = 0; i < count; i++)
                {
                    WorkItem item = group[i];
                    try
                    {
                        CommandFaultHook?.Invoke(item.CommandBytes);
                        statuses[i] = _inner.ExecuteCommand(item.CommandBytes, item.Lun, item.Data, out byte[] response);
                        responses[i] = response ?? Array.Empty<byte>();
                    }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"[W8.2-7] SCSI 写命令执行异常（{ex.GetType().Name}）：{ex.Message}");
                        try { device.AbortWriteGroup(); } catch { /* 清理失败仍按故障收尾 */ }
                        groupActive = false;
                        FailWriteGroupWithWorkerFault(group, ex);
                        return false;
                    }
                }

                try
                {
                    device.CommitWriteGroup();
                    groupActive = false;
                }
                catch (Exception ex)
                {
                    groupActive = false;
                    LogService.DebugFile($"[W8.3] 写回组提交失败（{count} 条命令未确认）：{ex.Message}");
                    for (int i = 0; i < count; i++)
                    {
                        if (statuses[i] == SCSIStatusCodeName.Good)
                        {
                            statuses[i] = SCSIStatusCodeName.CheckCondition;
                            responses[i] = Array.Empty<byte>();
                        }
                    }
                }

                return CompleteWriteGroup(group, statuses, responses, begin);
            }
            catch
            {
                if (groupActive)
                {
                    try { device.AbortWriteGroup(); } catch { /* 已故障 */ }
                }
                throw;
            }
        }

        private bool CompleteWriteGroup(List<WorkItem> group, SCSIStatusCodeName[] statuses,
            byte[][] responses, long begin)
        {
            Interlocked.Add(ref _execTicks, (Stopwatch.GetTimestamp() - begin) * group.Count);
            for (int i = 0; i < group.Count; i++)
            {
                Interlocked.Increment(ref _commands);
                InvokeCallbackSafely(group[i], statuses[i], responses[i] ?? Array.Empty<byte>());
            }
            lock (_writeGate)
            {
                foreach (WorkItem item in group)
                {
                    _inFlightWriteRanges.Remove(item.WriteSeq);
                    if (item.WriteSeq > _writesCompleted) _writesCompleted = item.WriteSeq;
                }
                Monitor.PulseAll(_writeGate);
            }
            Interlocked.Increment(ref _writeGroups);
            Interlocked.Add(ref _groupedWriteRecords, group.Count);
            return true;
        }

        private void FailWriteGroupWithWorkerFault(List<WorkItem> group, Exception ex)
        {
            bool first = Interlocked.Exchange(ref _workersFaulted, 1) == 0;
            if (first)
            {
                LogService.DebugFile(
                    $"[W8.2-7] SCSI write group exception isolated: {ex.GetType().Name}: {ex.Message}; faulting group and pending commands");
            }
            else
            {
                LogService.DebugFile($"[W8.2-7] SCSI write group exception (already faulted): {ex.GetType().Name}: {ex.Message}");
            }
            foreach (WorkItem item in group)
            {
                Interlocked.Increment(ref _commands);
                InvokeCallbackSafely(item, SCSIStatusCodeName.CheckCondition, Array.Empty<byte>());
            }
            FailAllPendingCommands();
            ReleaseWaitingReads();
        }

        /// <summary>其余命令 worker（全部不耗时；FLUSH 不走这里）</summary>
        private void ProcessOtherQueue()
        {
            while (true)
            {
                WorkItem? item;
                if (!_otherQueue.TryDequeue(out item) || item == null) return;

                if (_stopped || WorkersFaulted)
                {
                    CompleteQueuedWithError(item);
                    return;
                }
                if (!ExecuteOne(item)) return;
            }
        }

        private void ExecuteFlushAfterFence(WorkItem item)
        {
            try
            {
                if (_stopped || WorkersFaulted)
                {
                    CompleteQueuedWithError(item);
                    return;
                }
                if (item.WaitForWriteSeq > 0 && !WaitForWritesBefore(item.WaitForWriteSeq, 30000))
                {
                    LogService.DebugFile("[W8.2-7] FLUSH 等待先前写完成失败（超时/故障/停止），错误完成");
                    CompleteQueuedWithError(item);
                    return;
                }
                if (!ExecuteOne(item)) return;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"[W8.2-7] FLUSH 执行异常（已隔离）：{ex.Message}");
                CompleteQueuedWithError(item);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingFlushes);
            }
        }

        /// <summary>取一条、执行一条、回调一条；任何异常都在 worker 内隔离并置故障态（W8.2-7）</summary>
        private bool ExecuteOne(WorkItem item)
        {
            Interlocked.Decrement(ref _queueDepth);
            long begin = Stopwatch.GetTimestamp();
            Interlocked.Add(ref _queueWaitTicks, begin - item.EnqueuedTicks);

            if (_stopped || WorkersFaulted)
            {
                Interlocked.Increment(ref _commands);
                InvokeCallbackSafely(item, SCSIStatusCodeName.CheckCondition, Array.Empty<byte>());
                return false;
            }

            byte[] response;
            SCSIStatusCodeName status;
            try
            {
                CommandFaultHook?.Invoke(item.CommandBytes);
                status = _inner.ExecuteCommand(item.CommandBytes, item.Lun, item.Data, out response);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"[W8.2-7] SCSI 命令执行异常（{ex.GetType().Name}）：{ex.Message}");
                HandleWorkerFault(ex, item);
                return false;
            }

            Interlocked.Add(ref _execTicks, Stopwatch.GetTimestamp() - begin);
            Interlocked.Increment(ref _commands);
            InvokeCallbackSafely(item, status, response);
            return true;
        }

        private void InvokeCallbackSafely(WorkItem item, SCSIStatusCodeName status, byte[] response)
        {
            try { item.Callback?.Invoke(status, response, item.Task!); }
            catch (Exception ex)
            {
                LogService.DebugFile($"[W8.2-7] SCSI 回调异常（已隔离）：{ex.GetType().Name}：{ex.Message}");
            }
        }

        private void HandleWorkerFault(Exception ex, WorkItem failedItem)
        {
            bool first = Interlocked.Exchange(ref _workersFaulted, 1) == 0;
            if (first)
            {
                LogService.DebugFile(
                    $"[W8.2-7] SCSI worker 异常已隔离：{ex.GetType().Name}：{ex.Message}；置故障态并错误完成待执行命令");
            }
            else
            {
                LogService.DebugFile($"[W8.2-7] SCSI worker 再次异常（已故障态）：{ex.GetType().Name}：{ex.Message}");
            }

            Interlocked.Increment(ref _commands);
            InvokeCallbackSafely(failedItem, SCSIStatusCodeName.CheckCondition, Array.Empty<byte>());
            FailAllPendingCommands();
            ReleaseWaitingReads();
        }

        private void CompleteQueuedWithError(WorkItem item)
        {
            Interlocked.Decrement(ref _queueDepth);
            Interlocked.Increment(ref _commands);
            InvokeCallbackSafely(item, SCSIStatusCodeName.CheckCondition, Array.Empty<byte>());
        }

        private void FailAllPendingCommands()
        {
            FailPendingQueue(_readQueue);
            FailPendingQueue(_writeQueue);
            FailPendingQueue(_otherQueue);
            lock (_writeGate)
            {
                _inFlightWriteRanges.Clear();
                Monitor.PulseAll(_writeGate);
            }
        }

        private void FailPendingQueue(CommandQueue queue)
        {
            while (queue.TryDequeueNow(out WorkItem? pending) && pending != null)
                CompleteQueuedWithError(pending);
        }

        /// <summary>等到指定写序号完成（FLUSH 栅栏用）；超时/停止/故障返回 false 可退出</summary>
        private bool WaitForWritesBefore(long writeSeq, int timeoutMs = 30000)
        {
            if (writeSeq <= 0) return true;
            var sw = Stopwatch.StartNew();
            lock (_writeGate)
            {
                while (Volatile.Read(ref _writesCompleted) < writeSeq)
                {
                    if (_stopped || WorkersFaulted) return false;
                    if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                    Monitor.Wait(_writeGate, 50);
                }
                return true;
            }
        }

        /// <summary>放行所有在等写的读（只给停止/测试用，免得收尾时挂住）</summary>
        private void ReleaseWaitingReads()
        {
            lock (_writeGate)
            {
                _writesCompleted = Volatile.Read(ref _writeSeq);
                _inFlightWriteRanges.Clear();
                Monitor.PulseAll(_writeGate);
            }
        }

        /// <summary>
        /// 停掉全部队列并 Join worker（W8.2-7：停止收尾/测试用；正常停止由 TargetService.StopCore 调用）。
        /// </summary>
        public void Stop()
        {
            _stopped = true;
            _readQueue.Stop();
            _writeQueue.Stop();
            _otherQueue.Stop();
            ReleaseWaitingReads();
            FailAllPendingCommands();

            // 等 FLUSH 的线程池任务退出（最多 2 秒）
            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref _pendingFlushes) > 0 && sw.ElapsedMilliseconds < 2000)
                Thread.Sleep(5);

            foreach (Thread worker in _workers)
            {
                try
                {
                    if (!worker.Join(2000))
                        LogService.DebugFile($"[W8.2-7] SCSI worker 未在 2 秒内退出：{worker.Name}");
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"[W8.2-7] Join SCSI worker {worker.Name} 失败：{ex.Message}");
                }
            }
        }

        /// <summary>同步执行一条命令（接口要求；服务器自己不调这条，测试用）</summary>
        public SCSIStatusCodeName ExecuteCommand(byte[] commandBytes, LUNStructure lun, byte[] data,
            out byte[] response)
            => _inner.ExecuteCommand(commandBytes, lun, data, out response);

        /// <summary>
        /// 向发起端报告的写缓存标志（Caching 页 WCE）。
        /// **必须转发**：<c>ISCSITarget.WriteCacheEnabled</c> 的 setter 只认内部的
        /// <c>VirtualSCSITarget</c>，包了一层以后它会静默变成空操作——极速模式下那等于
        /// 我们做 RAM 写回却告诉 Windows "没有写缓存"，FLUSH 会被当成不必等待。
        /// </summary>
        public bool WriteCacheEnabled
        {
            get => _inner.WriteCacheEnabled;
            set => _inner.WriteCacheEnabled = value;
        }

        private void NotePeakDepth(long depth)
        {
            long peak = Interlocked.Read(ref _peakQueueDepth);
            while (depth > peak)
            {
                long observed = Interlocked.CompareExchange(ref _peakQueueDepth, depth, peak);
                if (observed == peak) return;
                peak = observed;
            }
        }

        #endregion

        #region 统计

        /// <summary>已执行完的命令数（回调之前计一次）</summary>
        public long CommandCount => Interlocked.Read(ref _commands);

        /// <summary>读 worker 数（1 = 单 worker，与 P0 同构）</summary>
        public int ReadWorkerCount => _readWorkers;

        /// <summary>排队等待的平均微秒数（入队 → 开始执行）</summary>
        public double AverageQueueWaitMicroseconds => AverageMicroseconds(ref _queueWaitTicks);

        /// <summary>执行的平均微秒数（开始执行 → 出结果，含缓存查找与回源）</summary>
        public double AverageExecMicroseconds => AverageMicroseconds(ref _execTicks);

        /// <summary>观测到的队列深度峰值（≈ 发起端压进来的未完成命令数）</summary>
        public long PeakQueueDepth => Interlocked.Read(ref _peakQueueDepth);

        /// <summary>当前积压的命令数</summary>
        public long CurrentQueueDepth => Interlocked.Read(ref _queueDepth);

        /// <summary>W8.3：实际执行过的写回日志组数（测试/诊断用）</summary>
        public long WriteGroupsTotal => Interlocked.Read(ref _writeGroups);

        /// <summary>W8.3：按组提交的写命令总数（测试/诊断用）</summary>
        public long GroupedWriteRecordsTotal => Interlocked.Read(ref _groupedWriteRecords);

        private double AverageMicroseconds(ref long ticksField)
        {
            long count = CommandCount;
            if (count <= 0) return 0;
            return Interlocked.Read(ref ticksField) * 1_000_000.0 / Stopwatch.Frequency / count;
        }

        #endregion

        #region SCSI 事件（转发内层）

        public event EventHandler<StandardInquiryEventArgs> OnStandardInquiry = delegate { };
        public event EventHandler<UnitSerialNumberInquiryEventArgs> OnUnitSerialNumberInquiry = delegate { };
        public event EventHandler<DeviceIdentificationInquiryEventArgs> OnDeviceIdentificationInquiry = delegate { };

        #endregion
    }
}
