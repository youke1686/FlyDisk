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
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FlyDisk.Engine;
using FlyDisk.Localization;

namespace FlyDisk
{
    /// <summary>
    /// 「登录 Windows 后自动启动并加速」的**计划任务**管理（一条任务：<c>\FlyDisk\AutoStart</c>）。
    ///
    /// **为什么不用注册表 Run 键**：本程序是 <c>requireAdministrator</c>（整盘脱机 + 独占 PhysicalDrive 必需），
    /// Run 键在用户登录时启动需要提升权限 ⇒ 每次开机都会弹一次 UAC（或被系统静默拒绝）。
    /// 计划任务可以声明"以最高权限运行"，由系统直接以提升权限拉起，**不弹 UAC**。
    ///
    /// **只有一条任务**：登录触发（<c>LogonTrigger</c>，当前用户）+ <c>InteractiveToken</c> + 最高权限，
    /// 命令行 `FlyDisk.exe --autostart`，`MultipleInstancesPolicy = IgnoreNew`、不限运行时长。
    /// 不再有旧版的「开机保持脱机（SYSTEM）」任务——那条流程会破坏 L2 可信判据（见 docs/未启用-开机自动化/README.md）。
    ///
    /// 启动顺序由 <c>--autostart</c> 自己负责：等 Windows iSCSI 发起程序把目标盘连上并枚举出来之后，
    /// 才按配置里的盘身份（`型号|序列号`）开始自动加速；期间遇到需要人工拍板的 L2 状态一律中止并提示。
    /// </summary>
    internal static class AutoStartService
    {
        /// <summary>登录后自动启动本程序的任务名（带顶级文件夹，避免与用户自建任务混在一起）</summary>
        public const string TaskName = @"\FlyDisk\AutoStart";

        /// <summary>服务模式下的托盘界面任务名：登录后以 <c>--tray</c> 启动界面进程，只留通知区图标</summary>
        public const string TrayTaskName = @"\FlyDisk\Tray";

        /// <summary>命令行开关：登录后由计划任务传入，进入"自动启动并加速"流程（见 <see cref="Program"/>）</summary>
        public const string AutoStartSwitch = "--autostart";

        /// <summary>命令行开关：登录后由托盘任务传入，启动界面进程但只显示托盘图标（不弹主窗口）</summary>
        public const string TraySwitch = "--tray";

        /// <summary>schtasks 的单次调用超时（毫秒）：任务计划服务没响应时不要卡住界面</summary>
        private const int SchtasksTimeoutMs = 30000;

        /// <summary>Windows 计划任务 XML 的命名空间（读写共用这一处，避免两处写错导致查询落空）</summary>
        private static readonly XNamespace TaskNs =
            "http://schemas.microsoft.com/windows/2004/02/mit/task";

        /// <summary>
        /// 【设置窗口保存时】按开关**强制**创建或删除任务。
        /// 失败**不吞**：返回 false 并把可读原因交给调用方弹窗（与 <see cref="ConfigService.Save"/> 同口径）。
        /// </summary>
        public static bool Apply(bool autoStartEnabled, out string error)
            => Sync(autoStartEnabled, force: true, out error);

        /// <summary>
        /// 【每次程序启动时】校正任务状态：开关为开而任务缺失 / 指向的不是当前 exe（exe 被移动或改名）⇒ 重建；
        /// 开关为关而任务还在 ⇒ 删除。已一致时**不调用 schtasks**，所以正常启动没有额外开销。
        /// </summary>
        public static bool Ensure(bool autoStartEnabled, out string error)
            => Sync(autoStartEnabled, force: false, out error);

        private static bool Sync(bool autoStartEnabled, bool force, out string error)
        {
            error = string.Empty;
            string exePath = CurrentExePath;

            bool exists = TaskExists(TaskName);

            // 已安装后台服务（FlyDiskSvc）⇒ 开机加速由服务接管（登录前就跑完），不再需要登录自动加速任务；
            // 之前留下的登录任务要删掉，避免服务与任务同时拉起两套引擎。
            // 但服务运行在 Session 0，无法显示托盘图标 ⇒ 另建一条登录任务 \FlyDisk\Tray（--tray），
            // 只拉起界面进程缩到托盘（不碰引擎），让通知区图标随登录自动出现。
            if (FlyDisk.Service.ServiceManager.IsInstalled())
            {
                if (exists && !DeleteTask(TaskName, out error)) return false;

                bool trayExists = TaskExists(TrayTaskName);
                XDocument trayExpected = BuildTrayTaskXml(exePath);
                if (!force && trayExists &&
                    TaskDefinitionMatches(TrayTaskName, trayExpected, out _)) return true;
                return CreateTask(TrayTaskName, trayExpected, out error);
            }

            // 服务未安装 ⇒ 不再需要托盘自启任务（登录加速由下面的 AutoStart 任务负责）
            if (TaskExists(TrayTaskName) && !DeleteTask(TrayTaskName, out error)) return false;

            if (!autoStartEnabled)
            {
                if (!exists) return true;   // 本就不该有，且没有：无需动
                return DeleteTask(TaskName, out error);
            }

            if (!force && exists &&
                TaskDefinitionMatches(TaskName, BuildStartupTaskXml(exePath), out _)) return true;
            return CreateTask(TaskName, BuildStartupTaskXml(exePath), out error);
        }

        /// <summary>当前 exe 的完整路径（计划任务里写的必须是它）</summary>
        private static string CurrentExePath
        {
            get
            {
                // ProcessPath 比 Assembly.Location 可靠：单文件发布（PublishSingleFile）下后者是空串
                string? path = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(path)) return path;
                return Path.Combine(AppContext.BaseDirectory, "FlyDisk.exe");
            }
        }

        /// <summary>
        /// 登录任务：<c>InteractiveToken</c> + 当前用户 + 最高权限 ⇒ 登录即起、界面正常显示、不弹 UAC。
        /// 这里不写 <c>UserId</c> 的 SID 而是写"域\用户名"，因为任务要跑在**用户自己的会话**里。
        /// 命令行带 <see cref="AutoStartSwitch"/>：启动后按配置自动等盘并加速（不弹任何模态框）。
        /// </summary>
        private static XDocument BuildStartupTaskXml(string exePath) => BuildLogonTaskXml(
            exePath, AutoStartSwitch, "FlyDisk：登录后自动启动并加速选定的磁盘（最高权限，无 UAC 提示）");

        /// <summary>
        /// 服务模式下的托盘界面任务：与登录加速任务同一套身份/触发器，只是参数换成 <c>--tray</c>，
        /// 启动后只留托盘图标、不弹主窗口（界面处于服务客户端模式，不碰本地引擎）。
        /// </summary>
        private static XDocument BuildTrayTaskXml(string exePath) => BuildLogonTaskXml(
            exePath, TraySwitch, "FlyDisk：登录后在通知区显示托盘图标（最高权限，无 UAC 提示）");

        private static XDocument BuildLogonTaskXml(string exePath, string arguments, string description) => new(
            new XDeclaration("1.0", "utf-16", null),
            new XElement(TaskNs + "Task",
                new XAttribute("version", "1.2"),
                new XElement(TaskNs + "RegistrationInfo",
                    new XElement(TaskNs + "Author", "FlyDisk"),
                    new XElement(TaskNs + "Description", description)),
                new XElement(TaskNs + "Triggers",
                    new XElement(TaskNs + "LogonTrigger",
                        new XElement(TaskNs + "Enabled", "true"),
                        new XElement(TaskNs + "UserId", CurrentUserName))),
                new XElement(TaskNs + "Principals",
                    new XElement(TaskNs + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(TaskNs + "UserId", CurrentUserName),
                        new XElement(TaskNs + "LogonType", "InteractiveToken"),
                        new XElement(TaskNs + "RunLevel", "HighestAvailable"))),
                BuildCommonSettings(),
                new XElement(TaskNs + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(TaskNs + "Exec",
                        new XElement(TaskNs + "Command", exePath),
                        new XElement(TaskNs + "Arguments", arguments),
                        new XElement(TaskNs + "WorkingDirectory", Path.GetDirectoryName(exePath) ?? string.Empty)))));

        /// <summary>任务的 Settings 段：多实例忽略、不限运行时长、电池与空闲都不拦</summary>
        private static XElement BuildCommonSettings() => new(TaskNs + "Settings",
            new XElement(TaskNs + "MultipleInstancesPolicy", "IgnoreNew"),
            new XElement(TaskNs + "DisallowStartIfOnBatteries", "false"),
            new XElement(TaskNs + "StopIfGoingOnBatteries", "false"),
            new XElement(TaskNs + "AllowHardTerminate", "true"),
            new XElement(TaskNs + "StartWhenAvailable", "true"),
            new XElement(TaskNs + "RunOnlyIfNetworkAvailable", "false"),
            new XElement(TaskNs + "IdleSettings",
                new XElement(TaskNs + "StopOnIdleEnd", "false"),
                new XElement(TaskNs + "RestartOnIdle", "false")),
            new XElement(TaskNs + "AllowStartOnDemand", "true"),
            new XElement(TaskNs + "Enabled", "true"),
            new XElement(TaskNs + "Hidden", "false"),
            new XElement(TaskNs + "RunOnlyIfIdle", "false"),
            new XElement(TaskNs + "WakeToRun", "false"),
            new XElement(TaskNs + "ExecutionTimeLimit", "PT0S"),
            // 优先级 4 = 正常（默认 7 是低于正常）：登录后启动项扎堆时别被 CPU 调度挤到后面
            new XElement(TaskNs + "Priority", "4"));

        /// <summary>当前用户名（`域\用户`）；取不到时用 <c>Environment.UserName</c>（任务计划也接受纯用户名）</summary>
        private static string CurrentUserName
        {
            get
            {
                string domain = Environment.UserDomainName;
                string user = Environment.UserName;
                return string.IsNullOrEmpty(domain) ? user : domain + "\\" + user;
            }
        }

        private static bool TaskExists(string taskName)
        {
            int rc = RunSchtasks(new[] { "/Query", "/TN", taskName }, out _, out _);
            return rc == 0;
        }

        /// <summary>
        /// 已存在的任务定义是否与"我们期望的定义"一致（启动期幂等校正的判据）。
        ///
        /// 判据不是"任务里有没有当前 exe 路径"这种文本子串匹配，而是**投影比较**：
        /// 只取真正影响行为的字段（动作 / 身份 / 触发器关键项 / 关键 Settings），
        /// 与同一生成函数产出的期望定义逐项比对；这样"用户手工改了触发器或参数"也能被发现。
        ///
        /// 读侧走**原始字节**（<see cref="XDocument.Load(Stream)"/>）：`schtasks /Query /XML` 的输出编码
        /// 由 XML 声明决定，先解码成 string 会在中文路径上烂掉。
        /// 任何解析失败都判**不一致**（保守方向：重建）。
        /// </summary>
        private static bool TaskDefinitionMatches(string taskName, XDocument expected, out string reason)
        {
            reason = string.Empty;

            int rc = RunSchtasks(new[] { "/Query", "/TN", taskName, "/XML" }, out byte[] bytes, out _);
            if (rc != 0)
            {
                reason = $"查询任务失败（rc={rc}）";
                return false;
            }

            XDocument actual;
            try
            {
                using var stream = new MemoryStream(bytes);
                actual = XDocument.Load(stream);
            }
            catch (Exception ex)
            {
                // 解析失败 ⇒ 无法确认一致 ⇒ 重建（保守方向）
                reason = $"任务 XML 解析失败：{ex.Message}";
                return false;
            }

            string actualText = ProjectTaskDefinition(actual);
            string expectedText = ProjectTaskDefinition(expected);
            if (string.Equals(actualText, expectedText, StringComparison.Ordinal)) return true;

            reason = "任务定义与期望不一致";
            return false;
        }

        /// <summary>
        /// 把任务定义投影成一段**规范化文本**（只含我们真正在意、且 Windows 会原样保留的字段）。
        ///
        /// **故意不投影**：RegistrationInfo（Windows 会补 Date/URI/SecurityDescriptor 等）、
        /// 其余 Settings 子项、属性顺序与空白 —— 这些一比就永远不相等，等于每次启动都重建。
        /// </summary>
        private static string ProjectTaskDefinition(XDocument doc)
        {
            XElement root = doc.Root ?? new XElement(TaskNs + "Task");
            XElement? exec = root.Element(TaskNs + "Actions")?.Elements(TaskNs + "Exec").FirstOrDefault();
            XElement? principal = root.Element(TaskNs + "Principals")?.Elements(TaskNs + "Principal")
                .FirstOrDefault(p => string.Equals((string?)p.Attribute("id"), "Author", StringComparison.OrdinalIgnoreCase));
            XElement? settings = root.Element(TaskNs + "Settings");
            XElement? trigger = root.Element(TaskNs + "Triggers")?.Element(TaskNs + "LogonTrigger");

            var lines = new List<string>
            {
                "command=" + Value(exec?.Element(TaskNs + "Command")),
                "arguments=" + Value(exec?.Element(TaskNs + "Arguments")),
                "workingDirectory=" + Value(exec?.Element(TaskNs + "WorkingDirectory")),
                "principal.userId=" + NormalizeUser(Value(principal?.Element(TaskNs + "UserId"))),
                "principal.logonType=" + Value(principal?.Element(TaskNs + "LogonType")),
                "principal.runLevel=" + Value(principal?.Element(TaskNs + "RunLevel")),
                "trigger=" + (trigger == null ? "(missing)" : "logon"),
                "settings.multipleInstancesPolicy=" + Value(settings?.Element(TaskNs + "MultipleInstancesPolicy")),
                "settings.executionTimeLimit=" + Value(settings?.Element(TaskNs + "ExecutionTimeLimit")),
                "settings.priority=" + Value(settings?.Element(TaskNs + "Priority")),
            };

            if (trigger != null)
            {
                lines.Add("trigger.enabled=" + Value(trigger.Element(TaskNs + "Enabled"), "true"));
                lines.Add("trigger.userId=" + NormalizeUser(Value(trigger.Element(TaskNs + "UserId"))));
            }

            return string.Join("\n", lines);
        }

        /// <summary>取元素的文本（缺失时用 <paramref name="missing"/>），统一 Trim</summary>
        private static string Value(XElement? element, string missing = "")
            => element == null ? missing : (element.Value ?? string.Empty).Trim();

        /// <summary>
        /// 用户标识归一：Windows 回读时可能把"域\用户"规范化成 SID，两者都翻译成 SID 再比。
        /// 翻译失败（域不可达 / 格式特殊）就退回原样比较，绝不让判据抛出去。
        /// </summary>
        private static string NormalizeUser(string raw)
        {
            raw = (raw ?? string.Empty).Trim();
            if (raw.Length == 0) return string.Empty;

            try
            {
                SecurityIdentifier sid = raw.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
                    ? new SecurityIdentifier(raw)
                    : (SecurityIdentifier)new NTAccount(raw).Translate(typeof(SecurityIdentifier));
                return sid.Value;
            }
            catch
            {
                return raw;
            }
        }

        private static bool CreateTask(string taskName, XDocument definition, out string error)
        {
            error = string.Empty;

            try
            {
                // **写在当前用户的临时目录**，而不是 %ProgramData%：
                // 提升权限的进程"从共享可写目录读一个文件来执行"是安全上公认的敏感模式
                //（ProgramData 配置劫持 / TOCTOU）；用户临时目录对其他账户不可写。
                string directory = Path.Combine(Path.GetTempPath(), "FlyDisk");
                Directory.CreateDirectory(directory);
                string file = Path.Combine(directory, taskName.TrimStart('\\').Replace('\\', '_') + ".xml");

                try
                {
                    // 声明的 encoding 与落盘编码都来自 XmlWriter（UTF-16 + BOM），二者自动一致
                    var writerSettings = new XmlWriterSettings { Encoding = Encoding.Unicode, Indent = true };
                    using (var writer = XmlWriter.Create(file, writerSettings)) definition.Save(writer);

                    int rc = RunSchtasks(new[] { "/Create", "/TN", taskName, "/XML", file, "/F" },
                        out _, out string stderr);
                    if (rc == 0) return true;

                    error = Locale.T("autostart.task.createFailed", taskName, rc, stderr.Trim());
                    LogService.DebugFile($"计划任务创建失败：{taskName} rc={rc} {stderr.Trim()}");
                    return false;
                }
                finally
                {
                    // schtasks 已经读完这个文件了；用完即删，别留临时垃圾
                    try { File.Delete(file); } catch { /* 删不掉无害 */ }
                }
            }
            catch (Exception ex)
            {
                error = Locale.T("autostart.task.createFailed", taskName, -1, ex.Message);
                LogService.DebugFile($"计划任务创建异常：{taskName} {ex.Message}");
                return false;
            }
        }

        private static bool DeleteTask(string taskName, out string error)
        {
            error = string.Empty;
            int rc = RunSchtasks(new[] { "/Delete", "/TN", taskName, "/F" }, out _, out string stderr);
            if (rc == 0 || !TaskExists(taskName)) return true;   // 已经没了也算成功（幂等）

            error = Locale.T("autostart.task.deleteFailed", taskName, rc, stderr.Trim());
            LogService.DebugFile($"计划任务删除失败：{taskName} rc={rc} {stderr.Trim()}");
            return false;
        }

        /// <summary>
        /// 调一次 schtasks.exe，返回退出码（启动失败/超时返回 -1）。输出走重定向，不弹黑窗。
        ///
        /// **stdout 收原始字节、stderr 收文本，两者并发读**：
        /// · 收字节是为了让 <c>/Query /XML</c> 的内容交给 XML 解析器按声明判编码
        ///   （先解码成 string 会在中文路径上烂掉）；
        /// · 并发读是为了消除"先读完 stdout 再读 stderr"的管道缓冲区互等；
        /// · 只有并发读之后，<see cref="Process.WaitForExit(int)"/> 的超时才真正生效。
        /// </summary>
        private static int RunSchtasks(IReadOnlyList<string> arguments, out byte[] stdout, out string stderr)
        {
            stdout = Array.Empty<byte>();
            stderr = string.Empty;
            try
            {
                var startInfo = new ProcessStartInfo("schtasks.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

                using Process? process = Process.Start(startInfo);
                if (process == null) return -1;

                Task<byte[]> stdoutTask = Task.Run(async () =>
                {
                    using var buffer = new MemoryStream();
                    await process.StandardOutput.BaseStream.CopyToAsync(buffer).ConfigureAwait(false);
                    return buffer.ToArray();
                });
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(SchtasksTimeoutMs))
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* 杀不掉只能作罢 */ }
                    try { process.WaitForExit(2000); } catch { /* 忽略 */ }
                    // 给两个读取任务一个短暂收尾：Kill 之后管道会关闭，它们通常会自然结束
                    try { Task.WaitAll(new Task[] { stdoutTask, stderrTask }, 2000); } catch { /* 读取失败/超时都丢弃 */ }
                    LogService.DebugFile($"schtasks 超时（{SchtasksTimeoutMs} ms）：{string.Join(' ', arguments)}");
                    return -1;
                }

                stdout = stdoutTask.GetAwaiter().GetResult();
                stderr = stderrTask.GetAwaiter().GetResult();
                return process.ExitCode;
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"schtasks 调用失败：{string.Join(' ', arguments)} ⇒ {ex.Message}");
                return -1;
            }
        }
    }
}
