using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using FM27RTE.Shared;

namespace FM27RTE.Plugin
{
    internal class HttpRequestData
    {
        public string Method = "GET";
        public string Path = "/";
        public Dictionary<string, string> Query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Body = "";
    }

    internal class HttpResponseData
    {
        public int Status = 200;
        public string Body = "{}";
        public static HttpResponseData Json(object o, int status = 200) =>
            new HttpResponseData { Status = status, Body = System.Text.Json.JsonSerializer.Serialize(o, RteProtocol.Json) };
        public static HttpResponseData Error(string message, int status) => Json(new ErrorDto { Error = message }, status);
    }

    /// <summary>
    /// Минимальный HTTP/1.1 сервер на TcpListener. Слушает только 127.0.0.1,
    /// не требует прав администратора (в отличие от HttpListener / http.sys).
    /// </summary>
    internal class MiniHttpServer
    {
        private const int MaxBody = 1024 * 1024;
        private readonly TcpListener _listener;
        private readonly string _token;
        private readonly ManualLogSource _log;
        private readonly Func<HttpRequestData, HttpResponseData> _handler;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        public MiniHttpServer(int port, string token, ManualLogSource log, Func<HttpRequestData, HttpResponseData> handler)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _token = token;
            _log = log;
            _handler = handler;
        }

        public void Start()
        {
            _listener.Start();
            Task.Run(AcceptLoop);
        }

        public void Stop()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch { if (_cts.IsCancellationRequested) return; continue; }
                _ = Task.Run(() => Serve(client));
            }
        }

        private void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    var stream = client.GetStream();
                    var req = Read(stream);
                    HttpResponseData resp;
                    if (req == null)
                        resp = HttpResponseData.Error("bad request", 400);
                    else if (!req.Headers.TryGetValue(RteProtocol.TokenHeader, out var tok) || tok != _token)
                        resp = HttpResponseData.Error("Неверный токен", 401);
                    else
                    {
                        try { resp = _handler(req); }
                        catch (Exception ex)
                        {
                            _log.LogError("[FM27 RTE] Ошибка API: " + ex);
                            resp = HttpResponseData.Error(ex.Message, 500);
                        }
                    }
                    Write(stream, resp);
                }
                catch (Exception ex)
                {
                    _log.LogDebug("[FM27 RTE] соединение: " + ex.Message);
                }
            }
        }

        private static HttpRequestData Read(NetworkStream stream)
        {
            var headerBytes = new List<byte>(1024);
            bool complete = false;
            while (headerBytes.Count < 16384)
            {
                int b = stream.ReadByte();
                if (b < 0) return null;
                headerBytes.Add((byte)b);
                int n = headerBytes.Count;
                if (n >= 4 && headerBytes[n - 4] == '\r' && headerBytes[n - 3] == '\n'
                           && headerBytes[n - 2] == '\r' && headerBytes[n - 1] == '\n')
                {
                    complete = true;
                    break;
                }
            }
            if (!complete) return null;

            var lines = Encoding.UTF8.GetString(headerBytes.ToArray()).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;

            var req = new HttpRequestData { Method = first[0].ToUpperInvariant() };
            var target = first[1];
            var q = target.IndexOf('?');
            req.Path = Uri.UnescapeDataString(q >= 0 ? target.Substring(0, q) : target);
            if (q >= 0)
            {
                foreach (var pair in target.Substring(q + 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    var k = Uri.UnescapeDataString((eq >= 0 ? pair.Substring(0, eq) : pair).Replace('+', ' '));
                    var v = eq >= 0 ? Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' ')) : "";
                    req.Query[k] = v;
                }
            }
            for (int i = 1; i < lines.Length; i++)
            {
                var c = lines[i].IndexOf(':');
                if (c > 0) req.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            if (req.Headers.TryGetValue("Transfer-Encoding", out var te) && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var body = new MemoryStream();
                while (true)
                {
                    var sizeLine = ReadLine(stream);
                    if (sizeLine == null) return null;
                    var semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    if (!int.TryParse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0) return null;
                    if (size == 0) { while (!string.IsNullOrEmpty(ReadLine(stream))) { } break; } // трейлеры до пустой строки
                    if (body.Length + size > MaxBody) return null;
                    var chunk = new byte[size];
                    int got = 0;
                    while (got < size)
                    {
                        int n = stream.Read(chunk, got, size - got);
                        if (n <= 0) return null;
                        got += n;
                    }
                    body.Write(chunk, 0, size);
                    ReadLine(stream); // CRLF после куска
                }
                req.Body = Encoding.UTF8.GetString(body.ToArray());
            }
            else if (req.Headers.TryGetValue("Content-Length", out var lenStr) && int.TryParse(lenStr, out var len) && len > 0)
            {
                if (len > MaxBody) return null;
                var buf = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = stream.Read(buf, read, len - read);
                    if (n <= 0) return null;
                    read += n;
                }
                req.Body = Encoding.UTF8.GetString(buf);
            }
            return req;
        }

        private static string ReadLine(Stream stream)
        {
            var sb = new StringBuilder();
            while (sb.Length < 1024)
            {
                int b = stream.ReadByte();
                if (b < 0) return sb.Length > 0 ? sb.ToString() : null;
                if (b == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)b);
            }
            return null;
        }

        private static void Write(Stream stream, HttpResponseData resp)
        {
            var body = Encoding.UTF8.GetBytes(resp.Body ?? "");
            var head = $"HTTP/1.1 {resp.Status} {Reason(resp.Status)}\r\n" +
                       "Content-Type: application/json; charset=utf-8\r\n" +
                       $"Content-Length: {body.Length}\r\n" +
                       "Connection: close\r\n\r\n";
            var h = Encoding.ASCII.GetBytes(head);
            stream.Write(h, 0, h.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static string Reason(int s) => s switch
        {
            200 => "OK", 202 => "Accepted", 400 => "Bad Request", 401 => "Unauthorized",
            404 => "Not Found", 409 => "Conflict", 501 => "Not Implemented", _ => "Error"
        };
    }
}
