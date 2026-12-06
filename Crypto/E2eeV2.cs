using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Android.Content;
using Newtonsoft.Json;

namespace AhoChatA
{
    /// <summary>
    /// AhoChat E2EE v2：逐消息 X25519 临时密钥 + Ed25519 身份绑定的端到端加密。
    ///
    /// 与旧 LC1 的区别：
    ///   · LC1 私聊密码由双方公开 PeerId 派生，知道 id 的人也能算出来；
    ///   · E2EE v2 用对方 Ed25519 身份公钥对应的 X25519 静态密钥做根密钥，
    ///     每条消息再生成一个临时 X25519 密钥，只有持有对端静态私钥的人能解开；
    ///   · 每帧带 Ed25519 签名，AAD 绑定会话/收发双方/消息 ID/序号，防替换与重放。
    ///
    /// 不依赖服务器，不改变 qaul / LAN / 中继的传输格式：线上只是一段带前缀的字符串。
    /// </summary>
    public sealed class E2eeV2
    {
        public const string Prefix = "E2E1:";
        public const int Version = 1;
        private const string RootSalt = "AhoChat/E2EE1/root/v2";
        private const int ReplayWindow = 128;

        private const string PrefsName = "Mchat";
        private const string KeyTofu = "e2eeV2Tofu";
        private const string KeySendSeq = "e2eeV2SendSeq";
        private const string KeyRecvHigh = "e2eeV2RecvHigh";

        private readonly Context context;
        private Func<string, byte[]> resolvePeerEdPublic;
        private LocalIdentity identity;
        private string selfId;

        private readonly object gate = new object();
        private Dictionary<string, TofuRecord> tofu = new Dictionary<string, TofuRecord>(StringComparer.Ordinal);
        private Dictionary<string, ulong> sendSeq = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private Dictionary<string, ulong> recvHigh = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<ulong>> recvWindow =
            new Dictionary<string, HashSet<ulong>>(StringComparer.Ordinal);

        public Action<string> OnLog;

        // 状态持久化节流：原来每条消息都在发送/接收线程上序列化整张表并 Apply()，
        // 联系人/会话一多就会拖慢发送与 UI。改为打脏标记，后台合并落盘。
        private bool stateDirty;
        private int saveScheduled;
        private const int SaveDebounceMs = 1500;

        private sealed class TofuRecord
        {
            public TofuRecord() { }
            public string Ed = "";
            public string X = "";
            public long At;
        }

        private sealed class Frame
        {
            public Frame() { }
            [JsonProperty("v")] public int V;
            [JsonProperty("c")] public string C = "";
            [JsonProperty("f")] public string F = "";
            [JsonProperty("t")] public string T = "";
            [JsonProperty("i")] public string I = "";
            [JsonProperty("s")] public ulong S;
            [JsonProperty("e")] public string E = "";
            [JsonProperty("k")] public string K = "";
            [JsonProperty("x")] public string X = "";
            [JsonProperty("n")] public string N = "";
            [JsonProperty("d")] public string D = "";
            [JsonProperty("g")] public string G = "";
        }

        private sealed class LocalKeys
        {
            public string Id;
            public byte[] SignSeed;
            public byte[] XPriv;
            public byte[] XPub;
        }

        public E2eeV2(Context context, LocalIdentity identity, string selfId,
                      Func<string, byte[]> resolvePeerEdPublic)
        {
            this.context = context;
            this.resolvePeerEdPublic = resolvePeerEdPublic;
            SetIdentity(identity, selfId);
            LoadState();
        }

        public void SetIdentity(LocalIdentity id, string newSelfId)
        {
            lock (gate)
            {
                identity = id;
                selfId = newSelfId;
            }
        }

        public void SetPeerResolver(Func<string, byte[]> resolver)
        {
            lock (gate) resolvePeerEdPublic = resolver;
        }

        private void Log(string s)
        {
            try { Android.Util.Log.Info("E2EE", s); } catch { }
            try { if (OnLog != null) OnLog(s); } catch { }
        }

        /* ===================== 持久化 ===================== */

        private void LoadState()
        {
            if (context == null) return;
            try
            {
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
                var jt = prefs.GetString(KeyTofu, null);
                if (!string.IsNullOrEmpty(jt))
                {
                    var d = JsonConvert.DeserializeObject<Dictionary<string, TofuRecord>>(jt);
                    if (d != null) tofu = d;
                }
                var js = prefs.GetString(KeySendSeq, null);
                if (!string.IsNullOrEmpty(js))
                {
                    var d = JsonConvert.DeserializeObject<Dictionary<string, ulong>>(js);
                    if (d != null) sendSeq = d;
                }
                var jr = prefs.GetString(KeyRecvHigh, null);
                if (!string.IsNullOrEmpty(jr))
                {
                    var d = JsonConvert.DeserializeObject<Dictionary<string, ulong>>(jr);
                    if (d != null) recvHigh = d;
                }
            }
            catch (Exception ex) { Log("读取 E2EE 状态失败: " + ex.Message); }
        }

        /// <summary>合并短时间内的多次状态变更，后台统一落盘；调用方不阻塞。</summary>
        private void MarkDirty()
        {
            lock (gate) stateDirty = true;
            if (context == null || Interlocked.Exchange(ref saveScheduled, 1) != 0) return;
            System.Threading.Tasks.Task.Run(async () =>
            {
                try { await System.Threading.Tasks.Task.Delay(SaveDebounceMs).ConfigureAwait(false); }
                catch { }
                Interlocked.Exchange(ref saveScheduled, 0);
                lock (gate)
                {
                    if (!stateDirty) return;
                    stateDirty = false;
                    SaveStateNow();
                }
            });
        }

        private void SaveStateNow()
        {
            if (context == null) return;
            try
            {
                context.GetSharedPreferences(PrefsName, FileCreationMode.Private)
                    .Edit()
                    .PutString(KeyTofu, JsonConvert.SerializeObject(tofu))
                    .PutString(KeySendSeq, JsonConvert.SerializeObject(sendSeq))
                    .PutString(KeyRecvHigh, JsonConvert.SerializeObject(recvHigh))
                    .Apply();
            }
            catch (Exception ex) { Log("保存 E2EE 状态失败: " + ex.Message); }
        }

        /* ===================== 身份与公钥 ===================== */

        private LocalKeys CurrentKeys(string conv)
        {
            var id = identity;
            var sid = selfId;
            if (id == null) return null;

            byte[] seed, edPub, signSeed;
            string myId;
            if (Convs.IsQaulDm(conv))
            {
                seed = id.QaulSeed;
                edPub = id.QaulPublic;
                signSeed = id.QaulSeed;
                myId = id.QaulPeerId;
            }
            else
            {
                seed = id.SignSeed;
                edPub = id.SignPublic;
                signSeed = id.SignSeed;
                myId = sid;
            }
            if (seed == null || edPub == null || signSeed == null || string.IsNullOrEmpty(myId)) return null;
            return new LocalKeys
            {
                Id = myId,
                SignSeed = signSeed,
                XPriv = Curve25519.Ed25519ToX25519Private(seed),
                XPub = Curve25519.Ed25519ToX25519Public(edPub)
            };
        }

        /// <summary>从 qaul PeerId（identity-multihash）里取出内嵌的 Ed25519 公钥。</summary>
        public static byte[] QaulEdPublicOf(string peerB58)
        {
            if (string.IsNullOrEmpty(peerB58)) return null;
            try
            {
                var raw = Base58.Decode(peerB58);
                if (raw == null || raw.Length != 38) return null;
                if (raw[2] != 0x08 || raw[3] != 0x01 || raw[4] != 0x12 || raw[5] != 0x20) return null;
                var pub = new byte[32];
                Buffer.BlockCopy(raw, 6, pub, 0, 32);
                return pub;
            }
            catch { return null; }
        }

        private byte[] PeerEdPublic(string conv, string peerId)
        {
            // qaul 身份自带公钥，直接取，不用设备发现的缓存（缓存可能过期或被污染）。
            if (Convs.IsQaulDm(conv)) return QaulEdPublicOf(peerId);

            Func<string, byte[]> resolver;
            lock (gate) resolver = resolvePeerEdPublic;

            byte[] fromResolver = null;
            if (resolver != null)
            {
                try { fromResolver = resolver(peerId); } catch { }
            }
            lock (gate)
            {
                TofuRecord rec;
                if (tofu.TryGetValue(peerId ?? "", out rec) && !string.IsNullOrEmpty(rec.Ed))
                {
                    var pinned = LocalIdentity.Unhex(rec.Ed);
                    if (pinned == null)
                    {
                        // 兼容旧版误写成 Base64 的 TOFU 记录：就地升级为 Hex，
                        // 否则升级后所有已建立信任的私聊都会在第二句话被拒。
                        byte[] legacy = Unb64(rec.Ed);
                        if (legacy != null && legacy.Length == 32)
                        {
                            pinned = legacy;
                            rec.Ed = LocalIdentity.Hex(legacy);
                            if (!string.IsNullOrEmpty(rec.X))
                            {
                                byte[] lx = Unb64(rec.X);
                                if (lx != null && lx.Length == 32) rec.X = LocalIdentity.Hex(lx);
                            }
                            stateDirty = true;
                            MarkDirty();
                        }
                    }
                    // 设备发现给出了新公钥：只有与已锁定指纹一致才接受，绝不静默改信。
                    if (fromResolver == null || BytesEqual(fromResolver, pinned)) return pinned;
                    return null;
                }
            }
            return fromResolver;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private string ExpectedPeer(string conv)
        {
            if (Convs.IsQaulDm(conv)) return Convs.QaulPeerOf(conv);
            var sid = selfId;
            return Convs.DmPeer(conv, sid);
        }

        /* ===================== 帧编解码 ===================== */

        public static bool IsSealed(string text)
        {
            return !string.IsNullOrEmpty(text) && text.StartsWith(Prefix, StringComparison.Ordinal);
        }

        private static string B64(byte[] b) { return Convert.ToBase64String(b ?? new byte[0]); }

        private static byte[] Unb64(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return Convert.FromBase64String(s); } catch { return null; }
        }

        /// <summary>AEAD 的确定性附加数据；顺序固定，且不含密文本身（加密前还拿不到）。</summary>
        private static byte[] Aad(Frame f)
        {
            var fields = new[]
            {
                f.V.ToString(), f.C ?? "", f.F ?? "", f.T ?? "", f.I ?? "",
                f.S.ToString(), f.E ?? "", f.K ?? "", f.X ?? "", f.N ?? ""
            };
            return Encoding.UTF8.GetBytes("AhoChat/E2EE1/aad|" + string.Join("\u001f", fields));
        }

        /// <summary>Ed25519 签名输入 = AAD + 密文；既绑定头部，也绑定正文。</summary>
        private static byte[] SignInput(Frame f)
        {
            var aad = Aad(f);
            var d = Encoding.UTF8.GetBytes(f.D ?? "");
            var buf = new byte[aad.Length + 1 + d.Length];
            Buffer.BlockCopy(aad, 0, buf, 0, aad.Length);
            buf[aad.Length] = 0x1F;
            Buffer.BlockCopy(d, 0, buf, aad.Length + 1, d.Length);
            return buf;
        }

        private static byte[] DeriveKey(byte[] staticShared, byte[] ephShared, ulong seq)
        {
            var root = Hkdf.Extract(Encoding.UTF8.GetBytes(RootSalt), staticShared);
            var prk = Hkdf.Extract(root, ephShared);
            var info = Encoding.UTF8.GetBytes("msg|" + seq);
            return Hkdf.Expand(prk, info, 32);
        }

        /* ===================== 出站 ===================== */

        /// <summary>加密一条私聊正文；失败返回 null（调用方必须阻止明文出站）。</summary>
        public string Seal(string conv, string peerId, string msgId, string payloadJson)
        {
            if (string.IsNullOrEmpty(conv) || !Convs.IsDm(conv)) return null;
            if (string.IsNullOrEmpty(peerId)) peerId = ExpectedPeer(conv);
            if (string.IsNullOrEmpty(peerId)) return null;

            var local = CurrentKeys(conv);
            var peerEd = PeerEdPublic(conv, peerId);
            if (local == null || peerEd == null) return null;

            byte[] peerX;
            if (Convs.IsQaulDm(conv))
            {
                // qaul 身份已经内嵌在 PeerId 里，帧里的公钥必须与之一致，杜绝替换公钥。
                if (!BytesEqual(peerEd, QaulEdPublicOf(peerId))) return null;
                peerX = Curve25519.Ed25519ToX25519Public(peerEd);
            }
            else
            {
                peerX = Curve25519.Ed25519ToX25519Public(peerEd);
            }
            if (peerX == null) return null;

            ulong seq;
            lock (gate)
            {
                ulong cur;
                sendSeq.TryGetValue(conv, out cur);
                seq = cur + 1;
                sendSeq[conv] = seq;
                stateDirty = true;
            }
            MarkDirty();

            var ephSeed = Curve25519.RandomSeed();
            var ephPub = Curve25519.X25519PublicKey(ephSeed);
            var staticShared = Curve25519.X25519SharedSecret(local.XPriv, peerX);
            var ephShared = Curve25519.X25519SharedSecret(ephSeed, peerX);
            var key = DeriveKey(staticShared, ephShared, seq);

            // K 是「发送方签名公钥」，不是对端公钥：接收方用它验 Ed25519 签名。
            var f = new Frame
            {
                V = Version,
                C = conv,
                F = local.Id,
                T = peerId,
                I = msgId ?? "",
                S = seq,
                E = B64(ephPub),
                K = B64(LocalSignPublic(conv)),
                X = B64(local.XPub),
                N = B64(MchatSeal.RandomNonce())
            };
            f.D = B64(ChaCha20Poly1305.Seal(key, Unb64(f.N),
                Encoding.UTF8.GetBytes(payloadJson ?? ""), Aad(f)));
            f.G = B64(Curve25519.Ed25519Sign(SignSeedOf(conv), SignInput(f)));
            return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(f)));
        }

        private byte[] LocalSignPublic(string conv)
        {
            var id = identity;
            if (id == null) return null;
            return Convs.IsQaulDm(conv) ? id.QaulPublic : id.SignPublic;
        }

        private byte[] SignSeedOf(string conv)
        {
            var id = identity;
            if (id == null) return null;
            return Convs.IsQaulDm(conv) ? id.QaulSeed : id.SignSeed;
        }

        /* ===================== 入站 ===================== */

        /// <summary>返回 0=非本层帧；1=解密成功；-1=密文但校验失败。</summary>
        public int Open(string conv, string text, out string payloadJson, out string error)
        {
            payloadJson = null;
            error = null;
            if (!IsSealed(text)) return 0;

            Frame f;
            try
            {
                f = JsonConvert.DeserializeObject<Frame>(Encoding.UTF8.GetString(Unb64(text.Substring(Prefix.Length))));
            }
            catch { f = null; }
            if (f == null || f.V != Version || !string.Equals(f.C, conv, StringComparison.Ordinal))
            {
                error = "E2EE 帧版本或会话不匹配";
                return -1;
            }

            var expectedPeer = ExpectedPeer(conv);
            var local = CurrentKeys(conv);
            if (local == null || string.IsNullOrEmpty(expectedPeer) ||
                !string.Equals(f.F, expectedPeer, StringComparison.Ordinal) ||
                !string.Equals(f.T, local.Id, StringComparison.Ordinal))
            {
                error = "E2EE 收发双方与会话不匹配";
                return -1;
            }

            var peerEd = PeerEdPublic(conv, expectedPeer);
            var frameEd = Unb64(f.K);
            if (peerEd == null || frameEd == null || !BytesEqual(peerEd, frameEd))
            {
                error = "未获取到对方公钥，或公钥与已锁定指纹不一致";
                return -1;
            }
            var peerX = Curve25519.Ed25519ToX25519Public(peerEd);
            if (peerX == null || !BytesEqual(peerX, Unb64(f.X)))
            {
                error = "E2EE 静态公钥校验失败";
                return -1;
            }
            var sig = Unb64(f.G);
            if (sig == null || !Curve25519.Ed25519Verify(peerEd, SignInput(f), sig))
            {
                error = "E2EE 签名校验失败（可能有人冒充）";
                return -1;
            }

            // 重放窗口必须在 AEAD 认证通过之后才提交：
            // 头部字段全是公开的，攻击者可以伪造一个 seq 很大的无效密文，
            // 旧实现会先把它记进窗口，导致随后真正到达的同序号消息被当成重放丢弃（DoS）。
            var staticShared = Curve25519.X25519SharedSecret(local.XPriv, peerX);
            var ephShared = Curve25519.X25519SharedSecret(local.XPriv, Unb64(f.E));
            var key = DeriveKey(staticShared, ephShared, f.S);
            var plain = ChaCha20Poly1305.Open(key, Unb64(f.N), Unb64(f.D), Aad(f));
            if (plain == null)
            {
                error = "E2EE 解密失败（密文被篡改或密钥不匹配）";
                return -1;
            }

            if (!CommitReplay(conv + "|" + expectedPeer, f.S))
            {
                error = "E2EE 重放消息已丢弃";
                return -1;
            }

            lock (gate)
            {
                // 必须与 PeerEdPublic 的读取方式一致（Unhex），否则第二条消息起就因
                // "锁定指纹解析失败" 被拒 —— 首条消息能过只是因为那时还没有 TOFU 记录。
                tofu[expectedPeer] = new TofuRecord
                {
                    Ed = LocalIdentity.Hex(peerEd),
                    X = LocalIdentity.Hex(peerX),
                    At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                stateDirty = true;
            }
            MarkDirty();
            payloadJson = Encoding.UTF8.GetString(plain);
            return 1;
        }

        /// <summary>只有签名与 AEAD 都通过后才推进重放窗口，避免未认证帧污染状态。</summary>
        private bool CommitReplay(string key, ulong seq)
        {
            lock (gate)
            {
                ulong high;
                recvHigh.TryGetValue(key, out high);
                HashSet<ulong> win;
                if (!recvWindow.TryGetValue(key, out win))
                {
                    win = new HashSet<ulong>();
                    recvWindow[key] = win;
                }
                if (seq <= high)
                {
                    // 窗口内未见过的小序号仍可接收（乱序到达），重复或过旧的一律拒绝。
                    if (win.Contains(seq) || high - seq >= ReplayWindow) return false;
                    win.Add(seq);
                    stateDirty = true;
                    MarkDirty();
                    return true;
                }
                recvHigh[key] = seq;
                win.Add(seq);
                while (win.Count > ReplayWindow)
                {
                    ulong min = ulong.MaxValue;
                    foreach (var s in win) if (s < min) min = s;
                    win.Remove(min);
                }
                stateDirty = true;
                MarkDirty();
                return true;
            }
        }

        private static string EncodeFrame(Frame f)
        {
            return Prefix + Convert.ToBase64String(
                Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(f)));
        }

        /* ===================== 状态展示 ===================== */

        public string StatusText(string conv)
        {
            if (!Convs.IsDm(conv)) return "E2EE v2 仅用于私聊";
            var peer = ExpectedPeer(conv);
            var ed = PeerEdPublic(conv, peer);
            if (ed == null) return "E2EE v2：等待对方公钥（完成设备发现后自动启用）";
            return Convs.IsQaulDm(conv)
                ? "E2EE v2：逐消息 X25519 + Ed25519 身份绑定（PeerId 可信）"
                : "E2EE v2：逐消息 X25519 + Ed25519 身份绑定（已锁定指纹）";
        }

        public string Fingerprint(string conv)
        {
            if (!Convs.IsDm(conv)) return "";
            var peer = ExpectedPeer(conv);
            var ed = PeerEdPublic(conv, peer);
            if (ed == null) return "";
            var x = Curve25519.Ed25519ToX25519Public(ed);
            var buf = new byte[ed.Length + (x == null ? 0 : x.Length)];
            Buffer.BlockCopy(ed, 0, buf, 0, ed.Length);
            if (x != null) Buffer.BlockCopy(x, 0, buf, ed.Length, x.Length);
            var h = LocalIdentity.Sha256(buf);
            return LocalIdentity.Grouped(LocalIdentity.Hex(h));
        }

        public bool IsReady(string conv)
        {
            if (!Convs.IsDm(conv)) return false;
            return PeerEdPublic(conv, ExpectedPeer(conv)) != null;
        }

        /// <summary>自检：双方派生一致、篡改拒绝、重放拒绝。不落盘、不依赖网络。</summary>
        public static string SelfTest()
        {
            try
            {
                var a = LocalIdentity.Generate();
                var b = LocalIdentity.Generate();
                var conv = Convs.Dm(a.MchatId, b.MchatId);
                var ma = new E2eeV2(null, a, a.MchatId, id => id == b.MchatId ? b.SignPublic : null);
                var mb = new E2eeV2(null, b, b.MchatId, id => id == a.MchatId ? a.SignPublic : null);

                if (!Convs.IsDm(conv)) return "自检失败：会话格式不是私聊";
                var peerEd = ma.PeerEdPublic(conv, b.MchatId);
                if (peerEd == null || peerEd.Length != 32) return "自检失败：对方公钥解析为空";
                var peerX = Curve25519.Ed25519ToX25519Public(peerEd);
                if (peerX == null) return "自检失败：Ed25519→X25519 转换失败";
                if (a.SignSeed == null || a.SignPublic == null || string.IsNullOrEmpty(a.MchatId))
                    return "自检失败：本机身份字段缺失 seed=" + (a.SignSeed == null ? -1 : a.SignSeed.Length)
                        + " pub=" + (a.SignPublic == null ? -1 : a.SignPublic.Length)
                        + " id=" + a.MchatId;
                var localXPub = Curve25519.Ed25519ToX25519Public(a.SignPublic);
                if (localXPub == null) return "自检失败：本机 Ed25519→X25519 转换失败";
                var localKeys = ma.CurrentKeys(conv);
                if (localKeys == null || localKeys.XPriv == null || localKeys.XPub == null)
                    return "自检失败：本机密钥不可用";

                var wire = ma.Seal(conv, b.MchatId, "selftest-1", "hello-e2ee");
                if (string.IsNullOrEmpty(wire)) return "自检失败：无法生成密文（公钥/身份检查未通过）";

                string plain, err;
                if (mb.Open(conv, wire, out plain, out err) != 1 || plain != "hello-e2ee")
                    return "自检失败：双方解密不一致 " + err;

                var chars = wire.ToCharArray();
                var pos = Prefix.Length + 20;
                chars[pos] = chars[pos] == 'A' ? 'B' : 'A';
                string bad;
                if (mb.Open(conv, new string(chars), out bad, out err) != -1)
                    return "自检失败：篡改未被拒绝";

                string replay;
                if (mb.Open(conv, wire, out replay, out err) != -1)
                    return "自检失败：重放未被拒绝";

                // 签名有效但密文无效的"高序号毒帧"不得污染重放窗口，
                // 否则随后真正到达的小序号消息会被误杀。
                var poisonWire = ma.Seal(conv, b.MchatId, "selftest-poison", "will-be-corrupted");
                var poison = JsonConvert.DeserializeObject<Frame>(
                    Encoding.UTF8.GetString(Unb64(poisonWire.Substring(Prefix.Length))));
                poison.S = 9000;
                poison.D = B64(new byte[48]);
                poison.G = B64(Curve25519.Ed25519Sign(a.SignSeed, SignInput(poison)));
                string ignored;
                int poisonResult = mb.Open(conv, EncodeFrame(poison), out ignored, out err);
                if (poisonResult != -1)
                    return "自检失败：伪造密文未被拒绝 result=" + poisonResult;
                string poisonErr = err;

                var nextWire = ma.Seal(conv, b.MchatId, "selftest-next", "after-poison");
                string next;
                if (mb.Open(conv, nextWire, out next, out err) != 1 || next != "after-poison")
                    return "自检失败：无效高序号帧污染了重放窗口 poisonErr=" + poisonErr + " nextErr=" + err;

                return "E2EE v2 自检通过：双方一致 / 篡改拒绝 / 重放拒绝 / 毒帧不污染窗口";
            }
            catch (Exception ex)
            {
                return "自检失败：" + ex.Message;
            }
        }
    }
}
