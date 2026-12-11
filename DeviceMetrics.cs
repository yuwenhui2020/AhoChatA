// ============================================================
// 设备运行指标采样（安卓端）
//
// 用途：mesh 频道里「设备信息卡片」的数据源。字段与 Windows 端
// AhoChatW/DeviceMetrics.cs 逐字一致，两端互相渲染对方的卡片：
//   dev / ip / os / model
//   cpu / mem / gpu / temp           百分比（-1 = 取不到）
//   memUsed / memTotal               字节
//   diskR / diskW / netUp / netDown  字节/秒
//   uptime                           秒
//   battery / charging
//   ts / seq
//
// 手机端不上报 gpu / temp / diskR / diskW（系统不开放或需要 root），
// 对端渲染时会自动跳过这几行 —— 所以卡片上永远只出现真有的数据。
// ============================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AhoChatA
{
    internal static class DeviceMetrics
    {
        private static readonly object Gate = new object();

        // /proc/stat 累计值（算 CPU 占用率要两次采样求差）
        private static bool _cpuInit;
        private static long _cpuTotal, _cpuBusy;

        // TrafficStats 累计字节
        private static bool _netInit;
        private static long _netRx, _netTx;
        private static long _netAt;         // SystemClock.ElapsedRealtime()

        /// <summary>
        /// 采一次并打包成卡片字段。速率类字段第一次调用为 -1（没有基线），3 秒后就有值了。
        /// </summary>
        public static Dictionary<string, object> CardFields(string devName, string ip, long seq)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long memTotal = 0, memUsed = 0;
            double memPct = -1;

            try
            {
                var ctx = Android.App.Application.Context;
                var am = (Android.App.ActivityManager)ctx.GetSystemService(Android.Content.Context.ActivityService);
                if (am != null)
                {
                    var mi = new Android.App.ActivityManager.MemoryInfo();
                    am.GetMemoryInfo(mi);
                    memTotal = mi.TotalMem;
                    memUsed = Math.Max(0, mi.TotalMem - mi.AvailMem);
                    if (mi.TotalMem > 0) memPct = memUsed * 100.0 / mi.TotalMem;
                }
            }
            catch { }

            double up, down;
            SampleNet(out up, out down);

            // 副标题：大多数手机的「设备名」本身就是机型（Build.Model），
            // 再拼一遍会变成「IP · Redmi K60 · Redmi K60 · Android 13」，所以重复时只留系统版本。
            string model = "";
            try
            {
                string bm = (Android.OS.Build.Model ?? "").Trim();
                string rel = (Android.OS.Build.VERSION.Release ?? "").Trim();
                string sys = rel.Length > 0 ? "Android " + rel : "";
                bool dup = bm.Length > 0
                    && (devName ?? "").IndexOf(bm, StringComparison.OrdinalIgnoreCase) >= 0;
                model = dup || bm.Length == 0 ? sys : (sys.Length > 0 ? bm + " · " + sys : bm);
            }
            catch { }

            return new Dictionary<string, object>
            {
                ["text"] = L10n.T("设备信息"),
                ["dev"] = devName ?? "",
                ["ip"] = ip ?? "",
                ["os"] = "android",
                ["model"] = model,
                ["cpu"] = Math.Round(SampleCpu(), 1),
                ["mem"] = Math.Round(memPct, 1),
                ["gpu"] = -1.0,
                ["temp"] = -1.0,
                ["memUsed"] = memUsed,
                ["memTotal"] = memTotal,
                ["diskR"] = -1.0,
                ["diskW"] = -1.0,
                ["netUp"] = Math.Round(up, 0),
                ["netDown"] = Math.Round(down, 0),
                ["uptime"] = Android.OS.SystemClock.ElapsedRealtime() / 1000,
                ["battery"] = DeviceStatus.Battery,
                ["charging"] = DeviceStatus.Charging,
                ["ts"] = now,
                ["seq"] = seq
            };
        }

        /// <summary>/proc/stat 第一行：user nice system idle iowait irq softirq steal。</summary>
        private static double SampleCpu()
        {
            try
            {
                string line = null;
                using (var sr = new StreamReader("/proc/stat"))
                {
                    line = sr.ReadLine();
                }
                if (string.IsNullOrEmpty(line)) return -1;

                string[] parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) return -1;

                long idle = Part(parts, 4) + Part(parts, 5);       // idle + iowait 都算空闲
                long total = 0;
                for (int i = 1; i <= 7; i++) total += Part(parts, i);

                double pct = -1;
                lock (Gate)
                {
                    if (_cpuInit && total > _cpuTotal)
                    {
                        long dTotal = total - _cpuTotal;
                        long dBusy = (total - idle) - (_cpuTotal - _cpuBusy);
                        if (dTotal > 0) pct = Math.Max(0, Math.Min(100, dBusy * 100.0 / dTotal));
                    }
                    _cpuInit = true;
                    _cpuTotal = total;
                    _cpuBusy = total - idle;
                }
                return pct;
            }
            catch { return -1; }
        }

        /// <summary>安全取 /proc/stat 的第 i 段（缺失或非法都当 0）。</summary>
        private static long Part(string[] parts, int i)
        {
            if (i >= parts.Length) return 0;
            long v;
            return long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        /// <summary>全机上下行速率（TrafficStats 累计值求差）。</summary>
        private static void SampleNet(out double up, out double down)
        {
            up = -1; down = -1;
            try
            {
                // Xamarin 把 Java 的静态方法 getTotalRxBytes() 绑定成同名属性（没有 Get 前缀）
                long rx = Android.Net.TrafficStats.TotalRxBytes;
                long tx = Android.Net.TrafficStats.TotalTxBytes;
                if (rx < 0 || tx < 0) return;

                long now = Android.OS.SystemClock.ElapsedRealtime();
                lock (Gate)
                {
                    if (_netInit && now > _netAt && rx >= _netRx && tx >= _netTx)
                    {
                        double dt = (now - _netAt) / 1000.0;
                        if (dt > 0.2)
                        {
                            down = (rx - _netRx) / dt;
                            up = (tx - _netTx) / dt;
                        }
                    }
                    _netInit = true;
                    _netRx = rx; _netTx = tx; _netAt = now;
                }
            }
            catch { }
        }

        /* ---------------- 显示格式化（与 Windows 端口径一致） ---------------- */

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "--";
            double v = bytes;
            string[] u = { "B", "KB", "MB", "GB", "TB" };
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return (i == 0 ? ((long)v).ToString(CultureInfo.InvariantCulture)
                : v.ToString(v >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture)) + " " + u[i];
        }

        public static string FormatRate(double bytesPerSec)
        {
            if (bytesPerSec < 0) return "--";
            if (bytesPerSec < 1) return "0 B/s";
            return FormatBytes((long)bytesPerSec) + "/s";
        }

        public static string FormatUptime(long seconds)
        {
            if (seconds < 0) return "--";
            long d = seconds / 86400;
            long h = seconds % 86400 / 3600;
            long m = seconds % 3600 / 60;
            string hm = h.ToString("00", CultureInfo.InvariantCulture) + ":" + m.ToString("00", CultureInfo.InvariantCulture);
            return d > 0 ? d + " 天 " + hm : hm;
        }

        public static string FormatPct(double pct)
        {
            if (pct < 0) return "--";
            return Math.Round(pct).ToString("0", CultureInfo.InvariantCulture) + "%";
        }
    }
}
