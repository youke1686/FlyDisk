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
//
// 新增（2026-12-09，施工计划第 2 批）：SMART 原始页解析（展示用，不参与 L2 账本判据）。

using System;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine
{
    /// <summary>一条 SMART 属性（12 字节条目的解析结果）。</summary>
    public readonly struct SmartAttribute
    {
        /// <summary>属性 ID（如 0x05 = 重映射扇区数）</summary>
        public byte Id { get; init; }

        /// <summary>当前归一化值（厂商定义，通常 100 为最佳、越低越差）</summary>
        public byte Current { get; init; }

        /// <summary>最差归一化值</summary>
        public byte Worst { get; init; }

        /// <summary>原始值（6 字节小端；温度类取最低字节）</summary>
        public long Raw { get; init; }
    }

    /// <summary>
    /// 一次 SMART 读取的展示结果。**只用于界面展示**（主页温度卡片 / SMART 信息窗口），
    /// 不参与「L2 账本是否可信」的判据（那条判据只认 <see cref="SmartCounterReader"/> 的 0xF1 计数）。
    /// </summary>
    public sealed class SmartInfo
    {
        /// <summary>是否读到了可用数据（读不到 = 桥/盘不支持，不是错误）</summary>
        public bool Valid { get; init; }

        /// <summary>温度（℃）；读不到为 null（有的桥不转发温度属性）</summary>
        public int? TemperatureCelsius { get; init; }

        /// <summary>重映射扇区数（0x05 原始值；&gt;0 说明盘已用备用扇区顶替坏道）</summary>
        public long ReallocatedSectors { get; init; }

        /// <summary>当前待映射扇区数（0xC5；&gt;0 说明有扇区读不稳定、随时可能变坏道）</summary>
        public long PendingSectors { get; init; }

        /// <summary>脱机无法校正扇区数（0xC6；&gt;0 说明已有读不出来的扇区）</summary>
        public long UncorrectableSectors { get; init; }

        /// <summary>通电时间（小时，0x09 原始值）</summary>
        public long PowerOnHours { get; init; }

        /// <summary>全部属性（按 ID 升序，与页内顺序一致）</summary>
        public List<SmartAttribute> Attributes { get; init; } = new();

        /// <summary>是否出现坏道类迹象（调用方据此把"状态"标成警告色）</summary>
        public bool HasBadSectors => ReallocatedSectors > 0 || PendingSectors > 0 || UncorrectableSectors > 0;

        /// <summary>读不到时的空结果</summary>
        public static SmartInfo Empty { get; } = new();
    }

    /// <summary>
    /// 解析 ATA SMART READ DATA 的 512 字节原始页（见 <see cref="SmartCounterReader.TryReadSmartPage"/>）。
    ///
    /// 布局（ATA8-ACS）：字节 0-1 = 版本，之后是 30 条 12 字节属性：
    /// <c>[0]=ID</c>、<c>[1..2]=状态标志</c>、<c>[3]=当前值</c>、<c>[4]=最差值</c>、<c>[5..10]=原始值（小端）</c>。
    /// **阈值不在这页里**（阈值要另发 SMART READ THRESHOLDS 命令），这里不显示阈值。
    /// </summary>
    public static class SmartInfoReader
    {
        /// <summary>SMART 页长度（ATA 固定 512 字节）</summary>
        public const int PageBytes = 512;

        /// <summary>属性区起点 / 终点：第 2 字节起，30 条 12 字节属性到第 361 字节</summary>
        private const int AttributesStart = 2;
        private const int AttributesEnd = 362;
        private const int AttributeBytes = 12;

        public const byte AttrReallocated = 0x05;
        public const byte AttrPowerOnHours = 0x09;
        public const byte AttrAirflowTemperature = 0xBE;
        public const byte AttrTemperature = 0xC2;
        public const byte AttrPendingSectors = 0xC5;
        public const byte AttrUncorrectable = 0xC6;

        /// <summary>用句柄读一页并解析；读不到返回 false（<paramref name="info"/> = <see cref="SmartInfo.Empty"/>）。</summary>
        public static bool TryRead(SafeFileHandle handle, out SmartInfo info, string context = "")
        {
            info = SmartInfo.Empty;
            if (!SmartCounterReader.TryReadSmartPage(handle, out byte[] page, context)) return false;

            info = Parse(page);
            return info.Valid;
        }

        /// <summary>
        /// 解析一页原始数据（纯函数，便于直接测）。一条非零属性都没有时返回 <see cref="SmartInfo.Empty"/>。
        /// </summary>
        public static SmartInfo Parse(byte[] page)
        {
            if (page == null || page.Length < AttributesEnd) return SmartInfo.Empty;

            var attributes = new List<SmartAttribute>(30);
            int? temperature = null;
            long reallocated = 0, pending = 0, uncorrectable = 0, powerOnHours = 0;

            for (int i = AttributesStart; i + AttributeBytes <= AttributesEnd; i += AttributeBytes)
            {
                byte id = page[i];
                if (id == 0) continue;

                long raw = 0;
                for (int b = 0; b < 6; b++)
                {
                    raw |= (long)page[i + 5 + b] << (8 * b);
                }

                attributes.Add(new SmartAttribute
                {
                    Id = id,
                    Current = page[i + 3],
                    Worst = page[i + 4],
                    Raw = raw,
                });

                switch (id)
                {
                    case AttrTemperature:
                    case AttrAirflowTemperature:
                        // 温度类属性的原始值低字节就是摄氏度（高字节通常是历史最高温度）
                        if (temperature == null && page[i + 5] > 0) temperature = page[i + 5];
                        break;
                    case AttrReallocated:
                        reallocated = raw;
                        break;
                    case AttrPendingSectors:
                        pending = raw;
                        break;
                    case AttrUncorrectable:
                        uncorrectable = raw;
                        break;
                    case AttrPowerOnHours:
                        // 0x09 的原始值有三种口径（小时 / 分钟 / 秒）；常见是小时，直接按小时显示
                        powerOnHours = raw;
                        break;
                }
            }

            if (attributes.Count == 0) return SmartInfo.Empty;

            return new SmartInfo
            {
                Valid = true,
                TemperatureCelsius = temperature,
                ReallocatedSectors = reallocated,
                PendingSectors = pending,
                UncorrectableSectors = uncorrectable,
                PowerOnHours = powerOnHours,
                Attributes = attributes,
            };
        }
    }
}
