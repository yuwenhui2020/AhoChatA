# AhoChatA


**Ad-hoc Chat for Android**，一个免服务器、免账号、局域网优先的安卓即时通信工具。

[直接下载](https://gh-proxy.org/https://github.com/yuwenhui2020/AhoChatA/blob/main/com.Ahochat.android.apk)
## 这是什么

两台手机，或者一部手机和一台电脑，只要在同一 Wi-Fi 下就能互相发现，直接聊天、通话、传文件。没有服务器，没有注册，中间也没有云。

这是一个真正的自组织网络。每台设备地位相同，既是客户端，也是路由器，彼此连成一张网。没有路由器、没有任何网络的时候，App 还能用 qaul（libp2p）、蓝牙 mesh 和 WLAN Direct 把设备连起来。跨网段、跨公网时，任何一台设备都能当 **中转站**，把消息转发给不在同一网络的对端。连上中转站只是多开一条联网通信渠道，局域网发现、蓝牙、WLAN Direct 照常工作，本地设备之间依然能直接聊天。

用途很直接。在没有网络覆盖的地方，用 WLAN Direct 重新搭起点对点的连接，把最基本的通信维持住。合规上使用，不用来煽动任何国家的政治体制。

本项目是 AhoChat 家族的 **安卓客户端**，包名 `com.Ahochat.android`，应用名 `AhoChat`。

## 功能一览

| 方面 | 能力 |
| --- | --- |
| 聊天 | 局域网自动发现；私聊、频道、群组；文字、图片、语音、视频、文件；撤回与编辑；三层去重（消息 id、内容、跨频道） |
| 自组网 | 局域网 TCP、qaul / libp2p、蓝牙 mesh（bitchat）、WLAN Direct、静态中转；自动重连、跳数限制、出站队列 |
| 通话 | 语音与视频（H.264，失败自动回退全帧 JPEG） |
| 一起看 / 一起听 | 同步播放，可自由切歌切集，自动对时 |
| 文件与下载 | HTTP 文件分享、FTP、断点续传；内置下载器支持 m3u8、AES-128、多线程分块、限速与后台下载 |
| 共享 | 屏幕共享 / 投屏、IP 摄像头（手机当局域网视频源）、实时画板、带指北针雷达的位置共享 |
| 远程控制 | 手机控电脑，电脑控手机（无障碍 + 录屏 + H.264 编码） |
| 浏览器 | ABP 广告过滤、油猴脚本（GM_* 接口）、阅读模式、网页翻译、长截图、网页转 PDF、无痕、多标签 |
| 阅读 | TXT / EPUB / PDF / FB2 / Markdown，兼容别人的书源，网页上传与整本缓存，在线小说按章解析下载 |
| 影音 | 本地音乐 / 视频播放、歌词与封面、歌单、在线视频源（TVBox 订阅）、投屏 |
| 系统周边 | DNS VPN 广告过滤（DoH / DoT）、短信转发、通知转发、悬浮窗、开机自启、后台服务 |
| 界面 | 中英双语，随系统语言自动切换，也可在「我的 → 语言」手动改；日间 / 夜间主题 |

## 网络与中转

跨网段或者跨公网通信，靠的是中转。App 把中转做成了两种写法，粘贴地址时自动识别，不用记端口，也不用担心协议选错。

### 两种中转地址写法

带 `http://` 或 `https://` 前缀的地址走 **HTTP 中转**。没写端口时默认补 `7790`，这正是 App 对外网关端口，复制到就能用。地址后面还能带路径前缀，方便挂在已有站点下面。例如 `http://192.168.1.23` 等价于 `http://192.168.1.23:7790`，显式写出的端口始终优先。

不带前缀的裸地址走 **原来的 TCP 中转**，写法和以前一样。IPv4、域名、自定义端口比如 `192.168.1.23:45778`，IPv6 用方括号 `[fd00::1]:45778`。端口留空就补默认值。

两种写法用的是同一套帧格式，4 字节大端头长加 UTF8 JSON 头，再加 4 字节大端体长和二进制体。端到端加密、去重、跳数限制、mesh 频道约束全部保持不变，换写法不改语义。

### 自动协商

HTTP 中转连上后优先用 WebSocket 全双工通道。握手失败或者链路断开，自动回退到 POST 推送加长轮询拉取，保证在只放行普通 HTTP 的环境里也能收发。程序每隔一段时间重新探测 WebSocket，探测成功就切回低延迟通道，整个过程不用手动干预。

网关在 `7790` 和 `7791` 上提供 `/relay/ws`、`/relay/push`、`/relay/pull` 三个端点，都是标准 HTTP 接口。流量是普通 HTTP 请求和响应，可以由标准 HTTP 反向代理转发。公开说明里不提及任何具体服务商。

### 在 App 里配置

设置页的「中转站」区域会显示本机 IPv4、IPv6 和 HTTP 网关地址，点一下就能复制。粘别人的地址时，带 `http(s)` 前缀的走新通道，不带前缀的走原 TCP。可以添加多个，断线自动重连。本机中转默认开启，其他设备复制本机地址就能经本机联机。

### 网页端聊天界面

浏览器打开 `http://手机IP:7790` 就是网页版聊天界面。消息收发走同源 HTTP 长轮询，宿主 App 负责把消息送上中转，所以网页端不需要自己再建一条 WebSocket。

这一版给聊天界面补上了中转的可视化和操作入口。顶栏多了一个中转小标签，颜色直接说明当前通道。绿色是 WebSocket，橙色是长轮询，灰色是还没连上或者没配置。点这个标签会打开「工具 → 频道」，那里能看到每条中转的实时状态，也能直接添加和删除中转地址。不再需要回到 App 设置页才能改中转。

工具面板的频道页同时显示 qaul、局域网链路和双通道开关，中转信息和它们放在一起。状态栏在连接断开时会明确提示正在重连，发送失败会给出系统提示条。

## 摄像头与屏幕共享

| 功能 | 实现与行为 |
| --- | --- |
| 摄像头共享 | Camera2 采集加 MediaCodec 硬编 H.264；局域网 HTTP 提供 `/cam/` 播放页、`/cam/live.ts` 与 `/cam/stream.h264`，UDP `7791` 广播 `LANCAM` 发现信标。Camera 权限在用户启动时申请，停止操作可从共享页或前台通知执行。 |
| 屏幕共享 | 使用 Android `MediaProjection` 系统授权，不依赖厂商投屏协议；每次新开屏幕共享都必须由用户重新确认授权。先启动 `mediaProjection` 前台服务再消费一次性授权 token，采集和推流由 `IpCameraServer` 完成。 |
| 后台运行 | 摄像头和屏幕共享分别使用 `camera` / `mediaProjection` 前台服务与仅保持 CPU 的 partial WakeLock；退出共享页不会主动停止共享，通知栏提供停止入口。共享关闭或前台服务销毁时释放采集资源。 |
| 设备兼容 | 摄像头硬件是可选项，没有摄像头的设备仍可作为查看端。摄像头服务 Android 11+ 显式使用 camera 前台服务类型，屏幕采集需要系统 MediaProjection 授权。 |

`Painter/androidapp` 参考目录是从本项目裁剪出的摄像头推流样例，其 README 明确说明已经移除手机屏幕共享。本项目吸收了点击原生预览全屏的交互，保留独立的 MediaProjection 授权和生命周期。相机运行中切画质会重新选择真实采集尺寸，旋转更新显示元数据，屏幕切档和旋转保留同一个 VirtualDisplay。共用播放器区分静止画面与媒体断流，支持 WebCodecs 队列和 MSE 回退，fMP4 等待真实关键帧并使用实际采集 PTS，TCP 写失败后重连避免半包污染。配置、协议和验证命令见[摄像头与屏幕共享说明](docs/media-sharing.md)。

### 网络与频道规则

| 规则 | 说明 |
| --- | --- |
| 蓝牙原则 | 蓝牙链路采用 bitchat 的 BLE GATT mesh，每台设备既是 GATT 服务端（广播）也是中心端（扫描连接），文字消息逐跳中继。安装包通过系统蓝牙分享或局域网 HTTP 发送，不走 bitchat 文件协议。 |
| 局域网定义 | 只有双向可达的设备才算局域网，靠 hello ↔ probe ↔ hello 握手确认。同一台机器不同网卡下的设备算一个局域网，WLAN Direct 对端当作另一块网卡，同样属于局域网。 |
| mesh 频道 | 默认 `chan:mesh` 的消息 **永不过中转**，只在双向确认的局域网设备之间传递，不经 qaul 公共节点、静态中转或蓝牙跳数。 |
| 中转模式 | 连接中转站只是增加一条联网通信渠道，局域网组播、BLE 广播扫描、WLAN Direct 发现和 mDNS 全部保留，本地设备仍可发现，局域网聊天（含私聊）照常工作。中转那边的远端设备不进入本地发现列表，中转只当传输用。 |
| 临时频道 | 加入的频道退出时 **不保存** 到本地，下次启动只重建内置的 `mesh` 默认频道。 |

### 分享本应用

「我的 → 关于 → 分享」提供三种方式，加速安装链接、系统分享面板里的本地安装包（可选蓝牙目标）、把安装包复制进网页 `/file` 局域网分享根目录。

## 目录速览

```
AhoChatA.sln / .csproj   解决方案与工程（包名 com.Ahochat.android）
MchatBridge.cs           多链路收发、去重、加密、中转
RelayHttpTransport.cs    HTTP(S) 中转传输层（WS 优先，长轮询兜底）
WebServer*.cs            内嵌 HTTP / HTTPS 网关与网页端 API
ChatActivity.cs          主界面，消息 / 设备 / 服务 / 我的
BaseActivity.cs          统一基类，主题、系统栏、语言刷新
L10n.cs / L10n.Dict.cs   运行时多语言层与中英对照表
Libp2p/ Qaul/ Bitchat/   qaul、蓝牙、WLAN Direct 传输
Chat/ Music/ Reader/ Vod/ 聊天辅助、音乐、阅读、影视模块
Assets/webui/            内嵌网页端（聊天、设置、阅读器、播放器）
Assets/www/              App 内嵌 WebView 用的旧版 SPA
docs/media-sharing.md    摄像头与屏幕共享说明
docs/screenshots/        README 截图
build.bat                构建 / 签名 / 安装脚本
```

## 技术栈

| 项 | 说明 |
| --- | --- |
| 平台 | Android，`minSdk 21` / `targetSdk 33` |
| 框架 | Xamarin.Android，传统 `.csproj` 工程，`MonoAndroid v13.0` |
| 界面 | 原生 View 体系加自绘图标（`DesignSystem.cs` / `Icons.cs`），不用 Xamarin.Forms |
| 网页端 | 内嵌 `WebServer`（HTTP + WebSocket）提供 `Assets/www` 和 `Assets/webui` |
| 打包 | MSBuild → zipalign → apksigner，`build.bat` 一键完成 |

端口一览 `45777/UDP` 发现（组播 `224.0.0.167`）、`45778/TCP` 自有帧、`7790` 网页网关与 `/relay/*` HTTP(S) 中转端点、`7791` HTTPS 网关、`6800` 内嵌 SPA、`9200` qaul 节点。

## 构建

环境要求。

| 组件 | 版本 / 默认路径 |
| --- | --- |
| Visual Studio 2022 | MSBuild（`C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin`） |
| Android SDK | API 33（`C:\Program Files (x86)\Android\android-sdk`），build-tools 35.0.0 |
| JDK | 17（`C:\Program Files\Java\jdk-17.0.1`） |

```bat
build.bat            :: 编译 + 签名 + 安装到已连接手机
build.bat -n         :: 只编译 + 签名（产物 dist\com.Ahochat.android.apk）
build.bat clean      :: 全量重编
build.bat --help     :: 查看全部参数
```

首次构建自动还原 NuGet 包，也可以直接用 Visual Studio 打开 `AhoChatA.sln`。在 MIUI 上 `adb install` 可能报 `INSTALL_FAILED_USER_RESTRICTED`，把 APK 推到手机后用系统安装器安装，或对已安装的同签名包用 `adb install -r` 覆盖。

## 多语言

界面文案以中文为源，运行时经 `L10n.T("中文")` 查表替换，表在 `L10n.Dict.cs`。中文环境原样返回，英文环境查表翻译，查不到回退中文，所以不会出现空白或异常。生效点有三处，界面建好后遍历视图树，`L10n.Toast` / `L10n.Dialog` 统一入口，以及动态文案的内联 `L10n.T`。各界面标题、无障碍说明另提供 `values`（英文）和 `values-zh`（中文）资源。

内嵌网页端从 `http://手机IP:7790` 访问，以应用显示的实际网关端口为准，`6789` 是原始 Web 引擎端口。网页多语言是独立的一层，`Assets/webui/js/i18n.js` 内有 883 条中英对照，跟随浏览器语言自动切换，也可用 `?lang=zh` / `?lang=en` 或 `localStorage['ahochat.lang']` 覆盖，翻译通过 DOM 监听完成，新渲染的文案同样生效。聊天正文、书籍正文、文件名、设备名这些用户数据一律不翻译。旧版 SPA 目录 `Assets/www` 有同样的一套，532 条。

## 许可

MIT License，详见 [LICENSE](LICENSE)。

---

## English

### What is this

**AhoChatA** (*ad-hoc chat, Android*) is a self-organising messenger for Android. Two phones, or a phone and a PC, on the same Wi-Fi find each other and start chatting, calling and swapping files right away. There is no server, no sign-up, and no cloud in the middle.

This is a true ad-hoc network. Every device is fully equal, acting as both client and router, forming a peer-to-peer mesh. Without a router or any network it still links devices through **qaul (libp2p)**, **Bluetooth mesh** and **WLAN Direct**. Across subnets or over the internet, any device can act as a **relay** and forward messages to peers on other networks. Connecting to a relay only adds an online communication channel. LAN discovery, Bluetooth and WLAN Direct keep working, and local devices can still chat directly.

The purpose is to rebuild peer-to-peer networks with **WLAN Direct** in areas without connectivity, restoring basic communications. Use it in compliance with the law, and never to incite the political system of any country.

This repository is the **Android client** of the AhoChat family. Package `com.Ahochat.android`, app name `AhoChat`.

### Features

| Area | Highlights |
| --- | --- |
| Chat | Automatic LAN discovery; private chats, channels and groups; text, photos, voice, video and files; recall and edit; three-layer de-duplication (id, content, cross-channel) |
| Mesh | LAN TCP, qaul / libp2p, Bluetooth mesh (Bitchat), WLAN Direct, static relays; auto-reconnect, hop limits, outbound queue |
| Calls | Voice and video (H.264 with automatic fallback to full-frame JPEG) |
| Watch / listen together | Synchronised playback, free to switch songs or episodes, automatic clock alignment |
| Files & downloads | HTTP file sharing, FTP, resumable transfers; built-in downloader with m3u8, AES-128, multi-threaded chunks, speed limits and background downloads |
| Sharing | Screen sharing / casting, IP camera (phone as a LAN video source), live drawing board, location sharing with a compass radar |
| Remote desktop | Control a PC from the phone, or let a PC control the phone (accessibility + screen recording + H.264 codec) |
| Browser | ABP ad blocking, user scripts (GM_* APIs), reader mode, page translation, long screenshots, page-to-PDF, incognito, tabs |
| Reader | TXT / EPUB / PDF / FB2 / Markdown, legado-compatible book sources, web upload, whole-book caching, chapter-by-chapter download of online novels |
| Media | Local music / video playback, lyrics and covers, playlists, online video sources (TVBox feeds), casting |
| System extras | DNS VPN ad filtering (DoH / DoT), SMS forwarding, notification relay, floating window, boot autostart, background service |
| UI | Chinese / English, switched automatically by system language or manually under **Me → Language**; light and dark themes |

### Network and relays

Cross-network messaging runs through relays. The app accepts two address forms, detects which one you pasted, and picks the right transport. No port hunting, no manual protocol choice.

**Addresses with an `http://` or `https://` prefix** use the new HTTP relay. When no port is written, `7790` is filled in automatically. That is the app's own gateway port, so a copied address just works. An optional path prefix lets you mount the relay under an existing site. For example `http://192.168.1.23` is treated as `http://192.168.1.23:7790`, and an explicit port always wins.

**Addresses without a prefix** use the original TCP relay, written exactly as before. IPv4, domain names and custom ports such as `192.168.1.23:45778` work, and IPv6 uses brackets like `[fd00::1]:45778`. An empty port falls back to the default.

Both forms carry the same frame, a 4-byte big-endian header length plus a UTF8 JSON header, then a 4-byte big-endian body length and the binary body. End-to-end encryption, de-duplication, hop limits and mesh channel rules are unchanged. Switching the address form never changes the semantics.

**Auto-negotiation** prefers a full-duplex WebSocket. When the handshake fails or the link drops, the app falls back to POST push plus long polling, so ordinary HTTP-only environments still work. It probes WebSocket periodically and switches back once the upgrade succeeds, with no manual intervention.

The gateway exposes `/relay/ws`, `/relay/push` and `/relay/pull` on `7790` and `7791`. All three are plain HTTP endpoints and can be forwarded by a standard HTTP reverse proxy. Public documentation does not name any specific provider.

**In the app**, the relay section of the settings screen shows this device's IPv4, IPv6 and HTTP gateway addresses, each copyable with a tap. When adding a relay, an http(s) prefix selects the new transport and a bare address keeps the original TCP one. Multiple relays are supported and reconnect automatically. Relaying on this device is on by default, so other devices can copy its address and connect through it.

**In the web chat interface**, opening `http://phone-ip:7790` gives you the browser client. Messages use same-origin HTTP long polling and the host app puts them on the relay, so the browser does not need its own WebSocket. This release adds relay visibility and controls to the chat screen. A small relay badge in the top bar shows the current channel by colour. Green is WebSocket, orange is long polling, and grey means not connected or not configured. Tapping it opens **Tools → Channel**, where you can see the live state of every relay and add or remove addresses. You no longer need to go back to the app settings just to change a relay. The Channel tab also lists qaul and LAN links with the dual-channel switch, and the status bar clearly reports reconnects while send failures surface as a system tip.

### Camera and screen sharing

- **Camera** Camera2 capture plus MediaCodec H.264. The LAN HTTP gateway exposes `/cam/`, `/cam/live.ts` and `/cam/stream.h264`, with `LANCAM` discovery beacons on UDP 7791. Camera permission is requested when the user starts sharing.
- **Screen** Android MediaProjection with explicit system consent for each new session. The app starts a `mediaProjection` foreground service before consuming the one-use authorisation token.
- Both streams use their typed foreground service and a CPU-only partial WakeLock, continue when the share page is left, and can be stopped from the foreground notification. The supplied `Painter/androidapp` reference is a camera-only sample. Its tap-to-fullscreen native preview interaction is adapted here while AhoChatA keeps its separate MediaProjection flow.
- Camera quality changes reselect a supported capture size; rotation updates display metadata. Screen quality and rotation changes retain the same VirtualDisplay. Camera2 callbacks and service cleanup are scoped to their capture session.
- The shared web player distinguishes a static screen from stalled media, handles encoder and session changes, bounds WebCodecs queues with MSE fallback, and starts sparse screen fragments promptly. MP4 fragments wait for a real keyframe and use actual capture PTS. Failed TCP writes close the connection so partial packets cannot corrupt later frames.
- Configuration, comparison notes, protocols and verification commands are in the [camera and screen-sharing notes](docs/media-sharing.md).

### Network and channel rules

| Rule | Details |
| --- | --- |
| Bluetooth principle | The Bluetooth link uses **bitchat**'s BLE GATT mesh. Every device is both a GATT server (advertising) and a central (scanning and connecting), relaying text messages hop by hop. Installer files are shared via the system Bluetooth share sheet or LAN HTTP, not a bitchat file protocol. |
| LAN definition | Only **bidirectionally reachable** devices count as LAN, confirmed by a hello ↔ probe ↔ hello handshake. Devices behind **different network interfaces of the same machine** form one LAN. **WLAN Direct** peers count as another interface and belong to the LAN too. |
| mesh channel | Messages in the default `chan:mesh` **never traverse a relay**. They stay inside the LAN between bidirectionally confirmed devices, never via qaul public nodes, static relays or Bluetooth hops. |
| Relay mode | Connecting to a relay only **adds an online communication channel**. LAN multicast, BLE advertising and scanning, WLAN Direct discovery and mDNS stay on, local devices are still discoverable, and LAN chats including DMs keep working. Remote devices behind the relay are excluded from local discovery. The relay is used purely as a transport. |
| Ephemeral channels | Joined channels are **not saved on exit**. Only the built-in `mesh` default channel is recreated at next launch. |

**LAN scope** means bidirectional reachability is required, devices under different NICs of the same host form one LAN, and WLAN Direct devices are treated as a separate NIC and are equally part of the LAN.

### Sharing this app

**Me → About → Share** offers three channels, an accelerated install link, the local installer via the system share sheet including Bluetooth targets, and copying the installer into the web `/file` LAN share root.

### Stack

| Item | Notes |
| --- | --- |
| Platform | Android, `minSdk 21` / `targetSdk 33` |
| Framework | Xamarin.Android, classic `.csproj`, `MonoAndroid v13.0` |
| UI | Native views with hand-drawn icons (`DesignSystem.cs` / `Icons.cs`), no Xamarin.Forms |
| Web | Embedded `WebServer` (HTTP + WebSocket) serving `Assets/www` and `Assets/webui` |
| Packaging | MSBuild → zipalign → apksigner, all driven by `build.bat` |

Ports `45777/UDP` discovery (multicast 224.0.0.167), `45778/TCP` native frames, `7790` web gateway with `/relay/*` HTTP(S) relay endpoints, `7791` HTTPS gateway, `6800` embedded SPA, `9200` qaul node.

### Build

Requirements.

| Component | Version / default path |
| --- | --- |
| Visual Studio 2022 | MSBuild (`C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin`) |
| Android SDK | API 33 (`C:\Program Files (x86)\Android\android-sdk`), build-tools 35.0.0 |
| JDK | 17 (`C:\Program Files\Java\jdk-17.0.1`) |

```bat
build.bat            :: build + sign + install to a connected phone
build.bat -n         :: build + sign only (output dist\com.Ahochat.android.apk)
build.bat clean      :: full rebuild
build.bat --help     :: all options
```

NuGet packages are restored automatically on the first build. You can also open `AhoChatA.sln` in Visual Studio. On MIUI, `adb install` may fail with `INSTALL_FAILED_USER_RESTRICTED`. Push the APK and use the system installer, or use `adb install -r` to update an already installed build with the same signature.

### Localisation

UI strings are authored in Chinese and translated at runtime by `L10n.T("中文")` through the table in `L10n.Dict.cs`. Chinese mode returns the original text, English mode looks it up and falls back to Chinese when a string is missing, so there are no blanks or crashes. It applies in three places, a view-tree pass after each screen is built, the shared `L10n.Toast` / `L10n.Dialog` entry points, and inline `L10n.T` calls for dynamically refreshed text. Screen titles and accessibility descriptions are provided as `values` (English) and `values-zh` (Chinese) resources.

The built-in web UI is at `http://<phone-ip>:7790` using the actual gateway port shown in the app. Port `6789` is the raw web engine port. The web layer has its own setup, `Assets/webui/js/i18n.js` ships 883 zh → en entries, follows the browser language, and can be overridden with `?lang=zh` / `?lang=en` or `localStorage['ahochat.lang']`. Translation runs through a DOM observer, so freshly rendered text is covered too. User data such as message bodies, book text, file names and device names is never translated. The legacy SPA under `Assets/www` has the same setup with 532 entries.

### Layout

```
AhoChatA.sln / .csproj   solution and project (package com.Ahochat.android)
MchatBridge.cs           multi-link transport, de-duplication, crypto, relay
RelayHttpTransport.cs    HTTP(S) relay transport (WebSocket first, long polling fallback)
WebServer*.cs            embedded HTTP / HTTPS gateway and web UI APIs
ChatActivity.cs          main screen, Messages / Devices / Services / Me
BaseActivity.cs          shared base, theme, system bars, language refresh
L10n.cs / L10n.Dict.cs   runtime localisation and the zh → en table
Libp2p/ Qaul/ Bitchat/   qaul, Bluetooth and WLAN Direct transports
Chat/ Music/ Reader/ Vod/ chat helpers, music, reader, video modules
Assets/webui/            built-in web UI (chat, settings, reader, player)
Assets/www/              legacy SPA for the in-app WebView
docs/media-sharing.md    camera and screen-sharing notes
docs/screenshots/        screenshots used by this README
build.bat                build / sign / install script
```

### Changelog

**1.0.4**
- Relay addresses accept `http://` and `https://` prefixes. With no port written, `7790` is filled in automatically so you do not have to look for it. A bare `IP:port` address keeps the original TCP relay.
- HTTP relays prefer a full-duplex WebSocket, fall back to POST push plus long polling when the upgrade fails or the link drops, and switch back once WebSocket recovers. Traffic is plain HTTP and can be forwarded by a standard HTTP reverse proxy.
- The relay settings screen shows a copyable local HTTP gateway address and accepts pasted URLs directly.
- The web chat interface gains a relay status badge with colour-coded channels and relay add/remove controls under Tools → Channel. The status bar reports reconnects and send failures more clearly.
- Shelf "Parse" downloads online novels chapter by chapter, with support for multiple Biquge sites, paginated TOC and content, and chapter previews; parsed and searched books are added to the shelf by default with real cover art.
- Downloaded reading files now offer "Add to Shelf / Read Now" instead of "Open File". Downloaded music, photos and videos are automatically registered in the local media library.
- Built-in browser long-press shows one unified menu with tab actions, download, copy link, share, copy and search text, and hide element. The ad-rule selector targeting bug is fixed.
- Further iOS-native refinements across music, reader, video and shared UI, plus bookshelf button alignment and subtitle inset fixes.

**1.0.3**
- Shelf "Parse" downloads online novels chapter by chapter with multi-site adaptation.
- Downloaded reading files gained shelf and direct-read actions, and downloaded media entered the local library automatically.
- Browser long-press was unified into a single menu.
- iOS-native refinements across music, reader, video and shared UI.

**1.0.2**
- Fixed chat channels, language switching and slow splash startup.
- Built-in browser ad blocking is now off by default, preserving manual choices.
- Music and video UI refined in iOS style with bottom action sheets.
- README screenshots recaptured from a real device in both Chinese and English.

**1.0.1**
- Web chat UI aligned with the native app, iOS blue bubbles, round avatars, five-minute time separators.
- Downloaded media auto-refreshes, is marked local, and can be shared to a channel or external app.
- Fixed browser JS pop-ups opening in the background with a stale tab count, and dark-mode toolbar icons.
- Added auto-update manager and an About screen.
- Added app sharing via install link, Bluetooth and LAN file share.
- mesh became LAN-only with bidirectional confirmation and is never relayed. Connecting a relay only adds an online channel without disabling local discovery, and relay-side devices are kept out of discovery. Channels are cleared on exit.
- Fixed FileProvider notification crash, translation callback thread, m3u8 misdetection and retry context loss.

### License

MIT. See [LICENSE](LICENSE).
