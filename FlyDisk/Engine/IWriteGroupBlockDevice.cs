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

namespace FlyDisk.Engine
{
    /// <summary>
    /// W8.3：把同一批 SCSI WRITE 合成一个写回日志组的块设备能力。
    /// 只对「极速 + 写回 + 写回日志」有意义；不支持/未启用时 ScsiParallelTarget 仍走逐条执行。
    /// Begin → 若干次 WriteSectors（只在内存里暂存整块）→ Commit（一次日志 fsync 后入缓冲）或 Abort。
    /// 三个调用必须成对：Commit/Abort 都会释放 Begin 持有的写序列化锁。
    /// </summary>
    internal interface IWriteGroupBlockDevice
    {
        bool WriteGroupEnabled { get; }
        void BeginWriteGroup();
        void CommitWriteGroup();
        void AbortWriteGroup();
    }
}
