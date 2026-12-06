// ============================================================
// 中转站的 HTTP/HTTPS 传输层
//
// 出站（客户端）：每个 http(s) 中转地址维护一个会话，优先 WebSocket 全双工；
//                  握手失败或链路断开时自动回退 POST 推送 + 长轮询拉取，
//                  并周期性重新探测 WebSocket，探测成功即自动切回低延迟通道。
// 入站（中转站）：复用 WebServer 的 7790/7791 网关，提供 /relay/ws、/relay/push、
//                  /relay/pull 三个标准 HTTP 端点，可被标准 HTTP 反向代理转发。
//
// 帧格式与原有 TCP 中转完全一致：4 字节大端头长 + UTF8 JSON 头 + 4 字节大端体长 + 二进制体。
// 因此端到端加密、去重、跳数、mesh 频道约束等逻辑全部保持不变。
// ============================================================
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Util;

namespace AhoChatA
{
    internal static class RelayHttpTransport
    {
        internal const string PushPath = "/relay/push";
        internal const string PullPath = "/relay/pull";
        internal const string WsPath = "/relay/ws";

        internal const int MaxFrameBytes = 64 * 1024 * 1024;
        internal const int MaxHeaderBytes = 8 * 1024 * 1024;

        private static byte[] BeInt(int v)
        {
            var b = BitConverter.GetBytes(v);
            if (BitConverter.IsLittleEndian) Array.Reverse(b);
            return b;
        }

        private static int ReadBeInt(byte[] b, int off)
        {
            if (b == null || off < 0 || off + 4 > b.Length) return -1;
            var x = new byte[4];
            Buffer.BlockCopy(b, off, x, 0, 4);
            if (BitConverter.IsLittleEndian) Array.Reverse(x);
            return BitConverter.ToInt32(x, 0);
        }

        internal static byte[] BuildFrame(string headerJson, byte[] body)
        {
            var hb = Encoding.UTF8.GetBytes(headerJson ?? "{}");
            var bb = body ?? new byte[0];
            using (var ms = new MemoryStream())
            {
                var hl = BeInt(hb.Length);
                ms.Write(hl, 0, hl.Length);
                ms.Write(hb, 0, hb.Length);
                var bl = BeInt(bb.Length);
                ms.Write(bl, 0, bl.Length);
                if (bb.Length > 0) ms.Write(bb, 0, bb.Length);
                return ms.ToArray();
            }
        }

        internal static bool TryParseFrame(byte[] frame, out string headerJson, out byte[] body, out int consumed)
        {
            headerJson = null;
            body = null;
            consumed = 0;
            if (frame == null || frame.Length < 8) return false;

            int hl = ReadBeInt(frame, 0);
            if (hl <= 0 || hl > MaxHeaderBytes || frame.Length < 4 + hl + 4) return false;
            try { headerJson = Encoding.UTF8.GetString(frame, 4, hl); }
            catch { return false; }

            int off = 4 + hl;
            int bl = ReadBeInt(frame, off);
            off += 4;
            if (bl < 0 || bl > MaxFrameBytes || frame.Length < off + bl) return false;
            if (bl > 0)
            {
                body = new byte[bl];
                Buffer.BlockCopy(frame, off, body, 0, bl);
                off += bl;
            }
            consumed = off;
            return true;
        }

        internal static string HeaderValue(string head, string name)
        {
            if (string.IsNullOrEmpty(head) || string.IsNullOrEmpty(name)) return null;
            var lines = head.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                if (string.Equals(lines[i].Substring(0, c).Trim(), name, StringComparison.OrdinalIgnoreCase))
                    return lines[i].Substring(c + 1).Trim();
            }
            return null;
        }

        internal static byte[] ReadHeaderBlock(Stream s, int limit)
        {
            var ms = new MemoryStream();
            var one = new byte[1];
            int state = 0;
            while (ms.Length < limit)
            {
                int n;
                try { n = s.Read(one, 0, 1); }
                catch { return ms.Length > 0 ? ms.ToArray() : null; }
                if (n <= 0) return ms.Length > 0 ? ms.ToArray() : null;
                ms.WriteByte(one[0]);
                if ((state == 0 || state == 2) && one[0] == (byte)'\r') state++;
                else if ((state == 1 || state == 3) && one[0] == (byte)'\n') state++;
                else state = 0;
                if (state == 4) break;
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }

        internal static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n;
                try { n = s.Read(buf, off, count - off); }
                catch { return false; }
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }

        internal static byte[] ReadRequestBody(Stream s, int max)
        {
            var head = ReadHeaderBlock(s, 16384);
            if (head == null) return null;
            var text = Encoding.ASCII.GetString(head);
            int len = 0;
            var raw = HeaderValue(text, "Content-Length");
            if (!int.TryParse(raw, out len) || len < 0) return new byte[0];
            if (len > max) return null;
            var body = new byte[len];
            return ReadExact(s, body, len) ? body : null;
        }

        internal static string NormalizeBase(string url)
        {
            var s = (url ?? "").Trim();
            while (s.EndsWith("/", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 1);
            return s;
        }

        internal static string Endpoint(string baseUrl, string path, string peerId)
        {
            return NormalizeBase(baseUrl) + path + "?peer=" + Uri.EscapeDataString(peerId ?? "");
        }

        internal static string ToWsUrl(string baseUrl)
        {
            var s = NormalizeBase(baseUrl);
            if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + s.Substring(8);
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + s.Substring(7);
            return s;
        }
    }

    /// <summary>
    /// 出站会话：WebSocket 优先，长轮询兜底，自动协商与自动升级。
    /// </summary>
    internal static class RelayHttpClient
    {
        private sealed class Session
        {
            public string Url;
            public string PeerId = "";
            public readonly object WsLock = new object();
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public ClientWebSocket Ws;
            public volatile bool UseWs;
            public Task MaintainTask;
            public Task PollTask;
            public Task WsTask;
        }

        private static readonly ConcurrentDictionary<string, Session> Sessions
            = new ConcurrentDictionary<string, Session>();

        private static readonly HttpClient Http = CreateHttp();

        private static HttpClient CreateHttp()
        {
            var handler = new HttpClientHandler();
            // 证书锁定（TOFU）：首次记住中继证书指纹，之后强制校验；
            // 指纹变化一律拒绝并告警，不再无条件信任任意证书（防中间人）。
            try { handler.ServerCertificateCustomValidationCallback = RelayCertPin.Validate; }
            catch (Exception ex)
            {
                Log.Warn("RelayPin", "无法挂载证书校验回调：" + ex.Message);
            }
            var c = new HttpClient(handler);
            c.Timeout = TimeSpan.FromSeconds(30);
            return c;
        }

        /// <summary>查询某个 http(s) 中转当前实际使用的通道，供网页端展示。未建会话时返回 off。</summary>
        internal static string ChannelMode(string baseUrl)
        {
            var key = RelayHttpTransport.NormalizeBase(baseUrl).ToLowerInvariant();
            Session s;
            if (!Sessions.TryGetValue(key, out s)) return "off";
            return s.UseWs ? "websocket" : "longpoll";
        }

        private static Session GetOrCreate(string baseUrl, string peerId)
        {
            var url = RelayHttpTransport.NormalizeBase(baseUrl);
            var s = Sessions.GetOrAdd(url.ToLowerInvariant(), key =>
            {
                var created = new Session { Url = url, PeerId = peerId ?? "" };
                created.MaintainTask = Task.Run(() => Maintain(created));
                return created;
            });
            s.Url = url;
            s.PeerId = peerId ?? "";
            return s;
        }

        private static async Task Maintain(Session s)
        {
            while (!s.Cts.IsCancellationRequested)
            {
                if (!s.UseWs)
                {
                    if (await TryConnectWs(s).ConfigureAwait(false))
                    {
                        s.UseWs = true;
                        s.WsTask = Task.Run(() => WsReceiveLoop(s));
                    }
                    else if (s.PollTask == null || s.PollTask.IsCompleted)
                    {
                        s.PollTask = Task.Run(() => PollLoop(s));
                    }
                }
                try { await Task.Delay(s.UseWs ? 15000 : 5000, s.Cts.Token).ConfigureAwait(false); }
                catch { break; }
            }
        }

        private static async Task<bool> TryConnectWs(Session s)
        {
            ClientWebSocket ws = null;
            try
            {
                ws = new ClientWebSocket();
                try { ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10); } catch { }
                var uri = new Uri(RelayHttpTransport.ToWsUrl(s.Url) + RelayHttpTransport.WsPath
                                  + "?peer=" + Uri.EscapeDataString(s.PeerId ?? ""));
                using (var cts = new CancellationTokenSource(6000))
                {
                    await ws.ConnectAsync(uri, cts.Token).ConfigureAwait(false);
                }
                if (ws.State != WebSocketState.Open) throw new InvalidOperationException("ws state " + ws.State);
                s.Ws = ws;
                return true;
            }
            catch
            {
                try { ws?.Dispose(); } catch { }
                return false;
            }
        }

        private static async Task WsReceiveLoop(Session s)
        {
            try
            {
                var buf = new byte[64 * 1024];
                while (!s.Cts.IsCancellationRequested && s.Ws != null && s.Ws.State == WebSocketState.Open)
                {
                    using (var ms = new MemoryStream())
                    {
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await s.Ws.ReceiveAsync(new ArraySegment<byte>(buf), s.Cts.Token).ConfigureAwait(false);
                            if (r.MessageType == WebSocketMessageType.Close) return;
                            if (r.Count > 0) ms.Write(buf, 0, r.Count);
                        } while (!r.EndOfMessage);
                        Feed(ms.ToArray());
                    }
                }
            }
            catch { }
            finally
            {
                s.UseWs = false;
                try { s.Ws?.Dispose(); } catch { }
                s.Ws = null;
                if (s.PollTask == null || s.PollTask.IsCompleted)
                    s.PollTask = Task.Run(() => PollLoop(s));
            }
        }

        private static async Task PollLoop(Session s)
        {
            while (!s.Cts.IsCancellationRequested && !s.UseWs)
            {
                try
                {
                    var url = RelayHttpTransport.Endpoint(s.Url, RelayHttpTransport.PullPath, s.PeerId);
                    using (var cts = new CancellationTokenSource(25000))
                    {
                        var resp = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
                        var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        if (bytes != null && bytes.Length > 0) FeedAll(bytes);
                    }
                }
                catch { }
                try { await Task.Delay(200, s.Cts.Token).ConfigureAwait(false); }
                catch { break; }
            }
        }

        private static void FeedAll(byte[] bytes)
        {
            int off = 0;
            while (off < bytes.Length)
            {
                var rest = new byte[bytes.Length - off];
                Buffer.BlockCopy(bytes, off, rest, 0, rest.Length);
                string hj;
                byte[] body;
                int used;
                if (!RelayHttpTransport.TryParseFrame(rest, out hj, out body, out used) || used <= 0) break;
                Feed(rest.Length == used ? rest : Copy(rest, used));
                off += used;
            }
        }

        private static byte[] Copy(byte[] src, int len)
        {
            var b = new byte[len];
            Buffer.BlockCopy(src, 0, b, 0, len);
            return b;
        }

        private static void Feed(byte[] payload)
        {
            string hj;
            byte[] body;
            int used;
            if (!RelayHttpTransport.TryParseFrame(payload, out hj, out body, out used)) return;
            try
            {
                var bridge = MchatBridge.Current;
                if (bridge != null) bridge.FeedRelayFrame(hj, body, ChanLink.Relay);
            }
            catch (Exception ex)
            {
                Log.Warn("Mchat", "HTTP 中转帧入站失败: " + ex.Message);
            }
        }

        /// <summary>把一帧投递给 http(s) 中转站：WebSocket 可用时走 WS，否则 POST 推送。</summary>
        internal static void SendFrame(string baseUrl, string peerId, byte[] frame)
        {
            var s = GetOrCreate(baseUrl, peerId);
            if (s.UseWs && s.Ws != null && s.Ws.State == WebSocketState.Open)
            {
                try
                {
                    lock (s.WsLock)
                    {
                        s.Ws.SendAsync(new ArraySegment<byte>(frame), WebSocketMessageType.Binary,
                            true, s.Cts.Token).Wait(10000);
                    }
                    return;
                }
                catch
                {
                    s.UseWs = false;
                    try { s.Ws?.Dispose(); } catch { }
                    s.Ws = null;
                }
            }

            try
            {
                var content = new ByteArrayContent(frame);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                var url = RelayHttpTransport.Endpoint(s.Url, RelayHttpTransport.PushPath, s.PeerId);
                using (var cts = new CancellationTokenSource(12000))
                {
                    var resp = Http.PostAsync(url, content, cts.Token).Result;
                    resp.EnsureSuccessStatusCode();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Mchat", "HTTP 中转推送失败: " + ex.Message);
                throw;
            }
        }
    }

    /// <summary>
    /// 中转站侧 HTTP 端点：WebSocket 全双工 + POST 推送 + 长轮询拉取。
    /// </summary>
    internal static class RelayHttpServer
    {
        private sealed class WsClient
        {
            public string PeerId = "";
            public Stream Stream;
            public TcpClient Tcp;
            public readonly object Sync = new object();
            /// <summary>最近一帧（含 pong）的时间，用于清理半开连接。</summary>
            public int LastActivity = Environment.TickCount;
        }

        private static readonly ConcurrentDictionary<string, WsClient> WsClients
            = new ConcurrentDictionary<string, WsClient>();
        private static readonly ConcurrentDictionary<string, ConcurrentQueue<byte[]>> PullQueues
            = new ConcurrentDictionary<string, ConcurrentQueue<byte[]>>();

        internal static void Broadcast(byte[] frame, string excludePeerId)
        {
            foreach (var kv in WsClients)
            {
                if (string.Equals(kv.Value.PeerId, excludePeerId, StringComparison.Ordinal)) continue;
                SendWsFrame(kv.Value, frame, 2);
            }
            foreach (var kv in PullQueues)
            {
                if (string.Equals(kv.Key, excludePeerId, StringComparison.Ordinal)) continue;
                var q = kv.Value;
                // 长轮询端点暂时没人取时不要让队列无限增长。
                while (q.Count > 256)
                {
                    byte[] drop;
                    q.TryDequeue(out drop);
                }
                q.Enqueue(frame);
            }
        }

        internal static void HandlePush(TcpClient client, Stream stream, byte[] body, string peerId)
        {
            try
            {
                if (body != null && body.Length > 0)
                {
                    string hj;
                    byte[] b;
                    int used;
                    if (RelayHttpTransport.TryParseFrame(body, out hj, out b, out used))
                    {
                        var bridge = MchatBridge.Current;
                        if (bridge != null) bridge.FeedRelayFrame(hj, b, ChanLink.Relay);
                        Broadcast(body, peerId);
                    }
                }
                WriteHttp(stream, 200, "application/json", Encoding.UTF8.GetBytes("{\"ok\":true}"));
            }
            catch (Exception ex)
            {
                Log.Warn("Mchat", "中转 push 失败: " + ex.Message);
            }
            finally { try { client.Close(); } catch { } }
        }

        internal static void HandlePull(TcpClient client, Stream stream, string peerId)
        {
            var queue = new ConcurrentQueue<byte[]>();
            PullQueues[peerId ?? ""] = queue;
            try
            {
                var frames = new List<byte[]>();
                int deadline = Environment.TickCount + 18000;
                while (frames.Count == 0 && Environment.TickCount - deadline < 0)
                {
                    byte[] f;
                    while (queue.TryDequeue(out f)) frames.Add(f);
                    if (frames.Count == 0) Thread.Sleep(200);
                }
                byte[] payload;
                using (var ms = new MemoryStream())
                {
                    foreach (var f in frames) ms.Write(f, 0, f.Length);
                    payload = ms.ToArray();
                }
                WriteHttp(stream, payload.Length > 0 ? 200 : 204, "application/octet-stream", payload);
            }
            catch (Exception ex)
            {
                Log.Warn("Mchat", "中转 pull 失败: " + ex.Message);
            }
            finally
            {
                ConcurrentQueue<byte[]> dummy;
                PullQueues.TryRemove(peerId ?? "", out dummy);
                try { client.Close(); } catch { }
            }
        }

        internal static void HandleWebSocket(TcpClient client, Stream stream, string head, string peerId)
        {
            try
            {
                // 请求头之前只是 Peek（未消费），这里必须先真正读掉，
                // 否则升级后的第一帧会被当成 HTTP 头文本误读。
                RelayHttpTransport.ReadHeaderBlock(stream, 16384);
                var key = RelayHttpTransport.HeaderValue(head, "Sec-WebSocket-Key");
                if (string.IsNullOrEmpty(key))
                {
                    WriteHttp(stream, 400, "text/plain", Encoding.UTF8.GetBytes("missing websocket key"));
                    return;
                }
                var sha = SHA1.Create().ComputeHash(
                    Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                var accept = Convert.ToBase64String(sha);
                var response = "HTTP/1.1 101 Switching Protocols\r\n"
                             + "Upgrade: websocket\r\nConnection: Upgrade\r\n"
                             + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
                var rb = Encoding.ASCII.GetBytes(response);
                stream.Write(rb, 0, rb.Length);
                stream.Flush();

                try { client.ReceiveTimeout = 0; } catch { }

                var wc = new WsClient { PeerId = peerId ?? "", Stream = stream, Tcp = client };
                var id = Guid.NewGuid().ToString("N");
                WsClients[id] = wc;
                EnsureWsWatchdog();
                try { WsReadLoop(wc); }
                finally
                {
                    WsClient dummy;
                    WsClients.TryRemove(id, out dummy);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Mchat", "中转 WebSocket 失败: " + ex.Message);
            }
            finally { try { client.Close(); } catch { } }
        }

        private const int WsPingMs = 30000;
        private const int WsIdleCloseMs = 90000;
        private static Thread _wsWatchdog;
        private static readonly object WsWatchGate = new object();

        /// <summary>
        /// 半开 WebSocket 看门狗：死连接不会自动触发 ReadByte 返回，
        /// 每个连接占一条线程且永远留在 WsClients 里。定期 ping，
        /// 90 秒没有任何帧（含 pong）就关闭，让读循环退出并释放资源。
        /// </summary>
        private static void EnsureWsWatchdog()
        {
            lock (WsWatchGate)
            {
                if (_wsWatchdog != null && _wsWatchdog.IsAlive) return;
                _wsWatchdog = new Thread(() =>
                {
                    while (true)
                    {
                        Thread.Sleep(WsPingMs);
                        var clients = new List<WsClient>(WsClients.Values);
                        if (clients.Count == 0) return;   // 没有连接就自然退出，不留常驻线程
                        int now = Environment.TickCount;
                        foreach (var wc in clients)
                        {
                            if (unchecked(now - wc.LastActivity) > WsIdleCloseMs)
                            {
                                try { wc.Tcp.Close(); } catch { }
                                continue;
                            }
                            SendWsFrame(wc, Encoding.UTF8.GetBytes("ping"), 9);
                        }
                    }
                }) { IsBackground = true, Name = "relay-ws-watch" };
                try { _wsWatchdog.Start(); } catch { _wsWatchdog = null; }
            }
        }

        private static void WsReadLoop(WsClient wc)
        {
            var stream = wc.Stream;
            while (true)
            {
                int b0 = stream.ReadByte();
                if (b0 < 0) return;
                wc.LastActivity = Environment.TickCount;   // 客户端任何帧（含 pong）都算存活
                int b1 = stream.ReadByte();
                if (b1 < 0) return;
                int opcode = b0 & 0x0f;
                bool masked = (b1 & 0x80) != 0;
                long len = b1 & 0x7f;
                if (len == 126)
                {
                    var ext = new byte[2];
                    if (!RelayHttpTransport.ReadExact(stream, ext, 2)) return;
                    len = (ext[0] << 8) | ext[1];
                }
                else if (len == 127)
                {
                    var ext = new byte[8];
                    if (!RelayHttpTransport.ReadExact(stream, ext, 8)) return;
                    long v = 0;
                    for (int i = 0; i < 8; i++) v = (v << 8) | ext[i];
                    len = v;
                }
                if (len < 0 || len > RelayHttpTransport.MaxFrameBytes) return;
                var mask = new byte[4];
                if (masked && !RelayHttpTransport.ReadExact(stream, mask, 4)) return;
                var payload = new byte[(int)len];
                if (!RelayHttpTransport.ReadExact(stream, payload, payload.Length)) return;
                if (masked)
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

                if (opcode == 8) return;                    // close
                if (opcode == 9) { SendWsFrame(wc, payload, 10); continue; }  // ping → pong
                if (opcode != 1 && opcode != 2) continue;

                string hj;
                byte[] b;
                int used;
                if (!RelayHttpTransport.TryParseFrame(payload, out hj, out b, out used)) continue;
                var bridge = MchatBridge.Current;
                if (bridge != null) bridge.FeedRelayFrame(hj, b, ChanLink.Relay);
                Broadcast(payload, wc.PeerId);
            }
        }

        private static void SendWsFrame(WsClient wc, byte[] payload, int opcode)
        {
            try
            {
                lock (wc.Sync)
                {
                    var head = new List<byte>();
                    head.Add((byte)(0x80 | opcode));
                    int len = payload.Length;
                    if (len < 126) head.Add((byte)len);
                    else if (len <= 65535)
                    {
                        head.Add(126);
                        head.Add((byte)((len >> 8) & 0xff));
                        head.Add((byte)(len & 0xff));
                    }
                    else
                    {
                        head.Add(127);
                        long l = len;
                        for (int i = 7; i >= 0; i--) head.Add((byte)((l >> (8 * i)) & 0xff));
                    }
                    var hb = head.ToArray();
                    wc.Stream.Write(hb, 0, hb.Length);
                    if (payload.Length > 0) wc.Stream.Write(payload, 0, payload.Length);
                    wc.Stream.Flush();
                }
            }
            catch { }
        }

        private static void WriteHttp(Stream stream, int code, string contentType, byte[] body)
        {
            try
            {
                var b = body ?? new byte[0];
                var head = "HTTP/1.1 " + code + " Status\r\n"
                         + "Content-Type: " + contentType + "\r\n"
                         + "Content-Length: " + b.Length + "\r\n"
                         + "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
                var hb = Encoding.ASCII.GetBytes(head);
                stream.Write(hb, 0, hb.Length);
                if (b.Length > 0) stream.Write(b, 0, b.Length);
                stream.Flush();
            }
            catch { }
        }
    }
}
