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
using System.IO;
using System.Linq;
using System.Text.Json;

namespace FlyDisk.Rescue
{
    internal sealed class RescueJournalInfo
    {
        public string Path { get; init; } = string.Empty;
        public long Length { get; init; }
        public DateTime LastWriteTime { get; init; }
    }

    internal sealed class RescueCacheScan
    {
        public List<RescueJournalInfo> Journals { get; } = new();
        public List<string> Warnings { get; } = new();
        public int CacheDirectoryCount { get; set; }
        public int CacheFileCount { get; set; }
        public int EmptyJournalCount { get; set; }
        public int NonEmptyJournalCount { get; set; }
    }

    /// <summary>
    /// 只读读取主程序的 config.json / state.json，提取目标盘身份、iSCSI 参数和 L2 缓存卷；
    /// 不修改主程序配置、状态、账本或写回日志。
    /// </summary>
    internal sealed class RescueSettings
    {
        public const string DefaultTargetIqn = "iqn.flydisk:acceleration-disk";
        public const string DefaultListenAddress = "127.0.0.1";
        public const int DefaultListenPort = 3260;

        public bool ConfigPresent { get; set; }
        public bool StatePresent { get; set; }
        public string TargetIqn { get; set; } = DefaultTargetIqn;
        public string ListenAddress { get; set; } = DefaultListenAddress;
        public int ListenPort { get; set; } = DefaultListenPort;
        public HashSet<string> KnownIdentities { get; } = new(StringComparer.Ordinal);
        public List<string> CacheVolumes { get; } = new();
        public List<string> Warnings { get; } = new();

        public static string DataDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FlyDisk");
        public static string ConfigPath => Path.Combine(DataDirectory, "config.json");
        public static string StatePath => Path.Combine(DataDirectory, "state.json");
        public static string CrashLogPath => Path.Combine(DataDirectory, "crash.log");
        public static string DebugLogPath => Path.Combine(DataDirectory, "debug-security.log");
        public static string RescueLogPath => Path.Combine(DataDirectory, "rescue.log");

        public static RescueSettings Load()
        {
            var settings = new RescueSettings();

            if (File.Exists(ConfigPath))
            {
                settings.ConfigPresent = true;
                try
                {
                    ParseConfigJson(File.ReadAllText(ConfigPath), settings, settings.Warnings);
                }
                catch (Exception ex)
                {
                    settings.Warnings.Add($"读取 config.json 失败：{ex.Message}");
                }
            }

            if (File.Exists(StatePath))
            {
                settings.StatePresent = true;
                try
                {
                    ParseStateJson(File.ReadAllText(StatePath), settings, settings.Warnings);
                }
                catch (Exception ex)
                {
                    settings.Warnings.Add($"读取 state.json 失败：{ex.Message}");
                }
            }

            return settings;
        }

        internal static void ParseConfigJson(string json, RescueSettings settings, List<string> warnings)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(StripLeadingComments(json), new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                });
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    warnings.Add("config.json 顶层不是 JSON 对象");
                    return;
                }

                if (TryGetString(root, "TargetIqn", out string? iqn) && !string.IsNullOrWhiteSpace(iqn))
                    settings.TargetIqn = iqn.Trim();
                if (TryGetString(root, "ListenAddress", out string? address) && !string.IsNullOrWhiteSpace(address))
                    settings.ListenAddress = address.Trim();
                if (TryGetInt(root, "ListenPort", out int port) && port is >= 1 and <= 65535)
                    settings.ListenPort = port;

                if (TryGetArray(root, "L2Disks", out JsonElement l2Disks))
                {
                    foreach (JsonElement item in l2Disks.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (TryGetString(item, "DiskIdentity", out string? identity))
                            AddIdentity(settings, identity);
                        if (TryGetString(item, "CacheVolume", out string? volume))
                            AddCacheVolume(settings, volume);
                    }
                }

                if (TryGetArray(root, "DiskModes", out JsonElement diskModes))
                {
                    foreach (JsonElement item in diskModes.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (TryGetString(item, "DiskIdentity", out string? identity))
                            AddIdentity(settings, identity);
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"解析 config.json 失败：{ex.Message}");
            }
        }

        internal static void ParseStateJson(string json, RescueSettings settings, List<string> warnings)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(StripLeadingComments(json), new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                });
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    warnings.Add("state.json 顶层不是 JSON 对象");
                    return;
                }

                if (TryGetString(root, "PhysicalDiskIdentity", out string? single))
                    AddIdentity(settings, single);

                if (TryGetArray(root, "LastAcceleratedDiskIdentities", out JsonElement last))
                {
                    foreach (JsonElement item in last.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            AddIdentity(settings, item.GetString());
                    }
                }

                if (TryGetArray(root, "L2DiskSnapshots", out JsonElement snapshots))
                {
                    foreach (JsonElement item in snapshots.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        if (TryGetString(item, "DiskIdentity", out string? identity))
                            AddIdentity(settings, identity);
                        if (TryGetString(item, "CacheVolume", out string? volume))
                            AddCacheVolume(settings, volume);
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"解析 state.json 失败：{ex.Message}");
            }
        }

        private static void AddIdentity(RescueSettings settings, string? identity)
        {
            if (!string.IsNullOrWhiteSpace(identity)) settings.KnownIdentities.Add(identity.Trim());
        }

        private static void AddCacheVolume(RescueSettings settings, string? volume)
        {
            if (string.IsNullOrWhiteSpace(volume)) return;
            string normalized = NormalizeVolumeRoot(volume);
            if (normalized.Length == 0) return;
            if (!settings.CacheVolumes.Any(v => string.Equals(v, normalized, StringComparison.OrdinalIgnoreCase)))
                settings.CacheVolumes.Add(normalized);
        }

        private static bool TryGetString(JsonElement obj, string name, out string? value)
        {
            value = null;
            if (!obj.TryGetProperty(name, out JsonElement prop)) return false;
            if (prop.ValueKind == JsonValueKind.String)
            {
                value = prop.GetString();
                return value != null;
            }
            return false;
        }

        private static bool TryGetInt(JsonElement obj, string name, out int value)
        {
            value = 0;
            if (!obj.TryGetProperty(name, out JsonElement prop)) return false;
            return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value);
        }

        private static bool TryGetArray(JsonElement obj, string name, out JsonElement array)
        {
            array = default;
            if (!obj.TryGetProperty(name, out JsonElement prop)) return false;
            if (prop.ValueKind != JsonValueKind.Array) return false;
            array = prop;
            return true;
        }

        /// <summary>把 "E:" / "E:\" / "E" 规整成 "E:\"；非法返回空串</summary>
        internal static string NormalizeVolumeRoot(string? volume)
        {
            if (string.IsNullOrWhiteSpace(volume)) return string.Empty;
            string text = volume.Trim();
            if (text.Length == 0 || !char.IsLetter(text[0])) return string.Empty;
            if (text.Length > 1 && text[1] != ':') return string.Empty;
            if (text.Length > 2 && text[2] != '\\' && text[2] != '/') return string.Empty;
            if (text.Length > 3) return string.Empty;
            return char.ToUpperInvariant(text[0]) + ":\\";
        }

        /// <summary>跳过 state.json 顶部注释（与 StateService 同口径）</summary>
        internal static string StripLeadingComments(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            int index = 0;
            while (index < text.Length)
            {
                int lineEnd = text.IndexOf('\n', index);
                int next = lineEnd < 0 ? text.Length : lineEnd + 1;
                string line = (lineEnd < 0 ? text.Substring(index) : text.Substring(index, lineEnd - index)).Trim();
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) ||
                    line.StartsWith("#", StringComparison.Ordinal))
                {
                    index = next;
                    continue;
                }
                break;
            }
            return text.Substring(index);
        }

        /// <summary>
        /// 只读扫描 FlyDisk.Cache 下的 wb.journal。范围 = 配置/状态里登记过的缓存卷 + 当前已就绪的固定卷，
        /// 只扫每个卷根下 FlyDisk.Cache 的直接子目录（与主程序目录布局一致）。
        /// </summary>
        public RescueCacheScan ScanCaches()
        {
            var scan = new RescueCacheScan();
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string volume in CacheVolumes)
            {
                string root = NormalizeVolumeRoot(volume);
                if (root.Length > 0) roots.Add(root);
            }
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        string root = NormalizeVolumeRoot(drive.Name);
                        if (root.Length > 0) roots.Add(root);
                    }
                    catch
                    {
                        // 单个卷查状态失败不影响其它卷
                    }
                }
            }
            catch
            {
                // DriveInfo 枚举失败时仍使用已登记卷
            }

            foreach (string root in roots)
            {
                string cacheRoot = Path.Combine(root, "FlyDisk.Cache");
                if (!Directory.Exists(cacheRoot)) continue;
                try
                {
                    string[] directories = Directory.GetDirectories(cacheRoot);
                    scan.CacheDirectoryCount += directories.Length;
                    foreach (string directory in directories)
                    {
                        try
                        {
                            string[] cacheFiles = Directory.GetFiles(directory, "cache.dat", SearchOption.TopDirectoryOnly);
                            if (cacheFiles.Length > 0) scan.CacheFileCount++;
                            else if (File.Exists(Path.Combine(directory, "index.bin"))) scan.CacheFileCount++;

                            string journalPath = Path.Combine(directory, "wb.journal");
                            if (!File.Exists(journalPath)) continue;
                            var info = new FileInfo(journalPath);
                            long length = info.Length;
                            scan.Journals.Add(new RescueJournalInfo
                            {
                                Path = journalPath,
                                Length = length,
                                LastWriteTime = info.LastWriteTime,
                            });
                            // v1 文件头 32 B、v2 文件头 64 B；只有文件头视为空日志。
                            if (length > 64) scan.NonEmptyJournalCount++;
                            else scan.EmptyJournalCount++;
                        }
                        catch (Exception ex)
                        {
                            scan.Warnings.Add($"检查缓存目录 {directory} 失败：{ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    scan.Warnings.Add($"扫描缓存目录 {cacheRoot} 失败：{ex.Message}");
                }
            }

            return scan;
        }
    }
}
