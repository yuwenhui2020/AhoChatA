using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace AhoChatA
{
    /// <summary>局域网共享画面的快照，LastSeen 使用 UTC。</summary>
    public sealed class CameraInfo
    {
        public string Ip;
        public int Port;
        public string Name;
        public int Width;
        public int Height;
        public int Fps;
        public int Rotation;
        public bool IsScreen;
        public DateTime LastSeen;
        public bool IsSelf => Ip == DeviceStatus.Ip;
        public int AgeSec => Math.Max(0, (int)(DateTime.UtcNow - LastSeen).TotalSeconds);
        public string Resolution => Width + "x" + Height;

        internal CameraInfo Copy() => (CameraInfo)MemberwiseClone();
    }

    /// <summary>监听 LANCAM 信标。新增、元数据改变、停止和过期均通知 UI；不做跨网发现。</summary>
    public sealed class IpCameraDiscoverer
    {
        private readonly object _lock = new object();
        private UdpClient _sock;
        private Thread _thread;
        private bool _running;
        private int _generation;
        private readonly Dictionary<string, CameraInfo> _cams = new Dictionary<string, CameraInfo>();

        public event Action<List<CameraInfo>> OnCamerasChanged;
        private readonly int _listenPort;
        public IpCameraDiscoverer() : this(IpCameraServer.BeaconPort) { }
        internal IpCameraDiscoverer(int listenPort) { _listenPort = listenPort; }
        internal int ListeningPort { get { lock (_lock) return ((IPEndPoint)_sock.Client.LocalEndPoint).Port; } }
        public bool IsRunning { get { lock (_lock) return _running; } }

        public void Start()
        {
            lock (_lock)
            {
                if (_running) return;
                UdpClient socket = null;
                try
                {
                    // 必须在 Bind 前设置复用；接收循环持有自己的 socket，避免 Stop/Start 后
                    // 旧线程继续读取新 socket，或者把旧一轮信标写进新一轮列表。
                    socket = new UdpClient(AddressFamily.InterNetwork);
                    socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    socket.Client.Bind(new IPEndPoint(IPAddress.Any, _listenPort));
                    socket.Client.ReceiveTimeout = 500;
                    _sock = socket;
                    _running = true;
                    int generation = ++_generation;
                    var receiver = socket;
                    _thread = new Thread(() => Loop(receiver, generation)) { IsBackground = true, Name = "lancam-discovery" };
                    _thread.Start();
                }
                catch (Exception ex)
                {
                    _running = false;
                    _sock = null;
                    try { socket?.Close(); } catch { }
                    throw new Exception(L10n.T("嗅探启动失败：") + ex.Message);
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                _running = false;
                ++_generation;
                // 关闭 socket 自然唤醒 Receive，不使用可能导致 Mono 进程崩溃的 Interrupt。
                try { _sock?.Close(); } catch { }
                _sock = null;
                _thread = null;
                _cams.Clear();
            }
            NotifyChanged();
        }

        private bool IsCurrent(int generation)
        {
            lock (_lock) return _running && generation == _generation;
        }

        private void Loop(UdpClient socket, int generation)
        {
            var ep = new IPEndPoint(IPAddress.Any, _listenPort);
            try
            {
                while (IsCurrent(generation))
                {
                    try
                    {
                        byte[] data = socket.Receive(ref ep);
                        if (data != null && data.Length > 0 && data.Length <= 2048)
                            Parse(Encoding.UTF8.GetString(data), ep.Address, generation);
                    }
                    catch (SocketException) { if (!IsCurrent(generation)) break; }
                    catch (ObjectDisposedException) { break; }
                    PruneAndNotify(generation);
                }
            }
            catch (ThreadInterruptedException) { }
            catch (ObjectDisposedException) { }
            finally { try { socket.Close(); } catch { } }
        }

        // generation=0 also permits dependency-free protocol tests without binding a UDP port.
        internal void Parse(string msg, IPAddress sourceIp, int generation = 0)
        {
            if (string.IsNullOrEmpty(msg) || msg.Length > 2048 || sourceIp == null) return;
            var p = msg.Split('|');
            if (p.Length < 4 || (p[0] != "LANCAM" && p[0] != "LANCAM-STOP")) return;
            IPAddress advertisedIp;
            int port;
            if (!IPAddress.TryParse(p[1], out advertisedIp)
                || advertisedIp.AddressFamily != AddressFamily.InterNetwork
                || !advertisedIp.Equals(sourceIp)
                || advertisedIp.ToString() == DeviceStatus.Ip
                || !int.TryParse(p[2], out port) || port < 1 || port > 65535)
                return;

            string key = advertisedIp + ":" + port;
            if (p[0] == "LANCAM-STOP")
            {
                bool removed;
                lock (_lock)
                {
                    if (generation != 0 && (!_running || generation != _generation)) return;
                    removed = _cams.Remove(key);
                }
                if (removed) NotifyChanged();
                return;
            }
            if (p.Length < 5 || p[3].Length > 256) return;
            var rh = p[4].Split('@');
            var wh = rh[0].Split('x');
            int w, h, fps;
            if (rh.Length != 2 || wh.Length != 2
                || !int.TryParse(wh[0], out w) || w < 1 || w > 16384
                || !int.TryParse(wh[1], out h) || h < 1 || h > 16384
                || !int.TryParse(rh[1], out fps) || fps < 1 || fps > 240) return;
            int rot = 0;
            if (p.Length > 5 && !int.TryParse(p[5], out rot)) return;
            rot = ((rot % 360) + 360) % 360;
            if (rot % 90 != 0) return;
            // 五/六字段旧版信标默认为摄像头；保留新版本追加字段的兼容性。
            bool screen = p.Length > 6 && p[6] == "screen";
            bool changed;
            lock (_lock)
            {
                if (generation != 0 && (!_running || generation != _generation)) return;
                CameraInfo old;
                changed = !_cams.TryGetValue(key, out old) || old.Name != p[3]
                    || old.Width != w || old.Height != h || old.Fps != fps
                    || old.Rotation != rot || old.IsScreen != screen;
                _cams[key] = new CameraInfo
                {
                    Ip = advertisedIp.ToString(), Port = port, Name = p[3], Width = w, Height = h,
                    Fps = fps, Rotation = rot, IsScreen = screen, LastSeen = DateTime.UtcNow
                };
            }
            // 相同心跳只续期，不每秒重建列表；新增/改分辨率则立即刷新，不再等另一台过期。
            if (changed) NotifyChanged();
        }

        internal void PruneAndNotify(int generation = 0)
        {
            bool changed = false;
            lock (_lock)
            {
                if (generation != 0 && (!_running || generation != _generation)) return;
                foreach (var key in new List<string>(_cams.Keys))
                    if (_cams[key].AgeSec > 4) { _cams.Remove(key); changed = true; }
            }
            if (changed) NotifyChanged();
        }

        private void NotifyChanged()
        {
            var handlers = OnCamerasChanged;
            if (handlers == null) return;
            // 订阅者不能修改发现缓存，也不能用异常中止后台接收循环。
            foreach (Action<List<CameraInfo>> handler in handlers.GetInvocationList())
            {
                try { handler(Snapshot()); } catch { }
            }
        }

        public List<CameraInfo> Snapshot()
        {
            lock (_lock)
            {
                var list = new List<CameraInfo>();
                foreach (var camera in _cams.Values)
                    if (camera.AgeSec <= 4) list.Add(camera.Copy());
                list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                return list;
            }
        }
    }
}
