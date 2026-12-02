using System.Threading;
using Android.App;
using Android.Content;
using Android.Util;

namespace AhoChatA
{
    /// <summary>
    /// 应用内调试入口：供真机自测时显式触发共享管线。接收器不导出，不允许其它应用或局域网设备远程启动摄像头；正式使用应从共享页面启动。
    /// </summary>
    [BroadcastReceiver(Exported = false)]
    [IntentFilter(new[] { "com.Ahochat.android.IPCAM_TEST" })]
    public class CameraTestReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context context, Intent intent)
        {
            Log.Warn("IpCam", "TEST receiver 收到广播 action=" + (intent?.Action ?? "?"));
            var ctx = context?.ApplicationContext ?? context;
            if (ctx == null) { Log.Warn("IpCam", "TEST ctx 为空"); return; }
            new Thread(() =>
            {
                Log.Warn("IpCam", "TEST 后台线程启动，调用 IpCameraServer.Start");
                bool ok = IpCameraServer.Instance.Start(ctx, false, 1280, 720, 30, 4_000_000);
                Log.Warn("IpCam", "TEST 触发启动结果=" + (ok ? "成功" : "失败:" + (IpCameraServer.Instance.LastError ?? "未知")));
            }) { IsBackground = true }.Start();
        }
    }
}
