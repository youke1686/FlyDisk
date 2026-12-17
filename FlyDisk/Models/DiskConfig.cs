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
    /// 一块盘的 L2 配置（阶段 3 起）：每块盘自己的 L2 卷与容量上限。
    /// 同一条目且 <see cref="Enabled"/> = 这块盘参与 L2；停用只表示"本次不用 L2"，缓存文件保留。
    /// `CacheVolume` 为空或 `MaxBytes &lt;= 0` = 配置不完整，启动时会被拒绝
    /// （「L2 管理」允许先留空保存，但绝不静默当成"不启用"）。
    ///
    /// **只放用户可以手改的东西**：派生数据（设备身份散列、扇区快照）放在 <see cref="AppState"/>。
    /// </summary>
    public sealed class L2DiskConfig
    {
        /// <summary>盘身份串（`型号|序列号`）——与 <c>PhysicalDiskHandle.DescribeIdentity</c> 同口径</summary>
        public string DiskIdentity { get; set; } = string.Empty;

        /// <summary>
        /// 是否启用 L2。默认 true（旧 config.json 没有这个字段时保持原有行为）；
        /// false = 只用 L1，缓存文件与账本保留，但本次加速会让账本失效（启动前会询问）。
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>L2 缓存卷（存盘符，如 "D:"；空 = 不启用）</summary>
        public string CacheVolume { get; set; } = string.Empty;

        /// <summary>该盘的 L2 容量上限（字节）</summary>
        public long MaxBytes { get; set; } = DefaultMaxBytes;

        /// <summary>默认上限：8 GiB（回收条目时容器头读不出槽数就用它）</summary>
        public const long DefaultMaxBytes = 8L * 1024 * 1024 * 1024;

        /// <summary>
        /// 一个缓存块包含几个**逻辑扇区**（块字节数 = 该盘扇区大小 × 它）。
        /// **0 = 未设置**：按最小块（`ceil(4096 / 扇区)` 个扇区）处理——旧配置没有这个字段时即为此值，
        /// 512 扇区盘等价于 8、4Kn 盘等价于 1，与旧行为一致。
        /// 该值在「L2 管理」里维护：存在可识别容器后只读（块大小锁定）。
        /// </summary>
        public int SectorsPerBlock { get; set; }

        /// <summary>
        /// **运行期派生数据**（不写 config.json；由 <see cref="StateService"/> 从 state.json 灌入）：
        /// 设备身份散列，用于拼缓存目录名与匹配扫描结果。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public long OwnerHash { get; set; }

        /// <summary>
        /// **运行期派生数据**（不写 config.json；由 <see cref="StateService"/> 从 state.json 灌入）：
        /// 逻辑扇区大小快照，盘没接上时用于估算块大小。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public int BytesPerSector { get; set; }

        /// <summary>逐字段深拷贝（全部是字符串 / 值类型，浅拷贝即深拷贝）</summary>
        public L2DiskConfig Clone() => (L2DiskConfig)MemberwiseClone();

        /// <summary>找到这块盘的配置条目；没有返回 null</summary>
        public static L2DiskConfig? Find(List<L2DiskConfig> list, string diskIdentity)
        {
            if (string.IsNullOrEmpty(diskIdentity)) return null;
            foreach (L2DiskConfig entry in list)
            {
                if (string.Equals(entry.DiskIdentity, diskIdentity, StringComparison.Ordinal)) return entry;
            }
            return null;
        }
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

        /// <summary>运行期：本次会话是否使用 L2（由 Form1 按每盘 L2 条目解析后填入）</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool EnableSsdCache { get; set; }

        /// <summary>运行期：本次会话的 L2 缓存目录</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string SsdCachePath { get; set; } = string.Empty;

        /// <summary>运行期：本次会话的 L2 容量上限（字节）</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public long SsdCacheMaxBytes { get; set; } = L2DiskConfig.DefaultMaxBytes;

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
        /// **运行期**：定位残留 <c>wb.journal</c> 的候选卷（来自 L2Disks[].CacheVolume 与
        /// AppState.L2DiskSnapshots[].CacheVolume 去重）。不写 config.json。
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
        /// 主页底部是否显示「机械硬盘小知识」滚动提示（需求 5；默认开）。
        /// 关掉后那一块整体隐藏，也不再计时切换（见 <see cref="FlyDisk.TriviaRotation"/>）。
        /// </summary>
        public bool ShowTrivia { get; set; } = true;

        /// <summary>
        /// 外观模式：`system`（跟随系统，默认）/ `light`（浅色）/ `dark`（深色）。
        /// 启动时读取；设置页修改后立即生效并写回。旧配置没有这个字段 ⇒ system。
        /// </summary>
        public string ThemeMode { get; set; } = ThemeManager.ThemeModeSystem;

        /// <summary>
        /// 停止加速成功后是否**对所有盘**自动联机（需求 2，默认关）。
        /// 关 = 现状：只有未使用 L2 的盘自动联机，用了 L2 的盘保持脱机（跨重启账本才敢采信）；
        /// 开 = 连用 L2 的盘也联机，代价是下次加速时这份缓存会被判过期、要先校验（界面会红字警告）。
        /// </summary>
        public bool AutoReonlineAfterStop { get; set; }

        /// <summary>
        /// 是否在启动加速时用 iSCSI 发起端**自动登录**目标。
        /// 关闭后：引擎照常起 target / 建 LUN，但不做自动登录，由用户手动挂载。
        /// </summary>
        public bool EnableAutoIscsiLogin { get; set; } = true;

        /// <summary>
        /// **隐藏开关**：是否在"账本不可信"的提示里额外显示「无视风险启动」。
        ///
        /// 默认 false，界面**不提供**打开入口——必须手动编辑 config.json 才能开启；
        /// 开启后首次启动还会弹一次风险确认（见 <c>RiskBypassForm</c>）。
        /// 只对"盘启动时联机 / 计数变化 / 计数不可读"生效，不覆盖"上次没正常关服"。
        /// </summary>
        public bool AllowRiskBypass { get; set; }

        /// <summary>
        /// **隐藏开关（W8.1）**：是否启用并行 target 外壳 <c>ScsiParallelTarget</c>。
        ///
        /// W8.2-8（B-9）：默认 **true**（旧 config.json 缺该字段时也按 true 解析）。
        /// false ⇒ 回退到库的 <c>SCSITarget</c>（单 worker、与 W7 及以前逐行一致）。
        /// true ⇒ 走 FlyDisk 自己的外壳：读 N worker / 写 1 worker 严格 FIFO / 其余 1 worker，
        /// FLUSH 不进队列并等待写栅栏。
        ///
        /// 界面不提供入口，只能手改 config.json（与 <see cref="AllowRiskBypass"/> 同一口径）；
        /// 会话启动时读一次，运行中改不生效。
        /// </summary>
        public bool ParallelTarget { get; set; } = true;

        /// <summary>
        /// 【W8.1】读 worker 数（仅 <see cref="ParallelTarget"/> 打开时生效，夹到 [1, 16]）。
        /// 1 = 读也只有一条 worker（退化成"只拆锁、不并行命令"）；默认 4。
        /// </summary>
        public int ParallelWorkers { get; set; } = 4;

        /// <summary>
        /// 【W8.1】源盘并发请求数上限（仅 <see cref="ParallelTarget"/> 打开时生效）。
        /// 实际值 = min(本值, 块源自己声明的 <see cref="IBlockSource.MaxConcurrentIo"/>)；
        /// 本地同步句柄目前只声明 1，等 OVERLAPPED 通道池落地后才会真正用上大于 1 的值。
        /// </summary>
        public int ParallelIo { get; set; } = 8;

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
        // 2026-12-17 采用 L1 方案 A：默认关闭 L1 读缓存（仍保留 RAM 写回缓冲 / 写回日志 / L2）。
        public bool EnableMemoryCache { get; set; } = false;

        /// <summary>
        /// 是否允许启动后预热：把 L2 中访问频次 ≥2 的块读回 L1（**默认不读源盘**）。
        /// 只有极速模式的盘会真正启用；安全模式始终不预热。独立于 L2 开关。
        /// </summary>
        // L1 默认关闭后预热不再默认开启；用户手动启用 L1 + 预热时才生效。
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

        /// <summary>
        /// **每块盘各自的 L2 配置**：盘身份 + 该盘选的 L2 卷 + 容量上限 + 每块扇区数。
        /// 没有条目的盘 = 不启用 L2；条目存在但 `CacheVolume` 为空（或 `MaxBytes &lt;= 0`）= **配置不完整**，
        /// 启动前统一拦截，不会静默跳过。
        /// </summary>
        public List<L2DiskConfig> L2Disks { get; set; } = new();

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

        /// <summary>
        /// W8.2-4（B-1）：关机/注销时刷写克隆卷的预算（毫秒，默认 15 s，可配置）。
        /// 15 s 是给机械盘推完一次真实脏页积压的余量；0/负值按默认，夹到 [1 s, 60 s]。
        /// </summary>
        public int ShutdownFlushBudgetMs { get; set; } = 15000;
    }
}
