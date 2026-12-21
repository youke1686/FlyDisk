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
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FlyDisk.Engine;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Service
{
    /// <summary>后台服务的常量：服务名、命令行开关、命名管道名</summary>
    internal static class SvcConst
    {
        public const string ServiceName = "FlyDiskSvc";
        public const string DisplayName = "FlyDisk 后台加速服务";
        public const string Description = "开机即启动 FlyDisk 加速引擎，在用户登录前完成磁盘加速并挂出克隆盘；界面通过本地命名管道连接控制。";

        public const string PipeName = "FlyDiskService.v1";

        public const string ServiceArg = "--service";
        public const string InstallArg = "--install-service";
        public const string UninstallArg = "--uninstall-service";

        /// <summary>服务端日志环形缓冲容量（条）</summary>
        public const int LogRingCapacity = 2000;
    }

    internal sealed class SvcRequest
    {
        public string Cmd { get; set; } = string.Empty;
        public List<string>? Identities { get; set; }
        public long After { get; set; }

        /// <summary>
        /// 界面进程已完成交互式 L2 预检（容量缩放确认 / 校验 / 清空等）：服务端跳过无交互预检，
        /// 直接按预检结果起引擎（避免“界面确认过、服务端又以无交互模式重新判一遍而中止”）。
        /// </summary>
        public bool SkipL2Preflight { get; set; }

        /// <summary>
        /// 与 <see cref="Identities"/> 一一对应：界面预检里用户为某块盘选择了「无视风险启动」时为 true，
        /// 服务端原样透传给引擎（仅在 <see cref="SkipL2Preflight"/> 为 true 时使用）。
        /// </summary>
        public List<bool>? AllowOnlineLedger { get; set; }
    }

    internal sealed class SvcResponse
    {
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public bool Accepted { get; set; }
        public SvcStatus? Status { get; set; }
        public long Next { get; set; }
        public List<SvcLogLine>? Lines { get; set; }

        /// <summary>检查器数据（cmd=inspect 时返回）：服务端当前每个会话的完整 CacheStats 快照</summary>
        public List<SvcInspectTarget>? Targets { get; set; }
    }

    /// <summary>检查器一路数据源的线上形态（见 Inspector.InspectorTarget）</summary>
    internal sealed class SvcInspectTarget
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public FlyDisk.Models.CacheStats? Stats { get; set; }
    }

    internal sealed class SvcLogLine
    {
        public long Seq { get; set; }
        public string Time { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>服务状态快照（服务端生成，客户端只读渲染）</summary>
    internal sealed class SvcStatus
    {
        /// <summary>仅客户端使用：本次轮询是否成功连上服务</summary>
        [JsonIgnore] public bool ServiceAvailable { get; set; }

        public bool Running { get; set; }
        public bool Busy { get; set; }
        public bool Starting { get; set; }
        public bool Stopping { get; set; }
        public bool Waiting { get; set; }
        public string WaitingMissing { get; set; } = string.Empty;
        public int SessionCount { get; set; }
        public int RunningCount { get; set; }
        public string LastError { get; set; } = string.Empty;
        public List<SvcSessionInfo> Sessions { get; set; } = new();
    }

    internal sealed class SvcSessionInfo
    {
        public string DiskIdentity { get; set; } = string.Empty;
        public int DiskNumber { get; set; }
        public string DiskText { get; set; } = string.Empty;
        public string Iqn { get; set; } = string.Empty;
        public string Endpoint { get; set; } = string.Empty;
        public string Ledger { get; set; } = string.Empty;
        public SvcStats? Stats { get; set; }
    }

    /// <summary>界面状态栏需要的少量快照字段（不把整个 CacheStats 搬过管道）</summary>
    internal sealed class SvcStats
    {
        public bool IsRunning { get; set; }
        public int ActiveConnections { get; set; }
        public string ListenEndpoint { get; set; } = string.Empty;
        public bool SsdCacheEnabled { get; set; }
        public long SsdUsedSlots { get; set; }
        public long SsdTotalSlots { get; set; }
    }

    internal static class SvcJson
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    /// <summary>命名管道服务端（仅 SYSTEM / Administrators 可连；并校验对端是本机进程）</summary>
    internal static class ServiceIpcServer
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

        private static PipeSecurity CreatePipeSecurity()
        {
            var security = new PipeSecurity();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));
            return security;
        }

        /// <summary>
        /// 启动监听循环。每个连接一问一答（一行 JSON 请求 → 一行 JSON 响应）。
        /// <paramref name="handler"/> 可能运行在线程池线程上（内部自行切到引擎线程）。
        /// </summary>
        public static void StartLoop(Func<SvcRequest, SvcResponse> handler, CancellationToken token)
        {
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    NamedPipeServerStream? pipe = null;
                    try
                    {
                        pipe = NamedPipeServerStreamAcl.Create(
                            SvcConst.PipeName, PipeDirection.InOut,
                            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                            PipeOptions.WriteThrough, 0, 0, CreatePipeSecurity());
                        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                        NamedPipeServerStream connected = pipe;
                        pipe = null;
                        _ = Task.Run(() => HandleOne(connected, handler, token));
                    }
                    catch (OperationCanceledException)
                    {
                        pipe?.Dispose();
                        break;
                    }
                    catch (Exception ex)
                    {
                        pipe?.Dispose();
                        LogService.DebugFile($"后台服务 IPC：监听异常（稍后重试）：{ex.Message}");
                        try { await Task.Delay(1000, token).ConfigureAwait(false); } catch { break; }
                    }
                }
            });
        }

        private static void HandleOne(NamedPipeServerStream pipe,
            Func<SvcRequest, SvcResponse> handler, CancellationToken token)
        {
            using (pipe)
            {
                try
                {
                    // 只接受本机进程（远端 SMB 管道拿不到本地 PID）
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientPid) || clientPid == 0)
                    {
                        LogService.DebugFile("后台服务 IPC：拒绝非本机或无法识别的客户端。");
                        return;
                    }

                    using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                    using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

                    string? line = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(line)) return;

                    SvcRequest? req;
                    SvcResponse resp;
                    try
                    {
                        req = JsonSerializer.Deserialize<SvcRequest>(line, SvcJson.Options);
                    }
                    catch (Exception ex)
                    {
                        resp = new SvcResponse { Ok = false, Error = "bad request: " + ex.Message };
                        writer.WriteLine(JsonSerializer.Serialize(resp, SvcJson.Options));
                        return;
                    }

                    if (req == null)
                    {
                        resp = new SvcResponse { Ok = false, Error = "empty request" };
                    }
                    else
                    {
                        try
                        {
                            resp = handler(req);
                        }
                        catch (Exception ex)
                        {
                            resp = new SvcResponse { Ok = false, Error = ex.Message };
                        }
                    }

                    writer.WriteLine(JsonSerializer.Serialize(resp, SvcJson.Options));
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                    {
                        LogService.DebugFile($"后台服务 IPC：连接处理异常：{ex.Message}");
                    }
                }
            }
        }
    }

    /// <summary>界面 / 命令行一侧的命名管道客户端</summary>
    internal static class ServiceIpcClient
    {
        public static SvcResponse? Send(SvcRequest request, int timeoutMs = 4000)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", SvcConst.PipeName, PipeDirection.InOut, PipeOptions.None);
                pipe.Connect(timeoutMs);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);

                writer.WriteLine(JsonSerializer.Serialize(request, SvcJson.Options));
                string? line = reader.ReadLine();
                if (string.IsNullOrEmpty(line)) return null;
                return JsonSerializer.Deserialize<SvcResponse>(line, SvcJson.Options);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>服务已安装且管道可连通（ping 成功）</summary>
        public static bool IsServiceAvailable()
        {
            if (!ServiceManager.IsInstalled()) return false;
            SvcResponse? resp = Send(new SvcRequest { Cmd = "ping" }, 600);
            return resp != null && resp.Ok;
        }
    }
}
