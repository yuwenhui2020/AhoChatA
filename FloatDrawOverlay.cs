using System;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;

namespace AhoChatA
{
    /// <summary>
    /// 悬浮窗内嵌的「屏幕标注」浮层 —— 与 ScreenDrawService 完全不同：
    ///   · 无背景色遮罩：画布是一张透明位图，直接叠在真实屏幕画面上标注，
    ///     橡皮擦用 PorterDuff.Clear 擦成透明，露出下面的真实画面；
    ///   · 不共享：不启动 DrawShareServer / ShareCastServer / 网页直播，纯本机标注；
    ///   · 方向工具环：由悬浮窗图标短拖唤出，按拖动方向把「悬浮窗 / 画笔 / 橡皮擦 /
    ///     颜色 / 垃圾桶」五个光秃秃的圆形图标排到图标四周，拖选松手即选中。
    ///
    /// 维护两个独立 WindowManager 窗口：
    ///   1) 标注画布（全屏透明，接收触摸绘制）—— 仅标注态存在；
    ///   2) 工具环（全屏透明、NotTouchModal，不拦截触摸）—— 仅拖选态存在。
    /// 不显示时窗口一律 RemoveView，绝不长期占用全屏触摸。
    /// </summary>
    public sealed class FloatDrawOverlay : IDisposable
    {
        public enum Direction { Left, Right, Top, Bottom }
        public enum Tool { Float, Pen, Eraser, Color, Trash }

        // 预设色块（iOS 风格）：白 / 深灰 / 红 / 绿 / 蓝
        private static readonly int[] Palette =
        {
            unchecked((int)0xFFFFFFFF), unchecked((int)0xFF1A1A1A),
            unchecked((int)0xFFFF3B30), unchecked((int)0xFF34C759), unchecked((int)0xFF0A84FF)
        };

        private readonly Context _ctx;
        private readonly IWindowManager _wm;
        private readonly WindowManagerTypes _type;

        // 标注画布
        private View _drawRoot;
        private DrawView _drawView;
        private WindowManagerLayoutParams _lpDraw;
        private bool _drawAdded;

        // 工具环
        private RingView _ring;
        private WindowManagerLayoutParams _lpRing;
        private bool _ringAdded;

        private bool _colorMode;
        private int _anchorX, _anchorY;
        private Direction _dir;

        /// <summary>工具环被点击选中后通知外部执行动作（拖选/点选共用）。</summary>
        private Action<Tool> _toolPicked;
        public void SetToolPickCallback(Action<Tool> cb) { _toolPicked = cb; }

        public bool IsDrawing { get; private set; }
        public bool IsEraser { get; private set; }
        public bool IsRingVisible { get { return _ringAdded; } }
        public bool ColorMode { get { return _colorMode; } }

        public FloatDrawOverlay(Context ctx)
        {
            _ctx = ctx;
            _wm = ctx.GetSystemService(Context.WindowService).JavaCast<IWindowManager>();
            _type = Build.VERSION.SdkInt >= BuildVersionCodes.O
                ? (WindowManagerTypes)2038   // TypeApplicationOverlay
                : (WindowManagerTypes)2002;  // TypePhone

            // 标注画布窗口：全屏、透明、不抢焦点；不加 NotTouchModal —— 要接收触摸来绘制
            _drawView = new DrawView(ctx)
            {
                LayoutParameters = new FrameLayout.LayoutParams(
                    FrameLayout.LayoutParams.MatchParent, FrameLayout.LayoutParams.MatchParent)
            };
            _drawRoot = new FrameLayout(ctx);
            ((FrameLayout)_drawRoot).AddView(_drawView);
            _lpDraw = new WindowManagerLayoutParams(
                WindowManagerLayoutParams.MatchParent, WindowManagerLayoutParams.MatchParent,
                _type,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutNoLimits,
                (Android.Graphics.Format)(-3))   // Translucent
            { Gravity = GravityFlags.Top | GravityFlags.Start, X = 0, Y = 0 };

            // 工具环窗口：全屏透明，接收点击 —— 拖选松手没命中时菜单保持显示，
            // 用户可再次直接点击图标/色块完成选择，不必重新拖。
            _ring = new RingView(ctx, OnRingPick, HideRing);
            _lpRing = new WindowManagerLayoutParams(
                WindowManagerLayoutParams.MatchParent, WindowManagerLayoutParams.MatchParent,
                _type,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutNoLimits,
                (Android.Graphics.Format)(-3))
            { Gravity = GravityFlags.Top | GravityFlags.Start, X = 0, Y = 0 };
        }

        /* ===================== 标注画布 ===================== */

        public void EnterDraw(bool eraser = false)
        {
            IsDrawing = true;
            IsEraser = eraser;
            _drawView.SetErasing(eraser);
            try
            {
                if (!_drawAdded) { _wm.AddView(_drawRoot, _lpDraw); _drawAdded = true; }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("FloatDraw", "添加标注画布失败：" + ex.Message);
                IsDrawing = false;
            }
        }

        /// <summary>退出标注：按约定自动清空画布，再移除全屏窗口。</summary>
        public void ExitDraw()
        {
            IsDrawing = false;
            IsEraser = false;
            try { _drawView.ClearDrawings(); } catch { }
            RemoveDraw();
        }

        public void SetPen()
        {
            IsEraser = false;
            _drawView.SetErasing(false);
        }

        public void SetEraser()
        {
            IsEraser = true;
            _drawView.SetErasing(true);
        }

        public void Clear()
        {
            try { _drawView.ClearDrawings(); } catch { }
        }

        private void RemoveDraw()
        {
            if (!_drawAdded) return;
            try { _wm.RemoveView(_drawRoot); } catch { }
            _drawAdded = false;
        }

        /* ===================== 方向工具环 ===================== */

        /// <summary>
        /// 在悬浮窗图标四周显示工具环。anchorX/anchorY 为图标中心的屏幕坐标。
        /// colorMode=true 时显示色块而非工具图标。
        /// </summary>
        public void ShowRing(int anchorX, int anchorY, Direction dir, bool colorMode)
        {
            _colorMode = colorMode;
            _anchorX = anchorX;
            _anchorY = anchorY;
            _dir = dir;
            _ring.SetData(anchorX, anchorY, dir, colorMode);
            try
            {
                if (!_ringAdded) { _wm.AddView(_ring, _lpRing); _ringAdded = true; }
                else BringRingToFront();   // 必须置顶：全屏标注画布会挡住色块点击
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("FloatDraw", "添加工具环失败：" + ex.Message);
                _ringAdded = false;
            }
        }

        /// <summary>把工具环重新置顶到所有浮层之上，保证色块/图标一定点得到。</summary>
        public void BringRingToFront()
        {
            if (!_ringAdded) return;
            try { _wm.RemoveView(_ring); _wm.AddView(_ring, _lpRing); }
            catch (Exception ex) { Android.Util.Log.Warn("FloatDraw", "工具环置顶失败：" + ex.Message); }
        }

        public void HideRing()
        {
            _colorMode = false;
            if (!_ringAdded) return;
            try { _wm.RemoveView(_ring); } catch { }
            _ringAdded = false;
        }

        // 工具环窗口受状态栏/刘海影响，其屏幕原点不一定是 (0,0)
        // （真机 dump：mFrame=[0,96][1080,2340]）。绘制坐标是相对窗口的局部坐标，
        // 而悬浮窗图标传来的 MotionEvent.RawX/RawY 是屏幕绝对坐标，两者差一个顶部 inset。
        // 命中检测必须先换算，否则高亮与点击都会整体偏移一个状态栏高度，点 A 选中 B。
        private readonly int[] _ringLoc = new int[2];

        private void ScreenToRing(float sx, float sy, out float lx, out float ly)
        {
            int ox = 0, oy = 0;
            if (_ringAdded)
            {
                try { _ring.GetLocationOnScreen(_ringLoc); ox = _ringLoc[0]; oy = _ringLoc[1]; }
                catch { }
            }
            lx = sx - ox;
            ly = sy - oy;
        }

        /// <summary>手指移动时高亮命中的圆形图标，x/y 为屏幕绝对坐标，返回命中索引（-1 无）。</summary>
        public int HighlightAt(float x, float y)
        {
            if (!_ringAdded) return -1;
            float lx, ly;
            ScreenToRing(x, y, out lx, out ly);
            int idx = _ring.Hit(lx, ly);
            _ring.SetHighlight(idx);
            return idx;
        }

        /// <summary>
        /// 松手选中。工具模式返回被选工具；颜色模式选中色块后自动切回工具模式并返回 null。
        /// 返回 null 表示本次未产生工具动作（未命中 / 颜色选择已完成）。
        /// 未命中时菜单保持显示，用户可再次点击图标完成选择。
        /// </summary>
        public Tool? SelectAt(float x, float y)
        {
            if (!_ringAdded) return null;
            float lx, ly;
            ScreenToRing(x, y, out lx, out ly);
            return SelectIndex(_ring.Hit(lx, ly));
        }

        /// <summary>工具环点击回调：点中图标/色块直接选中；点空白处关闭菜单。</summary>
        private void OnRingPick(int idx)
        {
            if (idx < 0) { HideRing(); return; }
            var tool = SelectIndex(idx);
            if (tool.HasValue) _toolPicked?.Invoke(tool.Value);
        }

        private Tool? SelectIndex(int idx)
        {
            if (idx < 0) return null;   // 松手没命中：保留菜单，等二次点击

            // 色块环：选中某色 → 应用为画笔颜色 → 关闭环（HideRing 内部复位 colorMode）
            if (_colorMode)
            {
                int color = RingView.GetColor(idx);
                _drawView.SetPenColor(new Color(color));
                HideRing();
                return null;
            }

            // 工具环：颜色项 → 原地切换成色块环并保持显示，等下一次点选取色
            if (idx == 3)
            {
                ShowRing(_anchorX, _anchorY, _dir, true);
                return Tool.Color;
            }

            HideRing();
            switch (idx)
            {
                case 0: return Tool.Float;
                case 1: return Tool.Pen;
                case 2: return Tool.Eraser;
                case 4: return Tool.Trash;
                default: return null;
            }
        }

        public void Dispose()
        {
            HideRing();
            RemoveDraw();
            try { _drawView.Dispose(); } catch { }
            _ring.Dispose();
        }

        /* ===================== 工具环视图 ===================== */

        /// <summary>全屏透明视图：按方向在锚点四周画五个圆形图标（无背景面板）。</summary>
        private sealed class RingView : View
        {
            private const int Count = 5;
            private readonly Context _ctx;
            private readonly Paint _paint;
            private readonly float _radius;      // 圆半径 px
            private readonly float _iconHalf;    // 图标半边长 px
            private readonly float[] _xs = new float[Count];
            private readonly float[] _ys = new float[Count];
            private readonly IconDrawable[] _toolIcons = new IconDrawable[Count];
            private readonly Action<int> _onPick;
            private readonly Action _onDismiss;
            private Drawable _eraserIcon;
            private int _highlight = -1;
            private bool _colorMode;

            internal static int GetColor(int index)
            {
                if (index < 0 || index >= Palette.Length) return Palette[0];
                return Palette[index];
            }

            internal RingView(Context ctx, Action<int> onPick, Action onDismiss) : base(ctx)
            {
                _ctx = ctx;
                _onPick = onPick;
                _onDismiss = onDismiss;
                float d = ctx.Resources.DisplayMetrics.Density;
                // 小圆点紧贴悬浮窗图标，排成一条直线
                _radius = 14 * d;
                _iconHalf = 7 * d;
                _paint = new Paint(PaintFlags.AntiAlias);
                SetOnTouchListener(new RingTouch(this));

                _toolIcons[0] = new IconDrawable(ctx, IconKind.Chat, Color.White, (int)(_iconHalf * 2));
                _toolIcons[1] = new IconDrawable(ctx, IconKind.Pen, Color.White, (int)(_iconHalf * 2));
                _toolIcons[3] = new IconDrawable(ctx, IconKind.Circle, Color.White, (int)(_iconHalf * 2));
                _toolIcons[4] = new IconDrawable(ctx, IconKind.Trash, Color.White, (int)(_iconHalf * 2));
                try
                {
                    _eraserIcon = ContextCompat.GetDrawable(ctx, Resource.Drawable.ic_eraser)?.Mutate();
                }
                catch { }
            }

            internal void SetData(int anchorX, int anchorY, Direction dir, bool colorMode)
            {
                _colorMode = colorMode;
                _highlight = -1;
                float d = _ctx.Resources.DisplayMetrics.Density;
                // 悬浮窗图标半径约 13dp、工具圆半径 14dp：中心距 30dp 时两者边缘几乎相连
                float gap = 30 * d;
                float step = 32 * d;   // 相邻圆心间距，圆直径 28dp 再留 4dp 空隙

                int n = colorMode ? Palette.Length : Count;
                float span = gap + (n - 1) * step + _radius;

                // 靠屏幕边时自动翻到反方向，避免整排图标跑出屏幕
                int sw = _ctx.Resources.DisplayMetrics.WidthPixels;
                int sh = _ctx.Resources.DisplayMetrics.HeightPixels;
                bool flip;
                switch (dir)
                {
                    case Direction.Left:   flip = anchorX - span < 4 * d; break;
                    case Direction.Right:  flip = anchorX + span > sw - 4 * d; break;
                    case Direction.Top:    flip = anchorY - span < 4 * d; break;
                    default:               flip = anchorY + span > sh - 4 * d; break;
                }

                // 沿拖动方向排成一条直线，与悬浮窗图标并排相连
                for (int i = 0; i < n; i++)
                {
                    float off = gap + i * step;
                    switch (dir)
                    {
                        case Direction.Left:
                            _xs[i] = anchorX + (flip ? off : -off); _ys[i] = anchorY; break;
                        case Direction.Right:
                            _xs[i] = anchorX + (flip ? -off : off); _ys[i] = anchorY; break;
                        case Direction.Top:
                            _xs[i] = anchorX; _ys[i] = anchorY + (flip ? off : -off); break;
                        default:
                            _xs[i] = anchorX; _ys[i] = anchorY + (flip ? -off : off); break;
                    }
                }
                Invalidate();
            }

            internal void SetHighlight(int idx)
            {
                if (_highlight == idx) return;
                _highlight = idx;
                Invalidate();
            }

            internal int Hit(float x, float y)
            {
                int n = _colorMode ? Palette.Length : Count;
                // 图标缩小了，命中范围反而放大，保证「点得到」
                float hitR = _radius * 1.8f;
                int best = -1;
                float bestD = hitR * hitR;
                for (int i = 0; i < n; i++)
                {
                    float dx = x - _xs[i], dy = y - _ys[i];
                    float dist = dx * dx + dy * dy;
                    if (dist <= bestD) { bestD = dist; best = i; }
                }
                return best;
            }

            protected override void OnDraw(Canvas c)
            {
                base.OnDraw(c);
                int n = _colorMode ? Palette.Length : Count;
                for (int i = 0; i < n; i++)
                {
                    float cx = _xs[i], cy = _ys[i];
                    bool hot = i == _highlight;
                    float r = hot ? _radius * 1.14f : _radius;

                    // 圆形底：深灰半透明，保证在任何壁纸上都看得清（无整体遮罩面板）
                    _paint.SetStyle(Paint.Style.Fill);
                    _paint.Color = Color.Argb(hot ? 235 : 190, 26, 26, 30);
                    c.DrawCircle(cx, cy, r, _paint);

                    if (hot)
                    {
                        _paint.SetStyle(Paint.Style.Stroke);
                        _paint.Color = Color.White;
                        _paint.StrokeWidth = 2 * _ctx.Resources.DisplayMetrics.Density;
                        c.DrawCircle(cx, cy, r, _paint);
                    }

                    if (_colorMode)
                        DrawSwatch(c, cx, cy, Palette[i]);
                    else
                        DrawTool(c, i, cx, cy);
                }
            }

            private void DrawTool(Canvas c, int i, float cx, float cy)
            {
                if (i == 2)
                {
                    if (_eraserIcon != null)
                    {
                        _eraserIcon.SetBounds((int)(cx - _iconHalf), (int)(cy - _iconHalf),
                                              (int)(cx + _iconHalf), (int)(cy + _iconHalf));
                        _eraserIcon.Draw(c);
                    }
                    return;
                }
                var icon = _toolIcons[i];
                if (icon == null) return;
                icon.SetBounds((int)(cx - _iconHalf), (int)(cy - _iconHalf),
                               (int)(cx + _iconHalf), (int)(cy + _iconHalf));
                icon.Draw(c);
            }

            private void DrawSwatch(Canvas c, float cx, float cy, int color)
            {
                _paint.SetStyle(Paint.Style.Fill);
                float r = _iconHalf * 0.85f;
                // 白/浅色给一圈描边，避免看不见
                if (color == unchecked((int)0xFFFFFFFF))
                {
                    _paint.SetStyle(Paint.Style.Stroke);
                    _paint.Color = Color.Argb(180, 120, 120, 120);
                    _paint.StrokeWidth = 1.5f * _ctx.Resources.DisplayMetrics.Density;
                    c.DrawCircle(cx, cy, r, _paint);
                    _paint.SetStyle(Paint.Style.Fill);
                }
                _paint.Color = new Color(color);
                c.DrawCircle(cx, cy, r, _paint);
            }

            /// <summary>
            /// 工具环显示期间接管触摸：拖选松手没命中时菜单留在原地，
            /// 用户可直接点击图标/色块完成选择；点空白处关闭菜单。
            /// </summary>
            private sealed class RingTouch : Java.Lang.Object, View.IOnTouchListener
            {
                private readonly RingView _v;
                private bool _downInside;
                internal RingTouch(RingView v) { _v = v; }

                public bool OnTouch(View view, MotionEvent e)
                {
                    switch (e.Action)
                    {
                        case MotionEventActions.Down:
                            // 必须是「在环上按下」才算点选，避免拖选手势的 UP
                            // 误派到新添加的工具环窗口，造成重复选中
                            _downInside = true;
                            break;
                        case MotionEventActions.Up:
                            if (!_downInside) break;
                            _downInside = false;
                            // 事件来自 RingView 自身，GetX/GetY 即窗口局部坐标，
                            // 与绘制用的 _xs/_ys 同一坐标系；用 RawX/RawY 会偏一个状态栏高度
                            int idx = _v.Hit(e.GetX(), e.GetY());
                            if (idx < 0) _v._onDismiss?.Invoke();
                            else _v._onPick?.Invoke(idx);
                            break;
                        case MotionEventActions.Cancel:
                            _downInside = false;
                            break;
                    }
                    return true;   // 环显示时吃掉触摸，避免误触到下层界面
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    foreach (var ic in _toolIcons) try { ic?.Dispose(); } catch { }
                    try { _eraserIcon?.Dispose(); } catch { }
                    _paint.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
