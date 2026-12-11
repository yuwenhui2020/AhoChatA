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
    /// 屏幕共享的前台服务壳。
    ///
    /// 作用：
    ///  1) Android 10 (Q) 起强制要求：调用 MediaProjectionManager.GetMediaProjection() 前，
    ///     进程里必须已经有一个 foregroundServiceType 含 mediaProjection 的前台服务，
    ///     否则系统直接拒绝（抛 SecurityException 或返回 null）。所以授权结果先送到这里，
    ///     由服务 StartForeground 之后再真正开采集。
    ///  2) 屏幕共享期间进程退到后台也不被回收（只持有 Partial WakeLock 保 CPU，
    ///     **不点亮屏幕、也不会把已息屏的屏幕唤醒** —— 用户想息屏就让它息屏）。
    ///  3) 通知栏提供"停止共享"，对应用户在系统里收回共享的场景。
    ///
    /// 真正的编码 / HTTP / 信标仍然由 IpCameraServer 负责，这里只是宿主。
    /// </summary>
    [Service(Exported = false, Name = "com.ztwl.ScreenCastService")]
    public class ScreenCastService : Service
    {
        public const string ActionStart = "com.Ahochat.android.SCREENCAST_START";
        public const string ActionStop = "com.Ahochat.android.SCREENCAST_STOP";
        /// <summary>用进程内备份的授权结果重试（token 未被消费时有效；已消费则需重新授权）。</summary>
        public const string ActionRetry = "com.Ahochat.android.SCREENCAST_RETRY";

        /// <summary>启动结果广播（Activity 收到后提示用户成功/失败原因）。</summary>
        public const string ActionResult = "com.Ahochat.android.SCREENCAST_RESULT";

        public const string ExtraResultCode = "rc";
        public const string ExtraData = "data";
        public const string ExtraShort = "short";
        public const string ExtraFps = "fps";
        public const string ExtraBitrate = "br";
        public const string ExtraOk = "ok";
        public const string ExtraMsg = "msg";

        private const string ChannelId = "Mchat_screen";
        private const string ChannelName = "屏幕共享";
        private const int NotificationId = 2011;

        private PowerManager.WakeLock _wl;
        private static readonly object _operationLock = new object();
        private static volatile ScreenCastService _captureOwner;
        private int _ownedSession = -1;

        internal static void CaptureStopped(int sessionId)
        {
            // 等启动线程交接 owner/session 后再核验；不能在 Server.Stop 的锁内同步等 operationLock。
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_operationLock)
                {
                    var owner = _captureOwner;
                    if (owner == null || owner._ownedSession != sessionId
                        || Interlocked.CompareExchange(ref owner._startState, 3, 2) != 2) return;
                    Interlocked.Exchange(ref owner._stopRequested, 1);
                    new Handler(Looper.MainLooper).Post(() =>
                    {
                        if (!ReferenceEquals(_captureOwner, owner)
                            || owner._ownedSession != sessionId) return;
                        owner.ReleaseWakeLock();
                        try { owner.StopSelf(); } catch { }
                    });
                }
            });
        }
        private int _startState; // 0=idle, 1=starting, 2=started, 3=ending
        private int _stopRequested;
        private int _stopQueued;

        /// <summary>
        /// 一次性授权 token 的进程内备份。
        /// 【为什么】MediaProjection 的授权 Intent 只能被 GetMediaProjection 消费一次；
        /// 若前台服务还没起来就失败（或 Service 被重建），Intent 里的 token 会丢失，
        /// 用户只能重新弹窗授权。这里在 Activity 侧先备份一份，供未消费前的重试使用。
        /// </summary>
        private static readonly object _pendingLock = new object();
        private static int _pendingRc;
        private static Intent _pendingData;
        private static int _pendingShort, _pendingFps, _pendingBr;

        /// <summary>在 StartForegroundService 之前由 Activity 保存授权结果（正确保存/复用）。</summary>
        public static void SetPendingAuth(int rc, Intent data, int shortSide, int fps, int br)
        {
            lock (_pendingLock)
            {
                _pendingRc = rc; _pendingData = data;
                _pendingShort = shortSide; _pendingFps = fps; _pendingBr = br;
            }
        }

        /// <summary>取出并清除待消费授权（取出即视为即将消费，避免同一 token 被用两次）。</summary>
        private static bool TakePendingAuth(out int rc, out Intent data, out int shortSide, out int fps, out int br)
        {
            lock (_pendingLock)
            {
                rc = _pendingRc; data = _pendingData;
                shortSide = _pendingShort; fps = _pendingFps; br = _pendingBr;
                _pendingRc = 0; _pendingData = null;
                return data != null && rc == (int)Result.Ok;
            }
        }

        private static void ClearPendingAuth()
        {
            lock (_pendingLock) { _pendingRc = 0; _pendingData = null; }
        }

        public override IBinder OnBind(Intent intent) => null;

        public override void OnCreate()
        {
            base.OnCreate();
            EnsureChannel();
        }

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            if (intent != null && intent.Action == ActionStop)
            {
                // 通知栏的「停止共享」也要告诉电脑关掉投屏窗口，否则那边会一直转着重连。
                try { ChatActivity.SendCastStopTo(ChatActivity.ActiveCastIp, IpCameraServer.Instance.UsedHttpPort); } catch { }
                try { ChatActivity.ActiveCastIp = null; ChatActivity.ActiveCastPort = 0; } catch { }
                Interlocked.Exchange(ref _stopRequested, 1);
                ClearPendingAuth();
                StopScreenShareAsync();
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }

            if (intent == null) { ClearPendingAuth(); StopSelf(startId); return StartCommandResult.NotSticky; }
            int previous = Interlocked.CompareExchange(ref _startState, 1, 0);
            if (previous != 0)
            {
                if (previous == 2 && !IpCameraServer.Instance.IsRunning
                    && Interlocked.CompareExchange(ref _startState, 1, 2) == 2)
                    Interlocked.Exchange(ref _stopRequested, 0);
                else
                {
                    ClearPendingAuth();
                    bool alreadySharing = previous == 2 && IpCameraServer.Instance.IsRunning
                        && IpCameraServer.Instance.Source == ShareSource.Screen;
                    Report(alreadySharing, alreadySharing ? null : L10n.T("共享正在启停，请稍后重新授权"));
                    Log.Warn("ScreenCast", "忽略重复启动请求，避免重复消费 MediaProjection 授权");
                    return StartCommandResult.NotSticky;
                }
            }
            _ownedSession = -1;

            // Android 10+ 必须先进入 mediaProjection 前台服务，再消费系统授权 token。
            if (!StartForegroundCompat())
            {
                Interlocked.Exchange(ref _startState, 3);
                ClearPendingAuth();
                Log.Error("ScreenCast", "前台服务(StartForeground)失败，授权已丢弃；请重新授权");
                Report(false, L10n.T("前台服务启动失败（需 mediaProjection 前台服务权限），请重新点开始共享授权"));
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }

            int rc = intent.GetIntExtra(ExtraResultCode, 0);
            Intent data = null;
#pragma warning disable CS0618
            try { data = intent.GetParcelableExtra(ExtraData) as Intent; } catch { }
#pragma warning restore CS0618
            var s = ScreenShareSettings.Instance(this);
            // 硬编码 720 / 30fps 改读集中设置（保留 bitrate 合理兜底）。
            int shortSide = intent.GetIntExtra(ExtraShort, ScreenShareSettings.FallbackShortSide);
            int fps = intent.GetIntExtra(ExtraFps, s.MaxFps);
            int br = intent.GetIntExtra(ExtraBitrate, 4_000_000);
            s.LogEffective("ScreenCastService.OnStartCommand");

            // Intent 没带（如 ActionRetry）就退回进程内备份的授权结果。
            if (data == null || rc != (int)Result.Ok)
            {
                int prc, pshort, pfps, pbr; Intent pdata;
                if (TakePendingAuth(out prc, out pdata, out pshort, out pfps, out pbr))
                {
                    rc = prc; data = pdata;
                    shortSide = pshort; fps = pfps; br = pbr;
                    Log.Warn("ScreenCast", "用备份授权结果重试启动（token 未被消费）");
                }
            }

            if (data == null || rc != (int)Result.Ok)
            {
                Interlocked.Exchange(ref _startState, 3);
                Log.Error("ScreenCast", "屏幕录制授权无效 rc=" + rc + " data=" + (data != null));
                Report(false, L10n.T("没有有效的屏幕录制授权（授权 token 一次性），请重新点开始共享授权"));
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }

            // FGS 已成功，启动请求现在交给唯一的工作线程；备份不再可复用。
            ClearPendingAuth();
            AcquireWakeLock();

            new Thread(() =>
            {
                bool ok = false;
                string msg = null;
                int sessionId = -1;
                var srv = IpCameraServer.Instance;
                lock (_operationLock)
                {
                    if (Interlocked.CompareExchange(ref _stopRequested, 0, 0) != 0)
                    {
                        msg = L10n.T("屏幕共享启动已取消");
                    }
                    else
                    {
                        try
                        {
                            if (_captureOwner != null && _captureOwner != this)
                                _captureOwner.StopScreenShareCore();
                            _captureOwner = this;
                            var ctx = ApplicationContext ?? this;
                            ok = srv.StartScreen(ctx, rc, data, shortSide, fps, br);
                            if (ok) _ownedSession = sessionId = srv.SessionId;
                            else msg = srv.LastError;
                        }
                        catch (Exception ex)
                        {
                            msg = L10n.T("启动屏幕共享异常：") + ex.GetType().Name + " - " + ex.Message;
                            Log.Error("ScreenCast", msg);
                        }
                    }

                    // 停止请求可能在 StartScreen 正在申请/创建资源时到达；等它返回后再收尾，
                    // 确保服务销毁后不会留下仍在运行的 MediaProjection 管线。
                    if (Interlocked.CompareExchange(ref _stopRequested, 0, 0) != 0)
                    {
                        ok = false;
                        msg = L10n.T("屏幕共享已停止");
                    }
                    else if (ok && (!srv.IsRunning || srv.Source != ShareSource.Screen
                        || srv.SessionId != sessionId))
                    {
                        ok = false;
                        msg = srv.LastError ?? L10n.T("屏幕共享已停止");
                    }
                    if (!ok) StopScreenShareCore();
                    Interlocked.Exchange(ref _startState, ok ? 2 : 3);
                }

                bool active = ok && Volatile.Read(ref _stopRequested) == 0
                    && Volatile.Read(ref _startState) == 2
                    && ReferenceEquals(_captureOwner, this) && _ownedSession == sessionId
                    && srv.IsRunning && srv.Source == ShareSource.Screen && srv.SessionId == sessionId;
                if (!active)
                {
                    msg = msg ?? L10n.T("屏幕共享已停止");
                    if (ok) CaptureStopped(sessionId);
                    Log.Error("ScreenCast", "屏幕共享启动失败：" + msg + "（已消耗的授权需重新申请）");
                }
                Report(active, msg);
                if (!ok)
                {
                    ReleaseWakeLock();
                    if (Interlocked.CompareExchange(ref _stopRequested, 0, 0) == 0)
                    {
                        try { StopSelf(); } catch { }
                    }
                }
            })
            { IsBackground = true, Name = "screen-start" }.Start();

            return StartCommandResult.NotSticky;
        }

        public override void OnDestroy()
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            Interlocked.Exchange(ref _startState, 3);
            StopScreenShareAsync();
            ReleaseWakeLock();
            try
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.N)
                    StopForeground(StopForegroundFlags.Remove);
            }
            catch { }
            base.OnDestroy();
        }

        private void StopScreenShareAsync()
        {
            if (Interlocked.Exchange(ref _stopQueued, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_operationLock) StopScreenShareCore();
            });
        }

        // 仅在 _operationLock 下调用；所有服务实例共用该锁，旧实例的清理不会越过新启动。
        private void StopScreenShareCore()
        {
            if (_captureOwner != this) return;
            try
            {
                var srv = IpCameraServer.Instance;
                if (srv.IsRunning && srv.Source == ShareSource.Screen
                    && (_ownedSession < 0 || srv.SessionId == _ownedSession)) srv.Stop();
            }
            catch (Exception ex) { Log.Warn("ScreenCast", "停止屏幕共享失败: " + ex.Message); }
            finally { _captureOwner = null; }
        }

        private void Report(bool ok, string msg)
        {
            Log.Warn("ScreenCast", "屏幕共享启动结果 ok=" + ok + " msg=" + (msg ?? ""));
            // 同进程静态事件直接通知 UI 页（不依赖动态广播注册，避开 Android 13+ 的 RECEIVER_* 限制）
            try { IpCameraServer.NotifyScreenStartResult(ok, msg); } catch { }
            try
            {
                var r = new Intent(ActionResult);
                r.SetPackage(PackageName);
                r.PutExtra(ExtraOk, ok);
                r.PutExtra(ExtraMsg, msg ?? "");
                SendBroadcast(r);
            }
            catch { }
        }

        /* ---------- 通知 ---------- */

        private void EnsureChannel()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
            try
            {
                var mgr = (NotificationManager)GetSystemService(NotificationService);
                if (mgr == null || mgr.GetNotificationChannel(ChannelId) != null) return;
                var ch = new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
                {
                    Description = L10n.T("共享本机屏幕到局域网")
                };
                ch.SetShowBadge(false);
                ch.EnableVibration(false);
                ch.SetSound(null, null);
                mgr.CreateNotificationChannel(ch);
            }
            catch (Exception ex) { Log.Error("ScreenCast", "创建通知渠道失败: " + ex.Message); }
        }

        private bool StartForegroundCompat()
        {
            try
            {
                var n = BuildNotification();
                // Q+ 必须带 mediaProjection 类型，否则 GetMediaProjection 会被系统直接拒绝。
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                    StartForeground(NotificationId, n, ForegroundService.TypeMediaProjection);
                else
                    StartForeground(NotificationId, n);
                Log.Warn("ScreenCast", "前台服务已启动（mediaProjection）");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("ScreenCast", "StartForeground 失败: " + ex.Message);
                // Q+ 上「无类型」的降级调用拿不到 MediaProjection，明确判失败；
                // 旧版本（<Q）无此要求，降级调用仍可用。
                if (Build.VERSION.SdkInt < BuildVersionCodes.Q)
                {
                    try { StartForeground(NotificationId, BuildNotification()); return true; } catch { }
                }
                return false;
            }
        }

        private Notification BuildNotification()
        {
            var stop = new Intent(this, typeof(ScreenCastService));
            stop.SetAction(ActionStop);
            var flags = Build.VERSION.SdkInt >= BuildVersionCodes.S
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;
            var pi = PendingIntent.GetService(this, 2011, stop, flags);

            return new NotificationCompat.Builder(this, ChannelId)
                .SetSmallIcon(Resource.Drawable.icon)
                .SetContentTitle(L10n.T("屏幕共享中"))
                .SetContentText(L10n.T("正在把本机屏幕共享到局域网"))
                .SetOngoing(true)
                .SetPriority((int)NotificationPriority.Low)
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
                    // 曾经用 ScreenBright：屏幕共享期间强行让屏幕常亮，用户按电源键息屏
                    // 还会被立刻点亮，看起来像「一遍遍自己唤醒」。
                    // 现在改成 Partial：只保证编码/推流所需的 CPU 不休眠，
                    // **不点亮屏幕、也不会把已息屏的屏幕唤醒**；用户想息屏就让它息屏。
                    _wl = pm.NewWakeLock(WakeLockFlags.Partial, "lancam:cpu");
#pragma warning restore CS0618
                    _wl.SetReferenceCounted(false);
                }
                if (!_wl.IsHeld) _wl.Acquire();
            }
            catch (Exception ex) { Log.Warn("ScreenCast", "WakeLock 失败: " + ex.Message); }
        }

        private void ReleaseWakeLock()
        {
            try { if (_wl != null && _wl.IsHeld) _wl.Release(); } catch { }
            try { _wl = null; } catch { }
        }
    }
}
