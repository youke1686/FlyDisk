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
            /// <summary>入队那一刻已经入队了几条非读命令（读要等它们全部完成）</summary>
            public long WritesEnqueuedBefore;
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

            public void Stop()
            {
                _stopped = true;
                // 叫醒所有 worker（数量有限，多放几个名额没有副作用：醒来发现队列空且已停就退出）
                _available.Release(64);
            }
        }

        private readonly VirtualSCSITarget _inner;
        private readonly CommandQueue _readQueue = new CommandQueue();
        private readonly CommandQueue _serialQueue = new CommandQueue();
        private readonly List<Thread> _workers = new List<Thread>();
        private readonly int _readWorkers;

        // 计时
        private long _commands;
        private long _queueWaitTicks;
        private long _execTicks;
        private long _queueDepth;
        private long _peakQueueDepth;

        // read-after-write 栅栏
        private readonly object _writeGate = new object();
        private long _writesEnqueued;
        private long _writesCompleted;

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

            Thread serial = new Thread(ProcessSerialQueue)
            {
                IsBackground = true,
                Name = "FlyDisk.ScsiSerial",
            };
            _workers.Add(serial);
            serial.Start();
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

        /// <summary>
        /// 入队（由接收线程调用——**单线程**，所以这里的顺序就是 CmdSN 顺序）。
        /// 读与"其余"分流；读要记住自己前面排了几条非读命令，执行前等它们完成。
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
                item.WritesEnqueuedBefore = Volatile.Read(ref _writesEnqueued);
                _readQueue.Enqueue(item);
            }
            else
            {
                // A-2a：栅栏计数只由写推进（控制命令以后搬到别的 worker 不会让读白等）
                if (IsWriteCommand(commandBytes)) Interlocked.Increment(ref _writesEnqueued);
                _serialQueue.Enqueue(item);
            }
        }

        /// <summary>读 worker：等它前面的非读命令全部完成，再执行</summary>
        private void ProcessReadQueue(int index)
        {
            while (true)
            {
                WorkItem? item;
                if (!_readQueue.TryDequeue(out item) || item == null) return;

                WaitForWritesBefore(item.WritesEnqueuedBefore);
                ExecuteOne(item);
            }
        }

        /// <summary>串行 worker：写、FLUSH、以及其它一切非读命令，严格 FIFO</summary>
        private void ProcessSerialQueue()
        {
            while (true)
            {
                WorkItem? item;
                if (!_serialQueue.TryDequeue(out item) || item == null) return;

                ExecuteOne(item);

                if (IsWriteCommand(item.CommandBytes))
                {
                    lock (_writeGate)
                    {
                        _writesCompleted++;
                        Monitor.PulseAll(_writeGate);
                    }
                }
            }
        }

        /// <summary>取一条、执行一条、回调一条（与库的 <c>ProcessCommandQueue</c> 同构）</summary>
        private void ExecuteOne(WorkItem item)
        {
            Interlocked.Decrement(ref _queueDepth);
            long begin = Stopwatch.GetTimestamp();
            Interlocked.Add(ref _queueWaitTicks, begin - item.EnqueuedTicks);

            byte[] response;
            SCSIStatusCodeName status;
            try
            {
                status = _inner.ExecuteCommand(item.CommandBytes, item.Lun, item.Data, out response);
            }
            catch (Exception ex)
            {
                // 与库的行为一致：这条线程上的异常会带走进程（上层只兜底 IOException /
                // ArgumentOutOfRangeException）。这里只补一条现场，然后原样抛出。
                LogService.DebugFile($"[W8.1] SCSI 命令执行异常（{ex.GetType().Name}）：{ex.Message}");
                throw;
            }

            Interlocked.Add(ref _execTicks, Stopwatch.GetTimestamp() - begin);
            Interlocked.Increment(ref _commands);
            item.Callback?.Invoke(status, response, item.Task!);
        }

        /// <summary>
        /// 等到"本读入队之前排进去的非读命令"全部执行完。
        /// 没有这条，读就可能越过它前面那条写，从缓存里拿到写之前的旧值（read-after-write 冒险）。
        /// </summary>
        private void WaitForWritesBefore(long writesEnqueuedBefore)
        {
            if (writesEnqueuedBefore <= 0) return;
            lock (_writeGate)
            {
                while (Volatile.Read(ref _writesCompleted) < writesEnqueuedBefore)
                {
                    Monitor.Wait(_writeGate, 1000);
                }
            }
        }

        /// <summary>放行所有在等写的读（只给停止/测试用，免得收尾时挂住）</summary>
        private void ReleaseWaitingReads()
        {
            lock (_writeGate)
            {
                _writesCompleted = Volatile.Read(ref _writesEnqueued);
                Monitor.PulseAll(_writeGate);
            }
        }

        /// <summary>停掉两条队列（**测试与受控收尾用**；正常停止流程不要调，见类注释）</summary>
        public void Stop()
        {
            ReleaseWaitingReads();
            _readQueue.Stop();
            _serialQueue.Stop();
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
