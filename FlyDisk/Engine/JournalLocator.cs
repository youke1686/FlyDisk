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
using System.Diagnostics;
using System.IO;
using FlyDisk.Localization;
using FlyDisk.Models;

namespace FlyDisk.Engine
{
    /// <summary>定位到的一份写回日志及其只读检查结果。</summary>
    public sealed class JournalLocation
    {
        public string Path { get; set; } = string.Empty;
        public JournalInspection Inspection { get; set; } = new();
    }

    /// <summary>日志事实与风险 reasons（W8.2-1 fail-closed：首版非空日志一律需要 T6 强警告）。</summary>
    public sealed class JournalAssessment
    {
        public bool HasJournal { get; set; }
        public bool RequiresAttention { get; set; }
        public bool RequiresStrongWarning { get; set; }
        public int RecordCount { get; set; }
        public int PendingBlocks { get; set; }
        public long PendingBytes { get; set; }
        public long FirstBlock { get; set; } = -1;
        public long LastBlock { get; set; } = -1;
        public List<string> Paths { get; set; } = new();
        public List<string> Reasons { get; set; } = new();
    }

    /// <summary>启动链执行写回日志步骤的结果（重放/忽略的数量、需作废的缓存范围和脏账本要求）。</summary>
    public sealed class JournalStartupResult
    {
        public int ReplayedBlocks { get; set; }
        public int IgnoredBlocks { get; set; }
        public bool DirtyLedgerRequired { get; set; }
        public long ReplayElapsedMs { get; set; }
        public List<BlockRange> InvalidationRanges { get; set; } = new();
        public JournalAssessment Assessment { get; set; } = new();
    }

    /// <summary>
    /// W8.2-1 写回日志定位与事实判定：
    /// 候选卷 = L2Disks[].CacheVolume + AppState.L2DiskSnapshots[].CacheVolume（去重），
    /// 日志路径 = &lt;卷根&gt;\FlyDisk.Cache\&lt;身份散列&gt;\wb.journal；
    /// 不依赖当前是否启用 L2 / 本次模式 / 条目是否还在。
    /// </summary>
    public static class JournalLocator
    {
        /// <summary>把当前配置/状态里的候选卷写进 config.RuntimeJournalVolumes（运行时字段，不落盘）。</summary>
        public static void PopulateRuntimeVolumes(DiskConfig config, AppState? state)
        {
            var volumes = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? volume)
            {
                if (string.IsNullOrWhiteSpace(volume)) return;
                string normalized = SsdCacheService.NormalizeVolumeRoot(volume);
                if (normalized.Length == 0) return;
                if (seen.Add(normalized)) volumes.Add(normalized);
            }

            foreach (L2DiskConfig entry in config.L2Disks) Add(entry.CacheVolume);
            if (state != null)
            {
                foreach (L2DiskSnapshot snapshot in state.L2DiskSnapshots) Add(snapshot.CacheVolume);
            }
            config.RuntimeJournalVolumes = volumes;
        }

        public static List<string> CandidateVolumes(DiskConfig config)
        {
            var volumes = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? volume)
            {
                if (string.IsNullOrWhiteSpace(volume)) return;
                string normalized = SsdCacheService.NormalizeVolumeRoot(volume);
                if (normalized.Length == 0) return;
                if (seen.Add(normalized)) volumes.Add(normalized);
            }

            foreach (string volume in config.RuntimeJournalVolumes) Add(volume);
            foreach (L2DiskConfig entry in config.L2Disks) Add(entry.CacheVolume);
            return volumes;
        }

        public static List<string> FindJournalPathsInDirectories(IEnumerable<string> cacheDirectories)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in cacheDirectories)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string path = Path.GetFullPath(Path.Combine(dir, WriteBackJournal.FileName));
                    if (File.Exists(path) && seen.Add(path)) paths.Add(path);
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"写回日志定位：跳过目录 {dir}：{ex.Message}");
                }
            }
            return paths;
        }

        public static List<string> FindJournalPaths(DiskConfig config, BlockSourceInfo info, string? diskIdentity = null)
        {
            long identity = SsdCacheService.ComputeIdentity(info);
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddPath(string path)
            {
                try
                {
                    string full = Path.GetFullPath(path);
                    if (File.Exists(full) && seen.Add(full)) paths.Add(full);
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"写回日志定位：跳过路径 {path}：{ex.Message}");
                }
            }

            void AddDirectory(string dir)
            {
                if (string.IsNullOrWhiteSpace(dir)) return;
                try
                {
                    AddPath(Path.Combine(dir, WriteBackJournal.FileName));
                }
                catch (Exception ex)
                {
                    LogService.DebugFile($"写回日志定位：跳过目录 {dir}：{ex.Message}");
                }
            }

            // 显式运行时目录（测试 / 显式定位）
            foreach (string dir in config.RuntimeJournalCacheDirectories) AddDirectory(dir);

            // 候选卷 + 本盘身份散列
            foreach (string volume in CandidateVolumes(config))
            {
                AddDirectory(SsdCacheService.GetDiskCacheDirectory(volume, identity));
            }

            // 配置条目里登记过的身份散列（盘身份相同但散列来源不同 / 条目残留）
            if (!string.IsNullOrEmpty(diskIdentity))
            {
                L2DiskConfig? entry = L2DiskConfig.Find(config.L2Disks, diskIdentity);
                if (entry != null && entry.OwnerHash != 0 && !string.IsNullOrWhiteSpace(entry.CacheVolume))
                {
                    AddDirectory(SsdCacheService.GetDiskCacheDirectory(entry.CacheVolume, entry.OwnerHash));
                }
            }
            else
            {
                foreach (L2DiskConfig entry in config.L2Disks)
                {
                    if (entry.OwnerHash == identity && !string.IsNullOrWhiteSpace(entry.CacheVolume))
                    {
                        AddDirectory(SsdCacheService.GetDiskCacheDirectory(entry.CacheVolume, entry.OwnerHash));
                    }
                }
            }

            return paths;
        }

        /// <summary>只读检查所有定位到的日志（不修改文件）。</summary>
        public static List<JournalLocation> Locate(DiskConfig config, BlockSourceInfo info, string? diskIdentity = null)
        {
            var locations = new List<JournalLocation>();
            foreach (string path in FindJournalPaths(config, info, diskIdentity))
            {
                locations.Add(new JournalLocation { Path = path, Inspection = WriteBackJournal.Inspect(path) });
            }
            return locations;
        }

        /// <summary>
        /// 根据日志事实生成风险判定。**首版 fail-closed：任何需要处理的非空日志都需要 T6 强警告**，
        /// 不因为本次盘脱机而静默重放（静默分支需要完整证明，见路线 W8.2-1）。
        /// </summary>
        public static JournalAssessment Assess(IReadOnlyList<JournalLocation> locations, BlockSourceInfo info,
            bool diskWasOnline, bool sameIdentityOnline, bool writeCounterProven,
            string? diskIdentity = null, int expectedBlockSize = 0)
        {
            var assessment = new JournalAssessment();
            long expectedIdentity = SsdCacheService.ComputeIdentity(info);
            int attentionJournals = 0;

            void AddReason(string reason)
            {
                if (!assessment.Reasons.Contains(reason)) assessment.Reasons.Add(reason);
            }

            foreach (JournalLocation location in locations)
            {
                JournalInspection inspection = location.Inspection;
                if (!inspection.Header.Exists) continue;
                assessment.HasJournal = true;
                assessment.Paths.Add(location.Path);
                if (!inspection.RequiresAttention) continue;

                attentionJournals++;
                assessment.RequiresAttention = true;
                assessment.RecordCount += inspection.RecordCount;
                assessment.PendingBlocks += inspection.BlockCount;
                if (inspection.Header.BlockSize > 0)
                    assessment.PendingBytes += (long)inspection.BlockCount * inspection.Header.BlockSize;
                if (inspection.FirstBlock >= 0 && (assessment.FirstBlock < 0 || inspection.FirstBlock < assessment.FirstBlock))
                    assessment.FirstBlock = inspection.FirstBlock;
                if (inspection.LastBlock > assessment.LastBlock) assessment.LastBlock = inspection.LastBlock;

                if (!inspection.Header.HeaderValid)
                {
                    AddReason("headerInvalid");
                    continue;
                }

                JournalHeaderInfo header = inspection.Header;
                if (header.Version != WriteBackJournal.VersionV2) AddReason("v1");
                if (header.Version == WriteBackJournal.VersionV2)
                {
                    if (header.IdentityHash != expectedIdentity) AddReason("identityMismatch");
                    if (header.IdentityHash == 0) AddReason("v2Unbound");
                    if (header.BytesPerSector <= 0) AddReason("geometryMismatch");
                    else if (info.BytesPerSector > 0 && header.BytesPerSector != info.BytesPerSector)
                        AddReason("geometryMismatch");
                }
                if (expectedBlockSize > 0 && header.BlockSize != expectedBlockSize) AddReason("geometryMismatch");
                if (header.DiskSize != info.SizeBytes) AddReason("geometryMismatch");
                if (inspection.TailCorrupt) AddReason("tailCorrupt");
            }

            if (assessment.RequiresAttention)
            {
                if (attentionJournals > 1) AddReason("multiple");
                if (diskWasOnline) AddReason("diskOnline");
                if (sameIdentityOnline) AddReason("sameIdentityOnline");
                if (!writeCounterProven) AddReason("noCounterProof");
                // 首版明确放弃静默重放：即使其余事实全通过，也没有完整证明链，必须强警告。
                AddReason("noProof");
                assessment.RequiresStrongWarning = true;
            }
            return assessment;
        }

        /// <summary>统计这块盘待处理的写日志块数（0 = 无日志或只有空头）。</summary>
        public static int CountPendingBlocks(DiskConfig config, BlockSourceInfo info, string? diskIdentity = null,
            int expectedBlockSize = 0)
        {
            List<JournalLocation> locations = Locate(config, info, diskIdentity);
            return Assess(locations, info, diskWasOnline: false, sameIdentityOnline: false,
                writeCounterProven: false, diskIdentity, expectedBlockSize).PendingBlocks;
        }

        /// <summary>重新联机前的守卫（纯判定）：有非空日志且未显式允许时拒绝。</summary>
        public static bool CheckReonlineAllowed(DiskConfig config, BlockSourceInfo info, string? diskIdentity,
            bool allowNonEmptyJournal, out int pendingBlocks, int expectedBlockSize = 0)
        {
            pendingBlocks = CountPendingBlocks(config, info, diskIdentity, expectedBlockSize);
            return pendingBlocks <= 0 || allowNonEmptyJournal;
        }
    }

    /// <summary>
    /// W8.2-1 启动链的显式写回日志步骤（在整盘脱机+独占打开之后、初始化 L1/L2 之前执行）：
    /// 不依赖本次模式/是否启用 L2；无明确用户指令时 fail-closed 拒绝。
    /// </summary>
    public static class JournalStartup
    {
        public static JournalStartupResult Prepare(DiskConfig config, IBlockSource source, BlockSourceInfo info,
            BlockGeometry geometry, string? diskIdentity = null, bool? sameIdentityOnline = null)
        {
            var result = new JournalStartupResult();
            List<JournalLocation> locations = JournalLocator.Locate(config, info, diskIdentity);
            var pending = new List<JournalLocation>();
            foreach (JournalLocation location in locations)
            {
                if (location.Inspection.RequiresAttention) pending.Add(location);
            }

            result.Assessment = JournalLocator.Assess(locations, info, info.WasOnline,
                sameIdentityOnline ?? false, writeCounterProven: false, diskIdentity, geometry.BlockSize);
            if (pending.Count == 0) return result;

            long expectedIdentity = SsdCacheService.ComputeIdentity(info);
            switch (config.JournalDirective)
            {
                case JournalDirective.Replay:
                {
                    var stopwatch = Stopwatch.StartNew();
                    int replayedBlocks = 0;
                    foreach (JournalLocation location in pending)
                    {
                        JournalReplayResult replay = WriteBackJournal.ReplayFile(location.Path, source,
                            expectedIdentity, info.BytesPerSector, null);
                        if (!replay.Success) throw new JournalReplayException(location.Path, replay);
                        replayedBlocks += replay.ReplayedBlocks;
                        foreach (BlockRange range in replay.Ranges) result.InvalidationRanges.Add(range);
                        LogService.DebugFile($"写回日志重放成功：{location.Path}，{replay.RecordCount} 条记录 / " +
                                             $"{replay.ReplayedBlocks} 块");
                    }
                    stopwatch.Stop();
                    result.ReplayedBlocks = replayedBlocks;
                    result.ReplayElapsedMs = stopwatch.ElapsedMilliseconds;
                    result.DirtyLedgerRequired = true;
                    break;
                }
                case JournalDirective.Ignore:
                {
                    int ignoredBlocks = 0;
                    foreach (JournalLocation location in pending)
                    {
                        foreach (BlockRange range in location.Inspection.Ranges)
                            result.InvalidationRanges.Add(range);
                        ignoredBlocks += location.Inspection.BlockCount;
                        try
                        {
                            if (File.Exists(location.Path)) File.Delete(location.Path);
                        }
                        catch (Exception ex)
                        {
                            throw new IOException(Locale.T("engine.journal.ignoreDeleteFailed",
                                location.Path, ex.Message), ex);
                        }
                        LogService.DebugFile($"写回日志已按用户二次确认忽略并删除：{location.Path}" +
                                             $"（{location.Inspection.BlockCount} 块）");
                    }
                    result.IgnoredBlocks = ignoredBlocks;
                    result.DirtyLedgerRequired = true;
                    break;
                }
                case JournalDirective.Abort:
                    throw new InvalidOperationException(Locale.T("engine.journal.aborted"));
                default:
                    throw new JournalDirectiveRequiredException(result.Assessment.PendingBlocks);
            }
            return result;
        }
    }
}
