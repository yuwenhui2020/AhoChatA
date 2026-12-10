// ============================================================
// 设备信息卡片（聊天里的 devicecard 气泡）
//
// 一台设备在 mesh 频道里固定占一张卡：设备名 / IP / 平台 + 若干指标行。
// 数据来自本机或对端每 3 秒发出的 op=patch 帧（字段与 PC 端完全一致），
// 由 ChatActivity 按消息 id 找到这张卡后调 Apply() 原地刷新，不新增气泡。
//
// 行是按「有没有这项数据」动态显示的：
//   · 手机卡：CPU / 内存 / 网络 / 电量 / 运行
//   · 电脑卡：另外还有 GPU / 温度 / 磁盘
// 某台设备报过某项之后就一直保留那一行（值暂时取不到显示 --），
// 避免速率类指标偶发读不到时行忽隐忽现、卡片高度反复跳动。
//
// 视觉上刻意与 PC 端保持一致：同样的标签顺序、同样的分档配色、
// 同样的「标签靠左 / 数值靠右 / 下面一条细进度条」。
// 进度条是自己用 track + fill 拼的，不用 ProgressBar：
// 各家 ROM 对 ProgressBarStyleHorizontal 的默认轨道、圆角、粗细改得太多，自绘才稳定。
// ============================================================
using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;

namespace AhoChatA
{
    internal sealed class DeviceCardView : LinearLayout
    {
        private readonly Context _ctx;
        private readonly float _density;
        private readonly bool _night;

        private readonly int _accent, _textMain, _textSub, _line, _green, _orange, _red;
        private readonly int _trackColor, _surface;

        private readonly TextView _name, _sub, _badge;
        private readonly LinearLayout _rows;

        /// <summary>已经在这台设备上见过的指标名（见文件头说明）。</summary>
        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);

        private sealed class Row
        {
            public LinearLayout Root;
            public TextView Label;
            public TextView Value;
            public LinearLayout Track;
            public View Fill;
            public View Spacer;
        }

        private readonly Dictionary<string, Row> _rowsMap = new Dictionary<string, Row>(StringComparer.Ordinal);

        // 分档配色 + 电量绿，建一次复用
        private readonly Drawable _barAccent, _barOrange, _barRed, _barGreen;

        private int Dp(int v) => (int)(v * _density + 0.5f);

        public DeviceCardView(Context ctx, IDictionary<string, object> msg) : base(ctx)
        {
            _ctx = ctx;
            _density = Resources.DisplayMetrics.Density;
            var palette = IosStyle.Colors(ctx);
            _night = palette.Night;

            _accent = palette.Accent;
            _textMain = palette.Text;
            _textSub = palette.Secondary;
            _line = palette.Separator;
            _green = unchecked((int)0xFF34C759);
            _orange = unchecked((int)0xFFE8A33D);
            _red = unchecked((int)0xFFFF3B30);
            _surface = palette.Surface;
            _trackColor = _night ? unchecked((int)0xFF2C2C2E) : unchecked((int)0xFFECEFF3);

            _barAccent = IosStyle.Rounded(ctx, _accent, 1.5f);
            _barOrange = IosStyle.Rounded(ctx, _orange, 1.5f);
            _barRed = IosStyle.Rounded(ctx, _red, 1.5f);
            _barGreen = IosStyle.Rounded(ctx, _green, 1.5f);

            Orientation = Orientation.Vertical;
            SetPadding(Dp(12), Dp(10), Dp(12), Dp(8));

            var bg = IosStyle.Rounded(ctx, _surface, 14f);
            bg.SetStroke(Dp(1), new Color(_line));
            Background = bg;
            Elevation = Dp(1);

            /* 顶部：设备名 + 平台徽标 / IP · 型号 */
            var head = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
            head.SetGravity(GravityFlags.Top);
            AddView(head);

            var info = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
            info.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 1f);
            _name = new TextView(ctx) { TextSize = 14 };
            _name.SetTextColor(new Color(_textMain));
            _name.SetSingleLine(true);
            _name.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            _sub = new TextView(ctx) { TextSize = 11 };
            _sub.SetTextColor(new Color(_textSub));
            _sub.SetSingleLine(true);
            _sub.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            _sub.SetPadding(0, Dp(1), 0, 0);
            info.AddView(_name);
            info.AddView(_sub);
            head.AddView(info);

            _badge = new TextView(ctx) { TextSize = 9, Gravity = GravityFlags.Center };
            _badge.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
            _badge.LayoutParameters = new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(6) };
            head.AddView(_badge);

            /* 分隔线 */
            var sep = new View(ctx);
            sep.SetBackgroundColor(new Color(_line));
            AddView(sep, new LinearLayout.LayoutParams(-1, 1) { TopMargin = Dp(8), BottomMargin = Dp(2) });

            _rows = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
            AddView(_rows);

            // 按固定顺序预建所有指标行（默认隐藏）：后到的数据只改文字与可见性，
            // 不会把新行追加到末尾打乱阅读顺序。
            foreach (var key in new[] { "CPU", "MEM", "GPU", "TEMP", "DISK", "NET", "BAT", "UP" })
            {
                var r = EnsureRow(key);
                r.Root.Visibility = ViewStates.Gone;
            }

            Apply(msg);
        }

        /// <summary>用新的消息体刷新这张卡片（每 3 秒一次 patch 都走这里）。</summary>
        public void Apply(IDictionary<string, object> msg)
        {
            if (msg == null) return;

            var dev = Msg.Str(msg, "dev");
            _name.Text = string.IsNullOrEmpty(dev) ? L10n.T("设备") : dev;

            var ip = Msg.Str(msg, "ip");
            var model = Msg.Str(msg, "model");
            var sub = string.IsNullOrEmpty(ip) ? L10n.T("局域网设备") : ip;
            if (!string.IsNullOrEmpty(model)) sub += " · " + model;
            _sub.Text = sub;

            var os = Msg.Str(msg, "os") ?? "";
            var badge = os.Equals("windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
                : os.Equals("android", StringComparison.OrdinalIgnoreCase) ? "Android" : "";
            if (string.IsNullOrEmpty(badge))
            {
                _badge.Visibility = ViewStates.Gone;
            }
            else
            {
                bool android = badge == "Android";
                _badge.Visibility = ViewStates.Visible;
                _badge.Text = badge;
                var bbg = new GradientDrawable();
                bbg.SetCornerRadius(Dp(8));
                // 夜间用低透明度色：在深色卡面上才不会糊成一块亮斑
                bbg.SetColor(_night
                    ? (android ? unchecked((int)0x3334C759) : unchecked((int)0x330A84FF))
                    : (android ? unchecked((int)0xFFE7F9EB) : unchecked((int)0xFFE8F1FF)));
                _badge.Background = bbg;
                _badge.SetTextColor(new Color(_night
                    ? (android ? unchecked((int)0xFF4ADE80) : unchecked((int)0xFF5AC8FA))
                    : (android ? unchecked((int)0xFF12A05C) : unchecked((int)0xFF007AFF))));
            }

            double cpu = Num(msg, "cpu");
            double mem = Num(msg, "mem");
            long memUsed = (long)Num(msg, "memUsed");
            long memTotal = (long)Num(msg, "memTotal");
            string memText = DeviceMetrics.FormatPct(mem);
            if (memUsed > 0 && memTotal > 0)
                memText += "（" + DeviceMetrics.FormatBytes(memUsed) + " / " + DeviceMetrics.FormatBytes(memTotal) + "）";

            SetRow("CPU", L10n.T("CPU"), DeviceMetrics.FormatPct(cpu), cpu);
            SetRow("MEM", L10n.T("内存"), memText, mem);

            double gpu = Num(msg, "gpu");
            SetRowLazy("GPU", "GPU", gpu, DeviceMetrics.FormatPct(gpu), gpu, 0);

            double temp = Num(msg, "temp");
            SetRowLazy("TEMP", L10n.T("温度"), temp, temp > 0
                ? temp.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " ℃"
                : "--", -1, temp >= 85 ? _red : (temp >= 70 ? _orange : 0));

            double diskR = Num(msg, "diskR");
            double diskW = Num(msg, "diskW");
            bool diskKnown = diskR >= 0 || diskW >= 0;
            SetRowLazy("DISK", L10n.T("磁盘"), diskKnown ? 1 : -1,
                diskKnown
                    ? L10n.T("读") + " " + DeviceMetrics.FormatRate(diskR) + " · " + L10n.T("写") + " " + DeviceMetrics.FormatRate(diskW)
                    : "--", -1, 0);

            var net = "↑ " + DeviceMetrics.FormatRate(Num(msg, "netUp")) + "   ↓ " + DeviceMetrics.FormatRate(Num(msg, "netDown"));
            SetRow("NET", L10n.T("网络"), net, -1);

            int bat = (int)Num(msg, "battery", -1);
            SetRowLazy("BAT", L10n.T("电量"), bat, bat < 0
                ? "--"
                : bat + "%" + (Msg.Bool(msg, "charging") ? L10n.T("（充电中）") : ""), bat, 0);

            long up = (long)Num(msg, "uptime");
            SetRow("UP", L10n.T("运行"), up > 0 ? DeviceMetrics.FormatUptime(up) : "--", -1);
        }

        /// <summary>写一行恒定存在的指标（CPU/内存/网络/运行）；值取不到就显示 --，行本身不消失。</summary>
        private void SetRow(string key, string label, string value, double pct)
            => SetRowLazy(key, label, 1, value, pct, 0);

        /// <summary>
        /// hasData &gt;= 0 表示「这台设备报过这一项」，会记住它：之后即使某一拍没有值，
        /// 这一行也继续在（显示 --），避免卡片高度一跳一跳。
        /// valueColor 传 0 表示用正常文字色（温度过高时传橙/红）。
        /// </summary>
        private void SetRowLazy(string key, string label, double hasData, string text, double pct, int valueColor)
        {
            if (hasData >= 0) _seen.Add(key);
            bool known = hasData >= 0 || _seen.Contains(key);
            if (!known && pct < 0) { Hide(key); return; }

            Row row = EnsureRow(key);
            row.Root.Visibility = ViewStates.Visible;
            row.Label.Text = label;
            row.Value.Text = string.IsNullOrEmpty(text) ? "--" : text;
            row.Value.SetTextColor(new Color(valueColor != 0 ? valueColor : _textMain));

            if (pct >= 0)
            {
                row.Track.Visibility = ViewStates.Visible;
                // 带条的行下面收紧一点，这样和不带条的行看起来间距一致
                row.Root.SetPadding(0, Dp(4), 0, Dp(1));
                int p = (int)Math.Round(Math.Max(0, Math.Min(100, pct)));
                row.Fill.LayoutParameters = new LinearLayout.LayoutParams(0, -1, p);
                row.Spacer.LayoutParameters = new LinearLayout.LayoutParams(0, -1, 100 - p);
                row.Fill.Background = BarDrawable(key, pct);
            }
            else
            {
                row.Track.Visibility = ViewStates.Gone;
                row.Root.SetPadding(0, Dp(4), 0, Dp(6));
            }
        }

        private void Hide(string key)
        {
            if (_rowsMap.TryGetValue(key, out var row) && row != null)
                row.Root.Visibility = ViewStates.Gone;
        }

        /// <summary>占用条的颜色分档：电量越高越好（绿）；CPU/内存/GPU 越高越紧张（蓝→橙→红）。</summary>
        private Drawable BarDrawable(string key, double pct)
        {
            if (key == "BAT") return _barGreen;
            if (pct >= 85) return _barRed;
            if (pct >= 60) return _barOrange;
            return _barAccent;
        }

        private Row EnsureRow(string key)
        {
            if (_rowsMap.TryGetValue(key, out var hit) && hit != null) return hit;

            var root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
            root.SetPadding(0, Dp(4), 0, Dp(6));

            var line = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            line.SetGravity(GravityFlags.CenterVertical);

            var label = new TextView(_ctx) { TextSize = 11 };
            label.SetTextColor(new Color(_textSub));
            label.LayoutParameters = new LinearLayout.LayoutParams(Dp(46), -2);
            line.AddView(label);

            var value = new TextView(_ctx) { TextSize = 11, Gravity = GravityFlags.Right };
            value.SetTextColor(new Color(_textMain));
            value.SetSingleLine(true);
            value.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            value.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 1f);
            line.AddView(value);
            root.AddView(line);

            // 细进度条：外层 track（圆角、浅底色）+ 两个按权重分配宽度的子 View
            var track = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            track.Background = IosStyle.Rounded(_ctx, _trackColor, 1.5f);
            try
            {
                if (Android.OS.Build.VERSION.SdkInt >= Android.OS.BuildVersionCodes.Lollipop)
                    track.ClipToOutline = true;
            }
            catch { }

            var fill = new View(_ctx) { Background = _barAccent };
            track.AddView(fill, new LinearLayout.LayoutParams(0, -1, 50f));

            var spacer = new View(_ctx);
            track.AddView(spacer, new LinearLayout.LayoutParams(0, -1, 50f));

            root.AddView(track, new LinearLayout.LayoutParams(-1, Dp(3)) { TopMargin = Dp(3) });

            _rows.AddView(root, new LinearLayout.LayoutParams(-1, -2));
            var row = new Row { Root = root, Label = label, Value = value, Track = track, Fill = fill, Spacer = spacer };
            _rowsMap[key] = row;
            return row;
        }

        /// <summary>读数值字段；缺失返回 -1（与 PC 端「取不到」的约定一致）。</summary>
        private static double Num(IDictionary<string, object> msg, string key, double def = -1)
        {
            try
            {
                if (msg == null || !msg.ContainsKey(key)) return def;
                var v = msg[key];
                if (v == null) return def;
                if (v is double d) return d;
                if (v is float f) return f;
                if (v is long l) return l;
                if (v is int i) return i;
                double outv;
                return double.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
                    System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out outv)
                    ? outv : def;
            }
            catch { return def; }
        }
    }
}
