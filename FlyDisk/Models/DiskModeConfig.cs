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

namespace FlyDisk.Models
{
    #region 枚举

    /// <summary>加速模式：安全（数据优先）/ 极速（吞吐优先）。</summary>
    public enum CacheMode
    {
        /// <summary>写透传 + 保守读；未配置的盘默认走这里。</summary>
        Safe = 0,

        /// <summary>写回 + 激进读；由用户逐盘配置。</summary>
        Speed = 1,
    }

    /// <summary>
    /// 界面上的**三选一档位**（需求 7）。内部仍用「模式 + 掉电保护」两个字段表达，
    /// 这里只是把它们合成一个可读的档位，避免「模式」和「掉电保护」两个正交控件让用户猜。
    ///
    /// 对应关系：安全 = 写透传；极速 = RAM 写回（掉电丢 ≤ 写回窗口）；极速·断电保护 = 先写 wb.journal（需 L2）。
    /// </summary>
    public enum ModeTier
    {
        /// <summary>安全模式：写透传，ACK 即源盘</summary>
        Safe = 0,

        /// <summary>极速模式：RAM 写回，掉电丢最多一个写回窗口</summary>
        Speed = 1,

        /// <summary>极速模式（断电保护）：先落 L2 写回日志再确认，**需要该盘启用 L2**</summary>
        SpeedProtected = 2,
    }

    /// <summary>写策略：透传 / 延迟写回。</summary>
    public enum WritePolicy
    {
        /// <summary>写命令确认前已下发给源盘（现状）。</summary>
        WriteThrough = 0,

        /// <summary>写命令先进入内存或 SSD 日志，再由后台合并落盘（W6-2/W6-3 已实现）。</summary>
        Deferred = 1,
    }

    #endregion

    #region 每盘模式配置

    /// <summary>
    /// **每块盘**的模式配置（config.json 的 `DiskModes` 列表）。
    ///
    /// 没有条目的盘 = 安全模式（默认），启动时不会自动写入条目，避免配置膨胀。
    /// 身份串与 L2 配置同口径：`型号|序列号`（<c>PhysicalDiskHandle.DescribeIdentity</c>）。
    /// 盘换了（身份变）时旧条目保留但不再匹配；新盘仍走安全模式。
    /// </summary>
    public sealed class DiskModeConfig
    {
        /// <summary>写回窗口默认值（毫秒）；仅极速模式使用。</summary>
        public const int DefaultDeferredWindowMs = 2000;

        /// <summary>盘身份串（`型号|序列号`）——与 <c>PhysicalDiskHandle.DescribeIdentity</c> 同口径。</summary>
        public string DiskIdentity { get; set; } = string.Empty;

        /// <summary>模式字符串：`safe` | `speed`。非法值在解析时回落安全模式。</summary>
        public string Mode { get; set; } = "safe";

        /// <summary>
        /// 是否启用掉电保护（SSD 日志写回）。**仅极速模式且本次启用 L2 时有效**；
        /// 无 L2 的极速盘退化为纯内存写回（不能开掉电保护）。
        /// </summary>
        public bool JournalEnabled { get; set; } = true;

        /// <summary>写回窗口（毫秒），仅极速模式使用；解析时夹到 [500, 10000]。</summary>
        public int DeferredWindowMs { get; set; } = DefaultDeferredWindowMs;

        /// <summary>该盘启动后是否预热（仅极速模式且全局 EnablePreheat 开启时生效）。</summary>
        public bool PreheatEnabled { get; set; } = true;

        /// <summary>
        /// 解析成界面上的三档（需求 7）：安全 / 极速 / 极速·断电保护。
        /// **旧配置自动映射**：safe → 安全；speed + JournalEnabled → 极速·保护；speed → 极速。
        /// </summary>
        public ModeTier ResolveTier()
            => Resolve() != CacheMode.Speed ? ModeTier.Safe
               : JournalEnabled ? ModeTier.SpeedProtected : ModeTier.Speed;

        /// <summary>把三档写回「模式 + 掉电保护」两个字段（UI 只在确定时调用）。</summary>
        public void ApplyTier(ModeTier tier)
        {
            Mode = tier == ModeTier.Safe ? "safe" : "speed";
            JournalEnabled = tier == ModeTier.SpeedProtected;
        }

        /// <summary>该档位是否**必须**有可用的 L2（极速·断电保护要写 wb.journal 到 L2 卷上）。</summary>
        public static bool RequiresL2(ModeTier tier) => tier == ModeTier.SpeedProtected;

        /// <summary>逐字段深拷贝（全部是字符串 / 值类型，浅拷贝即深拷贝）——模式管理窗口在副本上编辑用。</summary>
        public DiskModeConfig Clone() => (DiskModeConfig)MemberwiseClone();

        /// <summary>
        /// 找到这块盘的配置条目；没有返回 null。
        /// **空身份 / 空列表 / 列表里的 null 元素都按"没有条目"处理**（用户手改 config.json 的容错）。
        /// </summary>
        public static DiskModeConfig? Find(List<DiskModeConfig>? list, string? identity)
        {
            if (list == null || string.IsNullOrEmpty(identity)) return null;

            foreach (DiskModeConfig? entry in list)
            {
                if (entry == null) continue;
                if (string.Equals(entry.DiskIdentity, identity, StringComparison.Ordinal)) return entry;
            }
            return null;
        }

        /// <summary>把 <see cref="Mode"/> 解析成枚举；非法 / 空值一律返回 <see cref="CacheMode.Safe"/>。</summary>
        public CacheMode Resolve() => TryParseMode(Mode, out CacheMode mode) ? mode : CacheMode.Safe;

        /// <summary>
        /// 解析模式字符串（大小写不敏感，允许首尾空白）。只认 `safe` / `speed`，
        /// **不**接受数字或其它枚举名——config.json 里写错就是写错，由调用方落诊断日志。
        /// </summary>
        public static bool TryParseMode(string? value, out CacheMode mode)
        {
            mode = CacheMode.Safe;
            if (string.IsNullOrWhiteSpace(value)) return false;

            switch (value.Trim().ToLowerInvariant())
            {
                case "safe":
                    return true;
                case "speed":
                    mode = CacheMode.Speed;
                    return true;
                default:
                    return false;
            }
        }
    }

    #endregion

    #region 会话策略

    /// <summary>
    /// 一次会话的**完整策略**——由该盘的模式 + 配置推导，引擎各层只认它，不再各自解释模式字符串。
    ///
    /// **解析时机**：`Form1.BuildSessionConfig` 在创建会话时解析一次，挂到
    /// `DiskConfig.RuntimePolicy`（不落盘）。PR2 由 `TargetService` 交给 L1/L2/读写路径；
    /// P3（W6-2）起 `CachedPhysicalDisk` 消费 `Write`：Deferred = RAM 写回，WriteThrough = 直接写源。
    /// </summary>
    public sealed class CachePolicy
    {
        /// <summary>写回窗口下限（毫秒）。</summary>
        public const int MinDeferredWindowMs = 500;

        /// <summary>写回窗口上限（毫秒）。</summary>
        public const int MaxDeferredWindowMs = 10000;

        /// <summary>加速模式。</summary>
        public CacheMode Mode { get; init; }

        /// <summary>
        /// 写策略。P3（W6-2）起由 `CachedPhysicalDisk` 消费：
        /// Deferred = 先确认到 RAM、按窗口落盘（极速模式）；WriteThrough = 每次写直接落源（安全模式）。
        /// 日志写回由 <see cref="JournalEnabled"/> 控制（W6-3，需该盘有 L2 缓存卷）。
        /// </summary>
        public WritePolicy Write { get; init; }

        /// <summary>本次会话是否真正使用 SSD 日志写回（仅极速 + 启用 L2 + 用户勾选）。</summary>
        public bool JournalEnabled { get; init; }

        /// <summary>写回窗口（毫秒）；安全模式为 0（不适用）。</summary>
        public int DeferredWindowMs { get; init; }

        /// <summary>
        /// L1 硬上限（字节，原样来自配置）：0 = 自动 25% 物理内存，-1 = 不设硬上限，正数 = 用户指定。
        /// 实际生效值由 <c>CacheService.ResolveL1MaxBytes</c> 结合物理内存算出。
        /// </summary>
        public long L1MaxBytes { get; init; }

        /// <summary>L1 开始淘汰的系统内存占用比例。</summary>
        public double EvictionThreshold { get; init; }

        /// <summary>L1 停止接纳新块的系统内存占用比例。</summary>
        public double StopCachingThreshold { get; init; }

        /// <summary>L2 转入保守准入的占用率。</summary>
        public double SsdConservativeThreshold { get; init; }

        /// <summary>L2 ghost 条目数相对 M 的倍率。</summary>
        public double SsdGhostFraction { get; init; }

        /// <summary>是否启用顺序流旁路（两种模式都开，D5）。</summary>
        public bool StreamBypass { get; init; }

        /// <summary>顺序流采样准入的间隔（每 N 块收 1 块）。</summary>
        public int StreamSampleEvery { get; init; }

        /// <summary>启动后是否预热（仅极速 + 全局开关 + 该盘条目开启）。</summary>
        public bool PreheatEnabled { get; init; }

        /// <summary>预热开始前延迟（秒）；关掉预热时为 0。</summary>
        public int PreheatDelaySeconds { get; init; }

        /// <summary>预热限速 MB/s；0 = 不预热。</summary>
        public int PreheatRateMBps { get; init; }

        /// <summary>是否启用 read-around 预读（仅极速）。</summary>
        public bool ReadAround { get; init; }

        /// <summary>read-around 的块数（仅极速；PR2 接入时按块大小与单次回源上限再夹取）。</summary>
        public int ReadAroundBlocks { get; init; }

        /// <summary>W8.2-6：正常停止 drain 写回缓冲的单轮超时（毫秒，默认 60 s）。</summary>
        public int DrainTimeoutMs { get; init; } = 60000;

        /// <summary>
        /// 按盘的模式条目推导策略。
        /// **无条目 / 非法模式（entry = null）⇒ 安全模式**；
        /// 安全模式复制 `config` 里的现有阈值，保证"安全模式 = 现状"；
        /// 极速模式使用设计 §3.2 的固定阈值。
        /// </summary>
        public static CachePolicy For(DiskModeConfig? entry, DiskConfig config)
        {
            if (entry == null || entry.Resolve() == CacheMode.Safe) return ForSafe(config);
            return ForSpeed(entry, config);
        }

        private static CachePolicy ForSafe(DiskConfig config) => new()
        {
            Mode = CacheMode.Safe,
            Write = WritePolicy.WriteThrough,
            JournalEnabled = false,
            DeferredWindowMs = 0,
            L1MaxBytes = config.L1MaxBytes,
            EvictionThreshold = config.EvictionThreshold,
            StopCachingThreshold = config.StopCachingThreshold,
            SsdConservativeThreshold = config.SsdConservativeThreshold,
            SsdGhostFraction = config.SsdCacheGhostFraction,
            StreamBypass = true,
            StreamSampleEvery = 8,
            PreheatEnabled = false,
            PreheatDelaySeconds = 0,
            PreheatRateMBps = 0,
            ReadAround = false,
            ReadAroundBlocks = 0,
            DrainTimeoutMs = Math.Clamp(config.DrainTimeoutMs <= 0 ? 60000 : config.DrainTimeoutMs,
                100, 3600000),
        };

        private static CachePolicy ForSpeed(DiskModeConfig entry, DiskConfig config)
        {
            // 0 / 负数 = 用户没填或旧配置缺字段 ⇒ 用默认 2 s；其余夹到 [500, 10000]。
            int requested = entry.DeferredWindowMs <= 0
                ? DiskModeConfig.DefaultDeferredWindowMs
                : entry.DeferredWindowMs;

            return new CachePolicy
            {
                Mode = CacheMode.Speed,
                Write = WritePolicy.Deferred,
                JournalEnabled = entry.JournalEnabled && config.EnableSsdCache,
                DeferredWindowMs = Math.Clamp(requested, MinDeferredWindowMs, MaxDeferredWindowMs),
                L1MaxBytes = config.L1MaxBytes,
                EvictionThreshold = 0.85,
                StopCachingThreshold = 0.95,
                SsdConservativeThreshold = 0.95,
                SsdGhostFraction = 2.0,
                StreamBypass = true,
                StreamSampleEvery = 16,
                PreheatEnabled = config.EnableMemoryCache && config.EnablePreheat && entry.PreheatEnabled && config.PreheatRateMBps > 0,
                PreheatDelaySeconds = Math.Clamp(config.PreheatDelaySeconds, 0, 3600),
                PreheatRateMBps = Math.Clamp(config.PreheatRateMBps, 0, 10000),
                ReadAround = true,
                ReadAroundBlocks = 32,
                DrainTimeoutMs = Math.Clamp(config.DrainTimeoutMs <= 0 ? 60000 : config.DrainTimeoutMs,
                    100, 3600000),
            };
        }
    }

    #endregion
}
