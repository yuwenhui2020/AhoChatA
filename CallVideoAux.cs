using System;
using System.Collections.Generic;
using System.Threading;
using Android.Media;
using Android.Views;
using Android.Util;
using Java.Nio;

namespace AhoChatA
{
    /// <summary>
    /// 辅助视频解码通道：承载屏幕共享 / 多方附加画面（streamId != 0）。
    ///
    /// 分片由主 CallVideoReceiver 解密后经 OnAuxStream 转发进来（已是 LCV1 明文分片），
    /// 本类只做组帧 + H.264 硬解 + 渲染到独立 Surface。每个 streamId 一个实例，互不干扰。
    /// 这样主摄像头链路(streamId=0)完全不动，屏幕共享/多方画面作为并列通道接入，
    /// 任一附加通道出错都不会拖垮正在进行的点对点通话。
    /// </summary>
    public sealed class CallVideoAuxReceiver : IDisposable
    {
        private readonly int _streamId;
        private MediaCodec _dec;
        private Surface _surface;
        private int _w = 1280, _h = 720;
        private volatile bool _alive;
        private readonly object _lock = new object();
        private readonly Dictionary<uint, AuxFrame> _frames = new Dictionary<uint, AuxFrame>();
        private byte[] _ready;
        private const int MaxPendingFrames = 6;
        private const int FrameTimeoutMs = 300;
        private readonly Thread _decode;
        private readonly MediaCodec.BufferInfo _info = new MediaCodec.BufferInfo();
        private long _lastKeyReq;

        /// <summary>解码尺寸确定/变化时触发（渲染端据此重算 transform）。</summary>
        public event Action OnFrameSizeChanged;
        /// <summary>需要请对端补关键帧（首帧/解码停滞）。</summary>
        public event Action OnNeedKeyFrame;

        public int FrameWidth { get { return _w; } }
        public int FrameHeight { get { return _h; } }
        public int StreamId { get { return _streamId; } }

        public CallVideoAuxReceiver(int streamId)
        {
            _streamId = streamId;
            _alive = true;
            _decode = new Thread(DecodeLoop) { IsBackground = true, Name = "call-video-aux-" + streamId };
            _decode.Start();
        }

        /// <summary>绑定/切换渲染 Surface（切换会重建解码器）。</summary>
        public void AttachSurface(Surface s)
        {
            var old = _dec;
            _surface = s;
            _dec = null;
            if (old != null) { try { old.Release(); } catch { } }
        }

        /// <summary>喂入一条解密后的 LCV1 分片（来自主 receiver 的 OnAuxStream）。</summary>
        public void Feed(byte[] plain)
        {
            uint fid; int idx, total, off, len; bool key; int rot, stream;
            if (!CallVideoProtocol.Unpack(plain, plain.Length, out fid, out idx, out total, out key, out off, out len, out rot, out stream)) return;
            if (stream != _streamId) return;

            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            lock (_lock)
            {
                AuxFrame f;
                if (!_frames.TryGetValue(fid, out f))
                {
                    if (_frames.Count >= MaxPendingFrames)
                    {
                        uint oldest = 0; long oldestAt = long.MaxValue;
                        foreach (var kv in _frames)
                            if (kv.Value.FirstSeen < oldestAt) { oldestAt = kv.Value.FirstSeen; oldest = kv.Key; }
                        _frames.Remove(oldest);
                    }
                    f = new AuxFrame { Parts = new byte[total][], FirstSeen = now };
                    _frames[fid] = f;
                }
                if (idx >= f.Parts.Length) return;
                if (f.Parts[idx] == null)
                {
                    var p = new byte[len];
                    Array.Copy(plain, off, p, 0, len);
                    f.Parts[idx] = p;
                    f.Got++;
                }
                if (f.Got == f.Total)
                {
                    _frames.Remove(fid);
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
                    if (ok && pos > 0) _ready = frame;   // 只保留最新帧，低延迟优先
                }

                // 超时淘汰组不全的帧
                List<uint> dead = null;
                foreach (var kv in _frames)
                    if (now - kv.Value.FirstSeen > FrameTimeoutMs)
                        (dead ?? (dead = new List<uint>())).Add(kv.Key);
                if (dead != null) foreach (var id in dead) _frames.Remove(id);
            }
        }

        private void DecodeLoop()
        {
            while (_alive)
            {
                byte[] frame = null;
                lock (_lock) { if (_ready != null) { frame = _ready; _ready = null; } }
                if (frame == null) { Thread.Sleep(4); continue; }
                if (_surface == null) { Thread.Sleep(20); continue; }
                try
                {
                    if (_dec == null)
                    {
                        byte[] sps, pps;
                        if (!ExtractCsd(frame, out sps, out pps))
                        {
                            RequestKey();
                            continue;   // 等带 SPS/PPS 的关键帧
                        }
                        var fmt = MediaFormat.CreateVideoFormat(MediaFormat.MimetypeVideoAvc, _w, _h);
                        fmt.SetByteBuffer("csd-0", ByteBuffer.Wrap(sps));
                        fmt.SetByteBuffer("csd-1", ByteBuffer.Wrap(pps));
                        var dec = MediaCodec.CreateDecoderByType(MediaFormat.MimetypeVideoAvc);
                        dec.Configure(fmt, _surface, null, 0);
                        dec.Start();
                        _dec = dec;
                        Log.Info("AuxVideo", "辅助通道 " + _streamId + " 解码器启动 " + _w + "x" + _h);
                    }
                    int i = _dec.DequeueInputBuffer(2000);
                    if (i >= 0)
                    {
                        var ib = _dec.GetInputBuffer(i);
                        if (ib != null && frame.Length <= ib.Capacity())
                        {
                            ib.Clear();
                            ib.Put(frame);
                            _dec.QueueInputBuffer(i, 0, frame.Length, 0, 0);
                        }
                    }
                    int o;
                    while ((o = _dec.DequeueOutputBuffer(_info, 0)) >= 0)
                    {
                        try { _dec.ReleaseOutputBuffer(o, true); } catch { }
                    }
                    if (o == (int)MediaCodecInfoState.OutputFormatChanged)
                    {
                        try
                        {
                            var fmt = _dec.OutputFormat;
                            int w = fmt.GetInteger(MediaFormat.KeyWidth);
                            int h = fmt.GetInteger(MediaFormat.KeyHeight);
                            if (w > 0 && h > 0 && (w != _w || h != _h))
                            {
                                _w = w; _h = h;
                                try { OnFrameSizeChanged?.Invoke(); } catch { }
                            }
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("AuxVideo", "解码异常：" + ex.Message);
                    try { _dec?.Release(); } catch { }
                    _dec = null;
                    RequestKey();
                }
            }
        }

        private void RequestKey()
        {
            long t = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (t - _lastKeyReq < 1000) return;
            _lastKeyReq = t;
            try { OnNeedKeyFrame?.Invoke(); } catch { }
        }

        private static bool ExtractCsd(byte[] d, out byte[] sps, out byte[] pps)
        {
            sps = null; pps = null;
            var marks = new List<int>();
            for (int i = 0; i + 3 < d.Length; i++)
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) marks.Add(i);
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
            try { _decode?.Join(300); } catch { }
            try { _dec?.Stop(); } catch { }
            try { _dec?.Release(); } catch { }
            _dec = null;
            lock (_lock) { _frames.Clear(); _ready = null; }
        }

        private sealed class AuxFrame
        {
            public byte[][] Parts;
            public int Got;
            public long FirstSeen;
            public int Total { get { return Parts == null ? 0 : Parts.Length; } }
        }
    }
}
