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
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Service;

namespace FlyDisk
{
    /// <summary>
    /// Form1 的后台服务相关分册（partial）：
    ///  · 服务宿主端（serviceHost）：无界面运行、日志环形缓冲、开机自动加速、IPC 命令处理；
    ///  · 界面客户端（serviceClient）：轮询服务状态/日志、启停经 IPC 下发给服务、服务安装/卸载菜单。
    ///
    /// 设计要点：服务宿主不另写一套引擎编排，而是复用 Form1 现有的非交互启停链路
    /// （与 --autostart 同源）；界面在服务模式下只做渲染与转发，不再直接碰磁盘。
    /// </summary>
    public partial class Form1
    {
        /// <summary>本进程是后台服务的无界面引擎宿主（--service）</summary>
        private bool _serviceHost;

        /// <summary>本进程是连接后台服务的界面客户端（服务已安装且管道可连）</summary>
        private bool _serviceClient;

        // ===== 服务宿主端状态 =====
        private const int ServiceAutoWaitTimeoutMs = 600_000;   // 服务等源盘出现的最长时间：10 分钟
        private const int ServicePollIntervalMs = 500;
        private readonly object _svcLogLock = new();
        private readonly List<SvcLogLine> _svcLogs = new();
        private long _svcLogSeq;
        private bool _svcAutoWait;
        private List<string> _svcWaitingMissing = new();
        private string _svcLastError = string.Empty;

        // ===== 界面客户端状态 =====
        private ToolStripMenuItem? _serviceMenuItem;
        private SvcStatus? _svcLastStatus;
        private bool _svcInstalledCache;
        private bool _svcConnErrorShown;
        private int _svcPollSession;

        // ===== 服务宿主（--service）入口 =====

        /// <summary>由 EngineHostRuntime 在引擎线程上调用：做完安全前检后按配置开始等盘/加速</summary>
        internal void ServiceHostInit()
        {
            LogService.DebugFile("后台服务：引擎宿主已创建（无界面模式），开始初始化。");
            try
            {
                IscsiInitiator.CleanupStale(_config.TargetIqn, _config.ListenAddress, _config.ListenPort);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：残留清理异常：{ex.Message}");
            }

            if (ConfigService.LastResetReason.Length > 0 || StateService.LastResetReason.Length > 0)
            {
                LogService.DebugFile("后台服务：配置/状态发生过出厂重置，跳过自动加速（可手动启动）。");
                return;
            }
            if (!_state.WarningAccepted)
            {
                LogService.DebugFile("后台服务：使用前提示尚未确认，跳过自动加速（请先打开界面确认）。");
                return;
            }
            if (_config.AllowRiskBypass && !_state.RiskBypassAccepted)
            {
                LogService.DebugFile("后台服务：风险绕过开关尚未确认，跳过自动加速。");
                return;
            }
            if (!L2Manage.PromptRemoveLegacyCaches(_config, interactive: false))
            {
                LogService.DebugFile("后台服务：存在旧布局 L2 缓存，跳过自动加速。");
                return;
            }
            if (!L2Manage.PromptRemoveIncompatibleLedgers(_config, interactive: false))
            {
                LogService.DebugFile("后台服务：存在不兼容 L2 账本，跳过自动加速。");
                return;
            }

            ServiceMaybeAutoStart();
        }

        private void ServiceMaybeAutoStart()
        {
            if (!_serviceHost) return;
            if (!_config.AutoStartEnabled) return;

            List<string> wanted = (_config.AutoStartDiskIdentities ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (wanted.Count == 0)
            {
                LogService.DebugFile("后台服务：未选择自动加速的盘，空闲待命。");
                return;
            }
            if (IsAnyTargetRunning || HasTargetWork || _svcAutoWait) return;
            _ = ServiceAutoWaitAsync(wanted);
        }

        /// <summary>服务启动后的等盘 + 自动加速（与 --autostart 同口径：不弹窗，需人工拍板的一律中止）</summary>
        private async Task ServiceAutoWaitAsync(List<string> wanted)
        {
            _svcAutoWait = true;
            _svcWaitingMissing = new List<string>(wanted);
            Log(Locale.T("service.log.waiting", wanted.Count, ServiceAutoWaitTimeoutMs / 1000));
            try
            {
                List<PhysicalDiskInfo>? found = null;
                var watch = Stopwatch.StartNew();
                while (true)
                {
                    if (!_svcAutoWait || IsAnyTargetRunning || HasTargetWork) return;

                    try
                    {
                        List<PhysicalDiskInfo> all = await Task.Run(() => PhysicalDiskHandle.Enumerate());
                        var byIdentity = new Dictionary<string, PhysicalDiskInfo>(StringComparer.Ordinal);
                        foreach (PhysicalDiskInfo info in all)
                        {
                            string id = PhysicalDiskHandle.DescribeIdentity(info);
                            if (!string.IsNullOrEmpty(id)) byIdentity[id] = info;
                        }

                        List<string> missing = wanted.Where(id => !byIdentity.ContainsKey(id)).ToList();
                        _svcWaitingMissing = missing;
                        if (missing.Count == 0)
                        {
                            found = wanted.ConvertAll(id => byIdentity[id]);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"后台服务：枚举磁盘失败（继续等待）：{ex.Message}");
                        _svcWaitingMissing = new List<string>(wanted);
                    }

                    if (watch.ElapsedMilliseconds >= ServiceAutoWaitTimeoutMs)
                    {
                        string missingText = string.Join(Locale.T("disk.attrSeparator"),
                            _svcWaitingMissing.ConvertAll(FormatIdentityForDisplay));
                        Log(Locale.T("service.log.waitTimeout", ServiceAutoWaitTimeoutMs / 1000, missingText));
                        _svcLastError = Locale.T("service.err.waitTimeout");
                        return;
                    }

                    await Task.Delay(ServicePollIntervalMs);
                }

                if (found == null || !_svcAutoWait || IsAnyTargetRunning || HasTargetWork) return;
                _svcAutoWait = false;
                _svcWaitingMissing.Clear();

                _targetOperationPending = true;
                _targetOperationStarting = true;
                try
                {
                    await ServiceAccelerateCoreAsync(found, requireOffline: true, interactive: false);
                }
                finally
                {
                    _targetOperationPending = false;
                    _targetOperationStarting = false;
                }
            }
            finally
            {
                _svcAutoWait = false;
                _svcWaitingMissing.Clear();
            }
        }

        /// <summary>
        /// 服务端的启动编排：校验 → StartAllAsync（全成或全不成 + 克隆盘类整套重试一次）。
        /// 调用方负责包住 _targetOperationPending / _targetOperationStarting。
        /// </summary>
        private async Task ServiceAccelerateCoreAsync(List<PhysicalDiskInfo> picked, bool requireOffline, bool interactive,
            bool skipL2Preflight = false, IReadOnlyList<bool>? preflightAllowOnlineLedger = null)
        {
            _svcLastError = string.Empty;

            if (!ValidateL2ConfigForStart(picked, interactive) || !ValidateL2SpaceForStart(picked, interactive))
            {
                _svcLastError = Locale.T("service.err.preflight");
                Log(Locale.T("service.log.failed", _svcLastError));
                return;
            }

            if ((long)_config.ListenPort + picked.Count - 1 > 65535)
            {
                Log(Locale.T("main.log.autostart.portOverflow", picked.Count, _config.ListenPort, 65536 - picked.Count));
                _svcLastError = Locale.T("service.err.preflight");
                return;
            }

            // 与手动启动一致：记下本次选择，供下次选盘框默认勾中
            _state.LastAcceleratedDiskIdentities = picked.ConvertAll(PhysicalDiskHandle.DescribeIdentity);
            _state.PhysicalDiskIdentity = _state.LastAcceleratedDiskIdentities.Count > 0
                ? _state.LastAcceleratedDiskIdentities[0] : string.Empty;
            StateService.Save(_state, out _);

            try
            {
                var started = new List<Session>();
                var failures = new List<string>();
                StartFailKind kind = await StartAllAsync(picked, runL2Preflight: true, started, failures,
                    interactive: interactive, requireOffline: requireOffline,
                    skipL2Preflight: skipL2Preflight, preflightAllowOnlineLedger: preflightAllowOnlineLedger);

                if (kind == StartFailKind.CloneDisk)
                {
                    Log(Locale.T("main.log.cloneRetry"));
                    int failuresBeforeStop = failures.Count;
                    await StopStartedAsync(started, failures);
                    if (failures.Count > failuresBeforeStop)
                    {
                        Log(Locale.T("main.log.startAborted"));
                        _svcLastError = string.Join(Environment.NewLine, failures);
                        Log(Locale.T("service.log.failed", _svcLastError));
                        return;
                    }

                    await Task.Delay(CloneRetryDelayMs);
                    started.Clear();
                    failures.Clear();
                    kind = await StartAllAsync(picked, runL2Preflight: false, started, failures,
                        interactive: interactive, requireOffline: requireOffline,
                        skipL2Preflight: skipL2Preflight, preflightAllowOnlineLedger: preflightAllowOnlineLedger);
                }

                if (kind != StartFailKind.None)
                {
                    await StopStartedAsync(started, failures);
                    Log(Locale.T("main.log.startAborted"));
                    if (failures.Count > 0)
                    {
                        Log(Locale.T("main.log.autostart.failed", string.Join(Environment.NewLine, failures)));
                        _svcLastError = string.Join(Environment.NewLine, failures);
                    }
                    return;
                }

                _sessions.AddRange(started);
                Log(Locale.T("main.log.multiDiskSummary", picked.Count));
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：启动编排异常：{ex}");
                Log(Locale.T("service.log.failed", ex.Message));
                _svcLastError = ex.Message;
            }
        }

        /// <summary>界面客户端请求启动（引擎线程上调用）：只做校验并发起异步启动，立即返回是否受理</summary>
        private string ServiceRequestStart(List<string> identities, bool skipL2Preflight = false,
            List<bool>? allowOnlineLedger = null)
        {
            if (IsAnyTargetRunning || HasTargetWork)
            {
                return Locale.T("service.err.busy");
            }

            List<string> ids = (identities ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (ids.Count == 0) return Locale.T("service.err.noDisks");

            // 界面进程刚做完交互式 L2 预检（可能已恢复 L2 条目 / 失效旧账本并保存了配置与状态）：
            // 重读磁盘上的最新配置，确保服务端会话与界面预检用的是同一份配置。
            if (skipL2Preflight)
            {
                DiskConfig loaded = ConfigService.Load();
                loaded.AutoStartDiskIdentities ??= new List<string>();
                _config = loaded;
                _state = StateService.Load();
                StateService.ApplySnapshots(_config, _state);
            }

            _svcAutoWait = false;   // 取消仍在等盘的自动启动
            _svcWaitingMissing.Clear();
            _svcLastError = string.Empty;
            _targetOperationPending = true;
            _targetOperationStarting = true;
            _ = ServiceStartByUserAsync(ids, skipL2Preflight, allowOnlineLedger);
            return string.Empty;
        }

        private async Task ServiceStartByUserAsync(List<string> identities, bool skipL2Preflight = false,
            List<bool>? allowOnlineLedger = null)
        {
            try
            {
                List<PhysicalDiskInfo> all = await Task.Run(() => PhysicalDiskHandle.Enumerate());
                var byIdentity = new Dictionary<string, PhysicalDiskInfo>(StringComparer.Ordinal);
                foreach (PhysicalDiskInfo info in all)
                {
                    string id = PhysicalDiskHandle.DescribeIdentity(info);
                    if (!string.IsNullOrEmpty(id)) byIdentity[id] = info;
                }

                List<string> missing = identities.Where(id => !byIdentity.ContainsKey(id)).ToList();
                if (missing.Count > 0)
                {
                    string missingText = string.Join(Locale.T("disk.attrSeparator"),
                        missing.ConvertAll(FormatIdentityForDisplay));
                    _svcLastError = Locale.T("service.err.disksMissing", missingText);
                    Log(Locale.T("service.err.disksMissing", missingText));
                    return;
                }

                List<PhysicalDiskInfo> found = identities.ConvertAll(id => byIdentity[id]);
                await ServiceAccelerateCoreAsync(found, requireOffline: false, interactive: false,
                    skipL2Preflight: skipL2Preflight, preflightAllowOnlineLedger: allowOnlineLedger);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：处理界面启动请求异常：{ex}");
                _svcLastError = ex.Message;
                Log(Locale.T("service.log.failed", ex.Message));
            }
            finally
            {
                _targetOperationPending = false;
                _targetOperationStarting = false;
            }
        }

        /// <summary>服务停止 / 关机时由控制线程等待：返回的 Task 完成 = 收尾结束</summary>
        internal async Task ServiceStopForControlAsync(bool forShutdown)
        {
            _svcAutoWait = false;
            _svcWaitingMissing.Clear();

            if (forShutdown)
            {
                // 关机 / 预关机：与 OnFormClosing 的 WindowsShutDown 分支同口径（尽量刷卷提交账本）
                foreach (Session session in _sessions.ToArray())
                {
                    Session s = session;
                    try
                    {
                        await Task.Run(() => s.Engine.TryStopForShutdown());
                    }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"后台服务：关机收尾异常：{ex}");
                    }
                }
                _sessions.Clear();
                LogService.DebugFile("后台服务：关机收尾完成（已对全部会话尝试刷盘/登出）。");
                return;
            }

            await ServiceStopCoreAsync();
        }

        /// <summary>界面客户端请求停止 / 服务停止：非交互安全停止（登出失败自动走 ForceStopSafely，其余失败保持运行并记错）</summary>
        private async Task ServiceStopCoreAsync()
        {
            // 若还在等开机自动启动的盘：先取消等待（否则停什么都不会发生，等待会一直挂着）
            _svcAutoWait = false;
            _svcWaitingMissing.Clear();
            _svcLastError = string.Empty;

            // 若此刻正在启动中，等它落定（最多 30 秒）再停
            for (int i = 0; i < 120 && (_targetOperationPending || IsAnyTargetStopping); i++)
            {
                await Task.Delay(250);
            }

            _targetOperationPending = true;
            _targetOperationStarting = false;
            try
            {
                int stoppedCount = 0;
                bool anyLeftOffline = false;
                foreach (Session session in _sessions.ToArray())
                {
                    if (!session.Engine.IsRunning)
                    {
                        _sessions.Remove(session);
                        continue;
                    }

                    try
                    {
                        EngineResult stopped = await Task.Run(session.Engine.Stop);
                        bool done = false;
                        bool leftOffline = false;

                        if (!stopped.Ok)
                        {
                            string failure = DescribeStopFailure(stopped);
                            Log(session.Disk != null
                                ? Locale.T("main.log.stopFailedWithDisk", DiskText.Full(session.Disk, forceOffline: true), failure)
                                : Locale.T("main.log.stopFailed", failure));

                            if (stopped.FailureKind == StopFailureKind.InitiatorLogoutFailed)
                            {
                                Log(Locale.T("stop.autoForce.begin"));
                                try
                                {
                                    EngineResult safe = await Task.Run(session.Engine.ForceStopSafely);
                                    if (safe.Ok)
                                    {
                                        string diskText = session.Disk != null
                                            ? DiskText.Full(session.Disk, forceOffline: true)
                                            : session.Engine.ListenEndpoint;
                                        Log(Locale.T("main.log.stopForcedSafe", diskText, LedgerText(session.Engine.LastLedgerCommit)));
                                        done = true;
                                        leftOffline = session.Disk != null;
                                    }
                                    else
                                    {
                                        Log(Locale.T("stop.autoForce.failed"));
                                        LogService.DebugFile($"后台服务：自动安全停止未成功：{safe.Message}");
                                    }
                                }
                                catch (Exception ex)
                                {
                                    LogService.DebugFile($"后台服务：自动安全停止异常：{ex}");
                                }
                            }

                            if (!done)
                            {
                                _svcLastError = failure;
                                continue;
                            }
                        }
                        else
                        {
                            if (session.Disk != null)
                            {
                                Log(Locale.T("main.log.stopLedger", DiskText.Full(session.Disk, forceOffline: true),
                                    LedgerText(session.Engine.LastLedgerCommit)));
                            }
                            else
                            {
                                Log(Locale.T("main.log.stopRemote", LedgerText(session.Engine.LastLedgerCommit)));
                            }
                            done = true;

                            if (session.Disk != null)
                            {
                                if (session.Config.EnableSsdCache)
                                {
                                    leftOffline = true;
                                    Log(Locale.T("main.log.stoppedDiskOffline", DiskText.Short(session.Disk.DiskNumber)));
                                }
                                else
                                {
                                    int diskNumber = session.Disk.DiskNumber;
                                    string onlineError = string.Empty;
                                    bool online = await Task.Run(() =>
                                        session.Engine.TryReonlineDisk(diskNumber, out onlineError));
                                    if (online)
                                    {
                                        Log(Locale.T("main.log.stoppedDiskAutoOnline", DiskText.Short(diskNumber)));
                                    }
                                    else
                                    {
                                        leftOffline = true;
                                        Log(Locale.T("main.log.stoppedDiskAutoOnlineFailed", DiskText.Short(diskNumber), onlineError));
                                    }
                                }
                            }
                        }

                        if (done)
                        {
                            _sessions.Remove(session);
                            stoppedCount++;
                            if (leftOffline) anyLeftOffline = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        string text = session.Disk != null
                            ? Locale.T("main.log.stopFailedWithDisk", DiskText.Full(session.Disk, forceOffline: true), ex.Message)
                            : Locale.T("main.log.stopFailed", ex.Message);
                        Log(text);
                        _svcLastError = ex.Message;
                        LogService.DebugFile($"后台服务：停止会话异常（继续其余盘）：{ex}");
                    }
                }

                if (stoppedCount > 0 && anyLeftOffline) Log(Locale.T("main.log.releaseDiskHint"));
            }
            finally
            {
                _targetOperationPending = false;
            }
        }

        /// <summary>界面改了设置后通知服务重新读 config.json（仅在空闲时改配置）</summary>
        private void ServiceReloadConfig()
        {
            DiskConfig loaded = ConfigService.Load();
            loaded.AutoStartDiskIdentities ??= new List<string>();
            _config = loaded;
            _state = StateService.Load();
            StateService.ApplySnapshots(_config, _state);
            LogService.DebugFile("后台服务：已重新载入配置。");

            if (!_config.AutoStartEnabled)
            {
                _svcAutoWait = false;
                _svcWaitingMissing.Clear();
            }
            else if (!IsAnyTargetRunning && !HasTargetWork)
            {
                ServiceMaybeAutoStart();
            }
        }

        /// <summary>返回给控制线程：引擎线程收尾完成后释放窗体</summary>
        internal void ServiceHostClose()
        {
            try { Dispose(); } catch { /* 忽略 */ }
        }

        // ===== 服务端日志环形缓冲 =====

        private void ServiceHostRecordLog(string message)
        {
            string normalized = message.Replace("\r\n", "\n").Replace('\r', '\n')
                                       .Replace("\n", Environment.NewLine);
            var line = new SvcLogLine { Time = DateTime.Now.ToString("HH:mm:ss"), Text = normalized };
            lock (_svcLogLock)
            {
                line.Seq = ++_svcLogSeq;
                _svcLogs.Add(line);
                if (_svcLogs.Count > SvcConst.LogRingCapacity)
                {
                    _svcLogs.RemoveRange(0, _svcLogs.Count - SvcConst.LogRingCapacity);
                }
            }
            try { LogService.DebugFile($"[服务] {normalized}"); } catch { /* 日志失败不影响运行 */ }
        }

        private List<SvcLogLine> ServiceHostGetLogs(long after)
        {
            lock (_svcLogLock)
            {
                return _svcLogs.Where(l => l.Seq > after).Take(500).ToList();
            }
        }

        private long ServiceHostLogSeq
        {
            get { lock (_svcLogLock) return _svcLogSeq; }
        }

        // ===== 服务端：状态快照与 IPC 分发（引擎线程上执行） =====

        private SvcStatus BuildServiceStatus()
        {
            var st = new SvcStatus
            {
                Running = IsAnyTargetRunning,
                Busy = _targetOperationPending || IsAnyTargetStopping,
                Starting = _targetOperationPending && _targetOperationStarting,
                Stopping = IsAnyTargetStopping || (_targetOperationPending && !_targetOperationStarting),
                Waiting = _svcAutoWait,
                WaitingMissing = string.Join(", ", _svcWaitingMissing.ConvertAll(FormatIdentityForDisplay)),
                SessionCount = _sessions.Count,
                RunningCount = RunningCount,
                LastError = _svcLastError,
            };

            foreach (Session session in _sessions)
            {
                SvcStats? stats = null;
                try
                {
                    CacheStats snapshot = session.Engine.CreateSnapshot();
                    stats = new SvcStats
                    {
                        IsRunning = snapshot.IsRunning,
                        ActiveConnections = snapshot.ActiveConnections,
                        ListenEndpoint = snapshot.ListenEndpoint,
                        SsdCacheEnabled = snapshot.SsdCacheEnabled,
                        SsdUsedSlots = snapshot.SsdUsedSlots,
                        SsdTotalSlots = snapshot.SsdTotalSlots,
                    };
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"后台服务：读取引擎快照失败：{ex.Message}");
                }

                st.Sessions.Add(new SvcSessionInfo
                {
                    DiskIdentity = session.Disk != null ? PhysicalDiskHandle.DescribeIdentity(session.Disk) : string.Empty,
                    DiskNumber = session.Disk?.DiskNumber ?? -1,
                    DiskText = session.Disk != null ? DiskText.Full(session.Disk) : session.Engine.ListenEndpoint,
                    Iqn = session.Config.TargetIqn,
                    Endpoint = session.Engine.ListenEndpoint,
                    Ledger = LedgerText(session.Engine.LastLedgerCommit),
                    Stats = stats,
                });
            }

            return st;
        }

        /// <summary>
        /// 引擎线程：把当前会话打包成检查器的数据源（完整 CacheStats 每秒一次、单机回环，开销可忽略）。
        /// Key 取稳定身份（磁盘身份串 / remote:端点），这样界面每秒重新取数时检查器的选中项与速率窗口不会丢。
        /// </summary>
        private List<SvcInspectTarget> BuildInspectTargets()
        {
            var list = new List<SvcInspectTarget>();
            foreach (Session session in _sessions)
            {
                CacheStats? stats = null;
                try
                {
                    stats = session.Engine.CreateSnapshot();
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"后台服务：检查器快照失败：{ex.Message}");
                }

                list.Add(new SvcInspectTarget
                {
                    Key = session.Disk != null
                        ? PhysicalDiskHandle.DescribeIdentity(session.Disk)
                        : "remote:" + session.Engine.ListenEndpoint,
                    Label = Inspector.DescribeEngine(session.Engine),
                    Stats = stats,
                });
            }
            return list;
        }

        /// <summary>
        /// 检查器的数据源（UI 线程每秒现取）：
        /// 本地模式直接读本进程的会话引擎；后台服务模式经 IPC 取服务端快照（服务未加速时为空表）。
        /// </summary>
        internal IReadOnlyList<InspectorTarget> GetInspectorTargets()
        {
            // 服务客户端模式下，若远程在界面进程里活动（_sessions 承载远程会话），检查器读本进程会话；
            // 其余情况（纯本地，或服务客户端空闲/服务加速中）读本地会话或经 IPC 取服务端快照。
            if (!_serviceClient || HasUiLocalActivity)
            {
                var local = new List<InspectorTarget>(_sessions.Count);
                foreach (Session session in _sessions)
                {
                    TargetService engine = session.Engine;
                    local.Add(new InspectorTarget
                    {
                        Key = engine,
                        Label = Inspector.DescribeEngine(engine),
                        Snapshot = () => engine.CreateSnapshot(),
                    });
                }
                return local;
            }

            SvcResponse? resp = ServiceIpcClient.Send(new SvcRequest { Cmd = "inspect" }, 2500);
            if (resp?.Ok != true || resp.Targets == null) return Array.Empty<InspectorTarget>();

            var list = new List<InspectorTarget>(resp.Targets.Count);
            foreach (SvcInspectTarget t in resp.Targets)
            {
                SvcInspectTarget captured = t;
                list.Add(new InspectorTarget
                {
                    Key = captured.Key,
                    Label = captured.Label,
                    Snapshot = () => captured.Stats,
                });
            }
            return list;
        }

        /// <summary>
        /// 服务模式下「校验 L2 / 重新联机硬盘」的守卫：它们由界面进程（已提权）直接操作磁盘 / L2 文件，
        /// 服务空闲时执行是安全的；服务正在加速 / 启停 / 等盘时拒绝并提示先停止加速。
        /// </summary>
        private bool BlockServiceClientWhenActive(string noticeKey)
        {
            if (!_serviceClient) return false;

            SvcResponse? resp = ServiceIpcClient.Send(new SvcRequest { Cmd = "status" }, 3000);
            SvcStatus? st = resp?.Ok == true ? resp.Status : _svcLastStatus;
            bool active = st != null && (st.RunningCount > 0 || st.Busy || st.Starting || st.Stopping || st.Waiting);
            if (!active) return false;

            Dialogs.Notice(this, Locale.T("service.msg.title"), Locale.T(noticeKey));
            return true;
        }

        /// <summary>按当前安装状态刷新「安装/卸载后台服务」菜单文案（切语言 / 切模式后也要调）</summary>
        private void UpdateServiceMenuItemText()
        {
            if (_serviceMenuItem == null) return;
            _serviceMenuItem.Text = Locale.T(_svcInstalledCache ? "menu.service.uninstall" : "menu.service.install");
        }

        /// <summary>引擎线程：处理一条 IPC 请求</summary>
        internal SvcResponse HandleServiceRequest(SvcRequest request)
        {
            try
            {
                switch ((request.Cmd ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "ping":
                        return new SvcResponse { Ok = true, Status = BuildServiceStatus() };

                    case "status":
                        return new SvcResponse { Ok = true, Status = BuildServiceStatus() };

                    case "logs":
                        return new SvcResponse
                        {
                            Ok = true,
                            Lines = ServiceHostGetLogs(request.After),
                            Next = ServiceHostLogSeq,
                        };

                    case "start":
                    {
                        string error = ServiceRequestStart(request.Identities ?? new List<string>(),
                            request.SkipL2Preflight, request.AllowOnlineLedger);
                        return new SvcResponse
                        {
                            Ok = error.Length == 0,
                            Error = error.Length == 0 ? null : error,
                            Accepted = error.Length == 0,
                            Status = BuildServiceStatus(),
                        };
                    }

                    case "cancelwait":
                    {
                        if (_svcAutoWait)
                        {
                            _svcAutoWait = false;
                            _svcWaitingMissing.Clear();
                            Log(Locale.T("service.log.waitCancelled"));
                        }
                        return new SvcResponse { Ok = true, Accepted = true, Status = BuildServiceStatus() };
                    }

                    case "stop":
                    {
                        if (!IsAnyTargetRunning && !HasTargetWork && !_svcAutoWait)
                        {
                            return new SvcResponse { Ok = true, Accepted = true, Status = BuildServiceStatus() };
                        }
                        _ = ServiceStopCoreAsync();
                        return new SvcResponse { Ok = true, Accepted = true, Status = BuildServiceStatus() };
                    }

                    case "reloadconfig":
                        ServiceReloadConfig();
                        return new SvcResponse { Ok = true, Accepted = true, Status = BuildServiceStatus() };

                    case "inspect":
                        return new SvcResponse { Ok = true, Targets = BuildInspectTargets() };

                    default:
                        return new SvcResponse { Ok = false, Error = Locale.T("service.err.unknownCmd", request.Cmd ?? string.Empty) };
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：处理 IPC 请求异常（{request.Cmd}）：{ex}");
                return new SvcResponse { Ok = false, Error = ex.Message };
            }
        }

        // ===== 界面：服务菜单 =====

        private void InitServiceMenu()
        {
            _serviceMenuItem = new ToolStripMenuItem(Locale.T("menu.service.install"));
            _serviceMenuItem.Click += (s, e) => ServiceMenuClicked();
            menuStrip1.Items.Add(_serviceMenuItem);

            _svcInstalledCache = ServiceManager.IsInstalled();
        }

        private void ServiceMenuClicked()
        {
            if (_serviceHost) return;

            bool installed = ServiceManager.IsInstalled();
            // 本地加速 / 远程仍在界面进程里活动时不允许安装或卸载并切换模式：
            // 否则本地引擎会被留在界面进程里继续占着源盘、L2 容器与 3260 端口，切到服务客户端后还会与后台服务抢资源。
            if (_peer != null || _remoteListener != null || _remoteStartPending ||
                IsAnyTargetRunning || HasTargetWork || _sessions.Count > 0)
            {
                Dialogs.Notice(this,
                    Locale.T(installed ? "service.uninstall.title" : "service.install.title"),
                    Locale.T(installed ? "service.msg.stopBeforeUninstall" : "service.msg.stopBeforeInstall"));
                return;
            }

            if (!installed)
            {
                if (!Dialogs.Proceed(this, Locale.T("service.install.title"), Locale.T("service.install.body"))) return;

                // 安装后由后台服务接管开机加速：取消界面进程里可能仍在等盘的自动启动，避免切到客户端后它又偷偷起本地引擎
                _autoStartWaiting = false;

                string exePath = Environment.ProcessPath ?? string.Empty;
                if (!ServiceManager.Install(exePath, out string error))
                {
                    Log(Locale.T("service.log.installFailed", error));
                    Dialogs.Fail(this, Locale.T("service.install.title"), Locale.T("service.installFailed", error));
                    return;
                }

                // 服务已接管开机加速：清掉登录计划任务（AutoStartService 检测到服务已安装后会改为删除它）
                if (!AutoStartService.Ensure(_config.AutoStartEnabled, out string taskError))
                {
                    LogService.DebugFile($"后台服务：安装后清理登录任务失败：{taskError}");
                }
                Log(Locale.T("service.log.installed"));
                SwitchToServiceClientMode();
            }
            else
            {
                if (_serviceClient && _svcLastStatus?.ServiceAvailable == true &&
                    (_svcLastStatus.RunningCount > 0 || _svcLastStatus.Busy))
                {
                    Dialogs.Notice(this, Locale.T("service.uninstall.title"), Locale.T("service.uninstall.busy"));
                    return;
                }
                if (!Dialogs.Proceed(this, Locale.T("service.uninstall.title"), Locale.T("service.uninstall.body"))) return;

                if (!ServiceManager.Uninstall(out string error))
                {
                    Log(Locale.T("service.log.uninstallFailed", error));
                    Dialogs.Fail(this, Locale.T("service.uninstall.title"), Locale.T("service.uninstallFailed", error));
                    return;
                }

                Log(Locale.T("service.log.uninstalled"));
                _config.AutoStartEnabled = _config.AutoStartEnabled;   // 保持当前开关
                if (_config.AutoStartEnabled && !AutoStartService.Apply(true, out string taskError))
                {
                    Log(Locale.T("main.log.autoStartTaskFailed", taskError));
                }
                SwitchToLocalMode();
            }
        }

        private void SwitchToServiceClientMode()
        {
            if (_serviceHost) return;
            _autoStartWaiting = false;
            _serviceClient = true;
            _svcInstalledCache = true;
            _svcLastStatus = null;
            _svcConnErrorShown = false;
            UpdateServiceMenuItemText();
            Log(Locale.T("service.log.switchedToClient"));
            _svcPollingStarted = true;
            StartServiceClientPolling();
            RefreshStatus();
        }

        private void SwitchToLocalMode()
        {
            _serviceClient = false;
            _svcPollingStarted = false;
            _svcPollSession++;
            _svcLastStatus = null;
            _svcInstalledCache = false;

            _config = ConfigService.Load();
            _config.AutoStartDiskIdentities ??= new List<string>();
            _state = StateService.Load();
            StateService.ApplySnapshots(_config, _state);
            _config.AutoStartDiskIdentities ??= new List<string>();

            UpdateServiceMenuItemText();
            Log(Locale.T("service.log.switchedToLocal"));
            RefreshStatus();
        }

        // ===== 界面客户端：轮询、渲染与转发 =====

        private void StartServiceClientPolling()
        {
            int mySession = ++_svcPollSession;
            _ = Task.Run(async () =>
            {
                // 轮询循环本身跑在线程池上；每次要用 UI 时切回 UI 线程（Invoke）
                long lastSeq = 0;
                while (_serviceClient && _svcPollSession == mySession && !IsDisposed)
                {
                    try
                    {
                        bool installed = ServiceManager.IsInstalled();
                        SvcResponse? statusResp = ServiceIpcClient.Send(new SvcRequest { Cmd = "status" }, 3000);
                        SvcStatus? status = null;
                        List<SvcLogLine> lines = new();
                        long lastSeqLocal = lastSeq;

                        if (statusResp?.Ok == true && statusResp.Status != null)
                        {
                            status = statusResp.Status;
                            status.ServiceAvailable = true;
                            SvcResponse? logResp = ServiceIpcClient.Send(new SvcRequest { Cmd = "logs", After = lastSeqLocal }, 3000);
                            if (logResp?.Ok == true)
                            {
                                lines = logResp.Lines ?? new List<SvcLogLine>();
                                lastSeq = logResp.Next;
                            }
                        }

                        if (IsDisposed || !_serviceClient || _svcPollSession != mySession) break;
                        try
                        {
                            if (IsHandleCreated)
                            {
                                BeginInvoke(new Action(() => ApplyServiceClientPoll(status, lines, installed)));
                            }
                        }
                        catch (InvalidOperationException) { break; }
                    }
                    catch (Exception ex)
                    {
                        LogService.DebugFile($"后台服务客户端轮询异常：{ex.Message}");
                    }
                    await Task.Delay(550).ConfigureAwait(false);
                }
            });
        }

        /// <summary>UI 线程：把一次轮询结果落到缓存与日志框</summary>
        private void ApplyServiceClientPoll(SvcStatus? status, List<SvcLogLine> lines, bool installed)
        {
            if (!_serviceClient || IsDisposed) return;

            _svcInstalledCache = installed;
            if (lines.Count > 0) AppendRemoteServiceLogs(lines);

            if (status != null)
            {
                _svcLastStatus = status;
                _svcConnErrorShown = false;
            }
            else
            {
                _svcLastStatus = new SvcStatus { ServiceAvailable = false };
                if (!_svcConnErrorShown)
                {
                    _svcConnErrorShown = true;
                    Log(Locale.T("service.log.disconnected"));
                }
            }
            RefreshStatus();
        }

        private void AppendRemoteServiceLogs(List<SvcLogLine> lines)
        {
            if (txtLog.IsDisposed) return;
            foreach (SvcLogLine line in lines)
            {
                string normalized = (line.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n')
                                          .Replace("\n", Environment.NewLine);
                string text = Locale.T("service.log.remoteLine", line.Time ?? string.Empty, normalized);
                txtLog.AppendText(text + Environment.NewLine);
            }
        }

        /// <summary>RefreshStatus 的客户端分支：只渲染服务快照，不读本地引擎</summary>
        private void RefreshStatusForServiceClient()
        {
            UpdateServiceMenuItemText();

            SvcStatus? st = _svcLastStatus;
            bool available = st != null && st.ServiceAvailable;
            bool busy = available && st!.Busy;
            bool anyRunning = available && st!.RunningCount > 0;
            int sessionCount = available ? st!.SessionCount : 0;
            int runningCount = available ? st!.RunningCount : 0;

            SetSubtitle(Locale.T("main.subtitle.service"));
            设置ToolStripMenuItem.Enabled = available && !anyRunning && !busy;
            // 校验 L2 / 重新联机：服务空闲时由界面进程直接执行（服务在忙时点击会提示先停止加速）
            _verifyL2MenuItem.Enabled = available && !anyRunning && !busy;
            _reonlineMenuItem.Enabled = available && !anyRunning && !busy;
            // 远程在本进程使用本地引擎：保持可点（不再一禁了之）；服务加速/启停中点击由 EnsureRemoteAllowed 提示先停止
            _remoteMenuItem.Enabled = true;
            _serviceMenuItem!.Enabled = !available || (!busy && !anyRunning);

            if (!available)
            {
                btnStartStop.Enabled = false;
                btnStartStop.Text = Locale.T("main.button.start");
                lblTargetStatus.Text = Locale.T("service.status.disconnected");
                return;
            }

            if (busy)
            {
                btnStartStop.Enabled = false;
                btnStartStop.Text = Locale.T(st.Starting ? "main.button.starting" : "main.button.stopping");
                lblTargetStatus.Text = st.Stopping ? Locale.T("engine.stop.pending") : btnStartStop.Text;
                return;
            }

            btnStartStop.Enabled = true;

            if (sessionCount > 1)
            {
                lblTargetStatus.Text = Locale.T("main.status.multiRunning", runningCount, sessionCount);
                btnStartStop.Text = Locale.T("main.button.stopAll", sessionCount);
                return;
            }

            SvcStats? stats = sessionCount > 0 ? st.Sessions[0].Stats : null;
            if (st.Waiting)
            {
                lblTargetStatus.Text = Locale.T("service.status.waiting", st.WaitingMissing);
                btnStartStop.Text = Locale.T("main.button.start");
                return;
            }

            if (stats != null && stats.IsRunning)
            {
                string linkState = stats.ActiveConnections switch
                {
                    > 0 => Locale.T("main.status.linkConnected", stats.ActiveConnections),
                    0 => Locale.T("main.status.linkConnectPrompt"),
                    _ => Locale.T("main.status.linkUnknown"),
                };
                lblTargetStatus.Text = Locale.T("main.status.iscsiListening", stats.ListenEndpoint, linkState);
                btnStartStop.Text = Locale.T("main.button.stop");
            }
            else
            {
                string firstErrorLine = FirstLine(st.LastError);
                lblTargetStatus.Text = firstErrorLine.Length > 0
                    ? Locale.T("service.status.lastError", firstErrorLine)
                    : Locale.T("main.status.iscsiNotListening");
                btnStartStop.Text = Locale.T("main.button.start");
            }
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            int idx = normalized.IndexOf('\n');
            string line = idx >= 0 ? normalized.Substring(0, idx) : normalized;
            line = line.Trim();
            return line.Length > 80 ? line.Substring(0, 80) + "…" : line;
        }

        /// <summary>客户端模式下点主按钮：启动 = 本地选盘后把身份列表交给服务；停止 = 通知服务停</summary>
        private void ServiceClientStartStopClicked()
        {
            _autoStartWaiting = false;
            SvcStatus? st = _svcLastStatus;
            if (st == null || !st.ServiceAvailable)
            {
                Dialogs.Notice(this, Locale.T("service.msg.title"), Locale.T("service.status.disconnected"));
                return;
            }
            if (st.Busy) return;

            if (st.RunningCount > 0)
            {
                _ = ServiceClientSendStopAsync();
                return;
            }
            _ = ServiceClientStartAsync();
        }

        private List<PhysicalDiskInfo>? PickDisksForServiceStart()
        {
            try
            {
                List<PhysicalDiskInfo> disks = PhysicalDiskHandle.Enumerate();
                if (disks.Count == 0)
                {
                    Dialogs.Notice(this, Locale.T("dialog.notice.noDisks"), Locale.T("main.msg.noDisks"));
                    return null;
                }

                var l2CacheDiskByTarget = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (L2DiskConfig entry in _config.L2Disks)
                {
                    if (!entry.Enabled) continue;
                    if (string.IsNullOrWhiteSpace(entry.DiskIdentity)) continue;
                    if (string.IsNullOrWhiteSpace(entry.CacheVolume)) continue;
                    int number = PhysicalDiskHandle.GetL2CacheDiskNumber(true, entry.CacheVolume);
                    if (number >= 0) l2CacheDiskByTarget[entry.DiskIdentity] = number;
                }

                using var pick = new PickerForm(disks, _state.LastAcceleratedDiskIdentities, l2CacheDiskByTarget,
                    "selectDisk.ok.start");
                if (pick.ShowDialog(this) != DialogResult.OK || pick.SelectedDisks.Count == 0) return null;
                return pick.SelectedDisks;
            }
            catch (Exception ex)
            {
                Dialogs.Fail(this, Locale.T("dialog.fail.enumerateDisk"), Locale.T("main.msg.enumerateFailed", ex.Message));
                return null;
            }
        }

        private async Task ServiceClientStartAsync()
        {
            // 服务若还在等开机自动启动的盘：先取消等待，避免界面做 L2 预检（可能是模态校验）期间服务抢先起盘
            if (_svcLastStatus?.Waiting == true)
            {
                SvcResponse? cancel = await Task.Run(() =>
                    ServiceIpcClient.Send(new SvcRequest { Cmd = "cancelwait" }, 3000));
                if (cancel?.Ok == true && cancel.Status != null)
                {
                    cancel.Status.ServiceAvailable = true;
                    _svcLastStatus = cancel.Status;
                    RefreshStatus();
                }
            }

            List<PhysicalDiskInfo>? picked = PickDisksForServiceStart();
            if (picked == null || picked.Count == 0) return;

            if (!ValidateL2ConfigForStart(picked)) return;
            if (!ValidateL2SpaceForStart(picked)) return;
            if ((long)_config.ListenPort + picked.Count - 1 > 65535)
            {
                Dialogs.Notice(this, Locale.T("dialog.startFailed"),
                    Locale.T("main.msg.listenPortOverflow", picked.Count, _config.ListenPort, 65536 - picked.Count));
                return;
            }

            // 服务端启动是无交互的（Session 0 不能弹窗）。L2 预检里所有需要用户拍板的事
            // （容量放大/缩小确认、校验、清空、无视风险启动、中止）必须在界面进程里问完，
            // 再把“已预检”和每盘的「无视风险启动」标记交给服务，服务端据此跳过无交互预检直接起引擎。
            var allowOnline = new List<bool>(picked.Count);
            for (int index = 0; index < picked.Count; index++)
            {
                PhysicalDiskInfo disk = picked[index];
                DiskConfig sessionConfig = BuildSessionConfig(disk, index);
                if (!RunL2Preflight(sessionConfig, disk, out bool allowOnlineLedger, interactive: true))
                {
                    Log(Locale.T("main.log.startCancelledAtL2", DiskText.Full(disk)));
                    return;
                }
                allowOnline.Add(allowOnlineLedger);
            }

            List<string> ids = picked.ConvertAll(PhysicalDiskHandle.DescribeIdentity);
            if (ids.Any(string.IsNullOrEmpty))
            {
                Dialogs.Fail(this, Locale.T("dialog.startFailed"), Locale.T("service.msg.badIdentity"));
                return;
            }

            _state.LastAcceleratedDiskIdentities = ids.ToList();
            _state.PhysicalDiskIdentity = ids[0];
            StateService.Save(_state, out _);

            SvcResponse? resp = await Task.Run(() =>
                ServiceIpcClient.Send(new SvcRequest
                {
                    Cmd = "start",
                    Identities = ids,
                    SkipL2Preflight = true,
                    AllowOnlineLedger = allowOnline,
                }, 6000));
            if (resp == null)
            {
                Log(Locale.T("service.log.startRejected", Locale.T("service.log.ipcTimeout")));
            }
            else if (!resp.Ok)
            {
                Log(Locale.T("service.log.startRejected", resp.Error ?? string.Empty));
            }
            else
            {
                Log(Locale.T("service.log.startSent", ids.Count));
            }
            RefreshStatus();
        }

        private async Task ServiceClientSendStopAsync()
        {
            Log(Locale.T("service.log.stopSent"));
            SvcResponse? resp = await Task.Run(() =>
                ServiceIpcClient.Send(new SvcRequest { Cmd = "stop" }, 6000));
            if (resp == null)
            {
                Log(Locale.T("service.log.stopRejected", Locale.T("service.log.ipcTimeout")));
            }
            else if (!resp.Ok)
            {
                Log(Locale.T("service.log.stopRejected", resp.Error ?? string.Empty));
            }
            RefreshStatus();
        }

        /// <summary>设置保存成功后（客户端模式）通知服务重读配置</summary>
        private void NotifyServiceReloadConfig()
        {
            if (!_serviceClient) return;
            SvcResponse? resp = ServiceIpcClient.Send(new SvcRequest { Cmd = "reloadconfig" }, 4000);
            if (resp?.Ok == true)
                Log(Locale.T("service.log.configReloaded"));
            else
                Log(Locale.T("service.log.configReloadFailed"));
        }

        /// <summary>
        /// 服务模式下打开「远程」前的守卫：
        ///  · 服务空闲 / 未连接 ⇒ 允许，远程照原流程由界面进程承载（配对、开放监听、启停远程加速）；
        ///  · 服务仅在等开机自动启动的盘 ⇒ 先取消等待（把运行权让给远程），再允许；
        ///  · 服务正在加速或在启停 ⇒ 提示先停止加速。
        /// 服务与远程互斥，避免两边同时抢源盘、L2 容器与 iSCSI 端口。
        /// </summary>
        private bool EnsureRemoteAllowed()
        {
            if (!_serviceClient) return true;
            if (HasUiLocalActivity) return true;   // 远程已在界面进程里运行/配对

            SvcResponse? resp = ServiceIpcClient.Send(new SvcRequest { Cmd = "status" }, 3000);
            SvcStatus? st = resp?.Ok == true ? resp.Status : null;
            if (st == null) return true;   // 服务未响应（未运行）：直接在本进程使用远程

            if (st.Waiting && !st.Busy && st.RunningCount == 0 && !st.Stopping)
            {
                ServiceIpcClient.Send(new SvcRequest { Cmd = "cancelwait" }, 3000);
                return true;
            }

            if (st.RunningCount > 0 || st.Busy || st.Starting || st.Stopping)
            {
                Dialogs.Notice(this, Locale.T("service.msg.title"), Locale.T("service.msg.stopBeforeRemote"));
                return false;
            }
            return true;
        }

        private void StartServiceClientOnLoad()
        {
            if (!_serviceClient || _svcPollingStarted) return;
            _svcPollingStarted = true;
            _svcInstalledCache = ServiceManager.IsInstalled();
            Log(Locale.T("service.log.connected"));
            StartServiceClientPolling();
        }

        /// <summary>服务客户端轮询是否已经启动（--tray 隐藏启动时在构造期就启动，窗口首次显示时 Load 不重复启动）</summary>
        private bool _svcPollingStarted;
    }
}
