using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace AhoChatA
{
    /// <summary>
    /// 音视频媒体帧的「中继叠加层」（overlay）。
    ///
    /// 背景：语音/视频原本走 UDP 直连对端 IP，一旦双方不在同一网段（只能经静态中转站
    /// 或多跳 mesh 互通），UDP 不可达，通话就建立不起来。本模块把**已经端到端加密好的**
    /// 媒体包（VoiceCallManager 的 AES-GCM 包 / VideoSeal 的 ChaCha20 分片）装进一个
    /// callmedia 帧，借助现有的静态中继 + DHT 路由逐跳送达。
    ///
    /// 安全：body 里装的是密文，中间节点与中继站都看不到明文，也没有媒体密钥；
    ///       outer 的 from/to/path/hop 是明文元数据（与聊天帧一致），仅供路由。
    /// 可靠：媒体帧走轻量直发，不进 outbox 重传队列——音视频宁可丢帧也不重传（重传只会
    ///       加剧延迟与抖动），丢包恢复交给语音抖动缓冲 / 视频关键帧请求。
    /// 防风暴：全局 id 去重 + 跳数封顶（复用 MeshRouter.MaxHop）+ 从哪来不回哪去。
    /// </summary>
    internal sealed class CallMediaRelay
    {
        internal const string Kind = "callmedia";
        internal const string MediaAudio = "audio";
        internal const string MediaVideo = "video";

        /// <summary>去重环：记住最近转发的帧 id，防中继环路。容量固定，FIFO 覆盖。</summary>
        private const int SeenCapacity = 4096;
        private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> _seenOrder = new Queue<string>();
        private readonly object _gate = new object();

        /// <summary>发送一个已加密的媒体包。由 MchatBridge 注入具体实现（它有中继/链路句柄）。参数：目标ID、媒体类型、密文包。</summary>
        internal Action<string, string, byte[]> Sender;

        /// <summary>收到 callmedia 帧时的回调：参数 = media 类型 + 密文包。由 MchatBridge 注入。</summary>
        internal Action<string, byte[]> Deliver;

        /// <summary>本机 peerId / 自报 IP，由 MchatBridge 注入。</summary>
        internal Func<string> SelfId;
        internal Func<string> SelfIp;

        /// <summary>构造 callmedia 帧的 JSON（外层元数据 + base64 密文体）。</summary>
        internal string Build(string to, string media, byte[] cipherPacket,
                              IList<string> path, IList<string> pathIps, int hop)
        {
            var frame = new Dictionary<string, object>
            {
                ["t"] = Kind,
                ["kind"] = Kind,
                ["id"] = Guid.NewGuid().ToString("N"),
                ["from"] = SelfId != null ? (SelfId() ?? "") : "",
                ["to"] = to ?? "",
                ["media"] = media,
                ["seq"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["hop"] = hop,
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["path"] = path != null ? new List<string>(path) : new List<string>(),
                ["pathIps"] = pathIps != null ? new List<string>(pathIps) : new List<string>()
            };
            // body 走独立二进制参数更省事，但静态中继接口收的是 headerJson + body 两段；
            // 这里把密文 base64 放进 header，body 留空——媒体包通常 < 2KB，base64 开销可接受，
            // 且这样 callmedia 帧能复用聊天帧完全相同的投递/解析路径。
            frame["data"] = Convert.ToBase64String(cipherPacket ?? new byte[0]);
            return JsonConvert.SerializeObject(frame);
        }

        /// <summary>解析 callmedia 帧，取出密文包。</summary>
        internal static byte[] CipherOf(Dictionary<string, object> frame)
        {
            if (frame == null) return null;
            var s = Msg.Str(frame, "data");
            if (string.IsNullOrEmpty(s)) return null;
            try { return Convert.FromBase64String(s); }
            catch { return null; }
        }

        /// <summary>id 去重：首次见到返回 true（应处理），重复返回 false。</summary>
        internal bool MarkSeen(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            lock (_gate)
            {
                if (_seen.Contains(id)) return false;
                _seen.Add(id);
                _seenOrder.Enqueue(id);
                while (_seenOrder.Count > SeenCapacity)
                {
                    var old = _seenOrder.Dequeue();
                    _seen.Remove(old);
                }
                return true;
            }
        }

        internal void Clear()
        {
            lock (_gate) { _seen.Clear(); _seenOrder.Clear(); }
        }
    }
}
