using System;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Java.Nio;
using Javax.Microedition.Khronos.Egl;
using GLES20 = Android.Opengl.GLES20;
using EGLDisplay = Javax.Microedition.Khronos.Egl.EGLDisplay;
using EGLContext = Javax.Microedition.Khronos.Egl.EGLContext;
using EGLSurface = Javax.Microedition.Khronos.Egl.EGLSurface;
using EGLConfig = Javax.Microedition.Khronos.Egl.EGLConfig;
using IEGL10 = Javax.Microedition.Khronos.Egl.IEGL10;
using EGL10 = Javax.Microedition.Khronos.Egl.EGL10;

namespace AhoChatA
{
    /// <summary>
    /// 摄像头同源旋转渲染器 —— 实现"所见即所发"的核心。
    ///
    /// 管线（只有一份画面，绝不分支）：
    ///   Camera2(sensor 横躺帧 640x480)
    ///        └─> cameraTex(外部纹理)
    ///              └─[GLES 旋转成竖屏正立 480x640，保持 3:4 不拉伸]
    ///                    ├─> 编码器 input surface  → H.264 发给对方
    ///                    └─> 本地预览 TextureView surface（同一帧，同一变换）
    ///
    /// 本机小窗看到的、编码发出的、对方显示的是同一张图、同一方向、同一比例、
    /// 同一镜像状态（都不镜像）——真正"所见即所发"。
    /// 唯一差别是对方屏幕尺寸不同时按比例留黑边（contain），不缩放、不裁剪。
    ///
    /// 关键：输出尺寸必须与旋转后源帧比例一致（640x480 转 90° = 480x640，
    /// 3:4），否则画面会被硬拉伸——这正是之前 480x960 版本比例全错的原因。
    /// </summary>
    internal sealed class CameraGlRenderer : Java.Lang.Object, SurfaceTexture.IOnFrameAvailableListener
    {
        private const int EGL_OPENGL_ES2_BIT = 0x0004;
        private const int EGL_CONTEXT_CLIENT_VERSION = 0x3098;
        private const int GL_TEXTURE_EXTERNAL_OES = 0x8D65;
        private const int GL_CLAMP_TO_EDGE = 0x812F;
        private const int GL_LINEAR = 0x2601;
        private const int GL_TRIANGLE_STRIP = 0x0005;
        private const int GL_FLOAT = 0x1406;
        private const int GL_COLOR_BUFFER_BIT = 0x00004000;
        private const int GL_VERTEX_SHADER = 0x8B31;
        private const int GL_FRAGMENT_SHADER = 0x8B30;
        private const int GL_COMPILE_STATUS = 0x8B81;
        private const int GL_LINK_STATUS = 0x8B82;

        // EglQuerySurface 属性（用数值，避开不同绑定版本的常量名差异）
        private const int EGL_WIDTH = 0x3057;
        private const int EGL_HEIGHT = 0x3056;

        // 顶点着色器：在纹理坐标空间旋转 uAngle，再叠加 SurfaceTexture 的 STMatrix。
        // aTexCoord 是 [0,1] 方形域，绕中心旋转后仍在 [0,1]，不会采样越界。
        private const string VertexShader =
            "attribute vec2 aPosition;\n" +
            "attribute vec2 aTexCoord;\n" +
            "uniform mat4 uSTMatrix;\n" +
            "uniform float uAngle;\n" +
            "varying vec2 vTexCoord;\n" +
            "varying vec2 vScreen;\n" +
            "void main() {\n" +
            "  gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
            "  vScreen = aTexCoord;\n" +
            "  float c = cos(uAngle);\n" +
            "  float s = sin(uAngle);\n" +
            "  vec2 centered = aTexCoord - vec2(0.5, 0.5);\n" +
            "  vec2 rotated = vec2(centered.x * c - centered.y * s,\n" +
            "                      centered.x * s + centered.y * c) + vec2(0.5, 0.5);\n" +
            "  vTexCoord = (uSTMatrix * vec4(rotated, 0.0, 1.0)).xy;\n" +
            "}\n";

        // 片元着色器：uMirrorX 控制镜像。
        // uPattern 校准模式：1=画在屏幕空间(vScreen)，2=画在纹理采样空间(vTexCoord)。
        //   上=红 下=蓝 左=绿 右=黄 中心=白点；两端截图一比即知旋转/翻转/镜像错在哪。
        // 正常通话 uPattern=0，走真实纹理。
        private const string FragmentShader =
            "#extension GL_OES_EGL_image_external : require\n" +
            "precision mediump float;\n" +
            "uniform samplerExternalOES uTexture;\n" +
            "uniform float uMirrorX;\n" +
            "uniform int uPattern;\n" +
            "varying vec2 vTexCoord;\n" +
            "varying vec2 vScreen;\n" +
            "void main() {\n" +
            "  if (uPattern != 0) {\n" +
            "    vec2 uv = (uPattern == 1) ? vScreen : vTexCoord;\n" +
            "    vec3 c = vec3(0.30);\n" +
            "    if (uv.y > 0.80) c = vec3(1.0, 0.0, 0.0);\n" +
            "    else if (uv.y < 0.20) c = vec3(0.0, 0.0, 1.0);\n" +
            "    else if (uv.x < 0.20) c = vec3(0.0, 1.0, 0.0);\n" +
            "    else if (uv.x > 0.80) c = vec3(1.0, 1.0, 0.0);\n" +
            "    if (abs(uv.x-0.5) < 0.07 && abs(uv.y-0.5) < 0.07) c = vec3(1.0);\n" +
            "    gl_FragColor = vec4(c, 1.0);\n" +
            "    return;\n" +
            "  }\n" +
            "  vec2 uv = vTexCoord;\n" +
            "  if (uMirrorX > 0.5) uv.x = 1.0 - uv.x;\n" +
            "  gl_FragColor = texture2D(uTexture, uv);\n" +
            "}\n";

        // 全屏四边形：位置(x,y) + 纹理坐标(s,t)，TRIANGLE_STRIP
        private static readonly float[] Quad = {
            -1f, -1f, 0f, 0f,
             1f, -1f, 1f, 0f,
            -1f,  1f, 0f, 1f,
             1f,  1f, 1f, 1f,
        };

        private IEGL10 _egl;
        private EGLDisplay _display;
        private EGLConfig _config;      // EGL 配置：回前台重绑预览 surface 时复用
        private EGLContext _context;
        private EGLSurface _encWindow;     // 绑定编码器 input surface
        private EGLSurface _prevWindow;    // 绑定本地预览 TextureView surface（可能为 null）
        private bool _eglReady;

        private SurfaceTexture _cameraTex;
        private Surface _previewSurface;   // 由外部传入的 preview SurfaceTexture 创建
        private int _texId;
        private int _program;
        private int _posHandle, _texCoordHandle, _stHandle, _angleHandle, _samplerHandle, _mirrorHandle, _patternHandle;
        private readonly float[] _stMatrix = new float[16];
        private ByteBuffer _vertexBuf;

        private readonly int _angleDegrees;
        private readonly int _outW, _outH;
        private readonly bool _mirrorPreview;
        private volatile bool _alive = true;
        private int _pattern;              // 0=正常纹理；1/2=校准图案（见 FragmentShader）
        private bool _diagLogged;          // STMatrix 只打印一次
        private int _angleOverride = -999; // 真实画面角度校准：/sdcard/ahochat_angle，默认-999不覆盖
        private int _currentAngle;         // 本帧实际使用的角度
        private int _lastLoggedAngle = -1000;

        // 校准开关：/sdcard/ahochat_pattern 内容 0/1/2，实时读取无需重编译。
        private static int ReadPattern()
        {
            try
            {
                string s = System.IO.File.ReadAllText("/sdcard/ahochat_pattern").Trim();
                int v; if (int.TryParse(s, out v)) return v;
            }
            catch { }
            return 0;
        }

        // 真实画面角度校准：/sdcard/ahochat_angle 内容 0/90/180/270；无文件返回 -999（用正常显示旋转）。
        private static int ReadAngleOverride()
        {
            try
            {
                string s = System.IO.File.ReadAllText("/sdcard/ahochat_angle").Trim();
                int v; if (int.TryParse(s, out v)) return v;
            }
            catch { }
            return -999;
        }

        public SurfaceTexture CameraTexture { get { return _cameraTex; } }

        /// <summary>
        /// angleDegrees：把横躺 sensor 帧转成竖屏正立所需的旋转角（前置通常 270）。
        /// previewTex：本地小窗的 SurfaceTexture，同一帧也会渲染到这里；可为 null。
        /// EGL/GL 资源在当前调用线程创建，OnFrameAvailable 必须在同一线程回调。
        /// </summary>
        public CameraGlRenderer(int angleDegrees, int outW, int outH, bool mirrorPreview)
        {
            _angleDegrees = angleDegrees;
            _outW = outW;
            _outH = outH;
            _mirrorPreview = mirrorPreview;
            _pattern = ReadPattern();
        }

        /// <summary>创建 EGL context、外部纹理和着色器程序，同时绑定编码器与本地预览两个 surface。</summary>
        public bool Init(Surface encoderSurface, SurfaceTexture previewTex, Handler handler)
        {
            try
            {
                // EGLContext.EGL 返回 IEGL（父接口），用 JavaCast 转成 IEGL10
                _egl = EGLContext.EGL.JavaCast<IEGL10>();
                if (_egl == null) { Android.Util.Log.Error("CamGL", "EGL 实例为空"); return false; }

                _display = _egl.EglGetDisplay(EGL10.EglDefaultDisplay);
                if (_display == null || _display == EGL10.EglNoDisplay) { Android.Util.Log.Error("CamGL", "EglGetDisplay 失败"); return false; }
                if (!_egl.EglInitialize(_display, new int[2])) { Android.Util.Log.Error("CamGL", "EglInitialize 失败"); return false; }

                int[] cfgSpec = {
                    EGL10.EglRedSize, 8,
                    EGL10.EglGreenSize, 8,
                    EGL10.EglBlueSize, 8,
                    EGL10.EglAlphaSize, 8,
                    EGL10.EglDepthSize, 0,
                    EGL10.EglStencilSize, 0,
                    EGL10.EglRenderableType, EGL_OPENGL_ES2_BIT,
                    EGL10.EglNone
                };
                EGLConfig[] configs = new EGLConfig[1];
                int[] numCfg = new int[1];
                if (!_egl.EglChooseConfig(_display, cfgSpec, configs, 1, numCfg) || numCfg[0] < 1)
                { Android.Util.Log.Error("CamGL", "EglChooseConfig 失败"); return false; }
                _config = configs[0];

                int[] ctxAttr = { EGL_CONTEXT_CLIENT_VERSION, 2, EGL10.EglNone };
                _context = _egl.EglCreateContext(_display, configs[0], EGL10.EglNoContext, ctxAttr);
                if (_context == null || _context == EGL10.EglNoContext)
                { Android.Util.Log.Error("CamGL", "EglCreateContext 失败"); return false; }

                // 编码器 surface（必须成功）
                _encWindow = _egl.EglCreateWindowSurface(_display, configs[0], encoderSurface, null);
                if (_encWindow == null || _encWindow == EGL10.EglNoSurface)
                { Android.Util.Log.Error("CamGL", "EglCreateWindowSurface(enc) 失败"); return false; }

                // 本地预览 surface（失败可降级：至少编码链路可用）
                if (previewTex != null)
                {
                    try
                    {
                        _previewSurface = new Surface(previewTex);
                        _prevWindow = _egl.EglCreateWindowSurface(_display, configs[0], _previewSurface, null);
                        if (_prevWindow == EGL10.EglNoSurface) _prevWindow = null;
                    }
                    catch (Exception ex)
                    {
                        Android.Util.Log.Warn("CamGL", "预览 surface 绑定失败，仅编码：" + ex.Message);
                        _prevWindow = null;
                    }
                }

                if (!_egl.EglMakeCurrent(_display, _encWindow, _encWindow, _context))
                { Android.Util.Log.Error("CamGL", "EglMakeCurrent 失败"); return false; }

                _eglReady = true;
                GLES20.GlViewport(0, 0, _outW, _outH);

                if (!BuildProgram()) { Android.Util.Log.Error("CamGL", "着色器编译失败"); return false; }

                // 外部纹理（Camera2 的 SurfaceTexture 专用）
                int[] tex = new int[1];
                GLES20.GlGenTextures(1, tex, 0);
                _texId = tex[0];
                GLES20.GlBindTexture(GL_TEXTURE_EXTERNAL_OES, _texId);
                GLES20.GlTexParameteri(GL_TEXTURE_EXTERNAL_OES, 0x2802 /*WRAP_S*/, GL_CLAMP_TO_EDGE);
                GLES20.GlTexParameteri(GL_TEXTURE_EXTERNAL_OES, 0x2803 /*WRAP_T*/, GL_CLAMP_TO_EDGE);
                GLES20.GlTexParameteri(GL_TEXTURE_EXTERNAL_OES, 0x2801 /*MIN_FILTER*/, GL_LINEAR);
                GLES20.GlTexParameteri(GL_TEXTURE_EXTERNAL_OES, 0x2800 /*MAG_FILTER*/, GL_LINEAR);

                _cameraTex = new SurfaceTexture(_texId);
                // sensor 横躺帧是竖屏输出的旋转：sensorW=outH、sensorH=outW（4:3 → 3:4）。
                // 与 CallVideoEngine 的 SensorW/SensorH 一致；提升采集分辨率才能真正消除马赛克。
                _cameraTex.SetDefaultBufferSize(_outH, _outW);
                _cameraTex.SetOnFrameAvailableListener(this, handler);

                Android.Util.Log.Info("CamGL", "初始化成功 旋转=" + _angleDegrees + "° 输出=" + _outW + "x" + _outH +
                    " sensor=" + _outH + "x" + _outW + " 同源预览=" + (_prevWindow != null ? "是" : "否"));
                return true;
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error("CamGL", "Init 异常：" + ex);
                return false;
            }
        }

        private bool BuildProgram()
        {
            int vs = Compile(GL_VERTEX_SHADER, VertexShader);
            int fs = Compile(GL_FRAGMENT_SHADER, FragmentShader);
            if (vs == 0 || fs == 0) return false;

            _program = GLES20.GlCreateProgram();
            GLES20.GlAttachShader(_program, vs);
            GLES20.GlAttachShader(_program, fs);
            GLES20.GlLinkProgram(_program);
            int[] linked = new int[1];
            GLES20.GlGetProgramiv(_program, GL_LINK_STATUS, linked, 0);
            if (linked[0] == 0)
            {
                Android.Util.Log.Error("CamGL", "link: " + GLES20.GlGetProgramInfoLog(_program));
                return false;
            }
            GLES20.GlUseProgram(_program);
            _posHandle = GLES20.GlGetAttribLocation(_program, "aPosition");
            _texCoordHandle = GLES20.GlGetAttribLocation(_program, "aTexCoord");
            _stHandle = GLES20.GlGetUniformLocation(_program, "uSTMatrix");
            _angleHandle = GLES20.GlGetUniformLocation(_program, "uAngle");
            _samplerHandle = GLES20.GlGetUniformLocation(_program, "uTexture");
            _mirrorHandle = GLES20.GlGetUniformLocation(_program, "uMirrorX");
            _patternHandle = GLES20.GlGetUniformLocation(_program, "uPattern");
            return _posHandle >= 0 && _texCoordHandle >= 0;
        }

        private static int Compile(int type, string source)
        {
            int shader = GLES20.GlCreateShader(type);
            GLES20.GlShaderSource(shader, source);
            GLES20.GlCompileShader(shader);
            int[] compiled = new int[1];
            GLES20.GlGetShaderiv(shader, GL_COMPILE_STATUS, compiled, 0);
            if (compiled[0] == 0)
            {
                Android.Util.Log.Error("CamGL", "compile: " + GLES20.GlGetShaderInfoLog(shader));
                return 0;
            }
            return shader;
        }

        public void OnFrameAvailable(SurfaceTexture surface)
        {
            if (!_alive || !_eglReady || _cameraTex == null) return;
            try
            {
                // 同一 EGL context 切到编码器 surface，取一次帧、算一次矩阵
                _egl.EglMakeCurrent(_display, _encWindow, _encWindow, _context);
                _cameraTex.UpdateTexImage();
                _cameraTex.GetTransformMatrix(_stMatrix);

                // 真实画面角度校准：每帧读一次，切换角度无需重编译；正常通话无此文件则不影响。
                _angleOverride = ReadAngleOverride();
                _currentAngle = _angleOverride >= 0 ? _angleOverride : _angleDegrees;
                if (_currentAngle != _lastLoggedAngle)
                {
                    _lastLoggedAngle = _currentAngle;
                    Android.Util.Log.Info("CamGL", "ANGLE now=" + _currentAngle + " override=" + _angleOverride);
                }

                if (!_diagLogged)
                {
                    _diagLogged = true;
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < 16; i++) sb.Append(_stMatrix[i].ToString("0.###")).Append(',');
                    Android.Util.Log.Info("CamGL", "DIAG angle=" + _angleDegrees + " out=" + _outW + "x" + _outH +
                        " ST=[" + sb + "]");
                }

                // ① 送编码器：viewport 铺满 480x640，不镜像 —— 对方看到的就是这张
                GLES20.GlViewport(0, 0, _outW, _outH);
                DrawQuad(false);
                _egl.EglSwapBuffers(_display, _encWindow);

                // ② 同一帧送本地小窗：与编码输出完全相同的变换（DrawQuad 同一套镜像状态）。
                //    mirrorPreview 由构造参数决定，现在恒为 false —— 小窗所见即对方所见。
                //    关键：预览 surface 在息屏/切后台时会被系统销毁，这一步独立 try，
                //    失败只影响小窗显示，绝不能干扰 ① 的编码发送（对方画面优先）。
                DrawPreviewQuad();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("CamGL", "编码渲染异常：" + ex.Message);
            }
        }

        /// <summary>把同一帧画到本地小窗 surface；surface 失效时丢弃并置空，等待回前台重绑。</summary>
        private void DrawPreviewQuad()
        {
            if (_prevWindow == null || !_eglReady) return;
            try
            {
                _egl.EglMakeCurrent(_display, _prevWindow, _prevWindow, _context);
                int[] pw = new int[1] { _outW }, ph = new int[1] { _outH };
                try
                {
                    if (!_egl.EglQuerySurface(_display, _prevWindow, EGL_WIDTH, pw) ||
                        !_egl.EglQuerySurface(_display, _prevWindow, EGL_HEIGHT, ph))
                        throw new Java.Lang.RuntimeException("预览 surface 已失效");
                }
                catch (Exception)
                {
                    // 小窗 surface 已被销毁（息屏/切后台）：释放旧 EGLSurface 引用，
                    // 本帧跳过；编码链路不受影响，回前台会重新绑定。
                    try { _egl.EglDestroySurface(_display, _prevWindow); } catch { }
                    _prevWindow = null;
                    Android.Util.Log.Info("CamGL", "预览 surface 失效，已解绑（编码继续）");
                    return;
                }
                int vw = pw[0] > 0 ? pw[0] : _outW;
                int vh = ph[0] > 0 ? ph[0] : _outH;
                float scale = Math.Min((float)vw / _outW, (float)vh / _outH);
                int dw = Math.Max(1, (int)(_outW * scale));
                int dh = Math.Max(1, (int)(_outH * scale));
                int dx = (vw - dw) / 2, dy = (vh - dh) / 2;

                GLES20.GlClearColor(0f, 0f, 0f, 1f);
                GLES20.GlClear(GL_COLOR_BUFFER_BIT);
                GLES20.GlViewport(dx, dy, dw, dh);
                DrawQuad(_mirrorPreview);
                _egl.EglSwapBuffers(_display, _prevWindow);
                // 预览渲染后把 context 切回编码器窗口，保证下一帧 ① 的 makeCurrent 状态干净。
                _egl.EglMakeCurrent(_display, _encWindow, _encWindow, _context);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("CamGL", "预览渲染异常（编码继续）：" + ex.Message);
            }
        }

        /// <summary>回前台后小窗 SurfaceTexture 重建，重新绑定预览 EGLSurface。</summary>
        internal void RebindPreview(SurfaceTexture previewTex)
        {
            if (!_eglReady || previewTex == null) return;
            try
            {
                try { _egl.EglMakeCurrent(_display, EGL10.EglNoSurface, EGL10.EglNoSurface, _context); } catch { }
                if (_prevWindow != null) { try { _egl.EglDestroySurface(_display, _prevWindow); } catch { } _prevWindow = null; }
                try { _previewSurface?.Release(); } catch { }
                _previewSurface = new Surface(previewTex);
                _prevWindow = _egl.EglCreateWindowSurface(_display, _config, _previewSurface, null);
                if (_prevWindow == EGL10.EglNoSurface) _prevWindow = null;
                _egl.EglMakeCurrent(_display, _encWindow, _encWindow, _context);
                Android.Util.Log.Info("CamGL", "预览 surface 已重绑=" + (_prevWindow != null));
            }
            catch (Exception ex) { Android.Util.Log.Warn("CamGL", "重绑预览失败：" + ex.Message); }
        }

        /// <summary>用当前 program/STMatrix 画一个铺满 viewport 的四边形。</summary>
        private void DrawQuad(bool mirror)
        {
            GLES20.GlUseProgram(_program);
            GLES20.GlUniformMatrix4fv(_stHandle, 1, false, _stMatrix, 0);
            GLES20.GlUniform1f(_angleHandle, (float)(_currentAngle * Math.PI / 180.0));
            GLES20.GlUniform1i(_samplerHandle, 0);
            GLES20.GlUniform1f(_mirrorHandle, mirror ? 1f : 0f);
            GLES20.GlUniform1i(_patternHandle, _pattern);
            GLES20.GlBindTexture(GL_TEXTURE_EXTERNAL_OES, _texId);

            // 顶点/纹理坐标交错数组（每个顶点 4 float：x,y,s,t；stride=16 字节）
            if (_vertexBuf == null)
            {
                _vertexBuf = Java.Nio.ByteBuffer.AllocateDirect(Quad.Length * 4);
                _vertexBuf.Order(Java.Nio.ByteOrder.NativeOrder());
                _vertexBuf.AsFloatBuffer().Put(Quad);
                _vertexBuf.Position(0);
            }

            GLES20.GlEnableVertexAttribArray(_posHandle);
            _vertexBuf.Position(0);
            GLES20.GlVertexAttribPointer(_posHandle, 2, GL_FLOAT, false, 16, _vertexBuf);
            GLES20.GlEnableVertexAttribArray(_texCoordHandle);
            _vertexBuf.Position(8); // 偏移 2 个 float，指向纹理坐标 s,t
            GLES20.GlVertexAttribPointer(_texCoordHandle, 2, GL_FLOAT, false, 16, _vertexBuf);

            GLES20.GlDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
            GLES20.GlFlush();
        }

        public void Dispose()
        {
            _alive = false;
            try { if (_cameraTex != null) { _cameraTex.SetOnFrameAvailableListener(null, null); _cameraTex.Release(); } } catch { }
            try { if (_eglReady) _egl.EglMakeCurrent(_display, null, null, null); } catch { }
            try { if (_encWindow != null) _egl.EglDestroySurface(_display, _encWindow); } catch { }
            try { if (_prevWindow != null) _egl.EglDestroySurface(_display, _prevWindow); } catch { }
            try { if (_context != null) _egl.EglDestroyContext(_display, _context); } catch { }
            try { if (_display != null) _egl.EglTerminate(_display); } catch { }
            _eglReady = false;
        }
    }
}
