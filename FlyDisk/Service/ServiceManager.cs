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
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FlyDisk.Engine;

namespace FlyDisk.Service
{
    /// <summary>
    /// Windows 服务控制管理器（SCM）的薄封装：安装 / 卸载 / 查询 / 启停后台服务。
    /// 全部走 advapi32 原生 API（不依赖 sc.exe），调用方需要管理员权限（本程序清单是 requireAdministrator）。
    /// 服务以 LocalSystem 运行（SCM 默认），启动类型为自动（开机即起，不等用户登录）。
    /// </summary>
    internal static class ServiceManager
    {
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
        private const uint SERVICE_ALL_ACCESS = 0xF01FF;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
        private const uint SERVICE_AUTO_START = 0x00000002;
        private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
        private const uint SERVICE_ERROR_NORMAL = 0x00000001;
        private const uint SERVICE_CONTROL_STOP = 0x00000001;

        private const uint SERVICE_CONFIG_DESCRIPTION = 1;

        private const uint SERVICE_STOPPED = 1;
        private const uint SERVICE_START_PENDING = 2;
        private const uint SERVICE_STOP_PENDING = 3;
        private const uint SERVICE_RUNNING = 4;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SERVICE_DESCRIPTION
        {
            public string lpDescription;
        }

        internal delegate bool HandlerEx(uint control, uint eventType, IntPtr eventData, IntPtr context);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateServiceW(
            IntPtr scManager, string serviceName, string displayName, uint desiredAccess,
            uint serviceType, uint startType, uint errorControl, string binaryPathName,
            string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName, string? password);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeServiceConfigW(
            IntPtr service, uint serviceType, uint startType, uint errorControl,
            string? binaryPathName, string? loadOrderGroup, IntPtr tagId,
            string? dependencies, string? serviceStartName, string? password, string? displayName);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel, ref SERVICE_DESCRIPTION info);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StartServiceW(IntPtr service, int numArgs, IntPtr args);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ControlService(IntPtr service, uint control, ref SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatus(IntPtr service, ref SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteService(IntPtr service);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, HandlerEx handler, IntPtr context);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetServiceStatus(IntPtr statusHandle, ref SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StartServiceCtrlDispatcherW(IntPtr serviceTable);

        private static string LastErrorText() => new Win32Exception(Marshal.GetLastWin32Error()).Message;

        /// <summary>服务是否已注册（含已停止的服务）</summary>
        public static bool IsInstalled()
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, SvcConst.ServiceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;
                CloseServiceHandle(svc);
                return true;
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        /// <summary>当前服务状态：已安装 / 是否运行中</summary>
        public static bool TryQuery(out bool installed, out bool running)
        {
            installed = false;
            running = false;
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, SvcConst.ServiceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return true;   // 未安装
                installed = true;
                try
                {
                    var status = new SERVICE_STATUS();
                    if (QueryServiceStatus(svc, ref status))
                    {
                        running = status.dwCurrentState == SERVICE_RUNNING || status.dwCurrentState == SERVICE_START_PENDING;
                    }
                    return true;
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        /// <summary>服务二进制路径（带引号的 exe + --service）</summary>
        public static string BuildBinPath(string exePath) => $"\"{exePath}\" {SvcConst.ServiceArg}";

        /// <summary>
        /// 安装（或校正）后台服务并启动它。已存在时只更新 binPath / 启动类型 / 描述，不重建。
        /// 最多等待 25 秒让服务进入 RUNNING。
        /// </summary>
        public static bool Install(string exePath, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                error = "找不到程序路径：" + exePath;
                return false;
            }

            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE);
            if (scm == IntPtr.Zero)
            {
                error = "打开服务管理器失败：" + LastErrorText();
                return false;
            }

            try
            {
                string binPath = BuildBinPath(exePath);
                IntPtr svc = OpenServiceW(scm, SvcConst.ServiceName, SERVICE_ALL_ACCESS);
                if (svc == IntPtr.Zero)
                {
                    svc = CreateServiceW(scm, SvcConst.ServiceName, SvcConst.DisplayName, SERVICE_ALL_ACCESS,
                        SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL, binPath,
                        null, IntPtr.Zero, null, null, null);
                    if (svc == IntPtr.Zero)
                    {
                        error = "创建服务失败：" + LastErrorText();
                        return false;
                    }
                    LogService.DebugFile($"后台服务：已创建服务 {SvcConst.ServiceName}，binPath={binPath}");
                }
                else
                {
                    if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE,
                            binPath, null, IntPtr.Zero, null, null, null, null))
                    {
                        error = "更新服务配置失败：" + LastErrorText();
                        CloseServiceHandle(svc);
                        return false;
                    }
                    LogService.DebugFile($"后台服务：已更新服务 {SvcConst.ServiceName}，binPath={binPath}");
                }

                try
                {
                    var desc = new SERVICE_DESCRIPTION { lpDescription = SvcConst.Description };
                    ChangeServiceConfig2W(svc, SERVICE_CONFIG_DESCRIPTION, ref desc);
                }
                catch { /* 描述只是锦上添花 */ }

                var st = new SERVICE_STATUS();
                if (QueryServiceStatus(svc, ref st))
                {
                    if (st.dwCurrentState == SERVICE_RUNNING)
                    {
                        CloseServiceHandle(svc);
                        return true;
                    }
                    if (st.dwCurrentState == SERVICE_STOP_PENDING)
                    {
                        if (!WaitForState(svc, SERVICE_STOPPED, 25000, out error))
                        {
                            CloseServiceHandle(svc);
                            return false;
                        }
                    }
                }

                if (!StartServiceW(svc, 0, IntPtr.Zero))
                {
                    int rc = Marshal.GetLastWin32Error();
                    // 1056 = ERROR_SERVICE_ALREADY_RUNNING（竞态）；其余按失败报
                    if (rc != 1056)
                    {
                        error = "启动服务失败：" + new Win32Exception(rc).Message;
                        CloseServiceHandle(svc);
                        return false;
                    }
                }

                bool ok = WaitForState(svc, SERVICE_RUNNING, 25000, out error);
                CloseServiceHandle(svc);
                if (ok) LogService.DebugFile("后台服务：服务已启动并进入 RUNNING。");
                return ok;
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        /// <summary>停止并删除后台服务（先发 STOP 让它优雅收尾，最多等 30 秒）。</summary>
        public static bool Uninstall(out string error)
        {
            error = string.Empty;
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE);
            if (scm == IntPtr.Zero)
            {
                error = "打开服务管理器失败：" + LastErrorText();
                return false;
            }

            try
            {
                IntPtr svc = OpenServiceW(scm, SvcConst.ServiceName, SERVICE_ALL_ACCESS);
                if (svc == IntPtr.Zero)
                {
                    int rc = Marshal.GetLastWin32Error();
                    if (rc == 1060) return true;   // ERROR_SERVICE_DOES_NOT_EXIST：已经没有
                    error = "打开服务失败：" + new Win32Exception(rc).Message;
                    return false;
                }

                try
                {
                    var st = new SERVICE_STATUS();
                    if (QueryServiceStatus(svc, ref st) && st.dwCurrentState != SERVICE_STOPPED)
                    {
                        if (st.dwCurrentState != SERVICE_STOP_PENDING)
                        {
                            ControlService(svc, SERVICE_CONTROL_STOP, ref st);
                        }
                        if (!WaitForState(svc, SERVICE_STOPPED, 30000, out error))
                        {
                            error = "停止服务超时或失败：" + error;
                            return false;
                        }
                    }

                    if (!DeleteService(svc))
                    {
                        int rc = Marshal.GetLastWin32Error();
                        if (rc != 1072)   // ERROR_SERVICE_MARKED_FOR_DELETE
                        {
                            error = "删除服务失败：" + new Win32Exception(rc).Message;
                            return false;
                        }
                    }

                    LogService.DebugFile($"后台服务：已删除服务 {SvcConst.ServiceName}。");
                }
                finally
                {
                    CloseServiceHandle(svc);
                }

                // 等 SCM 真正移除（避免紧接着读 IsInstalled 仍为 true）
                for (int i = 0; i < 50; i++)
                {
                    IntPtr check = OpenServiceW(scm, SvcConst.ServiceName, SERVICE_QUERY_STATUS);
                    if (check == IntPtr.Zero) break;
                    CloseServiceHandle(check);
                    Thread.Sleep(100);
                }
                return true;
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        private static bool WaitForState(IntPtr svc, uint wanted, int timeoutMs, out string error)
        {
            error = string.Empty;
            var watch = Stopwatch.StartNew();
            while (true)
            {
                var st = new SERVICE_STATUS();
                if (!QueryServiceStatus(svc, ref st))
                {
                    error = "查询服务状态失败：" + LastErrorText();
                    return false;
                }
                if (st.dwCurrentState == wanted) return true;
                if (st.dwCurrentState == SERVICE_STOPPED && wanted != SERVICE_STOPPED && watch.ElapsedMilliseconds > 3000)
                {
                    // 启动后很快停止（多半是引擎初始化失败，启动日志里有原因）
                    error = "服务启动后立即停止（请查看 debug-security.log）";
                    return false;
                }
                if (watch.ElapsedMilliseconds >= timeoutMs)
                {
                    error = $"等待服务状态 {wanted} 超时（当前 {st.dwCurrentState}）";
                    return false;
                }
                Thread.Sleep(150);
            }
        }

        // ===== 供 ServiceRuntime 使用的 P/Invoke 转发（避免两处重复声明） =====

        internal static IntPtr RegisterHandler(string name, HandlerEx handler)
            => RegisterServiceCtrlHandlerExW(name, handler, IntPtr.Zero);

        internal static bool ReportStatus(IntPtr handle, uint state, uint accepted, uint waitHintMs, uint checkpoint)
        {
            var status = new SERVICE_STATUS
            {
                dwServiceType = SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = state,
                dwControlsAccepted = accepted,
                dwWin32ExitCode = 0,
                dwServiceSpecificExitCode = 0,
                dwCheckPoint = checkpoint,
                dwWaitHint = waitHintMs,
            };
            return SetServiceStatus(handle, ref status);
        }

        internal static bool RunDispatcher(IntPtr serviceTable) => StartServiceCtrlDispatcherW(serviceTable);

        // 状态常量开放给 ServiceRuntime
        internal const uint StateStopped = SERVICE_STOPPED;
        internal const uint StateStartPending = SERVICE_START_PENDING;
        internal const uint StateStopPending = SERVICE_STOP_PENDING;
        internal const uint StateRunning = SERVICE_RUNNING;
    }
}
