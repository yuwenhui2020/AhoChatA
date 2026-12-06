using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AhoChatA
{
    /// <summary>一条学到的路由：到 target 该走哪条路。</summary>
    /// <remarks>
    /// Path 的语义与消息里的 path 相反：消息 path 是「原点 → … → 我」的流动顺序；
    /// 这里 Path 是「我 → … → 目标」的发送顺序，直接按序转发即可到达目标。
    /// NextHop 就是 Path[0]；Hops = Path.Count。
    /// PathIps 与 Path 一一对应：该跳节点自报的局域网 IP（拿不到则空串）。
    /// Relay 是这条路由经由的中继地址（直接路由为空），供界面展示"经中继"。
    /// </remarks>
    public sealed class DhtRoute
    {
        public string Target;
        public List<string> Path = new List<string>();
        public List<string> PathIps = new List<string>();
        public string Relay;
        public string ViaLink;
        public long LastSeen;
        public long LearnedAt;

        public string NextHop { get { return Path.Count > 0 ? Path[0] : null; } }
        public string NextHopIp { get { return PathIps.Count > 0 ? PathIps[0] : ""; } }
        public int Hops { get { return Path.Count; } }

        internal DhtRoute Copy()
        {
            return new DhtRoute
            {
                Target = Target,
                Path = new List<string>(Path),
                PathIps = new List<string>(PathIps),
                Relay = Relay,
                ViaLink = ViaLink,
                LastSeen = LastSeen,
                LearnedAt = LearnedAt
            };
        }
    }

    /// <summary>
    /// 内存态分布式路由表（源路由 + 路径学习）。
    ///
    /// 为什么不是 Kademlia DHT：AhoChat 的链路（局域网组播、BLE、WLAN Direct、qaul）
    /// 大多是广播型、没有稳定的点对点地址，k-bucket 那套「按异或距离查节点」跑不起来。
    /// 用户要的行为——记录每个转发者 id、数跳数、自动选短路、超限丢弃——正好是
    /// DSR/BATMAN 式的「源路由 + 路径学习」，这里按那个实现，UI 上仍可叫 DHT 路由。
    ///
    /// 关键约定：
    ///   · 消息外层字段 path = 经手节点 id 数组，按「原点 → … → 接收者」顺序；
    ///     pathIps 与之平行，记录每个节点自报的局域网 IP。
    ///   · 收到一条 path=[p0,p1,…,pk-1]（p0=原点）的消息，本机 M 学到：
    ///       到 pk-1：直连，路径 [pk-1]，1 跳；
    ///       到 pi(i&lt;k-1)：路径 [pk-1,…,pi]，k-i 跳，下一跳 pk-1。
    ///     即回程是 path 的倒序，下一跳恒为 pk-1（把消息交给 M 的那个邻居）。
    ///   · probe 的反向 ack 走 LearnForward：ack.path=[原点,…,目标] 本就是正向路径，
    ///     直接学「我 → … → 每跳」，含每跳 IP，比被动学习更快拿到完整带 IP 的路径。
    ///   · 同一目标多条 path 学到时取跳数最短者；等长取最近更新者。
    ///
    /// 生命周期：纯内存、不落盘。进程启动时为空，靠收发消息与 probe 逐步填充；
    /// Shutdown() 时 Clear()。容量 1024 条、10 分钟未更新即淘汰，防止挤爆内存。
    /// </summary>
    public sealed class DhtRouteTable
    {
        /// <summary>路由表条目上限（用户选 1024）。</summary>
        public const int MaxNodes = 1024;
        /// <summary>条目存活时间：10 分钟未更新即淘汰。</summary>
        public const long EntryTtlMs = 10 * 60 * 1000;

        private readonly object gate = new object();
        private readonly Dictionary<string, DhtRoute> routes =
            new Dictionary<string, DhtRoute>(StringComparer.Ordinal);
        /// <summary>插入顺序，FIFO 淘汰用（命中不移动，避免热点反复插队）。</summary>
        private readonly Queue<string> order = new Queue<string>();

        private long learned, evicted, expired, hits, misses;
        private long lastSweep;   // 上次 TTL 扫描时刻：与 learned 解耦，空闲网络也能淘汰过期路由

        private static long NowMs() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

        /// <summary>
        /// 从一条收到的消息学习「回程路径」（path 是原点→我，回程取倒序）。
        /// </summary>
        /// <param name="selfId">本机 peerId，用于剔除 path 里可能包含的自己。</param>
        /// <param name="from">消息原始发送者 id（path 为空时当作唯一经手节点）。</param>
        /// <param name="path">消息的 path 字段（原点 → … → 接收者）。</param>
        /// <param name="viaLink">从哪条链路收到，记进路由便于按链路优选。</param>
        /// <param name="pathIps">与 path 平行的每跳自报 IP。</param>
        /// <param name="fromIp">原点自报 IP（path 为空时用）。</param>
        /// <param name="relay">经由的中继地址；直连路由传 null。</param>
        /// <returns>新增或更新的路由条数。</returns>
        public int Learn(string selfId, string from, IList<string> path, string viaLink,
                         IList<string> pathIps = null, string fromIp = null, string relay = null)
        {
            if (string.IsNullOrEmpty(from)) return 0;
            List<string> chainIps;
            var chain = NormalizeChain(selfId, from, path, pathIps, fromIp, out chainIps);
            if (chain.Count == 0) return 0;
            // 防异常/恶意超长 path：正常链路最多 MaxHop 跳，留 6 条余量。
            if (chain.Count > MeshRouter.MaxHop + 6) return 0;

            // chain = [原点, …, 最后一跳邻居]。回程 = chain 倒序。
            var last = chain[chain.Count - 1];
            int added = 0;
            long now = NowMs();

            lock (gate)
            {
                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    var target = chain[i];
                    if (string.IsNullOrEmpty(target) || string.Equals(target, selfId, StringComparison.Ordinal)) continue;
                    int hops = chain.Count - i;

                    var back = new List<string>(hops);
                    var backIps = new List<string>(hops);
                    for (int j = chain.Count - 1; j >= i; j--)
                    {
                        back.Add(chain[j]);
                        backIps.Add(j < chainIps.Count ? (chainIps[j] ?? "") : "");
                    }
                    if (back.Any(x => string.Equals(x, selfId, StringComparison.Ordinal))) continue;
                    if (PutRouteLocked(target, back, backIps, viaLink, relay, now)) added++;
                }

                if (now - lastSweep >= 30000) { lastSweep = now; SweepLocked(now); }
            }
            return added;
        }

        /// <summary>
        /// 从 probe 的反向 ack 学习「正向路径」：path = [原点/我, 中间…, 目标]，
        /// 对每个目标学到「我 → … → 目标」，含每跳 IP。probe 探测专用。
        /// </summary>
        public int LearnForward(string selfId, IList<string> path, IList<string> pathIps,
                                string viaLink, string relay = null)
        {
            if (path == null || path.Count < 2) return 0;
            int start = (string.IsNullOrEmpty(selfId) || string.Equals(path[0], selfId, StringComparison.Ordinal)) ? 1 : 0;
            int ipCount = pathIps == null ? 0 : pathIps.Count;
            int added = 0;
            long now = NowMs();

            lock (gate)
            {
                for (int i = start; i < path.Count; i++)
                {
                    var target = path[i];
                    if (string.IsNullOrEmpty(target) || string.Equals(target, selfId, StringComparison.Ordinal)) continue;
                    var fwd = new List<string>();
                    var fwdIps = new List<string>();
                    for (int j = start; j <= i; j++)
                    {
                        fwd.Add(path[j]);
                        fwdIps.Add(j < ipCount ? (pathIps[j] ?? "") : "");
                    }
                    if (fwd.Any(x => string.Equals(x, selfId, StringComparison.Ordinal))) continue;
                    if (PutRouteLocked(target, fwd, fwdIps, viaLink, relay, now)) added++;
                }

                if (now - lastSweep >= 30000) { lastSweep = now; SweepLocked(now); }
            }
            return added;
        }

        /// <summary>写入或更新一条路由；短路径优先，等长取最新。返回是否发生写入。</summary>
        private bool PutRouteLocked(string target, List<string> path, List<string> pathIps,
                                    string viaLink, string relay, long now)
        {
            DhtRoute old;
            bool has = routes.TryGetValue(target, out old);
            int hops = path.Count;
            if (has && old.Hops < hops) return false;   // 已有更短路径，不覆盖

            if (!has)
            {
                if (routes.Count >= MaxNodes) EvictOneLocked();
                routes[target] = new DhtRoute
                {
                    Target = target,
                    Path = path,
                    PathIps = pathIps,
                    Relay = relay,
                    ViaLink = viaLink,
                    LastSeen = now,
                    LearnedAt = now
                };
                order.Enqueue(target);
                learned++;
            }
            else
            {
                old.Path = path;
                old.PathIps = pathIps;
                old.ViaLink = viaLink;
                old.Relay = relay;
                old.LastSeen = now;
            }
            return true;
        }

        /// <summary>把 path 归一成 [原点, …, 接收者]，剔除空项与自己，并同步归一 ips。</summary>
        private static List<string> NormalizeChain(string selfId, string from, IList<string> path,
            IList<string> pathIps, string fromIp, out List<string> chainIps)
        {
            var list = new List<string>();
            var ips = new List<string>();
            int ipCount = pathIps == null ? 0 : pathIps.Count;

            if (path != null)
            {
                for (int i = 0; i < path.Count; i++)
                {
                    var p = path[i];
                    if (string.IsNullOrEmpty(p)) continue;
                    if (!string.IsNullOrEmpty(selfId) && string.Equals(p, selfId, StringComparison.Ordinal)) continue;
                    list.Add(p);
                    ips.Add(i < ipCount ? (pathIps[i] ?? "") : "");
                }
            }
            if (list.Count == 0) { list.Add(from); ips.Add(fromIp ?? ""); }

            // 全局去重（保留第一次出现）：环路里同一 id 会出现多次，
            // path[0] 必须是原点，删掉后面的重复才能保持顺序语义。
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = i + 1; j < list.Count; )
                {
                    if (string.Equals(list[i], list[j], StringComparison.Ordinal))
                    {
                        list.RemoveAt(j);
                        if (j < ips.Count) ips.RemoveAt(j);
                    }
                    else j++;
                }
            }
            // 保底：原点一定在链首
            if (!string.Equals(list[0], from, StringComparison.Ordinal) && !string.IsNullOrEmpty(from))
            {
                list.Insert(0, from);
                ips.Insert(0, fromIp ?? "");
            }
            chainIps = ips;
            return list;
        }

        private void EvictOneLocked()
        {
            while (order.Count > 0)
            {
                var id = order.Dequeue();
                DhtRoute r;
                if (routes.TryGetValue(id, out r))
                {
                    routes.Remove(id);
                    evicted++;
                    return;
                }
            }
            if (routes.Count > 0)
            {
                var oldest = routes.Values.OrderBy(r => r.LastSeen).FirstOrDefault();
                if (oldest != null) { routes.Remove(oldest.Target); evicted++; }
            }
        }

        private void SweepLocked(long now)
        {
            while (order.Count > 0)
            {
                string id = order.Peek();
                DhtRoute r;
                if (!routes.TryGetValue(id, out r)) { order.Dequeue(); continue; }
                if (now - r.LastSeen <= EntryTtlMs) break;
                order.Dequeue();
                routes.Remove(id);
                expired++;
            }
        }

        /// <summary>查到 target 的最短路由；没有返回 null。</summary>
        public DhtRoute Best(string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            lock (gate)
            {
                DhtRoute r;
                if (!routes.TryGetValue(target, out r)) { misses++; return null; }
                if (NowMs() - r.LastSeen > EntryTtlMs) { routes.Remove(target); expired++; misses++; return null; }
                hits++;
                return r.Copy();
            }
        }

        /// <summary>到 target 的跳数；未知返回 -1。</summary>
        public int HopsTo(string target)
        {
            var r = Best(target);
            return r == null ? -1 : r.Hops;
        }

        /// <summary>到 target 的下一跳 id；未知返回 null。</summary>
        public string NextHopTo(string target)
        {
            var r = Best(target);
            return r == null ? null : r.NextHop;
        }

        public int Count { get { lock (gate) return routes.Count; } }
        public long Learned { get { return System.Threading.Interlocked.Read(ref learned); } }
        public long Evicted { get { return System.Threading.Interlocked.Read(ref evicted); } }
        public long Expired { get { return System.Threading.Interlocked.Read(ref expired); } }
        public long Hits { get { return System.Threading.Interlocked.Read(ref hits); } }
        public long Misses { get { return System.Threading.Interlocked.Read(ref misses); } }

        /// <summary>快照：给统计页 / 调试展示。</summary>
        public List<DhtRoute> Snapshot()
        {
            lock (gate)
                return routes.Values.OrderBy(r => r.Hops).ThenBy(r => r.Target)
                    .Select(r => r.Copy()).ToList();
        }

        /// <summary>退出清空（进程内内存态，不落盘）。</summary>
        public void Clear()
        {
            lock (gate)
            {
                routes.Clear();
                order.Clear();
                learned = evicted = expired = hits = misses = 0;
                lastSweep = 0;
            }
        }

        /* ===================== path 字段工具 ===================== */

        /// <summary>追加一个节点 id 到 path，返回新的数组（不改原消息）。</summary>
        public static List<string> AppendPath(IList<string> path, string nodeId)
        {
            var list = new List<string>();
            if (path != null)
                foreach (var p in path) if (!string.IsNullOrEmpty(p)) list.Add(p);
            if (!string.IsNullOrEmpty(nodeId) && (list.Count == 0 || !string.Equals(list[list.Count - 1], nodeId, StringComparison.Ordinal)))
                list.Add(nodeId);
            return list;
        }

        /// <summary>追加一个节点自报 IP 到 pathIps，与 AppendPath 保持等长。</summary>
        public static List<string> AppendPathIp(IList<string> pathIps, string ip)
        {
            var list = new List<string>();
            if (pathIps != null)
                foreach (var p in pathIps) list.Add(p ?? "");
            list.Add(ip ?? "");
            return list;
        }

        /// <summary>从消息字典解析 path，兼容 JSON 数组 / 字符串数组 / 单个字符串。</summary>
        public static List<string> PathOf(IDictionary<string, object> msg)
        {
            return StringListOf(msg, "path");
        }

        /// <summary>从消息字典解析 pathIps，与 PathOf 同构。</summary>
        public static List<string> PathIpsOf(IDictionary<string, object> msg)
        {
            return StringListOf(msg, "pathIps");
        }

        private static List<string> StringListOf(IDictionary<string, object> msg, string key)
        {
            var list = new List<string>();
            if (msg == null) return list;
            object v;
            if (!msg.TryGetValue(key, out v) || v == null) return list;
            try
            {
                if (v is string)
                {
                    var s = (string)v;
                    if (s.Length > 0) list.Add(s);
                    return list;
                }
                var arr = v as IList<object> ?? JArray.FromObject(v).ToObject<List<object>>();
                foreach (var item in arr)
                    if (item != null) list.Add(item.ToString());
            }
            catch { }
            return list;
        }

        /// <summary>从消息字典解析 to（定向目标），没有返回 null。</summary>
        public static string ToOf(IDictionary<string, object> msg)
        {
            return msg == null ? null : Msg.Str(msg, "to");
        }
    }
}
