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
// 新增（2026-12-09，施工计划第 2 批）：主页底部「机械硬盘小知识」的轮换逻辑。

using System;
using System.Collections.Generic;
using System.Linq;
using FlyDisk.Localization;
using FlyDisk.Models;

namespace FlyDisk
{
    /// <summary>
    /// 主页底部「机械硬盘小知识」的轮换器（需求 5：每条展示 60 秒、**只有软件在前台时才切换**）。
    ///
    /// **为什么抽成纯类**：轮换规则（60 s / 前台判定 / 随机起点 / 循环）要用单元测试直接盯，
    /// 不应该埋在 Form1 的 Timer 回调里。界面层只负责每秒调一次 <see cref="Tick"/> 把结果画出来。
    ///
    /// 前台判定由调用方给（<c>Form.ActiveForm != null</c>）：**不在前台时钟直接归零**——
    /// 这样切回前台后能看满 60 秒，而不是回来就跳一条。
    /// </summary>
    public sealed class TriviaRotation
    {
        /// <summary>每条展示时长（秒）</summary>
        public const int SecondsPerItem = 60;

        private readonly string[] _items;
        private readonly Random _random;
        private int _index;
        private double _elapsedSeconds;

        public TriviaRotation(IEnumerable<string>? items, Random? random = null)
        {
            _items = items?.Where(item => !string.IsNullOrWhiteSpace(item)).ToArray() ?? Array.Empty<string>();
            _random = random ?? Random.Shared;
            // 随机起点：每次开机不是都从第一条开始（否则用户永远只看到前几条）
            _index = _items.Length > 0 ? _random.Next(_items.Length) : 0;
        }

        /// <summary>条目数（0 = 素材没装进来，界面应整块隐藏）</summary>
        public int Count => _items.Length;

        /// <summary>当前条目下标</summary>
        public int CurrentIndex => _index;

        /// <summary>当前应显示的文本（没有条目时为空串）</summary>
        public string Current => _items.Length == 0 ? string.Empty : _items[_index];

        /// <summary>
        /// 每秒调一次。<paramref name="isForeground"/> = 本软件此刻是否在前台。
        /// 返回当前应显示的文本；恰好跨过 60 秒时已经切到下一条。
        /// </summary>
        public string Tick(bool isForeground)
        {
            if (_items.Length <= 1) return Current;

            if (!isForeground)
            {
                // 不在前台：不计时（切回前台重新积满 60 秒）
                _elapsedSeconds = 0;
                return Current;
            }

            _elapsedSeconds += 1;
            if (_elapsedSeconds < SecondsPerItem) return Current;

            _elapsedSeconds = 0;
            _index = NextIndex(_index);
            return Current;
        }

        /// <summary>立刻切到下一条（测试 / 将来做「下一条」按钮用）</summary>
        public string ForceNext()
        {
            if (_items.Length <= 1) return Current;
            _elapsedSeconds = 0;
            _index = NextIndex(_index);
            return Current;
        }

        private int NextIndex(int index) => (index + 1) % _items.Length;

        /// <summary>
        /// 从语言字典里取素材：<c>trivia.list</c> 是一条长字符串，条目之间用一行 <c>---</c> 分隔
        /// （20 条文案塞进一个键，避免 JSON 里堆 20 个几乎同名的键）。
        /// </summary>
        public static string[] LoadFromLocale()
        {
            string raw = Locale.T("trivia.list");
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();

            string[] parts = raw.Replace("\r\n", "\n").Split('\n');
            var items = new List<string>();
            var current = new System.Text.StringBuilder();

            foreach (string line in parts)
            {
                if (line.Trim() == "---")
                {
                    AddItem(items, current);
                    continue;
                }
                if (current.Length > 0) current.Append(' ');
                current.Append(line.Trim());
            }
            AddItem(items, current);

            return items.ToArray();
        }

        private static void AddItem(List<string> items, System.Text.StringBuilder current)
        {
            string text = current.ToString().Trim();
            current.Clear();
            if (text.Length > 0) items.Add(text);
        }

        /// <summary>
        /// 是否该显示这一块：配置开着 且 素材非空。
        /// </summary>
        public static bool ShouldShow(DiskConfig? config)
            => config == null || (config.ShowTrivia && LoadFromLocale().Length > 0);
    }
}
