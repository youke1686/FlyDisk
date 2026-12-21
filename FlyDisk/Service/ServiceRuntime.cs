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
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;
using FlyDisk.Theming;

namespace FlyDisk.Service
{
    /// <summary>
    /// 服务引擎线程的同步上下文：把 async/await 的续体排进一个单线程队列。
    ///
    /// 为什么需要它：<see cref="Form1"/> 的启停链路原本跑在 WinForms UI 线程上（续体经
    /// <c>WindowsFormsSynchronizationContext</c> 回到 UI 线程）。服务宿主没有窗口、没有消息循环，
    /// 这里用同样的"单线程串行"语义承载引擎：控件对象只在这条线程上被读写，不创建任何窗口句柄。
    /// </summary>
    internal sealed class ServiceSyncContext : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add(() => d(state));
            }
            catch (InvalidOperationException)
            {
                // 队列已关闭（引擎正在退出）：丢弃迟到的续体
            }
        }

        /// <summary>把一段操作排到引擎线程（不等待、不返回结果）</summary>
        public void PostAction(Action action)
        {
            try
            {
                _queue.Add(action);
            }
            catch (InvalidOperationException)
            {
                // 队列已关闭（引擎正在退出）：丢弃
            }
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (SynchronizationContext.Current == this)
            {
                d(state);
                return;
            }
            Send(() => { d(state); return true; }, 5000);
        }

        /// <summary>在引擎线程上同步执行 <paramref name="func"/> 并取回结果（供 IPC 线程调用）</summary>
        public T Send<T>(Func<T> func, int timeoutMs)
        {
            if (SynchronizationContext.Current == this) return func();

            using var done = new ManualResetEventSlim(false);
            T result = default!;
            Exception? error = null;
            try
            {
                _queue.Add(() =>
                {
                    try { result = func(); }
                    catch (Exception ex) { error = ex; }
                    finally { done.Set(); }
                });
            }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException("engine loop is closed");
            }

            if (!done.Wait(timeoutMs)) throw new TimeoutException("engine thread did not answer in time");
            if (error != null) throw error;
            return result;
        }

        /// <summary>引擎线程主循环：一直处理排队的任务，直到 <see cref="Complete"/> 被调用且队列清空</summary>
        public void RunLoop()
        {
            foreach (Action action in _queue.GetConsumingEnumerable())
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"后台服务：引擎任务异常：{ex}");
                }
            }
        }

        public void Complete()
        {
            try { _queue.CompleteAdding(); } catch { /* 已关闭 */ }
        }
    }

    /// <summary>
    /// 服务进程里的引擎宿主：一条 STA 线程 + 上面那个同步上下文，里面构造一个**不显示**的 Form1。
    /// 复用 Form1 里既有的非交互启停链路（与 --autostart 同源），不另写一套引擎编排。
    /// </summary>
    internal sealed class EngineHostRuntime : IDisposable
    {
        private ServiceSyncContext? _ctx;
        private Thread? _thread;
        private Form1? _form;
        private readonly ManualResetEventSlim _ready = new(false);
        private string _initError = string.Empty;

        public string InitError => _initError;

        public void Start()
        {
            _thread = new Thread(ThreadProc)
            {
                IsBackground = true,
                Name = "FlyDisk.EngineHost",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        private void ThreadProc()
        {
            var ctx = new ServiceSyncContext();
            _ctx = ctx;
            SynchronizationContext.SetSynchronizationContext(ctx);
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                ThemeManager.Initialize();

                DiskConfig config = ConfigService.Load();
                if (!string.IsNullOrWhiteSpace(config.Language)) Locale.SetLanguage(config.Language);

                _form = new Form1(autoStart: false, serviceHost: true, serviceClient: false);
                _form.ServiceHostInit();
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                LogService.DebugFile($"后台服务：引擎宿主初始化失败：{ex}");
            }

            _ready.Set();
            try
            {
                ctx.RunLoop();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：引擎循环异常退出：{ex}");
            }
            LogService.DebugFile("后台服务：引擎线程结束。");
        }

        public bool WaitReady(int timeoutMs)
            => _ready.Wait(timeoutMs) && _initError.Length == 0 && _form != null && _ctx != null;

        /// <summary>处理一条 IPC 请求（切到引擎线程执行，带超时）</summary>
        public SvcResponse Handle(SvcRequest request)
        {
            ServiceSyncContext? ctx = _ctx;
            Form1? form = _form;
            if (ctx == null || form == null)
            {
                return new SvcResponse { Ok = false, Error = _initError.Length > 0 ? _initError : "engine not ready" };
            }
            try
            {
                return ctx.Send(() => form.HandleServiceRequest(request), 15000);
            }
            catch (TimeoutException)
            {
                return new SvcResponse { Ok = false, Error = "engine busy (timeout)" };
            }
            catch (Exception ex)
            {
                return new SvcResponse { Ok = false, Error = ex.Message };
            }
        }

        /// <summary>服务停止 / 关机：让引擎收尾（优雅停止或关机刷盘），然后结束引擎线程</summary>
        public bool StopAndExit(bool shutdown, int timeoutMs)
        {
            ServiceSyncContext? ctx = _ctx;
            Form1? form = _form;
            if (ctx == null || form == null) return true;

            try
            {
                var taskTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                ctx.PostAction(() =>
                {
                    try { taskTcs.TrySetResult(form.ServiceStopForControlAsync(shutdown)); }
                    catch (Exception ex) { taskTcs.TrySetException(ex); }
                });

                bool ok = true;
                if (!taskTcs.Task.Wait(Math.Min(timeoutMs, 5000)))
                {
                    LogService.DebugFile("后台服务：停止任务下发超时。");
                    ok = false;
                }
                else if (taskTcs.Task.IsCompletedSuccessfully)
                {
                    Task stopTask = taskTcs.Task.Result;
                    if (!stopTask.Wait(timeoutMs))
                    {
                        LogService.DebugFile("后台服务：引擎收尾超时。");
                        ok = false;
                    }
                }
                else
                {
                    LogService.DebugFile($"后台服务：停止任务异常：{taskTcs.Task.Exception?.GetBaseException().Message}");
                    ok = false;
                }

                var closed = new ManualResetEventSlim(false);
                ctx.PostAction(() => { try { form.ServiceHostClose(); } finally { closed.Set(); } });
                closed.Wait(3000);

                ctx.Complete();
                _thread?.Join(5000);
                return ok;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：停止引擎异常：{ex}");
                ctx.Complete();
                return false;
            }
        }

        public void Dispose()
        {
            _ctx?.Complete();
            if (_thread != null && _thread.IsAlive) _thread.Join(3000);
        }
    }

    /// <summary>
    /// Windows 服务入口（SCM 调用）：<c>FlyDisk.exe --service</c>。
    /// 服务名 FlyDiskSvc，LocalSystem，自动启动；开机即进入 RUNNING 并开始等源盘 / 自动加速。
    /// </summary>
    internal static class ServiceRuntime
    {
        // 控制码
        private const uint ControlStop = 0x00000001;
        private const uint ControlInterrogate = 0x00000004;
        private const uint ControlShutdown = 0x00000005;
        private const uint ControlPreShutdown = 0x0000000F;

        // dwControlsAccepted
        private const uint AcceptStop = 0x00000001;
        private const uint AcceptShutdown = 0x00000004;
        private const uint AcceptInterrogate = 0x00000080;
        private const uint AcceptPreShutdown = 0x00000100;

        private delegate void ServiceMainProc(int argc, IntPtr argv);

        // 必须用静态字段 root 住委托，否则 GC 回收后 SCM 回调会崩
        private static readonly ServiceManager.HandlerEx HandlerDelegate = ControlHandler;
        private static readonly ServiceMainProc ServiceMainDelegate = ServiceMain;

        private static IntPtr _statusHandle;
        private static readonly ManualResetEventSlim StopEvent = new(false);
        private static volatile bool _shutdownMode;

        /// <summary>由 Program.Main 在 --service 时调用；阻塞到服务结束</summary>
        public static void RunAsService()
        {
            using var instanceMutex = new Mutex(true, @"Global\FlyDisk.ServiceHost", out bool createdNew);
            if (!createdNew)
            {
                LogService.DebugFile("后台服务：已有实例在运行，退出。");
                return;
            }

            IntPtr namePtr = IntPtr.Zero;
            IntPtr table = IntPtr.Zero;
            try
            {
                namePtr = Marshal.StringToHGlobalUni(SvcConst.ServiceName);
                table = Marshal.AllocHGlobal(IntPtr.Size * 4);   // 2 × SERVICE_TABLE_ENTRYW（每项 2 个指针）
                Marshal.WriteIntPtr(table, 0, namePtr);
                Marshal.WriteIntPtr(table, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(ServiceMainDelegate));
                Marshal.WriteIntPtr(table, IntPtr.Size * 2, IntPtr.Zero);
                Marshal.WriteIntPtr(table, IntPtr.Size * 3, IntPtr.Zero);

                Console.WriteLine("FlyDisk service starting...");
                if (!ServiceManager.RunDispatcher(table))
                {
                    LogService.DebugFile($"后台服务：StartServiceCtrlDispatcher 失败（错误码 {Marshal.GetLastWin32Error()}）；本程序只能由 SCM 启动。");
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：RunAsService 异常：{ex}");
            }
            finally
            {
                if (table != IntPtr.Zero) Marshal.FreeHGlobal(table);
                if (namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr);
            }
        }

        private static void ServiceMain(int argc, IntPtr argv)
        {
            EngineHostRuntime? host = null;
            try
            {
                _statusHandle = ServiceManager.RegisterHandler(SvcConst.ServiceName, HandlerDelegate);
                if (_statusHandle == IntPtr.Zero)
                {
                    LogService.DebugFile($"后台服务：RegisterServiceCtrlHandlerEx 失败（错误码 {Marshal.GetLastWin32Error()}）。");
                    return;
                }

                ServiceManager.ReportStatus(_statusHandle, ServiceManager.StateStartPending, 0, 30000, 1);

                host = new EngineHostRuntime();
                host.Start();
                if (!host.WaitReady(30000))
                {
                    LogService.DebugFile($"后台服务：引擎宿主启动失败：{host.InitError}");
                    host.Dispose();
                    ServiceManager.ReportStatus(_statusHandle, ServiceManager.StateStopped, 0, 0, 0);
                    return;
                }

                ServiceManager.ReportStatus(_statusHandle, ServiceManager.StateRunning,
                    AcceptStop | AcceptShutdown | AcceptPreShutdown | AcceptInterrogate, 0, 0);
                LogService.DebugFile($"后台服务：已进入 RUNNING（PID {Environment.ProcessId}，会话 {System.Diagnostics.Process.GetCurrentProcess().SessionId}）。");

                using var cts = new CancellationTokenSource();
                ServiceIpcServer.StartLoop(host.Handle, cts.Token);

                StopEvent.Wait();
                cts.Cancel();

                bool shutdown = _shutdownMode;
                LogService.DebugFile($"后台服务：收到停止请求（{(shutdown ? "关机/预关机" : "停止服务")}），开始收尾。");
                ServiceManager.ReportStatus(_statusHandle, ServiceManager.StateStopPending, 0, 60000, 2);

                bool ok = host.StopAndExit(shutdown, 40000);
                host.Dispose();

                ServiceManager.ReportStatus(_statusHandle, ServiceManager.StateStopped, 0, 0, 0);
                LogService.DebugFile($"后台服务：已停止（{(ok ? "正常完成" : "收尾超时/异常")}）。");
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"后台服务：ServiceMain 异常：{ex}");
                try { host?.Dispose(); } catch { /* 忽略 */ }
                if (_statusHandle != IntPtr.Zero)
                {
                    ServiceManager.ReportStatus(_statusHandle, ServiceManager.StateStopped, 0, 0, 0);
                }
            }
        }

        private static bool ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
        {
            switch (control)
            {
                case ControlStop:
                    _shutdownMode = false;
                    StopEvent.Set();
                    return true;
                case ControlShutdown:
                case ControlPreShutdown:
                    _shutdownMode = true;
                    StopEvent.Set();
                    return true;
                case ControlInterrogate:
                    return true;
                default:
                    return false;
            }
        }
    }
}
