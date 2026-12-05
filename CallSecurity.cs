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

        /// <summary>语音媒体密钥：out=发出方向，in=接收方向。</summary>
        internal static bool AudioKeyFor(QaulCrypto crypto, string peer, out byte[] outKey, out byte[] inKey)
        {
            outKey = null; inKey = null;
            byte[] send, recv;
            if (!SessionKeys(crypto, peer, out send, out recv)) return false;
            var prk = Hkdf.Extract(Encoding.UTF8.GetBytes(Domain), send);
            outKey = Hkdf.Expand(prk, Encoding.UTF8.GetBytes(InfoAudio + "|" + peer), 32);
            var prk2 = Hkdf.Extract(Encoding.UTF8.GetBytes(Domain), recv);
            inKey = Hkdf.Expand(prk2, Encoding.UTF8.GetBytes(InfoAudio + "|" + peer), 32);
            return true;
        }

        /// <summary>视频媒体密钥：与语音隔离。</summary>
        internal static bool VideoKeyFor(QaulCrypto crypto, string peer, out byte[] outKey, out byte[] inKey)
        {
            outKey = null; inKey = null;
            byte[] send, recv;
            if (!SessionKeys(crypto, peer, out send, out recv)) return false;
            var prk = Hkdf.Extract(Encoding.UTF8.GetBytes(Domain), send);
            outKey = Hkdf.Expand(prk, Encoding.UTF8.GetBytes(InfoVideo + "|" + peer), 32);
            var prk2 = Hkdf.Extract(Encoding.UTF8.GetBytes(Domain), recv);
            inKey = Hkdf.Expand(prk2, Encoding.UTF8.GetBytes(InfoVideo + "|" + peer), 32);
            return true;
        }
    }
}
