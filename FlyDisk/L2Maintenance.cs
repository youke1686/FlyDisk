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
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;

namespace FlyDisk
{
    /// <summary>
    /// L2 缓存文件的维护动作：清空单份缓存、启动期处理旧布局 / 旧格式账本。
    /// </summary>
    internal static class L2Maintenance
    {
        /// <summary>
        /// **清空一份缓存**（只删容器与索引；目录里若还有 <c>wb.journal</c> 则保留，目录也保留）。
        /// 安全闸：复用引擎持有的那把单实例锁（以 <c>FileShare.None</c> 打开）；拿不到就如实报错。
        /// </summary>
        public static bool TryClear(L2CacheInfo cache, out string error)
        {
            error = string.Empty;

            try
            {
                using (new FileStream(cache.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    if (File.Exists(cache.ContainerPath)) File.Delete(cache.ContainerPath);
                    if (File.Exists(cache.IndexPath)) File.Delete(cache.IndexPath);
                    // W8.2-1：**绝不删除/修改 wb.journal**（它不属于“可清空的缓存内容”）。
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = Locale.T("l2m.inUse", ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                error = Locale.T("l2m.clearFailed", ex.Message);
                return false;
            }

            try
            {
                if (File.Exists(cache.LockPath)) File.Delete(cache.LockPath);
                Directory.Delete(cache.Directory);
            }
            catch (Exception ex) { LogService.DebugFile($"清空 L2：删除空目录 {cache.Directory} 失败（无害）：{ex.Message}"); }

            LogService.DebugFile($"已清空 L2 缓存内容（容器/索引）{cache.Directory}" +
                                 (File.Exists(Path.Combine(cache.Directory, WriteBackJournal.FileName))
                                     ? "；wb.journal 已按 W8.2-1 保留" : ""));
            return true;
        }

        /// <summary>
        /// 软件启动时处理**旧布局**（`&lt;卷根&gt;\FlyDisk.Cache\cache.dat|index.bin`）：
        /// 发现就询问是否删除；「否」= 退出；删除失败只报错、不拦启动。
        /// </summary>
        public static bool PromptRemoveLegacyCaches(DiskConfig config)
        {
            List<string> dirs;
            try
            {
                dirs = SsdCacheService.FindLegacyCacheDirectories();
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"旧 L2 缓存探测失败（按没有处理）：{ex.Message}");
                return true;
            }

            if (dirs.Count == 0) return true;

            string list = string.Join(Environment.NewLine, dirs);
            int legacyChoice = Dialogs.Choose(null, Locale.T("dialog.legacyL2Found"),
                Locale.T("main.msg.legacyL2Found", list),
                Locale.T("l2.choose.deleteAndStart"), Locale.T("l2.choose.exit"));

            if (legacyChoice != 0) return false;

            var failed = new List<string>();
            foreach (string dir in dirs)
            {
                L2CacheInfo cache = SsdCacheService.DescribeL2Cache(dir, config);
                if (!TryClear(cache, out string error))
                {
                    failed.Add($"{dir}{Environment.NewLine}  {error}");
                }
            }

            if (failed.Count > 0)
            {
                LogService.DebugFile($"删除旧 L2 缓存失败：{string.Join(" | ", failed)}");
                Dialogs.Fail(null, Locale.T("dialog.fail.deleteLegacyL2"),
                    Locale.T("main.msg.legacyL2DeleteFailed",
                        string.Join(Environment.NewLine + Environment.NewLine, failed)));
            }
            else
            {
                LogService.DebugFile($"已删除旧 L2 缓存：{list}");
            }

            return true;
        }

        /// <summary>
        /// 启动时处理**旧版本格式**的 L2 账本：不迁移，直接问「清空 / 退出」；清空失败 = 退出程序。
        /// </summary>
        public static bool PromptRemoveIncompatibleLedgers(DiskConfig config)
        {
            List<L2CacheInfo> dirs;
            try
            {
                dirs = SsdCacheService.DescribeAllL2Caches(config)
                    .FindAll(c => c.Status == L2LedgerStatus.Incompatible);
            }
            catch (Exception ex)
            {
                LogService.DebugFile($"旧版本 L2 账本探测失败（按没有处理）：{ex.Message}");
                return true;
            }

            if (dirs.Count == 0) return true;

            string list = string.Join(Environment.NewLine, dirs.ConvertAll(d => d.Directory));
            int choice = Dialogs.Choose(null, Locale.T("dialog.incompatibleL2Found"),
                Locale.T("main.msg.incompatibleL2Found", list),
                Locale.T("l2.choose.clearAndStart"), Locale.T("l2.choose.exit"));

            if (choice != 0) return false;

            var failed = new List<string>();
            foreach (L2CacheInfo cache in dirs)
            {
                if (!TryClear(cache, out string error))
                {
                    failed.Add($"{cache.Directory}{Environment.NewLine}  {error}");
                }
            }

            if (failed.Count > 0)
            {
                LogService.DebugFile($"清空旧版本 L2 缓存失败：{string.Join(" | ", failed)}");
                Dialogs.Fail(null, Locale.T("dialog.fail.deleteLegacyL2"),
                    Locale.T("main.msg.incompatibleL2DeleteFailed",
                        string.Join(Environment.NewLine + Environment.NewLine, failed)));
                return false;
            }

            LogService.DebugFile($"已清空旧版本 L2 缓存：{list}");
            return true;
        }
    }
}
