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

namespace FlyDisk.Models
{
    /// <summary>
    /// **程序本地状态**（`%ProgramData%\FlyDisk\state.json`）：确认标记、上次选盘等。
    /// 理论上用户不应手动修改；文件被删 / 改坏只会让程序重新确认一次或忘记上次选择，不损坏任何磁盘数据。
    /// </summary>
    public sealed class AppState
    {
        /// <summary>状态格式版本；缺失 / 不符 ⇒ 重置状态</summary>
        public int SchemaVersion { get; set; }

        /// <summary>是否已确认**使用前请知悉**</summary>
        public bool WarningAccepted { get; set; }

        /// <summary>W8.2-6：最近一次停止时被放弃的已确认写（双写冻结 / drain 超时强制停止）。</summary>
        public int LastDroppedBlocks { get; set; }
        public long LastDroppedBytes { get; set; }
        public string LastDroppedUtc { get; set; } = string.Empty;
        public string LastDroppedReason { get; set; } = string.Empty;

        /// <summary>上次选择的那块物理盘的**身份串**（只用于选盘框预选）</summary>
        public string PhysicalDiskIdentity { get; set; } = string.Empty;
    }
}
