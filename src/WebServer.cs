using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ControlHub
{
    public sealed class WebServer : IDisposable
    {
        private const int MaxBodyBytes = 256 * 1024;
        private readonly HardwareBridge _bridge;
        private readonly AuthManager _auth;
        private readonly string _webRoot;
        private readonly int _port;
        private readonly HttpListener _listener = new HttpListener();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        private Thread _worker;
        private volatile bool _running;

        public string BaseUrl => "http://127.0.0.1:" + _port + "/";

        public WebServer(HardwareBridge bridge, AuthManager auth, string webRoot, int port)
        {
            _bridge = bridge;
            _auth = auth;
            _webRoot = webRoot;
            _port = port;
            _listener.Prefixes.Add(BaseUrl);
        }

        public void Start()
        {
            _listener.Start();
            _running = true;
            _worker = new Thread(ListenLoop) { IsBackground = true, Name = "ControlHubHttp" };
            _worker.Start();
        }

        private void ListenLoop()
        {
            while (_running)
            {
                HttpListenerContext ctx = null;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch
                {
                    if (!_running) break;
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            try
            {
                ApplySecurityHeaders(ctx.Response);

                // Anti DNS-Rebinding: strictly allow 127.0.0.1:<port> or localhost:<port>
                if (!IsAllowedHost(ctx.Request.UserHostName))
                {
                    WriteJson(ctx.Response, 403, new { ok = false, error = "Forbidden Host header" });
                    return;
                }

                string path = (ctx.Request.Url.AbsolutePath ?? "/").TrimEnd('/');
                if (string.IsNullOrEmpty(path)) path = "/";
                string method = ctx.Request.HttpMethod.ToUpperInvariant();

                // Minimal unauthenticated liveness check (no hardware data exposed)
                if (path == "/api/health" && method == "GET")
                {
                    WriteJson(ctx.Response, 200, new { ok = true, version = "1.0.0" });
                    return;
                }

                // Auth status check
                if (path == "/api/auth/status" && method == "GET")
                {
                    bool authed = IsAuthenticated(ctx.Request);
                    WriteJson(ctx.Response, 200, new { authenticated = authed });
                    return;
                }

                // Static UI shell (contains no sensitive telemetry)
                if (method == "GET" && !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    ServeStatic(ctx, path);
                    return;
                }

                // CSRF & Origin guard on all state-changing requests
                if (method == "POST")
                {
                    if (!PassesCsrfChecks(ctx.Request))
                    {
                        WriteJson(ctx.Response, 403, new { ok = false, error = "CSRF validation failed" });
                        return;
                    }
                }

                // Login endpoint (validates generated 256-bit session token)
                if (path == "/api/auth/login" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var payload = _json.Deserialize<Dictionary<string, object>>(body);
                    string tok = payload != null && payload.ContainsKey("token") ? Convert.ToString(payload["token"]) : "";
                    string clientKey = ctx.Request.RemoteEndPoint != null ? ctx.Request.RemoteEndPoint.Address.ToString() : "local";

                    string sessionId; int retryAfter; string err;
                    if (!_auth.TryAuthenticate(tok, clientKey, out sessionId, out retryAfter, out err))
                    {
                        int code = retryAfter > 0 ? 429 : 401;
                        if (retryAfter > 0)
                            ctx.Response.Headers["Retry-After"] = retryAfter.ToString();
                        WriteJson(ctx.Response, code, new { ok = false, error = err, retry_after = retryAfter });
                        return;
                    }

                    ctx.Response.Headers.Add("Set-Cookie",
                        AuthManager.SessionCookieName + "=" + sessionId + "; HttpOnly; SameSite=Strict; Path=/");
                    WriteJson(ctx.Response, 200, new { ok = true });
                    return;
                }

                // Logout endpoint
                if (path == "/api/auth/logout" && method == "POST")
                {
                    string sid = GetSessionCookie(ctx.Request);
                    if (!string.IsNullOrEmpty(sid))
                        _auth.RevokeSession(sid);
                    ctx.Response.Headers.Add("Set-Cookie",
                        AuthManager.SessionCookieName + "=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0");
                    WriteJson(ctx.Response, 200, new { ok = true });
                    return;
                }

                // === ALL ROUTES BELOW REQUIRE AUTHENTICATED SESSION ===
                if (!IsAuthenticated(ctx.Request))
                {
                    WriteJson(ctx.Response, 401, new { ok = false, error = "Session token required" });
                    return;
                }

                if (path == "/api/auth/rotate" && method == "POST")
                {
                    _auth.RegenerateToken();
                    ctx.Response.Headers.Add("Set-Cookie",
                        AuthManager.SessionCookieName + "=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0");
                    WriteJson(ctx.Response, 200, new { ok = true, message = "Token rotated. Open the tray menu to copy the new token." });
                    return;
                }
                if (path == "/api/state" && method == "GET")
                {
                    WriteJson(ctx.Response, 200, _bridge.GetLatestSnapshot());
                    return;
                }
                if (path == "/api/history" && method == "GET")
                {
                    WriteJson(ctx.Response, 200, _bridge.GetHistory());
                    return;
                }
                if (path == "/api/config" && method == "GET")
                {
                    WriteJson(ctx.Response, 200, _bridge.Config);
                    return;
                }
                if (path == "/api/config" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var updated = _json.Deserialize<AppConfig>(body);
                    if (updated == null)
                    {
                        WriteJson(ctx.Response, 400, new { ok = false, error = "Invalid JSON" });
                        return;
                    }
                    _bridge.SaveConfig(updated);
                    WriteJson(ctx.Response, 200, new { ok = true });
                    return;
                }
                if (path == "/api/profile" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var payload = _json.Deserialize<Dictionary<string, object>>(body);
                    string key = payload != null && payload.ContainsKey("profile") ? Convert.ToString(payload["profile"]) : "";
                    bool ok = _bridge.ApplyProfile(key);
                    WriteJson(ctx.Response, ok ? 200 : 404, new { ok = ok, profile = key });
                    return;
                }
                if (path == "/api/identify" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var payload = _json.Deserialize<Dictionary<string, object>>(body);
                    string chId = payload != null && payload.ContainsKey("id") ? Convert.ToString(payload["id"]) : "";
                    double pct = payload != null && payload.ContainsKey("pct") ? Convert.ToDouble(payload["pct"]) : 95.0;
                    int secs = payload != null && payload.ContainsKey("seconds") ? Convert.ToInt32(payload["seconds"]) : 8;
                    bool ok = _bridge.StartIdentify(chId, pct, secs);
                    WriteJson(ctx.Response, ok ? 200 : 400, new { ok = ok });
                    return;
                }
                if (path == "/api/identify/cancel" && method == "POST")
                {
                    _bridge.CancelIdentify();
                    WriteJson(ctx.Response, 200, new { ok = true });
                    return;
                }
                if (path == "/api/restore-bios" && method == "POST")
                {
                    _bridge.RestoreAllToBios();
                    WriteJson(ctx.Response, 200, new { ok = true });
                    return;
                }
                if (path == "/api/afterburner/profile" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var payload = _json.Deserialize<Dictionary<string, object>>(body);
                    int slot = payload != null && payload.ContainsKey("slot") ? Convert.ToInt32(payload["slot"]) : 0;
                    string msg;
                    bool ok = AfterburnerBridge.ApplyProfileSlot(slot, out msg);
                    _bridge.RefreshExternalMeta();
                    WriteJson(ctx.Response, ok ? 200 : 400, new { ok = ok, message = msg });
                    return;
                }
                if (path == "/api/powerplan" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var payload = _json.Deserialize<Dictionary<string, object>>(body);
                    string guid = payload != null && payload.ContainsKey("guid") ? Convert.ToString(payload["guid"]) : "";
                    string activeName;
                    bool ok = PowerPlanHelper.SetPlanByGuid(guid, out activeName);
                    _bridge.RefreshExternalMeta();
                    WriteJson(ctx.Response, ok ? 200 : 400, new { ok = ok, name = activeName });
                    return;
                }
                if (path == "/api/gpu-control" && method == "POST")
                {
                    string body = ReadBodyLimited(ctx.Request);
                    var gpuCfg = _json.Deserialize<GpuFanConfig>(body);
                    if (gpuCfg == null)
                    {
                        WriteJson(ctx.Response, 400, new { ok = false, error = "Invalid JSON" });
                        return;
                    }
                    _bridge.SetGpuFanConfig(gpuCfg);
                    WriteJson(ctx.Response, 200, new { ok = true });
                    return;
                }

                WriteJson(ctx.Response, 404, new { ok = false, error = "Not found" });
            }
            catch (InvalidOperationException ex)
            {
                try { WriteJson(ctx.Response, 413, new { ok = false, error = ex.Message }); } catch { }
            }
            catch (Exception ex)
            {
                try { WriteJson(ctx.Response, 500, new { ok = false, error = ex.Message }); } catch { }
            }
        }

        private bool IsAllowedHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            string h = host.Trim().ToLowerInvariant();
            return h == ("127.0.0.1:" + _port) || h == ("localhost:" + _port);
        }

        private bool PassesCsrfChecks(HttpListenerRequest req)
        {
            string csrf = req.Headers["X-ControlHub-CSRF"];
            if (csrf != "1") return false;

            string origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin))
            {
                string o = origin.Trim().ToLowerInvariant();
                if (o != ("http://127.0.0.1:" + _port) && o != ("http://localhost:" + _port))
                    return false;
            }
            return true;
        }

        private bool IsAuthenticated(HttpListenerRequest req)
        {
            string sid = GetSessionCookie(req);
            if (!string.IsNullOrEmpty(sid) && _auth.ValidateSessionId(sid))
                return true;

            string authHeader = req.Headers["Authorization"];
            if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                string token = authHeader.Substring(7).Trim();
                return _auth.ValidateBearerToken(token);
            }
            return false;
        }

        private static string GetSessionCookie(HttpListenerRequest req)
        {
            Cookie c = req.Cookies[AuthManager.SessionCookieName];
            return c != null ? c.Value : null;
        }

        private static void ApplySecurityHeaders(HttpListenerResponse resp)
        {
            resp.Headers["X-Content-Type-Options"] = "nosniff";
            resp.Headers["X-Frame-Options"] = "DENY";
            resp.Headers["Referrer-Policy"] = "no-referrer";
            resp.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'";
        }

        private void ServeStatic(HttpListenerContext ctx, string path)
        {
            string rel = path == "/" ? "index.html" : path.TrimStart('/');
            rel = rel.Replace('/', Path.DirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(_webRoot, rel));
            string rootFull = Path.GetFullPath(_webRoot);

            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            byte[] bytes = File.ReadAllBytes(full);
            ctx.Response.ContentType = MimeType(Path.GetExtension(full));
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        private static string ReadBodyLimited(HttpListenerRequest req)
        {
            if (req.ContentLength64 > MaxBodyBytes)
                throw new InvalidOperationException("Request payload too large.");

            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[4096];
                int read;
                int total = 0;
                while ((read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > MaxBodyBytes)
                        throw new InvalidOperationException("Request payload too large.");
                    ms.Write(buf, 0, read);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private void WriteJson(HttpListenerResponse resp, int status, object obj)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(_json.Serialize(obj));
            resp.StatusCode = status;
            resp.ContentType = "application/json; charset=utf-8";
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = bytes.Length;
            resp.OutputStream.Write(bytes, 0, bytes.Length);
            resp.OutputStream.Close();
        }

        private static string MimeType(string ext)
        {
            switch ((ext ?? "").ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".js": return "application/javascript; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".json": return "application/json; charset=utf-8";
                default: return "application/octet-stream";
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }
}
