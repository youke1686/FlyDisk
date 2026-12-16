// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify it under the terms of
// the GNU General Public License as published by the Free Software Foundation,
// either version 3 of the License, or (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
// without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;

namespace FlyDisk
{
    /// <summary>
    /// W8.2-1 写回日志的界面预检与 T6 强警告流程（引擎不弹窗；界面把选择写入
    /// <see cref="DiskConfig.JournalDirective"/>，引擎启动链再复核并执行）。
    /// </summary>
    internal static class JournalUi
    {
        private static bool IsOnline(PhysicalDiskInfo disk)
        {
            try { return PhysicalDiskHandle.Probe(disk.DiskNumber).IsOnline; }
            catch { return disk.IsOnline; }
        }

        private static bool SameIdentityOnline(PhysicalDiskInfo disk)
        {
            try
            {
                string identity = PhysicalDiskHandle.DescribeIdentity(disk);
                foreach (PhysicalDiskInfo other in PhysicalDiskHandle.Enumerate())
                {
                    if (!other.IsOnline || other.DiskNumber == disk.DiskNumber) continue;
                    if (string.Equals(PhysicalDiskHandle.DescribeIdentity(other), identity, StringComparison.Ordinal))
                        return true;
                }
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"写回日志预检：枚举同身份在线盘失败（按未证明处理）：{ex.Message}");
            }
            return false;
        }

        private static JournalAssessment InspectPending(DiskConfig config, PhysicalDiskInfo disk)
        {
            bool wasOnline = IsOnline(disk);
            BlockSourceInfo source = BlockSourceInfo.FromDisk(disk, wasOnline);
            string identity = PhysicalDiskHandle.DescribeIdentity(disk);
            List<JournalLocation> locations = JournalLocator.Locate(config, source, identity);
            var pending = new List<JournalLocation>();
            foreach (JournalLocation location in locations)
            {
                if (location.Inspection.RequiresAttention) pending.Add(location);
            }
            int expectedBlockSize = config.RuntimeGeometry?.BlockSize ?? 0;
            return JournalLocator.Assess(pending, source, wasOnline, SameIdentityOnline(disk),
                writeCounterProven: false, identity, expectedBlockSize);
        }

        private static string BuildFacts(JournalAssessment assessment)
        {
            var lines = new List<string>();
            foreach (string reason in assessment.Reasons)
            {
                string key = "journal.reason." + reason;
                string text = Locale.T(key);
                if (!string.IsNullOrEmpty(text) && !string.Equals(text, key, StringComparison.Ordinal))
                    lines.Add("• " + text);
            }
            return string.Join(Environment.NewLine, lines);
        }

        private static string PathsText(JournalAssessment assessment)
            => string.Join(Environment.NewLine, assessment.Paths);

        private static string BytesText(JournalAssessment assessment)
            => ServiceConstants.FormatBytes(assessment.PendingBytes);

        private static bool ConfirmIgnore(IWin32Window owner, JournalAssessment assessment, string diskText)
        {
            string body = Locale.T("journal.confirmIgnore.body", diskText, PathsText(assessment),
                assessment.PendingBlocks, BytesText(assessment));
            int choice = Dialogs.ChooseDanger(owner, Locale.T("journal.confirmIgnore.title"), body,
                Locale.T("journal.choose.delete"), Locale.T("journal.choose.cancel"));
            return choice == 0;
        }

        /// <summary>启动前预检：非空日志必须经过 T6 强警告（默认先终止，无默认动作按钮）。</summary>
        public static bool PrepareBeforeStart(IWin32Window owner, DiskConfig config, PhysicalDiskInfo disk,
            Action<string> log)
        {
            config.JournalDirective = JournalDirective.None;
            JournalAssessment assessment;
            try
            {
                assessment = InspectPending(config, disk);
            }
            catch (Exception ex)
            {
                log(Locale.T("main.log.journalPreflightFailed", ex.Message));
                Dialogs.Fail(owner, Locale.T("dialog.journalPreflightFailed"),
                    Locale.T("main.msg.journalPreflightFailed", ex.Message));
                return false;
            }

            if (!assessment.RequiresAttention) return true;

            string diskText = DiskText.Full(disk);
            string body = Locale.T("journal.t6.body", diskText, PathsText(assessment),
                assessment.PendingBlocks, BytesText(assessment), BuildFacts(assessment));
            while (true)
            {
                int choice = Dialogs.ChooseDanger(owner, Locale.T("journal.t6.title"), body,
                    Locale.T("journal.choose.replay"),
                    Locale.T("journal.choose.ignore"),
                    Locale.T("journal.choose.abort"));
                if (choice == 0)
                {
                    config.JournalDirective = JournalDirective.Replay;
                    log(Locale.T("main.log.journalT6Replay", assessment.PendingBlocks));
                    return true;
                }
                if (choice == 2)
                {
                    config.JournalDirective = JournalDirective.None;
                    log(Locale.T("main.log.journalT6Abort"));
                    return false;
                }
                if (ConfirmIgnore(owner, assessment, diskText))
                {
                    config.JournalDirective = JournalDirective.Ignore;
                    log(Locale.T("main.log.journalT6Ignore", assessment.PendingBlocks));
                    return true;
                }
                // 二次确认里取消：回到 T6 主选择，不删除任何东西。
            }
        }

        /// <summary>重放失败三选：再试 / 忽略（二次确认）/ 先终止。返回 true = 继续启动。</summary>
        public static bool HandleReplayFailure(IWin32Window owner, DiskConfig config, PhysicalDiskInfo disk,
            JournalReplayException failure, Action<string> log)
        {
            JournalAssessment assessment;
            try
            {
                assessment = InspectPending(config, disk);
            }
            catch
            {
                assessment = new JournalAssessment();
                assessment.Paths.Add(failure.Path);
                assessment.PendingBlocks = failure.Result.RecordCount;
            }

            string failedRange = failure.Result.FailedFirstBlock >= 0
                ? $"{failure.Result.FailedFirstBlock}..{failure.Result.FailedLastBlock}"
                : "-";
            string body = Locale.T("journal.replayFailed.body", DiskText.Full(disk), failure.Path,
                failedRange, failure.Result.Error);
            while (true)
            {
                int choice = Dialogs.ChooseDanger(owner, Locale.T("journal.replayFailed.title"), body,
                    Locale.T("journal.choose.retry"),
                    Locale.T("journal.choose.ignore"),
                    Locale.T("journal.choose.abort"));
                if (choice == 0)
                {
                    config.JournalDirective = JournalDirective.Replay;
                    return true;
                }
                if (choice == 2)
                {
                    config.JournalDirective = JournalDirective.None;
                    log(Locale.T("main.log.journalT6Abort"));
                    return false;
                }
                if (ConfirmIgnore(owner, assessment, DiskText.Full(disk)))
                {
                    config.JournalDirective = JournalDirective.Ignore;
                    log(Locale.T("main.log.journalT6Ignore", assessment.PendingBlocks));
                    return true;
                }
            }
        }

        /// <summary>
        /// 重新联机前的强警告守卫：有非空写回日志时默认拒绝（返回 false），
        /// 用户明确选择「仍然联机」并二次确认后才返回 true（逃生口）。
        /// </summary>
        public static bool ConfirmReonline(IWin32Window owner, DiskConfig config, PhysicalDiskInfo disk,
            out int pendingBlocks)
        {
            pendingBlocks = 0;
            JournalAssessment assessment;
            try
            {
                assessment = InspectPending(config, disk);
            }
            catch (Exception ex)
            {
                Dialogs.Fail(owner, Locale.T("dialog.journalPreflightFailed"),
                    Locale.T("main.msg.journalPreflightFailed", ex.Message));
                return false;
            }
            if (!assessment.RequiresAttention) return true;

            pendingBlocks = assessment.PendingBlocks;
            string diskText = DiskText.Full(disk, forceOffline: true);
            string body = Locale.T("journal.reonline.body", diskText, PathsText(assessment),
                assessment.PendingBlocks, BytesText(assessment));
            int choice = Dialogs.ChooseDanger(owner, Locale.T("journal.reonline.title"), body,
                Locale.T("journal.reonline.force"), Locale.T("journal.reonline.cancel"));
            if (choice != 0) return false;

            string confirmBody = Locale.T("journal.reonline.confirmBody", diskText, assessment.PendingBlocks);
            int confirm = Dialogs.ChooseDanger(owner, Locale.T("journal.reonline.confirmTitle"), confirmBody,
                Locale.T("journal.reonline.confirmYes"), Locale.T("journal.reonline.cancel"));
            return confirm == 0;
        }
    }
}
