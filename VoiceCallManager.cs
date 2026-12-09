using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Media;
using Android.Media.Audiofx;
using Android.Bluetooth;
using Android.OS;
using Android.Views;
using Newtonsoft.Json;
using Android.Util;
using Java.Nio;

namespace AhoChatA
{
    /// <summary>通话形态。</summary>
    public enum CallMode { Audio = 0, Video = 1 }

    /// <summary>通话阶段。</summary>
    public enum CallPhase { Idle, Dialing, Ringing, Active }

    /// <summary>通话中的一名参与者（主讲人之外的附加成员）。</summary>
    public sealed class CallParticipant
    {
        public string PeerId;
        public string Name;
        public string Ip;
        public int StreamId;         //  allotted video streamId (>=2)
        public bool VideoEnabled;
    }

    /// <summary>给界面用的一份只读快照（每次状态变化都是新对象，避免跨线程读写竞态）。</summary>
    public sealed class CallSnapshot
    {
        public CallPhase Phase = CallPhase.Idle;
        public CallMode Mode = CallMode.Audio;
        public string PeerId;
        public string PeerName;
        public string PeerIp;
        public string Note = "";
        public bool Muted;
        public bool Speaker = true;
        public bool FromMe;          // 是否本端发起
        public int ElapsedSec;       // 通话时长
        public string RouteText = "";  // 到对端的消息路径（经 N 跳 + 每跳 id/ip）
        // 多方：附加参与者（不含主 PeerId）。单聊时为空。
        public System.Collections.Generic.List<CallParticipant> Participants =
            new System.Collections.Generic.List<CallParticipant>();
    }

    /// <summary>
    /// 点对点通话（语音 / 视频），局域网直连，不走任何服务器。
    ///
    /// 信令：复用局域网 TCP 广播通道（kind=callsignal），带 to 字段点对点过滤；
    /// 媒体：语音 UDP PCM 16k/单声道，视频 UDP H.264（见 CallVideoEngine），
    ///       双方都绑同一个本地端口，往对端同端口发，天然双向。
    ///
    /// 为什么不用 SIP/SDP/WebRTC：双方 IP 已知、无 NAT，协商过程没有意义。
    /// 参照 meshenger 的取舍——它用 WebRTC 是因为 Java 侧有现成库，而我们这边
    /// 自研一条 UDP 通道反而更小、更可控、也更容易排查。
    /// </summary>
    public class VoiceCallManager
    {
        public const int AudioPort = 45790;
        public const int VideoPort = 45792;

        private static VoiceCallManager _current;
        public static VoiceCallManager Current { get { return _current; } }

        private readonly Context _ctx;
        private readonly MchatBridge _bridge;

        private UdpClient _udp;
        private CancellationTokenSource _cts;
        private AudioRecord _recorder;
        private AudioTrack _player;
        private Android.Media.AudioManager _audio;
        private AcousticEchoCanceler _aec;
        private NoiseSuppressor _ns;
        private AutomaticGainControl _agc;
        private int _savedMode = -1, _savedSpeaker = -1;
        private bool _useBluetooth;
        private long _lastMediaRx;   // 最近一次收到对方媒体包的时刻(ms, SystemClock)
        private bool _reinviteSent;  // 本轮静默期内是否已发过重连信令，避免反复发送
        private long _lastKeyReq;    // 上次发送「补关键帧」信令的时刻，用于限流
        private long _lastLossFeedback;  // 上次收到丢包反馈的时刻
        private CancellationTokenSource _watchdogCts;  // 媒体看门狗独立令牌，避免被音频重建取消

        // 带宽估计：基于丢包反馈和 RTT 自适应调整视频码率
        private long _estimatedBandwidthBps = 2_000_000; // 初始 2Mbps
        private const long MinBandwidthBps = 300_000;    // 最低 300kbps
        private const long MaxBandwidthBps = 8_000_000;  // 最高 8Mbps

        // 抖动缓冲区：平滑网络抖动，避免音频卡顿/爆音
        private readonly JitterBuffer _jitterBuffer = new JitterBuffer(200); // 目标 200ms 缓冲
        private const int MaxJitterMs = 400;  // 最大缓冲 400ms
        private const int MinJitterMs = 50;   // 最小缓冲 50ms

        // 媒体加密：密钥来自 qaul Noise-KK 已认证会话（不再是公开 ID 派生）
        // Xamarin.Android 的 BCL AesGcm 在部分机型抛 PlatformNotSupportedException，
        // 这里改用项目自带的纯 C# AesGcmCipher，_mediaKey 非空即表示密钥就绪。
        private byte[] _mediaKey;      // 32 字节密钥（AES-256-GCM）
        // AAD 绑定通话双方身份，防止把 A 与 B 的语音包原样投给 C 的另一通会话。
        private byte[] _mediaAad;
        private byte[] _mediaNonce;    // 12 字节 nonce 前缀（随机 4 字节 + 序号 8 字节）
        private long _sendSeq = 0;     // 发送序列号（用于 nonce 生成）
        private long _recvSeq = 0;     // 已认证通过的最大接收序号（滑动窗口右端）
        private ulong _recvBitmap = 0; // 重放窗口位图：bit k 表示 seq=(_recvSeq-k) 已收过（64 包）
        private readonly object _cryptoLock = new object();

        private CallSnapshot _snap = new CallSnapshot();
        private readonly object _lock = new object();

        /// <summary>状态变化（可能来自任意线程，界面自己切主线程）。</summary>
        public event Action<CallSnapshot> StateChanged;

        // 视频（可选）
        private CallVideoSender _vtx;
        private CallVideoReceiver _vrx;
        private SurfaceTexture _localPreview;
        private Surface _remoteSurface;
        private bool _videoStarted;

        // 屏幕共享（通话内第二路流，streamId=1）
        private CallScreenSender _screenTx;
        private CallVideoAuxReceiver _screenRx;
        private Android.Media.Projection.MediaProjection _screenProjection;
        private bool _screenSharing;       // 本机是否正在共享屏幕
        private bool _peerScreenSharing;   // 对端是否正在共享屏幕

        // 多方 participants：按 streamId 索引的解码通道（主 peer 与屏幕共享不在此列）。
        private readonly System.Collections.Generic.Dictionary<int, CallVideoAuxReceiver> _participantRx =
            new System.Collections.Generic.Dictionary<int, CallVideoAuxReceiver>();
        private int _nextStreamId = 2;   // 0=摄像头主路，1=屏幕共享，2+ 分配给附加参与者

        // 通话期间持有部分 WakeLock：防止息屏后 CPU 休眠导致摄像头采集/编码线程停摆。
        // 屏幕仍可正常熄灭（PARTIAL_WAKE_LOCK 只锁 CPU，不锁屏幕），不额外耗电亮屏。
        private PowerManager.WakeLock _callWakeLock;

        /// <summary>本端预览画面旋转角（0/90/180/270）：由摄像头传感器方向 + 屏幕方向决定。</summary>
        public int LocalVideoRotation { get { try { return _vtx == null ? 0 : _vtx.DisplayRotation; } catch { return 0; } } }
        /// <summary>对端画面旋转角（0/90/180/270）：由对端视频帧头携带。</summary>
        public int RemoteVideoRotation { get { try { return _vrx == null ? 0 : _vrx.RemoteRotation; } catch { return 0; } } }
        /// <summary>当前是否使用前置摄像头（本地预览据此决定是否镜像）。</summary>
        public bool IsFrontCamera { get { try { return _vtx == null || _vtx.IsFront; } catch { return true; } } }
        /// <summary>对端解码帧真实宽高（发送端 GLES 输出正立 480x640，渲染端等比 contain）。</summary>
        public int RemoteFrameWidth { get { try { return _vrx == null ? 480 : _vrx.FrameWidth; } catch { return 480; } } }
        public int RemoteFrameHeight { get { try { return _vrx == null ? 640 : _vrx.FrameHeight; } catch { return 640; } } }
        /// <summary>对端旋转角变化（任意线程，界面切主线程应用）。参数为顺时针度数。</summary>
        public event Action<int> VideoRotationChanged;

        private CancellationTokenSource _timeoutCts;
        private const int TimeoutMs = 30000;

        // 音视频媒体帧的中继叠加层（由 MchatBridge 注入）：
        // 连了中继时，加密媒体包在 UDP 直连之外再经中继/多跳发一份，
        // 非直达场景也能通话；接收端靠 seq 滑动窗口 / 帧号去重，重复包无害。
        internal CallMediaRelay MediaRelay;
        private long _lastRelayRx;   // 最近一次经中继收到媒体包的时刻
        private int _relayRxPackets; // 本轮收到中继媒体包计数（供状态展示）

        public VoiceCallManager(Context ctx, MchatBridge bridge)
        {
            _ctx = ctx.ApplicationContext ?? ctx;
            _bridge = bridge;
            _current = this;
        }

        public CallSnapshot Snapshot
        {
            get { lock (_lock) return _snap; }
        }

        public bool IsActive()
        {
            lock (_lock) return _snap.Phase != CallPhase.Idle;
        }

        public void OnMicPermissionGranted() { }

        private bool MicOk()
        {
            try
            {
                return _ctx.CheckSelfPermission(Android.Manifest.Permission.RecordAudio)
                       == Android.Content.PM.Permission.Granted;
            }
            catch { return false; }
        }

        /* ===================== 对外动作 ===================== */

        public void Invite(string targetPeerId, string targetName) { Invite(targetPeerId, targetName, CallMode.Audio); }

        public void Invite(string targetPeerId, string targetName, CallMode mode)
        {
            CallSnapshot s;
            lock (_lock) s = _snap;

            if (s.Phase != CallPhase.Idle) { Toast(L10n.T("已在通话中")); return; }
            if (!MicOk()) { Toast(L10n.T("未获得麦克风权限")); return; }
            if (string.IsNullOrEmpty(targetPeerId)) { Toast(L10n.T("未指定通话对象")); return; }

            var ip = _bridge.ResolvePeerIp(targetPeerId);
            if (string.IsNullOrEmpty(ip)) { Toast(L10n.T("找不到对方地址，请确认同一局域网且已互相发现")); return; }

            lock (_lock)
            {
                _snap = new CallSnapshot
                {
                    Phase = CallPhase.Dialing,
                    Mode = mode,
                    PeerId = targetPeerId,
                    PeerName = targetName ?? targetPeerId,
                    PeerIp = ip,
                    FromMe = true,
                    Note = (mode == CallMode.Video ? "正在发起视频通话 " : "正在呼叫 ") + (targetName ?? targetPeerId) + "…",
                    Speaker = true
                };
            }
            Emit();
            SendSignal("call-invite", targetPeerId);
            StartTimeout();
        }

        /// <summary>
        /// 通话中邀请第三人加入：给他发一条"加入现有通话"信令，带上主持人地址。
        /// 对方接受后以独立 streamId 加入网格。返回 false 表示当前不可邀请。
        /// </summary>
        public bool InviteParticipant(string peerId, string name)
        {
            CallSnapshot s;
            lock (_lock) s = _snap;
            if (s.Phase != CallPhase.Active || s.Mode != CallMode.Video)
            {
                Toast(L10n.T("请先接通视频通话"));
                return false;
            }
            if (string.IsNullOrEmpty(peerId) || peerId == s.PeerId) { Toast(L10n.T("无效的参与者")); return false; }
            lock (_lock)
                foreach (var p in s.Participants)
                    if (p.PeerId == peerId) { Toast(L10n.T("该成员已在通话中")); return false; }

            SendSignal("call-join-invite", peerId, new Dictionary<string, object>
            {
                ["hostId"] = s.PeerId,
                ["hostIp"] = s.PeerIp ?? ""
            });
            Toast(L10n.T("已邀请 ") + (name ?? peerId));
            return true;
        }

        /// <summary>给指定参与者（streamId）绑定渲染 Surface。</summary>
        public void AttachParticipantSurface(int streamId, Surface surface)
        {
            CallVideoAuxReceiver prx;
            lock (_participantRx) _participantRx.TryGetValue(streamId, out prx);
            if (prx != null) prx.AttachSurface(surface);
        }

        public void Accept()
        {
            CallSnapshot s;
            lock (_lock) s = _snap;
            if (s.Phase != CallPhase.Ringing) return;
            if (!MicOk()) { Toast(L10n.T("未获得麦克风权限")); return; }
            if (string.IsNullOrEmpty(s.PeerIp))
            {
                var ip = _bridge.ResolvePeerIp(s.PeerId);
                if (string.IsNullOrEmpty(ip)) { Toast(L10n.T("找不到对方地址")); return; }
                lock (_lock) s.PeerIp = ip;
            }

            CancelTimeout();
            StopRing();
            SendSignal("call-accept", s.PeerId);
            // 媒体（加密）通道没建起来就绝不进入 Active —— 否则用户看到"通话中"却
            // 完全没声音，还以为对方/网络有问题，实际是安全会话未就绪。
            if (!StartAudio())
            {
                Hangup(L10n.T("无法建立加密通话：与对方的安全会话尚未就绪，请稍后重试"), true);
                return;
            }

            lock (_lock)
            {
                _snap.Phase = CallPhase.Active;
                _snap.Note = L10n.T("通话中");
            }
            RefreshRouteText();
            Emit();
            TryStartVideo();
        }

        public void Hangup() { Hangup(null, true); }

        /// <summary>挂断（notifyPeer=false 用于对方已挂断的场景，避免回环信令）。</summary>
        public void Hangup(string reason, bool notifyPeer)
        {
            CallSnapshot s;
            lock (_lock) s = _snap;
            if (s.Phase == CallPhase.Idle) return;

            CancelTimeout();
            StopRing();
            if (notifyPeer && !string.IsNullOrEmpty(s.PeerId)) SendSignal("call-bye", s.PeerId);

            StopAudio();
            StopVideo();

            string name = s.PeerName;
            lock (_lock)
            {
                _snap = new CallSnapshot { Phase = CallPhase.Idle, Note = "" };
            }
            Emit();
            if (!string.IsNullOrEmpty(reason)) Toast(reason);
            Log.Info("Call", "通话结束" + (name != null ? "（" + name + "）" : ""));
        }

        public void SetMuted(bool muted)
        {
            lock (_lock) _snap.Muted = muted;
            Emit();
        }

        public void SetSpeaker(bool on)
        {
            lock (_lock) _snap.Speaker = on;
            UpdateAudioRoute();
            Emit();
        }

        /// <summary>按当前标志统一设置音频路由：蓝牙优先，否则在听筒/扬声器间切换。</summary>
        private void UpdateAudioRoute()
        {
            if (_audio == null) return;
            try
            {
                if (_useBluetooth)
                {
                    try { _audio.StartBluetoothSco(); } catch { }
                    _audio.BluetoothScoOn = true;
                    _audio.SpeakerphoneOn = false;
                }
                else
                {
                    try { _audio.StopBluetoothSco(); } catch { }
                    _audio.BluetoothScoOn = false;
                    _audio.SpeakerphoneOn = Snapshot.Speaker;
                }
            }
            catch { }
        }

        private bool IsBluetoothConnected()
        {
            try
            {
                var adp = BluetoothAdapter.DefaultAdapter;
                if (adp == null || !adp.IsEnabled) return false;
                int hs = (int)adp.GetProfileConnectionState(ProfileType.Headset);
                int a2 = (int)adp.GetProfileConnectionState(ProfileType.A2dp);
                return hs == (int)ProfileState.Connected || a2 == (int)ProfileState.Connected;
            }
            catch { return false; }
        }

        /// <summary>媒体活性看门狗（参照 meshenger 的链路保活/超时）：
        /// 长时间收不到对方任何媒体包 → 先要关键帧、主叫发起软重连并提示网络弱；超过阈值直接结束通话。</summary>
        private void StartWatchdog()
        {
            try { _watchdogCts?.Cancel(); } catch { }
            _watchdogCts = new CancellationTokenSource();
            var token = _watchdogCts.Token;
            Task.Run(async () =>
            {
                bool warned = false;
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(2000, token);
                    CallSnapshot s;
                    lock (_lock) s = _snap;
                    if (s.Phase != CallPhase.Active) { warned = false; _reinviteSent = false; continue; }
                    long idle = Android.OS.SystemClock.ElapsedRealtime() - _lastMediaRx;
                    if (idle > 20000)
                    {
                        Hangup(L10n.T("连接中断，通话已结束"), true);
                        return;
                    }
                    else if (idle > 8000)
                    {
                        if (!warned) { warned = true; Toast(L10n.T("网络不稳定")); }
                        try { _vtx?.RequestKeyFrame(); } catch { }
                        // 主叫发起软重连（meshenger 式保活/重连）：让对端也重建媒体链路
                        if (!_reinviteSent && s.FromMe)
                        {
                            _reinviteSent = true;
                            if (!string.IsNullOrEmpty(s.PeerId)) SendSignal("call-reinvite", s.PeerId);
                        }
                    }
                    else { warned = false; _reinviteSent = false; }

                    // 定期更新带宽估计（无丢包时缓慢增加）
                    UpdateBandwidthEstimate(false);
                }
            }, token);
        }

        public void SwitchCamera()
        {
            try { _vtx?.SwitchCamera(); } catch { }
        }

        /* ===================== 视频挂载 ===================== */

        public void AttachLocalPreview(SurfaceTexture tex)
        {
            bool wasStarted = _videoStarted;
            _localPreview = tex;
            TryStartVideo();
            // 视频通道已起、但界面 surface 是新建的（切后台/息屏回来）：
            // 重绑 GLES 预览并把可能被系统回收的摄像头采集拉起来。
            // 首次启动时 TryStartVideo 内部已 AttachPreview，不要重复。
            if (wasStarted && _vtx != null)
            {
                try { _vtx.OnPreviewResumed(tex); }
                catch (Exception ex) { Log.Warn("Call", "恢复本机预览失败：" + ex.Message); }
            }
        }

        public void AttachRemoteSurface(Surface surface)
        {
            _remoteSurface = surface;
            if (_vrx != null) _vrx.AttachSurface(surface);
            TryStartVideo();
        }

        /// <summary>对端屏幕共享画面的 Surface（网格里的"屏幕共享 tile"）。</summary>
        public void AttachScreenSurface(Surface surface)
        {
            if (_screenRx != null) _screenRx.AttachSurface(surface);
        }

        public bool IsScreenSharing { get { return _screenSharing; } }
        public bool IsPeerScreenSharing { get { return _peerScreenSharing; } }
        public int ScreenFrameWidth { get { return _screenRx == null ? 0 : _screenRx.FrameWidth; } }
        public int ScreenFrameHeight { get { return _screenRx == null ? 0 : _screenRx.FrameHeight; } }

        /// <summary>
        /// 开始把本机屏幕作为第二路流共享给对端。projection 由 CallActivity 前台授权后取得。
        /// 复用摄像头视频的 UDP 通道与 E2EE 密钥，对端按 streamId=1 解码显示。
        /// </summary>
        public bool StartScreenShare(Android.Media.Projection.MediaProjection projection)
        {
            if (projection == null) { Toast(L10n.T("屏幕共享授权失败")); return false; }
            CallSnapshot s;
            lock (_lock) s = _snap;
            if (s.Phase != CallPhase.Active || s.Mode != CallMode.Video || string.IsNullOrEmpty(s.PeerIp))
            {
                Toast(L10n.T("请先接通视频通话再共享屏幕"));
                return false;
            }
            byte[] vout, vin;
            if (!_bridge.CallMediaKeys(s.PeerId, true, out vout, out vin) || vout == null || vin == null)
            {
                Toast(L10n.T("无法建立加密屏幕共享：安全会话尚未就绪"));
                return false;
            }
            byte[] videoKey = CombineCallKeys(vout, vin);
            string me = "";
            try { me = _bridge != null ? (_bridge.SelfId ?? "") : ""; } catch { }
            string binding = string.CompareOrdinal(me, s.PeerId) <= 0 ? me + "|" + s.PeerId : s.PeerId + "|" + me;

            try
            {
                StopScreenShare(false);
                _screenProjection = projection;
                // 复用摄像头发送端的 UDP socket（同一端口发往对端），没有则用视频密钥新建。
                var udp = _vtx != null ? _vtx.Udp : null;
                var ep = new IPEndPoint(System.Net.IPAddress.Parse(s.PeerIp), VideoPort);
                Action<byte[]> relay = null;
                var relayObj = MediaRelay;
                if (relayObj != null)
                    relay = wire => { try { relayObj.Sender?.Invoke(s.PeerId, CallMediaRelay.MediaVideo, wire); } catch { } };

                _screenTx = new CallScreenSender(_ctx, projection, udp, ep, videoKey, binding, relay);
                _screenTx.OnError += msg => new Handler(Looper.MainLooper).Post(() => Toast(msg));
                if (!_screenTx.Start())
                {
                    StopScreenShare(false);
                    return false;
                }
                _screenSharing = true;
                SendSignal("call-screen-start", s.PeerId);
                Log.Info("Call", "已开启通话内屏幕共享 → " + s.PeerIp);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Call", "开启屏幕共享失败：" + ex.Message);
                Toast(L10n.T("开启屏幕共享失败：") + ex.Message);
                StopScreenShare(false);
                return false;
            }
        }

        public void StopScreenShare(bool notifyPeer = true)
        {
            try { _screenTx?.Dispose(); } catch { }
            _screenTx = null;
            try { _screenProjection?.Stop(); } catch { }
            _screenProjection = null;
            if (_screenSharing && notifyPeer)
            {
                string pid;
                lock (_lock) pid = _snap.PeerId;
                if (!string.IsNullOrEmpty(pid)) SendSignal("call-screen-stop", pid);
            }
            _screenSharing = false;
        }

        /// <summary>本端预览与对端画面都就绪、且通话已接通、且是视频通话时才真正开流。</summary>
        public void TryStartVideo()
        {
            if (_videoStarted) return;
            CallSnapshot s;
            lock (_lock) s = _snap;
            if (s.Phase != CallPhase.Active || s.Mode != CallMode.Video) return;
            if (string.IsNullOrEmpty(s.PeerIp)) return;

            // 视频密钥同样取自 qaul 已认证会话；派生不出来就不开视频（绝不发明文画面）。
            byte[] vout, vin;
            if (!_bridge.CallMediaKeys(s.PeerId, true, out vout, out vin) || vout == null || vin == null)
            {
                Toast(L10n.T("无法建立加密视频：安全会话尚未就绪"));
                return;
            }
            byte[] videoKey = CombineCallKeys(vout, vin);
            string me = "";
            try { me = _bridge != null ? (_bridge.SelfId ?? "") : ""; } catch { }
            string videoBinding = string.CompareOrdinal(me, s.PeerId) <= 0
                ? me + "|" + s.PeerId : s.PeerId + "|" + me;

            try
            {
                if (_vrx == null)
                {
                    _vrx = new CallVideoReceiver(VideoPort);
                    _vrx.SetKey(videoKey, videoBinding);
                    // 对端画面旋转角（视频帧头携带）→ 界面把远端 TextureView 转正
                    _vrx.OnRotationChanged += deg =>
                    {
                        try { VideoRotationChanged?.Invoke(deg); } catch { }
                    };
                    // 解码帧尺寸确定/变化时重算 transform（发送端 GLES 输出竖屏尺寸）
                    _vrx.OnFrameSizeChanged += () =>
                    {
                        try { VideoRotationChanged?.Invoke(_vrx.RemoteRotation); } catch { }
                    };
                    // 连续丢帧 / 解码停滞时请对端立刻补一个关键帧（PLI），别干等下一个周期 IDR
                    _vrx.OnNeedKeyFrame += () =>
                    {
                        long t = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                        if (t - _lastKeyReq < 300) return;   // 限流，避免连续丢帧时刷屏
                        _lastKeyReq = t;
                        string pid;
                        lock (_lock) pid = _snap.PeerId;
                        if (!string.IsNullOrEmpty(pid)) SendSignal("call-video-key", pid);
                    };
                    // 对端网络丢包严重，请本端降码率（自适应码率反馈）
                    // 携带精确丢包率，让对端按严重程度分级降码率，避免一刀切伤画质。
                    _vrx.OnVideoLossRate += rate =>
                    {
                        string pid;
                        lock (_lock) pid = _snap.PeerId;
                        if (!string.IsNullOrEmpty(pid))
                            SendSignal("call-video-loss", pid, new Dictionary<string, object> { ["rate"] = rate });
                    };
                    _vrx.OnVideoLoss += () =>
                    {
                        string pid;
                        lock (_lock) pid = _snap.PeerId;
                        if (!string.IsNullOrEmpty(pid)) SendSignal("call-video-loss", pid);
                    };
                    // 辅助流（streamId=1 屏幕共享 / 多方附加画面）转发给独立解码通道。
                    // 主摄像头链路不受影响，附加通道各自组帧解码。
                    _vrx.OnAuxStream += (streamId, plain) =>
                    {
                        if (streamId == CallVideoProtocol.StreamScreen && _screenRx != null)
                        {
                            try { _screenRx.Feed(plain); } catch { }
                            return;
                        }
                        // 多方：streamId>=2 的按 id 找对应 participant 解码通道
                        if (streamId >= 2)
                        {
                            CallVideoAuxReceiver prx;
                            lock (_participantRx)
                                _participantRx.TryGetValue(streamId, out prx);
                            if (prx != null) { try { prx.Feed(plain); } catch { } }
                        }
                    };
                    if (_remoteSurface != null) _vrx.AttachSurface(_remoteSurface);
                    _vrx.Start();
                    // 屏幕共享解码通道按对端是否共享按需创建；这里先建好待命（无 surface 时不出帧）。
                    if (_screenRx == null)
                    {
                        _screenRx = new CallVideoAuxReceiver(CallVideoProtocol.StreamScreen);
                        _screenRx.OnNeedKeyFrame += () =>
                        {
                            string pid;
                            lock (_lock) pid = _snap.PeerId;
                            if (!string.IsNullOrEmpty(pid)) SendSignal("call-video-key", pid);
                        };
                    }
                }
                if (_vtx == null && _localPreview != null)
                {
                    _vtx = new CallVideoSender(_ctx, s.PeerIp, VideoPort);
                    _vtx.SetKey(videoKey, videoBinding);
                    // 中继兜底：视频分片在 UDP 直连之外再经路径发一份（非直达场景可见）
                    var relay = MediaRelay;
                    if (relay != null)
                    {
                        _vtx.PeerIdForRelay = s.PeerId;
                        _vtx.RelaySender = (pid, wire) =>
                        {
                            try { relay.Sender?.Invoke(pid, CallMediaRelay.MediaVideo, wire); } catch { }
                        };
                    }
                    _vtx.AttachPreview(_localPreview);
                    _vtx.Start();
                }
                _videoStarted = _vtx != null;
                if (_videoStarted) AcquireWakeLock();
                Log.Info("Call", "视频通道已启动 → " + s.PeerIp + ":" + VideoPort);
            }
            catch (Exception ex)
            {
                Log.Error("Call", "启动视频失败：" + ex.Message);
            }
        }

        /// <summary>获取部分 WakeLock：息屏后 CPU 不停，摄像头采集/编码线程继续跑（屏幕可正常熄灭）。</summary>
        private void AcquireWakeLock()
        {
            try
            {
                if (_callWakeLock == null)
                {
                    var pm = (PowerManager)_ctx.GetSystemService(Context.PowerService);
                    _callWakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "AhoChat:VideoCall");
                    _callWakeLock.SetReferenceCounted(false);
                }
                if (!_callWakeLock.IsHeld) { _callWakeLock.Acquire(); Log.Info("Call", "通话 WakeLock 已获取（防息屏休眠）"); }
            }
            catch (Exception ex) { Log.Warn("Call", "获取 WakeLock 失败：" + ex.Message); }
        }

        private void ReleaseWakeLock()
        {
            try
            {
                if (_callWakeLock != null && _callWakeLock.IsHeld) _callWakeLock.Release();
            }
            catch { }
        }

        private void StopVideo()
        {
            _videoStarted = false;
            ReleaseWakeLock();
            StopScreenShare(false);
            try { _screenRx?.Dispose(); } catch { }
            _screenRx = null;
            lock (_participantRx)
            {
                foreach (var kv in _participantRx) { try { kv.Value.Dispose(); } catch { } }
                _participantRx.Clear();
            }
            _nextStreamId = 2;
            try { _vtx?.Dispose(); } catch { }
            _vtx = null;
            try { _vrx?.Dispose(); } catch { }
            _vrx = null;
            _localPreview = null;
            _remoteSurface = null;
            _peerScreenSharing = false;
        }

        /// <summary>软重连：通话状态不变，仅重建音视频媒体链路（meshenger 式重连）。</summary>
        private void RestartMedia()
        {
            try { _ = StartAudio(); } catch (Exception ex) { Log.Error("Call", "重连音频失败：" + ex.Message); }
            try { RestartVideo(); } catch (Exception ex) { Log.Error("Call", "重连视频失败：" + ex.Message); }
        }

        /// <summary>仅重建视频收发，保留已就绪的 Surface/预览（不同于 StopVideo 的全量拆除）。</summary>
        private void RestartVideo()
        {
            try { _vtx?.Dispose(); } catch { }
            _vtx = null;
            try { _vrx?.Dispose(); } catch { }
            _vrx = null;
            _videoStarted = false;
            TryStartVideo();
        }

        /// <summary>
        /// 根据网络状况更新带宽估计，并通知视频发送端调整码率
        /// </summary>
        private void UpdateBandwidthEstimate(bool lossReported, double lossRate = 0.15)
        {
            long now = Android.OS.SystemClock.ElapsedRealtime();

            if (lossReported)
            {
                // 按丢包率分级退避：越堵降得越狠，但不一次打到底
                double factor = lossRate < 0.05 ? 0.92 : (lossRate < 0.15 ? 0.85 : 0.75);
                _estimatedBandwidthBps = Math.Max(MinBandwidthBps, (long)(_estimatedBandwidthBps * factor));
            }
            else
            {
                // 无丢包时：缓慢增加带宽估计（加性增）
                if (now - _lastLossFeedback > 5000) // 5秒无丢包
                {
                    _estimatedBandwidthBps = Math.Min(MaxBandwidthBps, (long)(_estimatedBandwidthBps * 1.05));
                }
            }

            // 通知视频发送端更新码率上限（天花板），具体码率由发送端 AIMD 决定
            try { _vtx?.SetTargetBitrate(_estimatedBandwidthBps); } catch { }
        }

        /* ===================== 信令 ===================== */

        /// <summary>
        /// 处理一条通话信令。fromIp 是本条 TCP 帧的真实来源地址（用来做媒体目标，最可靠）。
        /// 返回 true 表示这是通话信令，已被消费。
        /// </summary>
        public bool HandleSignal(string type, string fromPeerId, string fromName, string toPeerId, string fromIp, string mode, double rate = -1)
        {
            if (string.IsNullOrEmpty(type)) return false;
            if (!string.IsNullOrEmpty(toPeerId) && toPeerId != _bridge.SelfPeerId) return true;   // 不是给我的

            CallSnapshot s;
            lock (_lock) s = _snap;

            switch (type)
            {
                case "call-invite":
                    if (s.Phase == CallPhase.Idle)
                    {
                        bool video = string.Equals(mode, "video", StringComparison.OrdinalIgnoreCase);
                        lock (_lock)
                        {
                            _snap = new CallSnapshot
                            {
                                Phase = CallPhase.Ringing,
                                Mode = video ? CallMode.Video : CallMode.Audio,
                                PeerId = fromPeerId,
                                PeerName = fromName ?? fromPeerId,
                                PeerIp = fromIp,
                                FromMe = false,
                                Note = L10n.T("来电：") + (fromName ?? fromPeerId),
                                Speaker = true
                            };
                        }
                        Emit();
                        NotifyIncoming();
                    }
                    else
                    {
                        // 正在通话：回一条忙音（对方会看到"对方正在通话中"）
                        SendSignal("call-busy", fromPeerId);
                    }
                    return true;

                case "call-accept":
                    if (s.Phase == CallPhase.Dialing && fromPeerId == s.PeerId)
                    {
                        CancelTimeout();
                        lock (_lock) if (string.IsNullOrEmpty(_snap.PeerIp)) _snap.PeerIp = fromIp;
                        if (!StartAudio())
                        {
                            Hangup(L10n.T("无法建立加密通话：与对方的安全会话尚未就绪，请稍后重试"), true);
                            return true;
                        }
                        lock (_lock)
                        {
                            _snap.Phase = CallPhase.Active;
                            _snap.Note = L10n.T("通话中");
                        }
                        RefreshRouteText();
                        Emit();
                        TryStartVideo();
                    }
                    return true;

                case "call-bye":
                    Hangup(L10n.T("对方已挂断"), false);
                    return true;

                case "call-busy":
                    if (s.Phase == CallPhase.Dialing && fromPeerId == s.PeerId)
                        Hangup(L10n.T("对方正在通话中"), false);
                    return true;

                // 对端丢帧，要求本端立刻补一个关键帧（PLI）
                case "call-video-key":
                    try { _vtx?.RequestKeyFrame(); } catch { }
                    return true;

                // 对端网络丢包严重，请本端降码率（自适应码率反馈）
                case "call-video-loss":
                    // rate<0 表示老对端未携带数值，按中度丢包 0.15 兼容处理
                    double lossRate = rate < 0 ? 0.15 : rate;
                    try { _vtx?.OnLossFeedback(lossRate); } catch { }
                    // 记录丢包事件用于带宽估计
                    _lastLossFeedback = Android.OS.SystemClock.ElapsedRealtime();
                    UpdateBandwidthEstimate(true, lossRate); // 收到丢包反馈，降低带宽估计
                    return true;

                // 通话中被邀请加入：走标准来电流程（接听后与邀请方建立视频通话，
                // 作为新 participant 加入网格）。复用现有 Ringing→Accept 链路，零回归。
                case "call-join-invite":
                    if (s.Phase == CallPhase.Idle)
                    {
                        bool video = true;   // 加入通话默认视频
                        lock (_lock)
                        {
                            _snap = new CallSnapshot
                            {
                                Phase = CallPhase.Ringing,
                                Mode = CallMode.Video,
                                PeerId = fromPeerId,
                                PeerName = (fromName ?? fromPeerId) + L10n.T(" · 邀请你加入通话"),
                                PeerIp = fromIp,
                                FromMe = false,
                                Note = L10n.T("邀请你加入通话"),
                                Speaker = true
                            };
                        }
                        Emit();
                        NotifyIncoming();
                    }
                    else if (s.Phase == CallPhase.Active || s.Phase == CallPhase.Dialing || s.Phase == CallPhase.Ringing)
                        SendSignal("call-busy", fromPeerId);
                    return true;

                // 对端开始/停止屏幕共享：本端网格显示/隐藏"屏幕共享 tile"
                case "call-screen-start":
                    if (s.Phase == CallPhase.Active && fromPeerId == s.PeerId)
                    {
                        _peerScreenSharing = true;
                        Emit();   // 通知界面显示屏幕共享画面
                        // 请对端立刻补关键帧，辅助解码通道才能尽快出首帧
                        SendSignal("call-video-key", fromPeerId);
                    }
                    return true;

                case "call-screen-stop":
                    if (s.Phase == CallPhase.Active && fromPeerId == s.PeerId)
                    {
                        _peerScreenSharing = false;
                        Emit();
                    }
                    return true;

                // 对端发起软重连：通话状态不变，仅重建本端媒体链路
                case "call-reinvite":
                    if (s.Phase == CallPhase.Active && fromPeerId == s.PeerId)
                        RestartMedia();
                    return true;
            }
            return false;
        }

        private void SendSignal(string type, string to, Dictionary<string, object> extra = null)
        {
            var sig = new Dictionary<string, object>
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["type"] = type,
                ["to"] = to ?? "",
                ["from"] = _bridge.SelfPeerId,
                ["fromName"] = _bridge.SelfName,
                ["mode"] = Snapshot.Mode == CallMode.Video ? "video" : "audio",
                ["kind"] = "callsignal",
                // 显式带上本机局域网可达地址：被叫不再只靠 qaul 邻居表猜主叫 IP。
                // 信令本身走 qaul Noise-KK 认证加密，此字段不可被中间人篡改。
                ["mediaIp"] = _bridge.SelfLanIp() ?? "",
                ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            if (extra != null) foreach (var kv in extra) sig[kv.Key] = kv.Value;
            _bridge.SendCallSignalRaw(sig);
        }

        private void StartTimeout()
        {
            CancelTimeout();
            _timeoutCts = new CancellationTokenSource();
            var token = _timeoutCts.Token;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeoutMs, token);
                    if (!token.IsCancellationRequested && Snapshot.Phase == CallPhase.Dialing)
                    {
                        Hangup(L10n.T("呼叫超时，对方未应答"), true);
                        NotifyEnded(L10n.T("未接通"));
                    }
                }
                catch (TaskCanceledException) { }
                catch { }
            });
        }

        private void CancelTimeout()
        {
            try { _timeoutCts?.Cancel(); } catch { }
            _timeoutCts = null;
        }

        /* ===================== 音频媒体 ===================== */

        /// <summary>建立加密语音通道。返回 false 表示麦克风初始化或安全会话失败，调用方必须挂断而非假装接通。</summary>
        private bool StartAudio()
        {
            StopAudio();
            try
            {
                var s = Snapshot;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;

                // 媒体通道按对端地址族绑定：对端是 IPv6 就用双栈 IPv6 套接字，
                // 否则沿用 IPv4。这样直连 IPv6 对端时通话也不会因地址族不匹配失败。
                bool peerV6 = false;
                try
                {
                    IPAddress pip;
                    peerV6 = IPAddress.TryParse(s.PeerIp, out pip)
                             && pip.AddressFamily == AddressFamily.InterNetworkV6;
                }
                catch { }

                if (peerV6)
                {
                    _udp = new UdpClient(AddressFamily.InterNetworkV6);
                    try { _udp.Client.DualMode = true; } catch { }
                    try { _udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, AudioPort)); } catch { }
                }
                else
                {
                    _udp = new UdpClient(AudioPort);
                }
                try { _udp.Client.ReceiveBufferSize = 128 * 1024; } catch { }

                _audio = (Android.Media.AudioManager)_ctx.GetSystemService(Context.AudioService);
                if (_audio != null)
                {
                    _savedMode = (int)_audio.Mode;
                    _savedSpeaker = _audio.SpeakerphoneOn ? 1 : 0;
                    _audio.Mode = Android.Media.Mode.InCommunication;
                    _useBluetooth = IsBluetoothConnected();   // 连了蓝牙耳机则自动走蓝牙
                    UpdateAudioRoute();
                }

                // 初始化媒体加密（需要 PeerId 已确定）
                // 没有已认证的 qaul 会话密钥就拒绝通话 —— 不建立无加密/弱加密的媒体通道。
                if (!InitMediaCrypto())
                {
                    Toast(L10n.T("无法建立加密通话：与对方的安全会话尚未就绪，请稍后重试"));
                    StopAudio();
                    return false;
                }

                int playBuf = AudioTrack.GetMinBufferSize(16000, ChannelOut.Mono, Android.Media.Encoding.Pcm16bit);
                _player = new AudioTrack(Android.Media.Stream.VoiceCall, 16000, ChannelOut.Mono,
                    Android.Media.Encoding.Pcm16bit, Math.Max(playBuf, 8192), AudioTrackMode.Stream);
                _player.Play();

                int recBuf = AudioRecord.GetMinBufferSize(16000, ChannelIn.Mono, Android.Media.Encoding.Pcm16bit);
                _recorder = new AudioRecord(AudioSource.Mic, 16000, ChannelIn.Mono,
                    Android.Media.Encoding.Pcm16bit, Math.Max(recBuf, 8192));

                // 回声消除 / 降噪 / 自动增益：扬声器外放时显著改善音质、避免啸叫与回声
                // （AudioEffect 在本绑定里 Enabled 只读，启用由绑定在构造时处理，这里只创建）
                try
                {
                    int sess = _recorder.AudioSessionId;
                    if (AcousticEchoCanceler.IsAvailable) 
                    { 
                        _aec = AcousticEchoCanceler.Create(sess);
                        // Enabled 在构造时自动启用（绑定层只读）
                    }
                }
                catch { }
                try
                {
                    int sess = _recorder.AudioSessionId;
                    if (NoiseSuppressor.IsAvailable) 
                    { 
                        _ns = NoiseSuppressor.Create(sess);
                    }
                }
                catch { }
                try
                {
                    int sess = _recorder.AudioSessionId;
                    if (AutomaticGainControl.IsAvailable) 
                    { 
                        _agc = AutomaticGainControl.Create(sess);
                    }
                }
                catch { }

                var ep = new IPEndPoint(IPAddress.Parse(s.PeerIp), AudioPort);

                Task.Run(() =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested && _udp != null)
                        {
                            var any = new IPEndPoint(peerV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                            var data = _udp.Receive(ref any);
                            if (data != null && data.Length > 0)
                            {
                                _lastMediaRx = Android.OS.SystemClock.ElapsedRealtime();
                                
                                // 解密音频包
                                var plaintext = DecryptMediaPacket(data);
                                if (plaintext != null)
                                {
                                    _jitterBuffer.Push(plaintext);
                                }
                            }
                        }
                    }
                    catch { }
                }, token);

            // 音频播放循环：从抖动缓冲区取出帧写入 AudioTrack
            Task.Run(() =>
            {
                try
                {
                    var player = _player;
                    var buf = new byte[640];
                    while (!token.IsCancellationRequested)
                    {
                        if (player != null && player.PlayState == PlayState.Playing)
                        {
                            var frame = _jitterBuffer.Pop();
                            if (frame != null && frame.Length > 0)
                            {
                                try { player.Write(frame, 0, frame.Length); } catch { }
                            }
                        }
                        else
                        {
                            // 播放器未就绪，清空缓冲避免积压
                            _jitterBuffer.Clear();
                            Thread.Sleep(10);
                        }
                    }
                }
                catch { }
            }, token);

                _lastMediaRx = Android.OS.SystemClock.ElapsedRealtime();
                _jitterBuffer.Clear(); // 启动时清空抖动缓冲
                StartWatchdog();

                _recorder.StartRecording();
                Task.Run(() =>
                {
                    try
                    {
                        // 20ms @16kHz/16bit 单声道 = 640 字节：小包避免局域网 MTU 分片与高延迟
                        int chunk = 640;
                        var buf = new byte[chunk];
                        while (!token.IsCancellationRequested)
                        {
                            var rec = _recorder;
                            if (rec == null) break;
                            int n = rec.Read(buf, 0, chunk);
                            if (n <= 0) continue;
                            // 静音时发静音而非停发：既防 AudioRecord 缓冲溢出造成爆音，又保持链路活跃
                            if (Snapshot.Muted) Array.Clear(buf, 0, n);
                            
                            // 加密音频包（无认证密钥时返回 null，绝不发明文）
                            byte[] packet = EncryptMediaPacket(buf.AsSpan(0, n).ToArray());
                            if (packet != null)
                            {
                                // 直连优先：UDP 能发就发（低延迟）
                                if (_udp != null) { try { _udp.Send(packet, packet.Length, ep); } catch { } }
                                // 中继兜底：连了中继再经路径发一份，非直达场景也能通话。
                                // 端到端密文相同，接收端按 seq 滑动窗口去重，无副作用。
                                TrySendViaRelay(CallMediaRelay.MediaAudio, packet);
                            }
                        }
                    }
                    catch { }
                }, token);

                Log.Info("Call", "语音通道已建立 → " + s.PeerIp + ":" + AudioPort);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Call", "启动音频失败：" + ex.Message);
                Toast(L10n.T("麦克风/扬声器初始化失败"));
                StopAudio();
                return false;
            }
        }

        private void StopAudio()
        {
            try { _cts?.Cancel(); } catch { }
            _cts = null;
            try { _watchdogCts?.Cancel(); } catch { }
            _watchdogCts = null;
            try { _recorder?.Stop(); } catch { }
            try { _recorder?.Release(); } catch { }
            _recorder = null;
            try { _player?.Stop(); } catch { }
            try { _player?.Release(); } catch { }
            _player = null;
            try { _udp?.Close(); } catch { }
            _udp = null;

            try { _aec?.Release(); } catch { }
            _aec = null;
            try { _ns?.Release(); } catch { }
            _ns = null;
            try { _agc?.Release(); } catch { }
            _agc = null;

            // 清理媒体加密资源（AesGcmCipher 为静态无状态实现，无需 Dispose）
            lock (_cryptoLock)
            {
                _mediaKey = null;
                _mediaAad = null;
                _mediaNonce = null;
            }

            if (_audio != null)
            {
                try { _audio.StopBluetoothSco(); } catch { }
                try
                {
                    if (_savedSpeaker == 0) _audio.SpeakerphoneOn = false;
                    if (_savedMode >= 0) _audio.Mode = (Android.Media.Mode)_savedMode;
                }
                catch { }
                _audio = null;
            }
        }

        /* ===================== 通知 / 提示 ===================== */

        private void Emit()
        {
            var h = StateChanged;
            if (h == null) return;
            var snap = Snapshot;
            try { h(snap); } catch { }
        }

        /// <summary>通话接通时刷新到对端的路径文本（供通话页顶栏显示）。</summary>
        private void RefreshRouteText()
        {
            try
            {
                var s = Snapshot;
                if (string.IsNullOrEmpty(s.PeerId)) return;
                var text = _bridge.GetChatRoute(s.PeerId);
                lock (_lock) _snap.RouteText = text ?? "";
            }
            catch { }
        }

        /// <summary>来电：先把通话页拉起来（有悬浮窗权限时后台也能起），再补一条通知兜底。</summary>
        private void NotifyIncoming()
        {
            var s = Snapshot;
            PlayRing();
            try
            {
                var i = new Intent(_ctx, typeof(CallActivity));
                i.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
                i.PutExtra("incoming", true);
                _ctx.StartActivity(i);
            }
            catch (Exception ex) { Log.Warn("Call", "拉起来电页失败：" + ex.Message); }

            try { Toast((s.Mode == CallMode.Video ? L10n.T("视频来电：") : L10n.T("语音来电：")) + s.PeerName); } catch { }
        }

        /* ===================== 来电提示音 / 震动 ===================== */

        private Android.Media.Ringtone _ring;

        private void PlayRing()
        {
            try
            {
                var uri = Android.Media.RingtoneManager.GetDefaultUri(Android.Media.RingtoneType.Ringtone);
                _ring = Android.Media.RingtoneManager.GetRingtone(_ctx, uri);
                _ring?.Play();
            }
            catch { }
            try
            {
                var vib = (Android.OS.Vibrator)_ctx.GetSystemService(Context.VibratorService);
                vib?.Vibrate(new long[] { 0, 700, 500, 700, 500, 700 }, -1);
            }
            catch { }
        }

        private void StopRing()
        {
            try { _ring?.Stop(); } catch { }
            _ring = null;
            try
            {
                var vib = (Android.OS.Vibrator)_ctx.GetSystemService(Context.VibratorService);
                vib?.Cancel();
            }
            catch { }
        }

        private void NotifyEnded(string why)
        {
            try { Toast(why); } catch { }
        }

        private void Toast(string msg)
        {
            try
            {
                var h = new Handler(Looper.MainLooper);
                h.Post(() => L10n.Toast(_ctx, msg, Android.Widget.ToastLength.Short).Show());
            }
            catch { }
        }
    

/// <summary>
/// 把 qaul 会话的出站/入站密钥合成一把双向共用的对称密钥。
/// 出站密钥两端互为对方入站密钥，所以必须按字节序规范化排序后再派生，
/// 否则两端各算一把、永远解不开。语音/视频各自带域分隔，互不复用。
/// </summary>
private static byte[] CombineCallKeys(byte[] a, byte[] b)
{
    byte[] first = a, second = b;
    for (int i = 0; i < 32; i++)
    {
        if (first[i] != second[i]) { if (first[i] > second[i]) { first = b; second = a; } break; }
    }
    var ikm = new byte[64];
    System.Buffer.BlockCopy(first, 0, ikm, 0, 32);
    System.Buffer.BlockCopy(second, 0, ikm, 32, 32);
    var prk = Hkdf.Extract(new byte[32], ikm);
    return Hkdf.Expand(prk, System.Text.Encoding.UTF8.GetBytes("AhoChat/call/combined|v1"), 32);
}

/// <summary>
/// 从 qaul 已认证会话派生媒体密钥。任何一步失败都返回 false —— 调用方必须拒绝通话，
/// 绝不能退回"公开 ID 派生"（那等于把密钥送给中间人）。
/// </summary>
private bool InitMediaCrypto()
{
    lock (_cryptoLock)
    {
        _mediaKey = null;
        _mediaAad = null;

        byte[] outKey, inKey;
        string peerId;
        lock (_lock) peerId = _snap.PeerId;
        bool video;
        lock (_lock) video = _snap.Mode == CallMode.Video;

        // qaul Noise-KK 的两端出站密钥互为对方入站密钥：本端(out,in) = 对端(in,out)。
        // AesGcm 只能收发共用一把，所以把两把密钥按"字节序小的在前"规范化排序后再
        // HKDF 派生 —— 这样本端与对端各自算出的组合密钥逐字节相同。
        // 排序是这里的关键：若直接 HKDF(out,in)，两端顺序相反会各算各的，永远解不开。
        if (!_bridge.CallMediaKeys(peerId, video, out outKey, out inKey)) return false;
        if (outKey == null || inKey == null || outKey.Length < 32 || inKey.Length < 32) return false;

        _mediaKey = CombineCallKeys(outKey, inKey);
        // 双方各自按字典序拼接，得到完全相同的 AAD；中间人即使拿到旧通话密文
        // 也无法把它注入到另一对用户的会话里。
        string me = "";
        try { me = _bridge != null ? (_bridge.SelfId ?? "") : ""; } catch { }
        string a = string.CompareOrdinal(me, peerId) <= 0 ? me : peerId;
        string b = string.CompareOrdinal(me, peerId) <= 0 ? peerId : me;
        _mediaAad = System.Text.Encoding.UTF8.GetBytes("AhoChat/call/audio/v2|" + a + "|" + b);
        _mediaNonce = new byte[12];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(_mediaNonce, 0, 4);
        _sendSeq = 0;
        _recvSeq = 0;
        _recvBitmap = 0;
        try
        {
            // BCL AesGcm 在 Xamarin.Android 上不可用；用项目自带纯 C# 实现做一次
            // 空包自测，确认加解密通道可用后再允许进入通话。
            var probe = AesGcmCipher.GcmEncrypt(_mediaKey, new byte[12], new byte[0], _mediaAad);
            if (AesGcmCipher.GcmDecrypt(_mediaKey, new byte[12], probe, _mediaAad) == null)
                return false;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Call", "媒体加密初始化失败：" + ex.Message);
            _mediaKey = null;
            return false;
        }
    }
}

private byte[] EncryptMediaPacket(byte[] plaintext)
{
    lock (_cryptoLock)
    {
        if (_mediaKey == null || _mediaNonce == null) return null;   // 无认证密钥时绝不发明文
        
        var nonce = new byte[12];
        Array.Copy(_mediaNonce, nonce, 12);
        var seq = Interlocked.Increment(ref _sendSeq);
        // nonce 最后 8 字节用序列号
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), seq);
        
        // GcmEncrypt 返回 ciphertext||tag(16)，线格式保持不变：nonce(12)+ciphertext+tag
        var ctTag = AesGcmCipher.GcmEncrypt(_mediaKey, nonce, plaintext, _mediaAad);
        var result = new byte[12 + ctTag.Length];
        Array.Copy(nonce, 0, result, 0, 12);
        Array.Copy(ctTag, 0, result, 12, ctTag.Length);
        return result;
    }
}

private byte[] DecryptMediaPacket(byte[] cipherPacket)
{
    lock (_cryptoLock)
    {
        if (_mediaKey == null || cipherPacket.Length < 12 + 16) return null;   // 无认证密钥时绝不退回明文
        
        var nonce = new byte[12];
        Array.Copy(cipherPacket, 0, nonce, 0, 12);
        var seq = BinaryPrimitives.ReadInt64BigEndian(nonce.AsSpan(4));
        
        // 重放保护：64 包滑动窗口。局域网 UDP 会偶发乱序，若像旧版那样要求
        // seq 严格递增（seq<=_recvSeq 一律丢），后到的合法包会被当重放丢掉 → 语音断续。
        // 窗口内允许乱序与去重，窗口外（落后超过 64 包）仍丢弃。
        // 关键：这里只做预判、绝不推进状态；只有 AES-GCM 认证通过后才提交窗口，
        // 否则攻击者发一个 seq 很大但 tag 伪造的包就能把窗口推飞，使后续合法包全被丢弃（DoS）。
        if (seq <= 0) return null;
        if (seq <= _recvSeq)
        {
            ulong back = (ulong)(_recvSeq - seq);
            if (back >= 64) return null;                       // 太旧，落在窗口外
            if ((_recvBitmap & (1UL << (int)back)) != 0) return null;  // 窗口内已收过
        }
        
        var ctTagLen = cipherPacket.Length - 12;
        var ctTag = new byte[ctTagLen];
        Array.Copy(cipherPacket, 12, ctTag, 0, ctTagLen);
        
        byte[] plaintext;
        try
        {
            plaintext = AesGcmCipher.GcmDecrypt(_mediaKey, nonce, ctTag, _mediaAad);
            if (plaintext == null) return null;   // tag 校验失败 / 篡改 / 密钥不匹配
            // 认证通过才提交窗口：seq 超过右端就整体左移并置位，落后则按位差置位。
            if (seq > _recvSeq)
            {
                ulong shift = (ulong)(seq - _recvSeq);
                _recvBitmap = shift >= 64 ? 0UL : (_recvBitmap << (int)shift);
                _recvSeq = seq;
                _recvBitmap |= 1UL;                       // bit0 = 当前最大序号
            }
            else
            {
                ulong back = (ulong)(_recvSeq - seq);
                _recvBitmap |= (1UL << (int)back);
            }
            return plaintext;
        }
        catch
        {
            return null; // 解密失败（篡改/密钥不匹配）
        }
    }
}

        /// <summary>连了中继时，把已加密媒体包再经路径发一份（非直达兜底）。</summary>
        private void TrySendViaRelay(string media, byte[] cipherPacket)
        {
            var relay = MediaRelay;
            if (relay == null || relay.Sender == null) return;
            try
            {
                var s = Snapshot;
                if (string.IsNullOrEmpty(s.PeerId)) return;
                relay.Sender(s.PeerId, media, cipherPacket);
            }
            catch { }
        }

        /// <summary>
        /// 收到经中继/多跳送达的媒体密文包：走与 UDP 完全相同的解密与投递链路。
        /// 音频解密后入抖动缓冲；视频解封后喂给 CallVideoReceiver 的同一套组帧逻辑。
        /// </summary>
        internal void FeedRelayMedia(string media, byte[] cipherPacket)
        {
            if (cipherPacket == null || cipherPacket.Length == 0) return;
            _lastRelayRx = Android.OS.SystemClock.ElapsedRealtime();
            Interlocked.Increment(ref _relayRxPackets);
            _lastMediaRx = _lastRelayRx;   // 中继媒体同样证明链路活着，重置看门狗

            if (media == CallMediaRelay.MediaVideo)
            {
                // 视频：交给接收器解密+组帧（它内部有 ChaCha20 seal）
                try { _vrx?.FeedWire(cipherPacket); } catch { }
                return;
            }
            // 音频：与 UDP 接收循环一致
            var plain = DecryptMediaPacket(cipherPacket);
            if (plain != null) _jitterBuffer.Push(plain);
        }
}

/// <summary>
/// 简单的抖动缓冲区：缓存网络到达的音频包，以固定间隔取出播放，平滑网络抖动。
/// 支持自适应缓冲：根据网络抖动动态调整缓冲深度。
/// </summary>
public class JitterBuffer
{
    private readonly Queue<byte[]> _queue = new Queue<byte[]>();
    private readonly object _lock = new object();
    private readonly int _targetMs;
    private int _currentMs;
    private long _lastPopMs;
    private const int PacketMs = 20; // 每包 20ms @16kHz 640 bytes
    private const int MaxJitterMs = 400;  // 最大缓冲 400ms
    private const int MinJitterMs = 50;   // 最小缓冲 50ms

    public JitterBuffer(int targetMs)
    {
        _targetMs = Math.Max(50, Math.Min(400, targetMs));
        _currentMs = _targetMs;
        _lastPopMs = Android.OS.SystemClock.ElapsedRealtime();
    }

    /// <summary>放入网络收到的音频包</summary>
    public void Push(byte[] data)
    {
        lock (_lock)
        {
            _queue.Enqueue(data);
            // 防止缓冲区无限增长：超过最大缓冲时丢弃最旧的包
            while (_queue.Count * PacketMs > MaxJitterMs)
                _queue.TryDequeue(out _);
        }
    }

    /// <summary>取出一帧用于播放，不足时使用 PLC (Packet Loss Concealment) 生成舒适噪音</summary>
    public byte[] Pop()
    {
        lock (_lock)
        {
            var now = Android.OS.SystemClock.ElapsedRealtime();
            
            // 自适应调整缓冲深度
            if (_queue.Count * PacketMs > _currentMs + 50)
            {
                // 缓冲过大，减少目标延迟
                _currentMs = Math.Max(MinJitterMs, _currentMs - 20);
            }
            else if (_queue.Count * PacketMs < _currentMs - 50 && _currentMs < MaxJitterMs)
            {
                // 缓冲过小，增加目标延迟
                _currentMs = Math.Min(MaxJitterMs, _currentMs + 20);
            }

            if (_queue.Count > 0)
            {
                _lastPopMs = now;
                return _queue.Dequeue();
            }

            // 缓冲区欠载：使用简单的 PLC 生成舒适噪音，避免纯静音导致音频"卡顿感"
            return GenerateComfortNoise();
        }
    }

    private byte[] GenerateComfortNoise()
    {
        // 简单的舒适噪音生成：低幅值白噪音，模拟背景环境音
        // 避免纯静音导致的"音频卡顿"感知
        var noise = new byte[640];
        var rnd = new Random();
        for (int i = 0; i < noise.Length; i += 2)
        {
            // 生成低幅值随机值 (-32 to 31)
            short val = (short)(rnd.Next(-32, 32));
            noise[i] = (byte)(val & 0xFF);
            noise[i + 1] = (byte)((val >> 8) & 0xFF);
        }
        return noise;
    }

    public void Clear()
    {
        lock (_lock) _queue.Clear();
    }

    public int BufferedMs => _queue.Count * PacketMs;
}

/// <summary>
/// 简单的 AES-GCM 媒体加密/解密
/// 适合局域网直连：开销极低、无需证书、抗重放
/// </summary>
}
