namespace AhoChatA
{
    // Android-independent discovery, HTTP, sizing, muxing and sender code is linked here.
    internal static class IpCameraServer { public const int BeaconPort = 7791; }
    internal static class DeviceStatus { public static string Ip = "192.0.2.1"; }
    internal static class L10n { public static string T(string text) => text; }
}

namespace Android.Util
{
    internal static class Log { public static void Warn(string tag, string text) { } }
}
