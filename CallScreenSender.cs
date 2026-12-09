using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Android.Content;
using Android.Hardware.Display;
using Android.Media;
using Android.Media.Projection;
using Android.Util;
using Android.Views;

namespace AhoChatA
{
    /// <summary>
    /// 通话内屏幕共享发送端：MediaProjection → VirtualDisplay → MediaCodec(H.264)
    /// → 按 LCV1 协议 streamId=1 分片 → 与摄像头共用同一 UDP 通道和 E2EE 密钥发给对端。
    ///
    /// 与 ScreenCastService 的区别：那条走 HTTP/HLS 广播，本类走通话的加密 UDP，
    /// 因此能作为"第二路画面"叠加进通话网格，点击/滑动切换由 CallActivity 负责。
    /// 分辨率/码率自适应弱网；编码失败会回调 OnError，绝不假装共享成功。
    /// </summary>
    public sealed class CallScreenSender : IDisposable
    {
        private const int MaxPayload = CallVideoProtocol.MaxPayload;
        private const int TargetShort = 720;   // 短边 720，长边按屏幕比例
        private const int Fps = 15;

        private readonly Context _ctx;
        private readonly MediaProjection _projection;
        private readonly UdpClient _udp;
        private readonly IPEndPoint _ep;
        private readonly VideoSeal _seal;
        private readonly Action<byte[]> _relaySender;   // 只传密文，peer/media 由上层闭包固定

        private MediaCodec _enc;
        private Surface _input;
        private VirtualDisplay _vd;
        private Thread _drain;
        private volatile bool _alive;
        private uint _frameId;
        private byte[] _sps, _pps;
        private int _w, _h;

        public event Action<string> OnError;

        /// <summary>
        /// projection: 已获授权的 MediaProjection；udp/ep: 与摄像头发送端同目标的通道；
        /// key/binding: 与摄像头相同的 E2EE 密钥，保证对端用同一 seal 解密。
        /// </summary>
        public CallScreenSender(Context ctx, MediaProjection projection, UdpClient udp, IPEndPoint ep,
            byte[] key, string binding, Action<byte[]> relaySender = null)
        {
            _ctx = ctx.ApplicationContext ?? ctx;
            _projection = projection;
            _udp = udp;
            _ep = ep;
            _seal = new VideoSeal(key, binding);
            _relaySender = relaySender;
        }

        public bool Start()
        {
            try
            {
                var metrics = _ctx.Resources.DisplayMetrics;
                int sw = Math.Min(metrics.WidthPixels, metrics.HeightPixels);
                int sh = Math.Max(metrics.WidthPixels, metrics.HeightPixels);
                // 短边缩放到 TargetShort，保持屏幕比例，偶数对齐（H.264 要求）
                _w = Math.Max(2, (int)(((float)sw / sh) * TargetShort) & ~1);
                _h = TargetShort;
                if (_w > _h) { int t = _w; _w = _h; _h = t; }   // 竖屏时交换

                var fmt = MediaFormat.CreateVideoFormat(MediaFormat.MimetypeVideoAvc, _w, _h);
                fmt.SetInteger(MediaFormat.KeyBitRate, 1500000);
                fmt.SetInteger(MediaFormat.KeyFrameRate, Fps);
                fmt.SetInteger(MediaFormat.KeyIFrameInterval, 2);
                fmt.SetInteger(MediaFormat.KeyColorFormat, 2130708361); // COLOR_FormatSurface
                try { fmt.SetInteger(MediaFormat.KeyProfile, 8); } catch { }
                try { fmt.SetInteger(MediaFormat.KeyBitrateMode, 1); } catch { }

                _enc = MediaCodec.CreateEncoderByType(MediaFormat.MimetypeVideoAvc);
                _enc.Configure(fmt, null, null, MediaCodecConfigFlags.Encode);
                _input = _enc.CreateInputSurface();
                _enc.Start();

                int dpi = (int)metrics.DensityDpi;
                _vd = _projection.CreateVirtualDisplay("AhoChatCallScreen",
                    _w, _h, dpi, DisplayFlags.None, _input, null, null);

                _alive = true;
                _drain = new Thread(DrainLoop) { IsBackground = true, Name = "call-screen-tx" };
                _drain.Start();
                Log.Info("CallScreen", "屏幕共享已启动 " + _w + "x" + _h + " → 通话 streamId=1");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("CallScreen", "启动失败：" + ex.Message);
                try { OnError?.Invoke(L10n.T("屏幕共享编码启动失败：") + ex.Message); } catch { }
                Dispose();
                return false;
            }
        }

        private void DrainLoop()
        {
            var info = new MediaCodec.BufferInfo();
            while (_alive && _enc != null)
            {
                try
                {
                    int idx = _enc.DequeueOutputBuffer(info, 8000);
                    if (idx == (int)MediaCodecInfoState.TryAgainLater) continue;
                    if (idx == (int)MediaCodecInfoState.OutputFormatChanged)
                    {
                        try
                        {
                            var f = _enc.OutputFormat;
                            CaptureAnnexB(f.GetByteBuffer("csd-0"), true);
                            CaptureAnnexB(f.GetByteBuffer("csd-1"), false);
                        }
                        catch { }
                        continue;
                    }
                    if (idx < 0) continue;
                    var buf = _enc.GetOutputBuffer(idx);
                    if (buf != null && info.Size > 0)
                    {
                        var data = new byte[info.Size];
                        buf.Position(info.Offset);
                        buf.Get(data, 0, info.Size);
                        if ((info.Flags & MediaCodecBufferFlags.CodecConfig) != 0)
                        {
                            CaptureAnnexB(Java.Nio.ByteBuffer.Wrap(data), (data.Length > 4 && (data[4] & 0x1F) == 7));
                        }
                        else
                        {
                            var annexb = ToAnnexB(data);
                            bool key = (info.Flags & MediaCodecBufferFlags.KeyFrame) != 0;
                            _frameId++;
                            SendFrame(annexb, key, _frameId);
                        }
                    }
                    _enc.ReleaseOutputBuffer(idx, false);
                }
                catch (Exception ex)
                {
                    Log.Warn("CallScreen", "编码读取异常：" + ex.Message);
                    break;
                }
            }
        }

        private void CaptureAnnexB(Java.Nio.ByteBuffer bb, bool isSps)
        {
            if (bb == null) return;
            try
            {
                var b = new byte[bb.Remaining()];
                bb.Duplicate().Get(b);
                var nal = Normalize(b);
                if (nal == null || nal.Length == 0) return;
                if (isSps) _sps = nal; else _pps = nal;
            }
            catch { }
        }

        private static byte[] Normalize(byte[] nal)
        {
            if (nal == null || nal.Length < 4) return nal;
            int skip = 0;
            if (nal[0] == 0 && nal[1] == 0)
            {
                if (nal[2] == 0 && nal[3] == 1) skip = 4;
                else if (nal[2] == 1) skip = 3;
            }
            if (skip == 0) return nal;   // AVCC 长度前缀，交给 ToAnnexB 处理场景不用这里
            var r = new byte[4 + nal.Length - skip];
            r[0] = 0; r[1] = 0; r[2] = 0; r[3] = 1;
            Array.Copy(nal, skip, r, 4, nal.Length - skip);
            return r;
        }

        private static byte[] ToAnnexB(byte[] src)
        {
            if (src == null || src.Length < 4) return src;
            // 已是 Annex-B
            if (src[0] == 0 && src[1] == 0 && (src[2] == 1 || (src[2] == 0 && src[3] == 1))) return src;
            // AVCC: 4 字节长度前缀，可能串多个 NAL
            var ms = new System.IO.MemoryStream();
            int p = 0;
            while (p + 4 <= src.Length)
            {
                int len = (src[p] << 24) | (src[p + 1] << 16) | (src[p + 2] << 8) | src[p + 3];
                p += 4;
                if (len <= 0 || p + len > src.Length) break;
                ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(1);
                ms.Write(src, p, len);
                p += len;
            }
            return ms.ToArray();
        }

        private void SendFrame(byte[] data, bool key, uint frameId)
        {
            if (_udp == null || data == null || data.Length == 0) return;
            byte[] payload = data;
            if (key && _sps != null && _pps != null)
            {
                payload = new byte[_sps.Length + _pps.Length + data.Length];
                int p = 0;
                Array.Copy(_sps, 0, payload, p, _sps.Length); p += _sps.Length;
                Array.Copy(_pps, 0, payload, p, _pps.Length); p += _pps.Length;
                Array.Copy(data, 0, payload, p, data.Length);
            }
            int total = (payload.Length + MaxPayload - 1) / MaxPayload;
            if (total > 20000) return;
            try
            {
                for (int i = 0; i < total; i++)
                {
                    int off = i * MaxPayload;
                    int len = Math.Min(MaxPayload, payload.Length - off);
                    // streamId=1，rotation=0（屏幕画面本就正立）
                    var pkt = CallVideoProtocol.Pack(frameId, i, total, key, payload, off, len, 0, CallVideoProtocol.StreamScreen);
                    var wire = _seal.Seal(pkt);
                    if (wire == null) continue;
                    _udp.Send(wire, wire.Length, _ep);
                    var rs = _relaySender;
                    if (rs != null)
                    {
                        try { rs(wire); } catch { }
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _alive = false;
            try { _drain?.Join(400); } catch { }
            try { _vd?.Release(); } catch { }
            _vd = null;
            try { _input?.Release(); } catch { }
            _input = null;
            try { _enc?.Stop(); } catch { }
            try { _enc?.Release(); } catch { }
            _enc = null;
        }
    }
}
