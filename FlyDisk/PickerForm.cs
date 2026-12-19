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
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// **通用选择框**（左列表 + 右明细 + 确定/取消）：默认单选；「启动加速」的多选模式下每行带复选框。
    ///
    /// 五种用法共用这一个对话框（**按"模式"分，而不是各写一个**）：
    /// - **本地选盘**：列本机物理盘（不能加速的直接标注并禁止选择）；
    /// - **远程选盘**：列**对端磁盘**（配对成功后由对端现取一份最新的清单）；
    /// - **「校验 L2」选盘**：本地形态，选要校验哪块盘；
    /// - **「重新联机源盘」**：本地形态 + <c>offlineOnly: true</c>，只列脱机盘（见 后续待办.md 第十二节）；
    /// （多选形态已按单盘化减法移除。）
    ///
    /// 为什么**本地选盘每次点「启动加速」都要弹一次**（见 后续待办.md 第一节的"选盘时机"）：
    /// 用户改过配置后可能隔几天才点启动，很容易忘了当时选的是哪块盘；把选择动作放在启动的同一刻，
    /// 做到"所见即所选"。代价是每次启动多一次点击，收益是永不选错——而选错的后果是把用户那块盘
    /// **整盘脱机**（当场从系统里消失）。
    /// </summary>
    public sealed class PickerForm : ThemedForm
    {
        /// <summary>
        /// 信息区里的一行。<paramref name="IsError"/> = **会阻止启动**的硬拦原因：
        /// 它既是"渲染成红色"的依据，也是「确定」按钮能否使用的依据（有任意一条 ⇒ 不可用）。
        /// 这类行在文案上以 ❌ 开头（见 <c>selectDisk.reason.*</c>），但**判定不看字符**、只看这个标志。
        /// </summary>
        private readonly record struct DetailLine(string Text, bool IsError);

        /// <summary>列表里的一行（统一成同一种展示模型）</summary>
        private sealed class Entry
        {
            public string Text = string.Empty;
            public List<DetailLine> Detail = new();
            public bool Selectable = true;

            /// <summary>是否命中"上次选的那块盘"；排序前先记下，排序后再换算成列表下标</summary>
            public bool Preselect;

            public PhysicalDiskInfo? Local;
        }

        private readonly List<Entry> _entries = new();

        /// <summary>
        /// 承载分页文件（pagefile.sys）的物理盘号集合，用于拦下"拿分页文件所在盘去加速"——
        /// 整盘脱机会让内核换页失败、当场蓝屏（KERNEL_DATA_INPAGE_ERROR 0x7A）。
        /// **一次性算好**：<see cref="BlockReasons"/> 要对清单里每块盘判一次，若在循环里各调一次
        /// <see cref="PhysicalDiskHandle.GetPageFileDiskNumbers"/> 就成了"每块盘各扫一遍全机卷"的重复探测。
        /// </summary>
        private readonly HashSet<int> _pageFileDiskNumbers = new();

        /// <summary>列表为空时的文案键（远程形态与"只列脱机盘"各有各的空态说法）</summary>
        private string _emptyTextKey = "selectDisk.noDisks";

        private readonly ListBox _list = new();

        private readonly RichTextBox _detail = new();
        private readonly Button _ok = new();
        private readonly Button _cancel = new();

        /// <summary>占用查询模式：在信息区末尾补一行 Handle2 署名（信息区本身可滚动，不改布局）</summary>
        private bool _showCredit;

        /// <summary>确定按钮的文案键（默认 `common.ok`；占用查询用 `selectDisk.ok.occupy`）</summary>
        private string _okTextKey = "common.ok";

        /// <summary>正在加速的盘号（克隆盘），显示时追加 `(加速中)`</summary>
        private readonly HashSet<int> _acceleratedDiskNumbers = new();

        /// <summary>
        /// 信息区是否已经可以写入了（句柄就绪 + 主题上色完毕）。
        /// 构造期控件还没有句柄，`RichTextBox` 的选色 / 追加都落不下去，此时写只会得到错色或空内容；
        /// 所以第一屏推迟到 <see cref="OnLoad"/> 里渲染。见 <see cref="ShowDetail"/>。
        /// </summary>
        private bool _detailReady;

        /// <summary>本地形态：用户选定的本机磁盘；取消时为 null</summary>
        public PhysicalDiskInfo? SelectedDisk { get; private set; }

        /// <summary>【本地形态】</summary>
        /// <param name="disks">已枚举好的本机物理盘</param>
        /// <param name="identityToPreselect">上次选的那块盘的身份串，用于默认选中</param>
        /// <param name="offlineOnly">
        /// true = **只列脱机盘**，供「重新联机源盘」用。
        /// </param>
        /// <param name="l2CacheDiskNumber">
        /// 配置里 L2 缓存目录所在的那块盘（-1 = L2 未启用 / 没配 / 查不到）。
        /// 该盘会被标成不能加速——自己给自己加速是纯写放大，引擎启动时也会拒。
        /// </param>
        /// <param name="occupancyMode">
        /// true = **占用查询**：不做任何"能不能加速"的判定（占用查询本来就不是加速）。
        /// </param>
        public PickerForm(IReadOnlyList<PhysicalDiskInfo> disks, string identityToPreselect,
            bool offlineOnly = false, int l2CacheDiskNumber = -1,
            bool occupancyMode = false, string okTextKey = "common.ok",
            IReadOnlyCollection<int>? acceleratedDiskNumbers = null)
            : this(occupancyMode ? "selectDisk.title.occupy"
                   : offlineOnly ? "selectDisk.title.online" : "selectDisk.title.local")
        {
            _showCredit = occupancyMode;
            _okTextKey = okTextKey;
            _ok.Text = Locale.T(_okTextKey);
            if (acceleratedDiskNumbers != null)
            {
                foreach (int number in acceleratedDiskNumbers) _acceleratedDiskNumbers.Add(number);
            }
            _emptyTextKey = offlineOnly ? "selectDisk.noOfflineDisks" : "selectDisk.noLocalDisks";
            _pageFileDiskNumbers = PhysicalDiskHandle.GetPageFileDiskNumbers();
            bool showHints = !offlineOnly && !occupancyMode;

            for (int i = 0; i < disks.Count; i++)
            {
                PhysicalDiskInfo info = disks[i];
                if (offlineOnly && info.IsOnline) continue;

                List<string> baseReasons = showHints
                    ? BaseBlockReasons(info, _pageFileDiskNumbers)
                    : new List<string>();
                if (showHints && l2CacheDiskNumber >= 0 && info.DiskNumber == l2CacheDiskNumber)
                {
                    baseReasons.Add(Locale.T("selectDisk.reason.l2CacheDisk"));
                }

                List<DetailLine> detail = BuildLocalDetail(info, baseReasons, showAccelerationHints: showHints);
                if (offlineOnly)
                {
                    detail.Insert(Math.Min(1, detail.Count), new DetailLine(Locale.T("selectDisk.hint.online"), false));
                }
                bool preselect = identityToPreselect.Length > 0 &&
                    string.Equals(PhysicalDiskHandle.DescribeIdentity(info), identityToPreselect, StringComparison.Ordinal);
                _entries.Add(new Entry
                {
                    Local = info,
                    Selectable = !detail.Exists(line => line.IsError),
                    Text = DiskText.Wide(info)
                        + (_acceleratedDiskNumbers.Contains(info.DiskNumber)
                            ? Locale.T("selectDisk.item.accelerating")
                            : string.Empty),
                    Detail = detail,
                    Preselect = preselect,
                });
            }

            _entries.Sort(CompareEntries);
            int preselectIndex = -1;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Preselect) { preselectIndex = i; break; }
            }
            FinishFill(preselectIndex);
        }

        /// <summary>
        /// 选择框的排序键：**有盘符 → 无盘符 → 脱机**；同档内按首盘符字母升序，再按盘号。
        /// 盘符只是"用户认盘"的锚点：加速中的源盘没有盘符（整盘脱机），一律沉到最下面。
        /// </summary>
        private static int CompareEntries(Entry a, Entry b)
        {
            int rankA = EntryRank(a);
            int rankB = EntryRank(b);
            if (rankA != rankB) return rankA.CompareTo(rankB);

            string letterA = FirstDriveLetter(a);
            string letterB = FirstDriveLetter(b);
            int byLetter = string.Compare(letterA, letterB, StringComparison.OrdinalIgnoreCase);
            if (byLetter != 0) return byLetter;

            return (a.Local?.DiskNumber ?? int.MaxValue).CompareTo(b.Local?.DiskNumber ?? int.MaxValue);
        }

        private static int EntryRank(Entry entry)
        {
            if (entry.Local == null) return 3;                 // 远程形态不参与本地排序
            if (!entry.Local.IsOnline) return 2;               // 脱机沉底
            return entry.Local.DriveLetters.Count > 0 ? 0 : 1; // 有盘符的排最前
        }

        private static string FirstDriveLetter(Entry entry) =>
            entry.Local is { DriveLetters.Count: > 0 } local ? local.DriveLetters[0] : string.Empty;

        /// <summary>通用外壳：各模式只给标题。</summary>
        private PickerForm(string titleKey)
        {
            Text = Locale.T(titleKey);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 356);

            _list.Location = new Point(12, 12);
            _list.Size = new Size(536, 180);
            _list.IntegralHeight = false;
            // 条目不再走自绘换行（试过 DrawMode.OwnerDrawVariable 始终没折行，已放弃）：
            // 行内也不再拼"不能加速"的长尾巴，改由下方盘信息区顶部统一列 ❌ 原因，行本身保持一行放得下。
            _list.SelectedIndexChanged += (s, e) => UpdateSelection();
            _list.DoubleClick += (s, e) => { if (_ok.Enabled) Accept(); };

            // 信息区：只读、可滚动——"不能加速"的原因可能有好几条，超出高度的靠滚动看
            _detail.Location = new Point(12, 198);
            _detail.Size = new Size(536, 110);
            _detail.ReadOnly = true;
            _detail.ScrollBars = RichTextBoxScrollBars.Vertical;
            _detail.WordWrap = true;
            // 不要系统的边框（深色下 RichEdit 会把它画成白线）；主题上完之后在 OnLoad 里还要再按一次
            _detail.BorderStyle = BorderStyle.None;
            _detail.TabStop = false;

            _ok.Text = Locale.T(_okTextKey);
            _ok.Location = new Point(376, 316);
            _ok.Size = new Size(84, 28);
            _ok.Click += (s, e) => Accept();

            _cancel.Text = Locale.T("common.cancel");
            _cancel.Location = new Point(466, 316);
            _cancel.Size = new Size(84, 28);
            _cancel.DialogResult = DialogResult.Cancel;

            Controls.AddRange(new Control[] { _list, _detail, _ok, _cancel });
            AcceptButton = _ok;
            CancelButton = _cancel;
        }

        private void FinishFill(int preselect)
        {
            foreach (Entry entry in _entries) _list.Items.Add(entry.Text);

            if (_list.Items.Count == 0)
            {
                _ok.Enabled = false;   // 空态文案由 UpdateSelection 在 OnLoad 里补（见 _detailReady）
                return;
            }

            if (preselect >= 0)
            {
                _list.SelectedIndex = preselect;
            }
            else
            {
                int first = _entries.FindIndex(e => e.Selectable);
                _list.SelectedIndex = first >= 0 ? first : 0;
            }
            UpdateSelection();
        }

        /// <summary>
        /// 该盘**与其它已选盘无关**的固定拦截原因（本地化文案，逐条一行；空 = 可以）。
        ///
        /// 五条固定硬拦，**逐条独立判定、全部列出**（一块盘可能同时踩中好几条，例如本程序就装在系统盘上、
        /// 而系统盘又承载分页文件——用户需要一次看全"这块盘到底哪里不行"，而不是修好一条、重试、
        /// 再发现下一条）：
        /// - **只读**：做不了写透传；
        /// - **无稳定身份**：无法可靠区分同型号设备；
        /// - **系统盘**：整盘脱机等于把 Windows 送走；
        /// - **本程序所在盘**：整盘脱机会把本程序（连同配置/日志/L2 容器）一起送走；
        /// - **分页文件所在盘**：整盘脱机会让内核换页失败、当场蓝屏（KERNEL_DATA_INPAGE_ERROR 0x7A）。
        ///
        /// **L2 缓存所在盘**由构造函数按配置的缓存卷单独追加。
        /// 系统盘 / 程序盘 / 分页文件盘三者与引擎启动校验、L2 校验/修复共用
        /// <see cref="PhysicalDiskHandle.DescribeTargetDiskBlockReason"/> 的同一条判据
        /// （<paramref name="pageFileDiskNumbers"/> 由调用方一次性算好再传进来，避免逐盘重复全机扫描）。
        /// </summary>
        private static List<string> BaseBlockReasons(PhysicalDiskInfo info, HashSet<int> pageFileDiskNumbers)
        {
            var reasons = new List<string>();

            if (info.IsReadOnly) reasons.Add(Locale.T("selectDisk.reason.readOnly"));

            if (!PhysicalDiskHandle.HasStableIdentity(info))
                reasons.Add(Locale.T("selectDisk.reason.noStableIdentity"));

            int system = PhysicalDiskHandle.GetSystemDiskNumber();
            if (system >= 0 && info.DiskNumber == system)
                reasons.Add(Locale.T("selectDisk.reason.systemDisk"));

            int program = PhysicalDiskHandle.GetProgramDiskNumber();
            if (program >= 0 && info.DiskNumber == program)
                reasons.Add(Locale.T("selectDisk.reason.programDisk"));

            if (pageFileDiskNumbers.Contains(info.DiskNumber))
                reasons.Add(Locale.T("selectDisk.reason.pageFile"));

            return reasons;
        }

        /// <summary>
        /// 本地盘的明细行。**只有"会阻止启动"的硬拦原因标 <see cref="DetailLine.IsError"/>=true**
        /// （渲染成红色、并使「确定」不可用）；基本信息、⚠ 警示、状态提示一律是普通行，保持正文色。
        /// </summary>
        /// <param name="showAccelerationHints">
        /// 只有「启动加速」才显示"能不能加速 / 加速效果如何"的提示（可移动介质、有无搜寻惩罚）。
        /// 校验 L2 / 重新联机 / 占用查询都不加速，这些提示在那些场景里只是噪音。
        /// </param>
        private static List<DetailLine> BuildLocalDetail(PhysicalDiskInfo info, IReadOnlyList<string> blockReasons,
            bool showAccelerationHints)
        {
            var lines = new List<DetailLine>();

            // 第一行留给**基本信息**（字节/扇区、容量、序列号）：它是"这块盘是谁"的锚点，任何时候都要看得见。
            lines.Add(new DetailLine(Locale.T("selectDisk.detail.header",
                info.BytesPerSector,
                DiskText.Capacity(info.SizeBytes),
                info.SerialNumber.Length > 0 ? info.SerialNumber : Locale.T("selectDisk.serialNone")), false));

            // 不能加速的原因紧跟在基本信息之后（再往上顶会把基本信息挤出可视区）；
            // 它们就是"会阻止启动"的那几条，逐条标红
            foreach (string reason in blockReasons) lines.Add(new DetailLine(reason, true));

            if (!showAccelerationHints) return lines;

            if (info.RemovableMedia)
            {
                lines.Add(new DetailLine(Locale.T("selectDisk.detail.removable"), false));
            }
            // 机械盘/SSD 提示落在这里、而不是启动后的日志里：用户**选它的那一刻**就该看到
            //（本程序的收益来自机械盘；SSD 做块级缓存通常净亏——缓存读写会和源数据抢同一块盘）
            if (info.SeekPenaltyKnown && !info.IncursSeekPenalty)
            {
                lines.Add(new DetailLine(Locale.T("selectDisk.detail.noSeekPenalty"), false));
            }
            else if (!info.SeekPenaltyKnown)
            {
                lines.Add(new DetailLine(Locale.T("selectDisk.detail.seekUnknown"), false));
            }
            return lines;
        }

        /// <summary>
        /// 句柄就绪、主题上色之后才渲染信息区**第一屏**：构造期控件还没有句柄，
        /// `RichTextBox` 的选色 / 追加都落不下去（只会得到错色或空内容），所以统一推迟到这里。
        /// 「确定」的可用性不依赖它——构造期在 <see cref="FinishFill"/> 里就已经定好。
        /// </summary>
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            // 深色下 ThemeManager 会把输入框**强制**成 FixedSingle 边框（构造里设的 None 会被它盖掉），
            // 而 RichEdit 画这条边用的是系统"浅色应用"的颜色 ⇒ 深色底上就是一圈白线。
            // 信息区不要边框（与检查器那块只读文本框观感一致），所以在主题上完之后按回 None。
            // **顺序要紧**：改 BorderStyle 会重建控件句柄，必须排在 ApplyDetailScrollbarTheme 之前，
            // 否则刚设好的深色滚动条会被新建的句柄丢掉。
            _detail.BorderStyle = BorderStyle.None;

            ApplyDetailScrollbarTheme();   // 句柄此时已就绪：深色下把原生滚动条也切深
            _detailReady = true;
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            int index = _list.SelectedIndex;
            bool hasSelection = index >= 0 && index < _entries.Count;

            if (!hasSelection)
            {
                _ok.Enabled = false;
                if (_detailReady) ShowDetail(new List<DetailLine> { new(Locale.T(_emptyTextKey), false) });
                return;
            }

            Entry entry = _entries[index];
            _ok.Enabled = entry.Selectable;
            if (_detailReady) ShowDetail(entry.Detail);
        }

        /// <summary>
        /// 把明细行刷进信息区：<see cref="DetailLine.IsError"/> 的行用告警红，其余用正文色（⚠ 警示保持原色）；
        /// 刷完把滚动位置**复位到顶部**，否则切到下一块盘会停在上一块盘的滚动位置。
        /// **只在句柄就绪之后调用**（见 <see cref="_detailReady"/>）。
        /// </summary>
        private void ShowDetail(IReadOnlyList<DetailLine> lines)
        {
            Color error = ThemeManager.Palette.DangerText;
            Color normal = ThemeManager.InputTextColor;

            _detail.Clear();
            for (int i = 0; i < lines.Count; i++)
            {
                _detail.SelectionColor = lines[i].IsError ? error : normal;
                _detail.AppendText(lines[i].Text);
                if (i < lines.Count - 1) _detail.AppendText("\n");
            }

            // 占用查询：信息区本身可滚动，署名直接追加在末尾，不动任何布局
            if (_showCredit)
            {
                _detail.SelectionColor = normal;
                _detail.AppendText("\n\n");
                _detail.AppendText(Locale.T("occupy.credit"));
            }

            // Clear() 会把段落格式也重置回默认，所以每次渲染都得重新收紧行距
            TightenDetailLineSpacing();

            // 滚动位置复位到顶部，否则切到下一块盘会停在上一块盘的滚动位置
            _detail.SelectionLength = 0;
            _detail.SelectionStart = 0;
            _detail.ScrollToCaret();
        }

        /// <summary>
        /// 收紧信息区行距。RichEdit 默认按字体的**单倍行距**排（含行间留白），中文下明显偏松；
        /// 这里压到**字身框高度**（ascent + descent，不含行间留白）再留 <see cref="DetailLineSpacingSlack"/> 余量。
        /// 这是"不裁字"前提下的最小值——比它再小就会把上下笔画切掉。
        /// 只压行距、不动字号。必须在下文 <see cref="ShowDetail"/> 渲染完之后调用（`Clear()` 会重置段落格式）；
        /// 会把选区拉到全文，**调用方负责复位**。
        /// </summary>
        private void TightenDetailLineSpacing()
        {
            Font font = _detail.Font;
            FontFamily family = font.FontFamily;
            // 字体内部用"设计单位"记字身框，换算成磅要除以 em：字身框(设计单位) / em × 字号
            float cellPoints = (family.GetCellAscent(font.Style) + family.GetCellDescent(font.Style))
                               * font.SizeInPoints / family.GetEmHeight(font.Style);

            var format = new PARAFORMAT2
            {
                cbSize = Marshal.SizeOf<PARAFORMAT2>(),
                dwMask = PFM_LINESPACING,
                // ByValArray 必须给足 32 个元素，否则封送时会抛
                rgxTabs = new int[32],
                dyLineSpacing = (int)Math.Round(cellPoints * 20 * DetailLineSpacingSlack),   // 磅 → twips
                bLineSpacingRule = LineSpacingExactly,
            };

            _detail.SelectAll();
            SendMessage(_detail.Handle, EM_SETPARAFORMAT, IntPtr.Zero, ref format);
        }

        /// <summary>
        /// 深色下把信息区的**原生滚动条**也切成深色。
        /// 系统不知道本程序是深色应用，默认给控件画的是浅色滚动条——在深色底上就是一道白条。
        /// <c>DarkMode_Explorer</c> 需要 Windows 10 1809+；浅色主题下不必调（默认就是浅色）。
        /// </summary>
        private void ApplyDetailScrollbarTheme()
        {
            if (ThemeManager.IsDark) SetWindowTheme(_detail.Handle, "DarkMode_Explorer", null);
        }

        private void Accept()
        {
            int index = _list.SelectedIndex;
            if (index < 0 || index >= _entries.Count || !_entries[index].Selectable) return;

            SelectedDisk = _entries[index].Local;
            DialogResult = DialogResult.OK;
            Close();
        }

        /// <summary>行距在"字身框"之上再留的余量：吸收取整误差与 CJK 字形的出框外溢</summary>
        private const double DetailLineSpacingSlack = 1.05;

        #region Win32（行距 + 深色滚动条）
        // 这两件事都没有托管 API：
        // ① 行距：RichEdit 只认 PARAFORMAT2，得走 EM_SETPARAFORMAT；
        // ② 滚动条：系统按"浅色应用"给控件画**原生**滚动条，得用 SetWindowTheme 切到深色变体。

        private const int EM_SETPARAFORMAT = 0x0447;      // WM_USER + 71
        private const uint PFM_LINESPACING = 0x00000100;
        private const byte LineSpacingExactly = 4;        // dyLineSpacing 的单位是 twips，按"精确行高"用

        /// <summary>Richedit.h 的 PARAFORMAT2。**字段顺序与尺寸必须与 SDK 一致**，否则 RichEdit 会读错。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct PARAFORMAT2
        {
            public int cbSize;
            public uint dwMask;
            public short wNumbering;
            public short wReserved;
            public int dxStartIndent;
            public int dxRightIndent;
            public int dxOffset;
            public short wAlignment;
            public short cTabCount;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public int[] rgxTabs;
            public int dySpaceBefore;
            public int dySpaceAfter;
            public int dyLineSpacing;
            public short sStyle;
            public byte bLineSpacingRule;
            public byte bOutlineLevel;
            public short wShadingWeight;
            public short wShadingStyle;
            public short wNumberingStart;
            public short wNumberingStyle;
            public short wNumberingTab;
            public short wBorderSpace;
            public short wBorderWidth;
            public short wBorders;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref PARAFORMAT2 lParam);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string? pszSubIdList);
        #endregion
    }
}
