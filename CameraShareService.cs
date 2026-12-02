using System;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Util;
using AndroidX.Core.App;

namespace AhoChatA
{
    /// <summary>
    /// 摄像头共享的前台服务壳（与屏幕共享的 ScreenCastService 同思路；屏幕共享需要 mediaProjection
    /// 类型，摄像头用的是 camera 类型）。
    ///
    /// 作用：
    ///  1) 摄像头共享原本只跑在 App 进程内的后台线程，没有任何前台组件 —— 一旦退出「IP 摄像头」
    ///     界面、进程被系统回收（或 Android 10+ 在后台收回相机），共享就中断。这里把它提升为
    ///     前台服务，退出界面后依然常驻、并能从通知栏一键停止。
    ///  2) 仅持有 Partial WakeLock 保 CPU（不点亮屏幕），锁屏后编码/推流继续。
    ///  3) 通知栏提供"停止共享"，对应用户想结束共享的场景。
    ///
    /// 真正的编码 / HTTP / 信标仍由 IpCameraServer 负责，这里只是宿主。
    /// </summary>
    [Service(Exported = false, Name = "com.ztwl.CameraShareService")]
    public class CameraShareService : Service
    {
        public const string ActionStart = "com.Ahochat.android.CAMERASHARE_START";
        public const string ActionStop = "com.Ahochat.android.CAMERASHARE_STOP";
        public const string ExtraRequestId = "request_id";
        public const string ExtraFront = "front";
        public const string ExtraWidth = "width";
        public const string ExtraHeight = "height";
        public const string ExtraFps = "fps";
        public const string ExtraBitrate = "bitrate";
        public const string ExtraRestart = "restart";

        /// <summary>FGS 成功后才启动采集；UI 按 requestId 接收所属请求的异步结果。</summary>
        public static event Action<long, bool, string> StartResult;

        private static long _nextRequestId;
        private static readonly object _operationLock = new object();
        private static CameraShareService _captureOwner;
        private int _captureSessionId;
        private int _startPending;
        private int _stopRequested;
        private int _stopQueued;

        internal static void CaptureStopped(int sessionId)
        {
            // Server.Stop 可能仍持有服务启动所需的锁，不能在回调线程同步等待 operationLock。
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_operationLock)
                {
                    var owner = _captureOwner;
                    if (owner == null || owner._captureSessionId != sessionId) return;
                    Interlocked.Exchange(ref owner._stopRequested, 1);
                    new Handler(Looper.MainLooper).Post(() =>
                    {
                        if (!ReferenceEquals(_captureOwner, owner)
                            || owner._captureSessionId != sessionId) return;
                        owner.ReleaseWakeLock();
                        try { owner.StopSelf(); } catch { }
                    });
                }
            });
        }

        public static long CreateRequestId() => Interlocked.Increment(ref _nextRequestId);

        private const string ChannelId = "Mchat_camera";
        private const string ChannelName = "摄像头共享";
        private const int NotificationId = 2012;

        private PowerManager.WakeLock _wl;

        public override IBinder OnBind(Intent intent) => null;

        public override void OnCreate()
        {
            base.OnCreate();
            EnsureChannel();
        }

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            if (intent == null || intent.Action == ActionStop)
            {
                Interlocked.Exchange(ref _stopRequested, 1);
                StopCaptureAsync();
                ReleaseWakeLock();
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }

            long requestId = GetRequestId(intent);
            // Android 要求及时进入前台；相机只能在这一步成功后由服务工作线程打开。
            if (!StartForegroundCompat())
            {
                Interlocked.Exchange(ref _stopRequested, 1);
                StopCaptureAsync();
                Report(requestId, false, L10n.T("前台摄像头服务启动失败，请检查系统权限"));
                ReleaseWakeLock();
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            if (Volatile.Read(ref _stopRequested) != 0)
            {
                Report(requestId, false, L10n.T("摄像头共享正在停止，请稍后重试"));
                ReleaseWakeLock();
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            if (Interlocked.CompareExchange(ref _startPending, 1, 0) != 0)
            {
                Report(requestId, false, L10n.T("摄像头共享正在启动，请稍后重试"));
                return StartCommandResult.NotSticky;
            }

            try
            {
                bool front = intent.GetBooleanExtra(ExtraFront, false);
                bool restart = intent.GetBooleanExtra(ExtraRestart, false);
                int w = intent.GetIntExtra(ExtraWidth, 1280);
                int h = intent.GetIntExtra(ExtraHeight, 720);
                var settings = ScreenShareSettings.Instance(this);
                int fps = intent.GetIntExtra(ExtraFps, settings.MaxFps);
                int bitrate = intent.GetIntExtra(ExtraBitrate, 4_000_000);
                settings.LogEffective("CameraShareService.OnStartCommand");
                AcquireWakeLock();
                var ctx = ApplicationContext ?? this;
                new Thread(() => StartCapture(ctx, requestId, restart, front, w, h, fps, bitrate))
                { IsBackground = true, Name = "camera-start" }.Start();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _stopRequested, 1);
                Interlocked.Exchange(ref _startPending, 0);
                StopCaptureAsync();
                Report(requestId, false, ex.Message);
                ReleaseWakeLock();
                StopSelf(startId);
            }
            return StartCommandResult.NotSticky;
        }

        private static long GetRequestId(Intent intent)
        {
            try { return intent?.GetLongExtra(ExtraRequestId, 0) ?? 0; } catch { return 0; }
        }

        private void StartCapture(Context ctx, long requestId, bool restart,
            bool front, int w, int h, int fps, int bitrate)
        {
            bool ok = false;
            string msg = null;
            int sessionId = 0;
            lock (_operationLock)
            {
                var srv = IpCameraServer.Instance;
                if (Volatile.Read(ref _stopRequested) == 0)
                {
                    try
                    {
                        if (_captureOwner != null && _captureOwner != this)
                            _captureOwner.StopCaptureCore();
                        if (restart && _captureOwner == this)
                            StopCaptureCore();
                        _captureOwner = this;
                        ok = srv.Start(ctx, front, w, h, fps, bitrate);
                        if (ok) _captureSessionId = sessionId = srv.SessionId;
                        else msg = srv.LastError;
                    }
                    catch (Exception ex)
                    {
                        msg = ex.Message;
                        Log.Error("CameraShare", "摄像头共享启动异常: " + ex);
                    }
                }

                // 通知停止/销毁可在 Start 内部等待 Camera2 时到达；返回后必须再检查并清理。
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    ok = false;
                    msg = L10n.T("摄像头共享启动已取消");
                }
                else if (ok && (!srv.IsRunning || srv.Source != ShareSource.Camera
                    || srv.SessionId != sessionId))
                {
                    ok = false;
                    msg = srv.LastError ?? L10n.T("摄像头共享已停止");
                }
                if (!ok)
                {
                    Interlocked.Exchange(ref _stopRequested, 1);
                    StopCaptureCore();
                }
                Interlocked.Exchange(ref _startPending, 0);
            }

            // 停止标志不会在同一实例重置；主线程只结束这个已终止的服务实例。
            new Handler(Looper.MainLooper).Post(() =>
            {
                var srv = IpCameraServer.Instance;
                bool active = ok && Volatile.Read(ref _stopRequested) == 0
                    && ReferenceEquals(_captureOwner, this) && _captureSessionId == sessionId
                    && srv.IsRunning && srv.Source == ShareSource.Camera && srv.SessionId == sessionId;
                if (!active && ok) CaptureStopped(sessionId);
                Report(requestId, active, active ? msg : (msg ?? L10n.T("摄像头共享已停止")));
                if (!active && Volatile.Read(ref _stopRequested) != 0)
                {
                    ReleaseWakeLock();
                    try { StopSelf(); } catch { }
                }
            });
        }

        private void StopCaptureAsync()
        {
            if (Interlocked.Exchange(ref _stopQueued, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_operationLock) StopCaptureCore();
            });
        }

        // 所有服务实例共用 operationLock；owner 和会话编号都一致才允许清理相机。
        private void StopCaptureCore()
        {
            if (_captureOwner != this) return;
            try
            {
                var srv = IpCameraServer.Instance;
                if (_captureSessionId != 0 && srv.IsRunning && srv.Source == ShareSource.Camera &&
                    srv.SessionId == _captureSessionId) srv.Stop();
            }
            catch (Exception ex) { Log.Warn("CameraShare", "停止摄像头共享失败: " + ex.Message); }
            finally
            {
                _captureOwner = null;
                _captureSessionId = 0;
            }
        }

        public override void OnDestroy()
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            StopCaptureAsync();
            ReleaseWakeLock();
            try
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.N)
                    StopForeground(StopForegroundFlags.Remove);
            }
            catch { }
            base.OnDestroy();
        }

        private static void Report(long requestId, bool ok, string msg)
        {
            try { StartResult?.Invoke(requestId, ok, msg); } catch { }
            Log.Warn("CameraShare", "摄像头共享启动结果 id=" + requestId + " ok=" + ok + " msg=" + (msg ?? ""));
        }

        private void EnsureChannel()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
            try
            {
                var mgr = (NotificationManager)GetSystemService(NotificationService);
                if (mgr == null || mgr.GetNotificationChannel(ChannelId) != null) return;
                var ch = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
                {
                    Description = L10n.T("共享本机摄像头到局域网")
                };
                ch.SetShowBadge(false);
                ch.EnableVibration(false);
                ch.SetSound(null, null);
                mgr.CreateNotificationChannel(ch);
            }
            catch (Exception ex) { Log.Error("CameraShare", "创建通知渠道失败: " + ex.Message); }
        }

        private bool StartForegroundCompat()
        {
            try
            {
                var n = BuildNotification();
                // camera 前台服务类型从 Android 11（R / API 30）起可用。
                if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                    StartForeground(NotificationId, n, ForegroundService.TypeCamera);
                else
                    StartForeground(NotificationId, n);
                Log.Warn("CameraShare", "前台服务已启动（camera）");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("CameraShare", "StartForeground 失败: " + ex.Message);
                // R+ 必须保留 camera 类型；旧系统仍可使用不带类型的重载。
                if (Build.VERSION.SdkInt < BuildVersionCodes.R)
                {
                    try { StartForeground(NotificationId, BuildNotification()); return true; } catch { }
                }
                return false;
            }
        }

        private Notification BuildNotification()
        {
            var stop = new Intent(this, typeof(CameraShareService));
            stop.SetAction(ActionStop);
            var flags = Build.VERSION.SdkInt >= BuildVersionCodes.S
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;
            var pi = PendingIntent.GetService(this, 2012, stop, flags);

            var content = new Intent(this, typeof(IpCameraActivity));
            content.AddFlags(ActivityFlags.SingleTop);
            var contentPi = PendingIntent.GetActivity(this, 2013, content, flags);

            return new NotificationCompat.Builder(this, ChannelId)
                .SetSmallIcon(Resource.Drawable.icon)
                .SetContentTitle(L10n.T("摄像头共享中"))
                .SetContentText(L10n.T("本机摄像头已共享到局域网 · 点「停止共享」结束"))
                .SetOngoing(true)
                .SetPriority((int)NotificationPriority.Low)
                .SetContentIntent(contentPi)
                .AddAction(0, L10n.T("停止共享"), pi)
                .Build();
        }

        /* ---------- 后台保活（只锁 CPU，不点屏幕） ---------- */

        private void AcquireWakeLock()
        {
            try
            {
                if (_wl == null)
                {
                    var pm = (PowerManager)GetSystemService(PowerService);
                    if (pm == null) return;
#pragma warning disable CS0618
                    _wl = pm.NewWakeLock(WakeLockFlags.Partial, "lancam:camcpu");
#pragma warning restore CS0618
                    _wl.SetReferenceCounted(false);
                }
                if (!_wl.IsHeld) _wl.Acquire();
            }
            catch (Exception ex) { Log.Warn("CameraShare", "WakeLock 失败: " + ex.Message); }
        }

        private void ReleaseWakeLock()
        {
            try { if (_wl != null && _wl.IsHeld) _wl.Release(); } catch { }
            try { _wl = null; } catch { }
        }
    }
}
