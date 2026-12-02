using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AhoChatA
{
    /// <summary>Validates the HTTP response headers for the native H.264 camera viewer.</summary>
    public static class CameraStreamHttp
    {
        public const string StreamPath = "/cam/stream.h264";
        public const int MaxHeaderBytes = 8192;

        /// <summary>
        /// Reads only through the HTTP header terminator. Reading one byte at a time ensures
        /// that the first byte of the H.264 body remains available to the caller.
        /// </summary>
        public static ResponseResult ReadResponse(Stream stream)
        {
            if (stream == null)
                return new ResponseResult(0, null, "No response stream was provided.", false);
            if (!stream.CanRead)
                return new ResponseResult(0, null, "The response stream is not readable.", false);

            var header = new StringBuilder();
            try
            {
                for (int total = 0; total < MaxHeaderBytes; total++)
                {
                    int value = stream.ReadByte();
                    if (value < 0)
                        return new ResponseResult(0, null, "The HTTP response ended before its headers were complete.", false);

                    header.Append((char)value);
                    int length = header.Length;
                    if (length >= 4 && header[length - 4] == '\r' && header[length - 3] == '\n'
                        && header[length - 2] == '\r' && header[length - 1] == '\n')
                        return ParseHeaders(header.ToString());
                }
            }
            catch (Exception ex)
            {
                return new ResponseResult(0, null, "Could not read HTTP response headers: " + ex.Message, false);
            }

            return new ResponseResult(0, null, "The HTTP response headers exceeded the size limit.", false);
        }

        private static ResponseResult ParseHeaders(string rawHeaders)
        {
            string headerText = rawHeaders.Substring(0, rawHeaders.Length - 4);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
                return new ResponseResult(0, null, "The HTTP response has no status line.", false);

            string[] statusParts = lines[0].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int statusCode;
            if (statusParts.Length < 2 || !statusParts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase)
                || statusParts[1].Length != 3
                || !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out statusCode)
                || statusCode < 100 || statusCode > 599)
                return new ResponseResult(0, null, "The HTTP response status line is invalid.", false);

            string contentType = null;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                int colon = line.IndexOf(':');
                if (colon <= 0)
                    return new ResponseResult(statusCode, null, "The HTTP response contains a malformed header.", false);

                if (string.Equals(line.Substring(0, colon).Trim(), "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    if (contentType != null)
                        return new ResponseResult(statusCode, null, "The HTTP response contains multiple Content-Type headers.", false);
                    contentType = line.Substring(colon + 1).Trim();
                }
            }

            string mimeType = null;
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                int parameterStart = contentType.IndexOf(';');
                mimeType = (parameterStart >= 0 ? contentType.Substring(0, parameterStart) : contentType)
                    .Trim().ToLowerInvariant();
            }

            bool isHtml = string.Equals(mimeType, "text/html", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mimeType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);
            bool authorizationRequired = statusCode == 401 || statusCode == 403 || isHtml;

            if (statusCode != 200)
            {
                string error = authorizationRequired
                    ? "The camera server requires authorization (HTTP " + statusCode.ToString(CultureInfo.InvariantCulture) + ")."
                    : "The camera server returned HTTP " + statusCode.ToString(CultureInfo.InvariantCulture) + ".";
                return new ResponseResult(statusCode, mimeType, error, authorizationRequired);
            }

            if (isHtml)
                return new ResponseResult(statusCode, mimeType, "The server returned an HTML page instead of an H.264 stream.", true);
            if (!string.Equals(mimeType, "video/h264", StringComparison.OrdinalIgnoreCase))
                return new ResponseResult(statusCode, mimeType, "The server response is not video/h264.", false);

            return new ResponseResult(statusCode, mimeType, null, false);
        }

        public sealed class ResponseResult
        {
            internal ResponseResult(int statusCode, string mimeType, string error, bool authorizationRequired)
            {
                StatusCode = statusCode;
                MimeType = mimeType;
                Error = error;
                RequiresAuthorization = authorizationRequired;
            }

            public int StatusCode { get; private set; }
            public string MimeType { get; private set; }
            public string Error { get; private set; }
            public bool RequiresAuthorization { get; private set; }
            public bool IsSuccess { get { return Error == null; } }
        }
    }
}
