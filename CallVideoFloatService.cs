using System;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using AndroidX.Core.App;
using Log = Android.Util.Log;
using ForegroundService = Android.Content.PM.ForegroundService;

namespace AhoChatA
{
    /// <summary>
    /// 视频通话悬浮窗（后台可见对方画面 + 进程保活）。
    ///
    /// 触发：视频通话中点 Home / 切到别的 App 时，CallActivity.OnPause 启动本服务；
    ///       浮窗里放一个 TextureView 承载对端解码画面，用户无需回到 App 也能看见对方。
    /// 交接：浮窗 TextureView 的 surface 就绪后，经 VoiceCallManager.AttachRemoteSurface
    ///       把解码输出切到浮窗；回到 CallActivity 时，Activity 的 surface 就绪会再切回去。
    ///       CallVideoReceiver.AttachSurface 内部会重建解码器，切换期间的短暂黑屏可接受。
    /// 保活：前台服务 + 通话 WakeLock（VoiceCallManager 已持有 PARTIAL_WAKE_LOCK）双保险。
    /// 权限：SYSTEM_ALERT_WINDOW（与聊天浮窗共用，Manifest 已声明）；未授权则只保活不弹窗。
    /// </summary>
    [Service(Exported = false, Name = "com.ztwl.CallVideoFloatService")]
    public class CallVideoFloatService : Service
    {
        public const string ChannelId = "AhoChat_call_float";
        private const int NotificationId = 2107;

        public static bool IsRunning { get; private set; }

        private IWindowManager _wm;
        private View _root;
        private WindowManagerLayoutParams _lp;
        private TextureView _remote;
        private bool _subscribed;

        private const int WinW = 300;   // dp
        private const int WinH = 400;   // dp

        private int Dp(int v) => IosStyle.Dp(this, v);

        public override IBinder OnBind(Intent intent) => null;

        public override void OnCreate()
        {
            base.OnCreate();
            IsRunning = true;
            EnsureChannel();
            StartForegroundCompat();
            if (FloatingWindowService.CanDrawOverlays(this))
                BuildWindow();
            else
                Log.Warn("CallFloat", "无悬浮窗权限：视频通话仅前台保活，不弹浮窗");
        }

        public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
        {
            StartForegroundCompat();
            var call = VoiceCallManager.Current;
            if (call == null || call.Snapshot.Phase == CallPhase.Idle)
            {
                StopSelf();
                return StartCommandResult.NotSticky;
            }
            if (!_subscribed && call != null)
            {
                call.StateChanged += OnState;
                _subscribed = true;
            }
            return StartCommandResult.NotSticky;   // 通话结束由状态事件主动 StopSelf，不需要系统重启
        }

        private void OnState(CallSnapshot s)
        {
            if (s.Phase == CallPhase.Idle)
            {
                new Handler(Looper.MainLooper).Post(() => StopSelf());
            }
        }

        private void BuildWindow()
        {
            _wm = GetSystemService(WindowService).JavaCast<IWindowManager>();

            var container = new LinearLayout(this) { Orientation = Orientation.Vertical };
            container.SetBackgroundColor(Color.ParseColor("#0b0d10"));

            _remote = new TextureView(this);
            var frame = new FrameLayout(this);
            frame.AddView(_remote, new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MatchParent, FrameLayout.LayoutParams.MatchParent));
            container.AddView(frame, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, 0, 1f));

            // 底部控制条：回到 App + 挂断
            var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            bar.SetBackgroundColor(Color.ParseColor("#15181c"));
            var back = new TextView(this) { Text = L10n.T("返回通话"), TextSize = 13, Gravity = GravityFlags.Center };
            back.SetTextColor(Color.ParseColor("#e8eaed"));
            back.LayoutParameters = new LinearLayout.LayoutParams(0, Dp(44), 1f);
            var hang = new TextView(this) { Text = L10n.T("挂断"), TextSize = 13, Gravity = GravityFlags.Center };
            hang.SetTextColor(Color.ParseColor("#ff5b5b"));
            hang.LayoutParameters = new LinearLayout.LayoutParams(0, Dp(44), 1f);
            back.Click += (s, e) =>
            {
                try
                {
                    var i = new Intent(this, typeof(CallActivity));
                    i.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop | ActivityFlags.NewTask);
                    StartActivity(i);
                }
                catch { }
            };
            hang.Click += (s, e) =>
            {
                try { VoiceCallManager.Current?.Hangup(); } catch { }
                StopSelf();
            };
            bar.AddView(back);
            bar.AddView(hang);
            container.AddView(bar, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, Dp(44)));

            _root = container;
            _remote.SurfaceTextureListener = new TexListener((tex, w, h) =>
            {
                try
                {
                    var call = VoiceCallManager.Current;
                    call?.AttachRemoteSurface(new Surface(tex));
                }
                catch (Exception ex) { Log.Warn("CallFloat", "浮窗 surface 绑定失败：" + ex.Message); }
            }, null, null);

            Android.Views.WindowManagerTypes type = Build.VERSION.SdkInt >= BuildVersionCodes.O
                ? (Android.Views.WindowManagerTypes)2038   // TypeApplicationOverlay
                : (Android.Views.WindowManagerTypes)2002;  // TypePhone
            _lp = new WindowManagerLayoutParams(
                Dp(WinW), Dp(WinH), type,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutNoLimits,
                (Android.Graphics.Format)(-3));
            _lp.Gravity = GravityFlags.Top | GravityFlags.End;
            _lp.X = Dp(12);
            _lp.Y = Dp(60);

            // 拖动：移动浮窗位置
            int startX = 0, startY = 0, lpX = 0, lpY = 0;
            _root.SetOnTouchListener(new DragListener((x, y) =>
            {
                startX = (int)x; startY = (int)y; lpX = _lp.X; lpY = _lp.Y;
            }, (x, y) =>
            {
                _lp.X = lpX + ((int)x - startX);
                _lp.Y = lpY + ((int)y - startY);
                try { _wm.UpdateViewLayout(_root, _lp); } catch { }
            }));

            try { _wm.AddView(_root, _lp); }
            catch (Exception ex) { Log.Warn("CallFloat", "添加视频浮窗失败：" + ex.Message); }
        }

        public override void OnDestroy()
        {
            try
            {
                if (_subscribed && VoiceCallManager.Current != null)
                    VoiceCallManager.Current.StateChanged -= OnState;
            }
            catch { }
            _subscribed = false;
            // 不在这里把 manager 的 surface 置空：回到 Activity 时其 TextureView 就绪会重新 attach。
            try { if (_root != null && _wm != null) _wm.RemoveView(_root); } catch { }
            try { if (_remote != null) _remote.SurfaceTextureListener = null; } catch { }
            _root = null;
            IsRunning = false;
            base.OnDestroy();
        }

        private void EnsureChannel()
        {
            try
            {
                if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
                var mgr = (NotificationManager)GetSystemService(NotificationService);
                if (mgr == null) return;
                var ch = new NotificationChannel(ChannelId, L10n.T("视频通话悬浮窗"), NotificationImportance.Low);
                mgr.CreateNotificationChannel(ch);
            }
            catch { }
        }

        private void StartForegroundCompat()
        {
            try
            {
                var n = new Notification.Builder(this, ChannelId)
                    .SetContentTitle(L10n.T("视频通话中"))
                    .SetContentText(L10n.T("悬浮窗显示对方画面，点击返回通话"))
                    .SetSmallIcon(Resource.Drawable.icon)
                    .SetOngoing(true)
                    .Build();
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                    StartForeground(NotificationId, n, ForegroundService.TypeCamera);
                else
                    StartForeground(NotificationId, n);
            }
            catch (Exception ex) { Log.Warn("CallFloat", "前台服务启动失败：" + ex.Message); }
        }

        /// <summary>供 CallActivity 调用：视频通话切后台时弹出浮窗（无权限时静默跳过）。</summary>
        public static void Show(Context ctx)
        {
            try
            {
                if (!FloatingWindowService.CanDrawOverlays(ctx)) return;
                var i = new Intent(ctx, typeof(CallVideoFloatService));
                if (Build.VERSION.SdkInt >= BuildVersionCodes.O) ctx.StartForegroundService(i);
                else ctx.StartService(i);
            }
            catch (Exception ex) { Log.Warn("CallFloat", "启动浮窗失败：" + ex.Message); }
        }

        /// <summary>供 CallActivity 调用：回到前台时关闭浮窗。</summary>
        public static void Hide(Context ctx)
        {
            try { ctx.StopService(new Intent(ctx, typeof(CallVideoFloatService))); } catch { }
        }

        private sealed class TexListener : Java.Lang.Object, TextureView.ISurfaceTextureListener
        {
            private readonly Action<SurfaceTexture, int, int> _avail;
            private readonly Action<int, int> _size;
            private readonly Action _destroyed;
            public TexListener(Action<SurfaceTexture, int, int> avail, Action<int, int> size, Action destroyed)
            { _avail = avail; _size = size; _destroyed = destroyed; }
            public void OnSurfaceTextureAvailable(SurfaceTexture s, int w, int h) { _avail?.Invoke(s, w, h); }
            public void OnSurfaceTextureSizeChanged(SurfaceTexture s, int w, int h) { _size?.Invoke(w, h); }
            public bool OnSurfaceTextureDestroyed(SurfaceTexture s) { _destroyed?.Invoke(); return true; }
            public void OnSurfaceTextureUpdated(SurfaceTexture s) { }
        }

        private sealed class DragListener : Java.Lang.Object, View.IOnTouchListener
        {
            private readonly Action<float, float> _down, _move;
            public DragListener(Action<float, float> down, Action<float, float> move) { _down = down; _move = move; }
            public bool OnTouch(View v, MotionEvent e)
            {
                switch (e.Action)
                {
                    case MotionEventActions.Down: _down?.Invoke(e.RawX, e.RawY); return true;
                    case MotionEventActions.Move: _move?.Invoke(e.RawX, e.RawY); return true;
                }
                return false;
            }
        }
    }
}
