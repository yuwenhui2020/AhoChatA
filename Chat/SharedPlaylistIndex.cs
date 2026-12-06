using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace AhoChatA
{
    /// <summary>
    /// 共享歌单的起播位置解析。
    /// 卡片里的 ltIndex 只是兜底：它可能在 patch 合并、qaul meta 压缩或前端回填中丢失/滞后，
    /// 单靠它就会永远从第 0 首开始。曲目自带稳定标识 k（songKey），命中时以它为准。
    /// 这里刻意只依赖 Newtonsoft，便于桌面端脱离 Android 做回归自检。
    /// </summary>
    public static class SharedPlaylistIndex
    {
        /// <summary>按 songKey 定位；没带 songKey 或列表里找不到时回退到 ltIndex。</summary>
        public static int Resolve(string playlistJson, int fallbackIndex, string songKey)
        {
            int count = 0;
            return Resolve(playlistJson, fallbackIndex, songKey, out count);
        }

        /// <summary>同上，同时返回列表有效项数，便于调用方把结果裁剪到合法范围。</summary>
        public static int Resolve(string playlistJson, int fallbackIndex, string songKey, out int count)
        {
            count = 0;
            if (string.IsNullOrWhiteSpace(playlistJson)) return Math.Max(0, fallbackIndex);
            try
            {
                var arr = JsonConvert.DeserializeObject<List<Dictionary<string, object>>>(playlistJson);
                if (arr == null || arr.Count == 0) return Math.Max(0, fallbackIndex);
                count = arr.Count;
                if (!string.IsNullOrEmpty(songKey))
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        object v;
                        if (arr[i] != null && arr[i].TryGetValue("k", out v) && v != null
                            && string.Equals(Convert.ToString(v), songKey, StringComparison.Ordinal))
                            return i;
                    }
                }
                if (fallbackIndex < 0) return 0;
                return fallbackIndex >= arr.Count ? arr.Count - 1 : fallbackIndex;
            }
            catch
            {
                return Math.Max(0, fallbackIndex);
            }
        }
    }
}
