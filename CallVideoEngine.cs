using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Android.Content;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Media;
using Android.OS;
using Android.Util;
using Android.Views;
using Java.Nio;

namespace AhoChatA
{
    /// <summary>
    /// 通话视频通道（自研，不依赖 WebRTC）。
    ///
    /// 为什么不用 WebRTC：Xamarin 侧没有可靠的官方绑定，且 WebRTC 需要 ICE/STUN/DTLS，
    /// 在"同一局域网直连"这个场景里纯属负担。参照 meshenger 的思路——既然双方 IP 已知，
    /// 就直接点对点传媒体流。差别只在 meshenger 用 WebRTC 是因为它有现成的 Java 库可用。
    ///
    /// 本实现：
    ///   · 采集：Camera2 → 同时出两路（本地预览 TextureView + 编码器输入 Surface）
    ///   · 编码：MediaCodec 硬编 H.264 Baseline，640x480@24fps ≈ 800kbps，1 秒一个 IDR
    ///   · 传输：UDP 分片，每片 1150 字节，12 字节头（帧号/分片号/关键帧标记）
    ///   · 恢复：丢任何一片就整帧丢弃，靠下一秒的 IDR 自动恢复（通话场景不需要重传）
    /// </summary>
    /// <summary>
    /// 视频分片 AEAD 封装：12 字节随机 nonce + ChaCha20-Poly1305 密文。
    /// 密钥来自 qaul Noise-KK 已认证会话（不是公开 ID 派生），中间人无密钥无法
    /// 查看或注入 H.264 画面。AAD 用固定域分隔，防止跨通话重放。
    /// </summary>
    internal sealed class VideoSeal
    {
        private readonly byte[] _key;
        private readonly byte[] _aad;

        /// <summary>
        /// binding 是双方按字典序拼接的 PeerId：两端结果相同，
        /// 但把 A-B 的密文投给 C-D 时会因 AAD 不匹配而认证失败。
        /// </summary>
        internal VideoSeal(byte[] key, string binding)
        {
            _key = key;
            _aad = System.Text.Encoding.UTF8.GetBytes(
                "AhoChat/call/video/v2|" + (binding ?? ""));
        }

        internal byte[] Seal(byte[] plain)
        {
            if (_key == null || plain == null) return null;
            var nonce = new byte[12];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            var ct = ChaCha20Poly1305.Seal(_key, nonce, plain, _aad);
            var result = new byte[12 + ct.Length];
            Array.Copy(nonce, 0, result, 0, 12);
            Array.Copy(ct, 0, result, 12, ct.Length);
            return result;
        }

        internal byte[] Open(byte[] wire)
        {
            if (_key == null || wire == null || wire.Length < 12 + 16) return null;
            var nonce = new byte[12];
            Array.Copy(wire, 0, nonce, 0, 12);
            var ct = new byte[wire.Length - 12];
            Array.Copy(wire, 12, ct, 0, ct.Length);
            return ChaCha20Poly1305.Open(_key, nonce, ct, _aad);
        }
    }

    public static class CallVideoProtocol
    {
        public const int MaxPayload = 1150;
        public const int HeaderSize = 12;
        public const uint Magic = 0x4C435631;   // "LCV1"

        // 流类型（多路复用：摄像头 / 屏幕共享）。值即分片头里的 streamId。
        public const int StreamCamera = 0;   // 摄像头主画面（老包 streamId 恒为 0，兼容）
        public const int StreamScreen = 1;   // 屏幕共享画面

        // buf[3]：bit0=关键帧，bit1..2=旋转四分数(0..3)，bit3..4=流类型(0..3)
        // 老发送端不写 streamId 位（恒 0），老接收端忽略新增位——完全向后兼容。
        public static byte[] Pack(uint frameId, int index, int total, bool key, byte[] data, int offset, int count, int rotationQuarter = 0, int streamId = StreamCamera)
        {
            var buf = new byte[HeaderSize + count];
            buf[0] = (byte)'L'; buf[1] = (byte)'C'; buf[2] = 1;
            buf[3] = (byte)((key ? 1 : 0) | ((rotationQuarter & 3) << 1) | ((streamId & 3) << 3));
            buf[4] = (byte)(frameId >> 24); buf[5] = (byte)(frameId >> 16); buf[6] = (byte)(frameId >> 8); buf[7] = (byte)frameId;
            buf[8] = (byte)(total >> 8); buf[9] = (byte)total;
            buf[10] = (byte)(index >> 8); buf[11] = (byte)index;
            Array.Copy(data, offset, buf, HeaderSize, count);
            return buf;
        }

        public static bool Unpack(byte[] buf, int len, out uint frameId, out int index, out int total, out bool key, out int payloadOffset, out int payloadLen)
        {
            int rotation, stream;
            return Unpack(buf, len, out frameId, out index, out total, out key, out payloadOffset, out payloadLen, out rotation, out stream);
        }

        public static bool Unpack(byte[] buf, int len, out uint frameId, out int index, out int total, out bool key, out int payloadOffset, out int payloadLen, out int rotationQuarter)
        {
            int stream;
            return Unpack(buf, len, out frameId, out index, out total, out key, out payloadOffset, out payloadLen, out rotationQuarter, out stream);
        }

        public static bool Unpack(byte[] buf, int len, out uint frameId, out int index, out int total, out bool key, out int payloadOffset, out int payloadLen, out int rotationQuarter, out int streamId)
        {
            frameId = 0; index = 0; total = 0; key = false; payloadOffset = 0; payloadLen = 0; rotationQuarter = 0; streamId = StreamCamera;
            if (len <= HeaderSize) return false;
            if (buf[0] != 'L' || buf[1] != 'C' || buf[2] != 1) return false;
            key = (buf[3] & 1) != 0;
            rotationQuarter = (buf[3] >> 1) & 3;
            streamId = (buf[3] >> 3) & 3;
            frameId = ((uint)buf[4] << 24) | ((uint)buf[5] << 16) | ((uint)buf[6] << 8) | buf[7];
            total = (buf[8] << 8) | buf[9];
            index = (buf[10] << 8) | buf[11];
            if (total <= 0 || total > 20000 || index < 0 || index >= total) return false;
            payloadOffset = HeaderSize;
            payloadLen = len - HeaderSize;
            return true;
        }
    }

    /// <summary>本端视频：Camera2 采集 → 硬编 → UDP 发给对端。</summary>
    public sealed class CallVideoSender : IDisposable
    {
        // 发送端直接编码"竖屏正立"帧（所见即所发）：GLES 把 sensor 横躺帧
        // 960x720 旋转 90° 后渲染进编码器，输出 720x960。3:4 与旋转后源帧
        // 比例完全一致——绝不拉伸（之前 480x960 把 3:4 硬拉成 1:2，比例全错）。
        // 同一帧同时渲染到本地小窗，本机所见 = 编码所发 = 对方所见。
        // 清晰度：分辨率从 480x640 提到 720x960（2.25 倍像素）+ 码率 700k→2.5M，
        // 消除马赛克；比例仍是 3:4，方向与"所见即所发"逻辑不受影响。
        private const int TargetW = 720, TargetH = 960, Fps = 24, Bitrate = 2500000;
        private const int SensorW = 960, SensorH = 720;   // sensor 原始横躺帧尺寸（4:3）

        private readonly Context _ctx;
        private readonly string _peerIp;
        private readonly int _peerPort;
        private readonly Handler _handler = new Handler(Looper.MainLooper);

        private CameraManager _cm;
        private CameraDevice _cam;
        private CameraCaptureSession _session;
        private MediaCodec _enc;
        private Surface _encSurface;
        private Surface _previewSurface;
        private SurfaceTexture _previewTex;
        private Surface _cameraInputSurface;   // Camera2 的采集 target（GLES cameraTex 或编码器直连）
        private CameraGlRenderer _gl;   // GLES 旋转渲染：sensor 横躺帧 -> 竖屏正立编码帧
        private UdpClient _udp;
        private IPEndPoint _ep;
        private volatile VideoSeal _seal;   // 由 VoiceCallManager 注入已认证会话密钥
        /// <summary>中继兜底发送器（非直达时经中继/多跳送同一密文分片）。</summary>
        internal Action<string, byte[]> RelaySender;
        internal string PeerIdForRelay;

        /// <summary>注入视频加密密钥；未注入前不会发出任何视频包。</summary>
        public void SetKey(byte[] key, string binding = null)
        { _seal = key == null ? null : new VideoSeal(key, binding); }

        private Thread _drain;
        private volatile bool _alive;
        private bool _front = true;
        private int _sensorOrientation;
        private int _w = TargetW, _h = TargetH;

        /// <summary>
        /// 画面显示旋转角（0/90/180/270）：摄像头传感器安装方向 + 设备当前屏幕方向补偿。
        /// 传感器原始帧始终是横躺的，必须告诉渲染端转多少度才能正立。
        /// </summary>
        private int _displayRotation;
        public int DisplayRotation { get { return _displayRotation; } }
        public bool IsFront { get { return _front; } }

        /// <summary>
        /// 读取设备当前屏幕方向（0/90/180/270）。Activity 配置变更为竖屏时通常为 0。
        /// </summary>
        private int ReadDeviceRotation()
        {
            try
            {
                var wm = (Android.Views.IWindowManager)_ctx.GetSystemService(Context.WindowService);
                if (wm == null) return 0;
                return ((int)wm.DefaultDisplay.Rotation) * 90;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 按 Camera2 官方公式计算把传感器帧转正所需的角度。
        /// 前置：sensor + device；后置：sensor - device（均取模 360）。
        /// </summary>
        private void UpdateDisplayRotation()
        {
            int device = ReadDeviceRotation();
            int baseRot = _front
                ? (_sensorOrientation + device) % 360
                : (_sensorOrientation - device + 360) % 360;
            // 真机校准：用户期望的正立方向 = Camera2 官方公式结果再顺时针 +90°。
            // 实测 USB(前置 sensor270) 官方公式给 270°（灯罩尖端朝上），用户要求尖端朝右，
            // 即 0° = 270+90。两端统一 +90 才能保持"所见即所发"一致。
            _displayRotation = (baseRot + 90) % 360;
        }

        // 编码器输出里的 SPS/PPS（已统一成 Annex-B，带 00 00 00 01 起始码）。
        // 每个关键帧发送前都会把它们前置进去，保证对端一定拿得到参数集来初始化解码器——
        // 这正是视频「黑屏/异常」的根因：多数机型硬编输出是 4 字节长度前缀(AVCC)，
        // 没有起始码，接收端 ExtractCsd 永远抽不到 SPS/PPS，解码器起不来。
        private byte[] _sps, _pps;

        // —— 自适应码率（AIMD：加性增 / 乘性减）——
        // 起点 2.5Mbps（清晰度基线），好网可上探到 3.2Mbps，弱网最低 1.2Mbps（防马赛克）。
        // 降码率按丢包率分级：越拥塞降得越狠，快速脱离卡顿；回升缓慢且只在连续稳定后进行，
        // 避免在阈值附近来回跳变造成"糊一下清一下"的观感。
        private const int MaxAdaptiveBitrate = 3200000;
        private const int MinAdaptiveBitrate = 1200000;
        private int _bitrate = Bitrate, _minBitrate = MinAdaptiveBitrate;
        private int _ceilingBitrate = MaxAdaptiveBitrate;  // 外部带宽估计给出的上限
        private long _lastLossTs, _lastAdaptTs;
        private int _stableTicks;   // 连续无丢包的自适应周期数（回升需累计到阈值）

        public CallVideoSender(Context ctx, string peerIp, int peerPort)
        {
            _ctx = ctx.ApplicationContext ?? ctx;
            _peerIp = peerIp;
            _peerPort = peerPort;
        }

        public int Width { get { return _w; } }
        public int Height { get { return _h; } }
        /// <summary>供通话内屏幕共享复用同一 UDP 通道与对端地址。</summary>
        internal UdpClient Udp { get { return _udp; } }

        /// <summary>本地预览用的 SurfaceTexture（由 CallActivity 的 TextureView 提供）。</summary>
        public void AttachPreview(SurfaceTexture tex) { _previewTex = tex; }

        /// <summary>
        /// 回前台后小窗 SurfaceTexture 重建：重绑 GLES 预览 surface；
        /// 若摄像头已断开（息屏/切后台被系统回收）则立即触发重开采集。
        /// </summary>
        internal void OnPreviewResumed(SurfaceTexture tex)
        {
            _previewTex = tex;
            _handler.Post(() =>
            {
                if (!_alive) return;
                try { _gl?.RebindPreview(tex); } catch (Exception ex) { Log.Warn("CallVideo", "重绑预览失败：" + ex.Message); }
                // 采集会话已断（摄像头被系统关掉）→ 强制重开；节流由 ScheduleReopenCamera 内部处理。
                if (_cam == null || _session == null)
                {
                    _lastReopenMs = 0;   // 回前台是用户主动行为，绕过节流立即重开
                    ScheduleReopenCamera("回前台恢复采集");
                }
            });
        }

        public void Start()
        {
            if (_alive) return;
            _alive = true;
            try
            {
                _ep = new IPEndPoint(IPAddress.Parse(_peerIp), _peerPort);
                // 按对端地址族建套接字：直连 IPv6 对端时也能发视频
                _udp = new UdpClient(_ep.AddressFamily);
                try { if (_ep.AddressFamily == AddressFamily.InterNetworkV6) _udp.Client.DualMode = true; } catch { }
                try { _udp.Client.SendBufferSize = 256 * 1024; } catch { }

                _cm = (CameraManager)_ctx.GetSystemService(Context.CameraService);
                string id = PickCameraId(_front);
                if (id == null) { Log.Error("CallVideo", "找不到摄像头"); Dispose(); return; }

                var chars = _cm.GetCameraCharacteristics(id);
                try
                {
                    var o = chars.Get(CameraCharacteristics.SensorOrientation);
                    if (o != null) _sensorOrientation = (int)o;
                }
                catch { }

                UpdateDisplayRotation();
                Log.Info("CallVideo", "传感器方向=" + _sensorOrientation + " 屏幕方向=" + ReadDeviceRotation() +
                    " → 显示旋转=" + _displayRotation + "° 前置=" + _front);

                StartEncoder();
                // GLES 同源渲染器：sensor 横躺帧旋转成竖屏正立后，同一帧既送编码器，
                // 也送本地预览 TextureView（见 Init 里的 previewTex），保证所见即所发。
                // 小窗与编码输出必须完全一致（含不镜像），否则对方看到的会和小窗左右相反。
                // EGL context 与 OnFrameAvailable 同在 MainLooper 线程。
                _gl = new CameraGlRenderer(_displayRotation, TargetW, TargetH, false);
                if (!_gl.Init(_encSurface, _previewTex, _handler))
                {
                    Log.Error("CallVideo", "GLES 渲染器初始化失败，退回直连编码");
                    _gl.Dispose(); _gl = null;
                }
                _cm.OpenCamera(id, new CamCallback(this), _handler);
            }
            catch (Exception ex)
            {
                Log.Error("CallVideo", "启动失败：" + ex);
                Dispose();
            }
        }

        /// <summary>前后摄切换：重建采集会话（编码器不动）。</summary>
        public void SwitchCamera()
        {
            if (!_alive) return;
            _front = !_front;
            _handler.Post(() =>
            {
                try
                {
                    CloseCamera();
                    string id = PickCameraId(_front);
                    if (id == null) return;
                    var chars = _cm.GetCameraCharacteristics(id);
                    try
                    {
                        var o = chars.Get(CameraCharacteristics.SensorOrientation);
                        if (o != null) _sensorOrientation = (int)o;
                    }
                    catch { }
                    UpdateDisplayRotation();
                    // 旋转角与镜像随前后摄变化，必须重建同源渲染器，否则小窗/编码方向错乱。
                    try
                    {
                        _gl?.Dispose(); _gl = null;
                        _cameraInputSurface?.Release(); _cameraInputSurface = null;
                        _gl = new CameraGlRenderer(_displayRotation, TargetW, TargetH, false);
                        if (!_gl.Init(_encSurface, _previewTex, _handler))
                        {
                            Log.Warn("CallVideo", "切换后 GLES 重建失败，退回直连");
                            _gl.Dispose(); _gl = null;
                        }
                    }
                    catch (Exception ex) { Log.Warn("CallVideo", "GLES 重建异常：" + ex.Message); }
                    Log.Info("CallVideo", "切换摄像头 → 显示旋转=" + _displayRotation + "° 前置=" + _front);
                    _cm.OpenCamera(id, new CamCallback(this), _handler);
                }
                catch (Exception ex) { Log.Warn("CallVideo", "切换摄像头失败：" + ex.Message); }
            });
        }

        /// <summary>
        /// 请立刻输出一个关键帧（IDR）。
        /// 对端连续丢帧后会通过信令要求补关键帧，这样画面能马上恢复，
        /// 而不必干等下一个周期 IDR（否则要黑屏/花屏最多 1 秒）。
        /// </summary>
        public void RequestKeyFrame()
        {
            try
            {
                var enc = _enc;
                if (enc == null) return;
                var p = new Bundle();
                p.PutInt(MediaCodec.ParameterKeyRequestSyncFrame, 1);
                enc.SetParameters(p);
            }
            catch (Exception ex) { Log.Warn("CallVideo", "请求关键帧失败：" + ex.Message); }
        }

        /// <summary>
        /// 收到对端丢包反馈：按丢包率分级降码率（AIMD 的乘性减）。
        /// lossRate ∈ [0,1]；老对端不带数值时按中度丢包 0.15 处理，保持兼容。
        /// 降幅分级：轻微 6% / 中度 14% / 严重 25%，越堵降得越狠，快速脱离卡顿。
        /// </summary>
        public void OnLossFeedback(double lossRate = 0.15)
        {
            if (lossRate < 0) lossRate = 0;
            if (lossRate > 1) lossRate = 1;
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            // 节流：1 秒内多次反馈只响应一次，避免叠加降到底
            if (now - _lastLossTs < 1000) return;
            _lastLossTs = now;
            _stableTicks = 0;   // 有丢包 → 清零连续稳定计数，回升需重新开始累计

            double factor;
            if (lossRate < 0.05) factor = 0.94;       // 轻微抖动：少降，保画质
            else if (lossRate < 0.15) factor = 0.86;  // 中度丢包
            else factor = 0.75;                        // 严重拥塞：快速退让，优先流畅

            int next = (int)(_bitrate * factor);
            if (next < _minBitrate) next = _minBitrate;
            if (next != _bitrate)
            {
                _bitrate = next;
                ApplyBitrate();
                Log.Info("CallVideo", "丢包 " + (lossRate * 100).ToString("0") + "% → 降码率至 " + (_bitrate / 1000) + "kbps");
            }
        }

        /// <summary>
        /// 外部（VoiceCallManager）根据带宽估计设置码率上限（天花板）。
        /// 只收紧上限，不直接把当前码率打下去——当前码率由 OnLossFeedback 分级控制，
        /// 两套逻辑分开，避免互相踩导致画面忽清忽糊。
        /// </summary>
        public void SetTargetBitrate(long targetBps)
        {
            int ceiling = (int)Math.Max(_minBitrate, Math.Min(MaxAdaptiveBitrate, targetBps));
            if (ceiling != _ceilingBitrate)
            {
                _ceilingBitrate = ceiling;
                Log.Info("CallVideo", "带宽估计 → 码率上限 " + (ceiling / 1000) + "kbps");
            }
        }

        private void ApplyBitrate()
        {
            try
            {
                var enc = _enc;
                if (enc == null) return;
                // 运行期改码率走 Bundle + PARAMETER_KEY_VIDEO_BITRATE（MediaFormat 只用于 configure 阶段）
                var p = new Bundle();
                p.PutInt(MediaCodec.ParameterKeyVideoBitrate, _bitrate);
                enc.SetParameters(p);
            }
            catch (Exception ex) { Log.Warn("CallVideo", "调整码率失败：" + ex.Message); }
        }

        private string PickCameraId(bool front)
        {
            try
            {
                var facing = front ? LensFacing.Front : LensFacing.Back;
                foreach (var id in _cm.GetCameraIdList())
                {
                    var c = _cm.GetCameraCharacteristics(id);
                    var f = c.Get(CameraCharacteristics.LensFacing);
                    if (f != null && (int)f == (int)facing) return id;
                }
                var all = _cm.GetCameraIdList();
                return all.Length > 0 ? all[0] : null;
            }
            catch { return null; }
        }

        private void StartEncoder()
        {
            // 不同 SoC 的 AVC 编码器对可选项容忍度差异很大：
            //  · MTK（Xiaomi 12）要求 createInputSurface 必须在 start 之前；
            //  · 高通（Redmi K20）对 low-latency / CBR / Baseline 组合可能直接
            //    configure 抛 0x80001001。
            // 因此按“完整参数 → 逐项删可选项”的顺序尝试，谁先成功用谁。
            Exception lastError = null;
            for (int variant = 0; variant < 4 && _enc == null; variant++)
            {
                MediaCodec enc = null;
                try
                {
                    var fmt = MediaFormat.CreateVideoFormat(MediaFormat.MimetypeVideoAvc, _w, _h);
                    fmt.SetInteger(MediaFormat.KeyBitRate, _bitrate);
                    fmt.SetInteger(MediaFormat.KeyFrameRate, Fps);
                    fmt.SetInteger(MediaFormat.KeyIFrameInterval, 1);
                    // COLOR_FormatSurface = 0x7F000789（2130708361）；不同绑定版本常量名不一致，直接写值
                    fmt.SetInteger(MediaFormat.KeyColorFormat, 2130708361);
                    // 画质优先：High profile(8) 比 Baseline(1) 压缩效率高一档，同码率更少马赛克；
                    // BitrateMode VBR(1) 让复杂画面分到更多码率（CBR=2 会把复杂场景压糊）。
                    // low-latency 会强制 CBR 且牺牲画质，清晰度优先时不再启用。
                    // 逐级回退：0=High+VBR → 1=High+VBR(无可选键) → 2=High → 3=编码器默认。
                    if (variant <= 2) { try { fmt.SetInteger(MediaFormat.KeyProfile, 8); } catch { } }
                    if (variant <= 1) { try { fmt.SetInteger(MediaFormat.KeyBitrateMode, 1); } catch { } }

                    enc = MediaCodec.CreateEncoderByType(MediaFormat.MimetypeVideoAvc);
                    enc.Configure(fmt, null, null, MediaCodecConfigFlags.Encode);
                    // createInputSurface 必须在 start 之前调用，否则 MTK 平台会抛
                    // IllegalStateException，本端摄像头拿不到输入 Surface。
                    var surface = enc.CreateInputSurface();
                    enc.Start();
                    _enc = enc;
                    _encSurface = surface;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try { enc?.Release(); } catch { }
                    enc = null;
                }
            }
            if (_enc == null)
                throw lastError ?? new Exception("无法创建 AVC 编码器");

            _drain = new Thread(DrainLoop) { IsBackground = true, Name = "call-video-tx" };
            _drain.Start();
        }

        internal void OnCameraOpened(CameraDevice dev)
        {
            try
            {
                _cam = dev;
                // 所见即所发：Camera2 只把 sensor 横躺帧送进 GLES 的 cameraTex。
                // GLES 旋转成正立后，同一帧既渲染到编码器、也渲染到本地预览 surface
                // （在 CameraGlRenderer.Init 里已绑定 previewTex），两条输出共用一份源。
                // 绝不再让 Camera2 直写预览 TextureView —— 那会绕开旋转，产生横躺小窗。
                if (_gl != null && _gl.CameraTexture != null)
                {
                    _cameraInputSurface = new Surface(_gl.CameraTexture);
                }
                else
                {
                    // GLES 不可用才回退旧路径：直连编码 + 独立的 sensor 横躺预览。
                    _cameraInputSurface = _encSurface;
                    if (_previewTex != null)
                    {
                        _previewTex.SetDefaultBufferSize(SensorW, SensorH);
                        _previewSurface = new Surface(_previewTex);
                    }
                }
                var targets = new List<Surface> { _cameraInputSurface };
                if (_previewSurface != null && _previewSurface != _cameraInputSurface) targets.Add(_previewSurface);
                dev.CreateCaptureSession(targets, new SessionStateCallback(OnSessionReady, s =>
                {
                    Log.Error("CallVideo", "采集会话创建失败");
                }), _handler);
            }
            catch (Exception ex) { Log.Error("CallVideo", "打开会话失败：" + ex.Message); }
        }

        private void OnSessionReady(CameraCaptureSession session)
        {
            try
            {
                _session = session;
                var req = _cam.CreateCaptureRequest(CameraTemplate.Record);
                req.AddTarget(_cameraInputSurface);
                if (_previewSurface != null && _previewSurface != _cameraInputSurface) req.AddTarget(_previewSurface);
                try { req.Set(CaptureRequest.ControlMode, (Java.Lang.Integer)(int)ControlMode.Auto); } catch { }
                session.SetRepeatingRequest(req.Build(), null, _handler);
                Log.Info("CallVideo", "视频发送已启动 " + _w + "x" + _h +
                    (_gl != null ? " (GLES竖屏正立)" : " (直连)") + " → " + _peerIp + ":" + _peerPort);
            }
            catch (Exception ex) { Log.Error("CallVideo", "启动采集失败：" + ex.Message); }
        }

        private void DrainLoop()
        {
            var info = new MediaCodec.BufferInfo();
            uint frameId = 0;
            while (_alive && _enc != null)
            {
                try
                {
                    long nm = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                    if (nm - _lastAdaptTs > 3000)
                    {
                        _lastAdaptTs = nm;
                        // 3 秒周期内无丢包反馈 → 累计一个稳定周期
                        if (nm - _lastLossTs > 3000) _stableTicks++;
                        else _stableTicks = 0;

                        // 连续 2 个稳定周期（约 6 秒无丢包）才回升：避免在丢包阈值附近
                        // 来回跳变造成"糊一下清一下"。加性增每次 +5%，缓慢吃回带宽，
                        // 且永不超过外部带宽估计给出的天花板。
                        int ceiling = _ceilingBitrate;
                        if (_stableTicks >= 2 && _bitrate < ceiling)
                        {
                            int next = (int)(_bitrate * 1.05);
                            _bitrate = Math.Min(ceiling, next);
                            ApplyBitrate();
                            Log.Info("CallVideo", "链路稳定 → 回升码率至 " + (_bitrate / 1000) + "kbps");
                        }
                    }

                    int idx = _enc.DequeueOutputBuffer(info, 8000);
                    if (idx == (int)MediaCodecInfoState.TryAgainLater) continue;
                    if (idx == (int)MediaCodecInfoState.OutputFormatChanged)
                    {
                        // 兜底：部分机型不通过 CodecConfig 帧给 SPS/PPS，而是放在 OutputFormat.csd 里
                        TryCaptureCsdFromFormat();
                        continue;
                    }
                    if (idx < 0) continue;

                    var buf = _enc.GetOutputBuffer(idx);
                    if (buf != null && info.Size > 0)
                    {
                        var data = new byte[info.Size];
                        buf.Position(info.Offset);
                        buf.Get(data, 0, info.Size);

                        // 编码器的 codec-config 帧（SPS/PPS）单独抽取，不用于显示
                        if ((info.Flags & MediaCodecBufferFlags.CodecConfig) != 0)
                        {
                            CaptureCsd(data);
                        }
                        else
                        {
                            // 统一转成 Annex-B（00 00 00 01 起始码）。多数机型硬编输出是
                            // 4 字节长度前缀(AVCC)，没有起始码，接收端按起始码找 SPS/PPS 会找不到。
                            var annexb = ToAnnexB(data);
                            bool key = (info.Flags & MediaCodecBufferFlags.KeyFrame) != 0;
                            frameId++;
                            SendFrame(annexb, key, frameId);
                        }
                    }
                    _enc.ReleaseOutputBuffer(idx, false);
                }
                catch (Exception ex)
                {
                    Log.Warn("CallVideo", "编码读取异常：" + ex.Message);
                    break;
                }
            }
        }

        private void SendFrame(byte[] data, bool key, uint frameId)
        {
            var udp = _udp;
            if (udp == null || data == null || data.Length == 0) return;
            // 关键帧：把 SPS/PPS 前置进去，让对端每收到一个 IDR 就能（重新）初始化解码器
            byte[] payload = data;
            if (key && _sps != null && _pps != null)
            {
                payload = new byte[_sps.Length + _pps.Length + data.Length];
                int p = 0;
                Array.Copy(_sps, 0, payload, p, _sps.Length); p += _sps.Length;
                Array.Copy(_pps, 0, payload, p, _pps.Length); p += _pps.Length;
                Array.Copy(data, 0, payload, p, data.Length);
            }
            int total = (payload.Length + CallVideoProtocol.MaxPayload - 1) / CallVideoProtocol.MaxPayload;
            if (total > 20000) return;
            try
            {
                for (int i = 0; i < total; i++)
                {
                    int off = i * CallVideoProtocol.MaxPayload;
                    int len = Math.Min(CallVideoProtocol.MaxPayload, payload.Length - off);
                    // 发送端已用 GLES 把帧转成竖屏正立；回退直连路径才带旋转角让接收端补偿。
                    int rotationQuarter = _gl == null ? (_displayRotation / 90) : 0;
                    var pkt = CallVideoProtocol.Pack(frameId, i, total, key, payload, off, len, rotationQuarter);
                    var seal = _seal;
                    if (seal == null) continue;   // 无认证密钥绝不发明文视频帧
                    var wire = seal.Seal(pkt);
                    if (wire == null) continue;
                    // 直连优先：UDP 能发就发
                    udp.Send(wire, wire.Length, _ep);
                    // 中继兜底：连了中继再经路径发同一密文分片，接收端按帧号/分片号去重
                    var rs = RelaySender;
                    if (rs != null && !string.IsNullOrEmpty(PeerIdForRelay))
                    {
                        try { rs(PeerIdForRelay, wire); } catch { }
                    }
                }
            }
            catch { }
        }

        /* ---------- H.264 格式归一化（AVCC 长度前缀 → Annex-B 起始码） ---------- */

        private void CaptureCsd(byte[] cfg)
        {
            if (cfg == null || cfg.Length < 4) return;
            var annexb = ToAnnexB(cfg);
            var sps = ExtractNal(annexb, 7);
            var pps = ExtractNal(annexb, 8);
            if (sps != null) _sps = sps;
            if (pps != null) _pps = pps;
        }

        private void TryCaptureCsdFromFormat()
        {
            try
            {
                var f = _enc.OutputFormat;
                if (_sps == null) { var c0 = f.GetByteBuffer("csd-0"); if (c0 != null) _sps = NormalizeCsd(ToArray(c0)); }
                if (_pps == null) { var c1 = f.GetByteBuffer("csd-1"); if (c1 != null) _pps = NormalizeCsd(ToArray(c1)); }
            }
            catch { }
        }

        private static bool HasStartCode(byte[] d)
        {
            for (int i = 0; i + 3 < d.Length; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0 && (d[i + 2] == 1 || (i + 3 < d.Length && d[i + 2] == 0 && d[i + 3] == 1)))
                    return true;
            }
            return false;
        }

        private static bool IsNalStart(byte[] d, int i)
        {
            return d[i] == 0 && d[i + 1] == 0 && (d[i + 2] == 1 || (i + 3 < d.Length && d[i + 2] == 0 && d[i + 3] == 1));
        }

        /// <summary>把 AVCC（4 字节长度前缀）转成 Annex-B（00 00 00 01 起始码）。已是 Annex-B 则原样返回。</summary>
        private static byte[] ToAnnexB(byte[] src)
        {
            if (src == null || src.Length < 4) return src;
            if (HasStartCode(src)) return src;
            var outb = new List<byte>(src.Length + 16);
            int i = 0;
            while (i + 4 <= src.Length)
            {
                int len = (src[i] << 24) | (src[i + 1] << 16) | (src[i + 2] << 8) | src[i + 3];
                i += 4;
                if (len < 0 || i + len > src.Length)
                {
                    for (int k = i; k < src.Length; k++) outb.Add(src[k]);
                    break;
                }
                outb.Add(0); outb.Add(0); outb.Add(0); outb.Add(1);
                for (int k = 0; k < len; k++) outb.Add(src[i + k]);
                i += len;
            }
            return outb.ToArray();
        }

        /// <summary>从 Annex-B 字节流里抠出指定类型(type)的 NAL（含起始码），找不到返回 null。</summary>
        private static byte[] ExtractNal(byte[] d, int type)
        {
            int n = d.Length;
            for (int i = 0; i + 4 < n; i++)
            {
                if (!IsNalStart(d, i)) continue;
                int payloadStart = (d[i + 2] == 1) ? i + 3 : i + 4;
                int t = d[payloadStart] & 0x1F;
                if (t != type) continue;
                int j = payloadStart + 1;
                while (j + 3 < n && !IsNalStart(d, j)) j++;
                int end = (j + 3 < n) ? j : n;
                var outb = new byte[end - i];
                Array.Copy(d, i, outb, 0, outb.Length);
                return outb;
            }
            return null;
        }

        private static byte[] ToArray(Java.Nio.ByteBuffer bb)
        {
            if (bb == null) return null;
            bb.Rewind();
            var b = new byte[bb.Remaining()];
            bb.Get(b);
            return b;
        }

        /// <summary>把裸 csd（可能带 4 字节长度前缀，或已是起始码）规整成 Annex-B NAL。</summary>
        private static byte[] NormalizeCsd(byte[] nal)
        {
            if (nal == null || nal.Length == 0) return null;
            if (HasStartCode(nal)) return nal;
            byte[] body = nal;
            if (nal.Length > 4)
            {
                int len = (nal[0] << 24) | (nal[1] << 16) | (nal[2] << 8) | nal[3];
                if (len == nal.Length - 4)
                {
                    body = new byte[nal.Length - 4];
                    Array.Copy(nal, 4, body, 0, body.Length);
                }
            }
            var outb = new byte[body.Length + 4];
            outb[0] = 0; outb[1] = 0; outb[2] = 0; outb[3] = 1;
            Array.Copy(body, 0, outb, 4, body.Length);
            return outb;
        }

        private void CloseCamera()
        {
            try { _session?.StopRepeating(); } catch { }
            try { _session?.Close(); } catch { }
            _session = null;
            try { _cam?.Close(); } catch { }
            _cam = null;
        }

        public void Dispose()
        {
            _alive = false;
            try { _drain?.Join(400); } catch { }
            CloseCamera();
            try { _gl?.Dispose(); } catch { } _gl = null;
            try { _cameraInputSurface?.Release(); } catch { } _cameraInputSurface = null;
            try { _enc?.Stop(); } catch { }
            try { _enc?.Release(); } catch { }
            _enc = null;
            try { _encSurface?.Release(); } catch { }
            _encSurface = null;
            try { _previewSurface?.Release(); } catch { }
            _previewSurface = null;
            try { _udp?.Close(); } catch { }
            _udp = null;
        }

        private sealed class CamCallback : CameraDevice.StateCallback
        {
            private readonly CallVideoSender _o;
            public CamCallback(CallVideoSender o) { _o = o; }
            public override void OnOpened(CameraDevice camera) { _o.OnCameraOpened(camera); }
            public override void OnDisconnected(CameraDevice camera)
            {
                try { camera.Close(); } catch { }
                // 息屏/切后台时系统可能回收摄像头；通话未挂断则延迟自动重开，
                // 否则回前台后采集永远停在断开状态（对方看不到本机画面）。
                _o.ScheduleReopenCamera("摄像头断开");
            }
            public override void OnError(CameraDevice camera, CameraError error)
            {
                try { camera.Close(); } catch { }
                Log.Error("CallVideo", "摄像头错误：" + error);
                _o.ScheduleReopenCamera("摄像头错误 " + error);
            }
        }

        private long _lastReopenMs;
        private volatile bool _reopenPending;

        /// <summary>
        /// 摄像头被系统回收（息屏/切后台）后延迟重开。带节流与去重，避免错误风暴；
        /// 通话已挂断(_alive=false)则不再重开。重开沿用当前前后摄与旋转角。
        /// </summary>
        internal void ScheduleReopenCamera(string reason)
        {
            if (!_alive || _reopenPending) return;
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (now - _lastReopenMs < 1200) return;   // 1.2s 节流，防止反复错误重启
            _lastReopenMs = now;
            _reopenPending = true;
            _handler.PostDelayed(() =>
            {
                _reopenPending = false;
                if (!_alive || _cm == null) return;
                try
                {
                    CloseCamera();
                    string id = PickCameraId(_front);
                    if (id == null) return;
                    var chars = _cm.GetCameraCharacteristics(id);
                    try
                    {
                        var o = chars.Get(CameraCharacteristics.SensorOrientation);
                        if (o != null) _sensorOrientation = (int)o;
                    }
                    catch { }
                    UpdateDisplayRotation();
                    Log.Info("CallVideo", "自动重开摄像头（" + reason + "）旋转=" + _displayRotation + "° 前置=" + _front);
                    _cm.OpenCamera(id, new CamCallback(this), _handler);
                }
                catch (Exception ex) { Log.Warn("CallVideo", "自动重开摄像头失败：" + ex.Message); }
            }, 600);
        }

        /// <summary>采集链路是否仍存活（会话与摄像头都在）。界面回前台据此判断是否需要重建。</summary>
        public bool IsCaptureAlive { get { return _alive && _cam != null && _session != null; } }
    }

    /// <summary>对端视频：收 UDP 分片 → 组帧 → 硬解 → 渲染到 Surface。</summary>
    public sealed class CallVideoReceiver : IDisposable
    {
        private readonly int _port;
        private readonly Handler _handler = new Handler(Looper.MainLooper);

        private UdpClient _udp;
        private Thread _recv, _decode;
        private volatile bool _alive;
        private volatile VideoSeal _seal;   // 由 VoiceCallManager 注入已认证会话密钥

        /// <summary>注入视频解密密钥；未注入前收到的包一律丢弃。</summary>
        public void SetKey(byte[] key, string binding = null)
        { _seal = key == null ? null : new VideoSeal(key, binding); }

        private MediaCodec _dec;
        private Surface _surface;
        // 发送端 GLES 输出正立 480x640，解码默认也按它；真实尺寸以 OutputFormat 为准。
        private int _w = 480, _h = 640;

        private readonly object _lock = new object();
        private readonly Dictionary<uint, Frame> _frames = new Dictionary<uint, Frame>();
        private Frame _ready;         // 待解码的最新整帧
        private uint _lastDecoded;
        // 视频重放窗口：记录最近完整组好的帧号，杜绝旧帧密文被原样重放刷屏。
        // UDP 乱序仍在窗口内允许，超过窗口的"远古帧"直接拒收。
        private const int VideoReplayWindow = 256;
        private readonly HashSet<uint> _seenFrames = new HashSet<uint>();
        private readonly Queue<uint> _seenOrder = new Queue<uint>();
        private int _fps, _fpsCount;
        private DateTime _fpsAt = DateTime.Now;

        // —— 组帧健壮性（修掉原实现的致命缺陷）——
        // 原实现里「组不全的帧」永远不会移除（只有组满才 Remove），累积到 6 帧后
        // 又用 _frames.Clear() 把所有正在组装的帧一起清掉。于是只要丢过一次包，
        // 后续每一帧都会被反复清空，视频再也出不来（表现为接通后黑屏或极卡）。
        // 现改为：单帧超时淘汰 + 容量满时只丢最老的一帧；并统计连续丢帧，
        // 触发 PLI 请对端立刻补发关键帧（参照 WebRTC / meshenger 的丢包恢复做法）。
        private const int MaxPendingFrames = 8;      // 同时组装的帧数上限
        private const int FrameTimeoutMs = 300;      // 单帧组装超时（超过即丢弃该帧）
        private const int PliAfterLost = 3;          // 连续丢这么多帧就请求关键帧
        private int _lostFrames;

        // 丢包统计（用于自适应码率反馈）：expected=应收到分片数，received=实收
        private long _expectedParts, _receivedParts;
        private long _lastLossReport;
        // 解码停滞看门狗：输入在流动但长时间无输出 → 请对端补关键帧
        private long _lastInputTs, _lastOutputTs, _lastStallPli;
        
        // 带宽估计反馈：接收端定期评估丢包率并请求发送端调整码率
        private long _lastLossReportMs = 0;

        /// <summary>连续丢帧、需要请对端立刻补一个关键帧（IDR）时触发。</summary>
        public event Action OnNeedKeyFrame;

        /// <summary>
        /// 收到非摄像头主流的分片（屏幕共享/多方附加画面）。
        /// 参数为 (streamId, 解密后的完整 LCV1 分片)，上层按 streamId 交给对应解码通道。
        /// </summary>
        public event Action<int, byte[]> OnAuxStream;

        /// <summary>解码帧尺寸确定/变化（OutputFormatChanged）时触发，渲染端据此重算 transform。</summary>
        public event Action OnFrameSizeChanged;

        /// <summary>
        /// 对端画面旋转角变化（0/90/180/270）：来自视频帧头，告知渲染端把画面转正。
        /// 参数即顺时针旋转度数。
        /// </summary>
        public event Action<int> OnRotationChanged;
        private int _remoteRotation = -1;
        public int RemoteRotation { get { return _remoteRotation < 0 ? 0 : _remoteRotation; } }

        /// <summary>丢包率超阈值时触发，请本端通知对端降码率（自适应码率反馈）。</summary>
        public event Action OnVideoLoss;
        /// <summary>携带精确丢包率(0..1)的反馈，供发送端分级调整码率。</summary>
        public event Action<double> OnVideoLossRate;

        /// <summary>
        /// 收到发送端的目标码率设置（自适应码率反馈）。
        /// </summary>
        public void SetTargetBitrate(long targetBps)
        {
            // 接收端不直接改码率，而是通过信令通知发送端
            // 这里可以记录用于统计
            Log.Info("CallVideo", "接收端收到目标码率建议: " + (targetBps / 1000) + "kbps");
        }

        public int Fps { get { return _fps; } }
        public bool RenderReady { get { return _surface != null; } }
        /// <summary>解码后帧的真实宽高（来自 OutputFormat），供渲染端按真实比例做 cover 缩放。</summary>
        public int FrameWidth { get { return _w; } }
        public int FrameHeight { get { return _h; } }

        public CallVideoReceiver(int port) { _port = port; }

        public void AttachSurface(Surface surface)
        {
            // surface 变了要重建解码器；顺手把旧的真正释放掉，避免解码器泄漏。
            var old = _dec;
            _surface = surface;
            _dec = null;
            if (old != null) { try { old.Release(); } catch { } }
        }

        public void Start()
        {
            if (_alive) return;
            _alive = true;
            try
            {
                // 优先双栈绑定：同一个视频端口同时接收 IPv4 与 IPv6，兼容直连 IPv6 对端
                if (Socket.OSSupportsIPv6)
                {
                    try
                    {
                        var u6 = new UdpClient(AddressFamily.InterNetworkV6);
                        u6.Client.DualMode = true;
                        u6.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, _port));
                        _udp = u6;
                    }
                    catch { _udp = null; }
                }
                if (_udp == null) _udp = new UdpClient(_port);
                try { _udp.Client.ReceiveBufferSize = 512 * 1024; } catch { }
            }
            catch (Exception ex)
            {
                Log.Error("CallVideo", "视频端口 " + _port + " 绑定失败：" + ex.Message + "（可能上一通未释放）");
                _alive = false;
                return;
            }

            _recv = new Thread(RecvLoop) { IsBackground = true, Name = "call-video-rx" };
            _recv.Start();
            _decode = new Thread(DecodeLoop) { IsBackground = true, Name = "call-video-dec" };
            _decode.Start();

            // 启动即请求一次关键帧，缩短首帧延迟（对端可能刚建立链路还没吐 IDR）
            try { OnNeedKeyFrame?.Invoke(); } catch { }
        }

        private void RecvLoop()
        {
            var ep = new IPEndPoint(
                _udp != null && _udp.Client.AddressFamily == AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Any : IPAddress.Any, 0);
            while (_alive && _udp != null)
            {
                byte[] data;
                try { data = _udp.Receive(ref ep); }
                catch { break; }
                if (data == null) continue;
                ProcessWire(data);
            }
        }

        /// <summary>
        /// 处理一个已收到的视频密文分片（UDP 直连与中继兜底共用同一条解密/组帧链路）。
        /// 中继来的分片可能与 UDP 重复，靠帧号 fid + 分片号 idx 判重，重复片直接忽略。
        /// </summary>
        internal void FeedWire(byte[] data)
        {
            if (_alive) ProcessWire(data);
        }

        private void ProcessWire(byte[] data)
        {
                // 先解密（无认证密钥或认证失败一律丢弃，绝不喂给解码器）
                var seal = _seal;
                if (seal == null) return;
                var plain = seal.Open(data);
                if (plain == null) return;

                uint fid; int idx, total; bool key; int off, len; int rotation, streamId;
                if (!CallVideoProtocol.Unpack(plain, plain.Length, out fid, out idx, out total, out key, out off, out len, out rotation, out streamId)) return;

                // 多路复用：非摄像头主流的分片（屏幕共享 / 多方附加画面）转发给上层
                // 按 streamId 分发到独立解码通道；主画面(streamId=0)继续走下面原流程，零回归。
                if (streamId != CallVideoProtocol.StreamCamera)
                {
                    try { OnAuxStream?.Invoke(streamId, plain); } catch { }
                    return;
                }

                // 旋转角变化时通知渲染端（只在变化时触发，避免每帧刷 UI）
                int rotationDeg = rotation * 90;
                if (rotationDeg != _remoteRotation)
                {
                    _remoteRotation = rotationDeg;
                    try { OnRotationChanged?.Invoke(rotationDeg); } catch { }
                }

                lock (_lock)
                {
                    long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;

                    // ⓪ 重放过滤：远古帧与已完整收过的帧一律丢弃。
                    //    分片级去重靠 f.Parts[idx] != null，这里只管整帧重放。
                    if (_lastDecoded > VideoReplayWindow && fid < _lastDecoded - VideoReplayWindow) return;
                    if (_seenFrames.Contains(fid)) return;

                    // ① 超时淘汰：丢过一片的帧永远组不满，必须按时间清掉；
                    //    否则它们会一直占着字典，进而触发整体 Clear 把新帧也清掉。
                    if (_frames.Count > 0)
                    {
                        List<uint> dead = null;
                        foreach (var kv in _frames)
                        {
                            if (now - kv.Value.FirstSeen > FrameTimeoutMs)
                                (dead ?? (dead = new List<uint>())).Add(kv.Key);
                        }
                        if (dead != null)
                        {
                            foreach (var id in dead) { _frames.Remove(id); _lostFrames++; }
                        }
                    }

                    Frame f;
                    if (!_frames.TryGetValue(fid, out f))
                    {
                        // ② 容量满时只丢最老的一帧，绝不整体 Clear
                        if (_frames.Count >= MaxPendingFrames)
                        {
                            uint oldest = 0; long oldestAt = long.MaxValue;
                            foreach (var kv in _frames)
                            {
                                if (kv.Value.FirstSeen < oldestAt) { oldestAt = kv.Value.FirstSeen; oldest = kv.Key; }
                            }
                            _frames.Remove(oldest);
                            _lostFrames++;
                        }
                        f = new Frame { Id = fid, Total = total, Parts = new byte[total][], Key = key, FirstSeen = now };
                        _frames[fid] = f;
                        _expectedParts += total;
                    }
                    if (idx >= f.Parts.Length) return;

                    if (f.Parts[idx] == null)
                    {
                        // 致命 bug 修复：必须从解密后的 plain 拷负载，不能用密文 data。
                        // 原实现用 Array.Copy(data, off, ...) —— data 是「12字节nonce+密文」，
                        // off=HeaderSize=12 落在密文载体上，组出来的整帧全是密文字节，
                        // 解码器拿到后必然花屏/黑屏（换了加密库后才暴露，明文时代看不出来）。
                        // plain 的结构是 [LC 头12字节][payload]，off/len 正是相对它解析出来的。
                        var part = new byte[len];
                        Array.Copy(plain, off, part, 0, len);
                        f.Parts[idx] = part;
                        f.Got++;
                        _receivedParts++;
                    }

                    if (f.Got == f.Total)
                    {
                        _frames.Remove(fid);
                        // 只有完整且通过 AEAD 的帧才记入重放窗口；残缺帧不占名额。
                        if (!_seenFrames.Add(fid))
                        {
                            _lostFrames++;
                            return;
                        }
                        _seenOrder.Enqueue(fid);
                        while (_seenOrder.Count > VideoReplayWindow)
                        {
                            uint old = _seenOrder.Dequeue();
                            _seenFrames.Remove(old);
                        }
                        if (f.Id > _lastDecoded)
                        {
                            // ③ 组帧：按各分片实际长度拼接
                            int cap = 0;
                            for (int i = 0; i < f.Total; i++) cap += f.Parts[i] == null ? 0 : f.Parts[i].Length;
                            var frame = new byte[cap];
                            int pos = 0; bool ok = true;
                            for (int i = 0; i < f.Total; i++)
                            {
                                if (f.Parts[i] == null) { ok = false; break; }
                                Array.Copy(f.Parts[i], 0, frame, pos, f.Parts[i].Length);
                                pos += f.Parts[i].Length;
                            }
                            if (ok && pos > 0)
                            {
                                f.Data = frame;
                                _ready = f;   // 只留最新帧：解码跟不上时自动丢旧帧（低延迟优先）
                                _lostFrames = 0;
                            }
                            else _lostFrames++;
                        }
                        else
                        {
                            _lostFrames = 0;   // 迟到的旧帧，不算丢帧
                        }
                    }

                    // ⑤ 每秒评估一次丢包率，超阈值就通知对端降码率（自适应码率反馈）
                    CheckLossFeedback(now);
                }

                // ④ 连续丢帧：请对端立刻补一个 IDR，不等下一个周期关键帧
                if (_lostFrames >= PliAfterLost)
                {
                    _lostFrames = 0;
                    try { OnNeedKeyFrame?.Invoke(); } catch { }
                }
        }

        /// <summary>每秒评估一次丢包率，超阈值就通知对端降码率（自适应码率反馈）。</summary>
        private void CheckLossFeedback(long nowMs)
        {
            if (nowMs - _lastLossReportMs < 1000) return;   // 每秒最多评估一次
            _lastLossReportMs = nowMs;
            if (_expectedParts <= 0) return;
            double loss = 1.0 - (double)_receivedParts / _expectedParts;
            _expectedParts = 0;
            _receivedParts = 0;
            // 分级反馈：5% 起报（携带精确丢包率），让发送端按严重程度分级降码率，
            // 而不是布尔式"一丢包就降"导致偶发抖动也伤画质。
            if (loss > 0.05)
            {
                try { OnVideoLossRate?.Invoke(loss); } catch { }
                if (loss > 0.20) { try { OnVideoLoss?.Invoke(); } catch { } }
            }
        }

        private void DecodeLoop()
        {
            var info = new MediaCodec.BufferInfo();
            while (_alive)
            {
                Frame f = null;
                lock (_lock)
                {
                    if (_ready != null) { f = _ready; _ready = null; }
                }
                if (f == null) { Thread.Sleep(4); continue; }
                if (_surface == null) { Thread.Sleep(20); continue; }

                try
                {
                    if (_dec == null)
                    {
                        byte[] sps, pps;
                        if (!ExtractCsd(f.Data, out sps, out pps)) continue;   // 等带 SPS/PPS 的关键帧
                        if (!InitDecoder(sps, pps)) continue;
                    }

                    int idx = _dec.DequeueInputBuffer(4000);
                    if (idx >= 0)
                    {
                        var ib = _dec.GetInputBuffer(idx);
                        if (ib != null && f.Data.Length <= ib.Capacity())
                        {
                            ib.Clear();
                            ib.Put(f.Data);
                            _dec.QueueInputBuffer(idx, 0, f.Data.Length, (long)(f.Id * 1000L * 1000L / 24), 0);
                            _lastDecoded = f.Id;
                            _lastInputTs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                        }
                    }

                    DrainOutput(info);

                    // 解码停滞看门狗：输入在流动但长时间无输出（解码器卡在等 IDR）→ 请对端补关键帧
                    long nm = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                    if (_dec != null && _surface != null && (nm - _lastInputTs) < 2000 && (nm - _lastOutputTs) > 1500)
                    {
                        if (nm - _lastStallPli > 1000)
                        {
                            _lastStallPli = nm;
                            try { OnNeedKeyFrame?.Invoke(); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("CallVideo", "解码异常：" + ex.Message);
                    try { _dec?.Release(); } catch { }
                    _dec = null;
                }
            }
        }

        private void DrainOutput(MediaCodec.BufferInfo info)
        {
            var dec = _dec;
            if (dec == null) return;
            int guard = 0;
            while (true)
            {
                int o = dec.DequeueOutputBuffer(info, 0);
                if (o == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    try
                    {
                        var fmt = dec.OutputFormat;
                        int w = fmt.GetInteger(MediaFormat.KeyWidth);
                        int h = fmt.GetInteger(MediaFormat.KeyHeight);
                        if (w > 0 && h > 0 && (w != _w || h != _h))
                        {
                            _w = w; _h = h;
                            try { OnFrameSizeChanged?.Invoke(); } catch { }
                        }
                    }
                    catch { }
                    continue;
                }
                if (o == (int)MediaCodecInfoState.OutputBuffersChanged) continue;
                if (o < 0) break;
                try { dec.ReleaseOutputBuffer(o, true); } catch { }
                _fpsCount++;
                _lastOutputTs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                var now = DateTime.Now;
                if ((now - _fpsAt).TotalMilliseconds >= 1000)
                {
                    _fps = _fpsCount; _fpsCount = 0; _fpsAt = now;
                }
                if (++guard > 32) break;
            }
        }

        private bool InitDecoder(byte[] sps, byte[] pps)
        {
            try
            {
                var fmt = MediaFormat.CreateVideoFormat(MediaFormat.MimetypeVideoAvc, _w, _h);
                fmt.SetByteBuffer("csd-0", Java.Nio.ByteBuffer.Wrap(sps));
                fmt.SetByteBuffer("csd-1", Java.Nio.ByteBuffer.Wrap(pps));
                var dec = MediaCodec.CreateDecoderByType(MediaFormat.MimetypeVideoAvc);
                dec.Configure(fmt, _surface, null, 0);
                dec.Start();
                _dec = dec;
                Log.Info("CallVideo", "视频解码器已启动 " + _w + "x" + _h);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("CallVideo", "视频解码器初始化失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>从 Annex-B 帧里挑出 SPS(7) / PPS(8)。</summary>
        private static bool ExtractCsd(byte[] d, out byte[] sps, out byte[] pps)
        {
            sps = null; pps = null;
            var marks = new List<int>();
            for (int i = 0; i + 3 < d.Length; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) marks.Add(i);
            }
            for (int m = 0; m < marks.Count; m++)
            {
                int start = marks[m];
                int end = m + 1 < marks.Count ? marks[m + 1] : d.Length;
                int hdr = start + 3;
                if (hdr >= d.Length) continue;
                int type = d[hdr] & 0x1F;
                if (type != 7 && type != 8) continue;
                var nal = new byte[end - start];
                Array.Copy(d, start, nal, 0, nal.Length);
                if (type == 7) sps = nal; else pps = nal;
            }
            return sps != null && pps != null;
        }

        public void Dispose()
        {
            _alive = false;
            try { _udp?.Close(); } catch { }
            _udp = null;
            try { _recv?.Join(300); } catch { }
            try { _decode?.Join(500); } catch { }
            try { _dec?.Stop(); } catch { }
            try { _dec?.Release(); } catch { }
            _dec = null;
            _surface = null;
            lock (_lock) { _frames.Clear(); _ready = null; }
        }

        private sealed class Frame
        {
            public uint Id;
            public int Total;
            public int Got;
            public bool Key;
            public byte[][] Parts;
            public byte[] Data;
            /// <summary>首片到达时刻（毫秒），用于超时淘汰未组满的帧。</summary>
            public long FirstSeen;
        }
    }
}
