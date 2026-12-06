using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace AhoChatA
{
    /// <summary>
    /// 主动路径探测（源路由 + 路径回传）。
    ///
    /// 与被动学习（从聊天消息的 path 学）互补：网络空闲时没有聊天流量，被动学习拿不到
    /// "给某用户发消息要走几跳"。probe 周期性发一个极小的探测帧，沿途节点追加
    /// {id, 自报IP} 再转出去；目标收到后用 routepack 把这条正序 path 原样带回。
    /// 发起方收到 pack，直接学到"我 → … → 目标"的完整路径（含每跳 IP 与跳数）。
    ///
    /// 传输：走静态中继广播 + 局域网/各链路泛洪，与聊天帧一致；回程 pack 同样广播，
    /// 只有 from=自己、to=探测目标的那条能命中，靠 id 去重避免风暴。
    /// 频率：默认 60 秒一次（可在调试时加快），启动后延迟 5 秒发第一轮；受全局节流保护。
    /// </summary>
    internal sealed class RouteProbe
    {
        internal const string KindProbe = "routeprobe";
        internal const string KindPack = "routepack";

        internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
        internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(5);

        /// <summary>构造探测帧。path/pathIps 已含发起方自己。</summary>
        internal static string BuildProbe(string selfId, string selfIp, string target,
                                          IList<string> path, IList<string> pathIps)
        {
            var frame = new Dictionary<string, object>
            {
                ["t"] = KindProbe,
                ["kind"] = KindProbe,
                ["id"] = Guid.NewGuid().ToString("N"),
                ["from"] = selfId ?? "",
                ["fromIp"] = selfIp ?? "",
                ["to"] = target ?? "",
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["path"] = path != null ? new List<string>(path) : new List<string>(),
                ["pathIps"] = pathIps != null ? new List<string>(pathIps) : new List<string>()
            };
            return JsonConvert.SerializeObject(frame);
        }

        /// <summary>
        /// 目标节点收到 probe 后构造回包：把到达的 path/pathIps 原样带回，
        /// to 指回探测发起方（path[0]），from 是自己。
        /// </summary>
        internal static string BuildPack(Dictionary<string, object> probe,
                                         string selfId, string selfIp)
        {
            var path = DhtRouteTable.PathOf(probe);
            var ips = DhtRouteTable.PathIpsOf(probe);
            var origin = path.Count > 0 ? path[0] : Msg.Str(probe, "from");
            // 确保路径末端是自己（目标），并补上自己的 IP
            if (path.Count == 0 || !string.Equals(path[path.Count - 1], selfId, StringComparison.Ordinal))
                path.Add(selfId ?? "");
            while (ips.Count < path.Count) ips.Add("");
            ips[path.Count - 1] = selfIp ?? "";

            var frame = new Dictionary<string, object>
            {
                ["t"] = KindPack,
                ["kind"] = KindPack,
                ["id"] = Guid.NewGuid().ToString("N"),
                ["from"] = selfId ?? "",
                ["fromIp"] = selfIp ?? "",
                ["to"] = origin ?? "",
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["path"] = path,
                ["pathIps"] = ips
            };
            return JsonConvert.SerializeObject(frame);
        }

        /// <summary>转发前追加一跳：节点 id + 自报 IP。</summary>
        internal static void AppendHop(Dictionary<string, object> frame, string selfId, string selfIp)
        {
            var path = DhtRouteTable.PathOf(frame);
            var ips = DhtRouteTable.PathIpsOf(frame);
            if (string.IsNullOrEmpty(selfId)) return;
            if (path.Count == 0 || !string.Equals(path[path.Count - 1], selfId, StringComparison.Ordinal))
            {
                path.Add(selfId);
                ips.Add(selfIp ?? "");
                frame["path"] = path;
                frame["pathIps"] = ips;
            }
        }
    }
}
