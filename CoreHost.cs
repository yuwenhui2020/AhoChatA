using System;
using Android.App;
using Android.Content;
using Android.Widget;
using Android.Util;
using AhoChatA.Vod;

namespace AhoChatA
{
    /// <summary>
    /// 进程级单例宿主。
    ///
    /// 重构前：一切都在 MainActivity 里创建，而 MainActivity 是一个 WebView 容器，
    /// 于是「App = 一个网页」；网页不加载，聊天就不存在。
    ///
    /// 重构后：桥接、消息仓库、AhoChatA 服务、文件共享由 CoreHost 统一持有，
    /// 与任何界面无关：
    ///   · ChatActivity（原生聊天界面）是 App 的入口，不创建 WebView；
    ///   · MainActivity（网页端）按需打开，把自己的 WebView 挂到同一个 Bridge 上，
    ///     网页端能力（内置浏览器、蓝牙、媒体播放器）原样保留；
    ///   · 局域网浏览器访问 手机IP:7790（统一网关）反代到内置网页后端，走的仍是同一份后端。
    /// </summary>
    public static class CoreHost
    {
        private static readonly object gate = new object();
        // Bridge 构造实测约 660ms，放在 Application.onCreate 会直接卡住首帧。
        // 改为后台预建；界面/服务只在确实还没建好时短暂等待，最长 1.5s。
        private static readonly System.Threading.ManualResetEventSlim PreinitDone =
            new System.Threading.ManualResetEventSlim(false);
        private static volatile bool _preinitStarted;
        private static readonly object webStartGate = new object();
        private static int _bgStarted;
        private static volatile WebServer _web;
        // Web 控制台最多自动重试 5 次，每次间隔 3 秒；等待期间不占用线程。
        private const int WebStartMaxAttempts = 5;
        private const int WebStartRetryDelayMs = 3000;
        private static int _webStarting;
        // 退出/重进时递增：旧后台任务的闸门释放与回调不能作用到新会话。
        private static long _sessionGeneration;
        private static System.Threading.Tasks.Task _shutdownTask;
        private static bool _webDependentsStarted;
        private static readonly System.Collections.Generic.List<Action<WebServer.ServiceHealth>> _webRetryCallbacks =
            new System.Collections.Generic.List<Action<WebServer.ServiceHealth>>();

        public static MchatBridge Bridge { get; private set; }
        public static WebServer AhoChatA { get { return _web; } }
        public static Activity Host { get; private set; }

        public static bool Ready { get { return Bridge != null; } }

        /// <summary>
        /// 进程启动时（Application.OnCreate）预建 Bridge。
        /// 只做「聊天界面渲染必须要用」的部分：身份、会话仓库、频道注册表。
        /// 不起任何服务、不碰网络——那些都留给后台线程。
        /// </summary>
        public static void Preinit(global::Android.Content.Context ctx)
        {
            if (ctx == null) return;
            try
            {
                lock (gate)
                {
                    if (Bridge != null) return;
                    Perf.Mark("Preinit：新建 Bridge（后台线程）");
                    Bridge = CreateBridge(ctx);
                    HookBridgeEvents(Bridge, ctx);
                    Perf.Mark("Preinit：Bridge 就绪");
                }
            }
            finally { PreinitDone.Set(); }
        }

        /// <summary>在后台线程预建 Bridge，Application.onCreate 不再阻塞主线程。</summary>
        public static void PreinitAsync(global::Android.Content.Context ctx)
        {
            if (ctx == null) return;
            _preinitStarted = true;
            System.Threading.Tasks.Task.Run(() => Preinit(ctx));
        }

        private static void AwaitPreinit()
        {
            if (Bridge == null && _preinitStarted) PreinitDone.Wait(1500);
        }

        /// <summary>
        /// Bridge 工厂。Control 故意留空：它需要 Activity 才能 startActivity / 弹界面，
        /// 由 Ensure(activity) 补上（Preinit 阶段拿不到 Activity）。
        /// </summary>
        private static MchatBridge CreateBridge(global::Android.Content.Context ctx)
        {
            // 通知渠道尽早初始化：冷启动时消息可能在 Bridge.Start() 之前就到达，
            // 若等到 Start() 里才 Init，早到的消息会因 appCtx==null 被静默跳过、不弹通知。
            try { ChatNotifier.Init(ctx); } catch { }
            return new MchatBridge(ctx, null);
        }

        /// <summary>幂等初始化：第一次调用时把整套后台能力拉起来。</summary>
        public static void Ensure(Activity activity)
        {
            if (activity == null) return;
            AwaitPreinit();
            lock (gate)
            {
                if (Bridge != null)
                {
                    // 已由 Application 预建：这里只补 Host 与界面相关的执行器，然后拉起后台服务
                    Host = activity;
                    Bridge.SetActivity(activity);
                    if (Bridge.Control == null) Bridge.Control = new ControlExecutor(activity);
                    StartBackgroundServicesDeferred(activity);
                    return;
                }
                Host = activity;
                Perf.Mark("CoreHost.Ensure 开始");

                // 桥接不传 WebView：原生界面模式下没有任何 JS 依赖
                Perf.Mark("→ 新建 MchatBridge");
                Bridge = CreateBridge(activity);
                Bridge.SetActivity(activity);
                Perf.Mark("← Bridge 构造完成");

                HookBridgeEvents(Bridge, activity);

                // ===== 启动加速：以下服务全部与界面无关，推到子线程 =====
                // 实测同步执行要 1.4 秒（WebServer 430ms + Bridge.Start 430ms + HTTPS 证书 140ms），
                // 用户点图标后只能干等。现在 OnCreate 只保留 Bridge 构造（聊天列表要用），
                // 其余立刻在后台拉起，冷启动从 ~2.6s 降到 ~1s 以内。
                StartBackgroundServicesDeferred(activity);
            }
        }

        /// <summary>Bridge 的全局事件（与具体 Activity 无关的部分）。</summary>
        private static void HookBridgeEvents(MchatBridge b, global::Android.Content.Context ctx)
        {
            // 收到无前缀普通消息 → 系统剪贴板（App 退到后台也要生效，
            // 因此放在原生侧而不是前端）。
            b.PlainTextReceived += text =>
            {
                try { AppHostBridge.CopyText(ctx, text); } catch { }
                try
                {
                    var h = new Android.OS.Handler(Android.OS.Looper.MainLooper);
                    h.Post(() =>
                    {
                        try { L10n.Toast(ctx, text, ToastLength.Short).Show(); } catch { }
                    });
                }
                catch { }
            };
        }

        /// <summary>
        /// 只用 Context 拉起后台（开机自启 / 通知快捷回复时用，没有 Activity）。
        /// 幂等：已启动则直接返回。
        /// </summary>
        public static void EnsureBackground(Context ctx)
        {
            if (ctx == null) return;
            AwaitPreinit();
            lock (gate)
            {
                if (Bridge == null)
                {
                    Bridge = CreateBridge(ctx);
                    HookBridgeEvents(Bridge, ctx);
                }
            }
            StartBackgroundServicesDeferred(ctx);
        }

        /// <summary>把后台服务丢到子线程；重复调用是安全的（内部有幂等保护）。</summary>
        private static void StartBackgroundServicesDeferred(Context ctx)
        {
            // Interlocked 幂等：BootReceiver 与 ChatActivity.OnCreate
            // 可能并发进入，原来的 bool 判断在锁外会重复拉起整套服务。
            if (System.Threading.Interlocked.CompareExchange(ref _bgStarted, 1, 0) != 0) return;
            Perf.Mark("→ 后台启动服务");
            var host = ctx;
            System.Threading.Tasks.Task priorShutdown;
            lock (gate) priorShutdown = _shutdownTask;
            var bg = new System.Threading.Thread(() =>
            {
                try
                {
                    // 上次「彻底退出」的端口/广播释放必须先完成，否则新会话会撞端口，
                    // 或旧的 MusicSync.Stop() 落在新 Start() 之后把新会话一起停掉。
                    // 有界等待：上次退出的清理任务即使卡在磁盘/网络上也必须放行本次启动，
                    // 否则后台服务永远起不来（表现为「重启后局域网/qaul 全都没了」）。
                    try { if (priorShutdown != null) priorShutdown.Wait(5000); } catch { }
                    StartBackgroundServices(host);
                }
                catch (Exception ex)
                { Android.Util.Log.Error("Mchat", "后台服务启动失败: " + ex.Message); }
            }) { IsBackground = true, Name = "corehost-bg" };
            bg.Start();
        }

        /// <summary>
        /// 后台服务：内置网页端、统一 HTTP 入口（7790 + HTTPS 7791）、
        /// 文件共享（FTP）、短信监听、局域网发现 + qaul 节点。
        /// 放到子线程跑，避免拖慢冷启动首屏。
        /// </summary>
        private static void StartBackgroundServices(Context ctx)
        {
            var app = ctx.ApplicationContext ?? ctx;
            var startupBridge = Bridge;

            // ===== 关键修复：局域网发现 与 AhoChatA 服务并行，互不阻塞 =====
            // 以前二者串在同一条后台线程上，且 WebServer 排在前面：构造期同步解压
            // 12MB/327 个文件 + HTTPS 证书解析，全部耗时都顺延给「发现」，
            // 于是用户感觉「AhoChatA 服务器慢，局域网发现也慢」。现在发现立刻独立起跑，
            // 不再等任何一个 HTTP 端口就绪；每项独立 try/catch，互不牵连。
            // 证书解析 / 字体度量等预热也独立并行，真正起到「提前预热」的作用
            // （原来它排在整条链最后，证书早被 StartHttps 解析完了，纯属白跑）。
            System.Threading.Tasks.Task.Run(() =>
            {
                try { Warmup.Precreate(); } catch { }
                Perf.Mark("后台：预热完成（并行）");
            });

            System.Threading.Tasks.Task.Run(() =>
            {
                Perf.Mark("→ Bridge.Start（并行，最高优先）");
                try { startupBridge.Start(); }
                catch (Exception ex) { Android.Util.Log.Error("Mchat", "Bridge 启动失败: " + ex.Message); }
                Perf.Mark("后台：Bridge.Start 完成");
            });

            // 失败自动重试 5 次、间隔 3 秒；用 await Task.Delay 而不是 Sleep，
            // 等待期间不占线程，也不会把冷启动的后台队列堵住。
            long generation = System.Threading.Interlocked.Read(ref _sessionGeneration);
            System.Threading.Tasks.Task.Run(async () =>
            {
                await StartWebServerTracked(app, startupBridge, generation).ConfigureAwait(false);
            });

            // 视频本地缓存代理（127.0.0.1:8891）：多线程落盘缓冲 + 遥测；
            // 进程启动先清 3 天前的过期缓冲文件。代理独立于 WebServer，启动失败自动降级直连。
            try { VodConfig.SweepDiskCache(); } catch { }
            System.Threading.Tasks.Task.Run(() =>
            {
                try { VideoCacheProxy.Instance.Start(); }
                catch (Exception ex) { Android.Util.Log.Error("Mchat", "启动 VideoCacheProxy 失败: " + ex.Message); }
            });
        }

        /// <summary>
        /// Web 控制台统一启动器：后台首启与设置页重试共用。
        /// 最多 5 次、每次间隔 3 秒；同一时刻只允许一个启动流程（Interlocked 闸门）。
        /// App 退出或 Bridge 被替换时立即放弃，不把失败实例发布到全局。
        /// </summary>
        private static async System.Threading.Tasks.Task<WebServer> StartWebServerTracked(
            Context app, MchatBridge expectedBridge, long generation)
        {
            WebServer started = null;
            bool owner = false;
            try
            {
                if (System.Threading.Interlocked.Read(ref _sessionGeneration) != generation) return null;
                owner = System.Threading.Interlocked.CompareExchange(ref _webStarting, 1, 0) == 0;
                if (!owner) return null; // 已有启动流程在跑，回调由那个流程统一收尾

                for (int attempt = 1; attempt <= WebStartMaxAttempts; attempt++)
                {
                    lock (gate)
                    {
                        if (System.Threading.Interlocked.Read(ref _sessionGeneration) != generation
                            || !object.ReferenceEquals(Bridge, expectedBridge)) return null;
                        if (_web != null) { started = _web; return started; }
                    }

                    WebServer candidate = null;
                    try
                    {
                        candidate = new WebServer(expectedBridge, app);
                        candidate.Start();
                        lock (gate)
                        {
                            if (object.ReferenceEquals(Bridge, expectedBridge) && _web == null)
                            {
                                _web = candidate;
                                started = candidate;
                                candidate = null;
                            }
                        }
                        if (started != null)
                        {
                            Perf.Mark("后台：WebServer 已启动（attempt=" + attempt + ", front=" + WebServer.IsRunning
                                + ", app=" + started.AppListenerRunning + ", port=" + WebServer.ExternalPortActual + ")");
                            break;
                        }
                        // 期间已被别的流程发布或 App 已退出：丢弃这个候选
                        break;
                    }
                    catch (Exception ex)
                    {
                        Android.Util.Log.Error("Mchat", "启动 WebServer 失败 attempt=" + attempt
                            + "/" + WebStartMaxAttempts + ": " + ex.ToString());
                    }
                    finally
                    {
                        try { candidate?.Dispose(); }
                        catch (Exception ex) { Android.Util.Log.Error("Mchat", "清理失败的 WebServer 异常: " + ex.ToString()); }
                    }

                    if (attempt < WebStartMaxAttempts)
                        await System.Threading.Tasks.Task.Delay(WebStartRetryDelayMs).ConfigureAwait(false);
                }

                if (started == null)
                    Android.Util.Log.Error("Mchat", "WebServer 启动最终失败（已重试 " + WebStartMaxAttempts
                        + " 次，间隔 " + (WebStartRetryDelayMs / 1000) + " 秒）");
                else
                    StartWebDependents(app, expectedBridge);
                return started;
            }
            finally
            {
                // 只有本代 owner 才能释放闸门；跨代时 Shutdown 已经清过闸门和回调。
                if (owner && System.Threading.Interlocked.Read(ref _sessionGeneration) == generation)
                {
                    System.Threading.Interlocked.Exchange(ref _webStarting, 0);
                    NotifyWebStartCallbacks(started, generation);
                }
            }
        }

        /// <summary>把启动结果通知给所有等待者（设置页重试卡片），回调一律丢到线程池。</summary>
        private static void NotifyWebStartCallbacks(WebServer started, long generation)
        {
            System.Collections.Generic.List<Action<WebServer.ServiceHealth>> callbacks;
            lock (gate)
            {
                if (System.Threading.Interlocked.Read(ref _sessionGeneration) != generation
                    || _webRetryCallbacks.Count == 0) return;
                callbacks = new System.Collections.Generic.List<Action<WebServer.ServiceHealth>>(_webRetryCallbacks);
                _webRetryCallbacks.Clear();
            }
            WebServer.ServiceHealth health;
            try { health = started != null ? WebServer.ProbeHealth() : WebServer.ServiceHealth.NotRunning; }
            catch { health = WebServer.ServiceHealth.Unresponsive; }
            foreach (var callback in callbacks)
            {
                System.Threading.Tasks.Task.Run(() => { try { callback(health); } catch { } });
            }
        }

        private static void StartWebDependents(Context app, MchatBridge expectedBridge = null)
        {
            lock (gate)
            {
                if (_web == null || (expectedBridge != null && !object.ReferenceEquals(Bridge, expectedBridge)) || _webDependentsStarted) return;
                _webDependentsStarted = true;
            }

            try { MusicSync.Start(); }
            catch (Exception ex) { Android.Util.Log.Error("Mchat", "启动 MusicSync 失败: " + ex.ToString()); }
            try { LanShareService.Start(app); }
            catch (Exception ex) { Android.Util.Log.Error("Mchat", "启动文件共享失败: " + ex.ToString()); }
            Perf.Mark("后台：文件共享已启动");
            try { SmsInboxWatcher.EnsureStarted(app); }
            catch (Exception ex) { Android.Util.Log.Error("Mchat", "启动短信监听失败: " + ex.ToString()); }
        }

        /// <summary>WebServer 初始启动失败时由设置页调用；不触碰后台服务全局闸门。</summary>
        public static void RetryWebServer(Context ctx, Action<WebServer.ServiceHealth> onDone = null)
        {
            if (ctx == null) return;
            var app = ctx.ApplicationContext ?? ctx;
            bool missingBridge = false;
            bool existingWeb = false;
            long generation;
            MchatBridge bridge = null;
            lock (gate)
            {
                generation = System.Threading.Interlocked.Read(ref _sessionGeneration);
                if (Bridge == null)
                {
                    missingBridge = true;
                    Android.Util.Log.Warn("Mchat", "RetryWebServer 跳过：Bridge 尚未就绪");
                }
                else if (_web == null)
                {
                    bridge = Bridge;
                    // 交给统一启动器：若后台首启还在重试，回调由那个流程收尾；
                    // 否则这里自己拉起同一套 5 次 / 3 秒策略。
                    if (onDone != null) _webRetryCallbacks.Add(onDone);
                }
                else
                    existingWeb = true;
            }

            if (bridge != null)
            {
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await StartWebServerTracked(app, bridge, generation).ConfigureAwait(false);
                });
                return;
            }

            if (onDone == null) return;
            if (missingBridge)
            {
                System.Threading.Tasks.Task.Run(() => { try { onDone(WebServer.ServiceHealth.NotRunning); } catch { } });
                return;
            }
            if (existingWeb)
                System.Threading.Tasks.Task.Run(() =>
                {
                    WebServer.ServiceHealth h;
                    try { h = WebServer.ProbeHealth(); } catch { h = WebServer.ServiceHealth.Unresponsive; }
                    try { onDone(h); } catch { }
                });
        }


        /// <summary>网页端模式：把 WebView 挂到现有 Bridge 上；传 null 表示解绑。</summary>
        public static void AttachWebView(Android.Webkit.WebView view)
        {
            try { Bridge?.AttachWebView(view); } catch { }
        }

        public static string WebUrl
        {
            get { return "http://127.0.0.1:" + WebServer.Port + "/"; }
        }

        /// <summary>App 完全退出时释放（悬浮窗仍在运行时由调用方决定是否跳过）。</summary>
        public static void Shutdown()
        {
            lock (webStartGate)
            {
                lock (gate)
                {
                    var bridge = Bridge;
                    var web = _web;
                    var prior = _shutdownTask;
                    // 代际 +1：在途的 3 秒退避重试醒来后会发现自己已经过期，
                    // 不再释放新会话的闸门，也不再把失败结果通知给新会话的界面。
                    System.Threading.Interlocked.Increment(ref _sessionGeneration);
                    System.Threading.Interlocked.Exchange(ref _webStarting, 0);
                    _webRetryCallbacks.Clear();
                    Bridge = null;
                    _web = null;
                    _webDependentsStarted = false;
                    Host = null;
                    System.Threading.Interlocked.Exchange(ref _bgStarted, 0);
                    // WebServer.Stop 内部有多处 Wait(2000)/Join(800)，最坏会卡 UI 8 秒以上。
                    // 状态同步清空，真正的端口释放丢后台；下一次启动会先等这个任务完成。
                    _shutdownTask = System.Threading.Tasks.Task.Run(() =>
                    {
                        // 同样有界：旧桥的 Shutdown 若被某个传输层拖住，不能把下一次启动卡死。
                        try { if (prior != null) prior.Wait(5000); } catch { }
                        try { bridge?.Shutdown(); } catch { }
                        try { MusicSync.Stop(); } catch { }
                        try { web?.Stop(); web?.Dispose(); } catch { }
                    });
                }
            }
        }
    }
}
