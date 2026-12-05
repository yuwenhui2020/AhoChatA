// ============================================================
// HTTPS 中转站证书锁定（TOFU：Trust On First Use）
//
// 背景：自建中转站常用自签证书，原来 RelayHttpTransport 里
// ServerCertificateCustomValidationCallback = return true 会信任任意证书，
// 攻击者自签一张证书就能冒充中继、读取并篡改全部流量（教科书级中间人漏洞）。
//
// 策略：
//   · 首次连接某台中继：把它的证书 SHA-256 指纹记入私有 SharedPreferences，放行。
//   · 之后每次连接：计算指纹，与已记录值逐字节比对；
//     一致 → 放行；不一致 → 拒绝并告警（可能是中间人换证书，也可能是中继合法换证，
//     两种都要求用户显式确认，不让程序擅自接受新证书）。
//   · 用户提供"重置锁定"入口：确认是合法换证后，主动清掉旧指纹再连一次，
//     重新进入"首次"流程。
//
// 注意：这是按 host+port 分别锁定的；同一台中继换端口视为不同目标，需各自首次信任。
// WebSocket 路径在 Xamarin 上无法挂 per-socket 证书回调，仍走系统默认校验：
// 自签证书的 WSS 会被系统拒绝、自动回退到长轮询（那条路走本锁定），因此不会出现
// "绕过锁定"的情况；合法 CA 证书的 WSS 由系统 CA 体系校验，同样安全。
// ============================================================
using System;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Android.App;
using Android.Content;

namespace AhoChatA
{
    internal static class RelayCertPin
    {
        private const string PrefsName = "AhoRelayCertPin";
        private const string KeyPrefix = "fp_";

        /// <summary>指纹变化回调：参数 = host:port, 旧指纹, 新指纹。</summary>
        internal static Action<string, string, string> OnPinChanged;

        private static ISharedPreferences Prefs
        {
            get { return Application.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private); }
        }

        /// <summary>把证书算成稳定指纹（SHA-256 over DER，冒号分隔十六进制）。</summary>
        internal static string Fingerprint(X509Certificate2 cert)
        {
            if (cert == null) return null;
            var der = cert.RawData;
            if (der == null || der.Length == 0) return null;
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(der);
                var sb = new StringBuilder(hash.Length * 3);
                for (int i = 0; i < hash.Length; i++)
                {
                    if (i > 0) sb.Append(':');
                    sb.Append(hash[i].ToString("X2"));
                }
                return sb.ToString();
            }
        }

        /// <summary>证书校验回调，挂到 HttpClientHandler.ServerCertificateCustomValidationCallback。</summary>
        internal static bool Validate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
        {
            var req = sender as System.Net.Http.HttpRequestMessage;
            string authority;
            if (req != null && req.RequestUri != null)
                authority = req.RequestUri.Host + ":" + req.RequestUri.Port;
            else
                authority = "unknown";

            var x509 = cert as X509Certificate2;
            if (x509 == null)
            {
                try { x509 = new X509Certificate2(cert == null ? new byte[0] : cert.GetRawCertData()); }
                catch { return false; }
            }

            string fp = Fingerprint(x509);
            if (string.IsNullOrEmpty(fp)) return false;

            string key = KeyPrefix + authority;
            string pinned = null;
            try { pinned = Prefs.GetString(key, null); } catch { }

            if (string.IsNullOrEmpty(pinned))
            {
                // 首次：记下指纹并放行（TOFU）。告警交由上层日志，不在回调里弹 UI。
                // 安全边界：TOFU 防的是"后续连接证书被换"（中间人替换），
                // 不防"首次连接就被中间人抢先接入"。后者需线下比对指纹（设置页展示）。
                try { Prefs.Edit().PutString(key, fp).Apply(); } catch { }
                Android.Util.Log.Warn("RelayPin", "首次信任中继证书 " + authority + " → " + fp);
                return true;
            }

            if (string.Equals(pinned, fp, StringComparison.OrdinalIgnoreCase)) return true;

            // 指纹不匹配：拒绝。不擅自更新，交给用户确认后调 ResetPin 重建信任。
            Android.Util.Log.Error("RelayPin",
                "中继证书指纹变化，已拒绝连接！" + authority + "\n旧: " + pinned + "\n新: " + fp);
            try
            {
                var h = OnPinChanged;
                if (h != null) h(authority, pinned, fp);
            }
            catch { }
            return false;
        }

        /// <summary>当前锁定的指纹（未锁定返回 null），供设置页展示。</summary>
        internal static string Pinned(string host, int port)
        {
            if (string.IsNullOrEmpty(host)) return null;
            try { return Prefs.GetString(KeyPrefix + host + ":" + port, null); }
            catch { return null; }
        }

        /// <summary>用户确认合法换证后调用：清掉旧指纹，下次连接重新 TOFU。</summary>
        internal static void Reset(string host, int port)
        {
            if (string.IsNullOrEmpty(host)) return;
            try { Prefs.Edit().Remove(KeyPrefix + host + ":" + port).Apply(); }
            catch { }
        }
    }
}
