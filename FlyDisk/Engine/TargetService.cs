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
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using DiskAccessLibrary;
using DiskAccessLibrary.Win32;
using ISCSI.Logging;
using ISCSI.Server;
using FlyDisk.Localization;
using FlyDisk.Models;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 目标生命周期：**校验 → 整盘脱机 → 独占打开 → 装缓存 → 起 iSCSI target**，以及反向的停止。
    ///
    /// 这就是阶段一的"服务宿主"在阶段二的位置——只是它不再挂文件系统，而是提供一个块设备。
    /// 单进程形态下它同时是 UI 的数据源（<see cref="CreateSnapshot"/>）。
    ///
    /// 启动顺序里有两条硬约束：
    /// 1. **先脱机再独占打开**：宿主 NTFS 必须先退场（否则两套 NTFS 同管一批扇区必然损坏），
    ///    脱机后卷被卸载，此时才拿得到 <c>dwShareMode = 0</c> 的独占句柄（见 <see cref="PhysicalDiskHandle"/>）；
    /// 2. **校验在脱机之前**：块大小、系统盘、可移动介质、是否机械盘、L2 目录是否落在同一块盘上——
    ///    这些都要在"还能读到卷/设备信息"的时候判定，且失败时系统状态一点都没动。
    ///
    /// 停止顺序：**先拒绝"还有连接在用时"的停止 → 停 target → 确认没有在途命令 → 冻结并落盘 L2 账本 →
    /// 关句柄（盘保持脱机）**。
    /// 关句柄不联机是刻意选择（盘归本程序管，见 <see cref="PhysicalDiskHandle"/> 类注释）。
    /// </summary>
    public sealed class TargetService
    {
        private readonly DiskConfig _config;

        /// <summary>本次会话的块几何（启动校验时按"该盘的 L2 条目 + 源盘扇区"推导，随后交给缓存与 LUN）</summary>
        private BlockGeometry? _geometry;

        /// <summary>本地源盘的身份串（远程形态为 null）：决定"用哪个 L2 条目的块大小"</summary>
        private string? _diskIdentity;

        /// <summary>本地形态的独占盘句柄（**远程形态为 null**——那边没有本地源盘要管）</summary>
        private PhysicalDiskHandle? _device;

        /// <summary>当前块源（本地 = 上面的句柄；远程 = 协议客户端）。缓存与 LUN 后端只认它</summary>
        private IBlockSource? _source;

        /// <summary>当前块源的描述：INQUIRY 上报与统计展示都取自它（**不区分形态**）</summary>
        private BlockSourceInfo? _sourceInfo;

        private CacheService? _cache;
        private CachedPhysicalDisk? _disk;

        /// <summary>本地会话开始时读到的 SMART 计数（用于停服时证明计数通道是活的；远程为 default）</summary>
        private SmartCounterSnapshot _sourceCountersAtStart;

        /// <summary>
        /// 本次会话登录后新出现的克隆盘号（iSCSI 会话枚举出来的那些盘）。
        /// 用途：占用查询的选盘框标注"(加速中)"；强制停止后"重新联机"的守卫（同签名双盘）。
        /// 停止时清空。
        /// </summary>
        private int[] _cloneDiskNumbers = Array.Empty<int>();

        /// <summary>克隆盘号（未加速 / 已停止时为空）</summary>
        public IReadOnlyList<int> CloneDiskNumbers => Volatile.Read(ref _cloneDiskNumbers);

        /// <summary>
        /// 克隆盘数据卷当前盘符（如 <c>"F:"</c>）；未加速 / 未识别到为空串。
        /// 来源：Windows 自动还原的盘符，或本引擎在 Windows 未还原时自动补分的盘符
        /// （见 <see cref="VolumeOccupancy.EnsureCloneVolumeDriveLetter"/>）。
        /// </summary>
        public string CloneDriveLetter { get; private set; } = string.Empty;

        /// <summary>首选克隆盘符（上次记忆的 / 源盘原盘符），仅在 Windows 未自动还原盘符时用</summary>
        private readonly string _preferredCloneLetter;
        private ISCSITarget? _target;
        private ISCSIServer? _server;
        private readonly object _lifecycleLock = new();
        private int _cleanupPending;

        /// <summary>
        /// 关闭命令入口后，判定"是否还有在途命令"的等待上限（毫秒）。
        ///
        /// 它**只是一个判据**：等不到就落脏账本，然后继续等——真正的资源释放（④b/⑤）永远排在
        /// "真正空闲"之后，没有超时能越过它。见 docs/停机改造与占用查询_施工计划.md §4。
        /// </summary>
        private const int StopIdleProbeMs = 2000;

        /// <summary>
        /// 无限期等待在途命令时，每隔多久往诊断日志里写一行"仍在等待"。
        /// 只影响日志，不影响等待本身。
        /// </summary>
        private const int IdleLogIntervalMs = 60000;

        /// <summary>
        /// 发起端：target 起来之后自动把盘挂回系统视野、停止时自动摘除（见 后续待办.md 待办 3）。
        /// 本程序同时是目标端与发起端，两条链各走各的（TalAloni 服务器 ↔ iscsidsc 客户端）。
        /// </summary>
        private readonly IscsiInitiator _initiator = new();

        public TargetService(DiskConfig config, string preferredCloneLetter = "")
        {
            _config = config;
            _preferredCloneLetter = preferredCloneLetter ?? string.Empty;
        }

        /// <summary>target 是否正在提供块设备</summary>
        public bool IsRunning => Volatile.Read(ref _server) != null;

        /// <summary>停服超时后仍有命令在途，后台持有资源直到命令退出；期间禁止重启或联机</summary>
        public bool IsStopping => Volatile.Read(ref _cleanupPending) != 0;

        /// <summary>上一次停止提交的账本类型（供界面在日志里写"干净 / 脏"）</summary>
        public LedgerCommit LastLedgerCommit { get; private set; }

        public DiskConfig Config => _config;

        /// <summary>当前块源的描述（未启动时为 null）</summary>
        public BlockSourceInfo? SourceInfo => _sourceInfo;

        /// <summary>当前本地目标盘的盘号（**远程形态为 -1**；未启动时也是 -1）。仅用于日志与提示文案</summary>
        public int LocalDiskNumber => _device?.DiskNumber ?? -1;

        /// <summary>监听端点文本（如 "127.0.0.1:3260"）</summary>
        public string ListenEndpoint => $"{_config.ListenAddress}:{_config.ListenPort}";

        /// <summary>缓存引擎（未启动时为 null；Inspector 要的统计走 <see cref="CreateSnapshot"/>）</summary>
        public CacheService? Cache => _cache;

        /// <summary>
        /// 发起程序登录成功（iSCSI 连接已建立）时触发，参数为发起程序名与它所在的端点。
        /// **在库的工作线程上抛出**——订阅方（UI）自行切回自己的线程。
        /// </summary>
        public event Action<string, string>? OnInitiatorConnected;

        /// <summary>
        /// 当前仍连着本 target 的 iSCSI 连接数：<c>0</c> = 没有发起程序挂着，<c>-1</c> = 查询失败（未知）。
        /// 库的公开 API 里没有会话查询（<c>SessionManager</c> 是 internal），所以判据取"本机监听端口上还有
        /// ESTABLISHED 的 TCP 连接"——它正是"上层还挂着这块盘"的信号，且不碰库的内部实现。
        /// **未知（-1）时调用方不应拒绝**：探不到不等于没人连着，否则会把用户卡死在停不下来的状态。
        /// </summary>
        public int GetActiveConnectionCount()
        {
            try
            {
                int count = 0;
                foreach (TcpConnectionInformation connection in
                         IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
                {
                    if (connection.State == TcpState.Established &&
                        connection.LocalEndPoint.Port == _config.ListenPort)
                    {
                        count++;
                    }
                }
                return count;
            }
            catch (Exception ex)
            {
                LogService.DebugFile(
                    $"iSCSI 目标：查询活动 TCP 连接失败（按“未知”处理，不拦停止）：{ex.Message}");
                return -1;
            }
        }

        /// <summary>
        /// 摘掉自动挂载的会话后，等那条 TCP 连接真正从 ESTABLISHED 列表里消失（最多约 2 秒）。
        /// 不等的话，紧接着的"有连接就拒绝停止"会把自己刚摘掉的那条又数进去，把用户卡住。
        /// 未知（-1）时直接返回——探不到不等于有人连着（口径同 <see cref="GetActiveConnectionCount"/>）。
        /// </summary>
        private void WaitForAutoConnectionGone()
        {
            for (int i = 0; i < 10; i++)
            {
                if (GetActiveConnectionCount() <= 0) return;
                Thread.Sleep(200);
            }
        }

        #region 启动与停止

        /// <summary>
        /// 【本地形态】启动。
        ///
        /// **预期内的失败通过返回值上报**（<see cref="EngineOutcome.Rejected"/>）：选错盘 / 参数不对。
        /// **"要不要清掉 / 要不要校验 L2 账本"一律不在这里判**——那全部由 UI 的启动前预检做完
        /// （`Form1.PrepareL2BeforeStart`），引擎只做加速，见 AGENTS.md §2.3 的职责边界。
        /// 异常只留给真出错（打开盘 / 建缓存 / 起 target 的意外），那时盘会恢复成打开前的样子。
        /// </summary>
        /// <param name="target">
        /// 用户刚刚在「选择硬盘」里选定的那块盘。**每次启动都要重新选**（见 后续待办.md 第一节的"选盘时机"）——
        /// 配置里只留一个"上次的选择"用于默认选中，绝不作为启动依据。
        /// </param>
        /// <param name="allowOnlineLedger">
        /// **仅当用户在预检里明确选了「无视风险启动」时为 true**：允许在"盘原本联机"时装载 L2 账本。
        /// 引擎不按设备类型自行放行，默认 false（见 AGENTS.md §2.3）。
        /// </param>
        public EngineResult Start(PhysicalDiskInfo target, bool allowOnlineLedger = false)
        {
            lock (_lifecycleLock)
            {
                EngineResult pending = EnsureCleanupComplete();
                if (!pending.Ok) return pending;
                return StartLocalCore(target, allowOnlineLedger);
            }
        }

        /// <summary>还在"停服收尾"里就不许启动（见 <see cref="IsStopping"/>）</summary>
        private EngineResult EnsureCleanupComplete()
        {
            return IsStopping ? EngineResult.Reject(Locale.T("engine.stop.pending")) : EngineResult.Success;
        }

        private EngineResult StartLocalCore(PhysicalDiskInfo target, bool allowOnlineLedger = false)
        {
            if (IsRunning) return EngineResult.Success;

            // 校验不通过（选错盘 / 参数不对）⇒ 直接把结果返回给 UI。
            // **此刻还没脱机**，所以用户中止时系统状态一点没动。
            _diskIdentity = PhysicalDiskHandle.DescribeIdentity(target);
            EngineResult rejected = Validate(target);
            if (!rejected.Ok) return rejected;

            // 诊断开关（逐笔高频痕迹是否落盘）必须在引擎起来之前设定
            LogService.TraceFileLoggingEnabled = _config.TraceFileLogging;

            // 走到这里才动系统状态：脱机 + 独占打开
            PhysicalDiskHandle device = PhysicalDiskHandle.Open(target.DiskNumber);
            _device = device;   // 先登记：异常路径上 StopCore 要靠它把盘恢复原状

            // 会话起点读一次 SMART（此时盘已脱机、没有别人能写它）；停服时再读一次做活性对账
            _sourceCountersAtStart = device.TryReadSmartCounters(out SmartCounterSnapshot startCounters)
                ? startCounters
                : default;
            try
            {
                BlockGeometry geometry = _geometry ?? BlockGeometry.Minimal(target.BytesPerSector, target.SizeBytes);
                LogService.DebugFileSession($"启动：磁盘 {target.DiskNumber}（{target.Model}），" +
                                            $"原状态 {(target.IsOnline ? "联机" : "脱机（接管）")}，" +
                                            $"扇区 {target.BytesPerSector} B × {geometry.SectorsPerBlock} = {geometry.BlockSize} B/块" +
                                            $"（Slab {geometry.SlabBytes / 1024} KiB / {geometry.SlotsPerSlab} 槽）");

                return RunWithSource(device, device.ToBlockSourceInfo(allowOnlineLedger));
            }
            catch (IscsiCloneCheckException)
            {
                // 克隆盘类失败**刻意让源盘保持脱机**：整套重试只有"从脱机状态起步"才能绕开
                // Windows 的"冗余路径"判定（见 TODO 的排障记录）。若恢复成联机再重试，等于原地重来一次。
                // 先摘掉已建立的会话，避免整套重试时被 0xEFFF003F 拒绝。
                DisconnectInitiatorWithRetry();
                WaitForAutoConnectionGone();
                StopCore(restoreDeviceState: false);
                throw;
            }
            catch (Exception ex)
            {
                // 走到这里的才是**真异常**（打开盘 / 建缓存 / 起 target / 自动登录的意外）：
                // 把刚开出来的东西全退回。若自动挂载会话已经建立，必须先登出、等连接消失，
                // 才能把源盘恢复联机——否则克隆盘还在线时源盘也联机 = 同签名双盘同时在线（双写）。
                bool logoutOk = true;
                if (_initiator.IsMounted)
                {
                    logoutOk = DisconnectInitiatorWithRetry();
                    if (logoutOk) WaitForAutoConnectionGone();
                }
                StopCore(restoreDeviceState: logoutOk);
                if (!logoutOk)
                {
                    LogService.DebugFile(
                        $"启动异常后无法登出已建立的 iSCSI 会话，源盘保持脱机以避免同签名双盘同时在线：{ex.Message}");
                    throw new IOException(Locale.T("engine.start.logoutAfterFailureFailed", ex.Message), ex);
                }
                throw;
            }
        }

        /// <summary>
        /// 【远程形态】启动：块源是协议客户端（对端那块盘）。
        ///
        /// 本地那一整串启动校验（系统盘 / 程序所在盘 / 可移动介质 / 机械盘 / 缓存目录同盘）**全部不适用**——
        /// 本地根本没有源盘。取而代之的校验（协议版本、远端身份 / 容量 / 扇区）已在配对与选盘阶段完成，
        /// 见 后续待办.md 第一节的"客户端形态特有的分流"。
        ///
        /// **L2 账本的"清空 / 校验"同样由 UI 预检负责**（本地与远程共用同一份本地 L2）。
        /// </summary>
        public EngineResult StartRemote(IBlockSource remoteSource, BlockSourceInfo remoteInfo)
        {
            lock (_lifecycleLock)
            {
                EngineResult pending = EnsureCleanupComplete();
                if (!pending.Ok) return pending;
                return StartRemoteCore(remoteSource, remoteInfo);
            }
        }

        private EngineResult StartRemoteCore(IBlockSource remoteSource, BlockSourceInfo remoteInfo)
        {
            if (IsRunning) return EngineResult.Success;

            // 与本地形态同一口径：iSCSI target 无认证，只能监听在本机回环地址、端口必须合法
            if (!IPAddress.TryParse(_config.ListenAddress, out IPAddress? listenAddress) ||
                !IPAddress.IsLoopback(listenAddress))
                return EngineResult.Reject(Locale.T("engine.start.listenMustLoopback", _config.ListenAddress));
            if (_config.ListenPort < 1 || _config.ListenPort > 65535)
                return EngineResult.Reject(Locale.T("engine.start.badPort", _config.ListenPort));

            LogService.TraceFileLoggingEnabled = _config.TraceFileLogging;

            _diskIdentity = null;   // 远程没有本地 L2 条目 ⇒ 按最小块
            try
            {
                _geometry = BlockGeometry.Minimal(remoteInfo.BytesPerSector, remoteInfo.SizeBytes);
                LogService.DebugFileSession($"启动（远程）：{remoteInfo.Model}，序列号 {remoteInfo.SerialNumber}，" +
                                            $"{(double)remoteInfo.SizeBytes / 1024 / 1024 / 1024:F1} GiB，" +
                                            $"{remoteInfo.BytesPerSector} B/扇区 × {_geometry.Value.SectorsPerBlock} 扇区/块");

                return RunWithSource(remoteSource, remoteInfo);
            }
            catch
            {
                // 远程形态没有"盘的状态"要恢复，但要把已建起来的缓存 / LUN / target 收干净
                StopCore(restoreDeviceState: false);
                throw;
            }
        }

        /// <summary>两种形态**共同**的部分：建缓存 → 建 LUN 后端 → 起 target。它不碰块源的打开与关闭</summary>
        private EngineResult RunWithSource(IBlockSource source, BlockSourceInfo info)
        {
            _source = source;
            _sourceInfo = info;

            BlockGeometry geometry = _geometry ?? BlockGeometry.Minimal(info.BytesPerSector, info.SizeBytes);
            _geometry = geometry;

            _cache = new CacheService(_config, info, geometry);
            _disk = new CachedPhysicalDisk(source, _cache, geometry.BlockSize);

            var target = new ISCSITarget(_config.TargetIqn, new List<Disk> { _disk });
            target.OnStandardInquiry += Target_OnStandardInquiry;
            target.OnUnitSerialNumberInquiry += Target_OnUnitSerialNumberInquiry;
            target.OnAuthorizationRequest += Target_OnAuthorizationRequest;
            target.OnSessionTermination += Target_OnSessionTermination;

            var server = new ISCSIServer();
            // 先登记所有者：Start 部分成功后抛异常时，StopCore 也能关闭监听器。
            _target = target;
            _server = server;
            server.OnLogEntry += Server_OnLogEntry;
            server.AddTarget(target);
            server.Start(new IPEndPoint(IPAddress.Parse(_config.ListenAddress), _config.ListenPort));

            // 目标已经 listen，立刻用发起端 API 把它挂回系统视野（"目标启动成功即自动挂载"）。
            // **登录失败 = 启动失败**（不可恢复）：盘已经脱机、缓存也已经建好，但 Windows 里看不到它，
            // 继续下去只会得到"加速了却用不了"。抛异常交给调用方整批终止，并把盘恢复成打开前的样子；
            // 引导用户到设置里关掉「启用自动 iSCSI 登录」后手动挂载。
            // 回环：目标端与发起端都在本机，门户就是本机监听地址。
            // 诊断基线（见 TraceSourceDiskAttributes）：登录前先复核一次源盘属性，此刻它理应仍是脱机。
            // 建立基线后，后续每次复核仅在读数**变化**时才落日志。
            _lastSourceOffline = null;
            _lastSourceReadOnly = null;
            TraceSourceDiskAttributes();

            // 自动登录可以关闭（设置里「启用自动 iSCSI 登录」）：关闭时 target 照常 listen，
            // 由用户到「iSCSI 发起程序」里手动挂载；此时也不做克隆盘检查（没有登录就没有新盘）。
            if (_config.EnableAutoIscsiLogin)
            {
                // 记下"登录前系统视野里有哪几块盘"：登录后新出现的才是本程序的 iSCSI 克隆盘（见 CheckCloneDisk）。
                HashSet<int> disksBeforeMount = ScanProbedDiskNumbers();

                bool mounted = _initiator.Connect(_config.TargetIqn, _config.ListenAddress, _config.ListenPort,
                    out string mountError);
                if (!mounted)
                {
                    throw new IscsiAutoLoginException(
                        Locale.T("engine.start.autoLoginFailed", mountError, _config.TargetIqn, ListenEndpoint));
                }

                // 登录完成后立刻复核：克隆盘从这一刻起进入系统视野；源盘的脱机若被系统回滚成联机，
                // 这里（以及运行期随每秒快照的复核）会记下「脱机 是→否」的变化，作为"倒置"的现场证据。
                TraceSourceDiskAttributes();

                // 克隆盘进系统视野后检查它有没有被系统保持脱机 / 只读（"被判为源盘的冗余路径"就是这种表现）。
                // **不通过就抛专用异常** ⇒ 调用方整批终止（这是"加速完了盘却用不了"唯一的自动发现点）。
                string? cloneProblem = CheckCloneDisk(disksBeforeMount);
                if (cloneProblem != null) throw new IscsiCloneCheckException(cloneProblem);

                // 克隆盘已联机：等 Windows 把原盘符还原到克隆卷上；若挂载数据库记录损坏 / 盘符被占用
                // 导致 Windows 没分配（实测重启后会出现：卷在线却无盘符 ⇒ 此电脑里看不到），在这里兜底分配一个。
                CloneDriveLetter = string.Empty;
                foreach (int cloneDisk in _cloneDiskNumbers)
                {
                    string letter = VolumeOccupancy.EnsureCloneVolumeDriveLetter(cloneDisk, _preferredCloneLetter);
                    if (letter.Length > 0) CloneDriveLetter = letter;
                }
            }
            else
            {
                LogService.DebugFile("自动 iSCSI 登录已关闭（由用户手动挂载）");
            }

            return EngineResult.Success;
        }

        /// <summary>
        /// 停止：**先确认没有发起程序还连着**（有则拒绝，抛异常且不动任何状态）→ target 下线 → 等在途命令结束
        /// → 冻结并落盘 L2 账本 → 关句柄。
        /// **盘保持脱机**（盘归本程序管）：想拿回原来的盘符要再启动本程序连接 iSCSI，
        /// 或调 <see cref="TryReonlineDisk"/>，或用「磁盘管理 → 联机」
        /// （后两者会让跨重启的 L2 缓存被判为过期而作废）。
        /// </summary>
        /// <returns>成功返回 <see cref="EngineResult.Success"/>；被拒（例如还有别的 iSCSI 连接挂着）
        /// 返回 <see cref="EngineResult.Rejected"/>——**不再用异常表示"拒绝"**，好让调试器不被预期结果打断</returns>
        public EngineResult Stop()
        {
            lock (_lifecycleLock) return StopRunningCore();
        }

        /// <summary>
        /// 摘除自动挂载会话；失败时重试，共 3 次，时间点 <b>0s / 0.5s / 1s</b>。
        ///
        /// 只在**正常停止**用：关机路径（<see cref="StopForShutdownCore"/>）仍只试一次，
        /// 避免拖慢关机。3 次都失败时保持原行为——后续的连接守卫会拒绝停止。
        /// </summary>
        /// <returns>是否已把自动挂载的会话摘掉（<c>false</c> = 三次都失败）</returns>
        private bool DisconnectInitiatorWithRetry()
        {
            const int attempts = 3;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) Thread.Sleep(500);
                if (_initiator.Disconnect()) return true;
                LogService.DebugFile($"停止加速：iSCSI 会话登出失败（第 {attempt + 1}/{attempts} 次）");
            }
            return false;
        }

        private EngineResult StopRunningCore()
        {
            if (!IsRunning) return EngineResult.Success;

            // 停止前再复核一次源盘属性：把「按停止这一刻源盘到底是什么状态」钉进诊断时间线。
            TraceSourceDiskAttributes();

            // ⓪ 先摘掉**本程序自己**自动挂载的那条会话（"停止加速即摘除"）。不摘的话，下面
            //    "有连接就拒绝停止"会把它数进去，用户就永远停不下来了；而且它正是"上层文件系统
            //    还挂着这块盘"本身，登出会让设备从设备栈安全移除，盘自然消失。
            //    摘完等 TCP 连接真正从 ESTABLISHED 列表里消失，再判有没有**别的**连接。
            //    登出失败时按 0s / 0.5s / 1s 重试 3 次（登出失败通常是设备暂时还被占用）。
            bool logoutOk = DisconnectInitiatorWithRetry();
            if (logoutOk) Volatile.Write(ref _cloneDiskNumbers, Array.Empty<int>());
            WaitForAutoConnectionGone();

            // 拒绝的理由：停止会把盘从**正在使用它的文件系统**脚下抽走（target 下线 + 关句柄 + 盘保持脱机），
            // 挂在 iSCSI 上的 NTFS 会当场收到介质错误——这跟运行中拔盘是同一件事。
            // （走到这里时上面那条自动连接已摘除，剩下的都是用户手动挂的"额外"连接。）
            int connections = GetActiveConnectionCount();
            if (connections > 0)
            {
                // 两种截然不同的原因，界面要分开说：
                // ① 本程序自己的会话登不出去（设备还被占用）——带登出返回码；
                // ② 另有发起程序挂着这块盘（用户手动挂的）——带连接数。
                return logoutOk
                    ? EngineResult.RejectStop(StopFailureKind.ExternalConnections,
                        Locale.T("stop.fail.connections"), connections, 0)
                    : EngineResult.RejectStop(StopFailureKind.InitiatorLogoutFailed,
                        Locale.T("stop.fail.logout"), connections, _initiator.LastLogoutRc);
            }

            // **关闭入口之前**先确认没有在途命令：不空闲就直接判失败。
            // 此刻 Close() 还没调用，盘与缓存都保持原样——"停止失败 = 什么都没动"才成立。
            if (_disk != null && !_disk.WaitForIdle(StopIdleProbeMs))
            {
                return EngineResult.RejectStop(StopFailureKind.InFlightBusy,
                    Locale.T("stop.fail.inflight"), connections, 0);
            }

            StopCore(restoreDeviceState: false);
            return EngineResult.Success;
        }

        /// <summary>
        /// **关机 / 重启 / 注销**时的有序收尾（由界面层在 <c>CloseReason.WindowsShutDown</c> 分支调用）。
        ///
        /// 与 <see cref="Stop"/> 的**唯一区别**：这里**不做"有连接就拒绝停止"的守卫**。理由是——关机时
        /// L2 账本应尽量落盘，但前提是缓存表已经静止；因此即便发起程序登不出去，
        /// 也中止 iSCSI 服务、掐断会话。若在途 IO 未能结束则跳过提交，让下次启动要求校验。
        ///
        /// 代价（已知且接受）：那块盘会在关机流程里被"意外移除"，挂着的 NTFS 可能丢掉尚未下发的写。
        /// 依据是：Windows 本来就会在关机时拆掉这块盘，这里只是把这一刻提前；而运行中点「停止加速」
        /// 绝不能这么干（那是用户操作、盘还要继续用）——两处口径刻意不同，见 <see cref="Stop"/>。
        ///
        /// **绝不外抛**：抛出去会被 <c>Application.ThreadException</c> 兜住并弹窗，反而卡住关机。
        /// </summary>
        /// <returns>是否完成了收尾（<c>false</c> = 收尾过程出错，进程照常退出）</returns>
        public bool TryStopForShutdown()
        {
            lock (_lifecycleLock) return StopForShutdownCore();
        }

        private bool StopForShutdownCore()
        {
            if (!IsRunning) return !IsStopping;

            // 关机增强：在拆 iSCSI 会话 / 停 target 之前，先尽力把克隆盘上各卷的写缓冲刷下去
            // （降低"摘盘早于 NTFS 刷卷"丢失尚未下发的写的风险；失败只落诊断日志，绝不阻塞关机）。
            foreach (int cloneDisk in CloneDiskNumbers)
            {
                VolumeOccupancy.FlushVolumesForShutdown(cloneDisk);
            }

            try
            {
                // 先按正常路径摘一次自动挂载的会话（登不出去也不影响后面）。结果只用于日志区分。
                _initiator.Disconnect();
                bool orderlyUnmount = !_initiator.IsMounted;

                // 无论摘没摘干净，都走完整收尾：停 target（中止服务、掐断所有会话）→ 关 LUN 后端 →
                // 判空闲（超时落脏账本）→ 等真正空闲 → 释放 → 关句柄（盘保持脱机）。
                StopCore(restoreDeviceState: false);

                LogService.DebugFile(orderlyUnmount
                    ? $"shutdown stop: orderly stop done; ledger={LastLedgerCommit}"
                    : $"shutdown stop: forced stop (initiator logout failed); ledger={LastLedgerCommit}");
                return true;
            }
            catch (Exception ex)
            {
                // 关机路径**绝不外抛**：异常会被 ThreadException 兜住并弹窗，从而卡住关机。
                LogService.DebugFile($"shutdown stop failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 【强制停止】不管前端、不看连接，直接掐断并收尾。
        ///
        /// 与 <see cref="Stop"/> 的差别只有一处：不做连接守卫、不做空闲预检。收尾链完全相同，
        /// 所以 2 秒内没等到静止时会落一份**脏账本**，下次启动要求校验。
        ///
        /// 语义上它不危险：源盘一直在本程序独占手里、写路径是写透传，L2 内容与源盘一致；
        /// 唯一代价是 Windows 侧可能有未下发的写丢失（等价于拔 U 盘）。
        /// **完成后盘保持脱机，不自动联机**。
        /// </summary>
        public EngineResult ForceStop()
        {
            lock (_lifecycleLock) return ForceStopCore();
        }

        private EngineResult ForceStopCore()
        {
            if (!IsRunning) return EngineResult.Success;

            TraceSourceDiskAttributes();
            StopCore(restoreDeviceState: false);

            // ⑥ 登出 / 撤门户：尽力而为，放到后台，失败只落诊断日志（不阻塞停止返回）
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { _initiator.Disconnect(); }
                catch (Exception ex) { LogService.DebugFile($"强制停止：后台摘除 iSCSI 会话失败：{ex.Message}"); }
            });

            return EngineResult.Success;
        }

        /// <summary>
        /// 【自动安全停止】正常停止因「iSCSI 会话登出失败」被拒时，自动执行的收尾方案：
        /// 先记下占用诊断 → 尽力刷新并卸载克隆盘所有卷（NTFS 缓冲落盘、盘符退场）→
        /// 再试一次登出 → 无论登出是否成功，都按 <see cref="ForceStop"/> 同一套链完成收尾
        /// （停 target、关 LUN 后端、判空闲、提交 L2 账本、释放缓存、关源盘句柄并保持脱机），
        /// 最后在后台再次尝试登出/撤门户。残留会话由下次启动的 CleanupStale 兜底清理。
        ///
        /// 与直接「强制停止」相比，多了"先刷卷 + 卸载卷 + 再登出一次"这一步：尽量降低 NTFS 尚未下发的写
        /// 因提前摘盘而丢失的风险，并让多数被文件句柄占住的场景能干净退场。
        /// </summary>
        public EngineResult ForceStopSafely()
        {
            lock (_lifecycleLock) return ForceStopSafelyCore();
        }

        private EngineResult ForceStopSafelyCore()
        {
            if (!IsRunning) return EngineResult.Success;

            TraceSourceDiskAttributes();

            // 占用诊断 + 刷新/卸载卷：只对克隆盘（本地形态）；best-effort，不影响后续收尾
            foreach (int cloneDisk in CloneDiskNumbers)
            {
                try
                {
                    LogService.DebugFile($"自动安全停止：磁盘 {cloneDisk} 占用诊断：{VolumeOccupancy.DescribeOccupants(cloneDisk, 2000)}");
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"自动安全停止：占用诊断失败（忽略）：{ex.Message}");
                }
                VolumeOccupancy.FlushAndDismountVolumesForStop(cloneDisk);
            }

            // 卷卸载后再试一次正常登出：有时这一步就能过，会话也干净退场
            try
            {
                bool logoutOk = _initiator.Disconnect();
                LogService.DebugFile(logoutOk
                    ? "自动安全停止：卸载卷后 iSCSI 会话登出成功。"
                    : "自动安全停止：卸载卷后 iSCSI 会话仍登不出去，按计划强制收尾。");
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"自动安全停止：登出尝试异常（继续收尾）：{ex.Message}");
            }

            // 与 ForceStopCore 相同的完整收尾：不做连接守卫、不做空闲预检；
            // 若仍有在途命令，StopCore 内部 2 秒判空闲失败时会落脏账本（下次启动要求校验）。
            StopCore(restoreDeviceState: false);

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { _initiator.Disconnect(); }
                catch (Exception ex) { LogService.DebugFile($"自动安全停止：后台摘除 iSCSI 会话失败：{ex.Message}"); }
            });

            return EngineResult.Success;
        }

        /// <summary>
        /// 把**用户选定的那块本地盘**重新联机（等价于「磁盘管理 → 联机」），让它的卷与源盘符回到系统视野。
        ///
        /// 入参由界面给出——「重新联机源盘」菜单项复用了选盘对话框，只列脱机盘（见 后续待办.md 第十二节），
        /// 所以这里不再需要"记住上次用过的盘号"。
        ///
        /// **刻意不做成"停止即联机"**：停止后保持脱机是既定口径（盘归本程序管 ⇒ 跨重启的 L2 账本才敢直接采信），
        /// 所以联机是一个**用户显式触发**的独立动作（见 <see cref="PhysicalDiskHandle.TryOnline"/>）。
        ///
        /// 联机后那份跨重启的 L2 账本会自动作废：下次启动 <see cref="PhysicalDiskHandle.Probe"/> 会读到该盘已联机
        /// （<c>WasOnline = true</c>）⇒ <c>BlockSourceInfo.FromDisk</c> 标脏 ⇒ SsdCacheService 判其过期、要求校验。
        /// **热插拔盘例外**：预检会多给一个「无视风险启动」，用户选了才放行（见 <see cref="BlockSourceInfo.AllowOnlineLedger"/>），
        /// 所以对它们"联机"不必然等于"作废"。
        /// 无需额外代码，界面只负责把这件事提前告诉用户。
        /// </summary>
        /// <returns>成功 <c>true</c>；失败 <c>false</c> 且 <paramref name="error"/> 给出可读原因（不抛，供界面直接展示）</returns>
        public bool TryReonlineDisk(int diskNumber, out string error)
        {
            lock (_lifecycleLock) return TryReonlineDiskCore(diskNumber, out error);
        }

        private bool TryReonlineDiskCore(int diskNumber, out string error)
        {
            if (IsStopping)
            {
                error = Locale.T("engine.stop.pending");
                return false;
            }
            // ① 正在提供块设备时**绝对不能**联机：那块盘此刻是本程序的块源，联机等于让宿主 NTFS 与
            //    iSCSI 上的克隆盘同时管一批扇区（同签名双盘 + 双写），必然损坏数据。
            //    界面已把菜单项置灰，这里是兜底。
            if (IsRunning)
            {
                error = Locale.T("main.msg.reonlineRunningCannot");
                return false;
            }

            // ② 还有 iSCSI 连接挂着 → 那块克隆盘仍在系统视野里，此时联机源盘会出现两块同签名的盘
            int connections = GetActiveConnectionCount();
            if (connections > 0)
            {
                error = Locale.T("engine.reonline.connections", connections);
                return false;
            }

            if (diskNumber < 0)
            {
                error = Locale.T("engine.reonline.noDisk");
                return false;
            }

            return PhysicalDiskHandle.TryOnline(diskNumber, out error);
        }

        /// <summary>
        /// 停机序列的唯一实现（见 docs/停机改造与占用查询_施工计划.md §4）：
        ///
        /// ① 停 target → ② 关 LUN 后端（fence）→ ③ 判空闲（2 秒）→ ④a 提交账本（干净/脏）→
        /// ④b 释放（等真正空闲之后）→ ⑤ 关源盘句柄。
        ///
        /// **④b 与 ⑤ 必须完整执行到底**：一旦开始就无限期等下去，不设超时、不跳过、不提前返回。
        /// 原"60 秒到点强制释放"已删除——那条路会在命令仍在跑时释放 Slab 与句柄，属于堆破坏。
        ///
        /// 等待是**内联**的：调用方本来就在后台线程上（`Form1.StopTarget` 的 `Task.Run`），
        /// 不再另起收尾线程。因此会话在收尾期间仍留在 <c>_sessions</c> 里，守卫与端口分配天然正确。
        /// </summary>
        private void StopCore(bool restoreDeviceState)
        {
            // ⓪ 自动挂载会话由调用方在进入 StopCore 之前摘除：
            //    StopRunningCore 会按 0s / 0.5s / 1s 重试 3 次，StopForShutdownCore 只试一次。

            // 先把引用固定下来：后面一旦出异常，finally 仍能释放缓存并关闭句柄。
            CachedPhysicalDisk? disk = _disk;
            CacheService? cache = _cache;
            PhysicalDiskHandle? device = _device;

            // IsStopping 从收尾一开始就成立，直到 finally（含异常路径）清掉，避免永久卡在“停止中”。
            Volatile.Write(ref _cleanupPending, 1);
            try
            {
                // ① 先停 target：不再接受新命令、断开会话
                try
                {
                    _server?.Stop();
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"停止 iSCSI 服务端时出错（继续收尾）：{ex.Message}");
                }

                // ② 立刻关上 LUN 后端：库里 target 的命令队列**没有排空手段**，队列尾巴上的命令会在
                //    下面几步（关句柄、写账本）之后才被执行。让它们撞上"目标已停止"的 IO 错误，
                //    比让它们碰到已释放的句柄（ObjectDisposedException 会把工作线程带走）安全得多。
                CacheStats? stats = null;
                try
                {
                    // 只要"本次会话有没有源盘 IO"，不要 DeviceDescription / 连接查询（停止中那两项没意义）
                    var counters = new CacheStats();
                    cache?.FillSnapshot(counters);
                    counters.SsdCacheEnabled = _config.EnableSsdCache;
                    counters.WriteSectorsTotal = disk?.WriteSectorsTotal ?? 0;
                    stats = counters;
                }
                catch { /* 统计读不到不影响停止 */ }

                try
                {
                    disk?.Close();
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"关闭 LUN 后端时出错（继续收尾）：{ex.Message}");
                }

                _server = null;
                _target = null;
                _disk = null;
                _cache = null;

                // 远程形态：**这里不碰块源**——"停止加速"只结束 iSCSI 这一层，配对与连接必须保留。
                _source = null;
                _sourceInfo = null;
                _device = null;
                Volatile.Write(ref _cloneDiskNumbers, Array.Empty<int>());

                // ③ 判空闲：只用于决定账本是干净还是脏，不是等待的终点
                bool idle = disk == null || disk.WaitForIdle(StopIdleProbeMs);
                LedgerCommit commit = !idle && cache != null ? LedgerCommit.Dirty
                    : cache != null ? LedgerCommit.Clean
                    : LedgerCommit.None;
                LastLedgerCommit = commit;

                if (commit == LedgerCommit.Dirty)
                {
                    LogService.DebugFile("停止：在途命令 2 秒内未退出，本次账本将标记为脏（下次启动要求校验）");
                }

                // ④a 提交账本：脏路径只写 index.bin，不碰容器
                try
                {
                    // 干净停止才写"源盘写入基线"（脏账本本来就不采信，写了也没人用）
                    L2SourceState? sourceState = commit == LedgerCommit.Clean && device != null
                        ? BuildSourceState(device, cache, stats)
                        : null;

                    cache?.FreezeForShutdown();
                    cache?.CommitLedger(commit, sourceState);
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"提交 L2 账本时出错：{ex.Message}");
                }

                // ③ 继续（内联）：④b / ⑤ 必须等真正空闲，期间没有任何超时能越过
                if (!idle && disk != null)
                {
                    long waitedMs = 0;
                    while (!disk.WaitForIdle(IdleLogIntervalMs))
                    {
                        waitedMs += IdleLogIntervalMs;
                        LogService.DebugFile($"停止：仍在等待在途命令退出（已 {waitedMs / 1000} 秒）");
                    }
                    LogService.DebugFile($"停止：在途命令已退出（共等待约 {waitedMs / 1000} 秒），继续释放资源");
                }
            }
            finally
            {
                // ④b 释放：关容器、清索引、归还 Slab（无论前面是否异常都必须做）
                try
                {
                    cache?.Release();
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"释放缓存引擎时出错：{ex.Message}");
                }

                // ⑤ 关源盘句柄（盘保持脱机）
                try
                {
                    if (restoreDeviceState) device?.RestoreAndClose();
                    else device?.Dispose();
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"关闭源盘句柄时出错：{ex.Message}");
                }

                Volatile.Write(ref _cleanupPending, 0);
            }
        }

        /// <summary>
        /// 干净停止时构造"源盘写入基线"：读一次 SMART，并用**本次会话的源盘 IO** 证明计数通道是活的。
        /// 读不到 / 证明不了都返回 Unknown（下次启动回退原判据），**绝不影响停止流程**。
        /// </summary>
        private L2SourceState BuildSourceState(PhysicalDiskHandle device, CacheService? cache, CacheStats? stats)
        {
            if (!device.TryReadSmartCounters(out SmartCounterSnapshot stop) || !stop.Valid)
            {
                LogService.DebugFile("停服：读不到源盘 SMART 写入计数 ⇒ 下次启动按“无法判断”处理");
                return L2SourceState.Unknown;
            }

            bool hadSourceIo = stats != null &&
                (stats.WriteSectorsTotal > 0 ||
                 (stats.SsdCacheEnabled ? stats.SsdMissBlocksTotal > 0 : stats.L1MissBlocksTotal > 0));
            bool countersMoved = _sourceCountersAtStart.Valid &&
                (stop.Written != _sourceCountersAtStart.Written || stop.Read != _sourceCountersAtStart.Read);
            bool inheritedLive = cache?.LoadedSourceState.Live ?? false;

            bool live;
            if (countersMoved)
            {
                live = true;
            }
            else if (hadSourceIo)
            {
                // 有回源读写、计数却一动不动 ⇒ 桥返回的是静态表，不能采信
                live = false;
                LogService.DebugFile("停服：本次会话有源盘 IO 但 SMART 计数没有变化 ⇒ 该盘计数不可信");
            }
            else
            {
                live = inheritedLive;
            }

            L2SourceFlags flags = L2SourceFlags.Valid | L2SourceFlags.HasBaseline;
            if (live) flags |= L2SourceFlags.Live;

            LogService.DebugFile(
                $"停服：SMART 写入计数 {stop.Written}、读取计数 {stop.Read}、通电 {stop.PowerCycles}、活性 {(live ? "已证明" : "未证明")}");

            return new L2SourceState
            {
                LbaWritten = unchecked((long)stop.Written),
                LbaRead = unchecked((long)stop.Read),
                PowerCycles = stop.PowerCycles,
                Flags = flags,
                StopUtcTicks = DateTime.UtcNow.Ticks
            };
        }

        #endregion

        #region 启动校验（全部在脱机之前做）

        /// <summary>
        /// 启动前校验（全部在脱机之前做）。
        ///
        /// **所有"拒绝"都通过返回值上报，不再抛异常**：它们是预期内的业务结果（选错盘 / 参数不对），
        /// 用异常上报会让调试器在抛出瞬间停下来，把真正该看的异常淹没掉。
        /// **L2 账本的一切判定都不在这里**（见 AGENTS.md §2.3 的职责边界，全部在 UI 的启动前预检）。
        /// </summary>
        private EngineResult Validate(PhysicalDiskInfo info)
        {
            if (info.DiskNumber < 0)
                return EngineResult.Reject(Locale.T("engine.start.noDisk"));

            // 必须有**稳定身份**（序列号）：身份串是"记住上次那块盘"与配置持久化的依据；
            // 无序列号时无法可靠区分同型号设备，宁可拒绝也不冒"指错盘"的风险。
            if (!PhysicalDiskHandle.HasStableIdentity(info))
                return EngineResult.Reject(Locale.T("engine.start.noIdentity", info.DiskNumber, info.Model));

            // ① 块几何：块 = 扇区 × 每块扇区数（扇区必须跟随源盘；块大小现在可以是任意值，
            //    但必须落在 [4 KiB, 1 MiB] 且是整扇区——推导与夹取集中在 Models.BlockGeometry）
            BlockGeometry geometry;
            try
            {
                geometry = _config.RuntimeGeometry
                           ?? BlockGeometry.ForDisk(_config, _diskIdentity, info.BytesPerSector, info.SizeBytes);
            }
            catch (Exception ex)
            {
                return EngineResult.Reject(Locale.T("engine.start.blockSize", info.BytesPerSector, ex.Message));
            }
            if (geometry.BlockSize <= 0 || geometry.BlockSize > ServiceConstants.MaxBlockSize)
            {
                return EngineResult.Reject(Locale.T("engine.start.blockSize",
                    info.BytesPerSector, $"{geometry.BlockSize} B"));
            }
            _geometry = geometry;

            // ② 不得是系统盘、不得是**本程序自己所在的那块盘**、也不得是**分页文件所在盘**：
            //    脱机是"整盘"动作，盘上所有卷会立刻消失——系统盘脱机会把 Windows 送走；
            //    程序所在盘脱机则会把本程序（以及存在盘上的配置/日志/缓存容器）一起送走；
            //    分页文件所在盘脱机则会让内核换页失败、当场蓝屏（KERNEL_DATA_INPAGE_ERROR 0x7A）。
            // 三条判据与「选择硬盘」对话框、以及 L2 校验/修复共用一份实现
            //（PhysicalDiskHandle.DescribeTargetDiskBlockReason）
            string blockedTarget = PhysicalDiskHandle.DescribeTargetDiskBlockReason(info.DiskNumber);
            if (blockedTarget.Length > 0)
            {
                return EngineResult.Reject(
                    Locale.T("engine.start.blockedTarget", info.DiskNumber, blockedTarget));
            }

            int systemDisk = PhysicalDiskHandle.GetSystemDiskNumber();
            int programDisk = PhysicalDiskHandle.GetProgramDiskNumber();

            if (programDisk < 0)
            {
                LogService.DebugFile("无法确定本程序所在的是哪块物理盘（在网络上运行？），已跳过“程序所在盘”这项校验");
            }
            string pageFileDisks = string.Join(", ", PhysicalDiskHandle.GetPageFileDiskNumbers());
            LogService.DebugFile($"校验基准：目标盘=磁盘 {info.DiskNumber}，系统盘=磁盘 {systemDisk}，程序所在盘=磁盘 {programDisk}，" +
                                 $"分页文件盘=磁盘 {(pageFileDisks.Length > 0 ? pageFileDisks : "（无）")}");

            // ③ 可移动介质：**只警告不拦**（2026-09-27 起），提示落在「选择硬盘」对话框里
            //    （用户选它的那一刻就看到，比启动后再打一行日志更及时）——见 PickerForm.BuildLocalDetail。

            // ④ 只读的盘没法做"写透传"
            if (info.IsReadOnly)
                return EngineResult.Reject(Locale.T("engine.start.readOnly", info.DiskNumber));

            // ⑤ 机械盘检查：**只警告不拦**（2026-09-27 起）。
            //    本程序的收益来自机械盘：SSD 做块级缓存通常净亏（阶段一实测：加速 SSD 源盘只有真盘的 34%，
            //    缓存的读写反而和源数据抢同一块盘）。但要允许"拿 SSD 先跑通链路/做对照"，
            //    所以只如实提示、由用户决定——**提示落在「选择硬盘」对话框里**（见 PickerForm.BuildLocalDetail）。
            if (!info.SeekPenaltyKnown)
            {
                LogService.DebugFile($"目标盘 {info.DiskNumber} 读不到“搜寻惩罚”属性，无法确认它是机械盘；仍按配置继续");
            }

            // ⑥ L2 缓存目录不能落在被加速的那块盘上（同盘 = 纯写放大；而且该盘马上要被脱机，卷会消失）
            if (_config.EnableSsdCache)
            {
                if (string.IsNullOrWhiteSpace(_config.SsdCachePath))
                {
                    return EngineResult.Reject(Locale.T("engine.start.noSsdPath"));
                }

                string root = Path.GetPathRoot(Path.GetFullPath(_config.SsdCachePath)) ?? string.Empty;
                int cacheDisk = PhysicalDiskHandle.GetDiskNumberOfVolume(root);
                if (cacheDisk == info.DiskNumber)
                {
                    return EngineResult.Reject(
                        Locale.T("engine.start.cacheOnTarget", _config.SsdCachePath, info.DiskNumber));
                }
                if (cacheDisk < 0)
                {
                    LogService.DebugFile($"{root} 无法对应到物理盘，已跳过“缓存目录同盘”校验");
                }

                // ⑥′ **账本状态一概不在这里判**（容器不属于本盘 / 盘原本联机 / 上次未正常关服 /
                //     容量变化或被可用空间夹取）——这些"要不要清掉、要不要校验、要不要缩放"的问题
                //     全部由 UI 的启动前预检问完再启动（`Form1.PrepareL2BeforeStart`），
                //     引擎只做加速；也因此**引擎这边不再有任何"要用户先拍板"的返回值**。
                //     见 AGENTS.md §2.3 的职责边界。
            }

            // ⑦ 监听地址必须是本机回环且端口合法：iSCSI target 无认证，不能把裸盘暴露到局域网。
            if (!IPAddress.TryParse(_config.ListenAddress, out IPAddress? listenAddress) ||
                !IPAddress.IsLoopback(listenAddress))
                return EngineResult.Reject(Locale.T("engine.start.listenMustLoopback", _config.ListenAddress));
            if (_config.ListenPort < 1 || _config.ListenPort > 65535)
                return EngineResult.Reject(Locale.T("engine.start.badPort", _config.ListenPort));

            if (string.IsNullOrWhiteSpace(_config.TargetIqn))
                return EngineResult.Reject(Locale.T("engine.start.emptyIqn"));

            return EngineResult.Success;
        }

        #endregion

        #region 统计快照

        /// <summary>给 UI 的统计快照：设备信息 + 块 IO 计数 + 两层缓存计数（只读计数器，不遍历集合）</summary>
        public CacheStats CreateSnapshot()
        {
            BlockSourceInfo? info = _sourceInfo;
            var stats = new CacheStats
            {
                Timestamp = DateTime.Now,
                IsRunning = IsRunning,
                PhysicalDiskNumber = _device?.DiskNumber ?? -1,
                DeviceModel = info?.Model ?? string.Empty,
                DeviceSerial = info?.SerialNumber ?? string.Empty,
                DeviceSizeBytes = info?.SizeBytes ?? 0,
                BytesPerSector = info?.BytesPerSector ?? 0,
                SectorsPerBlock = _geometry?.SectorsPerBlock ?? 0,
                BlockSizeBytes = _geometry?.BlockSize ?? 0,
                SlabBytes = _geometry?.SlabBytes ?? 0,
                DeviceWasOffline = info != null && !info.WasOnline,
                ActiveConnections = IsRunning ? GetActiveConnectionCount() : 0,
                TargetIqn = _config.TargetIqn,
                ListenEndpoint = ListenEndpoint,
                ReadCommandsTotal = _disk?.ReadCommandsTotal ?? 0,
                ReadSectorsTotal = _disk?.ReadSectorsTotal ?? 0,
                ReadFullHitCommandsTotal = _disk?.ReadFullHitCommandsTotal ?? 0,
                WriteCommandsTotal = _disk?.WriteCommandsTotal ?? 0,
                WriteSectorsTotal = _disk?.WriteSectorsTotal ?? 0
            };

            _cache?.FillSnapshot(stats);

            // 运行期复核源盘属性（只在变化时落盘，见 TraceSourceDiskAttributes）：
            // 盯住「我们的脱机有没有被系统回滚成联机」——"倒置"现象的现场取证。
            TraceSourceDiskAttributes();
            return stats;
        }

        #region 源盘属性复核（诊断）

        /// <summary>上一次复核到的源盘属性；null = 本轮启动还没建立基线（见 <see cref="TraceSourceDiskAttributes"/>）</summary>
        private bool? _lastSourceOffline;
        private bool? _lastSourceReadOnly;

        /// <summary>
        /// 复核**源盘此刻的磁盘属性**（脱机 / 只读），只在**发生变化**时落一行诊断日志。
        ///
        /// 背景（2026-10 用户机排障）：有一类现象的链条是——启动前源盘联机 ⇒ 本程序把它脱机成功
        /// （t0 有"已脱机并打开"日志）⇒ 约 2 秒后克隆盘登录进入系统视野 ⇒ **系统把源盘的脱机回滚成联机**，
        /// 克隆盘反被系统当成"联机盘的冗余路径"而脱机（磁盘管理里显示"冗余路径"）。
        /// "t0 脱机成功"一直有日志，但"之后它是否还保持脱机"此前没有任何记录，这条复核就是补这段的：
        /// 调用点 = 登录前基线 / 登录完成后立刻 / 运行期随每秒快照 / 按停止前，各一次。
        ///
        /// 读数走我们持有的独占句柄（见 <see cref="PhysicalDiskHandle.TryGetCurrentAttributes"/>）；
        /// 读不到只记一行，**不影响任何行为**（纯诊断，不是修复）。
        /// </summary>
        private void TraceSourceDiskAttributes()
        {
            try
            {
                PhysicalDiskHandle? device = _device;
                if (device == null) return;   // 远程形态或未运行：没有源盘可复核
                if (!device.TryGetCurrentAttributes(out bool offline, out bool readOnly)) return;
                if (_lastSourceOffline == offline && _lastSourceReadOnly == readOnly) return;

                string line = _lastSourceOffline == null
                    ? $"源盘属性复核：脱机={(offline ? "是" : "否")}，只读={(readOnly ? "是" : "否")}"
                    : $"源盘属性变化：脱机={(_lastSourceOffline.Value ? "是" : "否")}→{(offline ? "是" : "否")}，" +
                      $"只读={(_lastSourceReadOnly!.Value ? "是" : "否")}→{(readOnly ? "是" : "否")}";
                LogService.DebugFile(line);

                _lastSourceOffline = offline;
                _lastSourceReadOnly = readOnly;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"源盘属性复核失败：{ex.Message}");
            }
        }

        #endregion

        #endregion

        #region 克隆盘检查（诊断）

        /// <summary>回退逐号探测时的上限（正常走 PhysicalDiskControl 全量盘号，不再受此值限制）</summary>
        private const int MaxProbedDiskNumber = 256;

        /// <summary>
        /// 等克隆盘进系统视野的**保险丝**（毫秒）与轮询间隔。
        ///
        /// 它只是保险丝，不是判据：判据只关心"有没有新盘出现、它们是否健康"。
        /// 给得宽一些（10 秒），因为慢机器上 PnP 枚举可能拖到几秒。
        /// </summary>
        private const int CloneDiskWaitMs = 10000;
        private const int CloneDiskPollMs = 250;

        /// <summary>
        /// 【克隆盘可见性检查】登录成功后盯住"系统视野里**新出现**的盘"。
        ///
        /// **会话级判据**：新出现的盘**至少 1 块**，且**每一块都 online 且非只读**才算通过；
        /// 多块也可以（同一窗口里恰好有热插拔盘冒出来，只要它也正常就不误杀）。
        ///
        /// 返回 null = 通过；否则返回**已本地化**的失败原因，由调用方包成
        /// <see cref="IscsiCloneCheckException"/>，让整批启动终止。
        ///
        /// **为什么不再做身份筛选**：会话按"依次登录"执行，上一块盘的克隆盘在下一块登录前就已经在
        /// 系统视野里，所以差集里只会出现本会话的新盘——不需要"认领哪块是自己的"。
        /// （曾按"型号 + 容量"过滤，但 INQUIRY 会把产品串截到 16 字符，与源盘完整串不相等，
        ///   可能把真正的克隆盘也滤掉；会话级判据从根上不需要它。）
        ///
        /// ⚠ 本方法跑在 `Task.Run` 的线程池线程上（启停已移到后台）。
        /// ⚠ 已知盲区：上次崩溃残留的克隆盘在登录前就已在系统里，不落在差集里 ⇒ 本检查不报；
        /// 那种情形由启动期的 <see cref="IscsiInitiator.CleanupStale"/> 负责清理。
        /// </summary>
        private string? CheckCloneDisk(HashSet<int> diskNumbersBefore)
        {
            long deadline = Environment.TickCount64 + CloneDiskWaitMs;
            // 每块克隆盘只自动联机一次：失败后不再反复改系统状态，直接把原问题报给上层。
            var onlineAttempted = new HashSet<int>();
            while (true)
            {
                var appeared = new List<PhysicalDiskInfo>();
                foreach (int n in ScanProbedDiskNumbers())
                {
                    if (diskNumbersBefore.Contains(n)) continue;
                    PhysicalDiskInfo probed;
                    try
                    {
                        probed = PhysicalDiskHandle.Probe(n);
                    }
                    catch (Exception ex)
                    {
                        // 探不到就没法判断：只落诊断，不据此误报
                        LogService.DebugFile($"克隆盘检查：新出现的磁盘 {n} 探测失败（{ex.GetType().Name}）：{ex.Message}");
                        continue;
                    }
                    appeared.Add(probed);
                }

                if (appeared.Count > 0)
                {
                    string? problem = EvaluateAppearedDisks(appeared);
                    if (problem == null)
                    {
                        if (_device == null ||
                            !_device.TryGetCurrentAttributes(out bool sourceStillOffline, out _) ||
                            !sourceStillOffline)
                        {
                            LogService.DebugFile(
                                "克隆盘检查：源盘不是脱机状态（或属性读不到），拒绝通过克隆盘检查（防止同签名双写）");
                            return Locale.T("engine.start.sourceNotOffline");
                        }
                        // 记下克隆盘号：占用查询要靠它标注"(加速中)"，重新联机的守卫也要用它
                        int[] cloneNumbers = new int[appeared.Count];
                        for (int i = 0; i < appeared.Count; i++) cloneNumbers[i] = appeared[i].DiskNumber;
                        Volatile.Write(ref _cloneDiskNumbers, cloneNumbers);
                        return null;
                    }

                    // 系统把克隆盘判成"源盘的冗余路径"时会保持脱机/只读。源盘此刻必须仍是脱机，
                    // 克隆盘才是唯一在线副本；若源盘已被系统回滚成联机，绝不能把克隆盘也联机
                    // （两块同签名盘同时在线 = 双写）。读不到属性也按不安全处理。
                    if (_device == null ||
                        !_device.TryGetCurrentAttributes(out bool sourceOffline, out _) ||
                        !sourceOffline)
                    {
                        LogService.DebugFile(
                            "克隆盘检查：源盘不是脱机状态（或属性读不到），拒绝自动联机克隆盘（防止同签名双写）");
                        return problem;
                    }

                    bool attempted = false;
                    foreach (PhysicalDiskInfo disk in appeared)
                    {
                        if (disk.IsOnline) continue;
                        if (!onlineAttempted.Add(disk.DiskNumber)) continue;

                        attempted = true;
                        LogService.DebugFile(
                            $"克隆盘检查：磁盘 {disk.DiskNumber} 被系统判为脱机，尝试自动联机一次" +
                            "（源盘已脱机独占，克隆盘是唯一在线副本）");

                        if (PhysicalDiskHandle.TryOnline(disk.DiskNumber, out string onlineError, isClone: true))
                        {
                            Thread.Sleep(500);
                            try
                            {
                                PhysicalDiskInfo after = PhysicalDiskHandle.Probe(disk.DiskNumber);
                                LogService.DebugFile(
                                    $"克隆盘检查：自动联机后 磁盘 {disk.DiskNumber} " +
                                    $"脱机={(after.IsOnline ? "否" : "是")}，只读={(after.IsReadOnly ? "是" : "否")}");
                            }
                            catch (Exception ex)
                            {
                                LogService.DebugFile(
                                    $"克隆盘检查：自动联机后复探磁盘 {disk.DiskNumber} 失败：{ex.Message}");
                            }
                        }
                        else
                        {
                            LogService.DebugFile(
                                $"克隆盘检查：磁盘 {disk.DiskNumber} 自动联机失败：{onlineError}");
                        }
                    }

                    if (attempted)
                    {
                        // 给 partmgr / PnP 半秒沉降，再回到循环顶部重新判定；仍异常时由
                        // onlineAttempted 挡住重复联机，直接返回原问题。
                        Thread.Sleep(500);
                        continue;
                    }

                    return problem;
                }

                if (Environment.TickCount64 >= deadline)
                {
                    LogService.DebugFile($"克隆盘检查：{CloneDiskWaitMs} 毫秒内没等到新出现的磁盘" +
                                         "（自动挂载成功，但设备没进系统视野？）");
                    return Locale.T("engine.start.cloneDiskNotAppeared");
                }

                Thread.Sleep(CloneDiskPollMs);
            }
        }

        /// <summary>
        /// 新出现的盘必须**全部** online 且非只读（至少一块由调用方保证）。
        /// 正常只落诊断日志；返回 null = 通过，否则返回已本地化的原因。
        /// </summary>
        private static string? EvaluateAppearedDisks(IReadOnlyList<PhysicalDiskInfo> appeared)
        {
            foreach (PhysicalDiskInfo disk in appeared)
            {
                LogService.DebugFile($"克隆盘检查：新出现的磁盘 {disk.DiskNumber}（{disk.Model}，{disk.SizeText}），" +
                                     $"脱机={(disk.IsOnline ? "否" : "是")}，只读={(disk.IsReadOnly ? "是" : "否")}");

                // 只读与"冗余路径"共现（实测），但理论上也可能单独出现，故分开判、分开说
                if (!disk.IsOnline) return Locale.T("engine.start.cloneDiskOffline", disk.DiskNumber);
                if (disk.IsReadOnly) return Locale.T("engine.start.cloneDiskReadOnly", disk.DiskNumber);
            }
            return null;
        }

        /// <summary>
        /// 扫描此刻**能被探测到**的物理盘号。
        ///
        /// **刻意不用 <see cref="PhysicalDiskHandle.Enumerate"/>**：它内部的 <c>GetPhysicalDiskIndexList</c>
        /// 会给每块盘取一次设备号，而在本程序**独占持有源盘**期间那个句柄开不出来（共享冲突 ⇒ 取号抛异常），
        /// 异常会掀翻整份清单——"登录前后各枚举一次"这条路就永远失败。这里逐号 Probe、失败即跳过：
        /// 独占中的源盘自然落在两侧清单之外，不影响取差集（我们要的是"新出现的盘"，不是源盘）。
        /// </summary>
        private static HashSet<int> ScanProbedDiskNumbers()
        {
            var numbers = new HashSet<int>();
            IEnumerable<int> diskNumbers;
            try
            {
                // 优先用系统全量盘号：高盘号（>= 32）的克隆盘也能被覆盖。
                diskNumbers = PhysicalDiskControl.GetPhysicalDiskIndexList();
            }
            catch (Exception ex)
            {
                // 独占源盘时取号可能失败：回退逐号探测（上限 256）。
                LogService.DebugFile($"扫描物理盘：全量盘号枚举失败，回退逐号探测（{ex.Message}）");
                var fallback = new List<int>(MaxProbedDiskNumber);
                for (int i = 0; i < MaxProbedDiskNumber; i++) fallback.Add(i);
                diskNumbers = fallback;
            }

            foreach (int n in diskNumbers)
            {
                try
                {
                    PhysicalDiskHandle.Probe(n);
                    numbers.Add(n);
                }
                catch
                {
                    // 不存在 / 被本程序独占（源盘）/ 无介质：一律当作"不在视野里"
                }
            }
            return numbers;
        }

        #endregion

        #region ISCSI 事件（上报身份 + 会话日志）

        /// <summary>
        /// INQUIRY 标准数据：上报**底层盘自己的型号/固件**，而不是库默认的 "TalAloni" / "SCSI Disk 0"。
        /// 上层看到的就是这块盘的型号，属"保真"而非伪装（见 阶段二-iSCSI块设备形态.md §5.6）。
        /// 字段宽度是 SCSI 规定的（厂商 8 / 产品 16 / 固件 4），超长只能截断——真 SCSI 盘也一样受限。
        /// </summary>
        private void Target_OnStandardInquiry(object? sender, StandardInquiryEventArgs args)
        {
            BlockSourceInfo? info = _sourceInfo;
            if (info == null) return;

            if (info.VendorId.Length > 0) args.Data.VendorIdentification = Truncate(info.VendorId, 8);
            if (info.ProductId.Length > 0) args.Data.ProductIdentification = Truncate(info.ProductId, 16);
            if (info.FirmwareRevision.Length > 0) args.Data.ProductRevisionLevel = Truncate(info.FirmwareRevision, 4);

            if (info.ProductId.Length > 16)
            {
                LogService.DebugFile($"INQUIRY 产品串超出 16 字符已截断：“{info.ProductId}” → “{Truncate(info.ProductId, 16)}”");
            }
        }

        /// <summary>VPD 页 0x80：上报底层盘的真实序列号（库默认给的是 "00000000"）</summary>
        private void Target_OnUnitSerialNumberInquiry(object? sender, UnitSerialNumberInquiryEventArgs args)
        {
            BlockSourceInfo? info = _sourceInfo;
            if (info == null) return;
            if (info.SerialNumber.Length > 0) args.Page.ProductSerialNumber = Truncate(info.SerialNumber, 252);
        }

        /// <summary>发起程序登录：放行并记一笔（本机回环、无 CHAP，一律放行）。
        /// 这也是"iSCSI 连接成功"的信号，顺带抛给 UI 展示。</summary>
        private void Target_OnAuthorizationRequest(object? sender, AuthorizationRequestArgs args)
        {
            args.Accept = true;
            LogService.DebugFile($"发起程序登录：{args.InitiatorName}（{args.InitiatorEndPoint}）");
            OnInitiatorConnected?.Invoke(args.InitiatorName, Convert.ToString(args.InitiatorEndPoint) ?? string.Empty);
        }

        private void Target_OnSessionTermination(object? sender, SessionTerminationArgs args)
        {
            LogService.DebugFile($"会话结束：{args.InitiatorName}（原因：{args.Reason}）");
        }

        /// <summary>库自己的日志：只落盘 Information 及以上（Warning/Error/Critical/Information）。
        /// Verbose 及以下包含"每条 SCSI 命令"那一档，落盘会淹掉账本。</summary>
        private void Server_OnLogEntry(object? sender, LogEntry entry)
        {
            if (entry.Severity > Severity.Information) return;
            LogService.DebugFile($"[iSCSI/{entry.Severity}] {entry.Message}");
        }

        private static string Truncate(string value, int maxLength)
            => value.Length <= maxLength ? value : value.Substring(0, maxLength);

        #endregion
    }

    /// <summary>
    /// 克隆盘可见性检查不通过（新出现的盘没出现 / 被判脱机 / 只读）。
    ///
    /// **专用类型**：调用方据此识别"可重试的克隆盘类失败"（整套停止再重试一次）；
    /// 其余异常一律视为不可恢复、直接终止整批启动。
    /// </summary>
    public sealed class IscsiCloneCheckException : Exception
    {
        public IscsiCloneCheckException(string message) : base(message) { }
    }

    /// <summary>
    /// 自动 iSCSI 登录失败。**不可恢复**：盘已脱机、缓存已建好，但 Windows 里看不到它。
    ///
    /// 调用方据此整批终止启动（**不**整套重试——登录失败重试一次通常还是失败），
    /// 消息里已经带上"去设置关掉自动登录 + 手动挂载"的引导。
    /// </summary>
    public sealed class IscsiAutoLoginException : Exception
    {
        public IscsiAutoLoginException(string message) : base(message) { }
    }

    /// <summary>引擎启动 / 停止的结果分类：决定 UI 怎么处理</summary>
    public enum EngineOutcome
    {
        /// <summary>成功（含"本来就在跑 / 本来就没在跑"这类无操作）</summary>
        Ok,
        /// <summary>被拒：直接提示用户即可（选错盘 / 参数不对 / 有别的程序占用连接……）</summary>
        Rejected
    }

    /// <summary>
    /// 引擎启动 / 停止的**返回值**。
    ///
    /// **为什么不抛异常**：这些是预期内的业务分支（用户选错盘、参数不对），不是"出错了"。
    /// 用异常上报会让调试器在抛出瞬间停下来（VS 默认在 CLR 异常上中断），把真正该看的异常淹没掉；
    /// 而且 <c>async void</c> 入口一旦漏 catch，还会直接进 <c>Application.ThreadException</c>。
    /// 异常只留给"真出错"（IO 失败、内存不足、库抛错、**L2 初始化失败**）。
    /// </summary>
    public sealed class EngineResult
    {
        private EngineResult(EngineOutcome outcome, string message,
            StopFailureKind failureKind = StopFailureKind.None, int connections = 0, uint logoutRc = 0)
        {
            Outcome = outcome;
            Message = message;
            FailureKind = failureKind;
            Connections = connections;
            LogoutRc = logoutRc;
        }

        /// <summary>结果分类（决定 UI 走哪个分支）</summary>
        public EngineOutcome Outcome { get; }

        /// <summary>给用户看的原因（已本地化）</summary>
        public string Message { get; }

        /// <summary>停止失败的具体原因（只有 <see cref="Stop"/> 会填）</summary>
        public StopFailureKind FailureKind { get; }

        /// <summary>拒绝时本机监听端口上残留的 ESTABLISHED 连接数</summary>
        public int Connections { get; }

        /// <summary>本程序自动挂载会话的登出返回码（0 = 成功或未尝试）</summary>
        public uint LogoutRc { get; }

        /// <summary>是否成功</summary>
        public bool Ok => Outcome == EngineOutcome.Ok;

        /// <summary>成功（含"无需操作"）</summary>
        public static readonly EngineResult Success = new(EngineOutcome.Ok, string.Empty);

        /// <summary>被拒：直接提示用户</summary>
        public static EngineResult Reject(string message) => new(EngineOutcome.Rejected, message);

        /// <summary>停止被拒：带上可区分的原因，供界面拼分支框正文</summary>
        public static EngineResult RejectStop(StopFailureKind kind, string message, int connections, uint logoutRc) =>
            new(EngineOutcome.Rejected, message, kind, connections, logoutRc);
    }

    /// <summary>停止失败的原因分类（界面据此决定正文与可选出口）</summary>
    public enum StopFailureKind
    {
        None = 0,
        /// <summary>本程序自动挂载的会话登不出去（设备仍被占用）</summary>
        InitiatorLogoutFailed = 1,
        /// <summary>另有发起程序挂着这块盘（用户手动挂的会话）</summary>
        ExternalConnections = 2,
        /// <summary>还有在途命令没结束（此时尚未关闭命令入口，什么都没动）</summary>
        InFlightBusy = 3,
        /// <summary>其他内部错误</summary>
        Internal = 4,
    }
}
