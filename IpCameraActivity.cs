using System;
using System.Collections.Generic;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using Android.Media.Projection;

namespace AhoChatA
{
    /// <summary>
    /// IP 摄像头中枢页：
    ///  · 一键把本机摄像头 / 整个屏幕共享到局域网（硬编码 H.264 + HTTP 流 + UDP 信标）；
    ///  · 嗅探局域网内其它设备共享的画面，生成卡片，点开实时查看；
    ///  · 画质 / 前后摄 / 共享来源可切换；PC 接口说明一并给出。
    /// </summary>
    [Activity(Label = "@string/act_ipcam", Theme = "@style/AppTheme.NoActionBar",
              ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
    public class IpCameraActivity : BaseActivity, TextureView.ISurfaceTextureListener
    {
        private const int ReqCamera = 7701;
        private const int ReqProjection = 7702;

        private IpCameraDiscoverer _disc;
        // 短边默认值改读集中设置（ScreenStream 50% 缩放对 1440 短边 ≈ 720），不再写死。
        private int _quality = ScreenShareSettings.FallbackShortSide;   // 720 / 1080（短边）
        private TextView _status, _empty;
        private LinearLayout _camList;
        private bool _front;
        private bool _screenMode;     // false=共享摄像头，true=共享屏幕
        private bool _pendingStart;
        private bool _startPending;
        private long _cameraRequestId;
        private bool _showCameraReady;
        private bool _projectionPending;
        private bool _previewDetachPending;
        private bool _resumed;
        private bool _destroyed;
        private FrameLayout _previewFrame;
        private bool _previewFullscreen, _previewRelocating;
        private ViewGroup _previewParent;
        private ViewGroup.LayoutParams _previewLayoutParams;
        private int _previewParentIndex;
        private StatusBarVisibility _previewSystemUiVisibility;
        private bool _previewWasWindowFullscreen;
        private TextView _previewHint, _previewAction;
        private TextureView _previewTextureView;
        private Android.Graphics.SurfaceTexture _previewTexture;
        private Surface _previewSurface;
        private int _previewWidth, _previewHeight;
        private int _sensorOrientation = -1;
        private bool _sensorFront;
        private System.Threading.Timer _uiTimer;
        private readonly object _qualityLock = new object();
        private volatile bool _qualityWorker;
        private int _queuedQuality;
        private readonly object _previewResourceLock = new object();
        private string _busyMessage;

        private void BindCurrentPreview()
        {
            lock (_previewResourceLock)
            {
                if (_previewSurface != null) IpCameraServer.Instance.SetPreviewSurface(_previewSurface);
            }
        }

        private bool IsShareBusy => _pendingStart || _startPending || _projectionPending || _qualityWorker;

        private void PostUi(Action action)
        {
            if (_destroyed) return;
            try { RunOnUiThread(() => { if (!_destroyed) action(); }); } catch { }
        }

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            SetContentView(Resource.Layout.activity_ipcamera);

            // 返回：矢量箭头（与其他页面一致）
            var backBox = FindViewById<FrameLayout>(Resource.Id.ipBack);
            if (backBox != null)
            {
                backBox.AddView(new IconView(this, IconKind.Back) { IconColor = unchecked((int)0xFF007AFF) },
                    new FrameLayout.LayoutParams(Dp(24), Dp(24)) { Gravity = GravityFlags.Center });
                backBox.Click += (s, e) => Finish();
            }
            _status = FindViewById<TextView>(Resource.Id.ipStatus);
            _empty = FindViewById<TextView>(Resource.Id.ipEmpty);
            _camList = FindViewById<LinearLayout>(Resource.Id.ipCamList);
            var shareCard = FindViewById<LinearLayout>(Resource.Id.ipShareCard);
            var addressCard = FindViewById<LinearLayout>(Resource.Id.ipAddressCard);
            if (shareCard != null) shareCard.Background = IosStyle.Rounded(this, IosStyle.Surface, IosStyle.CardRadius);
            if (addressCard != null) addressCard.Background = IosStyle.Rounded(this, IosStyle.Surface, IosStyle.CardRadius);
            if (_camList != null) _camList.Background = IosStyle.Rounded(this, IosStyle.Surface, IosStyle.CardRadius);
            _previewFrame = FindViewById<FrameLayout>(Resource.Id.ipPreviewFrame);
            if (_previewFrame != null) _previewFrame.Click += (s, e) => TogglePreviewFullscreen();
            _previewHint = FindViewById<TextView>(Resource.Id.ipPreviewHint);
            _previewAction = FindViewById<TextView>(Resource.Id.ipPreview);
            _previewAction.Click += (s, e) => OpenLocalPreview();
            var previewRow = _previewAction.Parent as View;
            if (previewRow != null) previewRow.Click += (s, e) => OpenLocalPreview();

            FindViewById<TextView>(Resource.Id.ipQ720).Click += (s, e) => SelectQuality(720);
            FindViewById<TextView>(Resource.Id.ipQ1080).Click += (s, e) => SelectQuality(1080);
            FindViewById<TextView>(Resource.Id.ipFacing).Click += (s, e) => ToggleFacing();
            FindViewById<TextView>(Resource.Id.ipSrcCamera).Click += (s, e) => SelectSource(false);
            FindViewById<TextView>(Resource.Id.ipSrcScreen).Click += (s, e) => SelectSource(true);
            FindViewById<TextView>(Resource.Id.ipShare).Click += (s, e) => ToggleShare();

            _disc = new IpCameraDiscoverer();
            _disc.OnCamerasChanged += list => PostUi(() => Repopulate(list));

            RegisterResultReceiver();

            // 恢复现场：若共享仍在运行（例如旋转后重建了本页），按实际共享来源回填选中态
            var srvNow = IpCameraServer.Instance;
            _screenMode = srvNow.IsRunning && srvNow.Source == ShareSource.Screen;
            if (srvNow.IsRunning && srvNow.Source == ShareSource.Camera)
            {
                _front = srvNow.Front;
                _quality = Math.Min(srvNow.Width, srvNow.Height) > 720 ? 1080 : 720;
            }

            // 从聊天页「+」直接进来时可以指定来源（共享摄像头 / 共享屏幕）
            if (!srvNow.IsRunning && Intent != null && Intent.HasExtra("screen"))
            {
                _screenMode = Intent.GetBooleanExtra("screen", false);
            }

            SelectQuality(_quality, false);
            ApplySourceUi(_screenMode);
            SyncShareUi();

            // 从「共享屏幕」进来的，直接把授权流程走起来，少一次点击
            if (!srvNow.IsRunning && _screenMode)
            {
                new Handler(Looper.MainLooper).PostDelayed(() =>
                {
                    try { if (!_destroyed && _resumed && !IpCameraServer.Instance.IsRunning && _screenMode) ToggleShare(); } catch { }
                }, 350);
            }
        }

        protected override void OnResume()
        {
            base.OnResume();
            _resumed = true;
            try { _disc.Start(); } catch (Exception ex) { L10n.Toast(this, L10n.T("嗅探启动失败：") + ex.Message, ToastLength.Short).Show(); }
            EnsureLocalPreviewView();
            SyncShareUi();
            // 共享中时刷新状态（自适应切档后分辨率/码率会实时变化）
            _uiTimer = new System.Threading.Timer(_ =>
            {
                PostUi(SyncShareUi);
            }, null, 1200, 1500);
        }

        public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
        {
            base.OnConfigurationChanged(newConfig);
            if (_previewFullscreen) ApplyPreviewFullscreenBars();
            if (_previewTextureView != null) _previewTextureView.Post(ApplyPreviewTransform);
        }

        protected override void OnThemeChanged()
        {
            base.OnThemeChanged();
            if (!_previewFullscreen || Window?.DecorView == null) return;
            // BaseActivity 已应用新主题；退出全屏时恢复新主题的系统栏状态。
            _previewSystemUiVisibility = Window.DecorView.SystemUiVisibility;
            ApplyPreviewFullscreenBars();
        }

        public override void OnBackPressed()
        {
            if (_previewFullscreen)
            {
                ExitPreviewFullscreen();
                return;
            }
            base.OnBackPressed();
        }

        protected override void OnPause()
        {
            _resumed = false;
            try { HideLocalPreview(); } catch { }
            try { _disc.Stop(); } catch { }
            try { _uiTimer?.Dispose(); } catch { }
            _uiTimer = null;
            base.OnPause();
        }

        protected override void OnDestroy()
        {
            _destroyed = true;
            _resumed = false;
            try { _disc.Stop(); } catch { }
            try { HideLocalPreview(); } catch { }
            UnregisterResultReceiver();
            base.OnDestroy();
        }

        public void OnSurfaceTextureAvailable(Android.Graphics.SurfaceTexture texture, int width, int height)
        {
            if (_screenMode || _previewFrame == null) return;
            _previewTexture = texture;
            try
            {
                var srv = IpCameraServer.Instance;
                bool camera = !_startPending && srv.IsRunning && srv.Source == ShareSource.Camera;
                _previewWidth = camera && srv.Width > 0 ? srv.Width : (_quality == 1080 ? 1920 : 1280);
                _previewHeight = camera && srv.Height > 0 ? srv.Height : (_quality == 1080 ? 1080 : 720);
                var previewSize = IpCameraServer.SelectCaptureSize(this, _front, _previewWidth, _previewHeight);
                if (previewSize != null) { _previewWidth = previewSize.Width; _previewHeight = previewSize.Height; }
                texture.SetDefaultBufferSize(_previewWidth, _previewHeight);
                var surface = new Surface(texture);
                lock (_previewResourceLock)
                {
                    _previewSurface = surface;
                    srv.SetPreviewSurface(surface);
                }
                ApplyPreviewTransform();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("IpCamAct", "绑定本机预览失败：" + ex.Message);
                if (_previewHint != null) _previewHint.Text = L10n.T("本机预览不可用");
            }
        }

        public void OnSurfaceTextureSizeChanged(Android.Graphics.SurfaceTexture texture, int width, int height)
        {
            ApplyPreviewTransform();
        }

        public bool OnSurfaceTextureDestroyed(Android.Graphics.SurfaceTexture texture)
        {
            Surface surface;
            lock (_previewResourceLock)
            {
                surface = ReferenceEquals(_previewTexture, texture) ? _previewSurface : null;
                if (ReferenceEquals(_previewTexture, texture))
                {
                    _previewSurface = null;
                    _previewTexture = null;
                }
            }
            if (surface != null)
                DetachPreviewResources(surface, texture, _previewTextureView, false);
            else if (!_previewDetachPending)
            {
                try { texture.Release(); } catch { }
            }
            return false;
        }

        public void OnSurfaceTextureUpdated(Android.Graphics.SurfaceTexture texture) { }

        private void EnsureLocalPreviewView()
        {
            if (_screenMode || !_resumed || _destroyed || _startPending || _previewFrame == null || _previewDetachPending || _previewRelocating) return;
            _previewFrame.Visibility = ViewStates.Visible;
            if (_previewTextureView == null)
            {
                _previewTextureView = new TextureView(this)
                {
                    SurfaceTextureListener = this
                };
                _previewTextureView.Click += (s, e) => TogglePreviewFullscreen();
                _previewFrame.AddView(_previewTextureView, 0, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            }
        }

        /// <summary>全屏仍复用共享采集；重挂容器时等待旧面安全解绑后再建预览，不另开相机。</summary>
        private void TogglePreviewFullscreen()
        {
            if (_previewFullscreen) { ExitPreviewFullscreen(); return; }
            var srv = IpCameraServer.Instance;
            if (_screenMode || !_resumed || _destroyed || IsShareBusy || !srv.IsRunning || srv.Source != ShareSource.Camera) return;
            var parent = _previewFrame?.Parent as ViewGroup;
            var content = FindViewById<FrameLayout>(Android.Resource.Id.Content);
            if (parent == null || content == null || _previewParent != null || Window?.DecorView == null) return;

            _previewParent = parent;
            _previewParentIndex = parent.IndexOfChild(_previewFrame);
            _previewLayoutParams = _previewFrame.LayoutParameters;
            _previewSystemUiVisibility = Window.DecorView.SystemUiVisibility;
            _previewWasWindowFullscreen = (Window.Attributes.Flags & WindowManagerFlags.Fullscreen) != 0;
            _previewFullscreen = true;
            _previewRelocating = true;
            try
            {
                PreparePreviewRelocation();
                parent.RemoveView(_previewFrame);
                content.AddView(_previewFrame, new FrameLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
                _previewFrame.Visibility = ViewStates.Visible;
                ApplyPreviewFullscreenBars();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("IpCamAct", "切换本机预览全屏失败：" + ex.Message);
                ExitPreviewFullscreen(false);
            }
            finally
            {
                _previewRelocating = false;
                EnsureLocalPreviewView();
                _previewTextureView?.Post(ApplyPreviewTransform);
            }
        }

        private void ApplyPreviewFullscreenBars()
        {
            if (!_previewFullscreen || Window?.DecorView == null) return;
            Window.AddFlags(WindowManagerFlags.Fullscreen);
            Window.DecorView.SystemUiVisibility = (StatusBarVisibility)((int)_previewSystemUiVisibility
                | (int)(SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky
                    | SystemUiFlags.LayoutStable | SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation));
        }

        private void ExitPreviewFullscreen(bool restorePreview = true)
        {
            if (_previewParent == null) return;
            _previewRelocating = true;
            try
            {
                PreparePreviewRelocation();
                var parent = _previewFrame.Parent as ViewGroup;
                if (!ReferenceEquals(parent, _previewParent))
                {
                    parent?.RemoveView(_previewFrame);
                    _previewParent.AddView(_previewFrame, Math.Max(0, Math.Min(_previewParentIndex, _previewParent.ChildCount)),
                        _previewLayoutParams);
                }
                else _previewFrame.LayoutParameters = _previewLayoutParams;
                _previewParent = null;
                _previewLayoutParams = null;
            }
            catch (Exception ex)
            {
                // 保留原父容器，生命周期退出时仍可再次尝试恢复。
                Android.Util.Log.Warn("IpCamAct", "恢复本机预览容器失败：" + ex.Message);
            }
            finally
            {
                _previewFullscreen = false;
                try
                {
                    if (!_previewWasWindowFullscreen) Window?.ClearFlags(WindowManagerFlags.Fullscreen);
                    if (Window?.DecorView != null) Window.DecorView.SystemUiVisibility = _previewSystemUiVisibility;
                }
                catch { }
                _previewRelocating = false;
                if (restorePreview) EnsureLocalPreviewView();
                _previewTextureView?.Post(ApplyPreviewTransform);
            }
        }

        private void PreparePreviewRelocation()
        {
            HideLocalPreview(false);
            // 旧 TextureView 不随容器重新附着，避免解绑回调到达前生成并绑定第二个预览面。
            // 保留监听器，使销毁回调返回 false；底层纹理由已有安全解绑回调统一释放。
            if (_previewDetachPending && _previewTextureView?.Parent != null)
                _previewFrame.RemoveView(_previewTextureView);
        }

        private void HideLocalPreview(bool restoreFullscreen = true)
        {
            if (restoreFullscreen) ExitPreviewFullscreen(false);
            if (_previewFrame != null) _previewFrame.Visibility = ViewStates.Gone;
            if (_previewDetachPending) return;

            Surface surface;
            Android.Graphics.SurfaceTexture texture;
            var view = _previewTextureView;
            lock (_previewResourceLock)
            {
                surface = _previewSurface;
                texture = _previewTexture;
                _previewSurface = null;
                _previewTexture = null;
            }
            if (surface != null || texture != null)
                DetachPreviewResources(surface, texture, view, true);
            else if (view != null)
                RemovePreviewView(view);
        }

        private void DetachPreviewResources(Surface surface, Android.Graphics.SurfaceTexture texture,
            TextureView view, bool removeView)
        {
            _previewDetachPending = true;
            Action release = () =>
            {
                Action finish = () =>
                {
                    try { surface?.Release(); } catch { }
                    try { texture?.Release(); } catch { }
                    if (removeView && view != null) RemovePreviewView(view);
                    _previewDetachPending = false;
                    if (!_screenMode && removeView) EnsureLocalPreviewView();
                };
                try { RunOnUiThread(finish); }
                catch { finish(); }
            };

            if (surface == null)
            {
                release();
                return;
            }
            try { IpCameraServer.Instance.DetachPreviewSurface(surface, release); }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("IpCamAct", "解绑本机预览失败：" + ex.Message);
                // Server 仍可能引用该面，不能在未确认解绑时释放底层 SurfaceTexture。
                _previewDetachPending = false;
            }
        }

        private void RemovePreviewView(TextureView view)
        {
            try { view.SurfaceTextureListener = null; } catch { }
            try { _previewFrame?.RemoveView(view); } catch { }
            if (ReferenceEquals(_previewTextureView, view)) _previewTextureView = null;
        }

        private void ApplyPreviewTransform()
        {
            var view = _previewTextureView;
            if (view == null || view.Width <= 0 || view.Height <= 0 || _screenMode) return;
            int w = _previewWidth > 0 ? _previewWidth : (_quality == 1080 ? 1920 : 1280);
            int h = _previewHeight > 0 ? _previewHeight : (_quality == 1080 ? 1080 : 720);
            int rotation = PreviewRotation();
            bool swap = rotation == 90 || rotation == 270;
            int frameWidth = _previewFrame?.Width ?? 0;
            if (!_previewFullscreen && frameWidth > 0)
            {
                int frameHeight = (int)Math.Round(frameWidth * (double)(swap ? w : h) / (swap ? h : w));
                frameHeight = Math.Max(Dp(120), Math.Min(Dp(420), frameHeight));
                var layout = _previewFrame.LayoutParameters;
                if (layout.Height != frameHeight)
                {
                    layout.Height = frameHeight;
                    _previewFrame.LayoutParameters = layout;
                }
            }
            float vw = view.Width, vh = view.Height;
            float scale = Math.Min(vw / (swap ? h : w), vh / (swap ? w : h));
            double radians = rotation * Math.PI / 180.0;
            float cos = (float)Math.Cos(radians), sin = (float)Math.Sin(radians);
            // TextureView 默认先把缓冲区拉伸到视图大小；矩阵先撤销该拉伸，再旋转和等比缩放。
            float a = scale * cos * w / vw, b = -scale * sin * h / vh;
            float c = scale * sin * w / vw, d = scale * cos * h / vh;
            if (_front) { a = -a; b = -b; }
            using (var matrix = new Android.Graphics.Matrix())
            {
                matrix.SetValues(new[]
                {
                    a, b, vw / 2f - a * vw / 2f - b * vh / 2f,
                    c, d, vh / 2f - c * vw / 2f - d * vh / 2f,
                    0f, 0f, 1f
                });
                view.SetTransform(matrix);
            }
        }

        private int PreviewRotation()
        {
            if (_sensorOrientation < 0 || _sensorFront != _front)
            {
                _sensorFront = _front;
                _sensorOrientation = _front ? 270 : 90;
                try
                {
                    var manager = GetSystemService(Context.CameraService) as Android.Hardware.Camera2.CameraManager;
                    if (manager != null)
                    {
                        int want = (int)(_front ? Android.Hardware.Camera2.LensFacing.Front : Android.Hardware.Camera2.LensFacing.Back);
                        foreach (string id in manager.GetCameraIdList())
                        {
                            var characteristics = manager.GetCameraCharacteristics(id);
                            var facing = characteristics.Get(Android.Hardware.Camera2.CameraCharacteristics.LensFacing) as Java.Lang.Integer;
                            if (facing == null || facing.IntValue() != want) continue;
                            var orientation = characteristics.Get(Android.Hardware.Camera2.CameraCharacteristics.SensorOrientation) as Java.Lang.Integer;
                            if (orientation != null) _sensorOrientation = orientation.IntValue();
                            break;
                        }
                    }
                }
                catch { }
            }
            int display = (int)WindowManager.DefaultDisplay.Rotation * 90;
            return _front ? (_sensorOrientation + display) % 360 : (_sensorOrientation - display + 360) % 360;
        }

        /* ---------------- 共享来源 / 画质 ---------------- */

        private void SelectSource(bool screen)
        {
            if (screen == _screenMode || IsShareBusy) return;
            var srv = IpCameraServer.Instance;
            bool wasRunning = srv.IsRunning;
            bool wasScreen = wasRunning && srv.Source == ShareSource.Screen;
            ApplySourceUi(screen);
            if (!wasRunning) { SyncShareUi(); return; }

            _startPending = true;
            _busyMessage = L10n.T("正在切换共享来源…");
            SyncShareUi();
            new Thread(() =>
            {
                try { srv.Stop(); } catch (Exception ex) { Android.Util.Log.Warn("IpCamAct", ex.Message); }
                try { StopService(new Intent(this, wasScreen ? typeof(ScreenCastService) : typeof(CameraShareService))); } catch { }
                PostUi(() =>
                {
                    _startPending = false;
                    if (!screen) StartCameraShare();
                    else L10n.Toast(this, L10n.T("已切换为屏幕共享，点「开始共享」后授权即可"), ToastLength.Short).Show();
                    SyncShareUi();
                });
            }) { IsBackground = true, Name = "share-source" }.Start();
        }

        /// <summary>更新来源选择，并保证屏幕共享不会继续持有本机摄像头预览目标。</summary>
        private void ApplySourceUi(bool screen)
        {
            _screenMode = screen;

            var c = FindViewById<TextView>(Resource.Id.ipSrcCamera);
            var s = FindViewById<TextView>(Resource.Id.ipSrcScreen);
            c.SetBackgroundResource(screen ? Resource.Drawable.chip_normal : Resource.Drawable.chip_active);
            c.SetTextColor(Color(screen ? 0xFF8E8E93 : 0xFF007AFF));
            s.SetBackgroundResource(screen ? Resource.Drawable.chip_active : Resource.Drawable.chip_normal);
            s.SetTextColor(Color(screen ? 0xFF007AFF : 0xFF8E8E93));

            FindViewById<TextView>(Resource.Id.ipFacing).Visibility = screen ? ViewStates.Gone : ViewStates.Visible;
            FindViewById<TextView>(Resource.Id.ipFacingLabel).Visibility = screen ? ViewStates.Gone : ViewStates.Visible;
            FindViewById<TextView>(Resource.Id.ipFacing).Text = _front ? L10n.T("前置摄像头") : L10n.T("后置摄像头");
            if (screen)
            {
                HideLocalPreview();
                if (_previewAction != null) _previewAction.Visibility = ViewStates.Gone;
            }
            else
            {
                if (_previewAction != null) _previewAction.Visibility = ViewStates.Visible;
                EnsureLocalPreviewView();
            }
        }

        private void SelectQuality(int q) => SelectQuality(q, true);

        private void SelectQuality(int q, bool applyNow)
        {
            if (applyNow && (_pendingStart || _startPending || _projectionPending)) return;
            _quality = q;
            var c720 = FindViewById<TextView>(Resource.Id.ipQ720);
            var c1080 = FindViewById<TextView>(Resource.Id.ipQ1080);
            bool hi = q == 1080;
            c720.SetBackgroundResource(hi ? Resource.Drawable.chip_normal : Resource.Drawable.chip_active);
            c720.SetTextColor(Color(hi ? 0xFF8E8E93 : 0xFF007AFF));
            c1080.SetBackgroundResource(hi ? Resource.Drawable.chip_active : Resource.Drawable.chip_normal);
            c1080.SetTextColor(Color(hi ? 0xFF007AFF : 0xFF8E8E93));

            if (!applyNow) return;
            var srv = IpCameraServer.Instance;
            if (srv.IsRunning)
            {
                // 摄像头必须重新选择设备支持的采集尺寸和码率；只改阶梯上限不能从 720p 升到 1080p。
                // 屏幕则必须保留当前投影和一次性授权，走原地换编码 Surface 的路径。
                if (srv.Source == ShareSource.Camera) RestartShare();
                else QueueQualityChange(q);
            }
        }

        private void QueueQualityChange(int quality)
        {
            lock (_qualityLock)
            {
                _queuedQuality = quality;
                if (_qualityWorker) return;
                _qualityWorker = true;
            }
            SyncShareUi();

            new Thread(() =>
            {
                string error = null;
                while (true)
                {
                    int next;
                    lock (_qualityLock) next = _queuedQuality;
                    try { IpCameraServer.Instance.SetQuality(next); }
                    catch (Exception ex) { error = ex.Message; }
                    lock (_qualityLock)
                    {
                        if (next == _queuedQuality)
                        {
                            _qualityWorker = false;
                            break;
                        }
                    }
                }
                PostUi(() =>
                {
                    ApplyPreviewTransform();
                    SyncShareUi();
                    if (!string.IsNullOrEmpty(error))
                        L10n.Toast(this, L10n.T("切换画质失败：") + error, ToastLength.Long).Show();
                });
            }) { IsBackground = true, Name = "cam-quality" }.Start();
        }

        private void ToggleFacing()
        {
            if (IsShareBusy || _screenMode) return;
            _front = !_front;
            FindViewById<TextView>(Resource.Id.ipFacing).Text = _front ? L10n.T("前置摄像头") : L10n.T("后置摄像头");
            if (IpCameraServer.Instance.IsRunning) RestartShare();
            else ApplyPreviewTransform();
        }

        private void RestartShare()
        {
            if (_startPending || _projectionPending || _screenMode) return;
            var srv = IpCameraServer.Instance;
            if (!srv.IsRunning || srv.Source != ShareSource.Camera) return;
            HideLocalPreview();
            StartServer(true);
        }

        /* ---------------- 开始 / 停止共享 ---------------- */

        private void ToggleShare()
        {
            if (IsShareBusy) return;
            var srv = IpCameraServer.Instance;
            if (srv.IsRunning)
            {
                StopShare();
                return;
            }
            if (_screenMode) { RequestProjection(); return; }
            StartCameraShare();
        }

        private void StopShare()
        {
            if (IsShareBusy) return;
            _startPending = true;
            _busyMessage = L10n.T("正在停止共享…");
            SyncShareUi();
            new Thread(() =>
            {
                try { IpCameraServer.Instance.Stop(); } catch { }
                try { StopService(new Intent(this, typeof(ScreenCastService))); } catch { }
                try { StopService(new Intent(this, typeof(CameraShareService))); } catch { }
                PostUi(() =>
                {
                    _startPending = false;
                    SyncShareUi();
                    L10n.Toast(this, L10n.T("已停止共享"), ToastLength.Short).Show();
                });
            }) { IsBackground = true, Name = "share-stop" }.Start();
        }

        /// <summary>
        /// 共享启动成功后，把「用什么地址看」一次性讲清楚：网页 / 播放器 / 状态接口，
        /// 全部挂在同一个端口上，只有路径不同。
        /// </summary>
        private void ShowShareReady(bool screen)
        {
            var ip = DeviceStatus.Ip;
            int port = IpCameraServer.Instance.UsedHttpPort;
            var web = "http://" + ip + ":" + port + "/cam";
            var https = WebServer.HttpsRunning ? WebServer.HttpsBaseUrl + "/cam/" : "";
            var msg = (screen ? L10n.T("屏幕") : L10n.T("摄像头")) + L10n.T("共享已开始\n\n")
                    + L10n.T("① 浏览器观看（手机 / 电脑都行）\n") + web + "\n\n"
                    + L10n.T("② VLC / PotPlayer / ffplay 直接播放\n")
                    + L10n.T("低延迟：") + web + "/live.ts\n"
                    + L10n.T("裸  流：") + web + "/stream.h264\n\n"
                    + L10n.T("③ 状态信息\n") + web + "/info\n\n"
                    + (string.IsNullOrEmpty(https) ? "" :
                        L10n.T("④ 超低延迟网页（约 150ms，逐帧直推）\n") + https
                        + L10n.T("\n   自签名证书，首次需点「高级 → 继续访问」\n\n"))
                    + L10n.T("所有网页服务共用一个端口。", "All web services share one port.");

            L10n.Dialog(this)
                .SetTitle(L10n.T("共享已开始"))
                .SetMessage(msg)
                .SetPositiveButton(L10n.T("复制网页地址"), (s, e) =>
                {
                    try
                    {
                        var cm = (Android.Content.ClipboardManager)GetSystemService(ClipboardService);
                        cm.Text = web;
                        L10n.Toast(this, L10n.T("已复制：") + web, ToastLength.Short).Show();
                    }
                    catch { }
                })
                .SetNeutralButton(L10n.T("本机预览"), (s, e) => OpenLocalPreview())
                .SetNegativeButton(L10n.T("关闭"), (s, e) => { })
                .Show();
        }

        private void StartCameraShare()
        {
            if (IsShareBusy || _screenMode) return;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.M &&
                CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
            {
                _pendingStart = true;
                SyncShareUi();
                RequestPermissions(new[] { Android.Manifest.Permission.Camera }, ReqCamera);
                return;
            }
            StartServer();
        }

        private void StartServer(bool restart = false)
        {
            if (_startPending || _projectionPending || _screenMode) return;
            _startPending = true;
            _showCameraReady = !restart;
            _cameraRequestId = CameraShareService.CreateRequestId();
            _busyMessage = restart ? L10n.T("正在切换摄像头…") : L10n.T("正在启动共享…");
            SyncShareUi();
            try
            {
                var settings = ScreenShareSettings.Instance(this);
                settings.LogEffective("IpCameraActivity.StartServer");
                BindCurrentPreview();
                var i = new Intent(this, typeof(CameraShareService));
                i.SetAction(CameraShareService.ActionStart);
                i.PutExtra(CameraShareService.ExtraRequestId, _cameraRequestId);
                i.PutExtra(CameraShareService.ExtraFront, _front);
                i.PutExtra(CameraShareService.ExtraWidth, _quality == 1080 ? 1920 : 1280);
                i.PutExtra(CameraShareService.ExtraHeight, _quality == 1080 ? 1080 : 720);
                i.PutExtra(CameraShareService.ExtraFps, settings.MaxFps);
                i.PutExtra(CameraShareService.ExtraBitrate, _quality == 1080 ? 8_000_000 : 4_000_000);
                i.PutExtra(CameraShareService.ExtraRestart, restart);
                if (Build.VERSION.SdkInt >= BuildVersionCodes.O) StartForegroundService(i);
                else StartService(i);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("IpCamAct", "摄像头前台服务启动失败：" + ex.Message);
                OnCameraStartResult(_cameraRequestId, false, ex.Message);
            }
        }

        /// <summary>向系统申请屏幕录制授权（授权 token 一次性，每次共享都要重新点同意）。</summary>
        private void RequestProjection()
        {
            if (IsShareBusy || !_screenMode) return;
            try
            {
                var mgr = (MediaProjectionManager)GetSystemService(Context.MediaProjectionService);
                if (mgr == null) { L10n.Toast(this, L10n.T("系统不支持屏幕录制"), ToastLength.Long).Show(); return; }
                _projectionPending = true;
                SyncShareUi();
                StartActivityForResult(mgr.CreateScreenCaptureIntent(), ReqProjection);
            }
            catch (Exception ex)
            {
                _projectionPending = false;
                SyncShareUi();
                L10n.Toast(this, L10n.T("申请屏幕录制失败：") + ex.Message, ToastLength.Long).Show();
            }
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode != ReqProjection) return;
            _projectionPending = false;

            if (resultCode != Result.Ok || data == null)
            {
                // 明确日志：授权被拒/数据丢失时便于定位，不再只弹一个 Toast。
                Android.Util.Log.Warn("IpCamAct", "屏幕录制授权无效 resultCode=" + resultCode + " data=" + (data != null));
                L10n.Toast(this, L10n.T("未授权屏幕录制，无法共享屏幕"), ToastLength.Short).Show();
                SyncShareUi();
                return;
            }
            StartScreenService((int)resultCode, data);
        }

        private void StartScreenService(int rc, Intent data)
        {
            if (_startPending || !_screenMode) return;
            _startPending = true;
            _busyMessage = L10n.T("正在启动屏幕共享…");
            HideLocalPreview();
            SyncShareUi();
            var s = ScreenShareSettings.Instance(this);
            int shortSide = _quality;
            int fps = s.MaxFps;
            int br = _quality == 1080 ? 8_000_000 : 4_000_000;
            s.LogEffective("IpCameraActivity.StartScreenService");

            try
            {
                // 先 FGS 再拿投影：把一次性授权结果正确保存/复用（ScreenCastService 侧备份）。
                ScreenCastService.SetPendingAuth(rc, data, shortSide, fps, br);
                var i = new Intent(this, typeof(ScreenCastService));
                i.SetAction(ScreenCastService.ActionStart);
                i.PutExtra(ScreenCastService.ExtraResultCode, rc);
                i.PutExtra(ScreenCastService.ExtraData, data);
                i.PutExtra(ScreenCastService.ExtraShort, shortSide);
                i.PutExtra(ScreenCastService.ExtraFps, fps);
                i.PutExtra(ScreenCastService.ExtraBitrate, br);

                if (Build.VERSION.SdkInt >= BuildVersionCodes.O) StartForegroundService(i);
                else StartService(i);

                L10n.Toast(this, L10n.T("正在启动屏幕共享…"), ToastLength.Short).Show();
            }
            catch (Exception ex)
            {
                _startPending = false;
                SyncShareUi();
                Android.Util.Log.Error("IpCamAct", "屏幕共享服务启动失败：" + ex.Message);
                L10n.Toast(this, L10n.T("启动屏幕共享失败：") + ex.Message, ToastLength.Long).Show();
            }
        }

        /* ---------------- 启动结果广播 ---------------- */

        private void RegisterResultReceiver()
        {
            // 两种采集都由前台服务启动，以同进程事件异步回报，避开动态广播的版本差异。
            CameraShareService.StartResult -= OnCameraStartResult;
            CameraShareService.StartResult += OnCameraStartResult;
            IpCameraServer.ScreenStartResult -= OnScreenStartResult;
            IpCameraServer.ScreenStartResult += OnScreenStartResult;
        }

        private void UnregisterResultReceiver()
        {
            CameraShareService.StartResult -= OnCameraStartResult;
            IpCameraServer.ScreenStartResult -= OnScreenStartResult;
        }

        private void OnCameraStartResult(long requestId, bool ok, string msg)
        {
            PostUi(() =>
            {
                if (requestId == 0 || requestId != _cameraRequestId) return;
                _cameraRequestId = 0;
                _startPending = false;
                var srv = IpCameraServer.Instance;
                if (ok && srv.IsRunning && srv.Source == ShareSource.Camera)
                {
                    ApplyPreviewTransform();
                    if (_showCameraReady && _resumed && !IsFinishing) ShowShareReady(false);
                }
                else L10n.Toast(this, L10n.T("共享失败：") + (msg ?? srv.LastError ?? L10n.T("未知")), ToastLength.Long).Show();
                SyncShareUi();
            });
        }

        private void OnScreenStartResult(bool ok, string msg) => OnCastResult(ok, msg);

        internal void OnCastResult(bool ok, string msg)
        {
            PostUi(() =>
            {
                if (!_screenMode || _cameraRequestId != 0) return;
                _startPending = false;
                if (ok)
                {
                    if (_resumed && !IsFinishing) ShowShareReady(true);
                }
                else L10n.Toast(this, L10n.T("屏幕共享失败：") + (string.IsNullOrEmpty(msg) ? L10n.T("未知原因") : msg)
                    + L10n.T("\n授权 token 一次性，请重新点「开始共享」授权后重试"), ToastLength.Long).Show();
                SyncShareUi();
            });
        }

        /* ---------------- 状态栏 ---------------- */

        private void SyncShareUi()
        {
            if (_destroyed) return;
            var srv = IpCameraServer.Instance;
            bool busy = IsShareBusy;
            bool running = !_startPending && srv.IsRunning;
            bool camera = running && srv.Source == ShareSource.Camera;
            if (_previewFullscreen && !camera) ExitPreviewFullscreen();
            string src = srv.Source == ShareSource.Screen ? L10n.T("屏幕") : L10n.T("摄像头");
            _status.Text = _startPending ? (_busyMessage ?? L10n.T("正在启动共享…"))
                : (_pendingStart || _projectionPending) ? L10n.T("等待系统授权…")
                : running ? L10n.T("共享中 · ") + src + " · " + srv.Width + "x" + srv.Height
                    + " · " + (srv.Bitrate / 1000) + L10n.T(" kbps · 查看 ") + srv.ViewerCount
                : L10n.T("未共享 · 点右侧按钮开始");
            var share = FindViewById<TextView>(Resource.Id.ipShare);
            share.Text = busy ? L10n.T("请稍候…") : running ? L10n.T("停止共享") : L10n.T("开始共享");
            SetControlEnabled(share, !busy);
            SetControlEnabled(FindViewById<TextView>(Resource.Id.ipSrcCamera), !busy);
            SetControlEnabled(FindViewById<TextView>(Resource.Id.ipSrcScreen), !busy);
            SetControlEnabled(FindViewById<TextView>(Resource.Id.ipFacing), !busy);
            bool allowQuality = !_pendingStart && !_startPending && !_projectionPending;
            SetControlEnabled(FindViewById<TextView>(Resource.Id.ipQ720), allowQuality);
            SetControlEnabled(FindViewById<TextView>(Resource.Id.ipQ1080), allowQuality);

            var pc = FindViewById<TextView>(Resource.Id.ipPc);
            if (pc != null)
            {
                var url = srv.LocalUrl.TrimEnd('/');
                pc.Text = running
                    ? L10n.T("浏览器观看（手机 / 电脑）\n") + url
                      + L10n.T("\n\n播放器直接播（VLC / PotPlayer / ffplay）\n低延迟：") + url + "/live.ts"
                      + L10n.T("\n裸流：") + url + "/stream.h264"
                    : L10n.T("开启后这里会显示访问地址。网页服务共用一个端口。",
                             "The address appears here after sharing starts. Web services share one port.");
            }
            if (_previewAction != null)
            {
                var row = _previewAction.Parent as View;
                if (row != null) row.Visibility = camera ? ViewStates.Visible : ViewStates.Gone;
            }
            if (_previewHint != null)
                _previewHint.Visibility = camera ? ViewStates.Gone : ViewStates.Visible;
            if (!_screenMode)
            {
                EnsureLocalPreviewView();
                if (camera && !_startPending) _front = srv.Front;
                ApplyPreviewTransform();
            }
            try
            {
                if (running) Window.AddFlags(WindowManagerFlags.KeepScreenOn);
                else Window.ClearFlags(WindowManagerFlags.KeepScreenOn);
            }
            catch { }
        }

        private static void SetControlEnabled(View view, bool enabled)
        {
            if (view == null) return;
            view.Enabled = enabled;
            view.Alpha = enabled ? 1f : 0.5f;
        }

        /// <summary>摄像头直接放大同路原生预览；屏幕共享保留本机 HTTP 流查看。</summary>
        private void OpenLocalPreview()
        {
            var srv = IpCameraServer.Instance;
            if (!srv.IsRunning) return;
            if (!_screenMode && srv.Source == ShareSource.Camera)
            {
                if (!_previewFullscreen) TogglePreviewFullscreen();
                return;
            }
            var intent = new Intent(this, typeof(CameraViewActivity));
            intent.PutExtra("ip", DeviceStatus.Ip);
            intent.PutExtra("port", srv.UsedHttpPort);
            intent.PutExtra("rot", srv.Rotation);
            intent.PutExtra("name", DeviceStatus.DeviceName + L10n.T("（本机）"));
            intent.PutExtra("w", srv.Width);
            intent.PutExtra("h", srv.Height);
            StartActivity(intent);
        }

        /* ---------------- 局域网发现列表 ---------------- */

        private void Repopulate(List<CameraInfo> list)
        {
            _camList.RemoveAllViews();
            if (list == null || list.Count == 0)
            {
                _empty.Visibility = ViewStates.Visible;
                return;
            }
            _empty.Visibility = ViewStates.Gone;

            for (int i = 0; i < list.Count; i++)
            {
                var cam = list[i];
                if (i > 0) _camList.AddView(Divider());

                var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));
                row.SetMinimumHeight(Dp(52));

                var box = new FrameLayout(this);
                box.Background = RoundBg(unchecked((int)0xFFEAF6FE), 11);
                box.LayoutParameters = new LinearLayout.LayoutParams(Dp(38), Dp(38));
                var ic = new IconView(this, cam.IsScreen ? IconKind.Screen : IconKind.Camera)
                {
                    IconColor = unchecked((int)0xFF007AFF)
                };
                box.AddView(ic, new FrameLayout.LayoutParams(Dp(22), Dp(22)) { Gravity = GravityFlags.Center });
                row.AddView(box);

                var col = new LinearLayout(this) { Orientation = Orientation.Vertical };
                col.SetPadding(Dp(12), 0, Dp(6), 0);
                col.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);

                var t1 = new TextView(this) { Text = cam.Name, TextSize = 16 };
                t1.SetTextColor(Color(0xFF111111));
                col.AddView(t1);

                var t2 = new TextView(this)
                {
                    Text = (cam.IsScreen ? L10n.T("屏幕共享 · ") : "") + cam.Ip + " · " + cam.Width + "x" + cam.Height
                           + " · " + cam.Fps + "fps" + (cam.AgeSec <= 2 ? "" : L10n.T(" · 信号弱")),
                    TextSize = 13
                };
                t2.SetTextColor(Color(0xFF8E9099));
                t2.SetPadding(0, Dp(3), 0, 0);
                col.AddView(t2);
                row.AddView(col);

                var chev = new IconView(this, IconKind.ChevronRight)
                {
                    IconColor = unchecked((int)0xFFC7C9CE),
                    Thickness = 1.5f
                };
                row.AddView(chev, new LinearLayout.LayoutParams(Dp(18), Dp(18)));

                row.Click += (s, e) => OpenViewer(cam);
                _camList.AddView(row);
            }
        }

        private View Divider()
        {
            var v = new View(this);
            v.SetBackgroundColor(Color(0xFFEEEEF1));
            var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 1);
            lp.LeftMargin = Dp(62);
            v.LayoutParameters = lp;
            return v;
        }

        private Android.Graphics.Drawables.GradientDrawable RoundBg(long color, int radiusDp)
        {
            var d = new Android.Graphics.Drawables.GradientDrawable();
            d.SetColor((int)color);
            d.SetCornerRadius(Dp(radiusDp));
            return d;
        }

        private void OpenViewer(CameraInfo cam)
        {
            var intent = new Intent(this, typeof(CameraViewActivity));
            intent.PutExtra("ip", cam.Ip);
            intent.PutExtra("port", cam.Port);
            intent.PutExtra("rot", cam.Rotation);
            intent.PutExtra("name", cam.Name);
            intent.PutExtra("w", cam.Width);
            intent.PutExtra("h", cam.Height);
            intent.PutExtra("kind", cam.IsScreen ? "screen" : "camera");
            StartActivity(intent);
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Android.Content.PM.Permission[] grantResults)
        {
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
            if (requestCode != ReqCamera) return;
            bool shouldStart = _pendingStart;
            _pendingStart = false;
            bool granted = grantResults != null && grantResults.Length > 0 && grantResults[0] == Permission.Granted;
            if (granted && shouldStart && !_screenMode) StartServer();
            else if (!granted) L10n.Toast(this, L10n.T("需要摄像头权限才能共享"), ToastLength.Short).Show();
            SyncShareUi();
        }

        private static Android.Graphics.Color Color(uint argb) => new Android.Graphics.Color(unchecked((int)argb));

        private int Dp(int v) => IosStyle.Dp(this, v);
    }
}
