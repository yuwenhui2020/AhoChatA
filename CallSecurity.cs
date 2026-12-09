// ============================================================
// 通话安全层：媒体密钥派生 + 视频分片 AEAD + 信令组识别
//
// 修复的中间人漏洞（原实现）：
//   · 通话信令走 BroadcastFrame(conv=null) → 明文广播，可伪造来电/篡改 mode/改 IP。
//   · 语音媒体密钥 = PBKDF2(自己ID + 对方ID + 固定盐)：ID 公开，谁都能算出密钥。
//   · 视频分片完全没有加密，抓包即看画面。
//
// 本模块的安全模型：
//   1) 信令：改走 qaul 的 SendToPeerInGroup（Noise-KK 认证加密），中间人没有双方
//      私钥无法伪造/篡改；qaul 自带 nonce 递增 + 容器签名去重，防重放。
//      用专用 group_id 送达，对端识别后转给通话模块，不落聊天记录。
//   2) 媒体密钥：从 qaul 已认证 KK 会话密钥 HKDF 派生，语音/视频用不同 info 隔离。
//      没有已认证会话时返回 false —— 通话宁可失败，也不降级到公开 ID 派生。
//   3) 视频：每片用 ChaCha20-Poly1305 加密，随机 12 字节 nonce 随包携带，
//      AAD 固定域分隔防跨通话重放；密钥来自 KK 会话，中间人无法查看/注入画面。
// ============================================================
using System;
using System.Security.Cryptography;
using System.Text;

namespace AhoChatA
{
    internal static class CallSecurity
    {
        private const string Domain = "AhoChat/call/v1|";
        private const string InfoAudio = "audio";
        private const string InfoVideo = "video";

        /// <summary>通话信令专用 qaul group_id（16 字节）。对端 OnGroupChat 识别它但不落聊天记录。</summary>
        internal static readonly byte[] SignalGroupId = MakeSignalGroupId();

        private static byte[] MakeSignalGroupId()
        {
            using (var sha = SHA256.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes("AhoChat/call-signal-group/v1"));
                var g = new byte[16];
                Buffer.BlockCopy(h, 0, g, 0, 16);
                return g;
            }
        }

        internal static bool IsSignalGroup(byte[] gid)
        {
            if (gid == null || gid.Length != SignalGroupId.Length) return false;
            for (int i = 0; i < gid.Length; i++) if (gid[i] != SignalGroupId[i]) return false;
            return true;
        }

        internal static string SignalGroupHex { get { return LocalIdentity.Hex(SignalGroupId); } }

        /* ===================== 会话密钥派生 ===================== */

        /// <summary>
        /// 取 qaul 已认证 KK 会话的出站/入站密钥（Phase==1）。
        /// 返回 false 表示会话未建立 —— 调用方必须拒绝通话，不得降级到公开 ID 派生。
        /// 出站用 SendKey，入站用 RecvKey（对端出站 = 本端入站，Noise-KK 双向密钥对称）。
        /// </summary>
        private static bool SessionKeys(QaulCrypto crypto, string peer, out byte[] send, out byte[] recv)
        {
            send = null; recv = null;
            if (crypto == null || string.IsNullOrEmpty(peer)) return false;
            QaulSession s = null;
            try { s = crypto.SessionOf(peer); } catch { }
            if (s == null || s.Phase != 1) return false;
            try { send = s.SendKeyBytes(); recv = s.RecvKeyBytes(); }
            catch { return false; }
            return send != null && send.Length >= 32 && recv != null && recv.Length >= 32;
        }

        /// <summary>
        /// HKDF info 绝不能带「本端看到的对端 ID」：A 端用 B_id、B 端用 A_id，
        /// 即便两把会话密钥互为对称（A.send == B.recv），派生出的密钥也会因 info
        /// 不同而各算各的——真机现场表现为语音静音、视频全黑（密文全部 AEAD 失败）。
        /// qaul 会话本身已是 per-peer 隔离（每条 KK 会话只对应一个对端），
        /// 跨通话/跨用户的绑定由媒体 AAD（双方 ID 字典序拼接）负责，info 用固定域即可。
        /// </summary>
        private static void DeriveSessionKey(byte[] seed, string info, out byte[] key)
        {
            var prk = Hkdf.Extract(Encoding.UTF8.GetBytes(Domain), seed);
            key = Hkdf.Expand(prk, Encoding.UTF8.GetBytes(info), 32);
        }

        /// <summary>语音媒体密钥：out=发出方向，in=接收方向。</summary>
        internal static bool AudioKeyFor(QaulCrypto crypto, string peer, out byte[] outKey, out byte[] inKey)
        {
            outKey = null; inKey = null;
            byte[] send, recv;
            if (!SessionKeys(crypto, peer, out send, out recv)) return false;
            // info 用固定域（不带 peer）：会话密钥已 per-peer 隔离，带 peer 会破坏两端对称。
            DeriveSessionKey(send, InfoAudio + "|v2", out outKey);
            DeriveSessionKey(recv, InfoAudio + "|v2", out inKey);
            return true;
        }

        /// <summary>视频媒体密钥：与语音隔离。</summary>
        internal static bool VideoKeyFor(QaulCrypto crypto, string peer, out byte[] outKey, out byte[] inKey)
        {
            outKey = null; inKey = null;
            byte[] send, recv;
            if (!SessionKeys(crypto, peer, out send, out recv)) return false;
            DeriveSessionKey(send, InfoVideo + "|v2", out outKey);
            DeriveSessionKey(recv, InfoVideo + "|v2", out inKey);
            return true;
        }

        /// <summary>
        /// 兜底媒体密钥：qaul KK 会话尚未建立时用「已锁定的 Ed25519 身份公钥」做 X25519。
        /// 这不是公开 ID 派生——对方公钥来自发现包里的完整公钥并与 TOFU 指纹绑定，
        /// 没有对方私钥的中间人算不出共享秘密。域分隔与双方 ID 排序保证语音/视频、
        /// 收发方向互不串用，双方派生结果一致。
        /// </summary>
        internal static bool IdentityKeyFor(byte[] localQaulSeed, string localId,
                                            string peerQaulKeyHex, string peerId, bool video,
                                            out byte[] outKey, out byte[] inKey)
        {
            outKey = null; inKey = null;
            if (localQaulSeed == null || localQaulSeed.Length != 32
                || string.IsNullOrEmpty(peerQaulKeyHex) || string.IsNullOrEmpty(peerId)) return false;
            try
            {
                var ed = LocalIdentity.Unhex(peerQaulKeyHex);
                var peerX = ed == null ? null : Curve25519.Ed25519ToX25519Public(ed);
                if (peerX == null) return false;
                var priv = Curve25519.Ed25519ToX25519Private(localQaulSeed);
                var shared = Curve25519.X25519SharedSecret(priv, peerX);
                if (shared == null) return false;

                bool iAmFirst = string.CompareOrdinal(localId, peerId) <= 0;
                string a = iAmFirst ? localId : peerId;
                string b = iAmFirst ? peerId : localId;
                string pair = a + "|" + b;
                var prk = Hkdf.Extract(Encoding.UTF8.GetBytes(Domain + "identity|"), shared);
                var info = (video ? InfoVideo : InfoAudio) + "|" + pair + "|";
                var forward = Hkdf.Expand(prk, Encoding.UTF8.GetBytes(info + "a2b"), 32);
                var backward = Hkdf.Expand(prk, Encoding.UTF8.GetBytes(info + "b2a"), 32);
                // a→b 的密文必须正好是 b 的入站密钥，反之亦然。
                outKey = iAmFirst ? forward : backward;
                inKey = iAmFirst ? backward : forward;
                return true;
            }
            catch { return false; }
        }

        /// <summary>启动自检：两端身份派生一致、方向对称、音视频隔离。</summary>
        internal static string SelfTest()
        {
            try
            {
                var a = LocalIdentity.Generate();
                var b = LocalIdentity.Generate();
                byte[] ao, ai, bo, bi;
                if (!IdentityKeyFor(a.QaulSeed, a.MchatId, b.QaulKeyHex, b.MchatId, true, out ao, out ai)
                    || !IdentityKeyFor(b.QaulSeed, b.MchatId, a.QaulKeyHex, a.MchatId, true, out bo, out bi))
                    return "通话密钥自检失败：派生失败";
                if (!Same(ao, bi) || !Same(ai, bo))
                    return "通话密钥自检失败：收发方向不对称";
                byte[] av, bv, ignore;
                if (!IdentityKeyFor(a.QaulSeed, a.MchatId, b.QaulKeyHex, b.MchatId, false, out av, out ignore)
                    || !IdentityKeyFor(b.QaulSeed, b.MchatId, a.QaulKeyHex, a.MchatId, false, out bv, out ignore))
                    return "通话密钥自检失败：语音派生失败";
                if (Same(av, ao) || Same(bv, bo)) return "通话密钥自检失败：音视频未隔离";
                return "通话身份密钥自检通过：双向对称 / 音视频隔离";
            }
            catch (Exception ex) { return "通话密钥自检异常: " + ex.Message; }
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
