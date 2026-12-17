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
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DiskAccessLibrary;
using FlyDisk.Localization;
using FlyDisk.Models;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine
{
    /// <summary>
    /// SSD 二级缓存（L2）——跨重启存活的块缓存。**淘汰结构 = 单条 M 环（FIFO-reinsertion）+ ghost**
    /// （2026-09-30 改造：原 S3-FIFO 的三段结构里 **S 队列已删除**，理由见 `后续待办.md` 第五节）。
    /// 一句话理由：S 队列的"一次性访问过滤"职责 **L1 已经在做**（L1 的准入就是 S 的准入、L1 的 LRU 淘汰
    /// 就是从 S 出队），L2 再放一个 S 只是把同一件事做第二遍，而且它拿到的输入是"每次访问"而不是
    /// "L1 装不下"——真正的信号淹掉之后，S 长期满溢、M 饿死。
    ///
    /// 设计见 `关于内存缓存的进一步讨论.md` §7（该章已按上述改造更新）。与阶段一的差别只有一个：
    /// **键从"路径 + 文件内块号"换成"全局块号"**（`LBA / SectorsPerBlock`），于是整张文件表消失、
    /// 失效退化成块区间失效。容器、身份戳、空洞机制、账本原子替换**逐行保留**。
    ///
    /// 读本文件前必须知道七条前提：
    /// 1. **只服务读**：L2 里的数据是"源盘读取时的写穿副本"，永不对源盘写回；源盘写入走"透传 + 失效"。
    /// 2. **准入的唯一入口是"回源读到整块"**（<see cref="Insert"/>）：L1 命中对 L2 **完全静默**——
    ///    那个块 L1 服务得了，L2 既不必留它、也不必记它的频次。旧版在这里调 `Touch` 把"L1 命中的块"
    ///    也灌进 L2，正是 S 长期满溢、M 只剩千余块的原因（实测数字见 `后续待办.md` 第五节）。
    /// 3. **跑在 target 工作线程内**（库里每个 target 一个后台线程串行执行 SCSI 命令）：块读写与淘汰都在
    ///    同一线程上完成，因此本类的表**不需要加锁**；统计只读 Interlocked 计数器。
    ///    索引刷盘只在停服时做一次（那时 target 已停），所以它也不参与并发。
    /// 4. **持久化只认"干净关服"**：容器头部第 0 页存一个身份戳，**每次开机都换一个新的并落盘**；
    ///    索引只在停服那一次写出（内含当前身份戳）。于是「索引里的戳 == 容器里的戳」
    ///    ⟺ 上次走到了停服那一步 ⟺ 上次是正常关闭。掉电/强杀/崩溃 ⇒ 戳对不上 ⇒ **整层作废**
    ///    （脏即弃，绝不尝试修复）。因此运行期完全不碰盘，没有"周期性全量快照"带来的停顿；
    ///    代价是异常终止会白白丢掉整层缓存（缓存的代价，不是数据的代价）。
    /// 5. **空洞机制**：失效的槽位不能从 FIFO 环中间删除，只能标记为空洞、等弹到它时顺手回收；
    ///    空洞的槽位要等环上条目被弹出才回到空闲栈——这条不变量保证"同一个槽同时坐两个环条目"不可能发生。
    /// 6. ★ **账本是否可信（阶段二新增，也是本层最要紧的判据）**：
    ///    阶段一靠"源文件签名（大小 + 最后写入时间）"判断账本里的每个文件有没有变过；块设备下没有文件，
    ///    这个判据整段消失。取而代之的是**设备级判据**：打开这块盘时它**原本就是脱机**的。
    ///
    ///    为什么这条能成立：本程序把盘"占为己有"——启动时整盘脱机（属性**持久化**）、停止时不联机
    ///    （见 <see cref="PhysicalDiskHandle"/> 类注释）。于是"盘是脱机的"就等价于"从上次运行到现在，
    ///    没有任何程序能写它"，账本自然不会过期；反过来，只要盘是联机的（用户手动联机了，或它被拿到
    ///    别的机器 / 双系统里用过），账本一律**不采信**——**宁可丢缓存，不可返回陈旧块**（那会让 NTFS 读到
    ///    别人的数据，属于卷损坏级事故）。唯一的放行是用户对热插拔盘明确选「无视风险启动」（见下）。
    ///
    ///    **本层防不住的两类"离线修改"（如实登记，与 PrimoCache 文档所述同类问题）**：
    ///    ① 用户手动把盘联机 → 改了数据 → 自己再脱机：全程没有"联机状态可被我们观测到"的时机；
    ///    ② 把盘接到另一台电脑或另一个操作系统上改写：本机 Windows 里那条"脱机属性"记录根本不会变。
    ///    这两类只能靠用户自觉规避（与 PrimoCache"离线修改"的免责口径一致）。
    ///
    ///    **可移动设备 / 热插拔盘怎么处理，全在 UI 的启动前预检里**（2026-10-27）：
    ///    可移动设备（USB / 1394 / SD / MMC）**每次启动都必须校验**；热插拔盘在"盘原本联机"时
    ///    额外给「无视风险启动」（用户选它才把 <see cref="BlockSourceInfo.AllowOnlineLedger"/> 置真）；
    ///    "上次没正常关服（身份戳不符）"对所有类型都**不给绕过**。本层只认这个授权标记，不按类型自行放行。
    ///
    /// 7. ★ **容器不是预分配的**（2026-10-11 起）：它在磁盘上只占"真正用到的部分"——启动时最多一个头部块，
    ///    随写入**按 Slab（64 MB = 16384 槽）整块增长**；扩展时用 `SetFileValidData` 免掉文件系统的零填充
    ///    （该卷不支持 VDL 语义 / 特权不可用 ⇒ 本会话门闩回退纯 `SetLength`；扩展失败只关"扩容"、**不停用 L2**）。
    ///    容量变化（上次容器槽数 ≠ 本次配置）**缩放保留**、由 UI 在启动前确认。容器长度不再等于整容量，
    ///    因此**只保证"覆盖已用到的槽"**。详见 `docs/L2容器按需增长与容量缩放_设计.md`。
    ///
    /// 8. ★ **账本只有"装载"与"报错"两种结局，绝不静默重建**（2026-10-11 起，约定见 AGENTS.md §2.3）：
    ///    凡是"要不要清掉 / 要不要校验 / 要不要缩放"的判定与询问**全部在 UI 的启动前预检里**
    ///    （`Form1.PrepareL2BeforeStart`）——引擎只做加速。所以本层：**确实没有账本**（容器与索引都不存在）
    ///    时新建空缓存；**其余任何不自洽**（文件不成对 / 不属于本盘 / 盘原本联机 / 身份戳不符）
    ///    一律抛 <see cref="L2LedgerUnusableException"/> 终止启动，让用户看见、由预检去问怎么办。
    /// </summary>
    public sealed class SsdCacheService : IDisposable
    {
        #region 常量

        // 块大小 / Slab 大小 / 每 Slab 槽数不再是编译期常量：由 Models.BlockGeometry 按"源盘扇区 × 该盘 L2 条目"
        // 推导（见 docs/可变缓存块大小与扇区对齐_设计与决策.md）。非 2 幂块（4160 / 4224）下 64 MiB 除不尽，
        // Slab 只能取"装得下整数个块"的字节数（每个 Slab 浪费不足一个块），槽偏移公式保持不变。

        // 容器头部：占一个块（长度 = BlockSize），存"身份戳 + 设备身份"。
        // 格式常量与读写统一在 <see cref="L2LedgerFormat"/>（不再在本文件手写偏移）。
        private const uint CONTAINER_MAGIC = L2LedgerFormat.ContainerMagic;
        private const int CONTAINER_VERSION = L2LedgerFormat.ContainerVersion;
        private const int CONTAINER_HASH_LEN = L2LedgerFormat.ContainerHashLen;

        private const uint INDEX_MAGIC = L2LedgerFormat.IndexMagic;
        private const int INDEX_VERSION = L2LedgerFormat.IndexVersion;
        private const int INDEX_HEADER_SIZE = L2LedgerFormat.IndexHeaderSize;
        private const int INDEX_HEADER_HASH_OFFSET = L2LedgerFormat.IndexHeaderHashOffset;

        // M 的"激进/保守"分界：可用槽位（_freeCount）占槽位总数低于保留量时，只收 ghost 命中的块。
        // 阈值本身是配置项（DiskConfig.SsdConservativeThreshold，占用率形态），这里只说明**为什么用 _freeCount 判**：
        // **必须用 _freeCount 而不是 _usedSlots**：作废产生的空洞在 _usedSlots 上已经不计数，但那些槽
        // 要等 FIFO 环弹到它才回空闲栈，是拿不回来的（见 后续待办.md 第五节）。

        private const byte FREQ_MASK = 0x03;               // 每块 2 bit 访问计数（0..3）
        private const int MAX_FREQ = 3;

        // 容量下限 = 1 个 Slab（约 64 MiB）。容量必须**规整为整 Slab**，否则"整块增长"的批次边界不干净；
        // 设置界面本来就是整 GiB，所以这条对用户可选值无影响（见设计文档 §4 D1）。
        // **不设容量字节上限**：容量只受缓存卷可用空间（预留 MIN_KEEP_FREE_BYTES）与下面的槽数存储上限约束。
        // 槽数上限只为避免 int 溢出与"根本分配不出来"的数组（1<<30 槽），**不是容量策略**；
        // 「较大 ⇒ 启动警告 / 过大 ⇒ 拒绝启动」这两档阈值另行设计（见 TODO「L2 容量上限改为槽位数上限」）。
        private const int MAX_SLOT_COUNT = 1 << 30;
        /// <summary>ghost 条目数硬上限（与 slot 上限同量级，防止 4× ghost 把 int 溢出）。</summary>
        private const int MAX_GHOST_COUNT = 1 << 30;
        // 为**缓存盘**保留的最小空闲空间（1 GiB）。SSD 快满时读写速度**可能明显变慢**，留一段空闲是保证
        // 加速运行流畅的必要条件，也顺带避免卷被缓存容器填满。UI 在"夹取警告"里会说明这一点。
        private const long MIN_KEEP_FREE_BYTES = 1L * 1024 * 1024 * 1024;
        private const int RING_SLACK = 4;                  // 环形缓冲余量，避免在边界上反复淘汰

        // 顺序流判定阈值：连续 N 块未命中才认为"这是扫描/顺序流"，开始按 1/N 采样准入。
        // 64 块 = 256 KiB @4K（评审报告 B2 的建议值）；小于它的连续读仍按普通随机路径处理。
        private const int StreamDetectBlocks = 64;

        /// <summary>为缓存盘保留的最小空闲空间（字节）——UI 在"夹取警告"里要说明这个数</summary>
        public static long KeepFreeBytes => MIN_KEEP_FREE_BYTES;

        /// <summary>
        /// 每块索引的**常驻内存开销估算**（字节）。用于设置界面把"容量预算"折算成内存代价。
        /// 与 <see cref="BlockGeometry.L2MetadataBytesPerBlock"/> 同源（后者供 UI 的 5% 自动规则使用）。
        /// </summary>
        public const int MetadataBytesPerBlock = BlockGeometry.L2MetadataBytesPerBlock;

        /// <summary>
        /// ghost 每条的额外常驻内存估算（字节）：HashSet 节点 + 环里的 8 B 块号。
        /// 58 B/块只覆盖槽数组与主索引，**不含 ghost**；W4 的启动内存守卫必须把它算进去。
        /// </summary>
        public const int GhostOverheadBytesPerEntry = 40;

        /// <summary>L2 索引常驻内存预算：物理内存的 10%。超过即拒绝启动，避免构造 ~25 GB 数组。</summary>
        public const double MemoryBudgetFraction = 0.10;

        /// <summary>估算 L2 常驻元数据内存（字节）；<paramref name="slotCount"/> / <paramref name="ghostCount"/> 都用 long 防溢出。</summary>
        public static long EstimateMemoryBytes(long slotCount, long ghostCount)
            => Math.Max(0, slotCount) * MetadataBytesPerBlock +
               Math.Max(0, ghostCount) * GhostOverheadBytesPerEntry;

        /// <summary>按 ghost 倍率估算；ghost 条目数上限同样先夹到 int 安全范围。</summary>
        public static long EstimateMemoryBytesFor(long slotCount, double ghostFraction)
        {
            long ghost = (long)Math.Ceiling(Math.Max(0, slotCount) * Math.Max(0, ghostFraction));
            return EstimateMemoryBytes(slotCount, Math.Min(ghost, MAX_GHOST_COUNT));
        }

        private const string ContainerFileName = "cache.dat";
        private const string IndexFileName = "index.bin";
        private const string IndexTempFileName = "index.tmp";
        private const string LockFileName = "cache.lock";

        /// <summary>
        /// 只读探测容器头时最多读多少字节。头字段全部集中在前 40 字节、其余为零，
        /// 因此读 4 KiB 前缀就能解析**任意块大小**（≤ 1 MiB）的容器头，启动预检不必知道块大小。
        /// </summary>
        private const int ContainerHeaderPeekBytes = 4096;

        #endregion

        #region 字段

        private readonly string _dir;              // 缓存目录（容器与索引都在这里）
        private readonly long _deviceIdentity;     // 被加速设备的身份（型号 + 容量 + 扇区大小 的散列）

        // ===== 块几何（本次会话的实际尺寸；见 Models.BlockGeometry）=====
        private readonly int _blockSize;
        private readonly int _slabBytes;
        private readonly int _slotsPerSlab;

        private readonly int _slotCount;           // 总槽位数
        private readonly int _mLimit;              // M 队列目标长度（= 全部槽位：S 删掉后整条环都归 M）
        private readonly int _ghostLimit;          // ghost 条目数上限
        private readonly int _fillingReserve;      // 激进期门槛：可用槽位 ≥ 它 ⇒ 回源块一律写 M
        private readonly double _conservativeOccupancy;  // 生效的保守线（占用率，已夹取）——供检查器画水位线

        // ===== 顺序流检测 / 采样准入（两种模式都开；目标端串行执行，故状态无需加锁）=====
        private readonly bool _streamBypass;
        private readonly int _streamSampleEvery;
        private long _streamLastBlock = -1;
        private int _streamRunLength;

        private FileStream? _container;
        private FileStream? _lockFile;             // 单实例锁（两个实例同时写容器会把索引写坏）
        private long _containerId;                 // 容器身份戳（写在容器头部，也写进索引）
        private long _containerBytes;              // 容器**当前长度**（按需增长后不再等于"整容量"）
        private L2SourceState _loadedSourceState;  // 上次干净停止时写下的源盘写入基线（装载时读出）
        private volatile bool _sfvdUnavailable;    // 门闩：该卷不支持 VDL 语义 / 特权不可用 ⇒ 本会话扩展不再免零填充
        private volatile bool _growthBlocked;      // 门闩：容器扩展失败（卷满）⇒ 本会话只停"扩容"，L2 继续服务已覆盖范围

        // ===== 每槽元数据（下标 = 槽号）=====
        // 阶段一这里是 (fileId, 文件内块号)；块设备下没有文件，只剩一个**全局块号**：
        // -1 = 该槽没有有效数据（空闲或空洞）
        private readonly long[] _slotBlockIndex;
        private readonly byte[] _slotFlags;        // freq(2bit) + 保留位

        // ===== 块索引：全局块号 → 槽号 =====
        private readonly Dictionary<long, int> _blocksByIndex = new();

        // ===== M 的 FIFO 环（环形缓冲，不需要链表指针）=====
        private readonly int[] _mRing;
        private int _mHead, _mCount;

        // ===== ghost 队列（只存块号，无数据）=====
        private readonly long[] _ghostRing;
        private readonly HashSet<long> _ghostSet = new();
        private int _ghostHead, _ghostCount;

        // ===== 空闲槽栈 =====
        private readonly int[] _freeStack;
        private int _freeCount;

        /// <summary>停服序列一旦置位，本层不再准入 / 不再失效（保证账本是一致快照，见 <see cref="Freeze"/>）</summary>
        private volatile bool _frozen;
        private volatile bool _failed;            // 运行期 IO 故障后停用整层，避免读取部分写入的数据
        private bool _persistLedger = true;
        public bool IsEnabled => _container != null && !_failed;

        // ===== 计数（供每秒统计快照跨线程读取：只读计数器，不遍历集合）=====
        private long _usedSlots;
        private long _holeSlots;
        private long _hitBlocks;
        private long _missBlocks;
        private long _writeBlocks;
        private long _fillBlocks;          // 其中来自"激进期"（可用槽位充足，回源块来者不拒）的部分
        private long _ghostPushBlocks;     // 新键被记进 ghost 的次数（"见过一个新块"）
        private long _evictMBlocks;
        private long _resurrectBlocks;     // 其中来自"ghost 命中（复活）"的部分
        private long _invalidatedBlocks;
        private long _writeUpdateBlocks;   // 写命中刷新（W1）：整块被写覆盖、且该块当时在 L2 中，就地刷成新数据
        private long _generation;
        private long _loadMs;
        private long _lastFlushMs;
        private readonly bool _loadedFromDisk;

        // ===== W9：append-only 元数据日志 + 检查点 =====
        private L2LedgerLog? _log;
        private long _checkpointLsn;
        private bool _checkpointPending;
        private long _dataBytesSinceBarrier;
        private const long DefaultCheckpointThresholdBytes = 64L * 1024 * 1024;
        private const int DataBarrierOpsThreshold = 4096;
        /// <summary>测试用：覆盖检查点阈值（字节）；测试结束应恢复 null。</summary>
        internal static long? CheckpointThresholdOverride;
        /// <summary>测试用故障注入钩子：参数为阶段名（append/barrier/checkpoint/log-reset）。</summary>
        internal static Action<string>? MetadataLogFaultHook;
        /// <summary>W9 统计：本次载入重放的日志记录数、丢弃的损坏/尾部记录数。</summary>
        public int ReplayedLogRecords { get; private set; }
        public int DroppedLogTailRecords { get; private set; }
        public long CheckpointLsn => _checkpointLsn;

        #endregion

        #region 构造与统计

        /// <param name="config">配置（用 SsdCachePath / SsdCacheMaxBytes）</param>
        /// <param name="policy">本次会话的模式策略（L2 保守线 / ghost 倍率 / 顺序流采样）</param>
        /// <param name="source">
        /// 块源的"身份与形状"（<see cref="BlockSourceInfo"/>）：本层从它取**设备身份**，
        /// 并用 <c>WasOnline</c> 判定账本可信度。**它不感知块源在本地还是远端**——
        /// 远端形态下这两项都由服务端捎过来（见 后续待办.md 第一节）。
        /// </param>
        /// <remarks>
        /// **账本在这里"要么装载、要么报错"，绝不静默重建**：所有"要不要清掉 / 要不要校验"的判定都在
        /// UI 的启动前预检里做完（见 AGENTS.md §2.3 的职责边界），引擎只在**确实没有账本**时新建空缓存。
        /// </remarks>
        /// <exception cref="L2LedgerUnusableException">
        /// 账本存在但不可用：不完整 / 不属于本盘 / 盘原本联机 / 上次未正常关服
        /// </exception>
        public SsdCacheService(DiskConfig config, BlockSourceInfo source, BlockGeometry geometry, CachePolicy policy)
        {
            _dir = Path.GetFullPath(config.SsdCachePath).TrimEnd('\\');
            _deviceIdentity = ComputeDeviceIdentity(source.Model, source.SerialNumber, source.SizeBytes, source.BytesPerSector);

            _blockSize = geometry.BlockSize;
            _slabBytes = geometry.SlabBytes;
            _slotsPerSlab = geometry.SlotsPerSlab;

            Directory.CreateDirectory(_dir);

            // 单实例锁：缓存丢了可以接受，但"被自己两个实例写坏"不可接受
            _lockFile = new FileStream(Path.Combine(_dir, LockFileName), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);

            try
            {
                _slotCount = ComputeSlotCount(_dir, config.SsdCacheMaxBytes, geometry);

                double ghostFraction = Clamp(policy.SsdGhostFraction, 0.0, 4.0);
                if (Math.Abs(policy.SsdGhostFraction - ghostFraction) > 1e-9)
                {
                    LogService.DebugFile(
                        $"SSD 二级缓存：ghost 倍率越界已夹取 {policy.SsdGhostFraction} → {ghostFraction}");
                }
                _mLimit = Math.Max(1, _slotCount);          // S 删掉后整条环都归 M
                // ghost 条目数先按 long 算再夹到 int 安全范围：1<<30 槽 × 4 倍会溢出 int。
                long ghostCount = (long)Math.Ceiling((double)_mLimit * ghostFraction);
                _ghostLimit = (int)Math.Clamp(ghostCount, 0, MAX_GHOST_COUNT);

                // W4：在分配任何大数组之前按“槽数组 + 主索引 + ghost”估常驻内存。
                // 超过物理内存的 10% 直接拒绝启动——极端配置（例如 1<<30 槽）会在这里被挡住，
                // 而不是等到 new long[_slotCount] 时 OOM / 长时间 GC。
                long estimatedMemory = EstimateMemoryBytes(_slotCount, _ghostLimit);
                if (SystemMemory.TryRead(out MemoryStatus mem))
                {
                    long budget = (long)(mem.TotalPhysicalBytes * MemoryBudgetFraction);
                    if (budget > 0 && estimatedMemory > budget)
                    {
                        throw new L2MemoryBudgetException(Locale.T("engine.l2.memoryBudget",
                            ServiceConstants.FormatBytes(estimatedMemory),
                            ServiceConstants.FormatBytes(budget),
                            _slotCount));
                    }
                }

                // 保守线（占用率）→ 保留量：占用 80% 与可用 20% 是同一个约束的两种说法。
                // 夹到 [0.50, 0.99]：低于 50% 会让 L2 几乎一直保守（学不动），等于 1.0 则退化成"永不保守"。
                double occupancy = Clamp(policy.SsdConservativeThreshold, 0.50, 0.99);
                if (Math.Abs(policy.SsdConservativeThreshold - occupancy) > 1e-9)
                {
                    LogService.DebugFile(
                        $"SSD 二级缓存：保守线越界已夹取 {policy.SsdConservativeThreshold} → {occupancy}");
                }
                _conservativeOccupancy = occupancy;
                _fillingReserve = Math.Max(1, (int)(_slotCount * (1.0 - occupancy)));

                // 顺序流采样：两种模式都开；安全 1/8、极速 1/16。0 / 负数按 1 处理（等于不采样）。
                _streamBypass = policy.StreamBypass;
                _streamSampleEvery = Math.Max(1, policy.StreamSampleEvery);

                _slotBlockIndex = new long[_slotCount];
                _slotFlags = new byte[_slotCount];
                Array.Fill(_slotBlockIndex, -1);
                _freeStack = new int[_slotCount];
                _mRing = new int[_mLimit + RING_SLACK];
                _ghostRing = new long[Math.Max(1, _ghostLimit)];

                long t0 = Environment.TickCount64;

                // **先看盘上到底有没有账本**：FileMode.OpenOrCreate 会凭空建出空文件，所以必须在打开之前看
                string containerPath = Path.Combine(_dir, ContainerFileName);
                string indexPath = Path.Combine(_dir, IndexFileName);
                bool hadContainer = File.Exists(containerPath) && new FileInfo(containerPath).Length > 0;
                bool hadIndex = File.Exists(indexPath);

                _container = new FileStream(containerPath, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.None);
                _containerBytes = _container.Length;

                // 容器**按需、按 Slab 整块增长**（见 docs/L2容器按需增长与容量缩放_设计.md §4 D2）：
                // 启动时只要求"至少有一个头部块、且头部可信"，**不再要求长度等于整容量**——这正是
                // "不再一次性初始化整个文件"、从而修掉"大 L2 启动卡住"的关键。
                long previousId = 0;
                int storedSlots = 0;
                bool containerReady = _containerBytes >= CONTAINER_HASH_LEN + 8 && TryReadContainerHeader(out previousId, out storedSlots);

                bool loaded;
                string logPath = Path.Combine(_dir, L2LedgerFormat.LogFileName);
                if (!hadContainer && !hadIndex)
                {
                    // **确实没有账本**：新建空缓存。这是引擎唯一允许"自动做"的动作——它不是回退，
                    // 只是"首次使用"的正常路径。W9：同时建立 v5 检查点与空日志。
                    ResetToEmpty("缓存目录是空的（首次使用）");
                    RotateContainerId();
                    _generation = 1;
                    _checkpointLsn = 0;
                    WriteCheckpointInternal(L2LedgerState.Clean, L2SourceState.Unknown, _generation, 0, rotateLog: true);
                    OpenLogForAppendOrThrow(new L2LogHeader
                    {
                        Generation = _generation, BaseLsn = 0, ContainerId = _containerId,
                        DeviceIdentity = _deviceIdentity, BlockSize = _blockSize, SlotCount = _slotCount,
                    }, createIfMissing: true);
                    AppendSessionStartOrThrow();
                    loaded = false;
                }
                else
                {
                    // **有账本就必须装得起来**：任何不自我一致一律**报错终止**，绝不静默重建。
                    if (!containerReady || !hadIndex)
                        throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerPartial"));

                    // 账本可信判据（见类注释第 6 条）：只有当"打开这块盘时它原本就是脱机"时，
                    // 才可能有人打包票说"上次运行之后没人写过它"。盘若是联机的，一律不采信。
                    if (source.WasOnline && !source.AllowOnlineLedger)
                        throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerUntrustedOnline"));

                    // W8.2-3：已有账本必须有界面预检的可信确认（计数器匹配 / 校验通过）或显式风险接受。
                    if (!source.LedgerTrustEstablished && !source.AllowOnlineLedger)
                        throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerUntrustedUnproven"));

                    int indexVersion = TryReadIndexFileVersion(indexPath);
                    if (indexVersion == L2LedgerFormat.IndexVersionV4)
                    {
                        // 旧 v4：先按旧逻辑装载（要求状态 Clean、戳一致），随后一次性迁移到 v5。
                        if (!TryLoadIndex(previousId, storedSlots))
                            throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent"));
                        RotateContainerId();
                        TruncateToUsedSlabs();
                        _generation = _generation <= 0 ? 1 : _generation + 1;
                        _checkpointLsn = 0;
                        WriteCheckpointInternal(L2LedgerState.Clean, _loadedSourceState, _generation, 0, rotateLog: true);
                        OpenLogForAppendOrThrow(new L2LogHeader
                        {
                            Generation = _generation, BaseLsn = 0, ContainerId = _containerId,
                            DeviceIdentity = _deviceIdentity, BlockSize = _blockSize, SlotCount = _slotCount,
                        }, createIfMissing: true);
                        AppendSessionStartOrThrow();
                        LogService.DebugFile("W9：v4 索引已迁移为 v5 检查点 + 日志");
                        loaded = true;
                    }
                    else if (indexVersion == L2LedgerFormat.IndexVersion)
                    {
                        if (!TryLoadIndexV5(previousId, storedSlots))
                            throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent"));
                        TruncateToUsedSlabs();
                        loaded = true;
                    }
                    else
                    {
                        throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent"));
                    }
                }

                _loadMs = Environment.TickCount64 - t0;
                _loadedFromDisk = loaded;

                LogService.DebugFile(
                    $"SSD 二级缓存 {(loaded ? "已载入" : "已新建")}：{_slotCount} 槽位（{(long)_slotCount * _blockSize / 1024 / 1024} MB / " +
                    $"{(long)_slotCount / _slotsPerSlab} Slab / 块 {_blockSize} B）" +
                    (loaded && storedSlots != _slotCount ? $"，由上次 {storedSlots} 槽缩放而来" : "") +
                    $" / M={_mLimit} G={_ghostLimit}（保守门槛 {_fillingReserve} 空闲槽 / 保守线 {_conservativeOccupancy:P0}）/ 占用 {UsedSlots} 槽、空洞 {HoleSlots}" +
                    $" / 模式 {policy.Mode} / 顺序流 {(_streamBypass ? $"1/{_streamSampleEvery}" : "关")}" +
                    $" / 容器 {_containerBytes / 1024 / 1024} MB / 用时 {_loadMs} ms / 身份戳 0x{_containerId:X16}" +
                    (loaded ? "（异常终止会使整层缓存作废）" : "（本次新建空缓存）"));
            }
            catch
            {
                // 构造失败时对象不会交给 CacheService，必须当场释放容器和锁，允许用户立即重试。
                Release();
                throw;
            }
        }

        private static double Clamp(double value, double min, double max) => value < min ? min : (value > max ? max : value);

        /// <summary>
        /// 设备身份：型号 + 序列号 + 容量 + 扇区大小 的 FNV-1a 散列。
        /// 换盘（哪怕是同一型号的另一块盘，只要容量或序列号不同）就会对不上，容器随之重建——
        /// 这是"块号只在同一块盘上才有意义"这条事实的唯一守卫。
        ///
        /// **远端形态下同样成立**：服务端把这四项原样报过来（见 后续待办.md 第一节），
        /// 所以本地与远端的身份算法一字不差，L2 容器天然不认错盘。
        /// </summary>
        private static long ComputeDeviceIdentity(string model, string serialNumber, long sizeBytes, int bytesPerSector)
        {
            string source = $"{model}|{serialNumber}|{sizeBytes}|{bytesPerSector}";
            ulong h = 14695981039346656037UL;
            foreach (char c in source)
            {
                h = (h ^ c) * 1099511628211UL;
            }
            return unchecked((long)h);
        }

        /// <summary>块源的设备身份散列（与容器头里记的归属身份同一套算法）</summary>
        public static long ComputeIdentity(BlockSourceInfo info)
            => ComputeDeviceIdentity(info.Model, info.SerialNumber, info.SizeBytes, info.BytesPerSector);

        /// <summary>每块盘在 `FlyDisk.Cache` 下的子目录名：设备身份散列的 16 位大写十六进制</summary>
        public static string GetDirectoryName(long identity) => unchecked((ulong)identity).ToString("X16");

        /// <summary>某块盘在指定 L2 卷上的缓存目录：<c>&lt;卷根&gt;\FlyDisk.Cache\&lt;身份散列&gt;</c></summary>
        public static string GetDiskCacheDirectory(string volumeRoot, long identity)
            => Path.Combine(NormalizeVolumeRoot(volumeRoot), ServiceConstants.SsdCacheDirectoryName, GetDirectoryName(identity));

        /// <summary>旧布局目录：<c>&lt;卷根&gt;\FlyDisk.Cache</c>（容器/索引直接放在这里；新版已不支持，仅用于启动期探测清理）</summary>
        public static string GetLegacyCacheDirectory(string volumeRoot)
            => Path.Combine(NormalizeVolumeRoot(volumeRoot), ServiceConstants.SsdCacheDirectoryName);

        /// <summary>"D:" / "D:\" / "D:\FlyDisk.Cache" → "D:\"（统一成卷根，供目录拼接）</summary>
        public static string NormalizeVolumeRoot(string volume)
        {
            string value = (volume ?? string.Empty).Trim();
            if (value.Length == 0) return string.Empty;
            if (value.Length == 2 && value[1] == ':') return value + "\\";
            string? root = Path.GetPathRoot(value);
            return string.IsNullOrEmpty(root) ? value.TrimEnd('\\') + "\\" : root;
        }

        /// <summary>槽数存储上限（1&lt;&lt;30）：只为避免 int 溢出 / 不可能分配成功的数组，不再是"64 GiB 容量"策略上限</summary>
        private static int MaxSlotsFor(BlockGeometry geometry)
            => Math.Max(1, MAX_SLOT_COUNT);

        /// <summary>
        /// 容量（字节）→ 槽位数：下限 1 Slab，**不设容量字节上限**（只受卷可用空间与槽数存储上限约束），
        /// 为**缓存盘**留 1 GiB，**并规整为整 Slab**。槽数与字节的换算口径全部来自 <paramref name="geometry"/>。
        /// </summary>
        public static int ComputeSlotCount(string dir, long maxBytes, BlockGeometry geometry)
        {
            int minSlots = geometry.SlotsPerSlab;
            int maxSlots = MaxSlotsFor(geometry);
            int blockSize = geometry.BlockSize;

            int slots = (int)Math.Clamp(maxBytes / blockSize, minSlots, maxSlots);
            try
            {
                string? root = Path.GetPathRoot(dir);
                if (!string.IsNullOrEmpty(root))
                {
                    long free = new DriveInfo(root).AvailableFreeSpace;
                    // `free` 是**扣除现有 cache.dat / index.bin 之后**的余量 ⇒ 必须把"L2 已占用的空间"加回来，
                    // 否则同一份空间被扣两次、容量会被白白夹小（例：现有 4 GiB 容器 + 另有 7.1 GiB 空闲，
                    // 明明够放 8 GiB，却会被夹到 5.1 GiB）。
                    long l2Used = ContainerFootprint(dir);
                    long budget = free - MIN_KEEP_FREE_BYTES + l2Used;
                    long wanted = (long)slots * blockSize;
                    if (wanted > budget)
                    {
                        long allowed = Math.Max((long)minSlots * blockSize, budget / blockSize * blockSize);
                        int clamped = (int)Math.Clamp(allowed / blockSize, minSlots, maxSlots);
                        LogService.DebugFile(
                            $"SSD 二级缓存：容量超过该卷可用空间，已夹取 {wanted / 1024 / 1024} MiB → {clamped * (long)blockSize / 1024 / 1024} MiB" +
                            $"（可用 {free / 1024 / 1024} MiB，L2 已占用 {l2Used / 1024 / 1024} MiB，为缓存盘保留 {MIN_KEEP_FREE_BYTES / 1024 / 1024} MiB）");
                        slots = clamped;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"SSD 二级缓存：查询 {dir} 可用空间失败（按配置值继续）：{ex.Message}");
            }

            // 容量必须规整为整 Slab（见设计文档 §4 D1）
            return RoundDownToSlab(slots, geometry);
        }

        /// <summary>L2 该目录下已占用的空间（容器 + 索引）——用于把"已被 available-free 扣掉的部分"加回预算</summary>
        private static long ContainerFootprint(string dir)
        {
            long used = 0;
            try
            {
                var container = new FileInfo(Path.Combine(dir, ContainerFileName));
                if (container.Exists) used += container.Length;
                var index = new FileInfo(Path.Combine(dir, IndexFileName));
                if (index.Exists) used += index.Length;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"SSD 二级缓存：读取 L2 已占用空间失败（按 0 处理）：{ex.Message}");
            }
            return used;
        }

        /// <summary>
        /// 按配置算出本次将采用的槽数。**口径与引擎完全一致**，供 UI 在启动前预检"容量是否变化"复用。
        /// 路径非法 / 查询失败返回 0（调用方按"读不到"处理）。
        /// </summary>
        public static int ComputeSlotCountFor(DiskConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.SsdCachePath)) return 0;
            if (config.RuntimeGeometry is not { } geometry) return 0;
            try
            {
                return ComputeSlotCount(Path.GetFullPath(config.SsdCachePath).TrimEnd('\\'),
                    config.SsdCacheMaxBytes, geometry);
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// 按配置算出的**标称**槽数（只做 MIN/MAX 与整 Slab 规整，**不做可用空间夹取**）。
        /// 与 <see cref="ComputeSlotCountFor"/>（夹取后的实际值）配合，供 UI 判断"本次是否发生了夹取"。
        /// 没有运行期几何（未解析）时返回 0。
        /// </summary>
        public static int ConfiguredSlotCountFor(DiskConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.SsdCachePath)) return 0;
            if (config.RuntimeGeometry is not { } geometry) return 0;
            int slots = (int)Math.Clamp(config.SsdCacheMaxBytes / geometry.BlockSize,
                (long)geometry.SlotsPerSlab, (long)MaxSlotsFor(geometry));
            return RoundDownToSlab(slots, geometry);
        }

        /// <summary>
        /// 按上限字节数算出的**标称**占用（与引擎同口径：MIN/MAX + 整 Slab 规整，不做空间夹取）。
        /// 供 UI 启动前把**同一缓存卷上多块盘**的上限合计起来校验。
        /// </summary>
        public static long ConfiguredBytesFor(long maxBytes, BlockGeometry geometry)
        {
            int slots = (int)Math.Clamp(maxBytes / geometry.BlockSize,
                (long)geometry.SlotsPerSlab, (long)MaxSlotsFor(geometry));
            return (long)RoundDownToSlab(slots, geometry) * geometry.BlockSize;
        }

        /// <summary>把槽数向下规整到一个整 Slab（下限 1 Slab，上限为槽数存储上限）</summary>
        private static int RoundDownToSlab(int slots, BlockGeometry geometry)
        {
            int perSlab = geometry.SlotsPerSlab;
            return Math.Clamp(slots / perSlab * perSlab, perSlab, MaxSlotsFor(geometry));
        }

        /// <summary>
        /// 缓存目录里是否存在一份**看起来可供校验**的账本（容器与索引都在）。只做存在性判断、不读内容——
        /// 启动流程用它决定"要不要先让用户校验一遍"（盘原本联机时）。
        /// </summary>
        public static bool LedgerExists(DiskConfig config)
        {
            try
            {
                return TryReadLedgerStatus(config, out L2LedgerProbe probe) &&
                       probe.Status != L2LedgerStatus.NoLedger;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"L2 账本存在性探测失败（按“没有账本”处理）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// **只读**判断账本状态（启动前预检 / 管理界面用）：文件在不在、格式是否兼容、状态是
        /// 干净 / 脏 / 失效 / 损坏。不写盘、不加锁。
        /// </summary>
        public static bool TryReadLedgerStatus(DiskConfig config, out L2LedgerProbe probe)
        {
            if (string.IsNullOrWhiteSpace(config.SsdCachePath))
            {
                probe = new L2LedgerProbe { Status = L2LedgerStatus.NoLedger };
                return true;
            }
            return TryReadLedgerStatusAt(config.SsdCachePath, out probe);
        }

        /// <summary>按**目录**只读判断账本状态（管理界面用；目录可能来自扫描而不是配置）</summary>
        public static bool TryReadLedgerStatusAt(string directory, out L2LedgerProbe probe)
        {
            probe = new L2LedgerProbe { Status = L2LedgerStatus.NoLedger };
            string dir = Path.GetFullPath(directory).TrimEnd('\\');
            string containerPath = Path.Combine(dir, ContainerFileName);
            string indexPath = Path.Combine(dir, IndexFileName);

            bool containerExists = File.Exists(containerPath);
            bool indexExists = File.Exists(indexPath);
            if (!containerExists && !indexExists) return true;

            if (containerExists != indexExists)
            {
                probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                return true;
            }

            // ① 容器头：先只看魔数 / 版本（旧版本也要能识别出来）
            byte[] containerBuffer;
            using (var fs = new FileStream(containerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int headerBytes = (int)Math.Min(L2LedgerFormat.ContainerHeaderPeekBytes, fs.Length);
                if (headerBytes < CONTAINER_HASH_LEN + 8)
                {
                    probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                    return true;
                }
                containerBuffer = new byte[headerBytes];
                fs.ReadExactly(containerBuffer, 0, headerBytes);
            }

            if (BitConverter.ToUInt32(containerBuffer, 0) != CONTAINER_MAGIC)
            {
                probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                return true;
            }
            int containerVersion = BitConverter.ToInt32(containerBuffer, 4);
            if (containerVersion != CONTAINER_VERSION)
            {
                probe = new L2LedgerProbe
                {
                    Status = L2LedgerStatus.Incompatible,
                    ContainerVersion = containerVersion
                };
                return true;
            }
            if (!L2ContainerHeader.TryRead(containerBuffer, out L2ContainerHeader container))
            {
                probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                return true;
            }

            // ② 索引头：同样先看版本，再完整解析
            byte[] indexBuffer = new byte[INDEX_HEADER_SIZE];
            int indexVersion;
            using (var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 8)
                {
                    probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                    return true;
                }
                byte[] magicVersion = new byte[8];
                fs.ReadExactly(magicVersion, 0, 8);
                if (BitConverter.ToUInt32(magicVersion, 0) != INDEX_MAGIC)
                {
                    probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                    return true;
                }
                indexVersion = BitConverter.ToInt32(magicVersion, 4);
                if ((indexVersion != INDEX_VERSION && indexVersion != L2LedgerFormat.IndexVersionV4) ||
                    fs.Length < INDEX_HEADER_SIZE + 8)
                {
                    probe = new L2LedgerProbe
                    {
                        Status = L2LedgerStatus.Incompatible,
                        ContainerVersion = containerVersion,
                        IndexVersion = indexVersion
                    };
                    return true;
                }
                fs.Position = 0;
                fs.ReadExactly(indexBuffer, 0, INDEX_HEADER_SIZE);
            }

            if (!L2IndexHeader.TryRead(indexBuffer, out L2IndexHeader header))
            {
                probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
                return true;
            }

            L2LedgerStatus status = header.State switch
            {
                L2LedgerState.Clean => L2LedgerStatus.Clean,
                L2LedgerState.Dirty => L2LedgerStatus.Dirty,
                _ => L2LedgerStatus.Stale
            };
            L2SourceState source = header.Source;
            int logRecords = 0;

            if (header.State == L2LedgerState.Stale)
            {
                status = L2LedgerStatus.Stale;
            }
            else if (indexVersion == L2LedgerFormat.IndexVersion)
            {
                if (header.ContainerId != container.ContainerId)
                {
                    status = L2LedgerStatus.Dirty;
                }
                else
                {
                    string logPath = Path.Combine(dir, L2LedgerFormat.LogFileName);
                    if (File.Exists(logPath))
                    {
                        if (L2LedgerLog.TryReadFile(logPath, out L2LogHeader logHeader, out List<L2LogFrame> frames,
                                out _, out _))
                        {
                            var expected = new L2LogHeader
                            {
                                Generation = header.Generation, BaseLsn = header.CheckpointLsn,
                                ContainerId = container.ContainerId, DeviceIdentity = header.DeviceIdentity,
                                BlockSize = header.BlockSize, SlotCount = header.SlotCount,
                            };
                            if (!L2LedgerLog.HeaderMatches(logHeader, expected))
                            {
                                status = L2LedgerStatus.Dirty;
                            }
                            else
                            {
                                logRecords = L2LedgerLog.CountOps(frames);
                                if (frames.Count == 0)
                                {
                                    // 检查点头状态为准（干净停止后轮换空日志的情况）
                                }
                                else
                                {
                                    L2LogFrame last = frames[frames.Count - 1];
                                    if (last.Kind == L2LogFrameKind.DirtyCommit)
                                    {
                                        status = L2LedgerStatus.Dirty;
                                        source = L2SourceState.Unknown;
                                    }
                                    else if (last.Kind == L2LogFrameKind.CleanCommit)
                                    {
                                        status = L2LedgerStatus.Clean;
                                        source = last.Source;
                                    }
                                    else
                                    {
                                        status = L2LedgerStatus.Recovered;
                                        source = header.Source;
                                    }
                                }
                            }
                        }
                        else
                        {
                            status = L2LedgerStatus.Dirty;
                            source = L2SourceState.Unknown;
                        }
                    }
                }
            }
            else
            {
                // 旧 v4：索引戳与容器戳不一致 ⇒ 上次运行没有正常收尾（等价于脏）
                if (status == L2LedgerStatus.Clean && header.ContainerId != container.ContainerId)
                {
                    status = L2LedgerStatus.Dirty;
                }
            }

            probe = new L2LedgerProbe
            {
                Status = status,
                ContainerVersion = containerVersion,
                IndexVersion = indexVersion,
                StoredSlotCount = container.SlotCount,
                StoredBlockBytes = container.BlockSize,
                OwnerIdentity = container.DeviceIdentity,
                ContainerId = container.ContainerId,
                Source = source,
                LogRecords = logRecords,
            };
            return true;
        }

        /// <summary>只读取出账本里的源盘写入基线；账本不是 Clean 时返回 false。</summary>
        public static bool TryReadSourceState(DiskConfig config, out L2SourceState state)
        {
            state = L2SourceState.Unknown;
            if (!TryReadLedgerStatus(config, out L2LedgerProbe probe)) return false;
            if (probe.Status != L2LedgerStatus.Clean && probe.Status != L2LedgerStatus.Recovered) return false;
            state = probe.Source;
            return true;
        }

        /// <summary>
        /// **把这份 L2 账本标记为失效**（状态改成 Stale）：下次启用 L2 时预检会判"账本已失效"，
        /// 要求**校验 / 清空 / 中止**（而不是静默清空重来，也不是把它当正常账本直接采信）。
        ///
        /// 用于"本次不用 L2 加速这块盘、但缓存目录里还留着它的账本"：加速期间盘会被写透传改写，
        /// 那份账本随即与盘不一致；若不让它失效，下次启用时它可能被直接采信 ⇒ 返回陈旧块。
        /// </summary>
        /// <returns>成功标记返回 true；没有可标记的账本（不存在 / 头部不合法 / 打不开 / 写失败）返回 false</returns>
        public static bool InvalidateLedger(DiskConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.SsdCachePath)) return false;
            return InvalidateLedgerAt(config.SsdCachePath);
        }

        /// <summary>按**目录**标记账本失效（每盘独立目录后，预检手里的不止一个路径）</summary>
        public static bool InvalidateLedgerAt(string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) return false;

                string indexPath = Path.Combine(Path.GetFullPath(dir).TrimEnd('\\'), IndexFileName);
                if (!File.Exists(indexPath)) return false;

                using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.None, bufferSize: 1, FileOptions.None);

                if (fs.Length < INDEX_HEADER_SIZE + 8) return false;
                byte[] header = new byte[INDEX_HEADER_SIZE];
                fs.ReadExactly(header, 0, INDEX_HEADER_SIZE);

                if (!L2IndexHeader.TryRead(header, out L2IndexHeader parsed)) return false;
                parsed.State = L2LedgerState.Stale;
                parsed.Source = L2SourceState.Unknown;   // 失效的账本不再保留可信基线

                byte[] updated = parsed.ToBytes();
                fs.Position = 0;
                fs.Write(updated, 0, updated.Length);
                fs.Flush(true);
                return true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"标记 L2 账本失效失败（按“未能标记”处理）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 启动期只读探测：所有固定卷上仍存在**旧布局**文件
        /// （`&lt;卷根&gt;\FlyDisk.Cache\cache.dat|index.bin`）的目录。
        ///
        /// 新版**不再支持旧布局、也不再迁移**；这些目录只用于启动时询问用户是否删除，
        /// **不参与任何加速 / 扫描 / 校验逻辑**。
        /// </summary>
        public static List<string> FindLegacyCacheDirectories()
        {
            var list = new List<string>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;

                    string dir = GetLegacyCacheDirectory(drive.RootDirectory.FullName);
                    if (File.Exists(Path.Combine(dir, ContainerFileName)) ||
                        File.Exists(Path.Combine(dir, IndexFileName)))
                    {
                        list.Add(dir);
                    }
                }
                catch (Exception ex)
                {
                    // 单个卷探测失败不影响其它卷
                    LogService.DebugFile($"旧 L2 缓存探测：枚举卷 {drive.Name} 失败：{ex.Message}");
                }
            }
            return list;
        }

        /// <summary>找出**归属这块盘**的所有 L2 目录（按目录去重）</summary>
        public static List<L2CacheInfo> FindCacheDirectoriesForDisk(DiskConfig config, BlockSourceInfo source)
        {
            long identity = ComputeIdentity(source);
            var result = new List<L2CacheInfo>();
            foreach (L2CacheInfo cache in DescribeAllL2Caches(config))
            {
                if (cache.Recognized && cache.OwnerIdentity == identity) result.Add(cache);
            }
            return result;
        }

        /// <summary>
        /// **只读探测**：容器头部记的**槽数**（供 UI 在启动前判断"容量是否变化"，见设计文档 §4 D7）。
        /// 走与装载相同的一套头部校验（魔数 / 版本 / 头部哈希）；任何情况下都不写盘。
        /// </summary>
        /// <returns>读到返回 true；没有容器 / 头部不合法 / 打不开 / 槽数非正 返回 false</returns>
        public static bool TryPeekContainerSlotCount(DiskConfig config, out int slotCount, out int blockBytes)
        {
            slotCount = 0;
            blockBytes = 0;
            try
            {
                if (string.IsNullOrWhiteSpace(config.SsdCachePath)) return false;

                string containerPath = Path.Combine(
                    Path.GetFullPath(config.SsdCachePath).TrimEnd('\\'), ContainerFileName);
                if (!File.Exists(containerPath)) return false;

                using var fs = new FileStream(containerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int headerBytes = (int)Math.Min(L2LedgerFormat.ContainerHeaderPeekBytes, fs.Length);
                if (headerBytes < CONTAINER_HASH_LEN + 8) return false;

                byte[] header = new byte[headerBytes];
                fs.ReadExactly(header, 0, headerBytes);

                if (!L2ContainerHeader.TryRead(header, out L2ContainerHeader parsed)) return false;

                slotCount = parsed.SlotCount;
                blockBytes = parsed.BlockSize;
                return slotCount > 0;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"L2 容器槽数探测失败（按“读不到”处理）：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 【管理 L2】扫出**整机上所有的 L2 缓存目录**（只读，不改动任何东西）。
        ///
        /// 两种位置都扫：① 每个固定卷 `FlyDisk.Cache` 下的**一级子目录**（每盘独立容器）；
        /// ② 配置里登记的目录（卷暂时枚举不到 / 手工改过配置也能看到）。
        /// **旧布局（根目录下的容器/索引）不再扫描**：新版已不支持，启动时另行提示删除。
        /// </summary>
        public static List<L2CacheInfo> DescribeAllL2Caches(DiskConfig config)
        {
            var list = new List<L2CacheInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string dir)
            {
                try
                {
                    string full = Path.GetFullPath(dir).TrimEnd('\\');
                    if (!seen.Add(full) || !Directory.Exists(full)) return;
                    list.Add(DescribeL2Cache(full, config));
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"管理 L2：跳过目录 {dir}：{ex.Message}");
                }
            }

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;

                    string root = Path.Combine(drive.RootDirectory.FullName, ServiceConstants.SsdCacheDirectoryName);
                    // `FlyDisk.Cache` 下的一级子目录 = 每块盘一份
                    if (Directory.Exists(root))
                    {
                        foreach (string sub in Directory.GetDirectories(root)) TryAdd(sub);
                    }
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"管理 L2：枚举卷 {drive.Name} 失败：{ex.Message}");
                }
            }

            // 配置里登记的目录：固定卷扫描通常已经覆盖；这里兜底"卷暂时枚举不到 / 手工改过配置"
            foreach (L2DiskConfig entry in config.L2Disks)
            {
                if (entry.OwnerHash == 0 || string.IsNullOrWhiteSpace(entry.CacheVolume)) continue;
                TryAdd(GetDiskCacheDirectory(entry.CacheVolume, entry.OwnerHash));
            }

            return list;
        }

        /// <summary>【管理 L2】只读描述**一个** L2 缓存目录（不打开、不改动、不加锁）</summary>
        public static L2CacheInfo DescribeL2Cache(string dir, DiskConfig config)
        {
            string full = Path.GetFullPath(dir).TrimEnd('\\');
            string containerPath = Path.Combine(full, ContainerFileName);
            string indexPath = Path.Combine(full, IndexFileName);

            bool containerExists = File.Exists(containerPath);
            bool indexExists = File.Exists(indexPath);
            string logPath = Path.Combine(full, L2LedgerFormat.LogFileName);
            long containerBytes = containerExists ? new FileInfo(containerPath).Length : 0;
            long indexBytes = indexExists ? new FileInfo(indexPath).Length : 0;
            long logBytes = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;

            L2LedgerProbe probe;
            try
            {
                TryReadLedgerStatusAt(full, out probe);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"管理 L2：读取 {full} 头部失败：{ex.Message}");
                probe = new L2LedgerProbe { Status = L2LedgerStatus.Corrupt };
            }

            bool recognized = probe.ContainerVersion == CONTAINER_VERSION;
            bool? lastClean = probe.Status switch
            {
                // W9：Recovered 表示检查点+日志可恢复，仍按可信账本展示；真正启动前还要过源盘证据门。
                L2LedgerStatus.Clean or L2LedgerStatus.Recovered => true,
                L2LedgerStatus.Dirty or L2LedgerStatus.Stale => false,
                _ => null
            };

            // 是否是配置里登记的目录：按容器头归属散列匹配
            L2DiskConfig? configuredEntry = recognized
                ? config.L2Disks.Find(e => e.OwnerHash != 0 && e.OwnerHash == probe.OwnerIdentity)
                : null;
            bool isConfigured = configuredEntry != null && !string.IsNullOrWhiteSpace(configuredEntry.CacheVolume);

            return new L2CacheInfo
            {
                Directory = full,
                DriveRoot = Path.GetPathRoot(full) ?? string.Empty,
                ContainerPath = containerPath,
                IndexPath = indexPath,
                LockPath = Path.Combine(full, LockFileName),
                ContainerExists = containerExists,
                IndexExists = indexExists,
                ContainerBytes = containerBytes,
                IndexBytes = indexBytes,
                LogBytes = logBytes,
                Recognized = recognized,
                Status = probe.Status,
                ContainerVersion = probe.ContainerVersion,
                IndexVersion = probe.IndexVersion,
                StoredSlots = probe.StoredSlotCount,
                StoredBlockBytes = probe.StoredBlockBytes,
                OwnerIdentity = probe.OwnerIdentity,
                LastShutdownClean = lastClean,
                IsConfigured = isConfigured,
                ConfiguredDiskIdentity = configuredEntry?.DiskIdentity ?? string.Empty,
                ConfiguredMaxBytes = configuredEntry?.MaxBytes ?? 0,
            };
        }

        /// <summary>
        /// 兼容旧调用点：返回非空 = 账本"脏 / 已失效"（需要校验或清空）。
        /// **新代码请直接用 <see cref="TryReadLedgerStatus"/>**——它还能区分损坏 / 旧格式。
        /// </summary>
        public static string LedgerStampMismatch(DiskConfig config)
        {
            try
            {
                if (!TryReadLedgerStatus(config, out L2LedgerProbe probe)) return string.Empty;
                return probe.Status is L2LedgerStatus.Dirty or L2LedgerStatus.Stale
                    ? Locale.T("engine.l2.stampMismatch")
                    : string.Empty;
            }
            catch (Exception ex)
            {
                // 约定：不静默。探测本身出意外时上抛，由 UI 报错中止。
                throw new InvalidOperationException(
                    Locale.T("engine.l2.probeFailed", config.SsdCachePath, ex.Message), ex);
            }
        }

        public long TotalSlots => _slotCount;

        /// <summary>
        /// 收集 L2 中访问频次 ≥ <paramref name="minFreq"/> 的块号，按块号升序返回（预热用）。
        /// **只能在 target 开始接受命令之前调用**：它直接读槽数组，而 SsdCacheService 本身不是线程安全的。
        /// </summary>
        public long[] CollectPreheatCandidates(int minFreq = 2)
        {
            if (_slotBlockIndex == null || _slotBlockIndex.Length == 0) return Array.Empty<long>();
            int need = Math.Clamp(minFreq, 0, MAX_FREQ);
            var blocks = new List<long>();
            for (int slot = 0; slot < _slotCount; slot++)
            {
                long block = _slotBlockIndex[slot];
                if (block < 0) continue;
                if ((_slotFlags[slot] & FREQ_MASK) < need) continue;
                blocks.Add(block);
            }
            blocks.Sort();
            return blocks.ToArray();
        }

        /// <summary>装载时读到的源盘写入基线（UI 已据此判过；引擎只用它继承"活性已证明"标记）</summary>
        public L2SourceState LoadedSourceState => _loadedSourceState;
        public long UsedSlots => Interlocked.Read(ref _usedSlots);
        public long FreeSlots => _freeCount;
        public long HoleSlots => Interlocked.Read(ref _holeSlots);

        /// <summary>
        /// 生效的保守线（占用率，已夹取）。**必须是夹取后的值**——UI 拿它画水位线，
        /// 用原始配置值会与引擎实际判据对不上。
        /// </summary>
        public double ConservativeOccupancy => _conservativeOccupancy;

        /// <summary>L2 独有命中块数（L1 未命中且 L2 命中）</summary>
        public long HitBlocksTotal => Interlocked.Read(ref _hitBlocks);
        /// <summary>两层都未命中、回源读取的块数</summary>
        public long MissBlocksTotal => Interlocked.Read(ref _missBlocks);
        /// <summary>写进 M 的块数（回源准入的总数）</summary>
        public long WriteBlocksTotal => Interlocked.Read(ref _writeBlocks);
        /// <summary>其中来自"激进期"（可用槽位充足 ⇒ 回源块来者不拒）的部分</summary>
        public long FillBlocksTotal => Interlocked.Read(ref _fillBlocks);
        /// <summary>新键被记进 ghost 的次数——它比 <see cref="WriteBlocksTotal"/> 多出来的部分 = "见过但 M 装不下"的块</summary>
        public long GhostPushBlocksTotal => Interlocked.Read(ref _ghostPushBlocks);
        /// <summary>M 的淘汰块数</summary>
        public long EvictBlocksTotal => Interlocked.Read(ref _evictMBlocks);
        /// <summary>ghost 命中而写进 M 的块数（"复活"= 有第二次访问证据的块）</summary>
        public long ResurrectBlocksTotal => Interlocked.Read(ref _resurrectBlocks);
        /// <summary>被写透传作废的块数（W1 之后只剩"块没被写请求完整覆盖"的首尾残缺块）</summary>
        public long InvalidatedBlocksTotal => Interlocked.Read(ref _invalidatedBlocks);
        /// <summary>写命中刷新（W1）：整块被写覆盖、且该块当时在 L2 中，就地刷成新数据（不占新槽、不入队、不加计数）</summary>
        public long WriteUpdateBlocksTotal => Interlocked.Read(ref _writeUpdateBlocks);
        public long Generation => Interlocked.Read(ref _generation);
        public long LoadMs => _loadMs;
        /// <summary>本次启动是否成功载入了上次留下的账本（否则是新建，或判据不成立而整层作废）</summary>
        public bool LoadedFromDisk => _loadedFromDisk;

        #endregion

        #region 读

        /// <summary>
        /// 读一个块到 <paramref name="buffer"/> 的 <paramref name="offset"/> 处（4KB）。
        /// 命中时给该块计数 +1（M 的"第二次机会"计数：只加计数、不搬运队列元素）。
        /// </summary>
        public bool TryRead(long blockIndex, byte[] buffer, int offset, bool touch = true)
        {
            if (!TryFindInL2(blockIndex, out int slot))
            {
                Interlocked.Increment(ref _missBlocks);
                return false;
            }

            try
            {
                ReadSlot(slot, buffer, offset);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                DisableAfterIoFailure(ex);
                Interlocked.Increment(ref _missBlocks);
                return false;   // L2 是旁路：读取失败让调用方回源
            }
            if (touch)
            {
                NoteAccessSlot(slot);
                Interlocked.Increment(ref _hitBlocks);
            }
            return true;
        }

        /// <summary>
        /// 该块是否已在 L2？是则给出槽号（**不**加计数，由调用方决定语义）。
        /// 所有入口（读命中、命中准入、回源写穿）都先走这里查一次，避免三处各写一套查找。
        /// </summary>
        private bool TryFindInL2(long blockIndex, out int slot)
        {
            slot = -1;
            if (!IsEnabled) return false;
            if (blockIndex < 0) return false;

            if (!_blocksByIndex.TryGetValue(blockIndex, out slot)) return false;

            // 防御：块索引指向的槽已被回收（正常情况下不会出现）
            if (_slotBlockIndex[slot] != blockIndex)
            {
                _blocksByIndex.Remove(blockIndex);
                slot = -1;
                return false;
            }
            return true;
        }

        #endregion

        #region 准入（唯一入口：回源读到整块）

        /// <summary>
        /// **准入的唯一入口：回源读到整块时调用**（数据在托管缓冲里）。
        /// 不受 L1 内存水位影响——L2 是磁盘缓存，内存吃紧时它仍应继续学习，
        /// 否则"刚开机/低内存"的加速场景会失去意义。
        ///
        /// **L1 命中不再进这里**（2026-09-30）：那个块 L1 服务得了，L2 既不必留它、也不必记它的频次。
        /// 旧版为此单开了一个 `Touch` 入口，把"L1 命中的块"也持续灌进 L2，正是 S 长期满溢、M 饿死的成因。
        ///
        /// **准入规则**：可用槽位还在保留量之上（**激进期**）⇒ 回源块来者不拒，先把闲着的容量用起来；
        /// 可用槽位不足之后（**保守期**）⇒ 只收 ghost 命中的块（= 有第二次访问证据的块）。
        /// 分界值见 <see cref="CachePolicy.SsdConservativeThreshold"/>（占用率形态，与这里的可用槽位是补数关系）。
        /// 前者让第 1 轮跑完时 M 就是满的（第 2 轮启动即有命中），后者让写放大收敛到"被重复访问的块量"。
        /// </summary>
        public void Insert(long blockIndex, byte[] buffer, int offset)
        {
            if (_frozen || !IsEnabled) return;

            bool inL2 = TryFindInL2(blockIndex, out int slot);

            // 顺序流采样：只挡**新块准入**；已在 L2 的块仍要刷新数据（源盘上的新值必须覆盖旧副本）。
            if (!IsStreamAdmit(blockIndex) && !inL2) return;

            if (inL2)
            {
                // 已在 M：刷新数据（从盘上读到的才是最新的）并加计数，**不重复入队**（否则队列顺序会被打乱）
                if (!WriteSlotFrom(slot, buffer, offset))
                {
                    InvalidateRange(blockIndex, 1);
                    return;
                }
                NoteAccessSlot(slot);
                Interlocked.Increment(ref _writeBlocks);
                AppendLog(L2LogOp.Update, slot, blockIndex, _slotFlags[slot], HashBlock(buffer, offset));
                MaybeCheckpointPending();
                return;
            }

            // 不在 M：先问 ghost "见没见过它"
            bool seen = GhostRemove(blockIndex);
            if (!seen)
            {
                GhostPush(blockIndex);                                  // 没见过 ⇒ 只留一个"见过"标记
                Interlocked.Increment(ref _ghostPushBlocks);
            }

            // 分界用 _freeCount 而非 _usedSlots：作废产生的空洞在 _usedSlots 上已不计数，但那些槽拿不回来
            if (!seen && _freeCount < _fillingReserve) return;

            AdmitToM(blockIndex, buffer, offset, resurrect: seen);
            MaybeCheckpointPending();
        }

        /// <summary>
        /// 顺序流检测：连续块号达到 <see cref="StreamDetectBlocks"/> 后，只允许每
        /// <see cref="_streamSampleEvery"/> 块中的第 1 块进入 L2。
        ///
        /// 返回值 = "这一块允许准入"；<c>false</c> 时调用方直接放弃这个**新块**（不写 M、不记 ghost），
        /// 已在 L2 的块不受影响（仍刷新数据）。状态属于 target 工作线程，命令串行执行，故无需加锁。
        /// </summary>
        private bool IsStreamAdmit(long blockIndex)
        {
            if (blockIndex == _streamLastBlock + 1)
            {
                if (_streamRunLength < int.MaxValue) _streamRunLength++;
            }
            else
            {
                _streamRunLength = 1;
            }
            _streamLastBlock = blockIndex;

            if (!_streamBypass || _streamRunLength < StreamDetectBlocks) return true;
            return (_streamRunLength % _streamSampleEvery) == 0;
        }

        /// <summary>
        /// 落位到 M：腾一个槽、写数据、登记索引、挂到 M 队尾。
        /// 任何一步失败都**放弃这一块**（L2 是旁路，绝不能因为缓存写不进去而影响上层读取）。
        /// </summary>
        /// <param name="resurrect">true = 这次准入靠 ghost 命中（有第二次访问证据）；false = 激进期"来者不拒"</param>
        private void AdmitToM(long blockIndex, byte[] buffer, int offset, bool resurrect)
        {
            if (_container == null) return;
            if (blockIndex < 0) return;

            // 竞态兜底：查一次发现已在 M（正常路径不会走到，因为入口先查过）
            if (_blocksByIndex.TryGetValue(blockIndex, out int existing))
            {
                if (_slotBlockIndex[existing] == blockIndex)
                {
                    NoteAccessSlot(existing);
                    return;
                }
                _blocksByIndex.Remove(blockIndex);   // 陈旧引用，丢掉后按新块处理
            }

            if (!EnsureSpace())
            {
                if (resurrect) GhostPush(blockIndex);   // 腾不出空间 ⇒ 把"见过"的标记退回去，下次还有机会
                return;
            }

            int slot = PopFree();
            if (slot < 0)
            {
                if (resurrect) GhostPush(blockIndex);
                return;
            }

            // 定序：**先写数据块，再登记索引**
            if (!WriteSlotFrom(slot, buffer, offset))
            {
                PushFree(slot);   // 尚未登记索引/入环，失败时直接退回空闲槽
                return;
            }
            _slotBlockIndex[slot] = blockIndex;
            _slotFlags[slot] = 0;
            _blocksByIndex[blockIndex] = slot;
            Interlocked.Increment(ref _usedSlots);
            Interlocked.Increment(ref _writeBlocks);
            if (resurrect) Interlocked.Increment(ref _resurrectBlocks);
            else Interlocked.Increment(ref _fillBlocks);

            if (!PushRingM(slot))
            {
                DiscardSlot(slot);   // 极端情况下的兜底：宁可放弃这一块，也不能留下"不在任何环上"的槽
            }
            else
            {
                AppendLog(L2LogOp.Insert, slot, blockIndex, 0, HashBlock(buffer, offset));
            }
        }

        /// <summary>写一个槽的数据（数据源只有托管缓冲：准入的唯一来源就是回源读到的整块）</summary>
        private bool WriteSlotFrom(int slot, byte[] buffer, int offset)
        {
            // **按需、按 Slab 整块增长**：需要新 Slab 时先扩（扩容失败只关"扩容"，不停 L2，见 GrowToCoverSlot）
            if (!GrowToCoverSlot(slot)) return false;

            try
            {
                _container!.Position = (long)(slot + 1) * _blockSize;
                _container.Write(buffer, offset, _blockSize);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                DisableAfterIoFailure(ex);
                return false;
            }
        }

        private void DisableAfterIoFailure(Exception ex)
        {
            _failed = true;
            _persistLedger = false;
            // 不提交本次身份戳对应的账本；下次启动仍要求校验或清空。
            LogService.DebugFile($"SSD 二级缓存运行期 IO 失败，已停用 L2 并跳过账本提交：{ex.Message}");
        }

        #endregion

        #region 写命中刷新（W1）

        /// <summary>
        /// **写命中刷新**：写透传落盘之后，把 L2 里已有的那一份就地刷成新数据。
        /// 与 <see cref="Insert"/> 的区别是**绝不准入**——只刷已存在的槽，不占新槽、不入队、不动环、不加频次计数。
        /// 它与 <see cref="InvalidateRange"/> 是同一位置的两个选择：被写覆盖的块**要么刷成新值、要么作废**，
        /// 两者都保证"缓存里不留与源盘不一致的副本"，区别只在下次读要不要回源。
        /// **命中就必须刷**：漏刷等于留下写前的旧数据，下次读会拿到旧值（比作废更糟）。
        /// 冻结期（停服序列）与 <see cref="InvalidateRange"/> 一样直接返回——那段时间不该再有写命令（见 <see cref="Freeze"/>）。
        /// </summary>
        /// <param name="blockIndex">全局块号（= LBA / SectorsPerBlock）</param>
        /// <param name="buffer">写请求的数据（源盘此时已是这份内容）</param>
        /// <param name="offset">该块在 <paramref name="buffer"/> 中的起始偏移（调用方保证整块覆盖，即 4 KB）</param>
        public void UpdateExisting(long blockIndex, byte[] buffer, int offset)
        {
            if (_frozen) return;
            if (!TryFindInL2(blockIndex, out int slot)) return;

            if (!WriteSlotFrom(slot, buffer, offset))
            {
                InvalidateRange(blockIndex, 1);
                return;
            }
            Interlocked.Increment(ref _writeUpdateBlocks);
            AppendLog(L2LogOp.Update, slot, blockIndex, _slotFlags[slot], HashBlock(buffer, offset));
            MaybeCheckpointPending();
        }

        #endregion

        #region 失效

        /// <summary>
        /// 停服序列：冻结本层——<see cref="Insert"/> / <see cref="InvalidateRange"/>
        /// 全部变成空操作。目的是让随后写出的账本成为一个**一致快照**：
        /// ① 并发的读回填不会再改表（否则序列化期间表还在变）；
        /// ② 不会再发生新的失效（否则账本里可能留下"已被写覆盖"的陈旧块映射 ⇒ 下次载入返回旧数据）。
        /// 冻结期间读照旧命中（<see cref="TryRead"/> 不受影响），只是不再回填。
        /// </summary>
        public void Freeze() => _frozen = true;

        /// <summary>
        /// 使一段块区间在 L2 里的全部块失效（槽位标空洞，等 FIFO 环弹到它时回收）。
        /// 由写透传调用：被写覆盖的块必须立刻从缓存里消失，否则后续读会拿到写前的旧数据。
        /// </summary>
        public void InvalidateRange(long firstBlock, long blockCount)
        {
            if (_frozen) return;
            for (long offset = 0; offset < blockCount; offset++)
            {
                long blockIndex = firstBlock + offset;
                if (!_blocksByIndex.TryGetValue(blockIndex, out int slot)) continue;
                if (_slotBlockIndex[slot] != blockIndex) continue;

                _blocksByIndex.Remove(blockIndex);
                // 标空洞：槽位仍在 FIFO 环上（环不支持中段删除），占用计数先减、空闲栈等弹到再加
                _slotBlockIndex[slot] = -1;
                _slotFlags[slot] = 0;
                Interlocked.Decrement(ref _usedSlots);
                Interlocked.Increment(ref _holeSlots);
                Interlocked.Increment(ref _invalidatedBlocks);
                AppendLog(L2LogOp.Invalidate, slot, blockIndex);
            }
            MaybeCheckpointPending();
        }

        #endregion

        #region M 环淘汰与槽位元数据

        /// <summary>
        /// 腾出空间：至少 1 个空闲槽。**O(K)**，在需要槽位时按需完成，
        /// 因此不需要后台线程（与 §6 的 L1 淘汰同一哲学）。
        /// 现在只有 M 一条环，"有没有环位"这件事已被"有没有空闲槽"蕴含：
        /// `_usedSlots + _holeSlots + _freeCount == _slotCount`，而环上条目数正是前两项之和。
        /// </summary>
        private bool EnsureSpace()
        {
            int guard = _slotCount + 64;
            while (_freeCount <= 0 && _mCount > 0 && guard-- > 0)
            {
                EvictMain();
            }

            bool ok = _freeCount > 0;
            if (!ok)
            {
                LogService.DebugFile(
                    $"SSD 二级缓存：腾不出空闲槽位（M={_mCount} 空闲={_freeCount} 空洞={_holeSlots}），本轮放弃写入");
            }
            return ok;
        }

        /// <summary>M 队列淘汰：FIFO-Reinsertion（第二次机会，计数 −1 后重排队尾）；计数为 0 才真淘汰</summary>
        private void EvictMain()
        {
            int secondChances = 4;   // 上限：避免队尾全是"有计数"的块时长时间打转
            while (_mCount > 0 && secondChances-- > 0)
            {
                int slot = PopRingM();
                AppendLog(L2LogOp.RingPop, slot);
                if (!SlotOccupied(slot))
                {
                    RecycleHole(slot);
                    return;
                }

                byte freq = FreqOf(slot);
                if (freq > 0)
                {
                    SetFreq(slot, (byte)(freq - 1));
                    if (PushRingM(slot))
                    {
                        AppendLog(L2LogOp.RingPush, slot, 0, _slotFlags[slot]);
                        continue;   // 第二次机会
                    }
                    long requeueBlock = _slotBlockIndex[slot];
                    DiscardSlot(slot);   // 环满（理论不可达）：只能真淘汰，保证不留下"不在环上"的槽
                    AppendLog(L2LogOp.Discard, slot, requeueBlock);
                    Interlocked.Increment(ref _evictMBlocks);
                    return;
                }

                long evictedBlock = _slotBlockIndex[slot];
                DiscardSlot(slot);   // M 的淘汰**不进 ghost**（与论文一致）
                AppendLog(L2LogOp.Discard, slot, evictedBlock);
                Interlocked.Increment(ref _evictMBlocks);
                return;
            }

            // 兜底：保证每次调用至少让 M 长度减一，否则上层循环可能空转
            if (_mCount > 0)
            {
                int slot = PopRingM();
                AppendLog(L2LogOp.RingPop, slot);
                if (SlotOccupied(slot))
                {
                    long fallbackBlock = _slotBlockIndex[slot];
                    DiscardSlot(slot);
                    AppendLog(L2LogOp.Discard, slot, fallbackBlock);
                }
                else RecycleHole(slot);
                Interlocked.Increment(ref _evictMBlocks);
            }
        }

        /// <summary>
        /// 弹到空洞：失效时它是"已不算占用、但还占着环位"的状态，此刻才算真正回到空闲栈。
        /// 这条不变量（占用 + 空闲 + 空洞 = 总槽数）是槽位不泄漏的唯一保证。
        /// </summary>
        private void RecycleHole(int slot)
        {
            _slotBlockIndex[slot] = -1;
            _slotFlags[slot] = 0;
            Interlocked.Decrement(ref _holeSlots);
            PushFree(slot);
        }

        /// <summary>真正回收一个槽：从块索引里摘掉、槽位回空闲栈</summary>
        private void DiscardSlot(int slot)
        {
            long blockIndex = _slotBlockIndex[slot];
            if (blockIndex >= 0 && _blocksByIndex.TryGetValue(blockIndex, out int mapped) && mapped == slot)
            {
                _blocksByIndex.Remove(blockIndex);
            }

            _slotBlockIndex[slot] = -1;
            _slotFlags[slot] = 0;
            PushFree(slot);
            Interlocked.Decrement(ref _usedSlots);
        }

        private void GhostPush(long blockIndex)
        {
            if (_ghostLimit <= 0) return;
            if (!_ghostSet.Add(blockIndex)) return;   // 已在队列里，不重复入队

            if (_ghostCount >= _ghostLimit)
            {
                // 队列满：弹最老的（被弹出的条目留在哈希表里，靠"下次碰撞"惰性清理，与论文实现一致）
                _ghostSet.Remove(_ghostRing[_ghostHead]);
                _ghostRing[_ghostHead] = blockIndex;
                _ghostHead = (_ghostHead + 1) % _ghostRing.Length;
            }
            else
            {
                _ghostRing[(_ghostHead + _ghostCount) % _ghostRing.Length] = blockIndex;
                _ghostCount++;
            }
        }

        private bool GhostRemove(long blockIndex)
        {
            // 队列里的条目随弹出自然过期，这里只摘哈希（可能摘到已过期的那条，后果仅是少一次复活）
            return _ghostSet.Remove(blockIndex);
        }

        /// <summary>该槽是否坐着有效数据（-1 = 空闲或空洞）</summary>
        private bool SlotOccupied(int slot) => _slotBlockIndex[slot] >= 0;
        private byte FreqOf(int slot) => (byte)(_slotFlags[slot] & FREQ_MASK);
        private void SetFreq(int slot, byte value) => _slotFlags[slot] = (byte)((_slotFlags[slot] & ~FREQ_MASK) | (value & FREQ_MASK));

        private void NoteAccessSlot(int slot)
        {
            byte freq = FreqOf(slot);
            if (freq < MAX_FREQ)
            {
                SetFreq(slot, (byte)(freq + 1));
            }
        }

        #endregion

        #region 环形缓冲与空闲栈

        /// <summary>入 M 队尾。**返回值必须检查**：环溢出（理论不可达）时调用方负责回退，否则会留下"不在任何环上"的槽。</summary>
        private bool PushRingM(int slot)
        {
            if (_mCount >= _mRing.Length)
            {
                LogService.DebugFile($"SSD 二级缓存：M 环溢出（长度 {_mCount}），该块未入队");
                return false;
            }
            _mRing[(_mHead + _mCount) % _mRing.Length] = slot;
            _mCount++;
            return true;
        }

        private int PopRingM()
        {
            int slot = _mRing[_mHead];
            _mHead = (_mHead + 1) % _mRing.Length;
            _mCount--;
            return slot;
        }

        private int PopFree()
        {
            if (_freeCount <= 0) return -1;
            return _freeStack[--_freeCount];
        }

        private void PushFree(int slot)
        {
            if (_freeCount >= _freeStack.Length)
            {
                LogService.DebugFile($"SSD 二级缓存结构自检：空闲栈溢出（{_freeCount}），槽 {slot} 未回收");
                return;
            }
            _freeStack[_freeCount++] = slot;
        }

        #endregion

        #region 容器读写

        private void ReadSlot(int slot, byte[] buffer, int offset)
        {
            _container!.Position = (long)(slot + 1) * _blockSize;   // +1：跳过容器头部
            _container.ReadExactly(buffer, offset, _blockSize);
        }

        /// <summary>
        /// 把容器调整到指定长度并同步 <see cref="_containerBytes"/>。
        /// **只用于两处**：重置到"只剩头部块"、以及缩容截断——**不再一次性扩到整容量**（那是老实现卡住的根因）。
        /// 增长走 <see cref="GrowToCoverSlot"/>（它还要顺带做免零填充）。
        /// </summary>
        private void EnsureContainerLength(long length)
        {
            if (_container!.Length != length)
            {
                _container.SetLength(length);
                LogService.DebugFile($"Ssd 容器尺寸已调整为 {length} 字节");
            }
            _containerBytes = length;
        }

        /// <summary>
        /// **按需、按 Slab 整块增长**：确保容器覆盖到 <paramref name="slot"/> 所在 Slab 的末尾。
        /// 扩展用 <see cref="SetFileValidData"/> 免掉文件系统的零填充（省 SSD 写放大，见设计文档 §4 D4）；
        /// 该卷不支持 VDL 语义 / 特权不可用 ⇒ 本会话门闩 <see cref="_sfvdUnavailable"/>，回退纯 SetLength。
        /// 扩展失败（多半卷满）⇒ 只关掉"扩容"能力（<see cref="_growthBlocked"/>），**不停用 L2**（§4 D5）：
        /// 已覆盖范围内的缓存照常命中，账本照样提交。
        /// </summary>
        /// <returns>true = 已覆盖该槽（或本来就在范围内）；false = 本块放弃准入</returns>
        private bool GrowToCoverSlot(int slot)
        {
            long needed = _blockSize + ((long)slot / _slotsPerSlab + 1) * _slabBytes;
            if (needed <= _containerBytes) return true;
            if (_growthBlocked) return false;

            // 扩容前守住缓存卷的预留空间：启动前的整批校验覆盖了"本程序本次选中的盘"，
            // 但外部写入 / 另一个实例仍可能在运行中把卷占满。剩余空间不足"本次增量 + 1 GiB"
            // 就只停扩容（不停 L2）——与 SetLength 失败时的降级路径完全一致。
            long delta = needed - _containerBytes;
            try
            {
                string? root = Path.GetPathRoot(_container!.Name);
                if (!string.IsNullOrEmpty(root) &&
                    new DriveInfo(root).AvailableFreeSpace < delta + MIN_KEEP_FREE_BYTES)
                {
                    _growthBlocked = true;
                    LogService.DebugFile(
                        $"SSD 二级缓存：缓存卷剩余空间不足（本次扩容需 {delta / 1024 / 1024} MiB + " +
                        $"预留 {MIN_KEEP_FREE_BYTES / 1024 / 1024} MiB）⇒ 本会话不再扩容；" +
                        "已覆盖范围继续服务，账本照常提交");
                    return false;
                }
            }
            catch (Exception ex)
            {
                // 查不到剩余空间不阻止扩容：保持原行为（真正写满时 SetLength 会失败并停扩容）
                LogService.DebugFile($"SSD 二级缓存：扩容前查询可用空间失败（按原逻辑继续）：{ex.Message}");
            }

            try
            {
                _container!.SetLength(needed);
                _containerBytes = needed;

                if (!_sfvdUnavailable && !TrySetFileValidData(_container!, needed))
                {
                    _sfvdUnavailable = true;
                    LogService.DebugFile(
                        "SSD 二级缓存：SetFileValidData 不可用（该卷不支持 VDL 语义，或特权不可用）" +
                        "⇒ 本会话容器扩展不再免零填充（功能不受影响，只是会多写一遍零）");
                }
                return true;
            }
            catch (Exception ex)
            {
                // L2 是旁路：这里是"尽力而为"的扩容，**任何失败都不许冒到上层读写路径**。
                // 绝大多数是卷满（IOException）/权限（UnauthorizedAccessException），一律按"本会话不再扩容"处理。
                _growthBlocked = true;
                LogService.DebugFile(
                    $"SSD 二级缓存：容器扩展失败（{ex.GetType().Name}: {ex.Message}）⇒ 本会话不再扩容；" +
                    "已覆盖范围继续服务，账本照常提交");
                return false;
            }
        }

        /// <summary>
        /// **缩容**：把容器截到"覆盖最大已登记槽"的 Slab 边界（回收物理空间）；无占用则只留头部块。
        /// 只在装载成功之后调用（此时所有已登记槽都在新槽数内）。**扩容不在这里预扩**——交给 <see cref="GrowToCoverSlot"/>。
        /// </summary>
        private void TruncateToUsedSlabs()
        {
            int maxUsedSlot = -1;
            for (int slot = _slotCount - 1; slot >= 0; slot--)
            {
                if (_slotBlockIndex[slot] >= 0) { maxUsedSlot = slot; break; }
            }

            long needed = maxUsedSlot < 0
                ? _blockSize
                : _blockSize + ((long)maxUsedSlot / _slotsPerSlab + 1) * _slabBytes;

            if (_containerBytes > needed)
            {
                EnsureContainerLength(needed);
                LogService.DebugFile(
                    $"SSD 二级缓存缩容：容器截到 {needed / 1024 / 1024} MB（最大已登记槽 {maxUsedSlot}）");
            }
        }

        /// <summary>
        /// 开机留痕：换一个全新的容器身份戳，写进容器头部第 0 页并**强制落盘**。
        ///
        /// `Flush(true)` 这一步不能省：若只写在系统写缓存里，进程被强杀时"本次运行已开始"这个事实没落到盘上，
        /// 盘上仍留着上一次的戳 ⇒ 下次开机会误信一份可能已被本次运行改脏的旧账本（最坏形态：读到别人的数据）。
        /// </summary>
        private void RotateContainerId()
        {
            _containerId = Random.Shared.NextInt64();

            byte[] buf = new byte[_blockSize];
            new L2ContainerHeader
            {
                ContainerId = _containerId,
                SlotCount = _slotCount,
                BlockSize = _blockSize,
                DeviceIdentity = _deviceIdentity
            }.Write(buf);

            _container!.Position = 0;
            _container.Write(buf, 0, _blockSize);
            _container.Flush(true);
        }

        /// <summary>
        /// 读容器头部并校验"是不是我们的容器"。**不再校验槽数**——允许与本次配置不同（容量缩放，见设计文档 §4 D6），
        /// 容器里记的旧槽数经 <paramref name="storedSlotCount"/> 返回，仅供日志。
        /// </summary>
        private bool TryReadContainerHeader(out long containerId, out int storedSlotCount)
        {
            containerId = 0;
            storedSlotCount = 0;
            int headerBytes = (int)Math.Min(L2LedgerFormat.ContainerHeaderPeekBytes, _container!.Length);
            if (headerBytes < CONTAINER_HASH_LEN + 8) return false;
            byte[] buf = new byte[headerBytes];
            _container!.Position = 0;
            _container.ReadExactly(buf, 0, headerBytes);

            if (!L2ContainerHeader.TryRead(buf, out L2ContainerHeader header)) return false;
            if (header.BlockSize != _blockSize) return false;
            if (header.DeviceIdentity != _deviceIdentity) return false;   // 换了另一块盘 ⇒ 容器作废

            storedSlotCount = header.SlotCount;   // 允许与本次配置不同（缩放）
            containerId = header.ContainerId;
            return true;
        }

        private void ResetToEmpty(string reason)
        {
            _blocksByIndex.Clear();
            _ghostSet.Clear();
            _mHead = _mCount = 0;
            _ghostHead = _ghostCount = 0;
            Array.Fill(_slotBlockIndex, -1L);
            Array.Fill(_slotFlags, (byte)0);
            _freeCount = 0;
            // **降序压栈** ⇒ PopFree（LIFO，取栈尾）**升序出槽** ⇒ 文件从头连续增长、不留稀疏空洞（见设计文档 §4 D3）
            for (int i = _slotCount - 1; i >= 0; i--)
            {
                _freeStack[_freeCount++] = i;
            }
            Interlocked.Exchange(ref _usedSlots, 0);
            Interlocked.Exchange(ref _holeSlots, 0);

            try
            {
                // 清空 = 只留头部块；其余空间按需再长（顺带把旧容器占的物理空间还回卷）
                if (_container!.Length != _blockSize) _container.SetLength(_blockSize);
                _containerBytes = _blockSize;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"SSD 二级缓存：容器重置为空失败：{ex.Message}");
            }

            LogService.DebugFile($"SSD 二级缓存：已重建为空缓存（{reason}）");
        }

        #endregion

        #region 索引快照

        /// <summary>
        /// 落盘索引快照——**只在停服时调用一次**，运行期一次都不写（见 关于内存缓存的进一步讨论.md §7.6）。
        ///
        /// <see cref="LedgerCommit.Dirty"/> = 2 秒内没等到在途命令结束：结构照写，但**不碰容器文件**
        /// （此刻可能还有命令在写它，而 `FileStream` 不是线程安全的），并且把身份戳写成与容器不符，
        /// 下次启动必然要求校验。见 docs/停机改造与占用查询_施工计划.md §5。
        /// </summary>
        public void CommitLedger(LedgerCommit kind, L2SourceState? sourceState = null)
        {
            if (kind == LedgerCommit.None) return;
            if (_container == null || !_persistLedger) return;

            long t0 = Environment.TickCount64;
            bool dirty = kind == LedgerCommit.Dirty;
            L2SourceState source = sourceState ?? L2SourceState.Unknown;
            try
            {
                if (!dirty) _container.Flush(true);
                if (_log != null && !_log.Faulted)
                {
                    if (!dirty)
                    {
                        if (!AppendControlLog(L2LogFrameKind.DataBarrier)) throw new IOException("metadata log append DataBarrier failed");
                        if (!AppendControlLog(L2LogFrameKind.CleanCommit, source)) throw new IOException("metadata log append CleanCommit failed");
                    }
                    else
                    {
                        if (!AppendControlLog(L2LogFrameKind.DirtyCommit)) throw new IOException("metadata log append DirtyCommit failed");
                    }
                    if (!_log.Flush(true)) throw new IOException("metadata log flush failed");
                    if (_log.Length >= CheckpointThresholdBytes)
                    {
                        WriteCheckpointInternal(dirty ? L2LedgerState.Dirty : L2LedgerState.Clean,
                            dirty ? L2SourceState.Unknown : source, _generation + 1, _log.LastLsn,
                            rotateLog: true, appendSessionStartAfterRotate: false);
                    }
                }
                else
                {
                    // 没有日志（异常降级）：退回完整检查点，至少保留可校验状态。
                    WriteCheckpointInternal(dirty ? L2LedgerState.Dirty : L2LedgerState.Clean,
                        dirty ? L2SourceState.Unknown : source, _generation + 1, 0,
                        rotateLog: false, appendSessionStartAfterRotate: false);
                }
                _lastFlushMs = Environment.TickCount64 - t0;
                LogService.DebugFile($"Ssd 账本提交（W9 {(dirty ? "脏：未等到静止，下次启动要求校验" : "干净")}）：" +
                    $"M {_mCount}、G {_ghostCount}、占用 {UsedSlots} 槽、代 {_generation}、日志 LSN {_checkpointLsn}、用时 {_lastFlushMs} ms");
            }
            catch (Exception ex)
            {
                LogService.DebugFile(
                    $"SSD 二级缓存账本提交失败（本次运行不会被下次开机认可，缓存数据本身不受影响）：{ex.Message}");
                if (_log != null && _log.Faulted) MarkLogFault(ex);
            }
        }

        private long CheckpointThresholdBytes => CheckpointThresholdOverride ?? DefaultCheckpointThresholdBytes;

        private uint HashBlock(byte[] buffer, int offset)
            => L2LedgerFormat.Hash32(buffer, offset, _blockSize);

        private bool AppendLog(L2LogOp op, int slot = 0, long block = 0, byte flags = 0, uint dataHash = 0)
        {
            if (_log == null) return true;
            if (_log.Faulted) { MarkLogFault(new IOException("L2 metadata log already faulted")); return false; }
            try
            {
                MetadataLogFaultHook?.Invoke("append");
                if (!_log.AppendOp(op, slot, block, flags, dataHash))
                {
                    MarkLogFault(new IOException("L2 metadata log append failed"));
                    return false;
                }
            }
            catch (Exception ex)
            {
                MarkLogFault(ex);
                return false;
            }

            _log.OpsSinceBarrier++;
            if (op == L2LogOp.Insert || op == L2LogOp.Update) _dataBytesSinceBarrier += _blockSize;
            if (_log.Length >= CheckpointThresholdBytes) _checkpointPending = true;
            if (!_frozen &&
                (_log.OpsSinceBarrier >= DataBarrierOpsThreshold || _dataBytesSinceBarrier >= 32L * 1024 * 1024))
            {
                CommitDataBarrier();
            }
            return true;
        }

        private bool AppendControlLog(L2LogFrameKind kind, L2SourceState source = default)
        {
            if (_log == null) return true;
            if (_log.Faulted) { MarkLogFault(new IOException("L2 metadata log already faulted")); return false; }
            try
            {
                MetadataLogFaultHook?.Invoke("append");
                if (!_log.AppendControl(kind, source))
                {
                    MarkLogFault(new IOException("L2 metadata log append failed"));
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                MarkLogFault(ex);
                return false;
            }
        }

        private void CommitDataBarrier()
        {
            if (_log == null || _log.Faulted || _container == null) return;
            try
            {
                MetadataLogFaultHook?.Invoke("barrier");
                _container.Flush(true);
                if (!AppendControlLog(L2LogFrameKind.DataBarrier)) throw new IOException("metadata log append barrier failed");
                if (!_log.Flush(true)) throw new IOException("metadata log flush barrier failed");
                _log.OpsSinceBarrier = 0;
                _dataBytesSinceBarrier = 0;
                if (_log.Length >= CheckpointThresholdBytes) _checkpointPending = true;
            }
            catch (Exception ex)
            {
                MarkLogFault(ex);
            }
        }

        private void MarkLogFault(Exception ex)
        {
            _persistLedger = false;
            _failed = true;
            LogService.DebugFile($"W9 元数据日志失败，已停用 L2 并作废本次账本（下次启动需要校验/清空）：{ex.Message}");
            try { RotateContainerId(); } catch { }
        }

        private void MaybeCheckpointPending()
        {
            if (!_checkpointPending || _frozen || _log == null || _log.Faulted || _container == null || !_persistLedger) return;
            _checkpointPending = false;
            try
            {
                MetadataLogFaultHook?.Invoke("checkpoint");
                _container.Flush(true);
                WriteCheckpointInternal(L2LedgerState.Dirty, L2SourceState.Unknown, _generation + 1, _log.LastLsn,
                    rotateLog: true, appendSessionStartAfterRotate: true);
            }
            catch (Exception ex)
            {
                MarkLogFault(ex);
            }
        }

        private void WriteCheckpointInternal(L2LedgerState state, L2SourceState sourceState, long generation,
            long checkpointLsn, bool rotateLog, bool appendSessionStartAfterRotate = false)
        {
            MetadataLogFaultHook?.Invoke("checkpoint");
            long t0 = Environment.TickCount64;
            bool clean = state == L2LedgerState.Clean;
            int mCountWrite = 0;
            for (int i = 0; i < _mCount; i++)
            {
                if (SlotOccupied(_mRing[(_mHead + i) % _mRing.Length])) mCountWrite++;
            }
            int usedSlotsWrite = (int)Interlocked.Read(ref _usedSlots);
            string tempPath = Path.Combine(_dir, IndexTempFileName);
            string indexPath = Path.Combine(_dir, IndexFileName);
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var header = new L2IndexHeader
                {
                    Version = L2LedgerFormat.IndexVersion,
                    State = state,
                    BlockSize = _blockSize,
                    SlotCount = _slotCount,
                    MCount = mCountWrite,
                    GhostCount = _ghostCount,
                    Generation = generation,
                    ContainerId = _containerId,
                    DeviceIdentity = _deviceIdentity,
                    Source = clean ? sourceState : L2SourceState.Unknown,
                    CheckpointLsn = checkpointLsn,
                    LogVersion = L2LedgerFormat.LogVersion,
                };
                fs.Write(header.ToBytes(), 0, INDEX_HEADER_SIZE);
                ulong bodyHash;
                using (var body = new HashingStream(fs))
                {
                    using (var bw = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
                    {
                        WriteRingV5(bw, _mRing, _mHead, _mCount);
                        for (int i = 0; i < _ghostCount; i++)
                        {
                            bw.Write(_ghostRing[(_ghostHead + i) % _ghostRing.Length]);
                        }
                    }
                    bodyHash = body.Hash;
                }
                byte[] trailer = new byte[8];
                BitConverter.TryWriteBytes(trailer, bodyHash);
                fs.Write(trailer, 0, trailer.Length);
                fs.Flush(true);
            }
            if (File.Exists(indexPath)) File.Replace(tempPath, indexPath, null);
            else File.Move(tempPath, indexPath);
            _generation = generation;
            _checkpointLsn = checkpointLsn;
            _checkpointPending = false;
            _dataBytesSinceBarrier = 0;
            if (rotateLog)
            {
                MetadataLogFaultHook?.Invoke("log-reset");
                _log?.Dispose();
                _log = null;
                var h = new L2LogHeader
                {
                    Generation = generation, BaseLsn = checkpointLsn, ContainerId = _containerId,
                    DeviceIdentity = _deviceIdentity, BlockSize = _blockSize, SlotCount = _slotCount,
                };
                string logPath = Path.Combine(_dir, L2LedgerFormat.LogFileName);
                if (!L2LedgerLog.ResetLogFile(logPath, h, out string err))
                    throw new IOException("L2 log reset failed: " + err);
                if (!L2LedgerLog.TryOpenAppend(logPath, h, out L2LedgerLog? log, out string openErr) || log == null)
                    throw new IOException("L2 log reopen failed: " + openErr);
                _log = log;
                if (appendSessionStartAfterRotate)
                {
                    if (!_log.AppendControl(L2LogFrameKind.SessionStart)) throw new IOException("L2 log SessionStart failed");
                    if (!_log.Flush(false)) throw new IOException("L2 log flush SessionStart failed");
                }
            }
            _lastFlushMs = Environment.TickCount64 - t0;
            LogService.DebugFile($"Ssd 检查点已刷盘（W9 {(clean ? "干净" : state.ToString())}）：M {mCountWrite}、" +
                $"G {_ghostCount}、占用 {usedSlotsWrite} 槽、代 {generation}、LSN {checkpointLsn}、用时 {_lastFlushMs} ms");
        }

        private void WriteRingV5(BinaryWriter bw, int[] ring, int head, int count)
        {
            for (int i = 0; i < count; i++)
            {
                int slot = ring[(head + i) % ring.Length];
                if (!SlotOccupied(slot)) continue;
                bw.Write(slot);
                bw.Write(_slotBlockIndex[slot]);
                bw.Write(_slotFlags[slot]);
            }
        }

        private static int TryReadIndexFileVersion(string indexPath)
        {
            try
            {
                using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < 8) return 0;
                byte[] head = new byte[8];
                fs.ReadExactly(head, 0, 8);
                if (BitConverter.ToUInt32(head, 0) != L2LedgerFormat.IndexMagic) return 0;
                return BitConverter.ToInt32(head, 4);
            }
            catch { return 0; }
        }

        private void OpenLogForAppendOrThrow(L2LogHeader expected, bool createIfMissing)
        {
            if (_log != null)
            {
                if (!L2LedgerLog.HeaderMatches(_log.Header, expected))
                    throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent"));
                return;
            }
            string logPath = Path.Combine(_dir, L2LedgerFormat.LogFileName);
            if (createIfMissing || !File.Exists(logPath))
            {
                if (!L2LedgerLog.ResetLogFile(logPath, expected, out string err))
                    throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent") + " (" + err + ")");
            }
            if (!L2LedgerLog.TryOpenAppend(logPath, expected, out L2LedgerLog? log, out string error) || log == null)
                throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent") + " (" + error + ")");
            _log = log;
        }

        private void AppendSessionStartOrThrow()
        {
            if (_log == null || !_log.AppendControl(L2LogFrameKind.SessionStart) || !_log.Flush(true))
                throw new L2LedgerUnusableException(Locale.T("engine.l2.ledgerInconsistent"));
        }
        /// <summary>W8.2-10（C-5）：装载时有效槽数上限取配置槽数与容器头槽数的较小值。</summary>
        internal static int EffectiveSlotCountForLoad(int configSlotCount, int containerSlotCount)
            => containerSlotCount > 0 ? Math.Min(configSlotCount, containerSlotCount) : configSlotCount;

        private bool TryLoadIndex(long containerId, int containerSlotCount = 0)
        {
            string indexPath = Path.Combine(_dir, IndexFileName);
            if (!File.Exists(indexPath)) return false;

            try
            {
                using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                if (fs.Length < INDEX_HEADER_SIZE + 8) return false;

                byte[] header = new byte[INDEX_HEADER_SIZE];
                fs.ReadExactly(header, 0, INDEX_HEADER_SIZE);

                if (!L2IndexHeader.TryRead(header, out L2IndexHeader h)) return false;
                if (h.Version != L2LedgerFormat.IndexVersionV4) return false;
                if (h.BlockSize != _blockSize || h.SlotCount <= 0) return false;
                if (h.ContainerId != containerId) return false;   // 容器被重建过（例如只删了 cache.dat）
                if (h.State != L2LedgerState.Clean) return false; // 脏 / 失效账本一律交给预检
                if (h.DeviceIdentity != _deviceIdentity) return false;

                int mCount = h.MCount;
                int ghostCount = h.GhostCount;
                long generation = h.Generation;

                // **计数用头部值做 sanity 上界**（头部有 hash 校验、可信）：容量缩放后不能再拿当前数组长度当界，
                // 否则损坏文件里一个巨大的计数会变成长时间循环 / _ghostSet 膨胀（见设计文档 §5 D6）。
                if (mCount < 0 || mCount > h.SlotCount) return false;
                if (ghostCount < 0 || ghostCount > (long)h.SlotCount * 4) return false;

                _loadedSourceState = h.Source;

                // 每个槽（下标）只能出现一次，且必须与环上的块号对得上。
                // 最危险的形态是"块索引指向的槽不在环上"——那个槽会被当成空闲复用，旧条目就会读到别人的数据。
                bool[] ringed = new bool[_slotCount];
                // W8.2-10（C-5）：容器头记的槽数若比本次配置小，装载时按更小的那个再夹一次，
                // 防止校验丢弃的越界正文条目在容量调大后被重新载入（首次读会越界）。
                int effectiveSlotCount = EffectiveSlotCountForLoad(_slotCount, containerSlotCount);
                int registered = 0;
                int dropped = 0;   // 超出本次容量的旧槽条目（缩容时丢弃）

                using (var body = new HashingStream(fs))
                {
                    using (var br = new BinaryReader(body, Encoding.UTF8, leaveOpen: true))
                    {
                        if (!ReadRing(br, _mRing, ref _mHead, ref _mCount, mCount, effectiveSlotCount,
                                ringed, ref registered, ref dropped))
                            return false;

                        // ghost：超出新上限的部分丢弃，**保留较新的那批**（跳过最老的，与 FIFO 语义一致）；
                        // 新上限为 0 时一条都不留（否则会写下 ghostCount>ghostLimit 的账本，下次装载被 sanity 拦掉）
                        int ghostKeep = Math.Max(0, Math.Min(ghostCount, _ghostLimit));
                        int ghostSkip = ghostCount - ghostKeep;
                        for (int i = 0; i < ghostCount; i++)
                        {
                            long blockIndex = br.ReadInt64();
                            if (i < ghostSkip) continue;
                            _ghostRing[(_ghostHead + _ghostCount) % _ghostRing.Length] = blockIndex;
                            _ghostCount++;
                            _ghostSet.Add(blockIndex);
                        }
                    }

                    ulong bodyHash = body.Hash;      // 先取哈希，再读尾部（尾部本身不参与计算）
                    byte[] trailer = new byte[8];
                    fs.ReadExactly(trailer, 0, 8);
                    if (BitConverter.ToUInt64(trailer, 0) != bodyHash) return false;
                }

                // 交叉校验：① "登记 + 丢弃"必须等于头部记的条目数（缩容丢掉的也计入）；
                //            ② 块索引的条目数必须等于登记数（两者都从同一批环条目重建，不等说明正文被改过）
                if (registered + dropped != mCount) return false;
                if (_blocksByIndex.Count != registered) return false;

                // 未出现在任何环上的槽 ⇒ 空闲。**降序压栈 ⇒ PopFree 升序出槽**（文件从头连续增长，见 §4 D3）
                _freeCount = 0;
                for (int slot = _slotCount - 1; slot >= 0; slot--)
                {
                    if (!ringed[slot]) _freeStack[_freeCount++] = slot;
                }
                Interlocked.Exchange(ref _usedSlots, registered);

                if (dropped > 0)
                {
                    LogService.DebugFile(
                        $"Ssd 索引载入：容量缩放丢弃 {dropped} 个超出新容量的槽条目（保留 {registered} 个）");
                }

                LogService.DebugFile($"Ssd 索引载入成功：代 {generation}、容器 id=0x{containerId:X16}");
                _generation = generation;   // 代次跨运行延续（纯诊断，用于确认"第 N 次正常关服留下了账本"）
                return true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"Ssd 索引载入失败（将重建）：{ex.GetType().Name} {ex.Message}");
                return false;
            }
        }

        private bool TryLoadIndexV5(long containerId, int containerSlotCount = 0)
        {
            string indexPath = Path.Combine(_dir, IndexFileName);
            if (!File.Exists(indexPath)) return false;
            try
            {
                using var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                if (fs.Length < INDEX_HEADER_SIZE + 8) return false;
                byte[] headerBytes = new byte[INDEX_HEADER_SIZE];
                fs.ReadExactly(headerBytes, 0, INDEX_HEADER_SIZE);
                if (!L2IndexHeader.TryRead(headerBytes, out L2IndexHeader h)) return false;
                if (h.Version != L2LedgerFormat.IndexVersion) return false;
                if (h.LogVersion != L2LedgerFormat.LogVersion) return false;
                if (h.State == L2LedgerState.Stale) return false;
                if (h.BlockSize != _blockSize || h.SlotCount <= 0) return false;
                if (h.ContainerId != containerId) return false;
                if (h.DeviceIdentity != _deviceIdentity) return false;
                int mCount = h.MCount;
                int ghostCount = h.GhostCount;
                if (mCount < 0 || mCount > h.SlotCount) return false;
                if (ghostCount < 0 || ghostCount > (long)h.SlotCount * 4) return false;
                _loadedSourceState = h.Source;
                _generation = h.Generation;
                _checkpointLsn = h.CheckpointLsn;
                int effectiveSlotCount = EffectiveSlotCountForLoad(_slotCount, containerSlotCount);
                bool[] ringed = new bool[_slotCount];
                int registered = 0, dropped = 0;
                ulong bodyHash;
                using (var body = new HashingStream(fs))
                {
                    using (var br = new BinaryReader(body, Encoding.UTF8, leaveOpen: true))
                    {
                        for (int i = 0; i < mCount; i++)
                        {
                            int slot = br.ReadInt32();
                            long block = br.ReadInt64();
                            byte flags = br.ReadByte();
                            if (slot < 0) return false;
                            if (block < 0) continue;
                            if (slot >= effectiveSlotCount) { dropped++; continue; }
                            if (ringed[slot]) return false;
                            ringed[slot] = true;
                            if (_slotBlockIndex[slot] >= 0) return false;
                            _slotBlockIndex[slot] = block;
                            _slotFlags[slot] = flags;
                            if (!_blocksByIndex.TryAdd(block, slot)) return false;
                            _mRing[_mCount++] = slot;
                            registered++;
                        }
                        int ghostKeep = Math.Max(0, Math.Min(ghostCount, _ghostLimit));
                        int ghostSkip = ghostCount - ghostKeep;
                        for (int i = 0; i < ghostCount; i++)
                        {
                            long blockIndex = br.ReadInt64();
                            if (i < ghostSkip) continue;
                            _ghostRing[(_ghostHead + _ghostCount) % _ghostRing.Length] = blockIndex;
                            _ghostCount++;
                            _ghostSet.Add(blockIndex);
                        }
                    }
                    bodyHash = body.Hash;
                    byte[] trailer = new byte[8];
                    fs.ReadExactly(trailer, 0, 8);
                    if (BitConverter.ToUInt64(trailer, 0) != bodyHash) return false;
                }
                if (registered + dropped != mCount) return false;
                if (_blocksByIndex.Count != registered) return false;
                _mHead = 0;
                Interlocked.Exchange(ref _usedSlots, registered);
                _holeSlots = 0;

                string logPath = Path.Combine(_dir, L2LedgerFormat.LogFileName);
                var expectedHeader = new L2LogHeader
                {
                    Generation = h.Generation, BaseLsn = h.CheckpointLsn, ContainerId = containerId,
                    DeviceIdentity = _deviceIdentity, BlockSize = _blockSize, SlotCount = h.SlotCount,
                };
                if (File.Exists(logPath))
                {
                    if (!L2LedgerLog.TryReadFile(logPath, out L2LogHeader logHeader, out List<L2LogFrame> frames,
                            out long validLength, out string readError))
                    {
                        LogService.DebugFile($"W9 日志读取失败：{readError}");
                        return false;
                    }
                    if (!L2LedgerLog.HeaderMatches(logHeader, expectedHeader))
                    {
                        LogService.DebugFile("W9 日志头与检查点不匹配");
                        return false;
                    }
                    if (frames.Count == 0)
                    {
                        if (h.State == L2LedgerState.Dirty) return false;
                    }
                    else
                    {
                        L2LogFrame lastFrame = frames[frames.Count - 1];
                        if (lastFrame.Kind == L2LogFrameKind.DirtyCommit) return false;
                        ReplayedLogRecords = L2LedgerLog.CountOps(frames);
                        if (!ApplyLogRecords(frames, effectiveSlotCount)) return false;
                    }
                    OpenLogForAppendOrThrow(expectedHeader, createIfMissing: false);
                    AppendSessionStartOrThrow();
                }
                else
                {
                    if (h.State == L2LedgerState.Dirty) return false;
                    OpenLogForAppendOrThrow(expectedHeader, createIfMissing: true);
                    AppendSessionStartOrThrow();
                }
                // 重建空闲栈（非环上的槽才是空闲）并重算空洞
                _freeCount = 0;
                var ringedFinal = new bool[_slotCount];
                for (int i = 0; i < _mCount; i++)
                {
                    int slot = _mRing[(_mHead + i) % _mRing.Length];
                    if (slot < 0 || slot >= _slotCount || ringedFinal[slot]) return false;
                    ringedFinal[slot] = true;
                }
                long holes = 0, used = 0;
                for (int slot = 0; slot < _slotCount; slot++)
                {
                    if (_slotBlockIndex[slot] >= 0) used++;
                    else if (ringedFinal[slot]) holes++;
                }
                for (int slot = _slotCount - 1; slot >= 0; slot--)
                {
                    if (!ringedFinal[slot])
                    {
                        if (_slotBlockIndex[slot] >= 0) return false;
                        _freeStack[_freeCount++] = slot;
                    }
                }
                if (used != _blocksByIndex.Count) return false;
                Interlocked.Exchange(ref _usedSlots, used);
                _holeSlots = holes;
                LogService.DebugFile($"W9 索引载入成功：代 {_generation}、容器 id=0x{containerId:X16}、LSN {_checkpointLsn}、" +
                    $"重放 {ReplayedLogRecords} 条、占用 {used} 槽、空洞 {holes}");
                return true;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"W9 索引载入失败：{ex.GetType().Name} {ex.Message}");
                return false;
            }
        }

        private bool ApplyLogRecords(List<L2LogFrame> frames, int effectiveSlotCount)
        {
            var inRing = new bool[_slotCount];
            for (int i = 0; i < _mCount; i++)
            {
                int slot = _mRing[(_mHead + i) % _mRing.Length];
                if (slot < 0 || slot >= _slotCount) return false;
                inRing[slot] = true;
            }
            var tailHashes = new Dictionary<int, uint>();
            long used = Interlocked.Read(ref _usedSlots);
            long holes = _holeSlots;
            void ClearSlotMapping(int slot, bool makeHole)
            {
                long b = _slotBlockIndex[slot];
                if (b >= 0)
                {
                    if (_blocksByIndex.TryGetValue(b, out int mapped) && mapped == slot) _blocksByIndex.Remove(b);
                    _slotBlockIndex[slot] = -1;
                    _slotFlags[slot] = 0;
                    used--;
                    if (makeHole) holes++;
                }
            }
            foreach (L2LogFrame frame in frames)
            {
                if (frame.Lsn <= _checkpointLsn) continue;
                if (frame.Kind == L2LogFrameKind.DataBarrier)
                {
                    tailHashes.Clear();
                    continue;
                }
                if (frame.Kind != L2LogFrameKind.OpBatch) continue;
                foreach (L2LogOpData op in frame.Ops)
                {
                    switch (op.Op)
                    {
                        case L2LogOp.Insert:
                        {
                            int slot = op.Slot;
                            if (slot < 0 || slot >= effectiveSlotCount || op.Block < 0) return false;
                            if (inRing[slot] || _slotBlockIndex[slot] >= 0) return false;
                            if (_blocksByIndex.ContainsKey(op.Block)) return false;
                            _slotBlockIndex[slot] = op.Block;
                            _slotFlags[slot] = op.Flags;
                            _blocksByIndex[op.Block] = slot;
                            inRing[slot] = true;
                            if (_mCount >= _mRing.Length) return false;
                            _mRing[(_mHead + _mCount) % _mRing.Length] = slot;
                            _mCount++;
                            used++;
                            if (op.DataHash != 0) tailHashes[slot] = op.DataHash;
                            break;
                        }
                        case L2LogOp.Update:
                        {
                            int slot = op.Slot;
                            if (slot < 0 || slot >= effectiveSlotCount) return false;
                            if (_slotBlockIndex[slot] != op.Block) return false;
                            _slotFlags[slot] = op.Flags;
                            if (op.DataHash != 0) tailHashes[slot] = op.DataHash;
                            break;
                        }
                        case L2LogOp.Invalidate:
                        {
                            int slot = op.Slot;
                            if (slot < 0 || slot >= effectiveSlotCount) return false;
                            if (_slotBlockIndex[slot] != op.Block) return false;
                            _blocksByIndex.Remove(op.Block);
                            _slotBlockIndex[slot] = -1;
                            _slotFlags[slot] = 0;
                            used--;
                            holes++;
                            tailHashes.Remove(slot);
                            break;
                        }
                        case L2LogOp.RingPop:
                        {
                            int slot = op.Slot;
                            if (slot < 0 || slot >= effectiveSlotCount) return false;
                            if (_mCount <= 0) return false;
                            int expectedSlot = _mRing[_mHead];
                            if (expectedSlot != slot) return false;
                            _mHead = (_mHead + 1) % _mRing.Length;
                            _mCount--;
                            inRing[slot] = false;
                            if (_slotBlockIndex[slot] < 0) holes--;
                            break;
                        }
                        case L2LogOp.RingPush:
                        {
                            int slot = op.Slot;
                            if (slot < 0 || slot >= effectiveSlotCount) return false;
                            if (inRing[slot]) return false;
                            if (_slotBlockIndex[slot] < 0) return false;
                            _slotFlags[slot] = op.Flags;
                            if (_mCount >= _mRing.Length) return false;
                            _mRing[(_mHead + _mCount) % _mRing.Length] = slot;
                            _mCount++;
                            inRing[slot] = true;
                            break;
                        }
                        case L2LogOp.Discard:
                        {
                            int slot = op.Slot;
                            if (slot < 0 || slot >= effectiveSlotCount) return false;
                            if (_slotBlockIndex[slot] < 0 || inRing[slot]) return false;
                            long b = _slotBlockIndex[slot];
                            if (_blocksByIndex.TryGetValue(b, out int mapped) && mapped == slot) _blocksByIndex.Remove(b);
                            _slotBlockIndex[slot] = -1;
                            _slotFlags[slot] = 0;
                            used--;
                            tailHashes.Remove(slot);
                            break;
                        }
                        default:
                            return false;
                    }
                }
            }
            // 仅校验最后一个 DataBarrier 之后涉及的数据块（尾部有界），失败按 miss 丢弃，不返回错误数据。
            if (tailHashes.Count > 0 && _container != null)
            {
                byte[] buf = new byte[_blockSize];
                foreach (var kv in tailHashes)
                {
                    int slot = kv.Key;
                    if (_slotBlockIndex[slot] < 0) continue;
                    bool ok = false;
                    try
                    {
                        long offset = (long)(slot + 1) * _blockSize;
                        if (offset + _blockSize <= _container.Length)
                        {
                            _container.Position = offset;
                            _container.ReadExactly(buf, 0, _blockSize);
                            ok = L2LedgerFormat.Hash32(buf, 0, _blockSize) == kv.Value;
                        }
                    }
                    catch { ok = false; }
                    if (!ok)
                    {
                        bool makeHole = inRing[slot];
                        ClearSlotMapping(slot, makeHole);
                        DroppedLogTailRecords++;
                    }
                }
            }
            Interlocked.Exchange(ref _usedSlots, used);
            _holeSlots = holes;
            return true;
        }
        /// <summary>读一个 FIFO 环：按 (槽号, 全局块号, 标志位) 逐条重建块索引；空洞（块号 &lt; 0）压缩掉</summary>
        private bool ReadRing(BinaryReader br, int[] ring, ref int head, ref int count, int entryCount,
            int effectiveSlotCount,
            bool[] ringed, ref int registered, ref int dropped)
        {
            int read = 0;
            for (int i = 0; i < entryCount; i++)
            {
                int slot = br.ReadInt32();
                long blockIndex = br.ReadInt64();
                byte flags = br.ReadByte();

                if (slot < 0) return false;
                if (blockIndex < 0) continue;               // 空洞：不入环，槽位保持空闲

                // **容量缩放**：旧账本里超出本次容量的槽一律丢弃（其余原槽位不动，相对顺序不变）
                if (slot >= effectiveSlotCount) { dropped++; continue; }

                if (ringed[slot]) return false;             // 同一个槽不能同时出现在两个环上
                ringed[slot] = true;
                if (_slotBlockIndex[slot] >= 0) return false;

                _slotBlockIndex[slot] = blockIndex;
                _slotFlags[slot] = flags;
                if (!_blocksByIndex.TryAdd(blockIndex, slot)) return false;   // 同一个块号不能被两个槽登记

                registered++;
                ring[read++] = slot;
            }

            head = 0;
            count = read;
            return true;
        }

        private static ulong Hash(byte[] data, int offset, int count)
        {
            // FNV-1a 64：够用的完整性校验（不引入新依赖），配合"原子替换"足以挡住撕裂与错配
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < count; i++)
            {
                h ^= data[offset + i];
                h *= 1099511628211UL;
            }
            return h;
        }

        /// <summary>把写入/读出的字节流增量喂给 FNV-1a 的包装流（写与读各用一次）</summary>
        private sealed class HashingStream : Stream
        {
            private readonly Stream _inner;
            public ulong Hash { get; private set; } = 14695981039346656037UL;

            public HashingStream(Stream inner) => _inner = inner;

            private void Accumulate(ReadOnlySpan<byte> buffer)
            {
                ulong h = Hash;
                for (int i = 0; i < buffer.Length; i++)
                {
                    h ^= buffer[i];
                    h *= 1099511628211UL;
                }
                Hash = h;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

            public override void Flush() => _inner.Flush();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                int n = _inner.Read(buffer);
                Accumulate(buffer.Slice(0, n));
                return n;
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Accumulate(buffer);
                _inner.Write(buffer);
            }
        }

        #endregion

        #region 释放

        /// <summary>
        /// `IDisposable` 兜底：先尝试提交干净账本，再释放容器。正常停服**不**走这里
        /// （停机序列显式分开调用 <see cref="CommitLedger"/> 与 <see cref="Release"/>）。
        /// </summary>
        public void Dispose()
        {
            CommitLedger(LedgerCommit.Clean);
            Release();
        }

        /// <summary>
        /// 释放容器与目录锁。**必须等所有在途命令真正退出后调用**（停机序列的 ④b）：
        /// 容器 `FileStream` 会被并发写，提前 Dispose 会让命令撞上已释放的句柄。
        /// 账本提交是另一件事，见 <see cref="CommitLedger"/>。
        /// </summary>
        public void Release()
        {
            try { _log?.Dispose(); } catch { }
            _log = null;
            try { _container?.Dispose(); }
            catch (Exception ex)
            {
                LogService.DebugFile($"SSD 二级缓存：关闭容器失败：{ex.Message}");
            }
            finally
            {
                _container = null;
                try { _lockFile?.Dispose(); }
                catch (Exception ex)
                {
                    LogService.DebugFile($"SSD 二级缓存：关闭目录锁失败：{ex.Message}");
                }
                finally { _lockFile = null; }
            }
        }

        #endregion

        #region Win32 API

        // ===== 免零填充：把容器的"有效数据长度（VDL）"直接推到新长度 =====
        // 文件系统扩展文件时默认要保证新区域"读出来是 0"，代价是把这批簇写一遍零（大 L2 启动卡住的根因）。
        // SetFileValidData 声明"这段已是有效数据"，从而免掉零填充。前提是**该卷实现并保留 VDL 语义**
        // （NTFS / ReFS 可以，FAT32 / exFAT 不行），且调用方持有 SE_MANAGE_VOLUME_NAME 特权。
        // 我们**不预判文件系统**：直接调，失败就置 _sfvdUnavailable 门闩回退纯 SetLength。

        private static readonly object _privilegeLock = new();
        private static bool _privilegeReady;

        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const string SE_MANAGE_VOLUME_NAME = "SeManageVolumePrivilege";

        /// <summary>
        /// 启用 SE_MANAGE_VOLUME_NAME（管理员默认持有但**被禁用**，需显式启用）。进程级、只需一次。
        /// 加锁是因为"首次触发"可能来自构造线程与 target 工作线程两处（改的是进程 token）。
        /// </summary>
        private static bool TryEnableVolumePrivilege()
        {
            if (_privilegeReady) return true;
            lock (_privilegeLock)
            {
                if (_privilegeReady) return true;

                IntPtr token = IntPtr.Zero;
                try
                {
                    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                        return false;
                    if (!LookupPrivilegeValue(null, SE_MANAGE_VOLUME_NAME, out LUID luid))
                        return false;

                    var tp = new TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Privileges = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED }
                    };
                    if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                        return false;
                    // AdjustTokenPrivileges "成功"也可能什么都没改（ERROR_NOT_ALL_ASSIGNED）
                    if (Marshal.GetLastWin32Error() != 0) return false;

                    _privilegeReady = true;
                    return true;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    if (token != IntPtr.Zero) CloseHandle(token);
                }
            }
        }

        /// <summary>把容器的有效数据长度推到 <paramref name="length"/>（免零填充）。任一前提不满足返回 false。</summary>
        private static bool TrySetFileValidData(FileStream container, long length)
        {
            try
            {
                if (!TryEnableVolumePrivilege()) return false;
                return SetFileValidData(container.SafeFileHandle, length);
            }
            catch
            {
                return false;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileValidData(SafeFileHandle hFile, long validDataLength);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID_AND_ATTRIBUTES
        {
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privileges;
        }

        #endregion
    }

    /// <summary>
    /// "**L2 账本存在但不可用**"——在 <see cref="SsdCacheService"/> 构造时抛出（构造函数没法返回结果），
    /// 由 <see cref="TargetService"/> 转成"启动失败"报给 UI。
    ///
    /// 四种情形：**不完整**（只有容器或只有索引）、**不属于这块盘**、**盘原本联机**（上次运行之后可能被写过）、
    /// **身份戳不符**（上次没正常关服）。
    ///
    /// 为什么是异常而不是"静默重建"：约定的职责边界是**拦截一律在 UI 的启动前预检**（清空 / 校验后保留都
    /// 在那里问），引擎只做加速；引擎这边再遇到不自洽，说明 UI 与引擎看到的状态不一致（或有人绕过 UI），
    /// 此时悄悄丢掉整层缓存会让人不知不觉——所以要报出来。
    /// </summary>
    public sealed class L2LedgerUnusableException : Exception
    {
        public L2LedgerUnusableException(string message) : base(message) { }
    }

    /// <summary>
    /// L2 元数据常驻内存估算超过物理内存预算（W4）。构造大数组之前抛出，避免 OOM。
    /// 与“账本不可用”区分：账本本身可能没问题，只是这次配置太大。
    /// </summary>
    public sealed class L2MemoryBudgetException : Exception
    {
        public L2MemoryBudgetException(string message) : base(message) { }
    }

    /// <summary>
    /// 【管理 L2】一份 L2 缓存目录的**只读**描述（见 <see cref="SsdCacheService.DescribeAllL2Caches"/>）。
    /// 只列事实：文件在不在、多大、是不是我们的容器、认不认得属主盘、是不是配置里当前那份。
    /// </summary>
    public sealed class L2CacheInfo
    {
        /// <summary>缓存目录（绝对路径、无尾斜杠）</summary>
        public string Directory { get; init; } = string.Empty;

        /// <summary>所在卷根（如 <c>D:\</c>）</summary>
        public string DriveRoot { get; init; } = string.Empty;

        public string ContainerPath { get; init; } = string.Empty;
        public string IndexPath { get; init; } = string.Empty;

        /// <summary>单实例锁文件路径——**删除前要用它做闸**（引擎与校验器都以 <c>FileShare.None</c> 持有它）</summary>
        public string LockPath { get; init; } = string.Empty;

        public bool ContainerExists { get; init; }
        public bool IndexExists { get; init; }
        public long ContainerBytes { get; init; }
        public long IndexBytes { get; init; }
        /// <summary>W9：append-only 元数据日志当前字节数（不含临时文件）。</summary>
        public long LogBytes { get; init; }

        /// <summary>容器头的 magic / version / 校验和都通过 = 确实是本程序的容器（否则是无法识别的残留）</summary>
        public bool Recognized { get; init; }

        /// <summary>账本整体状态（干净 / 脏 / 失效 / 损坏 / 旧格式）</summary>
        public L2LedgerStatus Status { get; init; }

        /// <summary>容器头里记的格式版本（0 = 读不到）</summary>
        public int ContainerVersion { get; init; }

        /// <summary>索引头里记的格式版本（0 = 读不到）</summary>
        public int IndexVersion { get; init; }

        /// <summary>容器头记的槽位数（0 = 未知；仅 <see cref="Recognized"/> 为真时有意义）</summary>
        public int StoredSlots { get; init; }

        /// <summary>容器头记的块字节数（0 = 未知）。与本次几何不一致 ⇒ 块大小不符，只能清空重建</summary>
        public int StoredBlockBytes { get; init; }

        /// <summary>容器头记的**归属身份散列**（0 = 未知）；用来和配置里每盘条目匹配</summary>
        public long OwnerIdentity { get; init; }

        /// <summary>配置里对应条目的盘身份串（`型号|序列号`）；未登记时为空串</summary>
        public string ConfiguredDiskIdentity { get; init; } = string.Empty;

        /// <summary>配置里对应条目的容量上限（字节）；未登记时为 0</summary>
        public long ConfiguredMaxBytes { get; init; }

        /// <summary>
        /// 上次是否**正常关服**（索引里的身份戳 == 容器头当前的戳）。
        /// <c>null</c> = 判断不了（容器无法识别 / 索引缺失或头部不合法）。
        /// </summary>
        public bool? LastShutdownClean { get; init; }

        /// <summary>是否是配置里**当前**使用的那个缓存目录</summary>
        public bool IsConfigured { get; init; }

        public long TotalBytes => ContainerBytes + IndexBytes + LogBytes;
    }
}
