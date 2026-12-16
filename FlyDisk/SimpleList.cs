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
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using FlyDisk.Theming;

namespace FlyDisk
{
    /// <summary>
    /// 占用查询结果窗的只读行列表（2026-12-11）。不显示复选框，点一行选中一项。
    /// </summary>
    public sealed class SimpleList : FlowLayoutPanel
    {
        private sealed class Row
        {
            public AntdUI.Panel Panel = null!;
            public AntdUI.Label Label = null!;
        }

        private readonly List<Row> _rows = new();
        private int _selectedIndex = -1;

        public event EventHandler? SelectedIndexChanged;

        public SimpleList()
        {
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoScroll = true;
            BackColor = Color.Transparent;
            Padding = new Padding(0, 0, 6, 0);
            TabStop = false;
        }

        public int Count => _rows.Count;

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                if (value < -1 || value >= _rows.Count) value = -1;
                if (_selectedIndex == value) return;
                _selectedIndex = value;
                StyleRows();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Add(string text)
        {
            int index = _rows.Count;
            var panel = new AntdUI.Panel
            {
                Height = (int)Math.Round(52 * Math.Max(96, DeviceDpi) / 96.0),
                Width = Math.Max(240, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 16),
                Margin = new Padding(0, 0, 0, 6),
                Radius = UIThemeHelper.ControlRadius,
                BorderWidth = 1f,
                BackColor = ThemeManager.Palette.CardBg,
                Tag = "ui:card",
            };
            var label = new AntdUI.Label
            {
                Dock = DockStyle.Fill,
                Text = text,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 8, 0),
                BackColor = Color.Transparent,
            };
            panel.Controls.Add(label);
            panel.Click += (s, e) => SelectedIndex = index;
            label.Click += (s, e) => SelectedIndex = index;
            _rows.Add(new Row { Panel = panel, Label = label });
            Controls.Add(panel);
        }

        public void ClearItems()
        {
            _selectedIndex = -1;
            foreach (Row row in _rows)
            {
                Controls.Remove(row.Panel);
                row.Panel.Dispose();
            }
            _rows.Clear();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            int width = Math.Max(240, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 16);
            foreach (Row row in _rows) row.Panel.Width = width;
        }

        private void StyleRows()
        {
            ThemePalette p = ThemeManager.Palette;
            for (int i = 0; i < _rows.Count; i++)
            {
                Row row = _rows[i];
                bool selected = i == _selectedIndex;
                row.Panel.BackColor = selected ? p.AccentSoft : p.CardBg;
                row.Panel.Back = selected ? p.AccentSoft : p.CardBg;
                row.Panel.BorderColor = selected ? p.Accent : p.Border;
            }
        }
    }
}
