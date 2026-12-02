using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using AhoChatA;

internal static class Program
{
    private static int _passed;
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
    private static void Test(string name, Action body)
    {
        body();
        _passed++;
        Console.WriteLine("PASS " + name);
    }
    private static string Beacon(string fields = "1280x720@30|90|camera", string ip = "192.0.2.10", int port = 7790)
        => "LANCAM|" + ip + "|" + port + "|Camera|" + fields;
    private static void Parse(IpCameraDiscoverer discovery, string value, string source = "192.0.2.10")
        => discovery.Parse(value, IPAddress.Parse(source));
    private static MemoryStream Response(string head, byte body = 0x67)
    {
        var bytes = Encoding.ASCII.GetBytes(head).Concat(new[] { body }).ToArray();
        return new MemoryStream(bytes);
    }

    private static int Main()
    {
        try
        {
            DiscoveryTests();
            SizeTests();
            HttpTests();
            StreamingTests();
            Mp4TimingTests();
            SourceContractTests();
            Console.WriteLine("All " + _passed + " media-sharing regression checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex);
            return 1;
        }
    }

    private static void DiscoveryTests()
    {
        Test("discovery publishes new devices and meaningful changes immediately", () =>
        {
            var d = new IpCameraDiscoverer();
            int events = 0;
            d.OnCamerasChanged += list => { events++; Check(list.Count == 1, "device missing from event"); };
            Parse(d, Beacon());
            Check(events == 1 && d.Snapshot()[0].Rotation == 90, "new device not published");
            Parse(d, Beacon());
            Check(events == 1, "heartbeat rebuilt the UI");
            Parse(d, Beacon("720x1280@20|0|screen"));
            var camera = d.Snapshot()[0];
            Check(events == 2 && camera.IsScreen && camera.Width == 720 && camera.Fps == 20, "metadata not published");
        });
        Test("legacy beacons and rotation normalization remain compatible", () =>
        {
            var d = new IpCameraDiscoverer();
            Parse(d, Beacon("1280x720@30"));
            Check(!d.Snapshot()[0].IsScreen && d.Snapshot()[0].Rotation == 0, "legacy beacon rejected");
            Parse(d, Beacon("1280x720@30|-90|camera"));
            Check(d.Snapshot()[0].Rotation == 270, "rotation not normalized");
        });
        Test("spoofed or malformed beacons do not enter discovery", () =>
        {
            string[] bad = {
                Beacon(ip: "192.0.2.11"), Beacon(port: 0), Beacon(port: 65536),
                Beacon("0x720@30"), Beacon("1280x-1@30"), Beacon("1280x720@0"),
                Beacon("1280x720@999"), Beacon("1280x720@30|45|camera"),
                Beacon("1280x720"), Beacon("1280x720@nope"),
                "LANCAM|not-an-ip|7790|Camera|1280x720@30", "noise", new string('x', 2049)
            };
            foreach (string input in bad)
            {
                var d = new IpCameraDiscoverer();
                Parse(d, input);
                Check(d.Snapshot().Count == 0, "accepted invalid beacon: " + input);
            }
            var self = new IpCameraDiscoverer();
            self.Parse(Beacon(ip: DeviceStatus.Ip), IPAddress.Parse(DeviceStatus.Ip));
            Check(self.Snapshot().Count == 0, "discovered self");
        });
        Test("STOP validates sender and removes immediately", () =>
        {
            var d = new IpCameraDiscoverer();
            int events = 0;
            d.OnCamerasChanged += _ => events++;
            Parse(d, Beacon());
            Parse(d, "LANCAM-STOP|192.0.2.10|7790|Camera", "192.0.2.11");
            Check(d.Snapshot().Count == 1 && events == 1, "spoofed STOP removed device");
            Parse(d, "LANCAM-STOP|192.0.2.10|7790|Camera");
            Check(d.Snapshot().Count == 0 && events == 2, "STOP not published");
        });
        Test("snapshots and subscribers cannot mutate discovery cache", () =>
        {
            var d = new IpCameraDiscoverer();
            int laterSubscriber = 0;
            d.OnCamerasChanged += list => { list[0].Name = "tampered"; throw new Exception("subscriber failure"); };
            d.OnCamerasChanged += list => { Check(list[0].Name == "Camera", "snapshot shared between handlers"); laterSubscriber++; };
            Parse(d, Beacon());
            var copy = d.Snapshot();
            copy[0].Width = 1;
            Check(d.Snapshot()[0].Width == 1280 && d.Snapshot()[0].Name == "Camera" && laterSubscriber == 1,
                "subscriber corrupted cache or aborted notification");
        });
        Test("expired devices are pruned and published without a new beacon", () =>
        {
            var d = new IpCameraDiscoverer();
            int events = 0;
            d.OnCamerasChanged += _ => events++;
            Parse(d, Beacon());
            var cache = (Dictionary<string, CameraInfo>)typeof(IpCameraDiscoverer)
                .GetField("_cams", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(d);
            cache.Values.First().LastSeen = DateTime.UtcNow.AddSeconds(-6);
            d.PruneAndNotify();
            d.PruneAndNotify();
            Check(d.Snapshot().Count == 0 && events == 2, "prune notification missing or repeated");
        });
        Test("concurrent parsing and snapshots preserve complete metadata", () =>
        {
            var d = new IpCameraDiscoverer();
            Parallel.For(0, 100, i =>
            {
                Parse(d, Beacon(port: 10000 + i));
                Check(d.Snapshot().All(x => x.Width == 1280 && x.Height == 720), "partial metadata exposed");
            });
            Check(d.Snapshot().Count == 100, "concurrent update lost");
            d.Stop();
            Check(d.Snapshot().Count == 0, "Stop did not clear cache");
        });
        Test("real UDP receive survives stop/start and ignores stale generations", () =>
        {
            var d = new IpCameraDiscoverer(0);
            using var received = new ManualResetEventSlim(false);
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            d.OnCamerasChanged += list => { if (list.Count == 1) received.Set(); };
            try
            {
                for (int round = 0; round < 3; round++)
                {
                    received.Reset();
                    d.Start();
                    Check(d.IsRunning, "not running");
                    var payload = Encoding.UTF8.GetBytes(Beacon(ip: "127.0.0.1"));
                    sender.Send(payload, payload.Length, new IPEndPoint(IPAddress.Loopback, d.ListeningPort));
                    Check(received.Wait(TimeSpan.FromSeconds(3)), "no UDP event after restart");
                    Check(d.Snapshot().Count == 1, "real UDP beacon lost");
                    d.Stop();
                    Check(!d.IsRunning && d.Snapshot().Count == 0, "stop left socket state");
                }
                d.Parse(Beacon(), IPAddress.Parse("192.0.2.10"), 1);
                Check(d.Snapshot().Count == 0, "old generation changed new state");
            }
            finally { d.Stop(); }
        });
    }

    private static void SizeTests()
    {
        Test("camera selects supported 16:9 quality presets", () =>
        {
            int[][] sizes = { new[] { 640, 480 }, new[] { 1280, 720 }, new[] { 1920, 1080 } };
            Check(VideoSizePolicy.SelectCameraSize(sizes, 1280, 720).SequenceEqual(new[] { 1280, 720 }), "wrong 720p");
            Check(VideoSizePolicy.SelectCameraSize(sizes, 1920, 1080).SequenceEqual(new[] { 1920, 1080 }), "wrong 1080p");
        });
        Test("camera without 16:9 uses a real supported size rather than inventing one", () =>
        {
            int[][] sizes = { new[] { 640, 480 }, new[] { 1440, 1080 }, null, new[] { 0, 0 } };
            var selected = VideoSizePolicy.SelectCameraSize(sizes, 1280, 720);
            Check(sizes.Any(x => x != null && x.SequenceEqual(selected)), "unsupported size selected");
            Check(VideoSizePolicy.SelectCameraSize(new[] { new[] { 720, 1280 } }, 1280, 720)
                .SequenceEqual(new[] { 720, 1280 }), "camera dimensions transposed");
        });
        Test("missing camera capabilities retain safe even fallback dimensions", () =>
        {
            Check(VideoSizePolicy.SelectCameraSize(null, 1281, 721).SequenceEqual(new[] { 1280, 720 }), "odd fallback");
        });
        Test("adaptive ladder remains bounded and monotonic across portrait, small and landscape sources", () =>
        {
            int[][] sources = { new[] { 1080, 2400 }, new[] { 1920, 1080 }, new[] { 240, 320 }, new[] { 640, 480 }, new[] { 320, 240 } };
            foreach (var source in sources)
            foreach (int cap in new[] { 0, 1, 100, 272, 360, 540, 720, 1080, 4000 })
            foreach (int bitrate in new[] { 0, 200000, 4000000, 8000000 })
            {
                var ladder = VideoSizePolicy.BuildLadder(source[0], source[1], bitrate, cap);
                Check(ladder.Length > 0, "empty ladder");
                int previousW = int.MaxValue, previousH = int.MaxValue, previousBr = int.MaxValue;
                int maxShort = cap <= 0 ? source.Min() : Math.Min(Math.Max(16, cap), source.Min());
                foreach (var rung in ladder)
                {
                    Check(rung[0] >= 16 && rung[1] >= 16 && rung[0] % 2 == 0 && rung[1] % 2 == 0, "invalid codec dimensions");
                    Check(rung[0] <= source[0] && rung[1] <= source[1] && Math.Min(rung[0], rung[1]) <= maxShort, "upscaled beyond source/user cap");
                    Check(rung[0] <= previousW && rung[1] <= previousH && rung[2] <= previousBr && rung[2] >= 200000, "non-monotonic ladder");
                    Check(Math.Abs((double)rung[0] / source[0] - (double)rung[1] / source[1]) <= 16.0 / source.Min(), "aspect ratio lost");
                    previousW = rung[0]; previousH = rung[1]; previousBr = rung[2];
                }
            }
        });
    }

    private static void HttpTests()
    {
        Test("native viewer uses gateway-compatible stream route", () => Check(CameraStreamHttp.StreamPath == "/cam/stream.h264", "wrong route"));
        Test("valid H264 response retains first body byte", () =>
        {
            using var stream = Response("HTTP/1.1 200 OK\r\ncOnTeNt-TyPe: VIDEO/H264; profile=baseline\r\nConnection: close\r\n\r\n");
            var result = CameraStreamHttp.ReadResponse(stream);
            Check(result.IsSuccess && result.StatusCode == 200 && result.MimeType == "video/h264" && stream.ReadByte() == 0x67, "body consumed or response rejected");
        });
        Test("HTML and authorization responses cannot masquerade as a video stream", () =>
        {
            foreach (string header in new[] {
                "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\n\r\n",
                "HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\n\r\n",
                "HTTP/1.1 403 Forbidden\r\nContent-Type: text/plain\r\n\r\n" })
            {
                using var stream = Response(header);
                var result = CameraStreamHttp.ReadResponse(stream);
                Check(!result.IsSuccess && result.RequiresAuthorization && stream.ReadByte() == 0x67, "auth page accepted as H264");
            }
        });
        Test("non-200, missing MIME, malformed and duplicate headers fail closed", () =>
        {
            foreach (string header in new[] {
                "HTTP/1.1 206 Partial\r\nContent-Type: video/h264\r\n\r\n",
                "HTTP/1.1 503 Unavailable\r\nContent-Type: text/plain\r\n\r\n",
                "HTTP/1.1 200 OK\r\n\r\n",
                "HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\n\r\n",
                "not-HTTP 200 OK\r\nContent-Type: video/h264\r\n\r\n",
                "HTTP/1.1 200 OK\r\ninvalid-line\r\n\r\n",
                "HTTP/1.1 200 OK\r\nContent-Type: video/h264\r\nContent-Type: text/html\r\n\r\n" })
            {
                using var stream = Response(header);
                Check(!CameraStreamHttp.ReadResponse(stream).IsSuccess, "bad response accepted: " + header);
            }
        });
        Test("incomplete and oversized HTTP headers are bounded", () =>
        {
            using var truncated = new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n"));
            Check(!CameraStreamHttp.ReadResponse(truncated).IsSuccess, "truncated headers accepted");
            using var huge = new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX: " + new string('a', 9000)));
            Check(!CameraStreamHttp.ReadResponse(huge).IsSuccess && huge.Position <= CameraStreamHttp.MaxHeaderBytes, "header limit ineffective");
            Check(!CameraStreamHttp.ReadResponse(null).IsSuccess, "null stream accepted");
        });
    }

    private sealed class PartialTimeoutStream : MemoryStream
    {
        public int Writes;
        public override void Write(byte[] buffer, int offset, int count)
        {
            Interlocked.Increment(ref Writes);
            base.Write(buffer, offset, Math.Max(1, count / 2));
            throw new IOException("partial send timed out", new SocketException((int)SocketError.TimedOut));
        }
    }

    private static void StreamingTests()
    {
        Test("MSE waits for a real keyframe at startup and after a forced segment boundary", () =>
        {
            var samples = new List<byte[]>();
            byte[] key = { 0, 0, 0, 2, 0x65, 1 }, delta = { 0, 0, 0, 2, 0x41, 2 };
            for (int boundary = 0; boundary < 3; boundary++)
            {
                Check(!Mp4Muxer.TryAddSample(samples, delta, false) && samples.Count == 0, "delta opened a new fragment");
                Check(!Mp4Muxer.TryAddSample(samples, null, true), "empty keyframe accepted");
                Check(Mp4Muxer.TryAddSample(samples, key, true), "keyframe rejected");
                Check(Mp4Muxer.TryAddSample(samples, delta, false) && samples.Count == 2, "dependent sample rejected");
                byte[] segment = Mp4Muxer.BuildSegment(samples, 3000, boundary * 6000, (uint)(boundary + 1));
                Check(segment.Length > key.Length + delta.Length && ReferenceEquals(samples[0], key), "fragment missing keyframe payload");
                samples.Clear();
            }
        });
        Test("sender queue drops congestion until the newest keyframe without blocking the producer", () =>
        {
            using var client = new TcpClient();
            using var stream = new MemoryStream();
            var viewer = new StreamViewer(client, stream, 2, 65536, "test");
            int congestion = 0;
            viewer.OnCongestion = _ => congestion++;
            viewer.AwaitKey = true;
            viewer.Enqueue(new byte[] { 1 }, false);
            viewer.Enqueue(new byte[] { 2 }, true);
            viewer.Enqueue(new byte[] { 3 }, false);
            viewer.Enqueue(new byte[] { 4 }, false);
            viewer.Enqueue(new byte[] { 5 }, false);
            Check(viewer.QueueDepth == 0 && congestion == 1, "backlog retained or congestion not reported");
            viewer.Enqueue(new byte[] { 6 }, true);
            Check(viewer.QueueDepth == 1, "recovery keyframe lost");
            viewer.Start();
            Check(SpinWait.SpinUntil(() => viewer.SentFrames == 1, 3000), "sender did not recover");
            viewer.Close();
            Check(stream.ToArray().SequenceEqual(new byte[] { 6 }), "dependent frames leaked after queue reset");
        });
        Test("partial TCP write timeout closes the stream instead of corrupting the next frame", () =>
        {
            using var client = new TcpClient();
            using var stream = new PartialTimeoutStream();
            var viewer = new StreamViewer(client, stream, 3, 65536, "timeout");
            int congestion = 0;
            viewer.OnCongestion = _ => Interlocked.Increment(ref congestion);
            viewer.Enqueue(new byte[] { 0, 0, 0, 4, 1, 2, 3, 4 }, true);
            viewer.Enqueue(new byte[] { 0, 0, 0, 4, 5, 6, 7, 8 }, true);
            viewer.Start();
            viewer.WaitClosed(3000);
            Check(viewer.IsClosed && stream.Writes == 1 && stream.ToArray().Length == 4,
                "sender appended data after a partial write");
            Check(congestion == 1 && viewer.QueueDepth == 0, "failed sender retained frames or missed congestion");
        });
    }

    private static uint ReadU32(byte[] bytes, int offset)
    {
        Check(offset >= 0 && offset <= bytes.Length - 4, "truncated MP4 integer");
        return ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16)
            | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
    }

    private static int FindBox(byte[] bytes, int start, int length, string type)
    {
        int end = checked(start + length);
        Check(start >= 0 && end <= bytes.Length, "MP4 parent exceeds payload");
        for (int offset = start; offset < end;)
        {
            Check(end - offset >= 8, "truncated MP4 box header");
            uint size = ReadU32(bytes, offset);
            Check(size >= 8 && size <= end - offset, "invalid MP4 box length");
            if (Encoding.ASCII.GetString(bytes, offset + 4, 4) == type) return offset;
            offset += checked((int)size);
        }
        throw new Exception("missing MP4 box: " + type);
    }

    private sealed class Mp4Timing
    {
        public ulong DecodeTime;
        public uint[] Durations;
        public uint SequenceNumber;
        public ulong End => DecodeTime + Durations.Aggregate(0UL, (sum, duration) => sum + duration);
    }

    private static Mp4Timing ReadTiming(byte[] segment)
    {
        Check(segment != null, "segment was not built");
        int moof = FindBox(segment, 0, segment.Length, "moof");
        int mdat = FindBox(segment, 0, segment.Length, "mdat");
        int moofLength = checked((int)ReadU32(segment, moof));
        Check(moof == 0 && mdat == moofLength && mdat + ReadU32(segment, mdat) == segment.Length,
            "fragment boxes or payload length are inconsistent");
        int mfhd = FindBox(segment, moof + 8, moofLength - 8, "mfhd");
        int traf = FindBox(segment, moof + 8, moofLength - 8, "traf");
        int trafLength = checked((int)ReadU32(segment, traf));
        int tfdt = FindBox(segment, traf + 8, trafLength - 8, "tfdt");
        int trun = FindBox(segment, traf + 8, trafLength - 8, "trun");
        Check(ReadU32(segment, tfdt) == 20 && ReadU32(segment, tfdt + 8) == 0x01000000,
            "tfdt must carry a 64-bit base decode time");
        Check(ReadU32(segment, trun + 8) == 0x00000701, "trun lacks explicit duration/size/flags/data offset");
        int count = checked((int)ReadU32(segment, trun + 12));
        Check(count > 0 && ReadU32(segment, trun) == 20 + count * 12, "trun sample count/length mismatch");
        Check(ReadU32(segment, trun + 16) == mdat + 8 - moof, "trun data offset misses mdat payload");
        var durations = new uint[count];
        ulong payloadBytes = 0;
        for (int i = 0; i < count; i++)
        {
            int sample = trun + 20 + i * 12;
            durations[i] = ReadU32(segment, sample);
            Check(durations[i] > 0, "non-positive sample duration");
            payloadBytes += ReadU32(segment, sample + 4);
            Check(ReadU32(segment, sample + 8) == (i == 0 ? 0x02000000u : 0x01010000u),
                "fragment does not begin with a sync sample");
        }
        Check(payloadBytes == ReadU32(segment, mdat) - 8, "sample sizes do not cover mdat");
        return new Mp4Timing
        {
            DecodeTime = ((ulong)ReadU32(segment, tfdt + 12) << 32) | ReadU32(segment, tfdt + 16),
            Durations = durations,
            SequenceNumber = ReadU32(segment, mfhd + 12)
        };
    }

    private static void Throws<T>(Action body) where T : Exception
    {
        try { body(); }
        catch (T) { return; }
        throw new Exception("expected " + typeof(T).Name);
    }

    private static void Mp4TimingTests()
    {
        byte[] key = { 0, 0, 0, 2, 0x65, 1 }, delta = { 0, 0, 0, 2, 0x41, 2 };
        Test("muxer writes per-sample durations and retains its constant-duration overload", () =>
        {
            var samples = new[] { key, delta, delta };
            uint[] durations = { 2970, 537030, 3000 };
            byte[] segment = Mp4Muxer.BuildSegment(samples, durations, 1L << 34, 17);
            var timing = ReadTiming(segment);
            Check(timing.DecodeTime == 1UL << 34 && timing.Durations.SequenceEqual(durations) && timing.SequenceNumber == 17,
                "explicit durations, 64-bit tfdt or sequence number lost");
            Check(segment.TakeLast(18).SequenceEqual(samples.SelectMany(x => x)), "sample payload changed");
            Check(ReadTiming(Mp4Muxer.BuildSegment(samples, 4500, 9000, 18)).Durations.All(x => x == 4500), "legacy duration changed");
            Check(ReadTiming(Mp4Muxer.BuildSegment(samples, 0, 0, 19)).Durations.All(x => x == 3000), "legacy fallback changed");
        });
        Test("muxer rejects invalid duration tables without changing caller samples", () =>
        {
            var samples = new List<byte[]> { key, delta };
            Throws<ArgumentException>(() => Mp4Muxer.BuildSegment(samples, new uint[] { 3000 }, 0, 1));
            Throws<ArgumentOutOfRangeException>(() => Mp4Muxer.BuildSegment(samples, new uint[] { 3000, 0 }, 0, 1));
            Throws<ArgumentNullException>(() => Mp4Muxer.BuildSegment(samples, (IList<uint>)null, 0, 1));
            Check(samples.Count == 2 && ReferenceEquals(samples[0], key), "muxer consumed caller samples on failure");
            Check(Mp4Muxer.BuildSegment(Array.Empty<byte[]>(), 3000, 0, 1) == null, "legacy empty segment changed");
        });
        Test("PTS buffer waits for a keyframe and only accepted samples establish its origin", () =>
        {
            var buffer = new Mp4SampleBuffer();
            Check(!buffer.TryAddSample(delta, false, 0, 3000), "startup P frame accepted");
            Check(!buffer.TryAddSample(null, true, 1, 3000) && !buffer.TryAddSample(Array.Empty<byte>(), true, 2, 3000), "empty key accepted");
            Check(buffer.Count == 0 && buffer.TryAddSample(key, true, 12000000, 3000), "keyframe did not open fragment");
            Check(!buffer.TryAddSample(null, false, long.MaxValue, 3000), "empty dependent sample accepted");
            Check(buffer.TryAddSample(delta, false, 12033000, 3000), "valid dependent sample rejected");
            var timing = ReadTiming(buffer.BuildSegment(3000, 12066000, 1));
            Check(timing.DecodeTime == 0 && timing.Durations.SequenceEqual(new uint[] { 2970, 2970 }), "rejected sample changed origin or timing");
            Check(buffer.Count == 0, "successful build did not clear samples");
        });
        Test("VFR PTS preserves a six-second pause and uses the next keyframe for final duration", () =>
        {
            var buffer = new Mp4SampleBuffer();
            Check(buffer.TryAddSample(key, true, 0, 3000), "missing initial keyframe");
            Check(buffer.TryAddSample(delta, false, 33000, 3000) && buffer.TryAddSample(delta, false, 6000000, 3000), "VFR samples rejected");
            var timing = ReadTiming(buffer.BuildSegment(3000, 6033000, 1));
            Check(timing.DecodeTime == 0 && timing.Durations.SequenceEqual(new uint[] { 2970, 537030, 2970 }), "VFR silence was compressed to frame count");
            Check(timing.End == 542970 && buffer.Count == 0, "VFR segment end incorrect");
            Check(buffer.TryAddSample(key, true, 6033000, 3000), "next keyframe rejected");
            var next = ReadTiming(buffer.BuildSegment(3000, 6066000, 2));
            Check(next.DecodeTime == timing.End && next.Durations.SequenceEqual(new uint[] { 2970 }), "keyframe boundary discontinuity");
        });
        Test("natural PTS boundaries remain continuous without accumulating tick rounding", () =>
        {
            var buffer = new Mp4SampleBuffer();
            long origin = 9876543;
            long[] offsets = { 0, 33333, 66667, 100001, 133333, 166667, 200000 };
            ulong previousEnd = 0;
            for (int i = 0; i < offsets.Length - 1; i += 2)
            {
                Check(buffer.TryAddSample(key, true, origin + offsets[i], 3000)
                    && buffer.TryAddSample(delta, false, origin + offsets[i + 1], 3000), "sample rejected");
                var timing = ReadTiming(buffer.BuildSegment(3000, origin + offsets[i + 2], (uint)(i / 2 + 1)));
                ulong middle = (ulong)(offsets[i + 1] * Mp4Muxer.Timescale / 1000000);
                ulong expectedEnd = (ulong)(offsets[i + 2] * Mp4Muxer.Timescale / 1000000);
                Check(timing.DecodeTime == previousEnd && timing.End == expectedEnd, "fragment gap or rounding drift");
                Check(timing.Durations[0] == middle - previousEnd && timing.Durations[1] == expectedEnd - middle, "rounded PTS deltas incorrect");
                Check(timing.SequenceNumber == (uint)(i / 2 + 1) && buffer.Count == 0, "fragment not flushed");
                previousEnd = timing.End;
            }
        });
        Test("forced boundaries wait for a real keyframe and preserve time across discarded P frames", () =>
        {
            var buffer = new Mp4SampleBuffer();
            buffer.TryAddSample(key, true, 1000000, 3000);
            buffer.TryAddSample(delta, false, 1033000, 3000);
            var first = ReadTiming(buffer.BuildSegment(3000, null, 1));
            Check(first.Durations.SequenceEqual(new uint[] { 2970, 3000 }) && first.End == 5970, "forced tail did not use nominal duration");
            foreach (long pts in new long[] { 1066000, 2000000, 6000000 })
                Check(!buffer.TryAddSample(delta, false, pts, 3000) && buffer.Count == 0, "P frame opened a forced fragment");
            Check(buffer.BuildSegment(3000, long.MaxValue, 99) == null, "empty build emitted a fragment");
            Check(buffer.TryAddSample(key, true, 7000000, 3000), "recovery keyframe rejected");
            var recovered = ReadTiming(buffer.BuildSegment(3000, 7033000, 2));
            Check(recovered.DecodeTime == 540000 && recovered.DecodeTime > first.End, "dropped P frames compressed the real six-second interval");
            Check(recovered.Durations.SequenceEqual(new uint[] { 2970 }), "recovery tail duration incorrect");
        });
        Test("nominal forced tails keep future tfdt from overlapping emitted samples", () =>
        {
            var buffer = new Mp4SampleBuffer();
            buffer.TryAddSample(key, true, 0, 3000);
            buffer.TryAddSample(delta, false, 33000, 3000);
            var first = ReadTiming(buffer.BuildSegment(3000, null, 1));
            buffer.TryAddSample(key, true, 34000, 3000);
            buffer.TryAddSample(delta, false, 35000, 3000);
            var second = ReadTiming(buffer.BuildSegment(3000, 36000, 2));
            Check(second.DecodeTime == first.End && second.Durations.SequenceEqual(new uint[] { 3000, 3000 }), "fallback allowed overlapping decode times");
            buffer.TryAddSample(key, true, 36000, 3000);
            var third = ReadTiming(buffer.BuildSegment(3000, null, 3));
            Check(third.DecodeTime == second.End, "boundary keyframe moved tfdt backwards");
        });
        Test("duplicate and backwards timestamps use positive monotonic durations across fragments", () =>
        {
            var buffer = new Mp4SampleBuffer();
            buffer.TryAddSample(key, true, 80000000, 3000);
            foreach (long pts in new long[] { 80000000, 79000000, 80100000 }) buffer.TryAddSample(delta, false, pts, 3000);
            var first = ReadTiming(buffer.BuildSegment(3000, 80100000, 1));
            Check(first.DecodeTime == 0 && first.Durations.SequenceEqual(new uint[] { 3000, 3000, 3000, 3000 }), "repeated/backwards PTS produced an unsafe duration");
            buffer.TryAddSample(key, true, 80100000, 3000);
            var second = ReadTiming(buffer.BuildSegment(3000, 80090000, 2));
            Check(second.DecodeTime == first.End && second.Durations.SequenceEqual(new uint[] { 3000 }), "regressing boundary PTS rewound tfdt");
            buffer.TryAddSample(key, true, 80200000, 3000);
            var recovered = ReadTiming(buffer.BuildSegment(3000, null, 3));
            Check(recovered.DecodeTime == 18000 && recovered.DecodeTime >= second.End, "valid PTS did not recover the original timeline");
        });
        Test("invalid nominal durations retain a positive safe fallback", () =>
        {
            var buffer = new Mp4SampleBuffer();
            buffer.TryAddSample(key, true, 500, 0);
            buffer.TryAddSample(delta, false, 500, 0);
            buffer.TryAddSample(delta, false, 400, -1);
            var first = ReadTiming(buffer.BuildSegment(0, null, 1));
            Check(first.Durations.SequenceEqual(new uint[] { 3000, 3000, 3000 }), "invalid nominal duration leaked into trun");
            buffer.TryAddSample(key, true, 400, -1);
            var next = ReadTiming(buffer.BuildSegment(-1, null, 2));
            Check(next.DecodeTime == first.End && next.Durations[0] == 3000, "invalid nominal duration rewound the next fragment");
        });
        Test("Reset discards pending payload and clears both the PTS origin and emitted-time floor", () =>
        {
            var buffer = new Mp4SampleBuffer();
            buffer.TryAddSample(key, true, 20000000, 3000);
            buffer.TryAddSample(delta, false, 20033000, 3000);
            Check(ReadTiming(buffer.BuildSegment(3000, 20100000, 1)).End == 9000, "setup timeline wrong");
            buffer.TryAddSample(key, true, 21000000, 3000);
            buffer.Reset();
            Check(buffer.Count == 0 && buffer.BuildSegment(3000, 22000000, 9) == null, "Reset retained buffered payload");
            Check(!buffer.TryAddSample(delta, false, 99999999, 3000), "Reset forgot keyframe gate");
            buffer.TryAddSample(key, true, 1234, 3000);
            buffer.TryAddSample(delta, false, 34234, 3000);
            var reset = ReadTiming(buffer.BuildSegment(3000, 67234, 1));
            Check(reset.DecodeTime == 0 && reset.Durations.SequenceEqual(new uint[] { 2970, 2970 }), "Reset retained old epoch timing");
            buffer.Reset();
            buffer.TryAddSample(key, true, long.MinValue, 3000);
            Check(ReadTiming(buffer.BuildSegment(3000, null, 1)).DecodeTime == 0, "negative new epoch did not rebase to zero");
        });
        Test("failed segment construction keeps pending samples and timeline available for retry", () =>
        {
            var buffer = new Mp4SampleBuffer();
            buffer.TryAddSample(key, true, 10000000, 3000);
            buffer.TryAddSample(delta, false, 10033000, 3000);
            // trun durations are uint ticks: an unrepresentable boundary must fail before consuming state.
            Throws<OverflowException>(() => buffer.BuildSegment(3000, 100000000000, 1));
            Check(buffer.Count == 2, "failed build consumed samples");
            byte[] segment = buffer.BuildSegment(3000, 10066000, 1);
            var retried = ReadTiming(segment);
            Check(retried.DecodeTime == 0 && retried.Durations.SequenceEqual(new uint[] { 2970, 2970 }), "failure changed pending timestamps");
            Check(segment.TakeLast(12).SequenceEqual(key.Concat(delta)) && buffer.Count == 0, "retry lost payload or did not clear samples");
            buffer.TryAddSample(key, true, 10066000, 3000);
            Check(ReadTiming(buffer.BuildSegment(3000, null, 2)).DecodeTime == retried.End, "failed build advanced the committed timeline");
        });
        Test("PTS conversion rebases large and negative microsecond epochs before scaling", () =>
        {
            foreach (long origin in new long[] { long.MaxValue - 66000, long.MinValue, -33000 })
            {
                var buffer = new Mp4SampleBuffer();
                buffer.TryAddSample(key, true, origin, 3000);
                buffer.TryAddSample(delta, false, origin + 33000, 3000);
                var timing = ReadTiming(buffer.BuildSegment(3000, origin + 66000, 1));
                Check(timing.DecodeTime == 0 && timing.Durations.SequenceEqual(new uint[] { 2970, 2970 }), "absolute PTS overflowed or changed relative duration");
            }
        });
    }

    private static void SourceContractTests()
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        Test("Android manifest declares optional camera and typed private services", () =>
        {
            var xml = XDocument.Load(Path.Combine(root, "Properties/AndroidManifest.xml"));
            XNamespace android = "http://schemas.android.com/apk/res/android";
            foreach (string name in new[] { "com.ztwl.CameraShareService", "com.ztwl.ScreenCastService" })
            {
                var service = xml.Descendants("service").Single(x => (string)x.Attribute(android + "name") == name);
                Check((string)service.Attribute(android + "exported") == "false", "service exported");
                Check((string)service.Attribute(android + "foregroundServiceType") == (name.Contains("Camera") ? "camera" : "mediaProjection"), "wrong service type");
            }
            Check(xml.Descendants("uses-feature").Any(x => (string)x.Attribute(android + "name") == "android.hardware.camera"
                && (string)x.Attribute(android + "required") == "false"), "camera hardware made mandatory");
        });
        Test("screen lifecycle source guards prevent old Handler reuse and projection recreation", () =>
        {
            string source = File.ReadAllText(Path.Combine(root, "IpCameraServer.cs"));
            int stop = source.IndexOf("public void Stop()", StringComparison.Ordinal);
            int projection = source.IndexOf("private bool CreateProjection", StringComparison.Ordinal);
            Check(source.Substring(stop, projection - stop).Contains("_camHandler = null;"), "dead Handler retained");
            int rebuild = source.IndexOf("private bool RebuildPipeline", StringComparison.Ordinal);
            int info = source.IndexOf("private string BuildInfoJson", rebuild, StringComparison.Ordinal);
            string pipeline = source.Substring(rebuild, info < 0 ? source.Length - rebuild : info - rebuild);
            Check(!pipeline.Contains("CreateVirtualDisplay()"), "one-use projection recreated during quality/rotation change");
            Check(!source.Contains(".LockCanvas("), "synthetic drawing still uses capture-owned encoder Surface");
            Check(source.Contains("ReferenceEquals(_mpCb, callback)") && source.Contains("IsCurrentSession(sessionId)"), "stale callbacks not guarded");
        });
        Test("classic Android project compiles production helpers", () =>
        {
            string project = File.ReadAllText(Path.Combine(root, "AhoChatA.csproj"));
            Check(project.Contains("Include=\"VideoSizePolicy.cs\"") && project.Contains("Include=\"CameraStreamHttp.cs\""), "new source omitted from Android build");
        });
    }
}
