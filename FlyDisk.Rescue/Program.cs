// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;

namespace FlyDisk.Rescue
{
    internal static class Program
    {
        private const string Version = "0.9.0-beta";

        private static int Main(string[] args)
        {
            try
            {
                return Run(args);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                RescueLog.Write($"未处理异常：{ex}");
                return 1;
            }
        }

        private static int Run(string[] args)
        {
            if (args.Length == 0) return Interactive();

            if (HasFlag(args, "--help") || HasFlag(args, "-h") || HasFlag(args, "/?"))
            {
                PrintHelp();
                return 0;
            }
            if (HasFlag(args, "--self-test")) return SelfTest();
            if (HasFlag(args, "--show-commands")) return CmdShowCommands(GetValue(args, "--show-commands"));

            if (!IsAdmin())
            {
                Console.Error.WriteLine("需要管理员权限：请以管理员身份运行 FlyDisk.Rescue.exe（磁盘 IOCTL 与 chkdsk 都需要提升权限）。");
                return 2;
            }

            if (HasFlag(args, "--status")) return ShowStatus();
            if (HasFlag(args, "--cleanup")) return CmdCleanup(HasFlag(args, "--yes"));
            if (HasFlag(args, "--restore")) return CmdRestore(HasFlag(args, "--yes"));
            if (HasFlag(args, "--online")) return CmdOnline(GetValue(args, "--online"), HasFlag(args, "--yes"));
            if (HasFlag(args, "--check")) return CmdCheck(GetValue(args, "--check"));
            if (HasFlag(args, "--repair")) return CmdRepair(GetValue(args, "--repair"), HasFlag(args, "--deep"), HasFlag(args, "--yes"));

            Console.Error.WriteLine("未知参数。使用 --help 查看用法。");
            return 2;
        }

        private static void PrintHelp()
        {
            Console.WriteLine($"FlyDisk Rescue {Version} —— FlyDisk 独立救援工具（不依赖主程序 UI/引擎）");
            Console.WriteLine();
            Console.WriteLine("用法：");
            Console.WriteLine("  FlyDisk.Rescue.exe                         交互式菜单（双击默认）");
            Console.WriteLine("  FlyDisk.Rescue.exe --status                只读状态：进程/磁盘/联机状态/iSCSI/日志/L2");
            Console.WriteLine("  FlyDisk.Rescue.exe --restore [--yes]       清理 FlyDisk iSCSI 残留并联机历史目标盘");
            Console.WriteLine("  FlyDisk.Rescue.exe --cleanup [--yes]       仅清理 FlyDisk iSCSI 残留会话/门户");
            Console.WriteLine("  FlyDisk.Rescue.exe --online <磁盘号> [--yes] 联机指定磁盘（持久联机）");
            Console.WriteLine("  FlyDisk.Rescue.exe --show-commands <盘符>  显示可复制的检查/修复命令");
            Console.WriteLine("  FlyDisk.Rescue.exe --check <盘符>          fsutil 脏标志 + chkdsk /scan（只读检查）");
            Console.WriteLine("  FlyDisk.Rescue.exe --repair <盘符> [--deep] [--yes]  运行 chkdsk /f（--deep 用 /r）");
            Console.WriteLine("  FlyDisk.Rescue.exe --self-test             非管理员也可运行的内部自检");
            Console.WriteLine();
            Console.WriteLine("安全约束：");
            Console.WriteLine("  * --status 只读；任何修改操作在 FlyDisk.exe 运行期间都会被拒绝；");
            Console.WriteLine("  * 不修改 wb.journal / cache.dat / index.bin / config.json / state.json；");
            Console.WriteLine("  * 只清理 FlyDisk 配置 IQN 对应的 iSCSI 会话与门户，不碰其它 iSCSI 目标；");
            Console.WriteLine("  * chkdsk /f 与 /r 必须显式确认，拒绝对系统盘运行；建议先 --check。");
            Console.WriteLine();
            Console.WriteLine($"日志：{RescueSettings.RescueLogPath}");
        }

        private static int SelfTest()
        {
            int checks = 0;
            void Check(bool condition, string name)
            {
                if (!condition) throw new Exception($"self-test 失败：{name}");
                checks++;
            }

            string iqn = RescueSettings.DefaultTargetIqn;
            Check(IscsiRescue.IsKnownTargetName(iqn, iqn), "IQN base match");
            Check(IscsiRescue.IsKnownTargetName(iqn + "-2", iqn), "IQN -2 match");
            Check(IscsiRescue.IsKnownTargetName(iqn + "-3", iqn), "IQN -3 match");
            Check(!IscsiRescue.IsKnownTargetName(iqn + "-1", iqn), "IQN -1 not multi-disk suffix");
            Check(!IscsiRescue.IsKnownTargetName(iqn + "-x", iqn), "IQN invalid suffix");
            Check(!IscsiRescue.IsKnownTargetName("iqn.other:disk", iqn), "IQN other target");

            Check(RescueSettings.NormalizeVolumeRoot("E:") == "E:\\", "normalize E:");
            Check(RescueSettings.NormalizeVolumeRoot("e:\\") == "E:\\", "normalize e:\\");
            Check(RescueSettings.NormalizeVolumeRoot("E") == "E:\\", "normalize E");
            Check(RescueSettings.NormalizeVolumeRoot("bad") == string.Empty, "normalize invalid");
            Check(RescueSettings.StripLeadingComments("// a\n# b\n{\"x\":1}") == "{\"x\":1}", "strip comments");

            Check(NormalizeDriveLetter("D", out string d1) && d1 == "D:", "drive D");
            Check(NormalizeDriveLetter("d:\\", out string d2) && d2 == "D:", "drive d:\\");
            Check(!NormalizeDriveLetter("DD", out _), "invalid drive DD");
            Check(!NormalizeDriveLetter("", out _), "empty drive");

            var settings = new RescueSettings();
            var warnings = new List<string>();
            RescueSettings.ParseConfigJson(
                "{\"TargetIqn\":\"iqn.test:disk\",\"ListenPort\":3261,\"L2Disks\":[{\"DiskIdentity\":\"Model|SN1\",\"CacheVolume\":\"E:\"}],\"DiskModes\":[{\"DiskIdentity\":\"Model|SN2\"}]}",
                settings, warnings);
            Check(settings.TargetIqn == "iqn.test:disk", "config TargetIqn");
            Check(settings.ListenPort == 3261, "config ListenPort");
            Check(settings.KnownIdentities.Contains("Model|SN1"), "config L2 identity");
            Check(settings.KnownIdentities.Contains("Model|SN2"), "config mode identity");
            Check(settings.CacheVolumes.Contains("E:\\"), "config cache volume");
            Check(warnings.Count == 0, "config parse warnings");

            RescueSettings.ParseStateJson(
                "// comment\n# comment 2\n{\"PhysicalDiskIdentity\":\"Model|SN3\",\"LastAcceleratedDiskIdentities\":[\"Model|SN1\",\"Model|SN4\"],\"L2DiskSnapshots\":[{\"DiskIdentity\":\"Model|SN5\",\"CacheVolume\":\"F:\"}]}",
                settings, warnings);
            Check(settings.KnownIdentities.Contains("Model|SN3"), "state physical identity");
            Check(settings.KnownIdentities.Contains("Model|SN4"), "state last accelerated");
            Check(settings.KnownIdentities.Contains("Model|SN5"), "state snapshot identity");
            Check(settings.CacheVolumes.Contains("F:\\"), "state cache volume");
            Check(warnings.Count == 0, "state parse warnings");

            Console.WriteLine($"self-test passed ({checks} checks)");
            return 0;
        }

        #region 交互菜单

        private static int Interactive()
        {
            Console.WriteLine($"FlyDisk Rescue {Version}");
            if (!IsAdmin())
            {
                Console.Error.WriteLine("需要管理员权限：请右键 FlyDisk.Rescue.exe ->「以管理员身份运行」。");
                return 2;
            }

            while (true)
            {
                Console.WriteLine();
                Console.WriteLine("=== FlyDisk 救援工具 ===");
                Console.WriteLine("  1. 查看状态（只读）");
                Console.WriteLine("  2. 一键恢复（清理 FlyDisk iSCSI 残留 -> 联机上次加速的盘）");
                Console.WriteLine("  3. 联机指定磁盘");
                Console.WriteLine("  4. 仅清理 FlyDisk iSCSI 残留");
                Console.WriteLine("  5. 查看可复制的 chkdsk / 检查命令");
                Console.WriteLine("  6. 运行 chkdsk /scan（只读检查）");
                Console.WriteLine("  7. 运行 chkdsk /f（修复，需确认）");
                Console.WriteLine("  8. 运行 chkdsk /r（高级：含坏道扫描，极慢）");
                Console.WriteLine("  0. 退出");
                Console.Write("请选择：");
                string? choice = Console.ReadLine();
                if (choice == null) return 0;
                string value = choice.Trim();
                if (value == "0") return 0;

                try
                {
                    switch (value)
                    {
                        case "1":
                            ShowStatus();
                            break;
                        case "2":
                            CmdRestore(false);
                            break;
                        case "3":
                            PrintDiskList(RescueDiskAccess.Enumerate());
                            Console.Write("输入要联机的磁盘号：");
                            string? disk = Console.ReadLine();
                            CmdOnline(disk, false);
                            break;
                        case "4":
                            CmdCleanup(false);
                            break;
                        case "5":
                            Console.Write("输入盘符（如 D:）：");
                            CmdShowCommands(Console.ReadLine());
                            break;
                        case "6":
                            Console.Write("输入盘符（如 D:）：");
                            CmdCheck(Console.ReadLine());
                            break;
                        case "7":
                            Console.Write("输入盘符（如 D:）：");
                            CmdRepair(Console.ReadLine(), false, false);
                            break;
                        case "8":
                            Console.Write("输入盘符（如 D:）：");
                            CmdRepair(Console.ReadLine(), true, false);
                            break;
                        default:
                            Console.WriteLine("无效选择。");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"操作失败：{ex.Message}");
                    RescueLog.Write($"交互操作异常：{ex}");
                }

                Console.Write("按回车继续…");
                if (Console.ReadLine() == null) return 0;
            }
        }

        #endregion

        #region 状态

        private static int ShowStatus()
        {
            RescueSettings settings = RescueSettings.Load();
            List<RescueDisk> disks = RescueDiskAccess.Enumerate();

            Console.WriteLine("================================================");
            Console.WriteLine($"FlyDisk Rescue 状态  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine("================================================");
            Console.WriteLine($"FlyDisk.exe：{DescribeFlyDiskProcesses()}");
            Console.WriteLine($"数据目录：{RescueSettings.DataDirectory}");
            Console.WriteLine($"config.json：{(settings.ConfigPresent ? "存在" : "不存在")} | state.json：{(settings.StatePresent ? "存在" : "不存在")}");
            Console.WriteLine($"iSCSI 配置：IQN={settings.TargetIqn}  地址={settings.ListenAddress}:{settings.ListenPort}");
            foreach (string warning in settings.Warnings) Console.WriteLine($"  ! {warning}");

            Console.WriteLine();
            Console.WriteLine("== 物理磁盘（只读探测） ==");
            if (disks.Count == 0) Console.WriteLine("  (未枚举到物理磁盘)");
            foreach (RescueDisk disk in disks)
            {
                PrintDiskLine(disk, settings);
                if (disk.OnlineKnown && disk.IsOnline)
                {
                    foreach (string letter in disk.DriveLetters)
                        PrintVolumeHints(letter);
                }
            }

            Console.WriteLine();
            Console.WriteLine("== FlyDisk 历史 / 目标盘 ==");
            if (settings.KnownIdentities.Count == 0)
            {
                Console.WriteLine("  (config/state 中没有记录目标盘；可用 3 手动选择离线磁盘)");
            }
            else
            {
                foreach (string identity in settings.KnownIdentities.OrderBy(i => i, StringComparer.Ordinal))
                {
                    List<RescueDisk> matches = disks.Where(d => d.Identity == identity).ToList();
                    if (matches.Count == 0)
                    {
                        Console.WriteLine($"  {identity}：当前未连接");
                        continue;
                    }
                    foreach (RescueDisk match in matches)
                    {
                        string state = !match.OnlineKnown ? "状态未知" : match.IsOnline ? "在线" : "脱机";
                        string letters = match.DriveLetters.Count > 0 ? string.Join(",", match.DriveLetters) : "无盘符";
                        Console.WriteLine($"  {identity} -> 磁盘 {match.Number}（{state}，盘符 {letters}）");
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine("== iSCSI ==");
            if (!IscsiRescue.IsServiceRunning())
            {
                Console.WriteLine("  MSiSCSI 服务未运行（没有活动会话需要清理）");
            }
            else
            {
                List<RescueIscsiSession> sessions = IscsiRescue.EnumerateMatchingSessions(settings.TargetIqn, out string error);
                if (error.Length > 0) Console.WriteLine($"  枚举会话失败：{error}");
                else if (sessions.Count == 0) Console.WriteLine($"  没有匹配 {settings.TargetIqn} 的活动会话");
                else
                {
                    foreach (RescueIscsiSession session in sessions)
                        Console.WriteLine($"  活动会话：{session.Id.Key}  目标={session.Target}");
                }
                Console.WriteLine($"  清理范围：IQN={settings.TargetIqn}（含多盘后缀），门户 {settings.ListenAddress}:{settings.ListenPort} 起 16 个端口");
            }

            Console.WriteLine();
            Console.WriteLine("== 写回日志 / L2 缓存 ==");
            RescueCacheScan scan = settings.ScanCaches();
            Console.WriteLine($"  已扫描缓存目录 {scan.CacheDirectoryCount} 个，含 cache.dat/index.bin 的目录 {scan.CacheFileCount} 个");
            if (scan.Journals.Count == 0)
            {
                Console.WriteLine("  未发现 wb.journal");
            }
            else
            {
                foreach (RescueJournalInfo journal in scan.Journals)
                {
                    string note = journal.Length > 64
                        ? "可能含未落盘记录（本工具不会修改它）"
                        : "空日志/仅文件头";
                    Console.WriteLine($"  {journal.Path}  {journal.Length} 字节  修改于 {journal.LastWriteTime:yyyy-MM-dd HH:mm:ss}  {note}");
                    if (journal.Length > 64)
                    {
                        Console.WriteLine("    ! 建议先启动 FlyDisk 走日志重放/确认流程；联机或运行 chkdsk 前请确认数据风险。");
                    }
                }
            }
            foreach (string warning in scan.Warnings) Console.WriteLine($"  ! {warning}");

            Console.WriteLine();
            Console.WriteLine("== 日志文件 ==");
            PrintFileLine("debug-security.log", RescueSettings.DebugLogPath);
            PrintFileLine("crash.log", RescueSettings.CrashLogPath);
            PrintFileLine("rescue.log", RescueSettings.RescueLogPath);
            Console.WriteLine();
            return 0;
        }

        private static void PrintDiskList(List<RescueDisk> disks)
        {
            Console.WriteLine("物理磁盘：");
            foreach (RescueDisk disk in disks) PrintDiskLine(disk, null);
        }

        private static void PrintDiskLine(RescueDisk disk, RescueSettings? settings)
        {
            if (disk.Number < 0)
            {
                Console.WriteLine($"  ! {disk.Error}");
                return;
            }
            string state = !disk.OnlineKnown ? "状态未知" : disk.IsOnline ? "在线" : "脱机";
            if (disk.IsReadOnly) state += " / 只读";
            string model = disk.Model.Length > 0 ? disk.Model : "(型号未知)";
            string serial = disk.SerialNumber.Length > 0 ? disk.SerialNumber : "(空)";
            string letters = disk.DriveLetters.Count > 0 ? string.Join(",", disk.DriveLetters) : "无盘符";
            string target = settings != null && disk.Identity.Length > 0 && settings.KnownIdentities.Contains(disk.Identity)
                ? " | FlyDisk 历史目标盘"
                : string.Empty;
            Console.WriteLine($"  磁盘 {disk.Number}: [{state}] {model} | 序列号 {serial} | {disk.SizeText} | 扇区 {disk.BytesPerSector} B | 盘符 {letters}{target}");
            if (disk.Error.Length > 0) Console.WriteLine($"      注意：{disk.Error}");
        }

        private static void PrintVolumeHints(string letter)
        {
            ToolResult fs = RunTool("fsutil.exe", $"dirty query {letter}", 5000);
            if (fs.Started && !fs.TimedOut)
            {
                string? line = FirstNonEmptyLine(fs.StdOut) ?? FirstNonEmptyLine(fs.StdErr);
                if (!string.IsNullOrWhiteSpace(line)) Console.WriteLine($"      {letter} 脏标志：{line}");
            }
            else if (fs.TimedOut)
            {
                Console.WriteLine($"      {letter} 脏标志：查询超时");
            }

            ToolResult bde = RunTool("manage-bde.exe", $"-status {letter}", 8000);
            if (!bde.Started || bde.TimedOut) return;
            string combined = bde.StdOut + "\n" + bde.StdErr;
            var lines = combined
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && (
                    l.Contains("Protection", StringComparison.OrdinalIgnoreCase) ||
                    l.Contains("Conversion", StringComparison.OrdinalIgnoreCase) ||
                    l.Contains("Lock", StringComparison.OrdinalIgnoreCase) ||
                    l.Contains("保护") || l.Contains("转换") || l.Contains("锁定")))
                .Take(4)
                .ToList();
            if (lines.Count > 0)
                Console.WriteLine($"      {letter} BitLocker：{string.Join(" | ", lines)}");
        }

        private static void PrintFileLine(string name, string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    Console.WriteLine($"  {name}: {path}  {info.Length} 字节  {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
                }
                else
                {
                    Console.WriteLine($"  {name}: {path}  (不存在)");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  {name}: {path}  (读取失败：{ex.Message})");
            }
        }

        #endregion

        #region 恢复 / 清理 / 联机

        private static int CmdRestore(bool assumeYes)
        {
            if (!EnsureNoFlyDiskRunning()) return 3;

            RescueSettings settings = RescueSettings.Load();
            List<RescueDisk> disks = RescueDiskAccess.Enumerate();
            RescueCacheScan scan = settings.ScanCaches();
            bool nonEmptyJournal = scan.NonEmptyJournalCount > 0;
            if (nonEmptyJournal)
            {
                Console.WriteLine("! 检测到可能非空的 wb.journal（写回日志）：");
                foreach (RescueJournalInfo journal in scan.Journals.Where(j => j.Length > 64))
                    Console.WriteLine($"    {journal.Path}  {journal.Length} 字节");
                Console.WriteLine("  本工具不会修改或删除日志。若其中还有未落到源盘的已确认写，");
                Console.WriteLine("  联机后直接使用磁盘/chkdsk 可能导致数据不一致；建议先启动 FlyDisk 走日志流程。");
                Console.WriteLine();
            }

            List<RescueDisk> targets = disks
                .Where(d => d.Identity.Length > 0 && settings.KnownIdentities.Contains(d.Identity))
                .ToList();
            if (targets.Count == 0)
            {
                Console.WriteLine("未找到 config/state 记录的目标盘（可能从未加速或记录已丢失）。");
                Console.WriteLine("可先运行 --status 查看离线磁盘，再用 --online <磁盘号> 手动联机。");
                return 4;
            }

            List<RescueDisk> offlineTargets = targets.Where(d => d.OnlineKnown && !d.IsOnline).ToList();
            bool serviceRunning = IscsiRescue.IsServiceRunning();
            List<RescueIscsiSession> sessions = serviceRunning
                ? IscsiRescue.EnumerateMatchingSessions(settings.TargetIqn, out _)
                : new List<RescueIscsiSession>();
            bool hasSessions = sessions.Count > 0;

            Console.WriteLine("检测到的 FlyDisk 目标盘：");
            foreach (RescueDisk target in targets)
            {
                string state = !target.OnlineKnown ? "状态未知" : target.IsOnline ? "在线" : "脱机";
                Console.WriteLine($"  磁盘 {target.Number}: {target.Identity}  [{state}]");
            }
            if (hasSessions)
            {
                Console.WriteLine($"检测到 {sessions.Count} 条 FlyDisk iSCSI 残留会话。");
            }
            if (offlineTargets.Count == 0 && !hasSessions)
            {
                Console.WriteLine("目标盘均非脱机，且没有 FlyDisk iSCSI 残留会话；无需恢复。");
                return 0;
            }

            string plan = hasSessions || serviceRunning
                ? "清理 FlyDisk iSCSI 残留会话/门户" + (offlineTargets.Count > 0 ? "，然后联机脱机目标盘" : string.Empty)
                : "联机脱机目标盘";
            Console.WriteLine($"即将：{plan}。不会修改 wb.journal / cache.dat / index.bin / config.json / state.json。");
            if (!Confirm("继续执行一键恢复？", assumeYes))
            {
                Console.WriteLine("已取消。");
                return 1;
            }

            if (serviceRunning)
            {
                IscsiCleanupResult cleanup = IscsiRescue.Cleanup(settings.TargetIqn, settings.ListenAddress, settings.ListenPort);
                PrintCleanupResult(cleanup);
                RescueLog.Write($"restore: iSCSI cleanup loggedOut={cleanup.LoggedOut} failed={cleanup.FailedLogouts} portalsRemoved={cleanup.PortalsRemoved}");
                if (cleanup.FailedLogouts > 0)
                {
                    Console.WriteLine("有 iSCSI 会话登出失败；为安全起见不继续联机。");
                    return 1;
                }
                List<RescueIscsiSession> remaining = IscsiRescue.EnumerateMatchingSessions(settings.TargetIqn, out _);
                if (remaining.Count > 0)
                {
                    Console.WriteLine("清理后仍有 FlyDisk iSCSI 会话存活；为安全起见不联机。请关闭占用该盘的句柄后重试。");
                    return 1;
                }
            }

            bool failed = false;
            if (offlineTargets.Count > 0)
            {
                disks = RescueDiskAccess.Enumerate();
                foreach (RescueDisk target in offlineTargets)
                {
                    RescueDisk? current = disks.FirstOrDefault(d => d.Identity == target.Identity);
                    if (current == null)
                    {
                        Console.WriteLine($"! 目标盘 {target.Identity} 在清理后未找到，跳过联机。");
                        failed = true;
                        continue;
                    }
                    if (current.OnlineKnown && current.IsOnline)
                    {
                        Console.WriteLine($"磁盘 {current.Number} 已在线，跳过联机。");
                        continue;
                    }
                    if (IsProtectedSystemOrProgramDisk(current.Number))
                    {
                        Console.WriteLine($"! 拒绝联机系统盘/程序所在盘（磁盘 {current.Number}）。");
                        failed = true;
                        continue;
                    }
                    if (RescueDiskAccess.TryOnline(current.Number, out string error))
                    {
                        Console.WriteLine($"磁盘 {current.Number} 联机命令已执行。");
                        RescueLog.Write($"restore: online disk {current.Number} ({current.Identity}) OK");
                        RescueDisk after = RescueDiskAccess.Probe(current.Number);
                        if (after.OnlineKnown && after.IsOnline)
                        {
                            Console.WriteLine($"  已验证：磁盘 {current.Number} 现在在线。");
                        }
                        else
                        {
                            Console.WriteLine($"! 联机后复核仍不是在线状态：{after.Error}");
                            failed = true;
                        }
                    }
                    else
                    {
                        Console.WriteLine($"! 磁盘 {current.Number} 联机失败：{error}");
                        RescueLog.Write($"restore: online disk {current.Number} ({current.Identity}) FAILED: {error}");
                        failed = true;
                    }
                }
            }

            return failed ? 1 : 0;
        }

        private static int CmdCleanup(bool assumeYes)
        {
            if (!EnsureNoFlyDiskRunning()) return 3;

            RescueSettings settings = RescueSettings.Load();
            if (!IscsiRescue.IsServiceRunning())
            {
                Console.WriteLine("MSiSCSI 服务未运行，没有可清理的 FlyDisk iSCSI 残留。");
                return 0;
            }

            List<RescueIscsiSession> sessions = IscsiRescue.EnumerateMatchingSessions(settings.TargetIqn, out string error);
            if (error.Length > 0) Console.WriteLine($"! 枚举会话失败：{error}");
            Console.WriteLine($"将清理 FlyDisk 残留：IQN={settings.TargetIqn}，门户 {settings.ListenAddress}:{settings.ListenPort} 起 16 个端口。");
            if (sessions.Count > 0)
            {
                Console.WriteLine($"检测到 {sessions.Count} 条匹配会话：");
                foreach (RescueIscsiSession session in sessions)
                    Console.WriteLine($"  {session.Id.Key}  {session.Target}");
            }
            else
            {
                Console.WriteLine("未检测到匹配的活动会话（仍会尝试注销残留门户）。");
            }
            if (!Confirm("继续清理？", assumeYes))
            {
                Console.WriteLine("已取消。");
                return 1;
            }

            IscsiCleanupResult result = IscsiRescue.Cleanup(settings.TargetIqn, settings.ListenAddress, settings.ListenPort);
            PrintCleanupResult(result);
            RescueLog.Write($"cleanup: iSCSI loggedOut={result.LoggedOut} failed={result.FailedLogouts} portalsRemoved={result.PortalsRemoved}");
            return result.FailedLogouts > 0 ? 1 : 0;
        }

        private static void PrintCleanupResult(IscsiCleanupResult result)
        {
            if (result.Skipped)
            {
                Console.WriteLine("MSiSCSI 服务未运行，已跳过清理。");
                return;
            }
            Console.WriteLine($"清理结果：登出 {result.LoggedOut} 条会话，失败 {result.FailedLogouts} 条，移除门户 {result.PortalsRemoved} 个。");
            foreach (string message in result.Messages) Console.WriteLine($"  {message}");
        }

        private static int CmdOnline(string? diskArg, bool assumeYes)
        {
            if (!EnsureNoFlyDiskRunning()) return 3;
            if (!int.TryParse(diskArg, out int diskNumber) || diskNumber < 0)
            {
                Console.Error.WriteLine("--online 需要磁盘号，例如 --online 2");
                return 2;
            }

            RescueSettings settings = RescueSettings.Load();
            List<RescueDisk> disks = RescueDiskAccess.Enumerate();
            RescueDisk? disk = disks.FirstOrDefault(d => d.Number == diskNumber);
            if (disk == null)
            {
                Console.Error.WriteLine($"找不到磁盘 {diskNumber}。");
                return 4;
            }
            PrintDiskLine(disk, settings);
            if (!disk.OnlineKnown)
            {
                Console.Error.WriteLine("无法读取该磁盘的在线状态，已中止。");
                return 4;
            }
            if (disk.IsOnline)
            {
                Console.WriteLine("该磁盘已经在线，无需联机。");
                return 0;
            }
            if (IsProtectedSystemOrProgramDisk(diskNumber))
            {
                Console.Error.WriteLine("拒绝联机系统盘或程序所在盘。");
                return 3;
            }

            if (IscsiRescue.IsServiceRunning())
            {
                List<RescueIscsiSession> sessions = IscsiRescue.EnumerateMatchingSessions(settings.TargetIqn, out _);
                if (sessions.Count > 0)
                {
                    Console.WriteLine("检测到 FlyDisk iSCSI 残留会话。为避免同签名克隆盘与源盘同时在线，请先运行 --cleanup 或 --restore。");
                    return 3;
                }
            }

            if (!Confirm($"确认将磁盘 {diskNumber} 联机（persist=true）？", assumeYes))
            {
                Console.WriteLine("已取消。");
                return 1;
            }

            if (!RescueDiskAccess.TryOnline(diskNumber, out string error))
            {
                Console.Error.WriteLine($"联机失败：{error}");
                RescueLog.Write($"online: disk {diskNumber} FAILED: {error}");
                return 1;
            }

            Console.WriteLine("联机命令已执行，重新探测：");
            RescueDisk after = RescueDiskAccess.Probe(diskNumber);
            PrintDiskLine(after, settings);
            RescueLog.Write($"online: disk {diskNumber} ({disk.Identity}) command OK, verifiedOnline={(after.OnlineKnown && after.IsOnline)}");
            return after.OnlineKnown && after.IsOnline ? 0 : 1;
        }

        #endregion

        #region chkdsk / 检查

        private static int CmdShowCommands(string? driveArg)
        {
            if (!NormalizeDriveLetter(driveArg, out string drive))
            {
                Console.Error.WriteLine("请提供盘符，例如 --show-commands D:");
                return 2;
            }

            Console.WriteLine($"卷 {drive} 的 Windows 检查/修复命令（在管理员 PowerShell 或 cmd 中运行）：");
            Console.WriteLine($"  fsutil dirty query {drive}");
            Console.WriteLine($"  manage-bde -status {drive}");
            Console.WriteLine($"  chkdsk {drive} /scan     # 在线只读扫描，优先做这个");
            Console.WriteLine($"  chkdsk {drive} /f        # 修复文件系统；可能卸载卷或要求重启，先备份");
            Console.WriteLine($"  chkdsk {drive} /r        # 含坏道扫描；机械盘可能耗时数小时，仅在怀疑坏道时使用");
            Console.WriteLine("提示：先退出 FlyDisk、确保目标盘已联机并且卷有盘符；不要在 FlyDisk 加速中运行 chkdsk。");
            return 0;
        }

        private static int CmdCheck(string? driveArg)
        {
            if (!EnsureNoFlyDiskRunning()) return 3;
            if (!NormalizeDriveLetter(driveArg, out string drive))
            {
                Console.Error.WriteLine("请提供盘符，例如 --check D:");
                return 2;
            }
            if (!ValidateVolumeReady(drive)) return 4;

            Console.WriteLine($"正在检查卷 {drive}（只读）…");
            ToolResult fs = RunTool("fsutil.exe", $"dirty query {drive}", 5000);
            if (fs.Started && !fs.TimedOut)
            {
                string text = (fs.StdOut + fs.StdErr).Trim();
                if (text.Length > 0) Console.WriteLine($"fsutil: {text}");
            }
            else
            {
                Console.WriteLine($"fsutil 未完成：{(fs.TimedOut ? "超时" : fs.Error)}");
            }

            Console.WriteLine($"运行：chkdsk {drive} /scan");
            ToolResult chk = RunTool("chkdsk.exe", $"{drive} /scan", 0);
            PrintToolOutput(chk);
            RescueLog.Write($"check: chkdsk {drive} /scan exit={chk.ExitCode} timeout={chk.TimedOut} error={chk.Error}");
            return chk.Started && !chk.TimedOut ? chk.ExitCode : 1;
        }

        private static int CmdRepair(string? driveArg, bool deep, bool assumeYes)
        {
            if (!EnsureNoFlyDiskRunning()) return 3;
            if (!NormalizeDriveLetter(driveArg, out string drive))
            {
                Console.Error.WriteLine("请提供盘符，例如 --repair D:");
                return 2;
            }
            if (IsSystemDrive(drive))
            {
                Console.Error.WriteLine("拒绝对系统盘/启动卷运行 chkdsk /f 或 /r；请在 Windows 恢复环境或磁盘管理中处理。");
                return 3;
            }
            if (!ValidateVolumeReady(drive)) return 4;

            RescueSettings settings = RescueSettings.Load();
            RescueCacheScan scan = settings.ScanCaches();
            if (scan.NonEmptyJournalCount > 0)
            {
                Console.WriteLine("! 检测到可能非空的 wb.journal：运行 chkdsk 可能使源盘与该日志进一步不一致。");
                Console.WriteLine("  建议先启动 FlyDisk 处理写回日志，并自行确认数据风险。");
            }

            string args = deep ? $"{drive} /r" : $"{drive} /f";
            Console.WriteLine($"即将运行：chkdsk {args}");
            Console.WriteLine("警告：修复会修改卷上的文件系统元数据；可能卸载卷或要求重启。请确认已备份重要数据。");
            if (!Confirm($"确认运行 chkdsk {args}？", assumeYes))
            {
                Console.WriteLine("已取消。");
                return 1;
            }

            ToolResult chk = RunTool("chkdsk.exe", args, 0, declinePrompts: true);
            PrintToolOutput(chk);
            RescueLog.Write($"repair: chkdsk {args} exit={chk.ExitCode} timeout={chk.TimedOut} error={chk.Error}");
            if (chk.Started && !chk.TimedOut)
            {
                Console.WriteLine($"chkdsk 退出码 {chk.ExitCode}（0=正常；1=发现并修复错误；2=已清理；3=无法检查）。");
            }
            return chk.Started && !chk.TimedOut ? chk.ExitCode : 1;
        }

        private static void PrintToolOutput(ToolResult result)
        {
            if (!result.Started)
            {
                Console.Error.WriteLine($"无法启动工具：{result.Error}");
                return;
            }
            if (result.TimedOut)
            {
                Console.WriteLine("工具运行超时，已终止。");
            }
            if (!string.IsNullOrWhiteSpace(result.StdOut)) Console.Write(result.StdOut);
            if (!string.IsNullOrWhiteSpace(result.StdErr)) Console.Error.Write(result.StdErr);
        }

        private static bool ValidateVolumeReady(string drive)
        {
            try
            {
                var info = new DriveInfo(drive.Substring(0, 1));
                if (info.DriveType == DriveType.Network || info.DriveType == DriveType.CDRom ||
                    info.DriveType == DriveType.NoRootDirectory)
                {
                    Console.Error.WriteLine($"卷 {drive} 不是本地数据卷（类型：{info.DriveType}），已拒绝。");
                    return false;
                }
                if (!info.IsReady)
                {
                    Console.Error.WriteLine($"卷 {drive} 当前不可访问（可能未联机、无盘符或 BitLocker 锁定）。请先联机/解锁并确认盘符。");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"卷 {drive} 不可访问：{ex.Message}");
                return false;
            }
        }

        #endregion

        #region 通用辅助

        private static bool IsAdmin()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        private static string DescribeFlyDiskProcesses()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("FlyDisk");
                if (processes.Length == 0) return "未运行";
                string text = "正在运行（PID " + string.Join(",", processes.Select(p => p.Id)) + "）";
                foreach (Process process in processes) process.Dispose();
                return text;
            }
            catch (Exception ex)
            {
                return $"检查失败：{ex.Message}";
            }
        }

        private static bool EnsureNoFlyDiskRunning()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("FlyDisk");
                if (processes.Length == 0) return true;
                string pids = string.Join(",", processes.Select(p => p.Id));
                foreach (Process process in processes) process.Dispose();
                Console.Error.WriteLine($"FlyDisk.exe 正在运行（PID {pids}）。请先正常停止加速并退出主程序；救援工具不会在它运行时改盘。");
                return false;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"无法确认 FlyDisk.exe 是否在运行：{ex.Message}。为避免冲突，已中止。");
                return false;
            }
        }

        private static bool IsProtectedSystemOrProgramDisk(int diskNumber)
        {
            if (diskNumber < 0) return true;
            return diskNumber == RescueDiskAccess.GetSystemDiskNumber() ||
                   diskNumber == RescueDiskAccess.GetProgramDiskNumber();
        }

        private static bool IsSystemDrive(string drive)
        {
            foreach (string path in new[]
                     {
                         Environment.SystemDirectory,
                         Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     })
            {
                string? root = Path.GetPathRoot(path);
                if (!string.IsNullOrEmpty(root) && root.Length >= 2 &&
                    char.ToUpperInvariant(drive[0]) == char.ToUpperInvariant(root[0]))
                    return true;
            }
            return false;
        }

        private static bool NormalizeDriveLetter(string? input, out string drive)
        {
            drive = string.Empty;
            if (string.IsNullOrWhiteSpace(input)) return false;
            string text = input.Trim();
            if (text.Length == 0 || !char.IsLetter(text[0])) return false;
            string rest = text.Substring(1);
            if (rest.Length > 0)
            {
                if (rest[0] == ':') rest = rest.Substring(1);
                if (rest.Length > 0 && rest != "\\" && rest != "/") return false;
            }
            drive = char.ToUpperInvariant(text[0]) + ":";
            return true;
        }

        private static bool Confirm(string prompt, bool assumeYes)
        {
            if (assumeYes) return true;
            Console.Write(prompt + " [y/N]: ");
            string? input = Console.ReadLine();
            if (input == null) return false;
            string text = input.Trim();
            return text.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                   text.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                   text == "是";
        }

        private static bool HasFlag(string[] args, string flag)
            => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        private static string? GetValue(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                    return i + 1 < args.Length ? args[i + 1] : null;
            }
            return null;
        }

        private sealed class ToolResult
        {
            public bool Started { get; init; }
            public bool TimedOut { get; init; }
            public int ExitCode { get; init; }
            public string StdOut { get; init; } = string.Empty;
            public string StdErr { get; init; } = string.Empty;
            public string Error { get; init; } = string.Empty;
        }

        private static ToolResult RunTool(string fileName, string arguments, int timeoutMs, bool declinePrompts = false)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = declinePrompts,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = new Process { StartInfo = startInfo };
                if (!process.Start())
                    return new ToolResult { Error = "Process.Start 返回 false" };
                if (declinePrompts)
                {
                    try
                    {
                        // chkdsk /f 在卷被占用时可能询问是否强制卸载/重启检查；一律回答 N 并关闭 stdin，
                        // 绝不代替用户强制卸载其它程序的卷；工具会正常退出而不是卡在提示上。
                        process.StandardInput.WriteLine("N");
                        process.StandardInput.Close();
                    }
                    catch
                    {
                        // stdin 写入失败不阻塞后续执行
                    }
                }

                var outTask = process.StandardOutput.ReadToEndAsync();
                var errTask = process.StandardError.ReadToEndAsync();
                bool exited = timeoutMs <= 0
                    ? WaitInfinite(process)
                    : process.WaitForExit(timeoutMs);
                if (!exited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { process.WaitForExit(3000); } catch { }
                    return new ToolResult
                    {
                        Started = true,
                        TimedOut = true,
                        StdOut = ReadTaskText(outTask),
                        StdErr = ReadTaskText(errTask),
                    };
                }
                return new ToolResult
                {
                    Started = true,
                    ExitCode = process.ExitCode,
                    StdOut = outTask.GetAwaiter().GetResult(),
                    StdErr = errTask.GetAwaiter().GetResult(),
                };
            }
            catch (Exception ex)
            {
                return new ToolResult { Error = ex.Message };
            }
        }

        private static bool WaitInfinite(Process process)
        {
            process.WaitForExit();
            return true;
        }

        private static string ReadTaskText(System.Threading.Tasks.Task<string> task)
        {
            try
            {
                return task.Wait(1500) ? task.Result : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string? FirstNonEmptyLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length > 0);
        }

        #endregion
    }
}
