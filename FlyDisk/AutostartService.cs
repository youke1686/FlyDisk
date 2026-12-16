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
// 新增（2026-12-09，施工计划第 4 批）：开机自启（需求 6）。

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using FlyDisk.Engine;

namespace FlyDisk
{
    /// <summary>
    /// 开机自启（需求 6）：用**任务计划程序**建一个"登录时启动、最高权限"的任务。
    ///
    /// 为什么不用注册表 Run 项：本程序清单是 requireAdministrator，注册表自启每次登录都会弹 UAC；
    /// 任务计划带 <c>/RL HIGHEST</c> 才是"登录后静默以管理员身份拉起"，用户不会被拦。
    ///
    /// **只做"启动程序"**，不做"开机自动加速"：后者会碰盘与 L2 账本的可信判据（见 TODO），另立项。
    ///
    /// 实现上直接调系统自带的 <c>schtasks.exe</c>（不引第三方任务计划库，离线构建也能过）：
    /// 创建/删除/查询三条命令；失败把 schtasks 的输出原样带回给界面。
    /// </summary>
    public static class AutostartService
    {
        /// <summary>计划任务名（固定；重复开启就是覆盖，不会越建越多）</summary>
        public const string TaskName = "FlyDisk";

        /// <summary>等待 schtasks 返回的上限：它一般几十毫秒就回来，卡住多半是计划服务异常</summary>
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        /// <summary>当前是否已开启（任务存在且可查询）</summary>
        public static bool IsEnabled()
        {
            try
            {
                return RunSchtasks("/Query /TN \"" + TaskName + "\"", out _) == 0;
            }
            catch (Exception ex)
            {
                LogService.DebugFile("自启状态查询失败（按未开启处理）：" + ex.Message);
                return false;
            }
        }

        /// <summary>开启自启；成功 true，失败 false 且 <paramref name="error"/> 带回 schtasks 的输出</summary>
        public static bool TryEnable(out string error)
        {
            string executable = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(executable))
            {
                error = "无法定位当前程序路径。";
                return false;
            }

            // 走 **XML** 而不是 /TR：程序路径里的空格/引号用命令行拼极容易拼错，
            // 而 XML 里 <Command> 只是文本（转义后写），登录触发与"最高权限"也都在 XML 里声明清楚。
            string xmlPath = Path.Combine(Path.GetTempPath(), "FlyDisk-autostart-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(xmlPath, BuildTaskXml(executable), Encoding.Unicode);
                int code = RunSchtasks("/Create /F /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\"",
                    out string output);
                if (code == 0)
                {
                    LogService.DebugFile("自启：已创建登录自启任务 " + TaskName);
                    error = string.Empty;
                    return true;
                }

                LogService.DebugFile("自启：创建任务失败（" + code + "）：" + output.Trim());
                error = output.Trim();
                return false;
            }
            catch (Exception ex)
            {
                LogService.DebugFile("自启：创建任务异常：" + ex.Message);
                error = ex.Message;
                return false;
            }
            finally
            {
                try { File.Delete(xmlPath); } catch (Exception) { /* 临时文件删不掉无妨 */ }
            }
        }

        /// <summary>
        /// 生成任务计划 XML：登录触发 + 管理员组 + 最高权限（用户登录即静默提权，不弹 UAC）。
        /// 说明：只启动程序本体，不附带任何"自动加速"参数（见类注释）。
        /// </summary>
        private static string BuildTaskXml(string executable)
        {
            string command = System.Security.SecurityElement.Escape(executable) ?? executable;
            return
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Environment.NewLine +
                "<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" + Environment.NewLine +
                "  <RegistrationInfo>" + Environment.NewLine +
                "    <Description>FlyDisk 开机自启：登录时以最高权限启动（不弹 UAC）</Description>" + Environment.NewLine +
                "  </RegistrationInfo>" + Environment.NewLine +
                "  <Triggers>" + Environment.NewLine +
                "    <LogonTrigger>" + Environment.NewLine +
                "      <Enabled>true</Enabled>" + Environment.NewLine +
                "    </LogonTrigger>" + Environment.NewLine +
                "  </Triggers>" + Environment.NewLine +
                "  <Principals>" + Environment.NewLine +
                "    <Principal id=\"Author\">" + Environment.NewLine +
                "      <GroupId>S-1-5-32-544</GroupId>" + Environment.NewLine +
                "      <RunLevel>HighestAvailable</RunLevel>" + Environment.NewLine +
                "    </Principal>" + Environment.NewLine +
                "  </Principals>" + Environment.NewLine +
                "  <Settings>" + Environment.NewLine +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" + Environment.NewLine +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" + Environment.NewLine +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" + Environment.NewLine +
                "    <AllowHardTerminate>false</AllowHardTerminate>" + Environment.NewLine +
                "    <StartWhenAvailable>true</StartWhenAvailable>" + Environment.NewLine +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>" + Environment.NewLine +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>" + Environment.NewLine +
                "    <Enabled>true</Enabled>" + Environment.NewLine +
                "    <Hidden>false</Hidden>" + Environment.NewLine +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>" + Environment.NewLine +
                "    <WakeToRun>false</WakeToRun>" + Environment.NewLine +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>" + Environment.NewLine +
                "    <Priority>7</Priority>" + Environment.NewLine +
                "  </Settings>" + Environment.NewLine +
                "  <Actions Context=\"Author\">" + Environment.NewLine +
                "    <Exec>" + Environment.NewLine +
                "      <Command>" + command + "</Command>" + Environment.NewLine +
                "    </Exec>" + Environment.NewLine +
                "  </Actions>" + Environment.NewLine +
                "</Task>" + Environment.NewLine;
        }

        /// <summary>关闭自启（删除任务）；任务本来就不存在也算成功</summary>
        public static bool TryDisable(out string error)
        {
            int code = RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out string output);
            if (code == 0) { error = string.Empty; return true; }

            // 任务不存在时 schtasks 返回 1 且提示 "cannot find"；按"本来就是关的"处理
            if (output.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("找不到", StringComparison.Ordinal))
            {
                error = string.Empty;
                return true;
            }

            error = output;
            return false;
        }

        /// <summary>执行一条 schtasks 命令，返回退出码；stdout+stderr 合并成 <paramref name="output"/></summary>
        private static int RunSchtasks(string arguments, out string output)
        {
            var info = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using Process process = Process.Start(info) ?? throw new InvalidOperationException("无法启动 schtasks.exe");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit((int)Timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                output = "schtasks 超时未返回。";
                return -1;
            }

            output = stdout + stderr;
            return process.ExitCode;
        }
    }
}
