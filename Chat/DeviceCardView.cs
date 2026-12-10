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
// 所以同一套控件同时画两种设备的卡，不会出现一片「--」的空行。
// ============================================================
using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.OS;
using Android.Widget;

namespace AhoChatA
{
    internal sealed class DeviceCardView : LinearLayout
    {
        private readonly int _accent, _textMain, _textSub, _line, _green, _orange, _red;
        private readonly float _density;

        private readonly TextView _name, _sub, _badge;
        private readonly LinearLayout _rows;

        private sealed class Row
        {
            public LinearLayout Root;
            public TextView Label;
            public TextView Value;
            public ProgressBar Bar;
        }

        private readonly Dictionary<string, Row> _rowsMap = new Dictionary<string, Row>(StringComparer.Ordinal);

        private int Dp(int v) => (int)(v * _density);

        public DeviceCardView(Context ctx, IDictionary<string, object> msg) : base(ctx)
        {
            _density = Resources.DisplayMetrics.Density;
            _accent = IosStyle.Accent;
            _textMain = IosStyle.Text;
            _textSub = IosStyle.Secondary;
            _line = IosStyle.Separator;
            _green = unchecked((int)0xFF12A05C);
            _orange = unchecked((int)0xFFE08A00);
            _red = unchecked((int)0xFFD9534F);

            Orientation = Orientation.Vertical;
            SetPadding(Dp(12), Dp(10), Dp(12), Dp(8));

            var bg = new GradientDrawable();
            bg.SetColor(unchecked((int)0xFFFFFFFF));
            bg.SetCornerRadius(Dp(14));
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
            var badgeLp = new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(6) };
            _badge.LayoutParameters = badgeLp;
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

            var os = Msg.Str(msg, "os");
            var badge = os.Equals("windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
                : os.Equals("android", StringComparison.OrdinalIgnoreCase) ? "Android" : "";
            if (string.IsNullOrEmpty(badge))
            {
                _badge.Visibility = ViewStates.Gone;
            }
            else
            {
                _badge.Visibility = ViewStates.Visible;
                _badge.Text = badge;
                var bg = new GradientDrawable();
                bg.SetCornerRadius(Dp(8));
                bg.SetColor(badge == "Android" ? unchecked((int)0xFFEAFAF1) : unchecked((int)0xFFE8F7FE));
                _badge.Background = bg;
                _badge.SetTextColor(new Color(badge == "Android" ? _green : _accent));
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
            SetRow("GPU", "GPU", DeviceMetrics.FormatPct(gpu), gpu);

            double temp = Num(msg, "temp");
            SetRow("TEMP", L10n.T("温度"), temp > 0 ? temp.ToString("0.0") + " ℃" : "--", -1);

            double diskR = Num(msg, "diskR");
            double diskW = Num(msg, "diskW");
            string diskText = (diskR < 0 && diskW < 0)
                ? "--"
                : L10n.T("读 ") + DeviceMetrics.FormatRate(diskR) + " · " + L10n.T("写 ") + DeviceMetrics.FormatRate(diskW);
            SetRow("DISK", L10n.T("磁盘"), diskText, -1);

            var net = "↑ " + DeviceMetrics.FormatRate(Num(msg, "netUp")) + "   ↓ " + DeviceMetrics.FormatRate(Num(msg, "netDown"));
            SetRow("NET", L10n.T("网络"), net, -1);

            int bat = (int)Num(msg, "battery", -1);
            string batText = bat < 0 ? "--" : bat + "%" + (Msg.Bool(msg, "charging") ? L10n.T("（充电中）") : "");
            SetRow("BAT", L10n.T("电量"), batText, bat);

            long up = (long)Num(msg, "uptime");
            SetRow("UP", L10n.T("运行"), up > 0 ? DeviceMetrics.FormatUptime(up) : "--", -1);
        }

        /// <summary>写一行指标；value 为 "--" 且没有条形数据时整行隐藏（对端没有这项数据）。</summary>
        private void SetRow(string key, string label, string value, double pct)
        {
            bool hasValue = !string.IsNullOrEmpty(value) && value != "--";
            bool hasBar = pct >= 0;
            if (!hasValue && !hasBar) { Hide(key); return; }

            Row row = EnsureRow(key);
            row.Root.Visibility = ViewStates.Visible;
            row.Label.Text = label;
            row.Value.Text = value;
            if (hasBar)
            {
                row.Bar.Visibility = ViewStates.Visible;
                row.Bar.Progress = (int)Math.Round(Math.Max(0, Math.Min(100, pct)) * 10);
                try
                {
                    // 进度条颜色随占用高低变化（电量单独固定为绿色：越高越好）
                    if (Build.VERSION.SdkInt >= BuildVersionCodes.Lollipop)
                        row.Bar.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(BarColor(key, pct)));
                }
                catch { }
            }
            else
            {
                row.Bar.Visibility = ViewStates.Gone;
            }
        }

        private void Hide(string key)
        {
            if (_rowsMap.TryGetValue(key, out var row) && row != null)
                row.Root.Visibility = ViewStates.Gone;
        }

        /// <summary>占用条分档：CPU/内存/GPU 越高越红；电量越高越好，固定绿色。</summary>
        private int BarColor(string key, double pct)
        {
            if (key == "BAT") return _green;
            if (pct >= 85) return _red;
            if (pct >= 60) return _orange;
            return _accent;
        }

        private Row EnsureRow(string key)
        {
            if (_rowsMap.TryGetValue(key, out var hit) && hit != null) return hit;

            var root = new LinearLayout(Context) { Orientation = Orientation.Vertical };
            root.SetPadding(0, Dp(4), 0, Dp(0));

            var line = new LinearLayout(Context) { Orientation = Orientation.Horizontal };
            line.SetGravity(GravityFlags.CenterVertical);

            var label = new TextView(Context) { TextSize = 11 };
            label.SetTextColor(new Color(_textSub));
            label.LayoutParameters = new LinearLayout.LayoutParams(Dp(46), -2);
            line.AddView(label);

            var value = new TextView(Context) { TextSize = 11, Gravity = GravityFlags.Right };
            value.SetTextColor(new Color(_textMain));
            value.SetSingleLine(true);
            value.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
            value.LayoutParameters = new LinearLayout.LayoutParams(0, -2, 1f);
            line.AddView(value);
            root.AddView(line);

            var bar = new ProgressBar(Context, null, Android.Resource.Attribute.ProgressBarStyleHorizontal);
            bar.Max = 1000;
            bar.Progress = 0;
            var lp = new LinearLayout.LayoutParams(-1, Dp(3)) { TopMargin = Dp(3), BottomMargin = Dp(2) };
            root.AddView(bar, lp);

            _rows.AddView(root, new LinearLayout.LayoutParams(-1, -2));
            var row = new Row { Root = root, Label = label, Value = value, Bar = bar };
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
