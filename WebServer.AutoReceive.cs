using System;
using System.IO;
using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;

namespace AhoChatA
{
    public sealed partial class WebServer
    {
        /// <summary>
        /// GET 读取自动接收配置；POST 修改 {enabled:bool, dir:string}。
        /// 供对外网页（webui）与 App 内网页统一使用。
        /// </summary>
        private void ServeAutoReceiveApi(HttpListenerContext ctx, HttpListenerRequest req)
        {
            var res = ctx.Response;
            try
            {
                if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    string body;
                    using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
                        body = sr.ReadToEnd();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var o = JObject.Parse(body);
                        var en = o["enabled"];
                        if (en != null && (en.Type == JTokenType.Boolean))
                            AutoReceiveSettings.Enabled = (bool)en;
                        var dir = o["dir"];
                        if (dir != null && dir.Type == JTokenType.String)
                            AutoReceiveSettings.Dir = (string)dir;
                    }
                }
                var json = "{\"enabled\":" + (AutoReceiveSettings.Enabled ? "true" : "false") +
                           ",\"dir\":" + Json(AutoReceiveSettings.Dir) +
                           ",\"defaultDir\":" + Json(AutoReceiveSettings.DefaultDir) + "}";
                WriteJson(res, json);
            }
            catch (Exception ex)
            {
                WriteJson(res, "{\"ok\":false,\"error\":" + Json(ex.Message) + "}");
            }
        }

        /// <summary>
        /// 中转站配置 API。
        /// GET  读取列表与当前通道模式（websocket / longpoll / tcp / off）。
        /// POST {op:"add"|"remove", address:"..."} 修改中转地址。
        /// 带 http(s) 前缀的地址走 HTTP 中转（缺省端口 7790，自动协商 WS/长轮询）；
        /// 无前缀的 IP:端口 保持原 TCP 中转。供网页端聊天界面展示与配置。
        /// </summary>
        private void ServeRelayApi(HttpListenerContext ctx, HttpListenerRequest req)
        {
            var res = ctx.Response;
            string error = null;
            try
            {
                if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    string body;
                    using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
                        body = sr.ReadToEnd();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var o = JObject.Parse(body);
                        var op = (string)o["op"];
                        var address = (string)o["address"];
                        address = (address ?? "").Trim();
                        if (string.IsNullOrEmpty(address))
                        {
                            error = "address is required";
                        }
                        else if (string.Equals(op, "add", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!bridge.AddStaticRelay(address, 0)) error = "invalid relay address";
                        }
                        else if (string.Equals(op, "remove", StringComparison.OrdinalIgnoreCase))
                        {
                            string h; int p; string url;
                            MchatBridge.ParseRelayAddress(address, out h, out p, out url);
                            bridge.RemoveStaticRelay(address, p > 0 ? p : 0);
                        }
                        else
                        {
                            error = "unknown op";
                        }
                    }
                    else error = "empty body";
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            try
            {
                var json = Json(bridge.RelayStatus());
                if (!string.IsNullOrEmpty(error))
                    json = json.Substring(0, json.Length - 1) + ",\"error\":" + Json(error) + "}";
                WriteJson(res, json);
            }
            catch (Exception ex)
            {
                WriteJson(res, "{\"ok\":false,\"error\":" + Json(ex.Message) + "}");
            }
        }
    }
}
