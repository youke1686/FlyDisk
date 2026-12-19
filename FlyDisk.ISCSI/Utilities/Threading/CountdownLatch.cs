/* Copyright (C) 2016-2020 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.Threading;

namespace Utilities
{
    /// <summary>
    /// 计数锁存器：Add/Increment 增加在途数量，Decrement 减少；WaitUntilZero 等到计数归零。
    ///
    /// FlyDisk：计数与等待状态统一由 <see cref="_sync"/> 保护，不再使用独立 EventWaitHandle ——
    /// 旧实现把 int 计数与 ManualResetEvent 分开更新，会出现 Add(0) 把门关上、Decrement 与 Add
    /// 交错时提前放行等竞态（详见代码审查报告）。
    /// </summary>
    public class CountdownLatch
    {
        private readonly object _sync = new object();
        private int _count;

        public CountdownLatch()
        {
        }

        public void Increment()
        {
            Add(1);
        }

        public void Add(int value)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            if (value == 0)
            {
                // 空批次是合法的无操作，绝不能改变锁存器状态。
                return;
            }

            lock (_sync)
            {
                _count = checked(_count + value);
            }
        }

        public void Decrement()
        {
            lock (_sync)
            {
                if (_count <= 0)
                {
                    throw new InvalidOperationException("Count must be greater than or equal to 0");
                }

                _count--;
                if (_count == 0)
                {
                    Monitor.PulseAll(_sync);
                }
            }
        }

        public void WaitUntilZero()
        {
            lock (_sync)
            {
                while (_count != 0)
                {
                    Monitor.Wait(_sync);
                }
            }
        }

        /// <summary>
        /// 等计数归零，最多等 <paramref name="timeoutMs"/> 毫秒。
        ///
        /// FlyDisk 增量：上游的 WaitUntilZero() 没有超时，一条永不返回的 SCSI 命令会把
        /// 登出/连接释放线程永久挂住——表现就是“停止加速”一直卡在登出。返回 false = 超时。
        /// </summary>
        public bool WaitUntilZero(int timeoutMs)
        {
            if (timeoutMs < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            }

            lock (_sync)
            {
                long deadline = Environment.TickCount64 + timeoutMs;
                while (_count != 0)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                    {
                        return false;
                    }

                    Monitor.Wait(_sync, (int)Math.Min(remaining, int.MaxValue));
                }

                return true;
            }
        }
    }
}
