using System;
using System.Collections.Generic;

namespace AhoChatA
{
    /// <summary>纯计算的采集尺寸/自适应阶梯策略；相机、屏幕与回归测试使用同一实现。</summary>
    internal static class VideoSizePolicy
    {
        /// <summary>优先实际支持的 16:9 档；没有时选真实支持的最近宽高比，不虚构 720p。</summary>
        internal static int[] SelectCameraSize(IEnumerable<int[]> sizes, int requestedWidth, int requestedHeight)
        {
            int requestedShort = Math.Max(16, Math.Min(requestedWidth, requestedHeight));
            int[] bestWide = null, bestOther = null;
            double wideScore = double.MaxValue, otherScore = double.MaxValue;
            if (sizes != null)
                foreach (var size in sizes)
                {
                    if (size == null || size.Length < 2 || size[0] < 16 || size[1] < 16) continue;
                    int longSide = Math.Max(size[0], size[1]), shortSide = Math.Min(size[0], size[1]);
                    double ratio = (double)longSide / shortSide;
                    double score = Math.Abs(ratio - 16.0 / 9.0) * 2000.0 + Math.Abs(shortSide - requestedShort);
                    if (ratio >= 1.70 && ratio <= 1.82 && score < wideScore)
                    {
                        wideScore = score;
                        bestWide = size;
                    }
                    if (score < otherScore) { otherScore = score; bestOther = size; }
                }
            var best = bestWide ?? bestOther;
            return best == null
                ? new[] { Even(requestedWidth), Even(requestedHeight) }
                : new[] { best[0], best[1] };
        }

        /// <summary>0 档为上限；后续档位不会超过用户上限/源尺寸，且码率、像素单调不增。</summary>
        internal static int[][] BuildLadder(int sourceWidth, int sourceHeight, int bitrate, int maxShort)
        {
            int sourceShort = Math.Min(sourceWidth, sourceHeight);
            if (sourceShort < 16) throw new ArgumentOutOfRangeException(nameof(sourceWidth));
            int cap = maxShort > 0 ? Math.Min(Math.Max(16, maxShort), sourceShort) : sourceShort;
            int[] targets = cap >= 1000 ? new[] { cap, cap, 720, 540, 360 } : new[] { cap, cap, 540, 360, 272 };
            double[] ratios = { 1.0, 0.62, 0.40, 0.225, 0.135 };
            var ladder = new List<int[]>();
            var seen = new HashSet<string>();
            for (int i = 0; i < targets.Length; i++)
            {
                // 小屏幕/低分辨率上限也不能在降档时反而被放大到 540p。
                int[] wh = ScaleToShort(sourceWidth, sourceHeight, Math.Min(targets[i], cap));
                int br = Math.Max(200000, (int)(Math.Max(200000, bitrate) * ratios[i]));
                string key = wh[0] + "x" + wh[1] + "@" + br;
                if (seen.Add(key)) ladder.Add(new[] { wh[0], wh[1], br });
            }
            return ladder.ToArray();
        }

        internal static int[] ScaleToShort(int width, int height, int target)
        {
            int sourceShort = Math.Min(width, height);
            if (sourceShort < 16) throw new ArgumentOutOfRangeException(nameof(width));
            target = Math.Max(16, Math.Min(target, sourceShort));
            if (target == sourceShort) return new[] { Even(width), Even(height) };
            // 向下对齐而非四舍五入：编码兼容且不突破用户指定的短边上限。
            double scale = (double)target / sourceShort;
            return new[] { Align16((int)(width * scale)), Align16((int)(height * scale)) };
        }

        private static int Even(int value) => Math.Max(16, value & ~1);
        private static int Align16(int value) => Math.Max(16, value / 16 * 16);
    }
}
