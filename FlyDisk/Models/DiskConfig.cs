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

using FlyDisk.Theming;

namespace FlyDisk.Models
{
    /// <summary>写回日志的处理指令（启动前预检由用户选择；W8.2-1 fail-closed）。</summary>
    public enum JournalDirective
    {
        /// <summary>未选择：若存在非空日志，引擎拒绝启动。</summary>
        None = 0,
        /// <summary>重放日志到源盘。</summary>
        Replay = 1,
        /// <summary>忽略并删除日志（界面必须完成二次强确认）。</summary>
        Ignore = 2,
        /// <summary>先终止本次启动，不动日志。</summary>
        Abort = 3,
    }

    /// <summary>
    /// **用户可手动修改**的配置（`%ProgramData%\FlyDisk\config.json`）。
    ///
    /// 划分标准：这个文件里的每一项，用户都可以直接编辑；程序维护的"上次选了哪块盘 / 确认状态 /
    /// 设备派生快照"一律不在这里，见 <see cref="AppState"/>。
    /// 文件带 schema 版本；版本不符会直接出厂重置（不迁移，Beta 阶段口径）。
    /// </summary>
    public class DiskConfig
    {
        /// <summary>配置格式版本；缺失 / 不符 ⇒ 出厂重置（见 <see cref="ConfigService"/>）</summary>
        public int SchemaVersion { get; set; }

        /// <summary>浅拷贝（字符串 / 值类型安全；列表按引用共享）。会话副本与 L2 校验都用它。</summary>
        public DiskConfig Clone() => (DiskConfig)MemberwiseClone();

        // ===== 运行期（不落盘）=====

        /// <summary>
        /// **运行期**块几何（不落盘）。由 `Form1.BuildSessionConfig` 按"该盘的 L2 条目 + 源盘扇区"算好后
        /// 随会话副本一起交给引擎与启动前预检；无法推导时由引擎按最小块自行兜底，可能为 null。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public BlockGeometry? RuntimeGeometry { get; set; }

        /// <summary>运行期：本次会话的 L2 缓存目录（由 Form1 按缓存卷 + 盘身份推导后填入）</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string SsdCachePath { get; set; } = string.Empty;

        /// <summary>
        /// **运行期**：本次会话的模式策略（不落盘）。由 `Form1.BuildSessionConfig` 在会话创建时
        /// 按该盘的 `DiskModes` 条目解析一次；P0-PR1 只用于诊断日志，PR2 起才由引擎消费。
        /// 无策略时由引擎回落安全模式。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public CachePolicy? RuntimePolicy { get; set; }

        /// <summary>
        /// **运行期**：启动预检里用户对非空写回日志作出的选择（W8.2-1）。
        /// 默认 <see cref="JournalDirective.None"/>；引擎发现非空日志而这里没有明确选择时
        /// **fail-closed 拒绝启动**，绝不静默重放。不写 config.json。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public JournalDirective JournalDirective { get; set; } = JournalDirective.None;

        /// <summary>
        /// **运行期**：定位残留 <c>wb.journal</c> 的候选卷（来自 L2 缓存卷）。不写 config.json。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<string> RuntimeJournalVolumes { get; set; } = new();

        /// <summary>
        /// **运行期**：额外的候选缓存目录（每个目录下直接找 wb.journal）。生产路径由卷 + 身份散列拼出目录；
        /// 该字段用于测试与显式目录定位，不写 config.json。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<string> RuntimeJournalCacheDirectories { get; set; } = new();

        // ===== 界面 =====

        /// <summary>
        /// 界面语言（支持 {zh-CN, en-US}）。空 = 尚未检测：
        /// 首次打开时按系统语言检测一次并写入（非中文系统 → en-US），此后以配置为准。
        /// </summary>
        public string Language { get; set; } = string.Empty;

        /// <summary>
        /// 停止加速成功后是否**对所有盘**自动联机（需求 2，默认关）。
        /// 关 = 现状：只有未使用 L2 的盘自动联机，用了 L2 的盘保持脱机（跨重启账本才敢采信）；
        /// 开 = 连用 L2 的盘也联机，代价是下次加速时这份缓存会被判过期、要先校验（界面会红字警告）。
        /// </summary>
        public bool AutoReonlineAfterStop { get; set; }

        // ===== 目标设备（iSCSI target）=====

        /// <summary>目标 IQN（发起程序里看到的目标名）</summary>
        public string TargetIqn { get; set; } = "iqn.flydisk:acceleration-disk";

        /// <summary>监听地址。默认只监听回环（127.0.0.1）：本程序是单机形态，不把盘暴露到网络</summary>
        public string ListenAddress { get; set; } = "127.0.0.1";

        /// <summary>监听端口（iSCSI 标准端口 3260）</summary>
        public int ListenPort { get; set; } = 3260;

        // ===== 双模式（每盘）=====

        /// <summary>
        /// **每块盘**的模式配置（`DiskModeConfig`）：盘身份 + safe/speed + 日志写回 + 写回窗口。
        /// 没有条目的盘 = 安全模式；程序不会为未配置的盘自动写条目。
        /// 旧 config.json 没有这个字段 ⇒ 空列表 ⇒ 全部安全模式；**不升 SchemaVersion**。
        /// </summary>
        public List<DiskModeConfig> DiskModes { get; set; } = new();

        // ===== L1 内存缓存 =====

        /// <summary>是否启用内存缓存（关闭后仅透传）</summary>
        // 2026-12-19 减法版：恢复默认开启（此前 fork 的 L1 方案 A 曾默认关闭）。
        public bool EnableMemoryCache { get; set; } = true;

        /// <summary>
        /// 是否允许启动后预热：把 L2 中访问频次 ≥2 的块读回 L1（**默认不读源盘**）。
        /// 只有极速模式的盘会真正启用；安全模式始终不预热。独立于 L2 开关。
        /// </summary>
        // 减法版强制安全模式 ⇒ 预热实际不会运行（配置字段保留，供将来恢复极速档时使用）。
        public bool EnablePreheat { get; set; } = false;

        /// <summary>预热开始前的延迟（秒）：避开登录/启动高峰。0 = 立即开始。</summary>
        public int PreheatDelaySeconds { get; set; } = 10;

        /// <summary>预热限速（MB/s，10 进制）；0 = 不预热（当作总开关关闭）。</summary>
        public int PreheatRateMBps { get; set; } = 100;

        /// <summary>开始淘汰的系统内存占用比例（达到后不再扩池，改为按 LRU 回收最冷的块）</summary>
        public double EvictionThreshold { get; set; } = 0.8;

        /// <summary>停止缓存的系统内存占用比例（越过该水位后不再接纳新数据）</summary>
        public double StopCachingThreshold { get; set; } = 0.9;

        /// <summary>
        /// L1 的**硬上限**（字节）。**0 = 自动**（物理内存的 25%，最低 256 MiB）；
        /// **-1 = 不设硬上限**，只按 <see cref="EvictionThreshold"/> / <see cref="StopCachingThreshold"/> 水位；
        /// 正数 = 用户指定的上限。旧配置没有该字段 ⇒ 0 ⇒ 自动 25%，避免 L1 一路吃到系统内存 90%。
        /// </summary>
        public long L1MaxBytes { get; set; }

        /// <summary>淘汰时间轮窗口（秒）：超过该窗口未被命中的块归入"冷尾"，优先被淘汰</summary>
        public int EvictionWindowSeconds { get; set; } = 3600;

        /// <summary>淘汰宽限（秒）：只淘汰至少"老了"这么多秒的块，给正在读的请求让路</summary>
        public int EvictionGraceSeconds { get; set; } = 2;

        /// <summary>单次淘汰摘除的块数（按需触发，摘出的槽位由后续回填复用）</summary>
        public int EvictionBatchBlocks { get; set; } = 256;

        // ===== SSD 二级缓存（L2）=====

        /// <summary>默认 L2 容量上限：8 GiB</summary>
        public const long DefaultL2MaxBytes = 8L * 1024 * 1024 * 1024;

        /// <summary>是否启用 SSD 二级缓存（L2）。关闭时只用 L1 + 写透传。</summary>
        public bool EnableSsdCache { get; set; }

        /// <summary>L2 缓存卷（盘符根，如 "D:"；启用时为空 = 配置不完整，启动前拦截）</summary>
        public string SsdCacheVolume { get; set; } = string.Empty;

        /// <summary>L2 容量上限（字节，默认 8 GiB）</summary>
        public long SsdCacheMaxBytes { get; set; } = DefaultL2MaxBytes;

        /// <summary>L2 的 ghost 条目数相对 M 的倍率（默认 1.0；只存块号，无数据）</summary>
        public double SsdCacheGhostFraction { get; set; } = 1.0;

        /// <summary>
        /// L2 转入**保守**准入的占用率（默认 0.80）。"占用" =（数据槽 + 空洞槽）/ 容器槽数。
        /// 未达这条线时**激进**：回源块一律落位；达到后**保守**：只收 ghost 命中的块。
        /// </summary>
        public double SsdConservativeThreshold { get; set; } = 0.80;

        // ===== 诊断 =====

        /// <summary>
        /// 诊断开关：逐笔高频痕迹是否落盘。默认 false；失败 / 探针行始终落盘。
        /// </summary>
        public bool TraceFileLogging { get; set; } = false;

        /// <summary>W8.2-6：正常停止 drain 写回缓冲的单轮超时（毫秒，默认 60 s，可配置）。</summary>
        public int DrainTimeoutMs { get; set; } = 60000;

    }
}
