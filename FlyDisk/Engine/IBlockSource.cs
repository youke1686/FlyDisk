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

namespace FlyDisk.Engine
{
    /// <summary>
    /// 块读取源：**缓存层与 LUN 后端只认这个接口**，不认底层实现细节。
    ///
    /// 当前唯一实现 = <see cref="PhysicalDiskHandle"/>（整盘脱机 + 独占 + 原始扇区）。
    /// 抽象出来的价值：缓存层 / L2 账本 / iSCSI target 都只依赖这一层，换块源不必动它们。
    ///
    /// 线程前提：调用方是库的 target 工作线程（每个 target 一个后台线程串行执行 SCSI 命令），
    /// 所以实现不必考虑并发读写。
    /// </summary>
    public interface IBlockSource : IDisposable
    {
        /// <summary>逻辑扇区大小（跟随源设备：512e 为 512，4Kn 为 4096）</summary>
        int BytesPerSector { get; }

        /// <summary>容量（字节）</summary>
        long SizeBytes { get; }

        /// <summary>按字节偏移读一段（调用方保证 [offset, offset+count) 落在源内且 count &gt; 0）</summary>
        void Read(long byteOffset, byte[] buffer, int bufferOffset, int count);

        /// <summary>按字节偏移写一段（调用方保证 [offset, offset+count) 落在源内且 count &gt; 0）</summary>
        void Write(long byteOffset, byte[] data, int dataOffset, int count);

        /// <summary>
        /// 允许**同时**有多少个在途请求（W8.1）。
        ///
        /// 默认 1 = 串行（现状：<see cref="PhysicalDiskHandle"/> 用一个文件指针 + 同步 ReadFile，
        /// 并发调用会互相踩指针）。
        /// 缓存层据此决定源盘并发闸的大小：闸门大小 = min(配置的 ParallelIo, 本值)。
        /// 只有真的支持并发（OVERLAPPED 通道池）的实现才返回大于 1。
        /// </summary>
        int MaxConcurrentIo => 1;
    }

    /// <summary>
    /// 块源的"身份与形状"——**缓存层需要的全部信息，不含读写能力**。
    ///
    /// 从 <see cref="PhysicalDiskInfo"/> 构造。
    /// 有了它，<c>CacheService</c> / <c>SsdCacheService</c> 就不必感知块源的具体形态——
    /// 而 L2 的"设备身份"与"账本是否可信"两条判据只依赖这几项事实。
    /// </summary>
    public sealed class BlockSourceInfo
    {
        /// <summary>设备型号（厂商 + 产品；参与身份计算，也是 INQUIRY 的上报来源）</summary>
        public string Model { get; init; } = string.Empty;

        /// <summary>序列号（VPD 页 0x80 的上报来源）</summary>
        public string SerialNumber { get; init; } = string.Empty;

        /// <summary>厂商串（仅用于 INQUIRY 上报）</summary>
        public string VendorId { get; init; } = string.Empty;

        /// <summary>产品串（仅用于 INQUIRY 上报）</summary>
        public string ProductId { get; init; } = string.Empty;

        /// <summary>固件版本串（仅用于 INQUIRY 上报）</summary>
        public string FirmwareRevision { get; init; } = string.Empty;

        /// <summary>容量（字节）</summary>
        public long SizeBytes { get; init; }

        /// <summary>逻辑扇区大小</summary>
        public int BytesPerSector { get; init; }

        /// <summary>
        /// **我们打开它之前**，它是否处于"对别的程序可见/可写"的状态。
        /// 这是"上次留下的 L2 账本是否可信"的判据：**为假才敢采信账本**（见 SsdCacheService 类注释）。
        /// = 打开该物理盘之前它是否联机。
        /// </summary>
        public bool WasOnline { get; init; }

        /// <summary>
        /// 可移动设备（USB / 1394 / SD / MMC，或介质可移动）。从 <see cref="PhysicalDiskInfo.IsRemovableDevice"/> 复制。
        /// UI 用它决定"只要用 L2 就必须每次启动校验、不给绕过"。
        /// </summary>
        public bool IsRemovableDevice { get; init; }

        /// <summary>
        /// 热插拔盘（不是可移动设备，但设备能在运行中拔下，典型是开了热插拔的 SATA 口）。
        /// UI 用它决定"盘原本联机时除校验 / 清空 / 中止之外，额外给「无视风险启动」"。
        /// </summary>
        public bool IsHotPlugDisk { get; init; }

        /// <summary>
        /// **允许在"盘原本联机"时装载账本**——只由界面在用户明确选了「无视风险启动」时置真，默认 <c>false</c>。
        ///
        /// 它是"用户知情后的一次性授权"，不是自动判定：引擎自己绝不替用户做这个决定
        /// （见 AGENTS.md §2.3 的职责边界）。为真时仍强制校验账本身份戳（上次是否正常关服）。
        /// </summary>
        public bool AllowOnlineLedger { get; init; }

        /// <summary>
        /// W8.2-3：界面预检已确认 L2 账本可信（计数器匹配）或用户已通过全量校验修好账本。
        /// 默认 false（fail-closed）：引擎遇到已有账本且本项为 false、且未显式风险接受时拒绝装载。
        /// </summary>
        public bool LedgerTrustEstablished { get; init; }

        /// <summary>由本地物理盘的只读信息构造</summary>
        public static BlockSourceInfo FromDisk(PhysicalDiskInfo info, bool wasOnline, bool allowOnlineLedger = false,
            bool ledgerTrustEstablished = false) => new()
        {
            Model = info.Model,
            SerialNumber = info.SerialNumber,
            VendorId = info.VendorId,
            ProductId = info.ProductId,
            FirmwareRevision = info.ProductRevision,
            SizeBytes = info.SizeBytes,
            BytesPerSector = info.BytesPerSector,
            WasOnline = wasOnline,
            IsRemovableDevice = info.IsRemovableDevice,
            IsHotPlugDisk = info.IsHotPlugDisk,
            AllowOnlineLedger = allowOnlineLedger,
            LedgerTrustEstablished = ledgerTrustEstablished
        };
    }
}
