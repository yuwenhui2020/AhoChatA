using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace AhoChatA
{
    /// <summary>
    /// 通话界面（语音 / 视频共用）。
    ///
    /// 视频布局：对端画面铺满，本地预览右上角小窗；
    /// 语音布局：隐藏画面，显示头像 + 名字 + 状态。
    /// 媒体全部由 VoiceCallManager 掌管，这里只负责把 Surface 交出去 + 显示状态。
    /// </summary>
    [Activity(Label = "@string/act_call", Theme = "@style/AppTheme.NoActionBar",
              LaunchMode = LaunchMode.SingleTop,
              ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
    public class CallActivity : BaseActivity
    {
        private const int ReqMic = 7401;
        private const int ReqCamera = 7402;
        private const int ReqScreenShare = 7403;

        private VoiceCallManager _call;
        private TextureView _remote, _local, _screen;
        private View _screenBox;
        private TextView _screenLabel;
        private Surface _screenSurface;
        private bool _screenSurfaceReady;
        // 多画面：true=把某路画面最大化；最大化目标用 _maximized ("camera"/"screen")
        private string _maximized = "camera";
        private View _placeholder, _localBox, _incomingBar, _buttons;
        private FrameLayout _shareBtn;
        private TextView _inviteBtn;
        private IconView _icShare;
        private TextView _peer, _note, _title, _timer;
        private FrameLayout _avatar;
        private FrameLayout _mute, _speaker, _switch, _hangup, _accept, _reject;
        private IconView _icMute, _icSpeaker, _icSwitch, _icHangup, _icAccept, _icReject;

        private Surface _remoteSurface;
        private Handler _ui;
        private bool _subscribed;
        private int _remoteRotation = -1;   // 对端画面旋转角，避免重复应用
        private int _remoteFrameW = -1, _remoteFrameH = -1;  // 对端帧尺寸，变化时也要重算
        private int _localRotation = -1;    // 本端预览旋转角
        private bool _cameraPermissionAsked;
        private bool _cameraPermissionDenied;
        private Action _pendingAfterCamera;
        private SurfaceTexture _localTexture;
        private readonly System.Diagnostics.Stopwatch _watch = new System.Diagnostics.Stopwatch();

        private int Dp(int v) => IosStyle.Dp(this, v);

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            SetContentView(Resource.Layout.activity_call);
            try { PrivacyActivity.ApplySecureFlag(this); } catch { }
            try { Window.AddFlags(WindowManagerFlags.KeepScreenOn); } catch { }
            try
            {
                Window.SetStatusBarColor(Color.ParseColor("#0b0d10"));
                Window.SetNavigationBarColor(Color.ParseColor("#0b0d10"));
            }
            catch { }

            _ui = new Handler(Looper.MainLooper);

            _remote = FindViewById<TextureView>(Resource.Id.callRemote);
            _local = FindViewById<TextureView>(Resource.Id.callLocal);
            _screen = FindViewById<TextureView>(Resource.Id.callScreen);
            _screenBox = FindViewById(Resource.Id.callScreenBox);
            _screenLabel = FindViewById<TextView>(Resource.Id.callScreenLabel);
            _shareBtn = FindViewById<FrameLayout>(Resource.Id.callShare);
            _inviteBtn = FindViewById<TextView>(Resource.Id.callInvite);
            if (_inviteBtn != null) _inviteBtn.Text = L10n.T("邀请加入");
            _placeholder = FindViewById(Resource.Id.callPlaceholder);
            _localBox = FindViewById(Resource.Id.callLocalBox);
            _incomingBar = FindViewById(Resource.Id.callIncomingBar);
            _buttons = FindViewById(Resource.Id.callButtons);
            _avatar = FindViewById<FrameLayout>(Resource.Id.callAvatar);
            if (_avatar != null)
            {
                var person = new IconView(this, IconKind.Person) { IconColor = unchecked((int)0xFF9AA0A6), Thickness = 1.5f };
                _avatar.AddView(person, new FrameLayout.LayoutParams(Dp(52), Dp(52)) { Gravity = GravityFlags.Center });
            }
            _peer = FindViewById<TextView>(Resource.Id.callPeer);
            _note = FindViewById<TextView>(Resource.Id.callNote);
            _title = FindViewById<TextView>(Resource.Id.callTitle);
            _timer = FindViewById<TextView>(Resource.Id.callTimer);
            _mute = FindViewById<FrameLayout>(Resource.Id.callMute);
            _speaker = FindViewById<FrameLayout>(Resource.Id.callSpeaker);
            _switch = FindViewById<FrameLayout>(Resource.Id.callSwitch);
            _hangup = FindViewById<FrameLayout>(Resource.Id.callHangup);
            _accept = FindViewById<FrameLayout>(Resource.Id.callAccept);
            _reject = FindViewById<FrameLayout>(Resource.Id.callReject);

            _icMute = AddIcon(_mute, IconKind.Mic);
            _icSpeaker = AddIcon(_speaker, IconKind.Speaker);
            _icSwitch = AddIcon(_switch, IconKind.Rotate);
            _icShare = AddIcon(_shareBtn, IconKind.Screen);
            _icHangup = AddIcon(_hangup, IconKind.Phone);
            _icAccept = AddIcon(_accept, IconKind.Phone);
            _icReject = AddIcon(_reject, IconKind.Phone);

            _remote.SurfaceTextureListener = new TexListener(
                (tex, w, h) =>
                {
                    _remoteSurface = new Surface(tex);
                    ApplyRemoteRotation();
                    _call?.AttachRemoteSurface(_remoteSurface);
                },
                (w, h) => ApplyRemoteRotation(),
                () => { try { _remoteSurface?.Release(); } catch { } _remoteSurface = null; });

            _local.SurfaceTextureListener = new TexListener(
                (tex, w, h) =>
                {
                    _localTexture = tex;
                    ApplyLocalRotation();
                    if (CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
                        _call?.AttachLocalPreview(tex);
                },
                (w, h) => ApplyLocalRotation(),
                null);

            // 屏幕共享 tile：surface 就绪后交给辅助解码通道
            _screen.SurfaceTextureListener = new TexListener(
                (tex, w, h) =>
                {
                    _screenSurface = new Surface(tex);
                    _screenSurfaceReady = true;
                    ApplyScreenTransform();
                    _call?.AttachScreenSurface(_screenSurface);
                },
                (w, h) => ApplyScreenTransform(),
                () => { try { _screenSurface?.Release(); } catch { } _screenSurface = null; _screenSurfaceReady = false; });

            // 点击 tile 放大：点屏幕 tile → 最大化屏幕；点摄像头画面 → 最大化摄像头
            _screenBox.Click += (s, e) => Maximize("screen");
            _remote.Click += (s, e) => Maximize("camera");
            // 左右滑切换最大化画面
            AttachSwipe(_remote);
            AttachSwipe(_screenBox);

            // 共享屏幕按钮：请求 MediaProjection 授权（结果在 OnActivityResult 处理）
            _shareBtn.Click += (s, e) =>
            {
                var snap = _call?.Snapshot;
                if (snap == null || snap.Mode != CallMode.Video || snap.Phase != CallPhase.Active)
                {
                    L10n.Toast(this, L10n.T("请先接通视频通话"), ToastLength.Short).Show();
                    return;
                }
                if (_call.IsScreenSharing)
                {
                    _call.StopScreenShare(true);
                    UpdateShareIcon(false);
                    return;
                }
                try
                {
                    var mgr = (Android.Media.Projection.MediaProjectionManager)GetSystemService(Context.MediaProjectionService);
                    StartActivityForResult(mgr.CreateScreenCaptureIntent(), ReqScreenShare);
                }
                catch (Exception ex) { L10n.Toast(this, L10n.T("无法请求屏幕共享：") + ex.Message, ToastLength.Short).Show(); }
            };

            // 邀请他人加入当前通话：列出在线设备，选择后发加入邀请
            if (_inviteBtn != null) _inviteBtn.Click += (s, e) =>
            {
                var snap = _call?.Snapshot;
                if (snap == null || snap.Phase != CallPhase.Active || snap.Mode != CallMode.Video)
                {
                    L10n.Toast(this, L10n.T("请先接通视频通话"), ToastLength.Short).Show();
                    return;
                }
                var bridge = MchatBridge.Current;
                var peers = bridge != null ? bridge.OnlinePeers() : null;
                if (peers == null || peers.Count == 0)
                {
                    L10n.Toast(this, L10n.T("当前没有在线的其它设备"), ToastLength.Short).Show();
                    return;
                }
                var items = new List<string>();
                var ids = new List<string>();
                foreach (var p in peers)
                {
                    string id = p.ContainsKey("id") ? p["id"].ToString() : "";
                    if (string.IsNullOrEmpty(id) || id == snap.PeerId) continue;
                    bool already = false;
                    foreach (var ep in snap.Participants) if (ep.PeerId == id) { already = true; break; }
                    if (already) continue;
                    string name = p.ContainsKey("name") ? p["name"].ToString() : id;
                    items.Add(name);
                    ids.Add(id);
                }
                if (items.Count == 0)
                {
                    L10n.Toast(this, L10n.T("没有可邀请的设备"), ToastLength.Short).Show();
                    return;
                }
                L10n.Dialog(this)
                    .SetTitle(L10n.T("邀请加入通话"))
                    .SetItems(items.ToArray(), (d, a) => { int k = a.Which; if (k >= 0 && k < ids.Count) _call?.InviteParticipant(ids[k], items[k]); })
                    .Show();
            };

            _hangup.SetBackgroundResource(Resource.Drawable.call_btn_danger);
            _reject.SetBackgroundResource(Resource.Drawable.call_btn_danger);
            _accept.SetBackgroundResource(Resource.Drawable.call_btn_ok);

            _hangup.Click += (s, e) => { _call?.Hangup(L10n.T("已挂断"), true); Finish(); };
            _reject.Click += (s, e) => { _call?.Hangup(L10n.T("已拒接"), true); Finish(); };
            _accept.Click += (s, e) => AskMicThen(() =>
            {
                var snap = _call?.Snapshot;
                if (snap != null && snap.Mode == CallMode.Video)
                    AskCameraThen(() => _call?.Accept());
                else _call?.Accept();
            });

            _mute.Click += (s, e) =>
            {
                var snap = _call?.Snapshot;
                if (snap == null) return;
                _call.SetMuted(!snap.Muted);
            };
            _speaker.Click += (s, e) =>
            {
                var snap = _call?.Snapshot;
                if (snap == null) return;
                _call.SetSpeaker(!snap.Speaker);
            };
            _switch.Click += (s, e) =>
            {
                _call?.SwitchCamera();
                _localRotation = -1;
                _ui.RemoveCallbacks(ApplyLocalRotation);
                _ui.PostDelayed(ApplyLocalRotation, 500);
            };

            // 来电页可能被系统回收后重建：靠 Intent 标记恢复"正在来电"的界面形态
            bool incoming = Intent != null && Intent.GetBooleanExtra("incoming", false);
            if (incoming) ShowIncoming(true);
        }

        protected override void OnResume()
        {
            base.OnResume();
            // 通话页是沉浸式黑底：BaseActivity 会把系统栏刷成主题色，这里覆盖回深色。
            try
            {
                Window.SetStatusBarColor(Color.ParseColor("#0b0d10"));
                Window.SetNavigationBarColor(Color.ParseColor("#0b0d10"));
                if (Window.DecorView != null)
                    Window.DecorView.SystemUiVisibility = (StatusBarVisibility)SystemUiFlags.Visible;
            }
            catch { }

            // 回到前台：关闭后台视频浮窗，并把本页 surface 重新交给解码器
            // （浮窗期间对端画面绑在浮窗的 TextureView 上，回来必须切回本页）。
            try { CallVideoFloatService.Hide(this); } catch { }
            Bind();
            if (_remoteSurface != null) _call?.AttachRemoteSurface(_remoteSurface);
            if (_screenSurfaceReady && _screenSurface != null) _call?.AttachScreenSurface(_screenSurface);
            if (_localTexture != null && CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
                _call?.AttachLocalPreview(_localTexture);
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode != ReqScreenShare || _call == null) return;
            if (resultCode != Result.Ok || data == null)
            {
                L10n.Toast(this, L10n.T("屏幕共享授权已取消"), ToastLength.Short).Show();
                return;
            }
            try
            {
                var mgr = (Android.Media.Projection.MediaProjectionManager)GetSystemService(Context.MediaProjectionService);
                var projection = mgr.GetMediaProjection((int)resultCode, data);
                bool ok = _call.StartScreenShare(projection);
                UpdateShareIcon(ok);
            }
            catch (Exception ex)
            {
                L10n.Toast(this, L10n.T("屏幕共享启动失败：") + ex.Message, ToastLength.Short).Show();
            }
        }

        private void Bind()
        {
            _call = VoiceCallManager.Current;
            if (_call == null)
            {
                L10n.Toast(this, L10n.T("通话模块未就绪"), ToastLength.Short).Show();
                Finish();
                return;
            }
            if (_remoteSurface != null) _call.AttachRemoteSurface(_remoteSurface);
            if (_localTexture != null && CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
                _call.AttachLocalPreview(_localTexture);
            if (!_subscribed)
            {
                _call.StateChanged += OnCallState;
                _call.VideoRotationChanged += OnVideoRotation;
                _subscribed = true;
            }
            Apply(_call.Snapshot);
            _ui.RemoveCallbacks(Tick);
            _ui.PostDelayed(Tick, 500);
        }

        protected override void OnPause()
        {
            // 视频通话中退出前台（按 Home / 切到别的 App）：弹出视频悬浮窗，
            // 让进程存活且用户能继续看到对方画面；挂断由浮窗按钮或通话状态事件收尾。
            try
            {
                var snap = _call?.Snapshot;
                if (snap != null && snap.Phase == CallPhase.Active && snap.Mode == CallMode.Video)
                    CallVideoFloatService.Show(this);
            }
            catch { }
            // 通话仍在进行时不取消订阅：界面退到后台也要能感知挂断
            base.OnPause();
        }

        protected override void OnDestroy()
        {
            try { _ui?.RemoveCallbacks(Tick); } catch { }
            if (_subscribed && _call != null)
            {
                _call.StateChanged -= OnCallState;
                _call.VideoRotationChanged -= OnVideoRotation;
            }
            _subscribed = false;
            try { _remoteSurface?.Release(); } catch { }
            _remoteSurface = null;

            // 界面销毁但通话还在（比如来电时被返回键关掉）→ 不主动挂断，
            // 用户可以从通知栏/重新进入继续；只有 Idle 才真正结束。
            if (_call != null && _call.Snapshot.Phase == CallPhase.Idle) { /* nothing */ }
            base.OnDestroy();
        }

        public override void OnBackPressed()
        {
            // 通话中按返回 = 挂断（比"藏起来但还在响"更符合预期）
            if (_call != null && _call.Snapshot.Phase != CallPhase.Idle)
            {
                _call.Hangup(L10n.T("已挂断"), true);
            }
            base.OnBackPressed();
        }

        private void OnCallState(CallSnapshot s)
        {
            RunOnUiThread(() => Apply(s));
        }

        private void OnVideoRotation(int deg)
        {
            RunOnUiThread(() =>
            {
                _remoteRotation = -1;   // 强制重算，避免被去重逻辑跳过
                ApplyRemoteRotation();
            });
        }

        private void Apply(CallSnapshot s)
        {
            if (s == null) return;

            if (s.Phase == CallPhase.Idle)
            {
                Finish();
                return;
            }

            bool video = s.Mode == CallMode.Video;
            _title.Text = (s.FromMe ? L10n.T("去电 · ") : L10n.T("来电 · ")) + (video ? L10n.T("视频通话") : L10n.T("语音通话"));
            _peer.Text = s.PeerName ?? s.PeerId ?? "";
            // 经中继/多跳时在对端名下显示消息路径（直连/未发现路径时不显示，避免打扰）
            if (!string.IsNullOrEmpty(s.RouteText))
                _peer.Text = (s.PeerName ?? s.PeerId ?? "") + "\n" + s.RouteText;
            _note.Text = s.Note ?? "";
            _note.Visibility = s.Phase == CallPhase.Active ? ViewStates.Gone : ViewStates.Visible;
            _placeholder.Visibility = (s.Phase == CallPhase.Active && video) ? ViewStates.Gone : ViewStates.Visible;
            _localBox.Visibility = (s.Phase == CallPhase.Active && video) ? ViewStates.Visible : ViewStates.Gone;
            _switch.Visibility = video ? ViewStates.Visible : ViewStates.Gone;
            _shareBtn.Visibility = video ? ViewStates.Visible : ViewStates.Gone;

            // 屏幕共享 tile：对端正在共享时才显示；两路画面按网格布局 + 点击/滑动切换最大化
            bool hasScreen = video && s.Phase == CallPhase.Active && _call.IsPeerScreenSharing;
            ApplyGridLayout(hasScreen);

            bool incoming = s.Phase == CallPhase.Ringing;
            ShowIncoming(incoming);
            if (_buttons != null) _buttons.Visibility = incoming ? ViewStates.Gone : ViewStates.Visible;

            if (_icMute != null)
            {
                _icMute.Kind = s.Muted ? IconKind.Mute : IconKind.Mic;
                _icMute.IconColor = s.Muted ? unchecked((int)0xFFFF6B6B) : unchecked((int)0xFFFFFFFF);
                _icMute.Invalidate();
            }
            if (_icSpeaker != null)
            {
                _icSpeaker.IconColor = s.Speaker ? unchecked((int)0xFFFFFFFF) : unchecked((int)0xFF8E9099);
                _icSpeaker.Invalidate();
            }

            if (s.Phase == CallPhase.Active)
            {
                if (!_watch.IsRunning) _watch.Start();
            }
            else
            {
                _watch.Reset();
                _timer.Text = video ? L10n.T("视频通话") : L10n.T("语音通话");
            }

            if (s.Phase == CallPhase.Active && video)
            {
                if (CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
                {
                    _cameraPermissionDenied = false;
                    _call?.TryStartVideo();
                    // 视频通道异步建立：短暂延迟后再按传感器方向转正本地预览
                    _ui.RemoveCallbacks(ApplyLocalRotation);
                    _ui.PostDelayed(ApplyLocalRotation, 400);
                }
                else if (!_cameraPermissionAsked)
                {
                    AskCameraThen(() => _call?.TryStartVideo());
                }
                else if (_cameraPermissionDenied)
                {
                    _note.Text = L10n.T("视频不可用：未授予摄像头权限");
                    _note.Visibility = ViewStates.Visible;
                }
            }
        }

        private void ShowIncoming(bool on)
        {
            _incomingBar.Visibility = on ? ViewStates.Visible : ViewStates.Gone;
        }

        private void Tick()
        {
            var s = _call?.Snapshot;
            if (s == null) return;
            if (s.Phase == CallPhase.Idle) { Finish(); return; }
            if (s.Phase == CallPhase.Active)
            {
                var t = _watch.Elapsed;
                _timer.Text = string.Format("{0:00}:{1:00}", (int)t.TotalMinutes, t.Seconds);
            }
            else if (s.Phase == CallPhase.Dialing)
            {
                _timer.Text = L10n.T("正在连接…");
            }
            else if (s.Phase == CallPhase.Ringing)
            {
                _timer.Text = L10n.T("邀请你通话");
            }
            _ui.PostDelayed(Tick, 500);
        }

        private IconView AddIcon(FrameLayout box, IconKind kind)
        {
            if (box == null) return null;
            box.RemoveAllViews();
            var ic = new IconView(this, kind) { IconColor = unchecked((int)0xFFFFFFFF), Thickness = 1.8f };
            box.AddView(ic, new FrameLayout.LayoutParams(Dp(26), Dp(26)) { Gravity = GravityFlags.Center });
            return ic;
        }

        private void AskMicThen(Action act)
        {
            if (CheckSelfPermission(Android.Manifest.Permission.RecordAudio) == Permission.Granted)
            {
                act();
                return;
            }
            _pendingAfterMic = act;
            RequestPermissions(new[] { Android.Manifest.Permission.RecordAudio }, ReqMic);
        }

        private Action _pendingAfterMic;

        private void AskCameraThen(Action act)
        {
            if (CheckSelfPermission(Android.Manifest.Permission.Camera) == Permission.Granted)
            {
                act?.Invoke();
                return;
            }
            _pendingAfterCamera = act;
            _cameraPermissionAsked = true;
            RequestPermissions(new[] { Android.Manifest.Permission.Camera }, ReqCamera);
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
            if (requestCode == ReqCamera)
            {
                bool cameraOk = grantResults != null && grantResults.Length > 0 && grantResults[0] == Permission.Granted;
                var pending = _pendingAfterCamera;
                _pendingAfterCamera = null;
                if (cameraOk)
                {
                    _cameraPermissionDenied = false;
                    pending?.Invoke();
                    if (_localTexture != null) _call?.AttachLocalPreview(_localTexture);
                    return;
                }
                _cameraPermissionDenied = true;
                if (_call?.Snapshot?.Phase == CallPhase.Ringing) pending?.Invoke();
                if (_note != null)
                {
                    _note.Text = L10n.T("视频不可用：未授予摄像头权限；语音通话会继续");
                    _note.Visibility = ViewStates.Visible;
                }
                L10n.Toast(this, L10n.T("未获得摄像头权限，语音通话继续"), ToastLength.Short).Show();
                return;
            }
            if (requestCode != ReqMic) return;
            bool ok = grantResults != null && grantResults.Length > 0 && grantResults[0] == Permission.Granted;
            if (ok)
            {
                var a = _pendingAfterMic;
                _pendingAfterMic = null;
                a?.Invoke();
            }
            else
            {
                L10n.Toast(this, L10n.T("没有麦克风权限，无法通话"), ToastLength.Short).Show();
                _call?.Hangup(L10n.T("已取消"), true);
                Finish();
            }
        }

        /// <summary>
        /// 把解码出来的横躺帧（传感器原始方向，固定 640x480）按给定角度转正并居中铺满视图。
        /// deg=0/90/180/270；mirror=前置本地预览时水平镜像。
        /// </summary>
        private void ApplyVideoTransform(TextureView view, int deg, bool mirror, int srcW, int srcH)
        {
            if (view == null || view.Width <= 0 || view.Height <= 0) return;
            // 发送端 GLES 输出的是正立 480x640（3:4），收到帧尺寸前的默认也用它。
            if (srcW <= 0 || srcH <= 0) { srcW = 480; srcH = 640; }
            deg = ((deg % 360) + 360) % 360;
            float vw = view.Width, vh = view.Height;
            float cx = vw / 2f, cy = vh / 2f;

            var m = new Matrix();

            // 发送端 GLES 已把画面转成竖屏正立 480x640，帧头 rotation=0。
            // 接收端只需等比 contain 到视图、居中留黑边：不旋转、不镜像、不裁剪。
            //
            // 【关键坑】TextureView.setTransform 的矩阵作用在"归一化纹理坐标 [0,1]²"上，
            // 不是像素空间！若用 SetRectToRect(new RectF(0,0,480,640), viewRect,...)，
            // 会把纹理坐标放大约 480 倍，画面只剩左上角一条色带铺满全屏（表现为全红）。
            // 正确做法：先按帧/视图比例算出 contain 后的像素尺寸与居中偏移，
            // 再把 [0,1]² 用 setScale(dw,dh)+postTranslate(dx,dy) 映射到该矩形。
            bool quarter = (deg == 90 || deg == 270);
            float fw = quarter ? srcH : srcW;   // 旋转后源帧显示宽
            float fh = quarter ? srcW : srcH;   // 旋转后源帧显示高
            float scale = Math.Min(vw / fw, vh / fh);   // contain：等比，取较小缩放
            float dw = fw * scale, dh = fh * scale;      // 目标显示像素尺寸
            float dx = (vw - dw) / 2f, dy = (vh - dh) / 2f;
            // TextureView 默认已把 buffer 拉伸铺满 view，用户矩阵作用在"已铺满"内容上，
            // 故用相对 view 的比例缩放（<=1），再平移到居中位置。
            m.SetScale(dw / vw, dh / vh);
            m.PostTranslate(dx, dy);
            // 旋转/镜像仅在回退路径(deg!=0)或本地预览(mirror)才需要；
            // 正常 GLES 路径 deg=0 且远端不镜像，保持上面的纯 contain。
            if (deg != 0) m.PostRotate(deg, cx, cy);
            if (mirror) m.PostScale(-1f, 1f, cx, cy);
            view.SetTransform(m);
        }

        /// <summary>对端画面：按对端视频帧头携带的旋转角转正（不镜像）。</summary>
        private void ApplyRemoteRotation()
        {
            int deg = _call == null ? 0 : _call.RemoteVideoRotation;
            int fw = _call == null ? 0 : _call.RemoteFrameWidth;
            int fh = _call == null ? 0 : _call.RemoteFrameHeight;
            if (deg == _remoteRotation && fw == _remoteFrameW && fh == _remoteFrameH && _remote.Width > 0) return;
            _remoteRotation = deg;
            _remoteFrameW = fw; _remoteFrameH = fh;
            ApplyVideoTransform(_remote, deg, false, fw, fh);
        }

        /// <summary>
        /// 本端预览：画面已由 GLES 同源渲染器旋转成正立、镜像好、并按小窗比例 contain，
        /// TextureView 这里必须保持单位矩阵——再叠加任何旋转/缩放都会破坏"所见即所发"。
        /// </summary>
        private void ApplyLocalRotation()
        {
            if (_call == null || _local == null) return;
            // 只在第一次（或纹理尺寸变化）设置一次单位矩阵即可
            if (_localRotation == 0 && _local.Width > 0) return;
            _localRotation = 0;
            _local.SetTransform(new Matrix());
        }

        /* ================= 多画面网格（摄像头 + 屏幕共享） ================= */

        /// <summary>
        /// 按当前画面数量布局：无共享 → 摄像头全屏；有共享 → 两宫格，
        /// 其中 _maximized 指定的一路占 75%，另一路占 25%（点小窗可放大它）。
        /// 用布局权重而非改 TextureView 尺寸，TextureView 内容始终由 transform 等比 contain。
        /// </summary>
        private void ApplyGridLayout(bool hasScreen)
        {
            if (_screenBox == null || _remote == null) return;
            if (!hasScreen)
            {
                _screenBox.Visibility = ViewStates.Gone;
                _remote.Visibility = ViewStates.Visible;
                var rp = _remote.LayoutParameters as FrameLayout.LayoutParams;
                if (rp != null)
                {
                    rp.Width = FrameLayout.LayoutParams.MatchParent;
                    rp.Height = FrameLayout.LayoutParams.MatchParent;
                    rp.Gravity = GravityFlags.Fill;
                    _remote.LayoutParameters = rp;
                }
                return;
            }

            _screenBox.Visibility = ViewStates.Visible;
            _screenLabel.Text = L10n.T("屏幕共享");
            bool camBig = _maximized != "screen";
            // 上下分屏：最大化的一路占 3/4 高，另一路占 1/4。
            // 父容器是根 FrameLayout（权重无效），按可用高度直接算像素切分。
            int camH = camBig ? 3 : 1;
            int h = _remote.Parent is View ? ((View)_remote.Parent).Height : 0;
            if (h <= 0) h = Resources.DisplayMetrics.HeightPixels;
            int camPx = (int)(h * camH / 4f), scrPx = h - camPx;
            _remote.LayoutParameters = new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MatchParent, camPx)
            { Gravity = GravityFlags.Top };
            _screenBox.LayoutParameters = new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MatchParent, scrPx)
            { Gravity = GravityFlags.Bottom };
            _remote.Visibility = ViewStates.Visible;
            // 布局变化后重算两路 transform
            _remote.Post(() => { ApplyRemoteRotation(); ApplyScreenTransform(); });
        }

        private void Maximize(string which)
        {
            if (_maximized == which) return;
            _maximized = which;
            var snap = _call?.Snapshot;
            bool hasScreen = snap != null && _call.IsPeerScreenSharing;
            ApplyGridLayout(hasScreen);
        }

        private void ApplyScreenTransform()
        {
            if (_screen == null || _screen.Width <= 0 || _screen.Height <= 0) return;
            int fw = _call == null ? 0 : _call.ScreenFrameWidth;
            int fh = _call == null ? 0 : _call.ScreenFrameHeight;
            ApplyVideoTransform(_screen, 0, false, fw, fh);
        }

        /// <summary>给画面 tile 绑定左右滑手势：左滑→最大化下一路，右滑→上一路。</summary>
        private void AttachSwipe(View tile)
        {
            if (tile == null) return;
            float downX = 0, downY = 0;
            tile.SetOnTouchListener(new TouchListener((e) =>
            {
                switch (e.Action)
                {
                    case MotionEventActions.Down:
                        downX = e.RawX; downY = e.RawY;
                        return false;   // 不吞掉，让 Click 仍然生效
                    case MotionEventActions.Up:
                        float dx = e.RawX - downX, dy = e.RawY - downY;
                        if (Math.Abs(dx) > 60 && Math.Abs(dx) > Math.Abs(dy) * 1.5f)
                        {
                            // 左右滑：在"摄像头 / 屏幕共享"之间切换最大化
                            var snap = _call?.Snapshot;
                            if (snap != null && _call.IsPeerScreenSharing)
                                Maximize(_maximized == "camera" ? "screen" : "camera");
                            return true;
                        }
                        return false;
                }
                return false;
            }));
        }

        private void UpdateShareIcon(bool sharing)
        {
            if (_icShare == null) return;
            _icShare.IconColor = sharing ? unchecked((int)0xFF4CAF50) : unchecked((int)0xFFFFFFFF);
            _icShare.Invalidate();
        }

        /// <summary>轻量触摸监听：把 MotionEvent 交给委托，返回值由委托决定。</summary>
        private sealed class TouchListener : Java.Lang.Object, View.IOnTouchListener
        {
            private readonly Func<MotionEvent, bool> _fn;
            public TouchListener(Func<MotionEvent, bool> fn) { _fn = fn; }
            public bool OnTouch(View v, MotionEvent e) { return _fn != null && _fn(e); }
        }

        /// <summary>把 TextureView 的三个回调拆成三个委托，省得为两个视图写两个类。</summary>
        private sealed class TexListener : Java.Lang.Object, TextureView.ISurfaceTextureListener
        {
            private readonly Action<SurfaceTexture, int, int> _avail;
            private readonly Action<int, int> _size;
            private readonly Action _destroyed;

            public TexListener(Action<SurfaceTexture, int, int> avail, Action<int, int> size, Action destroyed)
            { _avail = avail; _size = size; _destroyed = destroyed; }

            public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height) { _avail?.Invoke(surface, width, height); }
            public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height) { _size?.Invoke(width, height); }
            public bool OnSurfaceTextureDestroyed(SurfaceTexture surface) { _destroyed?.Invoke(); return true; }
            public void OnSurfaceTextureUpdated(SurfaceTexture surface) { }
        }
    }
}
