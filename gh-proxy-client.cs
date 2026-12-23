using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Authentication;
using System.Windows.Forms;
using System.Drawing;

namespace GhProxyClient
{
    internal static class Settings
    {
        public static string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static string IniPath = System.IO.Path.Combine(Dir, "config.ini");
        public static int Port = 8787;
        public static int Mirror = 0;
        public static string ChainProxy = "";
        public static bool Dark;
        // host -> last working mirror index (persisted in config.ini)
        public static readonly Dictionary<string,int> Sticky = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        public static void Load()
        {
            if (!File.Exists(IniPath)) { Save(); return; }
            var proxies = new List<string>();
            foreach (var raw in File.ReadAllLines(IniPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                var i = line.IndexOf('=');
                if (i <= 0) continue;
                var k = line.Substring(0, i).Trim().ToLowerInvariant();
                var v = line.Substring(i + 1).Trim();
                if (k == "port") int.TryParse(v, out Port);
                if (k == "mirror") int.TryParse(v, out Mirror);
                if (k == "chain_proxy") ChainProxy = v;
                if (k == "theme") Dark = string.Equals(v, "dark", StringComparison.OrdinalIgnoreCase);
                if (k == "proxy" && v.Length > 0) proxies.Add(v);
                if (k.StartsWith("sticky."))
                {
                    int idx;
                    if (int.TryParse(v, out idx) && idx >= 0) Sticky[k.Substring(7)] = idx;
                }
            }
            if (proxies.Count > 0)
            {
                // jsdelivr is an internal route, never shown/edited as a user proxy
                var cleaned = new List<string>();
                foreach (var p in proxies) if (p != "jsdelivr") cleaned.Add(p);
                cleaned.Add("jsdelivr");
                Mirrors.List = cleaned.ToArray();
            }
            lock (Sticky)
            {
                var bad = new List<string>();
                foreach (var kv in Sticky) if (kv.Value < 0 || kv.Value >= Mirrors.List.Length) bad.Add(kv.Key);
                foreach (var kk in bad) Sticky.Remove(kk);
            }
        }
        private static readonly object _saveLock = new object();
        public static void Save()
        {
            lock (_saveLock)
            {
            var sb = new StringBuilder();
            sb.Append("# gh-proxy client config\nport = ").Append(Port)
              .Append("\nmirror = ").Append(Mirror)
              .Append("\nchain_proxy = ").Append(ChainProxy)
              .Append("\ntheme = ").Append(Dark ? "dark" : "light").Append('\n');
            foreach (var p in Mirrors.List) if (p != "jsdelivr") sb.Append("proxy = ").Append(p).Append('\n');
            lock (Sticky)
            {
                foreach (var kv in Sticky) sb.Append("sticky.").Append(kv.Key).Append(" = ").Append(kv.Value).Append('\n');
            }
            File.WriteAllText(IniPath, sb.ToString());
            }
        }
    }

    internal static class Mirrors
    {
        // mirrors verified to serve full github.com HTML pages
        public static HashSet<string> HtmlHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static string[] List = new[] {
            "https://gh-proxy.com/",
            "https://xsadwsd.kdns.fr/",
            "https://github.ednovas.xyz/",
            "https://tvv.tw/",
            "https://ghproxy.imciel.com/",
            "https://fastgit.cc/",
            "https://ghproxy.felicity.land/",
            "https://gh.monlor.com/",
            "https://ghp.keleyaa.com/",
            "https://ghproxy.monkeyray.net/",
            "https://cfgh.ikgy.top/",
            "https://ghgo.de5.net/",
            "https://gh.beimengvv.xyz/",
            "jsdelivr"
        };
    }

    internal class Logger
    {
        public event Action<string> Line;
        public void Write(string msg) {
            var line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"run.log"), line + "\r\n"); } catch { }
            var h = Line; if (h != null) try { h(line); } catch { }
        }
    }

    internal static class ProxyEngine
    {
        // last working mirror per host lives in Settings.Sticky (persisted in config.ini)
        private static int _active;
        private static long _total = 0;
        public static int ActiveConnections { get { return Volatile.Read(ref _active); } }
        public static long TotalBytes { get { return Interlocked.Read(ref _total); } }

        private sealed class CountingStream : Stream
        {
            private readonly Stream _inner;
            public CountingStream(Stream inner) { _inner = inner; }
            public override bool CanRead { get { return _inner.CanRead; } }
            public override bool CanSeek { get { return _inner.CanSeek; } }
            public override bool CanWrite { get { return _inner.CanWrite; } }
            public override long Length { get { return _inner.Length; } }
            public override long Position { get { return _inner.Position; } set { _inner.Position = value; } }
            public override void Flush() { _inner.Flush(); }
            public override int Read(byte[] buffer, int offset, int count) { return _inner.Read(buffer, offset, count); }
            public override long Seek(long offset, SeekOrigin origin) { return _inner.Seek(offset, origin); }
            public override void SetLength(long value) { _inner.SetLength(value); }
            public override void Write(byte[] buffer, int offset, int count)
            {
                _inner.Write(buffer, offset, count);
                Interlocked.Add(ref _total, count);
            }
        }

        private class FetchResult
        {
            public HttpResponseMessage Resp, FallbackResp;
            public HttpClient Http, FallbackHttp;
            public string Mirror = "", FallbackMirror = "";
        }

        private static readonly ConcurrentDictionary<string,HttpClient> _clients = new ConcurrentDictionary<string,HttpClient>();

        // Reuse connections: new handler/client per request meant a fresh TLS handshake every time.
        private static HttpClient GetClient(string key, string hostHeader, string host)
        {
            return _clients.GetOrAdd(key, k =>
            {
                var handler = new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (m, cc, ch, e) => true };
                if (hostHeader == host)
                {
                    var wp = ChainWebProxy();
                    if (wp != null) { handler.UseProxy = true; handler.Proxy = wp; }
                }
                return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            });
        }

        private static FetchResult RaceFetch(List<Tuple<string,string>> candidates, string method, string host, Dictionary<string,string> headers, byte[] body)
        {
            var fr = new FetchResult();
            var tasks = new List<Task<Tuple<HttpResponseMessage,string>>>();
            var links = new List<Tuple<Task<Tuple<HttpResponseMessage,string>>, CancellationTokenSource>>();
            foreach (var c in candidates)
            {
                string url = c.Item1; string hostHeader = c.Item2;
                var cts = new CancellationTokenSource();
                var token = cts.Token;
                Task<Tuple<HttpResponseMessage,string>> task = Task.Run(() =>
                {
                    bool direct = hostHeader == host;
                    // one pool per mirror authority, shared across target host names
                    string key = direct ? hostHeader + "|" + (ChainEnabled() ? ChainLabel() : "") : new Uri(url).Authority;
                    var h = GetClient(key, hostHeader, host);
                    // one retry: the only HTML-capable mirror is flaky and often drops the first attempt
                    for (int attempt = 0; ; attempt++)
                    {
                        var rq = new HttpRequestMessage(new HttpMethod(method), url);
                        if (body != null && body.Length > 0) rq.Content = new ByteArrayContent(body);
                        foreach (var kv in headers)
                        {
                            if (kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                            if (kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                            if (kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                            if (kv.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                bool isContentHeader = kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                                    || kv.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                                    || kv.Key.Equals("Content-Language", StringComparison.OrdinalIgnoreCase)
                                    || kv.Key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase)
                                    || kv.Key.Equals("Content-Location", StringComparison.OrdinalIgnoreCase);
                                if (isContentHeader)
                                {
                                    if (rq.Content != null) rq.Content.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                                }
                                else rq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                            }
                            catch { }
                        }
                        try { rq.Headers.Host = hostHeader; } catch { }
                        try
                        {
                            var send = h.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead, token);
                            // only the response headers race; once headers arrive the body stream stays alive
                            var first = Task.WhenAny(send, Task.Delay(8000)).GetAwaiter().GetResult();
                            if (first != send)
                            {
                                cts.Cancel();
                                throw new TimeoutException("mirror response headers timeout");
                            }
                            var rs = send.GetAwaiter().GetResult();
                            if (method == "GET" && attempt == 0 && (int)rs.StatusCode >= 400 && (int)rs.StatusCode != 404)
                            {
                                try { rs.Dispose(); } catch { }
                                if (token.WaitHandle.WaitOne(250)) throw new OperationCanceledException(token);
                                continue;
                            }
                            return Tuple.Create(rs, hostHeader);
                        }
                        catch
                        {
                            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                            if (attempt >= 1 || method != "GET") throw;
                            if (token.WaitHandle.WaitOne(250)) throw new OperationCanceledException(token);
                        }
                    }
                });
                tasks.Add(task);
                links.Add(Tuple.Create(task, cts));
            }
            var pending = new List<Task<Tuple<HttpResponseMessage,string>>>(tasks);
            while (pending.Count > 0 && fr.Resp == null)
            {
                var finished = Task.WhenAny(pending.ToArray()).GetAwaiter().GetResult();
                pending.Remove(finished);
                try
                {
                    var r = finished.GetAwaiter().GetResult();
                    bool ok = r.Item1 != null && (int)r.Item1.StatusCode < 400;
                    if (ok && (int)r.Item1.StatusCode >= 300)
                    {
                        // ignore mirror's own cross-domain redirects (e.g. tvv.tw -> ghproxy.icu)
                        var loc = r.Item1.Headers.Location;
                        if (loc != null)
                        {
                            string lh = loc.IsAbsoluteUri ? loc.Host : "";
                            if (lh != host) ok = false;
                        }
                    }
                    if (ok)
                    {
                        if (fr.FallbackResp != null) { try { fr.FallbackResp.Dispose(); } catch { } fr.FallbackResp = null; }
                        fr.Resp = r.Item1; fr.Mirror = r.Item2;
                        // cancel only the losing mirrors; cancelling the winner aborts its response body
                        foreach (var l in links) if (l.Item1 != finished) { try { l.Item2.Cancel(); } catch { } }
                    }
                    else if (r.Item1 != null && fr.FallbackResp == null &&
                             ((method != "GET" && method != "HEAD") || r.Item1.Headers.Contains("x-github-request-id")))
                    {
                        // keep a real GitHub 4xx (not a mirror's own error page) in case no mirror succeeds
                        fr.FallbackResp = r.Item1; fr.FallbackMirror = r.Item2;
                        if ((method == "GET" || method == "HEAD") && (int)r.Item1.StatusCode == 404 && r.Item1.Headers.Contains("x-github-request-id"))
                        {
                            // confirmed GitHub 404: no other mirror will return content, stop waiting
                            foreach (var l in links) if (l.Item1 != finished) { try { l.Item2.Cancel(); } catch { } }
                            break;
                        }
                    }
                    else
                    {
                        try { r.Item1.Dispose(); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    // mirror failures are expected; keep quiet
                }
            }
            // dispose late/losing responses so their connections return to the pool
            foreach (var t in pending)
            {
                t.ContinueWith(done => { try { done.Result.Item1.Dispose(); } catch { } }, TaskContinuationOptions.OnlyOnRanToCompletion);
            }
            return fr;
        }
        private static TcpListener _listener;
        private static Thread _accept;
        private static volatile bool _running;
        private static X509Certificate2 _leaf;
        private static Logger _log;
        public static Logger Log;
        public static bool IsRunning { get { return _running; } }

        public static void Start(int port, int mirror, Logger log)
        {
            try { ServicePointManager.DefaultConnectionLimit = 64; ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
            if (_running) return;
            _log = log;
            Log = log;
            Settings.Mirror = mirror;
            EnsureCert(log);
            _listener = new TcpListener(IPAddress.Loopback, port);
            try { _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true); } catch { }
            _listener.Start();
            _running = true;
            _accept = new Thread(AcceptLoop) { IsBackground = true };
            _accept.Start();
            log.Write("代理启动 127.0.0.1:" + port);
        }

        public static void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            _listener = null;
            if (_log != null) _log.Write("代理已停止");
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    var t = new Thread(() => HandleClient(client)) { IsBackground = true };
                    t.Start();
                }
                catch { if (!_running) break; }
            }
        }

        private static void EnsureCert(Logger log)
        {
            if (_leaf != null) return;
            string pfx = Path.Combine(Settings.Dir, "gh-proxy-ca.pfx");
            X509Certificate2 root = null;
            if (File.Exists(pfx))
            {
                try { root = new X509Certificate2(pfx, "ghproxy", X509KeyStorageFlags.Exportable); } catch { root = null; }
            }
            if (root == null)
            {
                using (var rsa = RSA.Create(2048))
                {
                    var req = new CertificateRequest("CN=gh-proxy local root", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                    req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
                    root = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(10));
                }
                File.WriteAllBytes(pfx, root.Export(X509ContentType.Pfx, "ghproxy"));
                log.Write("已生成根证书 " + pfx);
            }
            // install to trusted root
            try
            {
                var pub = new X509Certificate2(root.Export(X509ContentType.Cert));
                var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                store.Open(OpenFlags.ReadWrite);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, pub.Thumbprint, false).Count == 0)
                    store.Add(pub);
                store.Close();
            }
            catch (Exception ex) { log.Write("安装根证书失败(需管理员): " + ex.Message); }

            // leaf
            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=github.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var san = new SubjectAlternativeNameBuilder();
                string[] domains = new[] { "github.com","www.github.com","api.github.com","codeload.github.com","gist.github.com","collector.github.com","alive.github.com","raw.githubusercontent.com","objects.githubusercontent.com","gist.githubusercontent.com","avatars.githubusercontent.com","camo.githubusercontent.com","media.githubusercontent.com","user-images.githubusercontent.com","private-user-images.githubusercontent.com","github.githubassets.com","github.com" };
                foreach (var d in domains) san.AddDnsName(d);
                san.AddDnsName("*.github.com");
                san.AddDnsName("*.githubusercontent.com");
                san.AddDnsName("*.githubassets.com");
                san.AddDnsName("github.io");
                san.AddDnsName("*.github.io");
                req.CertificateExtensions.Add(san.Build());
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                var rootKey = root.GetRSAPrivateKey();
                var sig = X509SignatureGenerator.CreateForRSA(rootKey, RSASignaturePadding.Pkcs1);
                var serial = new byte[8];
                using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(serial);
                var cert = req.Create(root.SubjectName, sig, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(3), serial);
                var withKey = cert.CopyWithPrivateKey(rsa);
                _leaf = new X509Certificate2(withKey.Export(X509ContentType.Pfx, "ghproxy"), "ghproxy",
                    X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable);
            }
        }

        private static bool IsGithub(string host)
        {
            host = (host ?? "").ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".github.com") || host.EndsWith(".githubusercontent.com") || host.Contains("github");
        }

        private static void HandleClient(TcpClient client)
        {
            Interlocked.Increment(ref _active);
            try
            {
                var stream = new CountingStream(client.GetStream());
                var buf = new MemoryStream();
                byte[] tmp = new byte[4096];
                while (!Contains(buf.ToArray(), "\r\n\r\n"))
                {
                    int n = stream.Read(tmp, 0, tmp.Length);
                    if (n <= 0) { client.Close(); return; }
                    buf.Write(tmp, 0, n);
                    if (buf.Length > 65536) { client.Close(); return; }
                }
                byte[] all = buf.ToArray();
                int idx = IndexOf(all, "\r\n\r\n") + 4;
                byte[] headBytes = new byte[idx];
                Array.Copy(all, 0, headBytes, 0, idx);
                byte[] leftover = new byte[all.Length - idx];
                Array.Copy(all, idx, leftover, 0, leftover.Length);

                string head = Encoding.ASCII.GetString(headBytes);
                var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) { client.Close(); return; }
                var parts = lines[0].Split(' ');
                if (parts.Length < 3) { client.Close(); return; }
                string method = parts[0];
                string target = parts[1];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    var ln = lines[i];
                    if (ln.Length == 0) continue;
                    int c = ln.IndexOf(':');
                    if (c <= 0) continue;
                    headers[ln.Substring(0, c).Trim()] = ln.Substring(c + 1).Trim();
                }

                if (method == "CONNECT")
                {
                    string host = target;
                    int port = 443;
                    int c = target.LastIndexOf(':');
                    if (c > 0)
                    {
                        host = target.Substring(0, c);
                        int.TryParse(target.Substring(c + 1), out port);
                    }
                    if (IsGithub(host))
                    {
                        var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                        stream.Write(ok, 0, ok.Length); stream.Flush();
                        try
                        {
                            var ssl = new SslStream(stream, false);
                            ssl.AuthenticateAsServer(_leaf, false, SslProtocols.Tls12, false);
                            HandleHttpOverSsl(ssl, host);
                            try { ssl.Close(); } catch { }
                        }
                        catch (Exception ex)
                        {
                            // SSPI/cert issue: fall back to direct tunnel silently
                            try { Tunnel(stream, host, port, leftover); } catch { }
                        }
                    }
                    else
                    {
                        var ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                        stream.Write(ok, 0, ok.Length); stream.Flush();
                        Tunnel(stream, host, port, leftover);
                    }
                }
                else
                {
                    HandlePlainHttp(stream, method, target, headers, leftover);
                }
            }
            catch { }
            finally { Interlocked.Decrement(ref _active); try { client.Close(); } catch { } }
        }

        private static void HandleHttpOverSsl(SslStream ssl, string host)
        {
            // read one request
            var ms = new MemoryStream();
            byte[] tmp = new byte[4096];
            while (!Contains(ms.ToArray(), "\r\n\r\n"))
            {
                int n = ssl.Read(tmp, 0, tmp.Length);
                if (n <= 0) return;
                ms.Write(tmp, 0, n);
                if (ms.Length > 65536) return;
            }
            byte[] all = ms.ToArray();
            int idx = IndexOf(all, "\r\n\r\n") + 4;
            byte[] headBytes = new byte[idx];
            Array.Copy(all, 0, headBytes, 0, idx);
            byte[] leftover = new byte[all.Length - idx];
            Array.Copy(all, idx, leftover, 0, leftover.Length);

            string head = Encoding.ASCII.GetString(headBytes);
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || lines[0].Trim().Length == 0) return;
            var parts = lines[0].Split(' ');
            if (parts.Length < 3) return;
            string method = parts[0];
            string target = parts[1];

            // (request logged on completion)
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int contentLen = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                var ln = lines[i];
                if (ln.Length == 0) continue;
                int c = ln.IndexOf(':');
                if (c <= 0) continue;
                var name = ln.Substring(0, c).Trim();
                var val = ln.Substring(c + 1).Trim();
                headers[name] = val;
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(val, out contentLen);
            }

            byte[] body = ReadBody(ssl, contentLen, leftover);

            string path = target;
            string query = "";
            int q = path.IndexOf('?');
            if (q >= 0) { query = path.Substring(q + 1); path = path.Substring(0, q); }
            if (path.Length == 0) path = "/";

            // WebSocket upgrade: tunnel raw
            bool isWs = false;
            foreach (var kv in headers)
                if (kv.Key.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) &&
                    (kv.Value ?? "").IndexOf("websocket", StringComparison.OrdinalIgnoreCase) >= 0) isWs = true;
            if (isWs)
            {
                HandleWebSocket(ssl, host, path, query, headers, body, method);
                return;
            }

            // full github.com HTML pages only go through mirrors known to serve them
            bool htmlPage = IsGithub(host) && host == "github.com" &&
                !path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith("/info/refs", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains("/releases/download/") &&
                !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith("/raw/", StringComparison.OrdinalIgnoreCase) &&
                path.IndexOf(".git/", StringComparison.OrdinalIgnoreCase) < 0;
            var htmlOrder = new List<int>();
            for (int i = 0; i < Mirrors.List.Length; i++)
            {
                Uri mu;
                if (Uri.TryCreate(Mirrors.List[i], UriKind.Absolute, out mu) && Mirrors.HtmlHosts.Contains(mu.Host))
                    htmlOrder.Add(i);
            }
            int sticky = -1;
            lock (Settings.Sticky) Settings.Sticky.TryGetValue(host, out sticky);
            if (htmlPage && htmlOrder.Count > 0)
            {
                int pos = htmlOrder.IndexOf(sticky);
                if (pos > 0)
                {
                    int prev = htmlOrder[pos]; htmlOrder.RemoveAt(pos); htmlOrder.Insert(0, prev);
                }
            }
            var candidates = new List<Tuple<string,string>>();
            for (int i = 0; i < (htmlPage ? htmlOrder.Count : Mirrors.List.Length); i++)
            {
                int mi = htmlPage ? htmlOrder[i] : i;
                var rrw = Rewrite(host, path, query, mi);
                string uh = rrw.Item1;
                string up = rrw.Item2;
                // keep hostname in URL so TLS SNI matches Host (IP pinning breaks GitHub CSRF)
                string ch = uh;
                string url = "https://" + ch + up;
                if (!candidates.Exists(t => t.Item1 == url)) candidates.Add(Tuple.Create(url, uh));
            }
            // (candidates count debug removed)
            try
            {
                if (candidates.Count > 0 && candidates[0].Item2 == host)
                {
                    byte[] rawResp;
                    if (!TryRawFetch(method, host, path, query, headers, body, out rawResp)) throw new Exception("direct fetch failed");
                    ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                    return;
                }
                FetchResult fr = null;
                if (sticky >= 0 && sticky < Mirrors.List.Length)
                {
                    string sh = new Uri(Mirrors.List[sticky]).Host;
                    var pref = candidates.FindAll(c => c.Item2 == sh);
                    if (pref.Count > 0) fr = RaceFetch(pref, method, host, headers, body);
                }
                if (fr == null || fr.Resp == null)
                {
                    var fr2 = RaceFetch(candidates, method, host, headers, body);
                    if (fr2.Resp != null || fr == null) fr = fr2;
                }
                HttpResponseMessage resp = fr.Resp;
                string chosenMirror = fr.Mirror;
                if (resp == null && fr.FallbackResp != null)
                {
                    resp = fr.FallbackResp; chosenMirror = fr.FallbackMirror + " [4xx]";
                }
                if (resp != null)
                {
                    int ci = -1;
                    for (int i = 0; i < Mirrors.List.Length; i++) { try { if (new Uri(Mirrors.List[i]).Host == chosenMirror) { ci = i; break; } } catch { } }
                    bool changed = false;
                    lock (Settings.Sticky)
                    {
                        int old;
                        if (ci >= 0)
                        {
                            if (!Settings.Sticky.TryGetValue(host, out old) || old != ci) { Settings.Sticky[host] = ci; changed = true; }
                        }
                        else if (Settings.Sticky.Remove(host)) changed = true;
                    }
                    if (changed) { try { Settings.Save(); } catch { } }
                }
                if (resp == null)
                {
                    // last resort: mirrors are all down, go direct/chain instead of showing 502
                    byte[] rawResp;
                    if (TryRawFetch(method, host, path, query, headers, body, out rawResp))
                    {
                        string firstLine = Encoding.ASCII.GetString(rawResp, 0, Math.Min(rawResp.Length, 24));
                        if ((method == "GET" || method == "HEAD") && path != "/404" &&
                            (firstLine.StartsWith("HTTP/1.1 404") || firstLine.StartsWith("HTTP/1.0 404")))
                        {
                            var redirRaw = "HTTP/1.1 302 Found\r\nLocation: https://github.com/404\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                            var rbRaw = Encoding.ASCII.GetBytes(redirRaw);
                            ssl.Write(rbRaw, 0, rbRaw.Length); ssl.Flush();
                            if (_log != null) _log.Write("302 " + method + " " + host + path + "  (404 -> /404 direct fallback)");
                            return;
                        }
                        ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                        return;
                    }
                    throw new Exception("all mirrors failed: " + host + path);
                }
                if ((int)resp.StatusCode == 404 && path != "/404")
                {
                    try { resp.Dispose(); } catch { }
                    var redir = "HTTP/1.1 302 Found\r\nLocation: https://github.com/404\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    var rb = Encoding.ASCII.GetBytes(redir);
                    ssl.Write(rb, 0, rb.Length); ssl.Flush();
                    if (_log != null) _log.Write("302 " + method + " " + host + path + "  (404 -> /404 via " + chosenMirror + ")");
                    return;
                }
                if (_log != null) _log.Write((int)resp.StatusCode + " " + method + " " + host + path + "  (via " + chosenMirror + (chosenMirror == host && ChainEnabled() ? " + chain " + ChainLabel() : "") + ")");
                bool chunked = false;
                foreach (var h in resp.Headers) if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) chunked = true;
                foreach (var h in resp.Content.Headers) if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) chunked = true;
                long contentLength = resp.Content.Headers.ContentLength ?? -1;
                if (contentLength >= 0 && !chunked)
                {
                    // known length: stream straight through so big downloads start immediately
                    var hdr = new StringBuilder();
                    hdr.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.ReasonPhrase).Append("\r\n");
                    foreach (var h in resp.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) hdr.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    foreach (var h in resp.Content.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) hdr.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    hdr.Append("Content-Length: ").Append(contentLength).Append("\r\nConnection: close\r\n\r\n");
                    var hb = Encoding.ASCII.GetBytes(hdr.ToString());
                    ssl.Write(hb, 0, hb.Length); ssl.Flush();
                    using (resp)
                    using (var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    {
                        var buf = new byte[65536]; int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0) ssl.Write(buf, 0, n);
                        ssl.Flush();
                    }
                    return;
                }
                if (chunked)
                {
                    // stream immediately (git smart HTTP returns chunked packs); buffering made clone appear stalled
                    var hdr = new StringBuilder();
                    hdr.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.ReasonPhrase).Append("\r\n");
                    foreach (var h in resp.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) hdr.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    foreach (var h in resp.Content.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) hdr.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    hdr.Append("Transfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
                    var hb = Encoding.ASCII.GetBytes(hdr.ToString());
                    ssl.Write(hb, 0, hb.Length); ssl.Flush();
                    using (resp)
                    using (var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    {
                        var buf = new byte[65536]; int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            var ch = Encoding.ASCII.GetBytes(n.ToString("x") + "\r\n");
                            ssl.Write(ch, 0, ch.Length);
                            ssl.Write(buf, 0, n);
                            ssl.Write(new byte[] { 13, 10 }, 0, 2);
                            ssl.Flush();
                        }
                    }
                    var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
                    ssl.Write(end, 0, end.Length); ssl.Flush();
                    return;
                }
                // buffer body to avoid chunked/transfer-encoding mismatch
                using (resp)
                {
                    byte[] respBody = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    var sbFinal = new StringBuilder();
                    sbFinal.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.ReasonPhrase).Append("\r\n");
                    foreach (var h in resp.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) sbFinal.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    foreach (var h in resp.Content.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) sbFinal.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    sbFinal.Append("Content-Length: ").Append(respBody.Length).Append("\r\n");
                    sbFinal.Append("Connection: close\r\n\r\n");
                    var outHead = Encoding.ASCII.GetBytes(sbFinal.ToString());
                    ssl.Write(outHead, 0, outHead.Length); ssl.Flush();
                    if (respBody.Length > 0) { ssl.Write(respBody, 0, respBody.Length); ssl.Flush(); }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    var msg = "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    ssl.Write(Encoding.ASCII.GetBytes(msg), 0, msg.Length); ssl.Flush();
                }
                catch { }
                var isIo = ex is System.IO.IOException || ex is System.Net.Sockets.SocketException;
                if (!isIo && _log != null) _log.Write("请求失败: " + ex.Message);
            }
        }

        private static bool TryRawFetch(string method, string host, string path, string query, Dictionary<string, string> headers, byte[] body, out byte[] response)
        {
            response = null;
            try
            {
                using (var tcp = ConnectTcp(host, 443, ChainEnabled()))
                {
                    if (tcp == null) return false;
                    tcp.ReceiveTimeout = 30000; tcp.SendTimeout = 15000;
                    var ns = tcp.GetStream();
                    var ssl = new SslStream(ns, false, (a, b, ch, e) => true);
                    ssl.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);
                    string pq = path + (string.IsNullOrEmpty(query) ? "" : "?" + query);
                    var sb = new StringBuilder();
                    sb.Append(method).Append(' ').Append(pq).Append(" HTTP/1.1\r\n");
                    sb.Append("Host: ").Append(host).Append("\r\n");
                    foreach (var kv in headers)
                    {
                        string k = kv.Key;
                        if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
                    }
                    if (body != null && body.Length > 0) sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                    sb.Append("Accept-Encoding: identity\r\nConnection: close\r\n\r\n");
                    var head = Encoding.UTF8.GetBytes(sb.ToString());
                    ssl.Write(head, 0, head.Length);
                    if (body != null && body.Length > 0) ssl.Write(body, 0, body.Length);
                    ssl.Flush();
                    var ms = new MemoryStream();
                    byte[] buf = new byte[16384];
                    while (true)
                    {
                        int n;
                        try { n = ssl.Read(buf, 0, buf.Length); } catch { break; }
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                    }
                    byte[] raw = ms.ToArray();
                    int hdrEnd = IndexOf(raw, "\r\n\r\n");
                    if (hdrEnd < 0) return false;
                    string headStr = Encoding.ASCII.GetString(raw, 0, hdrEnd);
                    var lines = headStr.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string statusLine = lines[0];
                    bool chunked = false;
                    foreach (var l in lines)
                        if (l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && l.ToLowerInvariant().Contains("chunked")) chunked = true;
                    byte[] bodyBytes = new byte[raw.Length - hdrEnd - 4];
                    Array.Copy(raw, hdrEnd + 4, bodyBytes, 0, bodyBytes.Length);
                    if (chunked) bodyBytes = DecodeChunked(bodyBytes);
                    var outSb = new StringBuilder();
                    outSb.Append(statusLine).Append("\r\n");
                    for (int i = 1; i < lines.Length; i++)
                    {
                        var l = lines[i];
                        if (l.Length == 0) continue;
                        if (l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                        outSb.Append(l).Append("\r\n");
                    }
                    outSb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\nConnection: close\r\n\r\n");
                    byte[] headOut = Encoding.UTF8.GetBytes(outSb.ToString());
                    response = new byte[headOut.Length + bodyBytes.Length];
                    Buffer.BlockCopy(headOut, 0, response, 0, headOut.Length);
                    Buffer.BlockCopy(bodyBytes, 0, response, headOut.Length, bodyBytes.Length);
                    if (_log != null)
                    {
                        string st = statusLine.Replace("HTTP/1.1 ", "").Replace("HTTP/1.0 ", "");
                        _log.Write(st + " " + method + " " + host + path + "  (via " + host + (ChainEnabled() ? " + chain " + ChainLabel() : "") + ")");
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        private static byte[] DecodeChunked(byte[] data)
        {
            var ms = new MemoryStream();
            int i = 0;
            while (i < data.Length)
            {
                int j = i;
                while (j + 1 < data.Length && !(data[j] == 13 && data[j + 1] == 10)) j++;
                if (j + 1 >= data.Length) break;
                string sz = Encoding.ASCII.GetString(data, i, j - i).Trim();
                int semi = sz.IndexOf(';');
                if (semi >= 0) sz = sz.Substring(0, semi);
                int n;
                if (!int.TryParse(sz, System.Globalization.NumberStyles.HexNumber, null, out n) || n <= 0) break;
                i = j + 2;
                if (i + n > data.Length) n = data.Length - i;
                ms.Write(data, i, n);
                i += n + 2;
            }
            return ms.ToArray();
        }

        private static byte[] BuildWsRequest(string method, string target, string hostHeader, Dictionary<string,string> headers)
        {
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(target).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(hostHeader).Append("\r\n");
            foreach (var kv in headers)
            {
                if (kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                if (kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            }
            sb.Append("Connection: Upgrade\r\n\r\n");
            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        private static bool WsAttempt(SslStream clientSsl, Stream up, byte[] req, byte[] body, out string status)
        {
            status = "";
            var reqHead = req;
            up.Write(reqHead, 0, reqHead.Length);
            if (body != null && body.Length > 0) up.Write(body, 0, body.Length);
            up.Flush();
            var ms = new MemoryStream();
            byte[] tmp = new byte[4096];
            while (!Contains(ms.ToArray(), "\r\n\r\n"))
            {
                int n = up.Read(tmp, 0, tmp.Length);
                if (n <= 0) break;
                ms.Write(tmp, 0, n);
            }
            byte[] all = ms.ToArray();
            if (all.Length == 0) { status = "无响应"; return false; }
            int e = 0; while (e < all.Length && e < 40 && all[e] != 13 && all[e] != 10) e++;
            status = Encoding.ASCII.GetString(all, 0, e).Replace("HTTP/1.1 ", "");
            if (!status.StartsWith("101", StringComparison.Ordinal)) return false;
            clientSsl.Write(all, 0, all.Length); clientSsl.Flush();
            var t1 = new Thread(() => Pipe(clientSsl, up)) { IsBackground = true };
            var t2 = new Thread(() => Pipe(up, clientSsl)) { IsBackground = true };
            t1.Start(); t2.Start();
            t1.Join(); t2.Join();
            return true;
        }

        private static void HandleWebSocket(SslStream clientSsl, string host, string path, string query, Dictionary<string,string> headers, byte[] body, string method)
        {
            string upPath = path + (string.IsNullOrEmpty(query) ? "" : "?" + query);
            string[] mirrors = Mirrors.List;
            foreach (string m in mirrors)
            {
                if (m == "jsdelivr") continue;
                Uri mu;
                if (!Uri.TryCreate((m ?? "").Trim(), UriKind.Absolute, out mu)) continue;
                try
                {
                    using (var tcp = ConnectTcp(mu.Host, mu.Port, false))
                    {
                        if (tcp == null) continue;
                        Stream up = tcp.GetStream();
                        try
                        {
                            if (mu.Scheme == Uri.UriSchemeHttps)
                            {
                                var ssl = new SslStream(up, true);
                                ssl.AuthenticateAsClient(mu.Host, null, SslProtocols.Tls12, false);
                                up = ssl;
                            }
                            string target = mu.AbsolutePath.TrimEnd('/') + "/https://" + host + upPath;
                            var req = BuildWsRequest(method, target, mu.Authority, headers);
                            string st;
                            if (WsAttempt(clientSsl, up, req, body, out st))
                            {
                                if (_log != null) _log.Write("WS " + st + " " + host + path + "  (via " + mu.Authority + ")");
                                return;
                            }
                        }
                        finally { up.Dispose(); }
                    }
                }
                catch (Exception ex)
                {
                    if (_log != null) _log.Write("WS 镜像失败 " + mu.Authority + ": " + ex.Message);
                }
            }
            // 没有可用镜像才直连（走下级代理）
            try
            {
                using (var tcp = ConnectTcp(host, 443, ChainEnabled()))
                {
                    if (tcp == null) return;
                    var ns = tcp.GetStream();
                    var upSsl = new SslStream(ns, false);
                    upSsl.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);
                    var req = BuildWsRequest(method, upPath, host, headers);
                    string st;
                    WsAttempt(clientSsl, upSsl, req, body, out st);
                    if (_log != null)
                        _log.Write("WS " + st + " " + host + path + "  (via " + host + (ChainEnabled() ? " + chain " + ChainLabel() : " direct") + ")");
                }
            }
            catch (Exception ex)
            {
                if (_log != null) _log.Write("WS 失败: " + ex.Message);
            }
        }

        private static void HandlePlainHttp(Stream stream, string method, string target, Dictionary<string, string> headers, byte[] leftover)
        {
            // target is full URL
            Uri u;
            try { u = new Uri(target); } catch { return; }
            string host = u.Host;
            string path = u.PathAndQuery;
            if (path.Length == 0) path = "/";
            int contentLen = 0;
            if (headers.ContainsKey("Content-Length")) int.TryParse(headers["Content-Length"], out contentLen);
            byte[] body = ReadBody(stream, contentLen, leftover);

            Tuple<string, string> rw;
            if (IsGithub(host))
            {
                string p = u.AbsolutePath; if (p.Length == 0) p = "/";
                rw = Rewrite(host, p, u.Query.TrimStart('?'));
            }
            else
            {
                rw = Tuple.Create(host, path);
            }
            string upHost = rw.Item1;
            string upPath = rw.Item2;
            string scheme = IsGithub(host) ? "https" : u.Scheme;
            bool directHost = upHost == host;
            string connectHost2 = upHost;
            if (!directHost && scheme == "https") { string ip2 = ResolveIPv4(upHost); if (ip2 != null) connectHost2 = ip2; }
            string upstreamUrl = scheme + "://" + connectHost2 + upPath;

            try
            {
                var ph = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (m,c,ch,e) => true };
                if (directHost)
                {
                    var wp = ChainWebProxy();
                    if (wp != null) { ph.UseProxy = true; ph.Proxy = wp; }
                }
                using (var http = new HttpClient(ph))
                {
                    http.Timeout = TimeSpan.FromSeconds(10);
                    var req = new HttpRequestMessage(new HttpMethod(method), upstreamUrl);
                    foreach (var kv in headers)
                    {
                        if (kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                        if (kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        if (kv.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        try { req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }
                    }
                    if (body != null && body.Length > 0) req.Content = new ByteArrayContent(body);
                    try { req.Headers.Host = upHost; } catch { }
                    var resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                    if (_log != null) _log.Write((int)resp.StatusCode + " " + method + " " + target);
                    var sb = new StringBuilder();
                    sb.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.ReasonPhrase).Append("\r\n");
                    foreach (var h in resp.Headers) { if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue; foreach (var v in h.Value) sb.Append(h.Key).Append(": ").Append(v).Append("\r\n"); }
                    foreach (var h in resp.Content.Headers) { if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue; foreach (var v in h.Value) sb.Append(h.Key).Append(": ").Append(v).Append("\r\n"); }
                    sb.Append("Connection: close\r\n\r\n");
                    var outHead = Encoding.ASCII.GetBytes(sb.ToString());
                    stream.Write(outHead, 0, outHead.Length); stream.Flush();
                    using (var rs = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    {
                        rs.CopyTo(stream);
                    }
                    stream.Flush();
                }
            }
            catch (Exception ex)
            {
                var isIo = ex is System.IO.IOException || ex is System.Net.Sockets.SocketException;
                if (!isIo && _log != null) _log.Write("请求失败: " + ex.Message);
            }
        }

        // shortcut: chain proxy supports HTTP(S) proxy (CONNECT) only; socks:// needs a local http bridge
        internal static WebProxy ChainWebProxy()
        {
            string s = (Settings.ChainProxy ?? "").Trim();
            if (s.Length == 0) return null;
            if (s.IndexOf("://") < 0) s = "http://" + s;
            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u)) return null;
            if (u.Scheme != "http" && u.Scheme != "https") return null;
            var p = new WebProxy(u);
            if (!string.IsNullOrEmpty(u.UserInfo))
            {
                var parts = u.UserInfo.Split(new[] { ':' }, 2);
                p.Credentials = new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
            }
            return p;
        }

        private static bool ChainEnabled() { return ChainWebProxy() != null; }

        private static string ChainLabel()
        {
            var p = ChainWebProxy();
            if (p == null) return "";
            return p.Address.Host + ":" + p.Address.Port;
        }

        private static TcpClient ConnectTcp(string host, int port, bool useChain)
        {
            var tcp = new TcpClient();
            var chain = useChain ? ChainWebProxy() : null;
            if (chain == null)
            {
                tcp.Connect(host, port);
                return tcp;
            }
            try
            {
                var cu = chain.Address;
                tcp.Connect(cu.Host, cu.Port);
                var ns = tcp.GetStream();
                var sb = new StringBuilder();
                sb.Append("CONNECT ").Append(host).Append(':').Append(port).Append(" HTTP/1.1\r\n");
                sb.Append("Host: ").Append(host).Append(':').Append(port).Append("\r\n");
                if (chain.Credentials != null)
                {
                    var nc = chain.Credentials.GetCredential(cu, "");
                    if (nc != null)
                    {
                        var tok = Convert.ToBase64String(Encoding.UTF8.GetBytes(nc.UserName + ":" + nc.Password));
                        sb.Append("Proxy-Authorization: Basic ").Append(tok).Append("\r\n");
                    }
                }
                sb.Append("\r\n");
                var req = Encoding.ASCII.GetBytes(sb.ToString());
                ns.Write(req, 0, req.Length); ns.Flush();
                var ms = new MemoryStream();
                byte[] tmp = new byte[1024];
                while (IndexOf(ms.ToArray(), "\r\n\r\n") < 0)
                {
                    int n = ns.Read(tmp, 0, tmp.Length);
                    if (n <= 0) break;
                    ms.Write(tmp, 0, n);
                }
                string resp = Encoding.ASCII.GetString(ms.ToArray());
                int sp = resp.IndexOf(' ');
                if (sp < 0 || !resp.Substring(sp + 1).StartsWith("200"))
                {
                    tcp.Close();
                    return null;
                }
                return tcp;
            }
            catch
            {
                try { tcp.Close(); } catch { }
                return null;
            }
        }

        private static void Tunnel(Stream client, string host, int port, byte[] leftover)
        {
            try
            {
                using (var up = ConnectTcp(host, port, true))
                {
                    if (up == null) return;
                    var us = up.GetStream();
                    if (leftover != null && leftover.Length > 0) us.Write(leftover, 0, leftover.Length);
                    var t1 = new Thread(() => Pipe(client, us)) { IsBackground = true };
                    var t2 = new Thread(() => Pipe(us, client)) { IsBackground = true };
                    t1.Start(); t2.Start();
                    t1.Join(); t2.Join();
                }
            }
            catch { }
        }

        private static void Pipe(Stream src, Stream dst)
        {
            byte[] buf = new byte[65536];
            try
            {
                while (true)
                {
                    int n = src.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n); dst.Flush();
                }
            }
            catch { }
        }

        private static byte[] ReadBody(Stream s, int contentLen, byte[] leftover)
        {
            var ms = new MemoryStream();
            if (leftover != null && leftover.Length > 0)
            {
                int take = Math.Min(leftover.Length, contentLen > 0 ? contentLen : leftover.Length);
                ms.Write(leftover, 0, take);
                // if leftover had more than body, ignore rest
                if (contentLen > 0 && leftover.Length > contentLen) return ms.ToArray();
            }
            if (contentLen > 0)
            {
                while (ms.Length < contentLen)
                {
                    byte[] buf = new byte[4096];
                    int n = s.Read(buf, 0, Math.Min(buf.Length, contentLen - (int)ms.Length));
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                }
            }
            return ms.ToArray();
        }

        private static Tuple<string, string> Rewrite(string host, string path, string query, int mirrorIndex = -1)
        {
            string qs = string.IsNullOrEmpty(query) ? "" : "?" + query;
            int mi = (mirrorIndex < 0) ? Settings.Mirror : mirrorIndex;
            string mirror = Mirrors.List[mi % Mirrors.List.Length];
            // github.com: all paths go through mirrors (no direct bypass)
            // jsdelivr special for raw files
            if (mirror == "jsdelivr")
            {
                if (host == "raw.githubusercontent.com")
                {
                    var parts = (path ?? "").Trim('/').Split(new[] { '/' }, 4);
                    if (parts.Length >= 4)
                    {
                        string owner = parts[0], repo = parts[1], branch = parts[2], filepath = parts[3];
                        return Tuple.Create("cdn.jsdelivr.net", "/gh/" + owner + "/" + repo + "@" + branch + "/" + filepath + qs);
                    }
                }
                mirror = Mirrors.List[0];
            }
            Uri m;
            try { m = new Uri(mirror); } catch { m = new Uri(Mirrors.List[0]); }
            string originalUrl = "https://" + host + path + qs;
            string newPath = (m.AbsolutePath.TrimEnd('/') ) + "/" + originalUrl;
            if (newPath == "/") newPath = "/" + originalUrl;
            return Tuple.Create(m.Host, newPath);
        }

        private static string ResolveIPv4(string host)
        {
            try
            {
                foreach (var ip in Dns.GetHostAddresses(host))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork) return ip.ToString();
                }
            }
            catch { }
            return null;
        }

        private static bool Contains(byte[] data, string needle)
        {
            return IndexOf(data, needle) >= 0;
        }

        private static int IndexOf(byte[] data, string needle)
        {
            if (data == null || data.Length == 0) return -1;
            byte[] n = Encoding.ASCII.GetBytes(needle);
            for (int i = 0; i <= data.Length - n.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < n.Length; j++) if (data[i + j] != n[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }
    }

    internal class NoFocusButton : Button
    {
        protected override bool ShowFocusCues { get { return false; } }
    }

    internal class MainForm : Form
    {
        private readonly TextBox log = new TextBox();
        // mirror combo removed
        private readonly TextBox chain = new TextBox();
        private readonly TextBox port = new TextBox();
        private readonly Button toggleBtn = new Button();
        private readonly Logger logger = new Logger();
        private Label _caStatus;
        private Label _lblChain;
        private Button _openDir;
        private Button _proxyListBtn;
        private Panel _top;
        private Label _lblP;
        private Panel _bottom;
        private Label _stats;
        private Button _themeBtn;
        private Panel _logWrap;
        private Panel _chainWrap;
        private Panel _portWrap;
        private NotifyIcon _tray;
        private bool _exiting;

        public MainForm()
        {
            Text = "GitHub Proxy Client";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = true;
            Width = 760; Height = 520;
            AutoScaleMode = AutoScaleMode.None;
            Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
            Settings.Load();
            ProxyEngine.Log = logger;
            DetectHtmlMirrors();

            var top = new Panel { Dock = DockStyle.Top, Height = 46 };
            _top = top;
            // mirror selection removed (concurrent all mirrors)

            var lblChain = new Label { Text = "下级代理", Left = 10, Top = 17, AutoSize = true };
            _lblChain = lblChain;
            chain.Text = Settings.ChainProxy; chain.AutoSize = false; chain.Dock = DockStyle.Fill;
            var chainWrap = new Panel { Left = 76, Top = 12, Width = 283, Height = 20, BackColor = Color.White };
            chainWrap.Controls.Add(chain);
            AddInputBorder(chainWrap);
            _chainWrap = chainWrap;
            var lblP = new Label { Text = "代理端口", Left = 367, Top = 17, AutoSize = true };
            _lblP = lblP;
            port.Text = Settings.Port.ToString(); port.AutoSize = false; port.Dock = DockStyle.Fill;
            var portWrap = new Panel { Left = 431, Top = 12, Width = 57, Height = 20, BackColor = Color.White };
            portWrap.Controls.Add(port);
            AddInputBorder(portWrap);
            _portWrap = portWrap;

            toggleBtn.Text = "开启代理"; toggleBtn.Left = 496; toggleBtn.Top = 12; toggleBtn.Width = 82;

            _proxyListBtn = new Button { Text = "代理列表", Left = 586, Top = 12, Width = 82 };
            _proxyListBtn.Click += (s, e) => ShowProxyListDialog();
            var openDir = new Button { Text = "打开目录", Left = 676, Top = 12, Width = 82 };
            var caStatus = new Label { Text = "CA: 检测中...", Left = 766, Top = 17, AutoSize = true };
            openDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            caStatus.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            top.Controls.AddRange(new Control[] { lblChain, chainWrap, lblP, portWrap, toggleBtn, _proxyListBtn, openDir, caStatus });
            // store reference
            _caStatus = caStatus;
            _openDir = openDir;
            log.Multiline = true; log.ScrollBars = ScrollBars.Vertical; log.Dock = DockStyle.Fill; log.ReadOnly = true; log.BackColor = System.Drawing.Color.White;
            log.Font = new System.Drawing.Font("Consolas", 9);
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 26 };
            var stats = new Label
            {
                Text = "速度 0 B/s   连接 0   总计 0 B",
                TextAlign = System.Drawing.ContentAlignment.MiddleRight,
                Padding = new Padding(0, 0, 12, 0)
            };
            var themeBtn = new NoFocusButton
            {
                Text = "☾", TabStop = false, FlatStyle = FlatStyle.Flat,
                Font = new System.Drawing.Font("Microsoft YaHei UI", 11F)
            };
            themeBtn.FlatAppearance.BorderSize = 0;
            themeBtn.Click += (s, e) => { Settings.Dark = !Settings.Dark; Settings.Save(); ApplyTheme(); };
            bottom.Controls.Add(stats);
            bottom.Controls.Add(themeBtn);
            _bottom = bottom; _stats = stats; _themeBtn = themeBtn;
            Action layoutBottom = () =>
            {
                themeBtn.SetBounds(12, 1, 26, bottom.ClientSize.Height - 2);
                stats.SetBounds(42, 0, Math.Max(0, bottom.ClientSize.Width - 42), bottom.ClientSize.Height);
            };
            bottom.Resize += (s, e) => layoutBottom();
            layoutBottom();
            var logWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0) };
            logWrap.Controls.Add(log);
            _logWrap = logWrap;
            // add Fill first, then bottom bar, then Top panel: WinForms docks highest-z first, so Top must be added last
            Controls.Add(logWrap);
            Controls.Add(bottom);
            Controls.Add(top);
            ApplyTheme();

            long lastTotal = 0;
            var lastTick = DateTime.UtcNow;
            var statsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            statsTimer.Tick += (s, e) =>
            {
                var now = DateTime.UtcNow;
                long total = ProxyEngine.TotalBytes;
                double sec = Math.Max(0.05, (now - lastTick).TotalSeconds);
                long speed = (long)Math.Max(0, (total - lastTotal) / sec);
                lastTotal = total; lastTick = now;
                stats.Text = "速度 " + FmtBytes(speed) + "/s   连接 " + ProxyEngine.ActiveConnections + "   总计 " + FmtBytes(total);
            };
            statsTimer.Start();

            logger.Line += (s) => { if (InvokeRequired) Invoke(new Action<string>((x) => log.AppendText(x + "\r\n")), s); else log.AppendText(s + "\r\n"); };

            toggleBtn.Click += (s, e) => { if (ProxyEngine.IsRunning) Stop(); else Start(); };
            openDir.Click += (s, e) => Process.Start("explorer.exe", Settings.Dir);

            Icon appIcon = null;
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            if (appIcon != null) { Icon = appIcon; }

            var menu = new ContextMenuStrip();
            var miShow = new ToolStripMenuItem("显示主界面");
            miShow.Click += (s, e) => RestoreFromTray();
            var miStartup = new ToolStripMenuItem("开机启动") { CheckOnClick = true };
            Action refreshStartup = () => miStartup.Checked = IsAutoStart();
            Action<bool> setStartup = on =>
            {
                try
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (on) k.SetValue("GhProxyClient", "\"" + Application.ExecutablePath + "\"");
                        else k.DeleteValue("GhProxyClient", false);
                    }
                }
                catch (Exception ex) { logger.Write("开机启动设置失败: " + ex.Message); refreshStartup(); }
            };
            miStartup.Click += (s, e) => setStartup(miStartup.Checked);

            Func<string> gitProxyUrl = () =>
            {
                int p;
                if (!int.TryParse((port.Text ?? "").Trim(), out p)) p = Settings.Port;
                return "http://127.0.0.1:" + p;
            };
            var miGitProxy = new ToolStripMenuItem("git代理") { CheckOnClick = true };
            Action refreshGitProxy = () =>
            {
                string val;
                miGitProxy.Checked = GetGitProxy(out val) &&
                    string.Equals((val ?? "").Trim(), gitProxyUrl(), StringComparison.OrdinalIgnoreCase);
            };
            miGitProxy.Click += (s, e) =>
            {
                var url = gitProxyUrl();
                if (miGitProxy.Checked)
                {
                    if (SetGitProxy(url)) logger.Write("git 代理已设置: " + url);
                    else
                    {
                        miGitProxy.Checked = false;
                        logger.Write("git 代理设置失败（请确认已安装 git）");
                    }
                }
                else
                {
                    UnsetGitProxy();
                    logger.Write("git 代理设置已删除");
                }
            };
            menu.Opening += (s, e) => { refreshStartup(); refreshGitProxy(); };
            refreshStartup();
            refreshGitProxy();
            var miExit = new ToolStripMenuItem("退出");
            miExit.Click += (s, e) =>
            {
                _exiting = true;
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
                Close();
            };
            menu.Items.Add(miShow);
            menu.Items.Add(miStartup);
            menu.Items.Add(miGitProxy);
            menu.Items.Add(miExit);
            _tray = new NotifyIcon { Icon = Icon ?? appIcon, Text = "GitHub Proxy Client", ContextMenuStrip = menu, Visible = true };
            _tray.DoubleClick += (s, e) => RestoreFromTray();

            Shown += (s, e) => { ApplyTheme(); EnsureCaInstalled(); Start(); };
            FormClosing += (s, e) =>
            {
                if (!_exiting && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                    return;
                }
                statsTimer.Stop();
                Stop();
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            };
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        private static void ApplyDarkChrome(IntPtr hwnd, Control scrollCtl, bool dark)
        {
            try
            {
                int v = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, 20, ref v, sizeof(int));
                DwmSetWindowAttribute(hwnd, 19, ref v, sizeof(int));
            }
            catch { }
            if (scrollCtl != null)
            {
                try { SetWindowTheme(scrollCtl.Handle, dark ? "DarkMode_Explorer" : "Explorer", null); scrollCtl.Invalidate(); }
                catch { }
            }
        }

        private static void AddInputBorder(Panel p)
        {
            p.Paint += (s, e) =>
            {
                if (!Settings.Dark) return;
                int w = p.ClientSize.Width, h = p.ClientSize.Height;
                using (var br = new SolidBrush(Color.FromArgb(140, 140, 140)))
                {
                    e.Graphics.FillRectangle(br, 0, 0, w, 1);
                    e.Graphics.FillRectangle(br, 0, h - 1, w, 1);
                    e.Graphics.FillRectangle(br, 0, 0, 1, h);
                    e.Graphics.FillRectangle(br, w - 1, 0, 1, h);
                }
            };
        }

        private static void CenterInput(TextBox tb, Panel wrap)
        {
            EventHandler center = (s, e) =>
            {
                tb.Left = 2;
                tb.Width = Math.Max(0, wrap.ClientSize.Width - 4);
                tb.Top = Math.Max(0, (wrap.ClientSize.Height - tb.Height) / 2);
            };
            wrap.Resize += center;
            center(null, EventArgs.Empty);
        }

        private void ApplyTheme()
        {
            bool d = Settings.Dark;
            Color bg = d ? Color.FromArgb(32, 32, 32) : SystemColors.Control;
            Color fg = d ? Color.White : SystemColors.ControlText;
            Color boxBg = d ? Color.FromArgb(45, 45, 48) : Color.White;
            Color boxFg = d ? Color.FromArgb(230, 230, 230) : SystemColors.ControlText;
            BackColor = bg;
            _top.BackColor = bg; _bottom.BackColor = bg;
            _stats.BackColor = bg; _stats.ForeColor = fg;
            _logWrap.BackColor = d ? Color.FromArgb(110, 110, 110) : SystemColors.Control;
            _logWrap.Padding = d ? new Padding(1) : new Padding(0);
            log.BorderStyle = d ? BorderStyle.None : BorderStyle.Fixed3D;
            log.BackColor = d ? Color.FromArgb(64, 64, 64) : Color.White;
            log.ForeColor = d ? Color.FromArgb(220, 220, 220) : SystemColors.ControlText;
            foreach (Control c in _top.Controls)
            {
                var l = c as Label;
                if (l != null)
                {
                    l.BackColor = bg;
                    if (l == _caStatus)
                    {
                        if (l.Text.Contains("已安装")) l.ForeColor = d ? Color.LightGreen : Color.Green;
                        else if (l.Text.Contains("未安装")) l.ForeColor = d ? Color.Tomato : Color.Red;
                    }
                    else l.ForeColor = fg;
                    continue;
                }
                var wp = c as Panel;
                if (wp != null && wp.Controls.Count == 1 && wp.Controls[0] is TextBox)
                {
                    var itb = (TextBox)wp.Controls[0];
                    itb.BackColor = boxBg; itb.ForeColor = boxFg;
                    itb.BorderStyle = d ? BorderStyle.None : BorderStyle.Fixed3D;
                    wp.Padding = d ? new Padding(1) : new Padding(0);
                    wp.BackColor = boxBg;
                    wp.Invalidate();
                    continue;
                }
                var tb = c as TextBox;
                if (tb != null) { tb.BackColor = boxBg; tb.ForeColor = boxFg; continue; }
                var b = c as Button;
                if (b != null)
                {
                    b.FlatStyle = d ? FlatStyle.Flat : FlatStyle.Standard;
                    b.UseVisualStyleBackColor = false;
                    b.BackColor = d ? Color.FromArgb(60, 60, 64) : Color.White;
                    b.ForeColor = fg;
                    b.FlatAppearance.BorderColor = Color.FromArgb(95, 95, 100);
                }
            }
            _themeBtn.FlatStyle = FlatStyle.Flat;
            _themeBtn.BackColor = bg;
            _themeBtn.ForeColor = d ? Color.Gold : Color.FromArgb(70, 70, 70);
            _themeBtn.FlatAppearance.BorderSize = 0;
            _themeBtn.FlatAppearance.MouseOverBackColor = bg;
            _themeBtn.FlatAppearance.MouseDownBackColor = bg;
            _themeBtn.Text = d ? "☀" : "☾";
            ApplyDarkChrome(Handle, log, d);
            Invalidate(true);
        }

        private static bool IsAutoStart()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    return k != null && k.GetValue("GhProxyClient") != null;
                }
            }
            catch { return false; }
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        // probe all mirrors in parallel once on startup and on proxy list save
        public static void DetectHtmlMirrors()
        {
            var snapshot = Mirrors.List;
            var hosts = new ConcurrentBag<string>();
            Parallel.For(0, snapshot.Length, i =>
            {
                var m = snapshot[i];
                if (m == "jsdelivr") return;
                Uri mu;
                if (Uri.TryCreate(m, UriKind.Absolute, out mu) && ProbeHtmlWithRetry(m)) hosts.Add(mu.Host);
            });
            Mirrors.HtmlHosts = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
            if (ProxyEngine.Log != null) ProxyEngine.Log.Write("HTML 探测完成，支持完整网页 " + Mirrors.HtmlHosts.Count + " 个: " + string.Join(", ", Mirrors.HtmlHosts));
        }

        // probe a mirror with a known-existing GitHub HTML page; true only on real GitHub 200 HTML
        private static bool ProbeHtmlWithRetry(string mirror)
        {
            for (int attempt = 0; attempt < 2; attempt++)
                if (ProbeHtml(mirror)) return true;
            return false;
        }

        private static bool ProbeHtml(string mirror)
        {
            Uri mu;
            if (!Uri.TryCreate(mirror, UriKind.Absolute, out mu) || mu.Scheme != "https" && mu.Scheme != "http") return false;
            string baseUrl = mirror.EndsWith("/") ? mirror : mirror + "/";
            var handler = new HttpClientHandler
            {
                UseProxy = false, AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (m, c, ch, e) => true
            };
            var wp = ProxyEngine.ChainWebProxy();
            if (wp != null) { handler.UseProxy = true; handler.Proxy = wp; }
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) })
            {
                var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "https://github.com/ifeng369/gh-proxy-client");
                req.Headers.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
                try
                {
                    var resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                    bool ok = (int)resp.StatusCode == 200 && resp.Headers.Contains("x-github-request-id") &&
                        resp.Content.Headers.ContentType != null &&
                        resp.Content.Headers.ContentType.MediaType == "text/html";
                    try { resp.Dispose(); } catch { }
                    return ok;
                }
                catch { return false; }
            }
        }

        private void ShowProxyListDialog()
        {
            float df = 1f;
            using (var g = CreateGraphics()) df = g.DpiX / 96f;
            var dlg = new Form
            {
                Text = "代理列表（一行一个地址）",
                Width = (int)Math.Round(480 * df), Height = (int)Math.Round(420 * df),
                AutoScaleMode = AutoScaleMode.None,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false, MaximizeBox = false,
                Font = Font, Icon = Icon
            };
            var tb = new TextBox
            {
                Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9),
                Text = string.Join("\r\n", Array.FindAll(Mirrors.List, x => x != "jsdelivr"))
            };
            var tbWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), BackColor = Color.FromArgb(140, 140, 140) };
            tbWrap.Controls.Add(tb);
            int bw = (int)Math.Round(80 * df), bh = (int)Math.Round(26 * df), gap = (int)Math.Round(8 * df), pad = (int)Math.Round(10 * df);
            var panel = new Panel { Dock = DockStyle.Bottom, Height = (int)Math.Round(42 * df) };
            var ok = new Button { Text = "保存", Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
            var cancel = new Button { Text = "取消", Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
            panel.Controls.Add(ok); panel.Controls.Add(cancel);
            if (Settings.Dark)
            {
                dlg.BackColor = panel.BackColor = Color.FromArgb(32, 32, 32);
                tb.BackColor = Color.FromArgb(45, 45, 48); tb.ForeColor = Color.White;
                foreach (var b in new[] { ok, cancel })
                {
                    b.FlatStyle = FlatStyle.Flat; b.UseVisualStyleBackColor = false;
                    b.BackColor = Color.FromArgb(60, 60, 64); b.ForeColor = Color.White;
                    b.FlatAppearance.BorderColor = Color.FromArgb(95, 95, 100);
                }
            }
            panel.Resize += (s, e) =>
            {
                cancel.Left = panel.ClientSize.Width - cancel.Width - pad;
                ok.Left = cancel.Left - ok.Width - gap;
            };
            dlg.Controls.Add(tbWrap);
            dlg.Controls.Add(panel);
            cancel.Click += (s, e) => dlg.Close();
            ok.Click += (s, e) =>
            {
                var list = new List<string>();
                foreach (var raw in tb.Text.Replace("\r", "").Split('\n'))
                {
                    var v = raw.Trim();
                    if (v.Length == 0) continue;
                    if (v != "jsdelivr")
                    {
                        if (!v.Contains("://")) v = "https://" + v;
                        if (!v.EndsWith("/")) v += "/";
                    }
                    list.Add(v);
                }
                if (list.Count == 0) { MessageBox.Show(dlg, "至少填写一个代理地址", "代理列表"); return; }
                int shown = list.Count;
                list.Add("jsdelivr");
                Mirrors.List = list.ToArray();
                lock (Settings.Sticky) Settings.Sticky.Clear();
                DetectHtmlMirrors();
                Settings.Save();
                logger.Write("代理列表已更新，共 " + shown + " 个，支持完整网页 " + Mirrors.HtmlHosts.Count + " 个");
                dlg.Close();
            };
            dlg.Shown += (s, e) =>
            {
                cancel.Left = panel.ClientSize.Width - cancel.Width - pad;
                ok.Left = cancel.Left - ok.Width - gap;
                tb.AppendText("\r\n");
                tb.Select(tb.TextLength, 0);
                tb.ScrollToCaret();
                ApplyDarkChrome(dlg.Handle, tb, Settings.Dark);
            };
            dlg.ShowDialog(this);
        }

        private static bool RunGit(string args, out string output)
        {
            output = "";
            try
            {
                var psi = new ProcessStartInfo("git", args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return false; }
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        private static bool GetGitProxy(out string value)
        {
            string o;
            bool ok = RunGit("config --global --get http.https://github.com.proxy", out o);
            value = ok ? o.Trim() : "";
            return ok && value.Length > 0;
        }

        private static bool SetGitProxy(string url)
        {
            string o;
            if (!RunGit("config --global http.https://github.com.proxy \"" + url + "\"", out o)) return false;
            return GetGitProxy(out o) && string.Equals(o.Trim(), url, StringComparison.OrdinalIgnoreCase);
        }

        private static void UnsetGitProxy()
        {
            string o;
            RunGit("config --global --unset-all http.https://github.com.proxy", out o);
        }

        private static string FmtBytes(long b)
        {
            if (b < 1024) return b + " B";
            double v = b; string[] u = { "KB", "MB", "GB", "TB" }; int i = 0;
            do { v /= 1024; i++; } while (v >= 1024 && i < u.Length);
            return v.ToString("0.0") + " " + u[i - 1];
        }

        private void Start()
        {
            try
            {
                if (ProxyEngine.IsRunning) return;
                int p;
                if (!int.TryParse(port.Text, out p)) p = 8787;
                Settings.Port = p;
                Settings.ChainProxy = (chain.Text ?? "").Trim();
                Settings.Save();
                ProxyEngine.Start(p, 0, logger);
                SetSystemProxy(true);
                EnsureCaInstalled();
                toggleBtn.Text = "关闭代理";
            }
            catch (Exception ex)
            {
                logger.Write("启动失败: " + ex.Message);
            }
        }

        private void Stop()
        {
            ProxyEngine.Stop();
            SetSystemProxy(false);
            toggleBtn.Text = "开启代理";
        }

        private bool EnsureCaInstalled()
        {
            string pfx = System.IO.Path.Combine(Settings.Dir, "gh-proxy-ca.pfx");
            if (!File.Exists(pfx)) { UpdateCaStatus(false, "CA 文件不存在"); return false; }
            try
            {
                var cert = new X509Certificate2(pfx, "ghproxy");
                var pub = new X509Certificate2(cert.Export(X509ContentType.Cert));
                bool ok = false;
                try
                {
                    var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
                    store.Open(OpenFlags.ReadWrite);
                    if (store.Certificates.Find(X509FindType.FindByThumbprint, pub.Thumbprint, false).Count == 0)
                        store.Add(pub);
                    store.Close();
                    ok = true;
                }
                catch
                {
                    var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    if (store.Certificates.Find(X509FindType.FindByThumbprint, pub.Thumbprint, false).Count == 0)
                        store.Add(pub);
                    store.Close();
                    ok = true;
                }
                UpdateCaStatus(ok, ok ? "CA 已安装" : "CA 未安装");
                return ok;
            }
            catch (Exception ex)
            {
                UpdateCaStatus(false, "CA 安装失败: " + ex.Message);
                return false;
            }
        }

        private void UpdateCaStatus(bool ok, string msg)
        {
            if (_caStatus == null) return;
            if (InvokeRequired) { Invoke(new Action(() => UpdateCaStatus(ok, msg))); return; }
            _caStatus.Text = msg;
            _caStatus.ForeColor = ok ? (Settings.Dark ? System.Drawing.Color.LightGreen : System.Drawing.Color.Green) : (Settings.Dark ? System.Drawing.Color.Tomato : System.Drawing.Color.Red);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            float f;
            using (var g = CreateGraphics()) f = g.DpiX / 96f;
            if (f > 1.01f || f < 0.99f)
            {
                ScaleControls(this, f);
                Width = (int)Math.Round(Width * f);
                Height = (int)Math.Round(Height * f);
            }
            // responsive layout: input stretches, right-side controls stay right-aligned
            PerformLayout();
            LayoutTopRow();
            _chainWrap.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _lblP.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _portWrap.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            toggleBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _openDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _proxyListBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _caStatus.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            // center on the screen that currently has the mouse cursor
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
        }

        private void LayoutTopRow()
        {
            if (_top == null || _caStatus == null || _openDir == null) return;
            int gap = 8;
            int x = _top.ClientSize.Width - 10;
            _caStatus.Left = x - _caStatus.PreferredWidth; x = _caStatus.Left - gap;
            _openDir.Left = x - _openDir.Width; x = _openDir.Left - gap;
            _proxyListBtn.Left = x - _proxyListBtn.Width; x = _proxyListBtn.Left - gap;
            toggleBtn.Left = x - toggleBtn.Width; x = toggleBtn.Left - gap;
            _portWrap.Left = x - _portWrap.Width; x = _portWrap.Left - 10;
            _lblP.Left = x - _lblP.PreferredWidth - 4;
            _chainWrap.Width = Math.Max(80, _lblP.Left - 8 - _chainWrap.Left);
            int cy = _top.ClientSize.Height / 2;
            _lblChain.Top = cy - _lblChain.Height / 2;
            _chainWrap.Top = cy - _chainWrap.Height / 2;
            _lblP.Top = cy - _lblP.Height / 2;
            _portWrap.Top = cy - _portWrap.Height / 2;
            toggleBtn.Top = cy - toggleBtn.Height / 2;
            _proxyListBtn.Top = cy - _proxyListBtn.Height / 2;
            _openDir.Top = cy - _openDir.Height / 2;
            _caStatus.Top = cy - _caStatus.Height / 2;
        }

        private static void ScaleControls(Control parent, float f)
        {
            foreach (Control c in parent.Controls)
            {
                if (c.Dock != DockStyle.Fill)
                    c.Bounds = new System.Drawing.Rectangle(
                        (int)Math.Round(c.Left * f), (int)Math.Round(c.Top * f),
                        (int)Math.Round(c.Width * f), (int)Math.Round(c.Height * f));
                // GDI+ point fonts already shrink/grow with system DPI; scaling Size would double-scale
                ScaleControls(c, f);
            }
        }

        private void SetSystemProxy(bool on)
        {
            const string reg = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(reg))
            {
                if (on) { k.SetValue("ProxyEnable", 1); k.SetValue("ProxyServer", "127.0.0.1:" + port.Text); }
                else { k.SetValue("ProxyEnable", 0); }
            }
            logger.Write(on ? "已设置系统代理" : "已取消系统代理");
        }
    }

    internal class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            bool created;
            using (var mutex = new System.Threading.Mutex(true, "GhProxyClient_SingleInstance", out created))
            {
                if (!created)
                {
                    // already running: restore and focus the existing window (even if hidden in tray)
                    IntPtr h = FindWindow(null, "GitHub Proxy Client");
                    if (h != IntPtr.Zero)
                    {
                        ShowWindow(h, 9); // SW_RESTORE
                        SetForegroundWindow(h);
                    }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}

