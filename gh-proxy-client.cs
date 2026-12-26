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
using System.Linq;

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
        public static bool LocalLog;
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
                if (k == "local_log") LocalLog = string.Equals(v, "1", StringComparison.OrdinalIgnoreCase);
                if (k == "proxy" && v.Length > 0) proxies.Add(v);
                if (k.StartsWith("caps|", StringComparison.Ordinal)) Mirrors.LoadCaps(k.Substring(5), v);
                if (k == "cf_ips") CfIpProvider.LoadSaved(v);
            }
            if (proxies.Count > 0)
            {
                // jsdelivr is an internal route, never shown/edited as a user proxy
                var cleaned = new List<string>();
                foreach (var p in proxies) if (p != "jsdelivr") cleaned.Add(p);
                cleaned.Add("jsdelivr");
                Mirrors.List = cleaned.ToArray();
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
              .Append("\ntheme = ").Append(Dark ? "dark" : "light")
              .Append("\nlocal_log = ").Append(LocalLog ? "1" : "0").Append('\n');
            foreach (var p in Mirrors.List) if (p != "jsdelivr") sb.Append("proxy = ").Append(p).Append('\n');
            sb.Append("cf_ips = ").Append(CfIpProvider.SaveText()).Append('\n');
            foreach (var kv in Mirrors.CapsText()) sb.Append("caps|").Append(kv.Key).Append(" = ").Append(kv.Value).Append('\n');
            File.WriteAllText(IniPath, sb.ToString());
            }
        }
    }

    internal static class Mirrors
    {
        public static HashSet<string> HtmlHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> AssetHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> RawHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> GitHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> ApiHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static HashSet<string> RangeHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static bool ProbeDone;
        public static volatile bool Probing;
        public static int ProbeVersion;
        public static event Action ProbeStateChanged;
        private static readonly HashSet<string> _probePending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static void NotifyProbe()
        {
            Interlocked.Increment(ref ProbeVersion);
            try { var h = ProbeStateChanged; if (h != null) h(); } catch { }
        }
        public static bool IsProbePending(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            lock (_probePending) return _probePending.Contains(host);
        }
        public static void BeginProbe(IEnumerable<string> hosts)
        {
            lock (_probePending)
            {
                _probePending.Clear();
                if (hosts != null) foreach (var h in hosts) _probePending.Add(h);
            }
            Probing = true;
            NotifyProbe();
        }
        public static void BeginSingleProbe(string host)
        {
            lock (_probePending) _probePending.Add(host);
            NotifyProbe();
        }
        public static void EndProbeHost(string host)
        {
            lock (_probePending) _probePending.Remove(host);
            NotifyProbe();
        }
        public static void EndProbe()
        {
            lock (_probePending) _probePending.Clear();
            Probing = false;
            NotifyProbe();
        }
        private static readonly Dictionary<string,int> _probeFails = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        // only mark a mirror dead after 3 consecutive full probes fail all capabilities
        public static void RecordProbe(string host, bool anyOk)
        {
            if (string.IsNullOrEmpty(host)) return;
            lock (_probeFails)
            {
                int n = anyOk ? 0 : (_probeFails.ContainsKey(host) ? _probeFails[host] + 1 : 1);
                _probeFails[host] = n;
            }
        }
        public static int ProbeFails(string host)
        {
            if (string.IsNullOrEmpty(host)) return 0;
            lock (_probeFails) { int n; return _probeFails.TryGetValue(host, out n) ? n : 0; }
        }
        public static bool IsInvalid(string host)
        {
            if (string.IsNullOrEmpty(host)) return true;
            return ProbeFails(host) >= 3;
        }
        public static string CapabilityText(string host)
        {
            if (IsInvalid(host)) return "已失效：连续 3 次探测均未通过";
            var sb = new StringBuilder();
            if (HtmlHosts.Contains(host)) sb.Append("HTML 页面\n");
            if (GitHosts.Contains(host)) sb.Append("Git clone/fetch\n");
            if (ApiHosts.Contains(host)) sb.Append("API (api.github.com)\n");
            if (RawHosts.Contains(host)) sb.Append("Raw 文件\n");
            if (AssetHosts.Contains(host)) sb.Append("静态资源 (githubassets)\n");
            if (RangeHosts.Contains(host)) sb.Append("Release 分片下载 (Range)");
            return sb.ToString().TrimEnd('\n');
        }
        public static string CapabilityTags(string host)
        {
            var sb = new StringBuilder();
            if (HtmlHosts.Contains(host)) sb.Append("HTML ");
            if (GitHosts.Contains(host)) sb.Append("GIT ");
            if (ApiHosts.Contains(host)) sb.Append("API ");
            if (RawHosts.Contains(host)) sb.Append("RAW ");
            if (AssetHosts.Contains(host)) sb.Append("CDN ");
            if (RangeHosts.Contains(host)) sb.Append("RANGE");
            return sb.ToString().Trim();
        }
        // persist capability bits per mirror host in config.ini as caps|<host> = H,G,A,R,C,P
        public static void LoadCaps(string host, string v)
        {
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(v)) return;
            if (v.IndexOf('H') >= 0) HtmlHosts.Add(host);
            if (v.IndexOf('G') >= 0) GitHosts.Add(host);
            if (v.IndexOf('A') >= 0) ApiHosts.Add(host);
            if (v.IndexOf('R') >= 0) RawHosts.Add(host);
            if (v.IndexOf('C') >= 0) AssetHosts.Add(host);
            if (v.IndexOf('P') >= 0) RangeHosts.Add(host);
        }
        public static List<KeyValuePair<string,string>> CapsText()
        {
            var res = new List<KeyValuePair<string,string>>();
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in List) { Uri u; if (Uri.TryCreate(m, UriKind.Absolute, out u)) live.Add(u.Host); }
            foreach (var h in live)
            {
                var sb = new StringBuilder();
                if (HtmlHosts.Contains(h)) sb.Append('H');
                if (GitHosts.Contains(h)) sb.Append('G');
                if (ApiHosts.Contains(h)) sb.Append('A');
                if (RawHosts.Contains(h)) sb.Append('R');
                if (AssetHosts.Contains(h)) sb.Append('C');
                if (RangeHosts.Contains(h)) sb.Append('P');
                if (sb.Length > 0) res.Add(new KeyValuePair<string,string>(h, sb.ToString()));
            }
            return res;
        }
        public static void Prune()
        {
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in List)
            {
                Uri u;
                if (Uri.TryCreate(m, UriKind.Absolute, out u)) live.Add(u.Host);
            }
            lock (_errors)
            {
                foreach (var k in new List<string>(_errors.Keys)) if (!live.Contains(k)) { _errors.Remove(k); _lastError.Remove(k); }
            }
            lock (_latency)
            {
                foreach (var k in new List<string>(_latency.Keys))
                {
                    string h = k.Substring(2);
                    if (!live.Contains(h)) _latency.Remove(k);
                }
            }
            lock (_probeFails)
                foreach (var h in new List<string>(_probeFails.Keys)) if (!live.Contains(h)) _probeFails.Remove(h);
        }
        // EWMA response-header latency in ms, separate for HTML pages and other requests; lower is faster
        private static readonly Dictionary<string,double> _latency = new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        private static string Key(string host, bool html) { return (html ? "H|" : "R|") + host; }
        public static void Record(string host, double ms, bool html)
        {
            if (string.IsNullOrEmpty(host)) return;
            lock (_latency)
            {
                double sample = Math.Min(ms, 8000);
                string k = Key(host, html);
                double prev;
                if (!_latency.TryGetValue(k, out prev)) _latency[k] = sample;
                else _latency[k] = prev * 0.7 + sample * 0.3;
            }
        }
        public static double Latency(string host, bool html)
        {
            lock (_latency)
            {
                double v;
                return _latency.TryGetValue(Key(host, html), out v) ? v : 0;
            }
        }
        public static void ResetLatency()
        {
            lock (_latency) _latency.Clear();
        }
        private static readonly Dictionary<string,int> _errors = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string,DateTime> _lastError = new Dictionary<string,DateTime>(StringComparer.OrdinalIgnoreCase);
        private static int _orderSalt;
        public static void AddError(string host)
        {
            if (string.IsNullOrEmpty(host)) return;
            lock (_errors)
            {
                int n; _errors.TryGetValue(host, out n);
                _errors[host] = Math.Min(n + 1, 9999);
                _lastError[host] = DateTime.UtcNow;
            }
        }
        public static int Errors(string host)
        {
            lock (_errors)
            {
                int n; return _errors.TryGetValue(host, out n) ? n : 0;
            }
        }
        public static List<string> Ordered(IEnumerable<string> hosts, bool html)
        {
            var list = new List<string>(hosts);
            var rnd = new Random(Environment.TickCount ^ Interlocked.Increment(ref _orderSalt));
            var score = new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;
            lock (_errors)
            lock (_latency)
            {
                foreach (var h in list)
                {
                    int n; _errors.TryGetValue(h, out n);
                    DateTime last; _lastError.TryGetValue(h, out last);
                    double age = (now - last).TotalSeconds;
                    int recent = age < 60 ? n : (age < 300 ? n / 2 : 0);
                    double lat; _latency.TryGetValue(Key(h, html), out lat);
                    // jitter must outweigh latency differences so traffic spreads across healthy mirrors
                    score[h] = (lat > 0 ? lat : 3000) + recent * 800 + rnd.Next(0, 5000);
                }
            }
            list.Sort((a, b) => score[a].CompareTo(score[b]));
            return list;
        }
        public static string[] List = new[] {
            "https://github.akams.cn/",
            "https://ghproxy.homeboyc.cn/",
            "https://ghproxy.net/",
            "https://bgithub.xyz/",
            "https://gitclone.com/",
            "https://gh.beimengvv.xyz/",
            "https://github.ednovas.xyz/",
            "https://ghproxy.imciel.com/",
            "https://gh-proxy.com/",
            "https://ghproxy.felicity.land/",
            "https://gh.ifeng369.top/",
            "https://ghproxy.monkeyray.net/",
            "https://ghgo.de5.net/",
            "https://gh.monlor.com/",
            "https://fastgit.cc/",
            "https://tvv.tw/",
            "https://ghp.keleyaa.com/",
            "https://cfgh.ikgy.top/",
            "https://xsadwsd.kdns.fr/",
            "https://gh.hhsstt.cc.cd/",
            "jsdelivr"
        };
    }

    // Cloudflare optimized IP list fetched from best-cf-ip, used to bind CF mirror connections in-process.
    internal static class CfIpProvider
    {
        public const string SourceUrl = "https://raw.githubusercontent.com/ifeng369/best-cf-ip/main/best-cf-ip.txt";
        public const string SourceUrlAlt = "https://gh-proxy.com/https://raw.githubusercontent.com/ifeng369/best-cf-ip/main/best-cf-ip.txt";
        public const int MaxIps = 12;
        private sealed class IpStat
        {
            public double Latency;
            public int Fails;
            public DateTime FailUntil;
        }
        private static readonly object _lock = new object();
        private static readonly Random _rng = new Random();
        private static List<string> _ips = new List<string>();
        private static readonly Dictionary<string,IpStat> _stats = new Dictionary<string,IpStat>(StringComparer.OrdinalIgnoreCase);
        private static string _raw = "";
        private static DateTime _lastFetch = DateTime.MinValue;
        private static int _generation;

        public static bool IsCandidateHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            foreach (var m in Mirrors.List)
            {
                Uri u;
                if (m == "jsdelivr" || !Uri.TryCreate(m, UriKind.Absolute, out u)) continue;
                if (u.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // Score each IP by recent latency and failures; mirror hash breaks ties to spread load.
        public static string PickIp(string mirrorHost) { return Choose(mirrorHost, null); }

        public static string NextIp(string mirrorHost, string failedIp) { return Choose(mirrorHost, failedIp); }

        private static string Choose(string mirrorHost, string exclude)
        {
            lock (_lock)
            {
                if (_ips.Count == 0 || !IsCandidateHost(mirrorHost)) return null;
                int hash = 0;
                foreach (char c in mirrorHost ?? "") hash = hash * 31 + c;
                int start = Math.Abs(hash) % _ips.Count;
                var now = DateTime.UtcNow;
                string best = null; double bestScore = double.MaxValue;
                for (int k = 0; k < _ips.Count; k++)
                {
                    string ip = _ips[(start + k) % _ips.Count];
                    if (ip == exclude) continue;
                    IpStat st;
                    double score;
                    // spread load across healthy IPs; jitter prevents locking onto one fastest IP
                    if (!_stats.TryGetValue(ip, out st)) score = k * 800 + _rng.Next(0, 1200);
                    else score = (st.FailUntil > now ? 30000 : 0) + st.Fails * 2500 + (st.Latency > 0 ? st.Latency * 0.25 : 750) + k * 800 + _rng.Next(0, 1200);
                    if (score < bestScore) { bestScore = score; best = ip; }
                }
                return best;
            }
        }

        public static void Report(string ip, double ms, bool ok)
        {
            if (string.IsNullOrEmpty(ip)) return;
            lock (_lock)
            {
                IpStat st;
                if (!_stats.TryGetValue(ip, out st)) { st = new IpStat(); _stats[ip] = st; }
                if (ok)
                {
                    st.Fails = 0; st.FailUntil = DateTime.MinValue;
                    st.Latency = st.Latency > 0 ? st.Latency * 0.8 + ms * 0.2 : ms;
                }
                else
                {
                    st.Fails++;
                    st.Latency = 0;
                    if (st.Fails >= 2) st.FailUntil = DateTime.UtcNow.AddSeconds(Math.Min(60, 10 * st.Fails));
                }
            }
        }

        public static int Generation { get { lock (_lock) return _generation; } }

        public static int Count { get { lock (_lock) return _ips.Count; } }
        public static string SaveText() { lock (_lock) return string.Join(",", _ips); }
        public static void LoadSaved(string v)
        {
            if (string.IsNullOrEmpty(v)) return;
            var ips = new List<string>();
            foreach (var s in v.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string ip = s.Trim();
                System.Net.IPAddress a;
                if (System.Net.IPAddress.TryParse(ip, out a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !ips.Contains(ip)) ips.Add(ip);
            }
            if (ips.Count == 0) return;
            lock (_lock) { _ips = ips; _generation++; }
        }
        public static string Info()
        {
            int n = Count;
            if (n == 0) return "CF IP: 未加载";
            return "CF 优选 IP: " + n + " 个";
        }

        public static void Refresh(bool force = false)
        {
            if (!force && (DateTime.UtcNow - _lastFetch).TotalMinutes < 20) return;
            _lastFetch = DateTime.UtcNow;
            try
            {
                // fetch directly without going through mirrors (avoids deadlock when mirrors are down)
                byte[] resp;
                if (!FetchSource(out resp)) { _lastFetch = DateTime.UtcNow.AddMinutes(-19); return; }
                string text = Encoding.UTF8.GetString(resp);
                var ips = new List<string>();
                foreach (var raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int cut = line.IndexOf('#');
                    if (cut > 0) line = line.Substring(0, cut).Trim();
                    int colon = line.LastIndexOf(':');
                    if (colon > 0) line = line.Substring(0, colon);
                    System.Net.IPAddress ip;
                    if (System.Net.IPAddress.TryParse(line, out ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        if (!ips.Contains(line)) ips.Add(line);
                        if (ips.Count >= MaxIps) break;
                    }
                }
                if (ips.Count == 0) return;
                lock (_lock)
                {
                    _raw = text;
                    _ips = ips;
                    // keep stats for IPs that are still in the list so latency history survives refresh
                    foreach (var old in new List<string>(_stats.Keys)) if (!ips.Contains(old)) _stats.Remove(old);
                    _generation++;
                }
                Settings.Save();
                if (ProxyEngine.Log != null) ProxyEngine.Log.Write("CF 优选 IP 已加载 " + ips.Count + " 个 (" + ips[0] + " ...)，已绑定到 CF 镜像连接");
            }
            catch { }
        }

        public static void StartBackgroundRefresh()
        {
            var t = new System.Threading.Thread(() =>
            {
                while (true)
                {
                    try { Refresh(); } catch { }
                    System.Threading.Thread.Sleep(60 * 1000);
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private static bool FetchSource(out byte[] response)
        {
            response = null;
            // with a chain proxy, fetch directly through it; without one, fetch via mirrors
            // so CF IP binding never deadlocks waiting for itself
            var urls = new List<string>();
            if (ProxyEngine.ChainEnabled())
            {
                urls.Add(SourceUrl);
                urls.Add(SourceUrlAlt);
            }
            else
            {
                foreach (var m in Mirrors.RawHosts)
                {
                    string s = m.EndsWith("/") ? m : m + "/";
                    urls.Add(s + SourceUrl);
                }
                foreach (var m in Mirrors.List)
                {
                    if (m == "jsdelivr") continue;
                    string s = m.EndsWith("/") ? m : m + "/";
                    string u = s + SourceUrl;
                    if (!urls.Contains(u)) urls.Add(u);
                }
                urls.Add(SourceUrlAlt);
            }
            foreach (var url in urls)
            {
                if (FetchOne(url, out response)) return true;
            }
            return false;
        }

        private static bool FetchOne(string url, out byte[] response)
        {
            response = null;
            try
            {
                Uri u = new Uri(url);
                string host = u.Host;
                using (var tcp = ProxyEngine.ConnectExternal(host, 443))
                {
                    if (tcp == null) return false;
                    tcp.ReceiveTimeout = 8000; tcp.SendTimeout = 5000;
                    var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false, (a, b, ch, e) => true);
                    ssl.AuthenticateAsClient(host, null, System.Security.Authentication.SslProtocols.Tls12, false);
                    string req = "GET " + u.PathAndQuery + " HTTP/1.1\r\nHost: " + host +
                        "\r\nUser-Agent: Mozilla/5.0\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n";
                    var head = Encoding.ASCII.GetBytes(req);
                    ssl.Write(head, 0, head.Length); ssl.Flush();
                    var ms = new MemoryStream();
                    var buf = new byte[16384];
                    int n;
                    while ((n = ssl.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    byte[] raw = ms.ToArray();
                    int end = ProxyEngine.IndexOf(raw, "\r\n\r\n");
                    if (end < 0) return false;
                    string status = Encoding.ASCII.GetString(raw, 0, Math.Min(end, 16));
                    if (!status.StartsWith("HTTP/1.1 200")) return false;
                    bool chunked = false;
                    foreach (var l in Encoding.ASCII.GetString(raw, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None))
                        if (l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && l.ToLowerInvariant().Contains("chunked")) chunked = true;
                    byte[] body = new byte[raw.Length - end - 4];
                    Array.Copy(raw, end + 4, body, 0, body.Length);
                    response = chunked ? ProxyEngine.DecodeChunked(body) : body;
                    return response != null && response.Length > 100;
                }
            }
            catch { return false; }
        }
    }

    internal class Logger
    {
        public event Action<string> Line;
        private static readonly object _fileLock = new object();
        private static StreamWriter _writer;
        private static readonly Queue<string> _fileQueue = new Queue<string>();
        private static readonly System.Threading.Timer _flushTimer = new System.Threading.Timer(_ => FlushFile(), null, 500, 500);
        public void Write(string msg) {
            var line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
            if (Settings.LocalLog)
            {
                lock (_fileLock) { _fileQueue.Enqueue(line); }
            }
            var h = Line; if (h != null) try { h(line); } catch { }
        }
        private static void FlushFile()
        {
            string[] lines = null;
            lock (_fileLock)
            {
                if (_fileQueue.Count == 0) return;
                lines = _fileQueue.ToArray();
                _fileQueue.Clear();
            }
            try
            {
                // one buffered writer instead of File.AppendAllText per line
                if (_writer == null)
                    _writer = new StreamWriter(new FileStream(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "run.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = false };
                foreach (var l in lines) _writer.WriteLine(l);
                _writer.Flush();
            }
            catch
            {
                try { if (_writer != null) _writer.Dispose(); } catch { }
                _writer = null;
            }
        }
        public static void CloseFile()
        {
            lock (_fileLock) { _fileQueue.Clear(); }
            try { if (_writer != null) { _writer.Flush(); _writer.Dispose(); } } catch { }
            _writer = null;
        }
    }

    internal static class ProxyEngine
    {
        internal const int MirrorHeaderTimeout = 2500;
        internal const int BodyTimeout = 5000;
        internal const int HandshakeTimeout = 1500;
        private static int _directFails;
        private static DateTime _directCoolUntil = DateTime.MinValue;
        // direct GitHub intermittently drops: after 2 consecutive failures cool off 15s, half-open with one probe
        internal static bool DirectAvailable
        {
            get
            {
                DateTime until = _directCoolUntil;
                if (until == DateTime.MinValue || DateTime.UtcNow >= until) return true;
                return false;
            }
        }
        internal static void ReportDirect(bool ok)
        {
            lock (_rng)
            {
                if (ok)
                {
                    _directFails = 0;
                    _directCoolUntil = DateTime.MinValue;
                }
                else
                {
                    _directFails++;
                    if (_directFails >= 2)
                        _directCoolUntil = DateTime.UtcNow.AddSeconds(Math.Min(30, 10 * (_directFails - 1)));
                }
            }
        }
        // tune gate at runtime via env GH_PROXY_GATE for load testing (no rebuild); default 32
        // load test 30x6 on gate 8/16/32/64: 16 and 32 are the best balance (8 had longest wall, 64 worst p99)
        // global cap on concurrent mirror races: each race fans out to up to 8 upstream connections,
        // so unbounded races (e.g. browser loading 500 assets at once) starve the mirrors and our sockets.
        // tunable at runtime with env GH_PROXY_GATE for load tests, no rebuild needed.
        internal static SemaphoreSlim MaxUpstreamRace = InitRaceGate();
        private static SemaphoreSlim InitRaceGate()
        {
            int g;
            int.TryParse(Environment.GetEnvironmentVariable("GH_PROXY_GATE") ?? "", out g);
            if (g <= 0 || g > 256) g = 32;
            return new SemaphoreSlim(g, g);
        }
        private static readonly Random _rng = new Random();

        private sealed class CachedAsset
        {
            public string Head;
            public byte[] Body;
        }
        private static readonly object _assetCacheLock = new object();
        private static readonly Dictionary<string, CachedAsset> _assetCache =
            new Dictionary<string, CachedAsset>(StringComparer.OrdinalIgnoreCase);
        private static readonly Queue<string> _assetCacheOrder = new Queue<string>();
        private static long _assetCacheBytes;
        private const long AssetCacheMaxBytes = 64L * 1024 * 1024;
        private const int AssetCacheMaxItemBytes = 262144;

        public static long AssetCacheBytes { get { lock (_assetCacheLock) return _assetCacheBytes; } }

        public static void ClearAssetCache()
        {
            lock (_assetCacheLock)
            {
                _assetCache.Clear();
                _assetCacheOrder.Clear();
                _assetCacheBytes = 0;
            }
        }

        private static void PutAssetCache(string key, CachedAsset entry)
        {
            long size = entry.Head.Length + entry.Body.Length;
            lock (_assetCacheLock)
            {
                if (_assetCache.ContainsKey(key)) return;
                _assetCache[key] = entry;
                _assetCacheOrder.Enqueue(key);
                _assetCacheBytes += size;
                while (_assetCacheBytes > AssetCacheMaxBytes && _assetCacheOrder.Count > 0)
                {
                    string oldest = _assetCacheOrder.Dequeue();
                    CachedAsset old;
                    if (_assetCache.TryGetValue(oldest, out old))
                    {
                        _assetCache.Remove(oldest);
                        _assetCacheBytes -= old.Head.Length + old.Body.Length;
                    }
                }
            }
        }

        private static void CacheRawAsset(string key, byte[] rawResp, string conn)
        {
            if (rawResp == null || rawResp.Length > AssetCacheMaxItemBytes + 65536) return;
            int idx = IndexOf(rawResp, "\r\n\r\n") + 4;
            if (idx < 4 || idx >= rawResp.Length) return;
            string head = Encoding.ASCII.GetString(rawResp, 0, idx - 4);
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || lines[0].IndexOf(" 200 ", StringComparison.Ordinal) < 0) return;
            int bodyLen = rawResp.Length - idx;
            if (bodyLen <= 0 || bodyLen >= AssetCacheMaxItemBytes) return;
            var sb = new StringBuilder();
            sb.Append(lines[0]).Append("\r\n");
            for (int i = 1; i < lines.Length; i++)
            {
                var l = lines[i];
                if (l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) ||
                    l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) ||
                    l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append(l).Append("\r\n");
            }
            sb.Append("Content-Length: ").Append(bodyLen).Append("\r\nConnection: ").Append(conn).Append("\r\n\r\n");
            byte[] body = new byte[bodyLen];
            Buffer.BlockCopy(rawResp, idx, body, 0, bodyLen);
            PutAssetCache(key, new CachedAsset { Head = sb.ToString(), Body = body });
        }

        private static bool IsCacheableAsset(string path)
        {
            return path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase) ||
                   path == "/favicons/favicon.svg" ||
                   path.StartsWith("/favicons/", StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildAssetHead(int status, string reason, HttpResponseMessage resp, byte[] body, string conn)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason ?? "OK").Append("\r\n");
            foreach (var h in resp.Headers)
            {
                if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                if (h.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var v in h.Value) sb.Append(h.Key).Append(": ").Append(v).Append("\r\n");
            }
            foreach (var h in resp.Content.Headers)
            {
                if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var v in h.Value) sb.Append(h.Key).Append(": ").Append(v).Append("\r\n");
            }
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\nConnection: ").Append(conn).Append("\r\n\r\n");
            return sb.ToString();
        }
        private static int _active;
        private static int _busy;
        private static long _total = 0;
        public static int ActiveConnections { get { return Volatile.Read(ref _busy); } }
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
            public override int ReadTimeout { get { return _inner.ReadTimeout; } set { _inner.ReadTimeout = value; } }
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
            public HttpResponseMessage Resp, FallbackResp, Fallback404Resp;
            public HttpClient Http, FallbackHttp;
            public string Mirror = "", FallbackMirror = "", Fallback404Mirror = "";
            public bool Direct;
            public readonly HashSet<string> Fallback404Mirrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly ConcurrentDictionary<string,HttpClient> _clients = new ConcurrentDictionary<string,HttpClient>();

        private sealed class PooledTls
        {
            public TcpClient Tcp;
            public SslStream Ssl;
            public DateTime LastUsed;
        }
        private static readonly ConcurrentDictionary<string, ConcurrentQueue<PooledTls>> _tlsPool =
            new ConcurrentDictionary<string, ConcurrentQueue<PooledTls>>(StringComparer.OrdinalIgnoreCase);

        public static void ClearTlsPool()
        {
            foreach (var kv in _tlsPool)
            {
                ConcurrentQueue<PooledTls> q;
                while (_tlsPool.TryGetValue(kv.Key, out q))
                {
                    PooledTls c;
                    if (q.TryDequeue(out c)) CloseTls(c);
                    else break;
                }
            }
        }

        private static void CloseTls(PooledTls c)
        {
            try { c.Ssl.Dispose(); } catch { }
            try { c.Tcp.Close(); } catch { }
        }

        private static PooledTls AcquireTls(string key, string ip, string mirrorHost, System.Threading.CancellationToken token)
        {
            ConcurrentQueue<PooledTls> q = _tlsPool.GetOrAdd(key, _ => new ConcurrentQueue<PooledTls>());
            PooledTls c;
            while (q.TryDequeue(out c))
            {
                if (c.Ssl.CanWrite && (DateTime.UtcNow - c.LastUsed).TotalSeconds < 300) return c;
                CloseTls(c);
            }
            var tcp = ConnectIp(ip, 443);
            if (tcp == null || token.IsCancellationRequested) { if (tcp != null) try { tcp.Close(); } catch { } return null; }
            tcp.ReceiveTimeout = BodyTimeout; tcp.SendTimeout = BodyTimeout;
            var ssl = new SslStream(tcp.GetStream(), false, (a, b, ch, e) => true);
            var auth = ssl.AuthenticateAsClientAsync(mirrorHost, null, SslProtocols.Tls12, false);
            if (Task.WhenAny(auth, Task.Delay(HandshakeTimeout, token)).GetAwaiter().GetResult() != auth)
            {
                CloseTls(new PooledTls { Tcp = tcp, Ssl = ssl });
                return null;
            }
            try { auth.GetAwaiter().GetResult(); }
            catch { CloseTls(new PooledTls { Tcp = tcp, Ssl = ssl }); return null; }
            return new PooledTls { Tcp = tcp, Ssl = ssl, LastUsed = DateTime.UtcNow };
        }

        private static void ReleaseTls(string key, PooledTls c)
        {
            c.LastUsed = DateTime.UtcNow;
            ConcurrentQueue<PooledTls> q = _tlsPool.GetOrAdd(key, _ => new ConcurrentQueue<PooledTls>());
            if (q.Count < 32) q.Enqueue(c);
            else CloseTls(c);
        }

        private static readonly ConcurrentDictionary<string, byte[]> _headMarker =
            new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
        internal static int IndexOf(byte[] data, string needle)
        {
            if (data == null || data.Length == 0) return -1;
            return IndexOf(data, data.Length, needle);
        }
        internal static int IndexOf(byte[] data, int length, string needle)
        {
            if (data == null || length <= 0) return -1;
            byte[] n = _headMarker.GetOrAdd(needle, Encoding.ASCII.GetBytes);
            for (int i = 0; i <= length - n.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < n.Length; j++) if (data[i + j] != n[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }

        private static int ReadWithTimeout(SslStream ssl, byte[] buf, int timeout, System.Threading.CancellationToken token)
        {
            if (token.IsCancellationRequested) return -1;
            var rd = ssl.ReadAsync(buf, 0, buf.Length, token);
            var wait = Task.WhenAny(rd, Task.Delay(timeout, token)).GetAwaiter().GetResult();
            if (wait != rd) return -1;
            try { return rd.GetAwaiter().GetResult(); } catch { return -1; }
        }

        // Fetch a mirror response over a chosen Cloudflare IP while keeping SNI/Host = mirrorHost.
        public static HttpResponseMessage FetchViaIpForProbe(string url, string mirrorHost, string ip, Dictionary<string,string> headers, string method = "GET", byte[] body = null)
        {
            try
            {
                using (var cts = new System.Threading.CancellationTokenSource(6000))
                    return FetchViaIp(url, mirrorHost, ip, method, headers, body, cts.Token);
            }
            catch { return null; }
        }

        private static HttpResponseMessage FetchViaIp(string url, string mirrorHost, string ip, string method,
            Dictionary<string,string> headers, byte[] body, System.Threading.CancellationToken token)
        {
            Uri u = new Uri(url);
            string path = u.PathAndQuery;
            string poolKey = ip + "|" + mirrorHost;
            PooledTls c = null;
            bool reusable = false;
            try
            {
                c = AcquireTls(poolKey, ip, mirrorHost, token);
                if (c == null) return null;
                var sb = new StringBuilder();
                sb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
                sb.Append("Host: ").Append(mirrorHost).Append("\r\n");
                foreach (var kv in headers)
                {
                    string k = kv.Key;
                    if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                    sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
                }
                if (body != null && body.Length > 0) sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                sb.Append("Connection: keep-alive\r\n\r\n");
                var head = Encoding.ASCII.GetBytes(sb.ToString());
                // reused pooled connection may carry an old timeout
                c.Ssl.ReadTimeout = MirrorHeaderTimeout;
                c.Ssl.WriteTimeout = MirrorHeaderTimeout;
                if (token.IsCancellationRequested) return null;
                c.Ssl.Write(head, 0, head.Length);
                if (body != null && body.Length > 0) c.Ssl.Write(body, 0, body.Length);
                c.Ssl.Flush();
                var raw = new MemoryStream();
                var buf = new byte[65536];
                int end = -1;
                bool serverClose = false;
                int headLen = 0;
                // response headers must arrive within MirrorHeaderTimeout
                while (end < 0)
                {
                    int n = ReadWithTimeout(c.Ssl, buf, MirrorHeaderTimeout, token);
                    if (n <= 0) return null;
                    raw.Write(buf, 0, n);
                    end = IndexOf(raw.GetBuffer(), (int)raw.Length, "\r\n\r\n");
                }
                byte[] rawBytes = raw.GetBuffer();
                int rawLen = (int)raw.Length;
                headLen = end;
                string headStr = Encoding.ASCII.GetString(rawBytes, 0, end);
                var lines = headStr.Split(new[] { "\r\n" }, StringSplitOptions.None);
                var status = lines[0].Split(new[] { ' ' }, 3);
                int code;
                if (status.Length < 2 || !int.TryParse(status[1], out code)) return null;
                bool chunked = false;
                int contentLength = -1;
                foreach (var l in lines)
                {
                    if (l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) && l.ToLowerInvariant().Contains("chunked")) chunked = true;
                    else if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    { int v; if (int.TryParse(l.Substring(15).Trim(), out v)) contentLength = v; }
                    else if (l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) && l.ToLowerInvariant().Contains("close")) serverClose = true;
                }
                int bodyStart = end + 4;
                byte[] bodyBytes;
                if (chunked)
                {
                    while (!TryDecodeChunked(rawBytes, rawLen, bodyStart, out bodyBytes))
                    {
                        int n = ReadWithTimeout(c.Ssl, buf, BodyTimeout, token);
                        if (n <= 0) return null;
                        raw.Write(buf, 0, n);
                        rawBytes = raw.GetBuffer();
                        rawLen = (int)raw.Length;
                    }
                }
                else if (contentLength >= 0)
                {
                    while (rawLen - bodyStart < contentLength)
                    {
                        int n = ReadWithTimeout(c.Ssl, buf, BodyTimeout, token);
                        if (n <= 0) return null;
                        raw.Write(buf, 0, n);
                        rawBytes = raw.GetBuffer();
                        rawLen = (int)raw.Length;
                    }
                    bodyBytes = new byte[contentLength];
                    Array.Copy(rawBytes, bodyStart, bodyBytes, 0, contentLength);
                }
                else
                {
                    while (true)
                    {
                        int n = ReadWithTimeout(c.Ssl, buf, BodyTimeout, token);
                        if (n <= 0) break;
                        raw.Write(buf, 0, n);
                    }
                    rawBytes = raw.GetBuffer();
                    rawLen = (int)raw.Length;
                    bodyBytes = new byte[Math.Max(0, rawLen - bodyStart)];
                    Array.Copy(rawBytes, bodyStart, bodyBytes, 0, bodyBytes.Length);
                }
                reusable = !serverClose && !token.IsCancellationRequested;
                var resp = new HttpResponseMessage((HttpStatusCode)code) { Content = new ByteArrayContent(bodyBytes) };
                for (int i = 1; i < lines.Length; i++)
                {
                    int cc = lines[i].IndexOf(':');
                    if (cc <= 0) continue;
                    string key = lines[i].Substring(0, cc).Trim();
                    string val = lines[i].Substring(cc + 1).Trim();
                    if (key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                    bool isContent = key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        if (isContent) resp.Content.Headers.TryAddWithoutValidation(key, val);
                        else resp.Headers.TryAddWithoutValidation(key, val);
                    }
                    catch { }
                }
                return resp;
            }
            catch { return null; }
            finally
            {
                if (c != null)
                {
                    if (reusable) ReleaseTls(poolKey, c);
                    else CloseTls(c);
                }
            }
        }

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

        // plain HTTP forward proxy (CONNECT-less): reuse one client per upstream host instead of a new HttpClient per request
        private static HttpClient GetPlainClient(string key, string host, bool useChain)
        {
            return _clients.GetOrAdd("plain|" + key, k =>
            {
                var handler = new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (m, cc, ch, e) => true };
                if (useChain)
                {
                    var wp = ChainWebProxy();
                    if (wp != null) { handler.UseProxy = true; handler.Proxy = wp; }
                }
                return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            });
        }

        private static HttpRequestMessage BuildRequest(string url, string hostHeader, string method, Dictionary<string,string> headers, byte[] body)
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
                    if (isContentHeader) { if (rq.Content != null) rq.Content.Headers.TryAddWithoutValidation(kv.Key, kv.Value); }
                    else rq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
                catch { }
            }
            try { rq.Headers.Host = hostHeader; } catch { }
            return rq;
        }

        // mirrors sometimes bounce a path back to the original GitHub URL; sending that to the
        // browser would re-enter this proxy with the same request and loop
        private static bool RedirectsToSameRequest(Uri loc, string candidateUrl)
        {
            string target = candidateUrl;
            int scheme = target.IndexOf("://", StringComparison.Ordinal);
            if (scheme > 0)
            {
                int slash = target.IndexOf('/', scheme + 3);
                if (slash > 0)
                {
                    string rest = target.Substring(slash);
                    if (rest.StartsWith("/https://", StringComparison.OrdinalIgnoreCase) ||
                        rest.StartsWith("/http://", StringComparison.OrdinalIgnoreCase))
                        target = rest.Substring(1);
                }
            }
            Uri targetUri;
            if (!Uri.TryCreate(target, UriKind.Absolute, out targetUri)) return false;
            Uri abs = loc.IsAbsoluteUri ? loc : new Uri(targetUri, loc);
            return abs.Host.Equals(targetUri.Host, StringComparison.OrdinalIgnoreCase) &&
                abs.PathAndQuery.Equals(targetUri.PathAndQuery, StringComparison.OrdinalIgnoreCase);
        }
        private static FetchResult ConcurrentFetch(List<Tuple<string,string>> candidates, string method, string host, Dictionary<string,string> headers, byte[] body, bool htmlRank, CancellationToken cancel = default(CancellationToken), bool directCandidate = false)
        {
            var fr = new FetchResult();
            if (candidates.Count == 0) return fr;
            // cap total upstream racing connections across all requests this process serves
            try { MaxUpstreamRace.Wait(cancel); } catch { return fr; }
            var pending = new List<Task<Tuple<HttpResponseMessage,string>>>(candidates.Count);
            var links = new List<Tuple<Task<Tuple<HttpResponseMessage,string>>, CancellationTokenSource>>(candidates.Count);
            var usedIps = new System.Collections.Concurrent.ConcurrentDictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            Task directTask = null;
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                var c = candidates[ci];
                string url = c.Item1, hostHeader = c.Item2;
                bool directCandidateHere = directCandidate && hostHeader == host;
                if (directCandidateHere && !DirectAvailable) continue;
                var cts = new CancellationTokenSource();
                var token = cts.Token;
                int startDelay = (directCandidate && ci > 0) ? 200 : 0;
                using (cancel.Register(() => { try { cts.Cancel(); } catch { } }))
                {
                var task = Task.Run(() =>
                {
                    bool direct = hostHeader == host;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        // direct gets a head start; mirrors join 200ms later so one healthy direct wins fast
                        if (startDelay > 0 && token.WaitHandle.WaitOne(startDelay))
                            return Tuple.Create((HttpResponseMessage)null, hostHeader);
                        if (token.IsCancellationRequested) return Tuple.Create((HttpResponseMessage)null, hostHeader);
                        HttpResponseMessage rs;
                        string usedIp = "";
                        string bindIp = (!direct && CfIpProvider.IsCandidateHost(hostHeader)) ? CfIpProvider.PickIp(hostHeader) : null;
                        if (bindIp != null)
                        {
                            // try preferred CF IP, then one alternative if it fails, then fall back to normal DNS
                            rs = FetchViaIp(url, hostHeader, bindIp, method, headers, body, token);
                            if (token.IsCancellationRequested) return Tuple.Create((HttpResponseMessage)null, hostHeader);
                            if (rs != null) { usedIp = bindIp; CfIpProvider.Report(bindIp, sw.Elapsed.TotalMilliseconds, true); }
                            else CfIpProvider.Report(bindIp, MirrorHeaderTimeout, false);
                            if (rs == null)
                            {
                                string alt = CfIpProvider.NextIp(hostHeader, bindIp);
                                if (alt != null)
                                {
                                    rs = FetchViaIp(url, hostHeader, alt, method, headers, body, token);
                                    if (token.IsCancellationRequested) return Tuple.Create((HttpResponseMessage)null, hostHeader);
                                    if (rs != null) { usedIp = alt; CfIpProvider.Report(alt, sw.Elapsed.TotalMilliseconds, true); }
                                    else CfIpProvider.Report(alt, MirrorHeaderTimeout, false);
                                }
                            }
                            if (!string.IsNullOrEmpty(usedIp)) usedIps[hostHeader] = usedIp;
                            if (rs == null)
                            {
                                string key = new Uri(url).Authority + "|dns|" + CfIpProvider.Generation;
                                var hd = GetClient(key, hostHeader, host);
                                var rq = BuildRequest(url, hostHeader, method, headers, body);
                                var send = hd.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead, token);
                                if (Task.WhenAny(send, Task.Delay(MirrorHeaderTimeout, token)).GetAwaiter().GetResult() != send)
                                {
                                    if (token.IsCancellationRequested) { try { rq.Dispose(); } catch { } return Tuple.Create((HttpResponseMessage)null, hostHeader); }
                                    Mirrors.AddError(hostHeader);
                                    Mirrors.Record(hostHeader, MirrorHeaderTimeout, htmlRank);
                                    try { rq.Dispose(); } catch { }
                                    return Tuple.Create((HttpResponseMessage)null, hostHeader);
                                }
                                rs = send.GetAwaiter().GetResult();
                            }
                        }
                        else
                        {
                            string key = direct ? (directCandidate ? hostHeader + "|direct" : hostHeader + "|" + (ChainEnabled() ? ChainLabel() : "")) : new Uri(url).Authority + "|" + CfIpProvider.Generation;
                            var h = directCandidate && direct
                                ? _clients.GetOrAdd(key, k =>
                                {
                                    var handler = new HttpClientHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (m, cc, ch, e) => true };
                                    return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
                                })
                                : GetClient(key, hostHeader, host);
                            var rq = BuildRequest(url, hostHeader, method, headers, body);
                            var send = h.SendAsync(rq, HttpCompletionOption.ResponseHeadersRead, token);
                            var first = Task.WhenAny(send, Task.Delay(MirrorHeaderTimeout, token)).GetAwaiter().GetResult();
                            if (first != send)
                            {
                                if (token.IsCancellationRequested) { try { rq.Dispose(); } catch { } return Tuple.Create((HttpResponseMessage)null, hostHeader); }
                                if (directCandidateHere) ReportDirect(false);
                                Mirrors.AddError(hostHeader);
                                Mirrors.Record(hostHeader, MirrorHeaderTimeout, htmlRank);
                                try { rq.Dispose(); } catch { }
                                return Tuple.Create((HttpResponseMessage)null, hostHeader);
                            }
                            rs = send.GetAwaiter().GetResult();
                        }
                        // cap stall on body while keeping streaming downloads alive (5s per read)
                        byte[] bodyBytes;
                        using (var src = rs.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                        using (var ms = new MemoryStream())
                        {
                            var buf = new byte[65536];
                            bool stalled = false;
                            while (true)
                            {
                                var rd = src.ReadAsync(buf, 0, buf.Length);
                                if (Task.WhenAny(rd, Task.Delay(BodyTimeout, token)).GetAwaiter().GetResult() != rd)
                                {
                                    stalled = true;
                                    break;
                                }
                                int got = rd.GetAwaiter().GetResult();
                                if (got <= 0) break;
                                ms.Write(buf, 0, got);
                            }
                            if (token.IsCancellationRequested)
                            {
                                try { rs.Dispose(); } catch { }
                                return Tuple.Create((HttpResponseMessage)null, hostHeader);
                            }
                            if (stalled)
                            {
                                if (directCandidateHere) ReportDirect(false);
                                Mirrors.AddError(hostHeader);
                                Mirrors.Record(hostHeader, BodyTimeout, htmlRank);
                                if (!string.IsNullOrEmpty(usedIp)) CfIpProvider.Report(usedIp, BodyTimeout, false);
                                try { rs.Dispose(); } catch { }
                                return Tuple.Create((HttpResponseMessage)null, hostHeader);
                            }
                            bodyBytes = ms.ToArray();
                        }
                        var buffered = new HttpResponseMessage(rs.StatusCode) { ReasonPhrase = rs.ReasonPhrase, Content = new ByteArrayContent(bodyBytes) };
                        foreach (var rh in rs.Headers) { try { buffered.Headers.TryAddWithoutValidation(rh.Key, rh.Value); } catch { } }
                        foreach (var ch in rs.Content.Headers) { try { buffered.Content.Headers.TryAddWithoutValidation(ch.Key, ch.Value); } catch { } }
                        try { rs.Dispose(); } catch { }
                        sw.Stop();
                        int code = (int)buffered.StatusCode;
                        // A useful 3xx must send the browser to real GitHub (or a real GitHub path):
                        // mirrors often answer HTML paths with their own homepage redirect like /#https://...
                        bool redirectOk = code < 300 || code == 304;
                        if (!redirectOk && buffered.Headers.Location != null)
                        {
                            var loc = buffered.Headers.Location;
                            if (!RedirectsToSameRequest(loc, url))
                            {
                                if (loc.IsAbsoluteUri)
                                    redirectOk = loc.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                                        loc.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase);
                                else
                                {
                                    string ls = loc.OriginalString ?? "";
                                    redirectOk = ls != "/" && !ls.StartsWith("/#", StringComparison.Ordinal) &&
                                        !ls.StartsWith("/?", StringComparison.Ordinal);
                                }
                            }
                        }
                        bool ok = code < 400 && redirectOk;
                        bool fromGithub = buffered.Headers.Contains("x-github-request-id");
                        // non-HTML mirrors often answer github.com page paths with their own GitHub Pages 404
                        bool trust404 = code != 404 || !htmlRank || hostHeader == host || Mirrors.HtmlHosts.Contains(hostHeader);
                        if (!ok)
                        {
                            Mirrors.AddError(hostHeader);
                            if (code == 404 && trust404) fr.Fallback404Mirrors.Add(hostHeader);
                            bool keep = false;
                            if (code == 404 && trust404)
                            {
                                keep = true;
                            }
                            // REST/JSON APIs: when mirrors return a 4xx, callers (gh CLI, web app) expect the real
                            // GitHub answer (403 rate-limited/401 auth) rather than "all mirrors failed" everywhere
                            bool apiErr = host == "api.github.com" && code >= 400 && code < 500;
                            if (((method != "GET" && method != "HEAD") || fromGithub || apiErr) && code >= 400)
                            {
                                if (code == 404 && trust404 && fr.Fallback404Resp == null) { fr.Fallback404Resp = buffered; fr.Fallback404Mirror = hostHeader; keep = false; }
                                else if (code != 404 && fr.FallbackResp == null) { fr.FallbackResp = buffered; fr.FallbackMirror = hostHeader; keep = false; }
                            }
                            if (keep) try { buffered.Dispose(); } catch { }
                            Mirrors.Record(hostHeader, fromGithub ? sw.Elapsed.TotalMilliseconds : MirrorHeaderTimeout, htmlRank);
                            return Tuple.Create((HttpResponseMessage)null, hostHeader);
                        }
                        if (directCandidateHere) ReportDirect(true);
                        Mirrors.Record(hostHeader, sw.Elapsed.TotalMilliseconds, htmlRank);
                        return Tuple.Create(buffered, hostHeader);
                    }
                    catch
                    {
                        if (!token.IsCancellationRequested)
                        {
                            if (directCandidateHere) ReportDirect(false);
                            Mirrors.AddError(hostHeader);
                            Mirrors.Record(hostHeader, MirrorHeaderTimeout, htmlRank);
                        }
                        return Tuple.Create((HttpResponseMessage)null, hostHeader);
                    }
                });
                pending.Add(task);
                links.Add(Tuple.Create(task, cts));
                if (directCandidateHere) directTask = task;
                }
            }
            bool fastFail = false;
            try
            {
            while (pending.Count > 0 && fr.Resp == null && !cancel.IsCancellationRequested)
            {
                var waiter = Task.WhenAny(pending.ToArray());
                if (cancel.CanBeCanceled)
                {
                    // poll for cancellation while waiting; never abandon a still-running candidate just because it is slow
                    while (!waiter.IsCompleted)
                    {
                        if (waiter.Wait(200)) break;
                        if (cancel.IsCancellationRequested) break;
                    }
                    if (!waiter.IsCompleted) break;
                }
                var next = waiter;
                if (fastFail)
                {
                    // auth/rate-limit: give remaining mirrors a short grace, then return the 4xx instead of waiting for all timeouts
                    if (Task.WhenAny(next, Task.Delay(300)).GetAwaiter().GetResult() != next) break;
                }
                var finished = next.GetAwaiter().GetResult();
                pending.Remove(finished);
                Tuple<HttpResponseMessage,string> r;
                try { r = ((Task<Tuple<HttpResponseMessage,string>>)finished).GetAwaiter().GetResult(); } catch { r = Tuple.Create((HttpResponseMessage)null, ""); }
                if (r.Item1 != null)
                {
                    fr.Resp = r.Item1;
                    if (r.Item2 == host && !ChainEnabled()) fr.Mirror = "direct";
                    else fr.Mirror = usedIps.ContainsKey(r.Item2) && !string.IsNullOrEmpty(usedIps[r.Item2]) ? r.Item2 + "@" + usedIps[r.Item2] : r.Item2;
                    fr.Direct = directCandidate && r.Item2 == host;
                    // cancel only the losing mirrors, never the winning response stream
                    foreach (var l in links) if (l.Item1 != finished) { try { l.Item2.Cancel(); } catch { } }
                    break;
                }
                if (fr.FallbackResp != null)
                {
                    int fc = (int)fr.FallbackResp.StatusCode;
                    // real GitHub 4xx on POST/PUT (e.g. 422 form validation, 401/429) must reach the
                    // caller instead of timing out the whole race into a 502
                    if (method != "GET" && method != "HEAD" &&
                        (fr.FallbackResp.Headers.Contains("x-github-request-id") || fc == 422 || fc == 401 || fc == 429))
                    {
                        fr.Resp = fr.FallbackResp;
                        fr.Mirror = fr.FallbackMirror + " [4xx]";
                        fr.Direct = directCandidate && fr.FallbackMirror == host;
                        foreach (var l in links) { try { l.Item2.Cancel(); } catch { } }
                        break;
                    }
                    if (fc == 401 || fc == 429 || (host == "api.github.com" && fc >= 400 && fc < 500)) fastFail = true;
                }
                if (host == "github.com" && fr.Fallback404Mirrors.Count >= 2 &&
                    (directTask == null || directTask.IsCompleted))
                {
                    // two trusted mirrors independently returned GitHub's 404 (never let mirrors cancel a pending direct 200)
                    fr.Resp = fr.Fallback404Resp;
                    fr.Mirror = fr.Fallback404Mirror + " [404x" + fr.Fallback404Mirrors.Count + "]";
                    foreach (var l in links) { try { l.Item2.Cancel(); } catch { } }
                    break;
                }
            }
            if (fastFail || cancel.IsCancellationRequested)
                foreach (var l in links) { try { l.Item2.Cancel(); } catch { } }
            return fr;
            }
            finally { try { MaxUpstreamRace.Release(); } catch { } }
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
            try { ServicePointManager.DefaultConnectionLimit = 1024; ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
            System.Threading.ThreadPool.SetMinThreads(400, 400);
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
                            ssl.ReadTimeout = 60000;
                            // close the tunnel cleanly on timeout/reset; never fall through to
                            // Tunnel(), which would write raw bytes into an established TLS stream
                            try { HandleHttpOverSsl(ssl, host, client); } catch { }
                            try { ssl.Close(); } catch { }
                        }
                        catch (Exception ex)
                        {
                            if (_log != null) _log.Write("TLS 握手失败 " + host + ": " + ex.Message);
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

        private static List<string> ToHosts(List<int> indices)
        {
            var hs = new List<string>();
            foreach (int i in indices)
            {
                if (Mirrors.List[i] == "jsdelivr") continue;
                Uri u;
                if (Uri.TryCreate(Mirrors.List[i], UriKind.Absolute, out u)) hs.Add(u.Host);
            }
            return hs;
        }

        private static int IndexOfHost(List<int> indices, string host)
        {
            for (int j = 0; j < indices.Count; j++)
            {
                if (Mirrors.List[indices[j]] == "jsdelivr") continue;
                Uri u;
                if (Uri.TryCreate(Mirrors.List[indices[j]], UriKind.Absolute, out u) &&
                    u.Host.Equals(host, StringComparison.OrdinalIgnoreCase)) return indices[j];
            }
            return -1;
        }

        private static void startCancelWatch(Socket sock, CancellationTokenSource cts)
        {
            if (sock == null) return;
            var t = new Thread(() =>
            {
                try
                {
                    // fast requests finish before this grace period, so a keep-alive socket's EOF
                    // from the previous request never produces a false [cancel]
                    if (cts.Token.WaitHandle.WaitOne(500)) return;
                    byte[] one = new byte[1];
                    while (!cts.IsCancellationRequested)
                    {
                        if (!sock.Poll(200000, SelectMode.SelectRead)) continue;
                        if (sock.Receive(one, 0, 1, SocketFlags.Peek) == 0)
                        {
                            try { cts.Cancel(); } catch { }
                            return;
                        }
                    }
                }
                catch { try { cts.Cancel(); } catch { } }
            });
            t.IsBackground = true;
            t.Start();
        }

        private static void HandleHttpOverSsl(SslStream ssl, string host, TcpClient client)
        {
            // reuse one CONNECT tunnel for multiple requests (HTTP/1.1 keep-alive)
            byte[] carry = null;
            while (true)
            {
            bool keepAlive = true;
            // read one request
            var ms = new MemoryStream();
            if (carry != null && carry.Length > 0) { ms.Write(carry, 0, carry.Length); carry = null; }
            byte[] tmp = new byte[4096];
            while (!Contains(ms.ToArray(), "\r\n\r\n"))
            {
                int n = ssl.Read(tmp, 0, tmp.Length);
                if (n <= 0) return;
                ms.Write(tmp, 0, n);
                if (ms.Length > 65536) return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Interlocked.Increment(ref _busy);
            CancellationTokenSource reqCancel = new CancellationTokenSource();
            startCancelWatch(client != null ? client.Client : null, reqCancel);
            CancellationToken ct = reqCancel.Token;
            try
            {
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
                if ((name.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) &&
                    val.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0) keepAlive = false;
            }
            if (parts[2].StartsWith("HTTP/1.0", StringComparison.OrdinalIgnoreCase) &&
                !string.Join(";", headers.Keys).ToLowerInvariant().Contains("keep-alive")) keepAlive = false;
            string conn = keepAlive ? "keep-alive" : "close";

            byte[] body = ReadBody(ssl, contentLen, leftover);
            int bodyLen = contentLen > 0 ? contentLen : 0;
            if (leftover.Length > bodyLen)
            {
                carry = new byte[leftover.Length - bodyLen];
                Array.Copy(leftover, bodyLen, carry, 0, carry.Length);
            }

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

            // GitHub telemetry/beacon requests are noisy and are blocked by most mirrors
            bool telemetry = (host == "collector.github.com" ||
                (host == "api.github.com" && path.StartsWith("/_private/browser/", StringComparison.OrdinalIgnoreCase)) ||
                (host == "github.com" && (path == "/github/collect" || path == "/_alive"))) && method == "POST";
            if (telemetry)
            {
                byte[] telemetryResp;
                bool ok = TryRawFetchEx(method, host, path, query, headers, body, null, true, out telemetryResp, 1000, ct, 500);
                if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                if (ok && telemetryResp != null)
                {
                    telemetryResp = SetConnection(telemetryResp, conn);
                    ssl.Write(telemetryResp, 0, telemetryResp.Length); ssl.Flush();
                }
                else
                {
                    var okResp = "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: 0\r\nConnection: " + conn + "\r\n\r\n";
                    ssl.Write(Encoding.ASCII.GetBytes(okResp), 0, okResp.Length); ssl.Flush();
                }
                if (!keepAlive) return;
                continue;
            }

            // immutable CDN assets and avatars/favicons: short-circuit reloads to avoid 500+ upstream races
            string cacheKey = host + path;
            bool cacheable = (method == "GET" || method == "HEAD") &&
                ((host == "github.githubassets.com" && IsCacheableAsset(path)) || host == "avatars.githubusercontent.com");
            // mirrors echo 304 for browser conditional reloads, which never fills the cache
            if (cacheable)
            {
                headers.Remove("If-None-Match");
                headers.Remove("If-Modified-Since");
            }
            if (cacheable)
            {
                CachedAsset cachedAsset;
                lock (_assetCacheLock) _assetCache.TryGetValue(cacheKey, out cachedAsset);
                if (cachedAsset != null)
                {
                    var hb = Encoding.ASCII.GetBytes(cachedAsset.Head);
                    ssl.Write(hb, 0, hb.Length);
                    if (method != "HEAD" && cachedAsset.Body.Length > 0) ssl.Write(cachedAsset.Body, 0, cachedAsset.Body.Length);
                    ssl.Flush();
                    if (_log != null) _log.Write("200 " + method.PadRight(4) + " " + cacheKey + "  " + sw.ElapsedMilliseconds + "ms  (via cache)");
                    if (!keepAlive) return;
                    continue;
                }
            }

            // full github.com HTML pages only go through mirrors known to serve them
            bool htmlPage = IsGithub(host) && host == "github.com" &&
                !path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith("/info/refs", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains("/releases/download/") &&
                !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWith("/raw/", StringComparison.OrdinalIgnoreCase) &&
                path.IndexOf(".git/", StringComparison.OrdinalIgnoreCase) < 0;
            // endpoints mirrors don't serve: direct first, chain proxy when direct fails (or returns a login redirect)
            bool authCopilot = host == "github.com" && path == "/github-copilot/chat" &&
                (headers.ContainsKey("Cookie") || headers.ContainsKey("Authorization"));
            bool chainOnly = host == "github.com" &&
                (path.EndsWith("/_sidebar", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWith("/assets-cdn/worker/", StringComparison.OrdinalIgnoreCase) ||
                 path == "/notifications/indicator" || path == "/github-copilot/chat");
            if (chainOnly)
            {
                bool authPath = path == "/notifications/indicator" || path == "/github-copilot/chat";
                byte[] rawResp = null;
                bool directOk = TryRawFetchEx(method, host, path, query, headers, body, null, true, out rawResp, 3000, ct) &&
                    (!authPath || IsMirrorUsableAuthResponse(rawResp, host));
                // /github-copilot/chat with login cookies: mirrors that pass Cookie through can serve it,
                // so race them before falling back to the chain proxy in the final fallback
                if (!directOk && !ct.IsCancellationRequested && ChainEnabled() && !authCopilot)
                {
                    rawResp = null;
                    directOk = TryRawFetchEx(method, host, path, query, headers, body, null, false, out rawResp, 3000, ct);
                }
                if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                if (directOk && rawResp != null)
                {
                    // TryRawFetchEx already logs this request; rewrite its Connection header for keep-alive
                    if (cacheable) CacheRawAsset(cacheKey, rawResp, conn);
                    rawResp = SetConnection(rawResp, conn);
                    ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                    if (!keepAlive) return;
                    continue;
                }
            }
            // large release downloads: stream from chain directly, writing each chunk as it arrives
            bool releaseDownload = (host == "github.com" && path.Contains("/releases/download/")) ||
                host == "release-assets.githubusercontent.com" || host == "objects.githubusercontent.com";
            if (releaseDownload && method == "GET")
            {
                // download tools send their own Range chunks: pass them straight through (chain/direct)
                // instead of re-splitting and probing the whole file per chunk
                string rangeHeader;
                if (headers.TryGetValue("Range", out rangeHeader) && !string.IsNullOrEmpty(rangeHeader))
                {
                    byte[] rangeResp;
                    if (TryRawFetchEx(method, host, path, query, headers, body, null, !ChainEnabled(), out rangeResp, 3000, ct))
                    {
                        rangeResp = SetConnection(rangeResp, conn);
                        ssl.Write(rangeResp, 0, rangeResp.Length); ssl.Flush();
                        if (!keepAlive) return;
                        continue;
                    }
                    if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                }
                if (StreamParallelDownload(ssl, host, path, query, headers, ct) ||
                    StreamLargeDownload(ssl, host, path, query, headers, conn, ct))
                {
                    if (ct.IsCancellationRequested)
                    {
                        if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms");
                        return;
                    }
                    return;
                }
                if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
            }

            // HTML pages go through mirrors known to serve them. api.github.com must never race unknown
            // mirrors: many reject or rewrite the request with 400/403, and returning that fallback tricks
            // callers into thinking GitHub denied them. Search/graphql uses the login-capable set, the
            // rest straight to the chain proxy (or GitHub) when configured.
            bool assetPage = host == "github.githubassets.com";
            // api.github.com: direct first, chain proxy when direct fails; never race public mirrors
            if (host == "api.github.com")
            {
                byte[] rawResp;
                bool apiOk = TryRawFetchEx(method, host, path, query, headers, body, null, true, out rawResp, 3000, ct);
                if (!apiOk && !ct.IsCancellationRequested && ChainEnabled())
                    apiOk = TryRawFetchEx(method, host, path, query, headers, body, null, false, out rawResp, 3000, ct);
                if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                if (apiOk && rawResp != null)
                {
                    rawResp = SetConnection(rawResp, conn);
                    ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                    if (!keepAlive) return;
                    continue;
                }
            }
            // capability-based mirror preference; keep unclassified mirrors as low-priority backup
            HashSet<string> capHosts = null;
            if (htmlPage) capHosts = Mirrors.HtmlHosts;
            else if (host == "raw.githubusercontent.com") capHosts = Mirrors.RawHosts;
            else if (host == "github.githubassets.com") capHosts = Mirrors.AssetHosts;
            else if (host == "github.com" && method == "POST" && (path.EndsWith("/git-upload-pack", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith("/git-receive-pack", StringComparison.OrdinalIgnoreCase))) capHosts = Mirrors.GitHosts;
            else if (host == "github.com" && (path.EndsWith("/info/refs", StringComparison.OrdinalIgnoreCase) ||
                     path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))) capHosts = Mirrors.GitHosts;
            var mirrorIndices = new List<int>();
            var fallbackIndices = new List<int>();
            for (int i = 0; i < Mirrors.List.Length; i++)
            {
                Uri mu;
                if (!Uri.TryCreate(Mirrors.List[i], UriKind.Absolute, out mu)) continue;
                if (Mirrors.IsInvalid(mu.Host)) continue;
                // capability-matched mirrors first; other live mirrors stay as fallback when no chain proxy is set
                if (capHosts != null && !capHosts.Contains(mu.Host)) fallbackIndices.Add(i);
                else mirrorIndices.Add(i);
            }
            var orderedHosts = Mirrors.Ordered(ToHosts(mirrorIndices), htmlPage);
            orderedHosts.AddRange(Mirrors.Ordered(ToHosts(fallbackIndices), htmlPage));
            var allIndices = new List<int>();
            allIndices.AddRange(mirrorIndices); allIndices.AddRange(fallbackIndices);
            var orderedIdx = new List<int>();
            foreach (var mh in orderedHosts)
            {
                int mi = IndexOfHost(allIndices, mh);
                if (mi >= 0 && !orderedIdx.Contains(mi)) orderedIdx.Add(mi);
            }
            var orderedCandidates = new List<Tuple<string,string>>();
            foreach (int mi in orderedIdx)
            {
                var rrw = Rewrite(host, path, query, mi);
                string uh = rrw.Item1;
                string url = "https://" + uh + rrw.Item2;
                if (!orderedCandidates.Exists(t => t.Item1 == url)) orderedCandidates.Add(Tuple.Create(url, uh));
            }
            // direct GitHub is a first-class racing candidate alongside the mirrors
            orderedCandidates.Insert(0, Tuple.Create("https://" + host + path + (string.IsNullOrEmpty(query) ? "" : "?" + query), host));
            // jsdelivr is an internal route for raw files, always last
            if (!htmlPage && host == "raw.githubusercontent.com" &&
                !orderedCandidates.Exists(t => t.Item1 == "https://cdn.jsdelivr.net/gh/" + path.TrimStart('/') + (string.IsNullOrEmpty(query) ? "" : "?" + query)))
            {
                var rrw = Rewrite(host, path, query, Array.IndexOf(Mirrors.List, "jsdelivr"));
                if (rrw.Item1 == "cdn.jsdelivr.net")
                {
                    string url = "https://" + rrw.Item1 + rrw.Item2;
                    if (!orderedCandidates.Exists(t => t.Item1 == url)) orderedCandidates.Add(Tuple.Create(url, rrw.Item1));
                }
            }
            // authenticated git requests (private repos / push) carry credentials: mirrors can cache or strip them,
            // so go direct first and only fall back to the chain proxy. Anonymous git joins the normal race.
            bool privateGit = host == "github.com" &&
                (headers.ContainsKey("Authorization") || headers.ContainsKey("Cookie")) &&
                (path.EndsWith("/git-upload-pack", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith("/git-receive-pack", StringComparison.OrdinalIgnoreCase) ||
                 path.EndsWith("/info/refs", StringComparison.OrdinalIgnoreCase));
            if (privateGit)
            {
                byte[] rawResp;
                if (TryRawFetchEx(method, host, path, query, headers, body, null, true, out rawResp, 3000, ct))
                {
                    rawResp = SetConnection(rawResp, conn);
                    ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                    if (!keepAlive) return;
                    continue;
                }
                if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                if (ChainEnabled() && TryRawFetchEx(method, host, path, query, headers, body, null, false, out rawResp, 3000, ct))
                {
                    rawResp = SetConnection(rawResp, conn);
                    ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                    if (!keepAlive) return;
                    continue;
                }
                if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                // no chain proxy: let the authenticated request race the mirrors before giving up
                if (!ChainEnabled()) { /* fall through to concurrent fetch */ }
                else throw new Exception("private git direct and chain failed: " + host + path);
            }
            try
            {
                // race direct and top mirrors concurrently: fastest healthy upstream wins.
                // Non-idempotent writes (login/2FA forms, push) must never fan out: GitHub consumes
                // one-time codes (TOTP) on first submit and rejects duplicates as "already used".
                bool singleUpstream = method != "GET" && method != "HEAD" &&
                    !(host == "github.com" && path.EndsWith("/git-upload-pack", StringComparison.OrdinalIgnoreCase));
                int firstBatch = singleUpstream ? 1 : Math.Min(8, orderedCandidates.Count);
                var fr = ConcurrentFetch(orderedCandidates.GetRange(0, firstBatch), method, host, headers, body, htmlPage, ct, true);
                HttpResponseMessage resp = fr.Resp;
                string chosenMirror = fr.Mirror;
                bool fromDirect = fr.Direct;
                if (resp == null && fr.FallbackResp != null)
                {
                    resp = fr.FallbackResp; chosenMirror = fr.FallbackMirror + " [4xx]";
                }
                else if (resp == null && host == "github.com" && fr.Fallback404Resp != null && fr.Fallback404Mirrors.Count >= 2)
                {
                    // mirrors cache stale 404s for avatars/assets; only github.com pages can confirm a real 404
                    resp = fr.Fallback404Resp; chosenMirror = fr.Fallback404Mirror + " [404x" + fr.Fallback404Mirrors.Count + "]";
                }
                if (resp == null && orderedCandidates.Count > firstBatch)
                {
                    if (singleUpstream)
                    {
                        // sequential single-mirror attempts: never send the same write to two upstreams at once
                        for (int ci = firstBatch, tried = 0; ci < orderedCandidates.Count && tried < 4 && resp == null && !ct.IsCancellationRequested; ci++, tried++)
                        {
                            var one = new List<Tuple<string,string>> { orderedCandidates[ci] };
                            var fs = ConcurrentFetch(one, method, host, headers, body, htmlPage, ct, false);
                            if (fs.Resp != null)
                            {
                                if ((int)fs.Resp.StatusCode >= 400 && !fs.Resp.Headers.Contains("x-github-request-id"))
                                { try { fs.Resp.Dispose(); } catch { } }
                                else { resp = fs.Resp; chosenMirror = fs.Mirror; fromDirect = false; }
                            }
                            if (resp == null && fs.FallbackResp != null && !ReferenceEquals(fs.FallbackResp, fs.Resp))
                            {
                                if (fs.FallbackResp.Headers.Contains("x-github-request-id"))
                                { resp = fs.FallbackResp; chosenMirror = fs.FallbackMirror + " [4xx]"; }
                                else { try { fs.FallbackResp.Dispose(); } catch { } }
                            }
                            if (resp == null && fs.Fallback404Resp != null) { try { fs.Fallback404Resp.Dispose(); } catch { } }
                        }
                    }
                    else
                    {
                        // first batch failed: try the remaining mirrors before giving up
                        var fr2 = ConcurrentFetch(orderedCandidates.GetRange(firstBatch, Math.Min(8, orderedCandidates.Count - firstBatch)),
                            method, host, headers, body, htmlPage, ct, true);
                        if (fr2.Resp != null) { resp = fr2.Resp; chosenMirror = fr2.Mirror; fromDirect = fr2.Direct; }
                        else if (fr2.FallbackResp != null) { resp = fr2.FallbackResp; chosenMirror = fr2.FallbackMirror + " [4xx]"; }
                        else if (host == "github.com" && (fr.Fallback404Mirrors.Count + fr2.Fallback404Mirrors.Count) >= 2 &&
                                 (fr.Fallback404Resp != null || fr2.Fallback404Resp != null))
                        {
                            resp = fr.Fallback404Resp ?? fr2.Fallback404Resp;
                            chosenMirror = (fr.Fallback404Resp != null ? fr.Fallback404Mirror : fr2.Fallback404Mirror) +
                                " [404x" + (fr.Fallback404Mirrors.Count + fr2.Fallback404Mirrors.Count) + "]";
                        }
                    }
                }
                if (resp == null)
                {
                    if (ct.IsCancellationRequested)
                    {
                        if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms");
                        return;
                    }
                    if (singleUpstream)
                    {
                        // write already tried once per upstream; chain proxy is the only remaining fallback
                        byte[] writeResp;
                        if (ChainEnabled() && TryRawFetchEx(method, host, path, query, headers, body, null, false, out writeResp, 3000, ct))
                        {
                            writeResp = SetConnection(writeResp, conn);
                            ssl.Write(writeResp, 0, writeResp.Length); ssl.Flush();
                            if (!keepAlive) return;
                            continue;
                        }
                        if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                        throw new Exception("all mirrors failed: " + host + path);
                    }
                    // last resort: direct retry, chain proxy, then best-known mirrors within a ~10s budget
                    byte[] rawResp;
                    bool fallbackDone = false;
                    // a transient direct failure should not block the final rescue attempt
                    ReportDirect(true);
                    for (int attempt = 0; attempt < 2 && !fallbackDone; attempt++)
                    {
                        if (TryRawFetchEx(method, host, path, query, headers, body, null, true, out rawResp, 3000, ct))
                        {
                            if (cacheable) CacheRawAsset(cacheKey, rawResp, conn);
                            rawResp = SetConnection(rawResp, conn);
                            ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                            fallbackDone = true;
                            if (!keepAlive) return;
                            continue;
                        }
                        if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                    }
                    if (!fallbackDone && ChainEnabled() &&
                        TryRawFetchEx(method, host, path, query, headers, body, null, false, out rawResp, 3000, ct))
                    {
                        if (cacheable) CacheRawAsset(cacheKey, rawResp, conn);
                        rawResp = SetConnection(rawResp, conn);
                        ssl.Write(rawResp, 0, rawResp.Length); ssl.Flush();
                        fallbackDone = true;
                        if (!keepAlive) return;
                        continue;
                    }
                    if (!fallbackDone && sw.ElapsedMilliseconds < 9000 && !ct.IsCancellationRequested)
                    {
                        var allIdx = new List<int>();
                        for (int i = 0; i < Mirrors.List.Length; i++)
                        {
                            Uri mu;
                            if (Uri.TryCreate(Mirrors.List[i], UriKind.Absolute, out mu) && !Mirrors.IsInvalid(mu.Host)) allIdx.Add(i);
                        }
                        var ranked = Mirrors.Ordered(ToHosts(allIdx), htmlPage);
                        var best = new List<Tuple<string,string>>();
                        for (int k = 0; k < Math.Min(3, ranked.Count); k++)
                        {
                            int mi = IndexOfHost(allIdx, ranked[k]);
                            if (mi < 0) continue;
                            var rw = Rewrite(host, path, query, mi);
                            string u = "https://" + rw.Item1 + rw.Item2;
                            if (!best.Exists(t => t.Item1 == u)) best.Add(Tuple.Create(u, rw.Item1));
                        }
                        if (best.Count > 0)
                        {
                            var fr3 = ConcurrentFetch(best, method, host, headers, body, htmlPage, ct, false);
                            if (fr3.Resp != null)
                            {
                                resp = fr3.Resp; chosenMirror = fr3.Mirror; fromDirect = false; fallbackDone = true;
                            }
                        }
                    }
                    if (!fallbackDone && method == "GET" && !ct.IsCancellationRequested && orderedCandidates.Count > 0)
                    {
                        // idempotent GET: 300ms later retry one more racing round in case of a transient blip
                        if (!ct.WaitHandle.WaitOne(300))
                        {
                            var fr4 = ConcurrentFetch(orderedCandidates.GetRange(0, Math.Min(8, orderedCandidates.Count)), method, host, headers, body, htmlPage, ct, true);
                            if (fr4.Resp != null)
                            {
                                resp = fr4.Resp; chosenMirror = fr4.Mirror; fromDirect = fr4.Direct; fallbackDone = true;
                            }
                        }
                    }
                    if (!fallbackDone && cacheable)
                    {
                        // stale-if-error for immutable cached assets: serve the last good copy instead of a 502
                        CachedAsset stale;
                        lock (_assetCacheLock) _assetCache.TryGetValue(cacheKey, out stale);
                        if (stale != null)
                        {
                            var hb = Encoding.ASCII.GetBytes(stale.Head.Replace("\r\n\r\n", "\r\nX-Stale: 1\r\n\r\n"));
                            ssl.Write(hb, 0, hb.Length);
                            if (method != "HEAD" && stale.Body.Length > 0) ssl.Write(stale.Body, 0, stale.Body.Length);
                            ssl.Flush();
                            if (_log != null) _log.Write("200 " + method.PadRight(4) + " " + cacheKey + "  " + sw.ElapsedMilliseconds + "ms  (via stale cache)");
                            if (!keepAlive) return;
                            continue;
                        }
                    }
                    if (!fallbackDone)
                    {
                        if (ct.IsCancellationRequested) { if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms"); return; }
                        throw new Exception("all mirrors failed: " + host + path);
                    }
                    if (resp == null) continue;
                }
                FixRedirectLocation(resp);
                bool canCache = cacheable && (int)resp.StatusCode == 200 && resp.Content is ByteArrayContent;
                byte[] assetBody = null;
                if (canCache)
                {
                    try { assetBody = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult(); } catch { }
                    if (assetBody != null && assetBody.Length > 0 && assetBody.Length < AssetCacheMaxItemBytes)
                    {
                        var cachedHead = BuildAssetHead(200, resp.ReasonPhrase, resp, assetBody, "close");
                        PutAssetCache(cacheKey, new CachedAsset { Head = cachedHead, Body = assetBody });
                    }
                    else assetBody = null;
                }
                string viaLabel = fromDirect || (chosenMirror == host && !ChainEnabled()) ? "direct"
                    : (!fromDirect && chosenMirror == host && ChainEnabled() ? host + " + chain " + ChainLabel() : chosenMirror);
                if (_log != null) _log.Write((int)resp.StatusCode + " " + method.PadRight(4) + " " + host + path + "  " + sw.ElapsedMilliseconds + "ms  (via " + viaLabel + ")");
                if (canCache && assetBody != null)
                {
                    var hb = Encoding.ASCII.GetBytes(BuildAssetHead(200, resp.ReasonPhrase, resp, assetBody, conn));
                    ssl.Write(hb, 0, hb.Length); ssl.Write(assetBody, 0, assetBody.Length); ssl.Flush();
                    resp.Dispose();
                    if (!keepAlive) return;
                    continue;
                }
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
                    hdr.Append("Content-Length: ").Append(contentLength).Append("\r\nConnection: ").Append(conn).Append("\r\n\r\n");
                    var hb = Encoding.ASCII.GetBytes(hdr.ToString());
                    ssl.Write(hb, 0, hb.Length); ssl.Flush();
                    using (resp)
                    using (var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    {
                        var buf = new byte[65536]; int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0) ssl.Write(buf, 0, n);
                        ssl.Flush();
                    }
                    if (!keepAlive) return;
                    continue;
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
                    hdr.Append("Transfer-Encoding: chunked\r\nConnection: ").Append(conn).Append("\r\n\r\n");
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
                    if (!keepAlive) return;
                    continue;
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
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) sbFinal.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    foreach (var h in resp.Content.Headers)
                    {
                        if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var v in h.Value) sbFinal.Append(h.Key).Append(": ").Append(v).Append("\r\n");
                    }
                    sbFinal.Append("Content-Length: ").Append(respBody.Length).Append("\r\n");
                    sbFinal.Append("Connection: ").Append(conn).Append("\r\n\r\n");
                    var outHead = Encoding.ASCII.GetBytes(sbFinal.ToString());
                    ssl.Write(outHead, 0, outHead.Length); ssl.Flush();
                    if (respBody.Length > 0) { ssl.Write(respBody, 0, respBody.Length); ssl.Flush(); }
                }
                if (!keepAlive) return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    // browser went away: do not write 502 or blame mirrors
                    if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms");
                    return;
                }
                if (ex is System.IO.IOException || ex is System.Net.Sockets.SocketException ||
                    ex is ObjectDisposedException) return;
                try
                {
                    var msg = "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    ssl.Write(Encoding.ASCII.GetBytes(msg), 0, msg.Length); ssl.Flush();
                }
                catch { }
                if (_log != null) _log.Write("请求失败: " + ex.GetType().Name + " " + ex.Message);
                return;
            }
            }
            finally { Interlocked.Decrement(ref _busy); try { reqCancel.Cancel(); } catch { } try { reqCancel.Dispose(); } catch { } }
            }
        }

        // authenticated endpoints: mirrors can't see the login session, so a 2xx from a mirror is genuine content,
        // while login redirects / 404 / 400 from the chain mean we should let mirrors try too.
        private static bool IsMirrorUsableAuthResponse(byte[] rawResp, string host)
        {
            int end = IndexOf(rawResp, "\r\n\r\n");
            if (end < 0) return false;
            string head = Encoding.ASCII.GetString(rawResp, 0, end);
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string statusLine = lines[0];
            int sp = statusLine.IndexOf(' ');
            int code = 0;
            if (sp > 0) int.TryParse(statusLine.Substring(sp + 1, Math.Min(3, statusLine.Length - sp - 1)), out code);
            if (code < 200 || code >= 600) return false;
            // GitHub's own answer (including 304/302 login/404) is final: retrying the chain with the
            // same single-use X-Fetch-Nonce only replays it and adds latency
            foreach (var l in lines)
                if (l.StartsWith("x-github-request-id:", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static byte[] SetConnection(byte[] rawResp, string conn)
        {
            int end = IndexOf(rawResp, "\r\n\r\n");
            if (end < 0) return rawResp;
            string head = Encoding.ASCII.GetString(rawResp, 0, end);
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var sb = new StringBuilder();
            sb.Append(lines[0]).Append("\r\n");
            bool done = false;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].StartsWith("Location:", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append("Location: ").Append(NormalizeMirrorLocation(lines[i].Substring(9).Trim())).Append("\r\n");
                    continue;
                }
                if (lines[i].StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) ||
                    lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!done) { sb.Append("Connection: ").Append(conn).Append("\r\n"); done = true; }
                    continue;
                }
                sb.Append(lines[i]).Append("\r\n");
            }
            if (!done) sb.Append("Connection: ").Append(conn).Append("\r\n");
            sb.Append("\r\n");
            byte[] hb = Encoding.ASCII.GetBytes(sb.ToString());
            int bodyLen = rawResp.Length - end - 4;
            byte[] result = new byte[hb.Length + bodyLen];
            Buffer.BlockCopy(hb, 0, result, 0, hb.Length);
            Buffer.BlockCopy(rawResp, end + 4, result, hb.Length, bodyLen);
            return result;
        }

        private sealed class RangeSource
        {
            public string ConnectHost, ReqPath, Label;
            public bool ViaChain;
        }

        private static List<RangeSource> BuildRangeSources(string host, string path, string query)
        {
            var list = new List<RangeSource>();
            if (host == "github.com")
            {
                var allIdx = new List<int>();
                for (int i = 0; i < Mirrors.List.Length; i++) allIdx.Add(i);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var mh in Mirrors.Ordered(ToHosts(allIdx), false))
                {
                    int mi = IndexOfHost(allIdx, mh);
                    var rrw = Rewrite(host, path, query, mi);
                    if (rrw.Item1 != host && seen.Add(rrw.Item1))
                        list.Add(new RangeSource { ConnectHost = rrw.Item1, ReqPath = rrw.Item2, Label = rrw.Item1 });
                }
            }
            string directPath = path + (string.IsNullOrEmpty(query) ? "" : "?" + query);
            list.Insert(0, new RangeSource { ConnectHost = host, ReqPath = directPath, Label = "direct" });
            if (ChainEnabled())
                list.Add(new RangeSource { ConnectHost = host, ReqPath = directPath,
                    ViaChain = true, Label = host + " + chain " + ChainLabel() });
            return list;
        }

        // Probe 2MB Range on candidate mirrors; mirrors that only send headers then stall are excluded.
        private static Tuple<RangeSource, byte[], int, int> ProbeFastSource(RangeSource src, string host,
            Dictionary<string, string> headers, ManualResetEvent stop)
        {
            try
            {
                using (var tcp = ConnectTcp(src.ConnectHost, 443, src.ViaChain))
                {
                    if (tcp == null || stop.WaitOne(0)) return null;
                    tcp.ReceiveTimeout = 5000; tcp.SendTimeout = 5000;
                    var ssl = new SslStream(tcp.GetStream(), false, (a, b, ch, e) => true);
                    var auth = ssl.AuthenticateAsClientAsync(src.ConnectHost, null, SslProtocols.Tls12, false);
                    if (Task.WhenAny(auth, Task.Delay(3000)).GetAwaiter().GetResult() != auth) return null;
                    try { auth.GetAwaiter().GetResult(); } catch { return null; }
                    var sb = new StringBuilder();
                    sb.Append("GET ").Append(src.ReqPath).Append(" HTTP/1.1\r\n");
                    sb.Append("Host: ").Append(src.ConnectHost).Append("\r\n");
                    sb.Append("Range: bytes=0-2097151\r\nAccept-Encoding: identity\r\n");
                    foreach (var kv in headers)
                    {
                        string k = kv.Key;
                        if (k.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
                    }
                    sb.Append("Connection: close\r\n\r\n");
                    var req = Encoding.UTF8.GetBytes(sb.ToString());
                    ssl.Write(req, 0, req.Length); ssl.Flush();
                    var headMs = new MemoryStream();
                    var tmp = new byte[4096];
                    int end = -1;
                    while (headMs.Length < 65536)
                    {
                        int n;
                        try { n = ssl.Read(tmp, 0, tmp.Length); } catch { return null; }
                        if (n <= 0) return null;
                        headMs.Write(tmp, 0, n);
                        end = IndexOf(headMs.ToArray(), "\r\n\r\n");
                        if (end >= 0) break;
                    }
                    if (end < 0) return null;
                    byte[] all = headMs.ToArray();
                    string head = Encoding.ASCII.GetString(all, 0, end);
                    if (head.IndexOf(" 206", StringComparison.Ordinal) < 0) return null;
                    int cr = head.IndexOf("Content-Range:", StringComparison.OrdinalIgnoreCase);
                    if (cr < 0) return null;
                    int slash = head.IndexOf('/', cr);
                    long total = -1;
                    if (slash >= 0)
                    {
                        int eol = head.IndexOf("\r\n", slash);
                        if (eol < 0) eol = head.Length;
                        long.TryParse(head.Substring(slash + 1, eol - slash - 1).Trim(), out total);
                    }
                    int bodyStart = end + 4;
                    var body = new MemoryStream();
                    if (bodyStart < all.Length) body.Write(all, bodyStart, all.Length - bodyStart);
                    var buf = new byte[65536];
                    while (body.Length < 2097152)
                    {
                        if (stop != null && stop.WaitOne(0)) return null;
                        int n;
                        try { n = ssl.Read(buf, 0, (int)Math.Min(buf.Length, 2097152 - body.Length)); } catch { return null; }
                        if (n <= 0) break;
                        body.Write(buf, 0, n);
                    }
                    if (body.Length < 2097152) return null;
                    return Tuple.Create(src, body.ToArray(), (int)total, 2097152);
                }
            }
            catch { return null; }
        }

        // Ordered parallel chunks onto one browser response, with fast-source probing and single-stream fallback.
        private static bool StreamParallelDownload(SslStream clientSsl, string host, string path, string query,
            Dictionary<string, string> headers, CancellationToken cancel = default(CancellationToken))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var allSources = BuildRangeSources(host, path, query);
            if (allSources.Count == 0) return false;

            using (var stop = new ManualResetEvent(false))
            {
                var probes = new List<Task<Tuple<RangeSource, byte[], int, int>>>();
                foreach (var src in allSources)
                    probes.Add(Task.Run(() => ProbeFastSource(src, host, headers, stop)));
                var fast = new List<Tuple<RangeSource, byte[], int, int>>();
                var done = 0; long total = -1;
                while (done < probes.Count)
                {
                    if (cancel.IsCancellationRequested) { stop.Set(); return false; }
                    var first = Task.WhenAny(probes.ToArray());
                    if (Task.WhenAny(first, Task.Delay(5000)).GetAwaiter().GetResult() != first) break;
                    var t = first.GetAwaiter().GetResult();
                    probes.Remove(t); done++;
                    if (t.Result != null)
                    {
                        if (total < 0) total = t.Result.Item3;
                        if (total == t.Result.Item3 && fast.Count < 6) fast.Add(t.Result);
                        else if (total != t.Result.Item3) { stop.Set(); return false; }
                    }
                }
                stop.Set();
                if (cancel.IsCancellationRequested) return false;
                long probeMs = sw.ElapsedMilliseconds;
                if (_log != null) _log.Write("RANGEPROBE " + host + path + "  fast=" + fast.Count + "/" + allSources.Count + " total=" + total + "  " + sw.ElapsedMilliseconds + "ms");
                if (fast.Count < 2 || total < 8L * 1024 * 1024) return false;
                stop.Reset();
                fast.Sort((a, b) => a.Item4.CompareTo(b.Item4));
                var pool = fast.Select(f => f.Item1).ToList();
                // keep Content-Disposition from the first fast source; release content type is always octet-stream
                string cd = null;
                try
                {
                    if (cancel.IsCancellationRequested) return false;
                    using (var tcp = ConnectTcp(pool[0].ConnectHost, 443, pool[0].ViaChain, cancel))
                    {
                        if (tcp != null)
                        {
                            tcp.ReceiveTimeout = 5000; tcp.SendTimeout = 5000;
                            var ssl = new SslStream(tcp.GetStream(), false, (a, b, ch, e) => true);
                            var auth = ssl.AuthenticateAsClientAsync(pool[0].ConnectHost, null, SslProtocols.Tls12, false);
                            if (Task.WhenAny(auth, Task.Delay(2000)).GetAwaiter().GetResult() == auth)
                            {
                                try { auth.GetAwaiter().GetResult(); } catch { }
                                var hsb = new StringBuilder();
                                hsb.Append("HEAD ").Append(pool[0].ReqPath).Append(" HTTP/1.1\r\nHost: ").Append(pool[0].ConnectHost).Append("\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n");
                                var hreq = Encoding.UTF8.GetBytes(hsb.ToString());
                                ssl.Write(hreq, 0, hreq.Length); ssl.Flush();
                                var hm = new MemoryStream(); var htmp = new byte[4096]; int hend = -1;
                                while (hm.Length < 32768)
                                {
                                    int n; try { n = ssl.Read(htmp, 0, htmp.Length); } catch { break; }
                                    if (n <= 0) break;
                                    hm.Write(htmp, 0, n);
                                    hend = IndexOf(hm.GetBuffer(), (int)hm.Length, "\r\n\r\n");
                                    if (hend >= 0) break;
                                }
                                if (hend >= 0)
                                {
                                    foreach (var l in Encoding.ASCII.GetString(hm.GetBuffer(), 0, hend).Split(new[] { "\r\n" }, StringSplitOptions.None))
                                        if (l.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase)) cd = l.Substring(20).Trim();
                                }
                            }
                            try { ssl.Dispose(); } catch { }
                        }
                    }
                }
                catch { }

                int chunkSize = 4 * 1024 * 1024;
                int count = (int)((total + chunkSize - 1) / chunkSize);
                var parts = new byte[count][];
                var ready = new bool[count];
                var gate = new object();
                bool failed = false;
                const int window = 6;
                var headSb = new StringBuilder();
                headSb.Append("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n");
                if (!string.IsNullOrEmpty(cd)) headSb.Append("Content-Disposition: ").Append(cd).Append("\r\n");
                headSb.Append("Accept-Ranges: bytes\r\nContent-Length: ").Append(total).Append("\r\nConnection: close\r\n\r\n");
                var hb = Encoding.ASCII.GetBytes(headSb.ToString());
                clientSsl.Write(hb, 0, hb.Length); clientSsl.Flush();

                int launched = 0, written = 0;
                var tasks = new List<Task>();
                Action launch = () =>
                {
                    while (launched < count && launched - written < window)
                    {
                        int idx = launched++;
                        tasks.Add(Task.Run(() =>
                        {
                            long start = (long)idx * chunkSize;
                            int len = (int)Math.Min(chunkSize, total - start);
                            for (int retry = 0; retry < 3 && !stop.WaitOne(0); retry++)
                            {
                                var src = pool[(idx + retry) % pool.Count];
                                byte[] got;
                                if (FetchRange(src, host, start, len, headers, out got) && got.Length == len)
                                {
                                    lock (gate) { parts[idx] = got; ready[idx] = true; Monitor.PulseAll(gate); }
                                    return;
                                }
                            }
                            lock (gate) { failed = true; Monitor.PulseAll(gate); }
                            stop.Set();
                        }));
                    }
                };
                lock (gate)
                {
                    launch();
                    while (written < count)
                    {
                        if (!ready[written])
                        {
                            if (failed) break;
                            Monitor.Wait(gate, 3000);
                            continue;
                        }
                        byte[] part = parts[written];
                        parts[written] = null;
                        written++;
                        Monitor.PulseAll(gate);
                        Monitor.Exit(gate);
                        try { clientSsl.Write(part, 0, part.Length); clientSsl.Flush(); }
                        catch { failed = true; stop.Set(); }
                        Monitor.Enter(gate);
                        if (failed) break;
                        launch();
                    }
                }
                stop.Set();
                if (_log != null) _log.Write((failed ? "206" : "200") + " GET  " + host + path + "  " + sw.ElapsedMilliseconds + "ms  " +
                    ((long)written * chunkSize > total ? total : (long)written * chunkSize) + "B/" + total + "B (" + window + "x" + pool.Count +
                    " range probe=" + probeMs + "ms)  (via " + string.Join(",", pool.Select(p => p.Label)) + ")");
                return true;
            }
        }

        private static bool FetchRange(RangeSource src, string host, long start, int len,
            Dictionary<string, string> headers, out byte[] data, CancellationToken cancel = default(CancellationToken))
        {
            data = null;
            try
            {
                if (cancel.IsCancellationRequested) return false;
                using (var tcp = ConnectTcp(src.ConnectHost, 443, src.ViaChain, cancel))
                {
                    if (tcp == null) return false;
                    tcp.ReceiveTimeout = 15000; tcp.SendTimeout = 10000;
                    var ssl = new SslStream(tcp.GetStream(), false, (a, b, ch, e) => true);
                    var auth = ssl.AuthenticateAsClientAsync(src.ConnectHost, null, SslProtocols.Tls12, false);
                    if (Task.WhenAny(auth, Task.Delay(3000)).GetAwaiter().GetResult() != auth) return false;
                    try { auth.GetAwaiter().GetResult(); } catch { return false; }
                    var sb = new StringBuilder();
                    sb.Append("GET ").Append(src.ReqPath).Append(" HTTP/1.1\r\n");
                    sb.Append("Host: ").Append(src.ConnectHost).Append("\r\n");
                    sb.Append("Range: bytes=").Append(start).Append('-').Append(start + len - 1).Append("\r\n");
                    sb.Append("Accept-Encoding: identity\r\n");
                    foreach (var kv in headers)
                    {
                        string k = kv.Key;
                        if (k.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                            k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
                    }
                    sb.Append("Connection: close\r\n\r\n");
                    var req = Encoding.UTF8.GetBytes(sb.ToString());
                    ssl.Write(req, 0, req.Length); ssl.Flush();
                    var headMs = new MemoryStream();
                    var tmp = new byte[4096];
                    int end = -1;
                    while (headMs.Length < 65536)
                    {
                        int n;
                        try { n = ssl.Read(tmp, 0, tmp.Length); } catch { return false; }
                        if (n <= 0) return false;
                        headMs.Write(tmp, 0, n);
                        end = IndexOf(headMs.ToArray(), "\r\n\r\n");
                        if (end >= 0) break;
                    }
                    if (end < 0) return false;
                    byte[] all = headMs.ToArray();
                    string head = Encoding.ASCII.GetString(all, 0, end);
                    if (head.IndexOf(" 206", StringComparison.Ordinal) < 0) return false;
                    int bodyStart = end + 4;
                    var body = new MemoryStream();
                    if (bodyStart < all.Length) body.Write(all, bodyStart, all.Length - bodyStart);
                    var buf = new byte[65536];
                    while (body.Length < len)
                    {
                        int n;
                        try { n = ssl.Read(buf, 0, (int)Math.Min(buf.Length, len - body.Length)); } catch { return false; }
                        if (n <= 0) break;
                        body.Write(buf, 0, n);
                    }
                    if (body.Length != len) return false;
                    data = body.ToArray();
                    return true;
                }
            }
            catch { return false; }
        }

        // Stream a large download from chain/mirror to the browser chunk by chunk (no full-body buffering).
        private static bool StreamLargeDownload(SslStream clientSsl, string host, string path, string query,
            Dictionary<string, string> headers, string conn, CancellationToken cancel = default(CancellationToken))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string pq = path + (string.IsNullOrEmpty(query) ? "" : "?" + query);
            var attempts = new List<Tuple<string, string, bool, string>>();
            if (host != "github.com")
            {
                if (ChainEnabled()) attempts.Add(Tuple.Create(host, pq, true, host + " + chain " + ChainLabel()));
            }
            else
            {
                var allIdx = new List<int>();
                for (int i = 0; i < Mirrors.List.Length; i++) allIdx.Add(i);
                foreach (var mh in Mirrors.Ordered(ToHosts(allIdx), false))
                {
                    int mi = IndexOfHost(allIdx, mh);
                    var rrw = Rewrite(host, path, query, mi);
                    if (rrw.Item1 != host) attempts.Add(Tuple.Create(rrw.Item1, rrw.Item2, false, rrw.Item1));
                    if (attempts.Count >= 4) break;
                }
                if (ChainEnabled()) attempts.Add(Tuple.Create(host, pq, true, host + " + chain " + ChainLabel()));
            }
            foreach (var attempt in attempts)
            {
                if (cancel.IsCancellationRequested) return false;
                string connectHost = attempt.Item1, reqPath = attempt.Item2;
                bool viaChain = attempt.Item3;
                string label = attempt.Item4;
                try
                {
                using (var tcp = ConnectTcp(connectHost, 443, viaChain, cancel))
                {
                    if (tcp == null) continue;
                    tcp.ReceiveTimeout = 30000; tcp.SendTimeout = 10000;
                    var ssl = new SslStream(tcp.GetStream(), false, (a, b, ch, e) => true);
                    var auth = ssl.AuthenticateAsClientAsync(connectHost, null, SslProtocols.Tls12, false);
                    if (cancel.IsCancellationRequested) continue;
                    if (Task.WhenAny(auth, Task.Delay(3000)).GetAwaiter().GetResult() != auth) continue;
                    try { auth.GetAwaiter().GetResult(); } catch { continue; }
                    if (cancel.IsCancellationRequested) continue;
                    ssl.ReadTimeout = 4000;
                    var sb = new StringBuilder();
                    sb.Append("GET ").Append(reqPath).Append(" HTTP/1.1\r\n");
                    sb.Append("Host: ").Append(connectHost).Append("\r\n");
                    foreach (var kv in headers)
                    {
                        string k = kv.Key;
                        if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                        if (k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
                    }
                    sb.Append("Connection: close\r\n\r\n");
                    var req = Encoding.UTF8.GetBytes(sb.ToString());
                    ssl.Write(req, 0, req.Length); ssl.Flush();
                    var headMs = new MemoryStream();
                    var tmp = new byte[4096];
                    int end = -1;
                    while (headMs.Length < 65536)
                    {
                        int n;
                        try { n = ssl.Read(tmp, 0, tmp.Length); } catch { break; }
                        if (n <= 0) break;
                        headMs.Write(tmp, 0, n);
                        end = IndexOf(headMs.ToArray(), "\r\n\r\n");
                        if (end >= 0) break;
                    }
                    if (end < 0) continue;
                    byte[] all = headMs.ToArray();
                    var lines = Encoding.ASCII.GetString(all, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string statusLine = lines[0];
                    int sp = statusLine.IndexOf(' ');
                    int code = 0;
                    if (sp > 0) int.TryParse(statusLine.Substring(sp + 1, Math.Min(3, statusLine.Length - sp - 1)), out code);
                    if (code < 200 || code >= 400) continue;
                    bool chunked = false;
                    long contentLen = -1;
                    var hb = new StringBuilder();
                    hb.Append(statusLine).Append("\r\n");
                    for (int i = 1; i < lines.Length; i++)
                    {
                        var l = lines[i];
                        if (l.Length == 0) continue;
                        if (l.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
                            l.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) { chunked = true; continue; }
                        if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            long.TryParse(l.Substring(15).Trim(), out contentLen);
                            continue;
                        }
                        if (l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)) continue;
                        hb.Append(l).Append("\r\n");
                    }
                    hb.Append("Content-Type: application/octet-stream\r\n");
                    // 3xx redirect to release-assets: rewrite to absolute and let browser follow via proxy
                    if (code >= 300)
                    {
                        string loc = null;
                        foreach (var l in lines)
                            if (l.StartsWith("Location:", StringComparison.OrdinalIgnoreCase)) loc = l.Substring(9).Trim();
                        if (string.IsNullOrEmpty(loc)) continue;
                        loc = NormalizeMirrorLocation(loc);
                        if (loc.StartsWith("/", StringComparison.OrdinalIgnoreCase)) loc = "https://" + host + loc;
                        hb.Append("Location: ").Append(loc).Append("\r\n");
                        hb.Append("Content-Length: 0\r\nConnection: close\r\n\r\n");
                        var r = Encoding.ASCII.GetBytes(hb.ToString());
                        clientSsl.Write(r, 0, r.Length); clientSsl.Flush();
                        if (_log != null) _log.Write(code + " GET  " + host + path + "  " + sw.ElapsedMilliseconds + "ms  (via " + label + ")");
                        return true;
                    }
                    if (chunked || contentLen < 0) continue;
                    // verify the candidate actually delivers data before committing response headers to the browser
                    int bodyStart = end + 4;
                    int pre = Math.Max(0, all.Length - bodyStart);
                    var buf = new byte[65536];
                    long warmupTarget = Math.Min(262144, contentLen);
                    var preBuf = new MemoryStream();
                    if (bodyStart < all.Length) preBuf.Write(all, bodyStart, all.Length - bodyStart);
                    bool aborted = false;
                    while (preBuf.Length < warmupTarget)
                    {
                        if (cancel.IsCancellationRequested) { aborted = true; break; }
                        ssl.ReadTimeout = 500;
                        int n;
                        try { n = ssl.Read(buf, 0, (int)Math.Min(buf.Length, warmupTarget - preBuf.Length)); }
                        catch
                        {
                            if (cancel.IsCancellationRequested) { aborted = true; break; }
                            try { ssl.ReadTimeout = 15000; n = ssl.Read(buf, 0, (int)Math.Min(buf.Length, warmupTarget - preBuf.Length)); } catch { break; }
                        }
                        if (n <= 0) break;
                        preBuf.Write(buf, 0, n);
                    }
                    if (aborted) return false;
                    if (preBuf.Length < warmupTarget) continue;
                    byte[] preBytes = preBuf.ToArray();
                    hb.Append("Content-Length: ").Append(contentLen).Append("\r\nConnection: close\r\n\r\n");
                    var outHead = Encoding.ASCII.GetBytes(hb.ToString());
                    clientSsl.Write(outHead, 0, outHead.Length);
                    clientSsl.Write(preBytes, 0, preBytes.Length);
                    clientSsl.Flush();
                    long sent = preBytes.Length;
                    while (sent < contentLen)
                    {
                        if (cancel.IsCancellationRequested) { aborted = true; break; }
                        ssl.ReadTimeout = 400;
                        int n;
                        try { n = ssl.Read(buf, 0, (int)Math.Min(buf.Length, contentLen - sent)); }
                        catch
                        {
                            if (cancel.IsCancellationRequested) { aborted = true; break; }
                            try { ssl.ReadTimeout = 15000; n = ssl.Read(buf, 0, (int)Math.Min(buf.Length, contentLen - sent)); } catch { break; }
                        }
                        if (n <= 0) break;
                        clientSsl.Write(buf, 0, n); clientSsl.Flush();
                        sent += n;
                    }
                    // a slow mirror can stall mid-body; if nothing more arrives the connection is closed
                    // (headers already sent) rather than retrying another mirror, which was losing bytes before
                    if (aborted)
                    {
                        if (_log != null) _log.Write("[cancel] " + host + path + "  " + sw.ElapsedMilliseconds + "ms  " + sent + "/" + contentLen + "B  (via " + label + ")");
                    }
                    else if (sent < contentLen)
                    {
                        if (_log != null) _log.Write("200 GET  " + host + path + "  " + sw.ElapsedMilliseconds + "ms  " + sent + "/" + contentLen + "B (stalled)  (via " + label + ")");
                    }
                    else if (_log != null) _log.Write("200 GET  " + host + path + "  " + sw.ElapsedMilliseconds + "ms  " + sent + "/" + contentLen + "B  (via " + label + ")");
                    // headers are already sent: never write a second response onto this tunnel
                    return true;
                }
                }
                catch { }
            }
            return false;
        }

        private static bool TryRawFetch(string method, string host, string path, string query, Dictionary<string, string> headers, byte[] body, out byte[] response, int handshakeMs = 0)
        {
            return TryRawFetchEx(method, host, path, query, headers, body, null, false, out response, handshakeMs);
        }

        // If bindIp is set, connect to that IP while keeping SNI/Host = host (only for CF mirrors).
        private static bool TryRawFetchEx(string method, string host, string path, string query, Dictionary<string, string> headers, byte[] body, string bindIp, bool preferDirect, out byte[] response, int handshakeMs = 0, CancellationToken cancel = default(CancellationToken), int readTimeoutMs = 0)
        {
            response = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool isDirect = preferDirect && bindIp == null;
            try
            {
                if (cancel.IsCancellationRequested) return false;
                if (isDirect && !DirectAvailable) return false;
                using (var tcp = bindIp != null ? ConnectIp(bindIp, 443) : ConnectTcp(host, 443, !preferDirect && ChainEnabled(), cancel, handshakeMs > 0 ? handshakeMs : 0))
                {
                    if (tcp == null || cancel.IsCancellationRequested) { if (isDirect) ReportDirect(false); return false; }
                    tcp.ReceiveTimeout = readTimeoutMs > 0 ? readTimeoutMs : BodyTimeout; tcp.SendTimeout = BodyTimeout;
                    var ns = tcp.GetStream();
                    var ssl = new SslStream(ns, false, (a, b, ch, e) => true);
                    var auth = ssl.AuthenticateAsClientAsync(host, null, SslProtocols.Tls12, false);
                    int hs = handshakeMs > 0 ? handshakeMs : HandshakeTimeout;
                    var authDone = cancel.CanBeCanceled
                        ? Task.WhenAny(auth, Task.Delay(hs, cancel)).GetAwaiter().GetResult()
                        : Task.WhenAny(auth, Task.Delay(hs)).GetAwaiter().GetResult();
                    if (authDone != auth) { if (isDirect) ReportDirect(false); return false; }
                    try { auth.GetAwaiter().GetResult(); } catch { if (isDirect) ReportDirect(false); return false; }
                    if (cancel.IsCancellationRequested) return false;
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
                        if (k.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.Append(k).Append(": ").Append(kv.Value).Append("\r\n");
                    }
                    if (body != null && body.Length > 0) sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                    sb.Append("Connection: close\r\n\r\n");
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
                        int sp = st.IndexOf(' ');
                        if (sp >= 0) st = st.Substring(0, sp);
                        _log.Write(st + " " + method.PadRight(4) + " " + host + path + "  " + sw.ElapsedMilliseconds + "ms  (via " +
                            (bindIp != null ? host + "@" + bindIp : (!preferDirect && ChainEnabled() ? host + " + chain " + ChainLabel() : "direct")) + ")");
                    }
                    if (isDirect) ReportDirect(true);
                    return true;
                }
            }
            catch { if (isDirect) ReportDirect(false); return false; }
        }

        private static bool TryDecodeChunked(byte[] all, int bodyStart, out byte[] decoded)
        {
            return TryDecodeChunked(all, all.Length, bodyStart, out decoded);
        }

        private static bool TryDecodeChunked(byte[] all, int length, int bodyStart, out byte[] decoded)
        {
            decoded = null;
            int i = bodyStart;
            var ms = new MemoryStream();
            while (i < length)
            {
                int j = i;
                while (j + 1 < length && !(all[j] == 13 && all[j + 1] == 10)) j++;
                if (j + 1 >= length) return false;
                string sz = Encoding.ASCII.GetString(all, i, j - i).Trim();
                int semi = sz.IndexOf(';');
                if (semi >= 0) sz = sz.Substring(0, semi);
                int n;
                if (!int.TryParse(sz, System.Globalization.NumberStyles.HexNumber, null, out n)) return false;
                i = j + 2;
                if (n == 0) { decoded = ms.ToArray(); return true; }
                if (i + n + 2 > length) return false;
                ms.Write(all, i, n);
                i += n + 2;
            }
            return false;
        }

        internal static byte[] DecodeChunked(byte[] data)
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
            var sw = System.Diagnostics.Stopwatch.StartNew();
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
                                string wsCode = st, wsReason = ""; int wsp = st.IndexOf(' ');
                                if (wsp >= 0) { wsCode = st.Substring(0, wsp); wsReason = st.Substring(wsp + 1).Trim(); }
                                if (_log != null) _log.Write(wsCode + " " + "WS".PadRight(4) + " " + wsReason + " " + host + path + "  " + sw.ElapsedMilliseconds + "ms  (via " + mu.Authority + ")");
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
                    string wsCode = st, wsReason = ""; int wsp = st.IndexOf(' ');
                    if (wsp >= 0) { wsCode = st.Substring(0, wsp); wsReason = st.Substring(wsp + 1).Trim(); }
                    if (_log != null)
                        _log.Write(wsCode + " " + "WS".PadRight(4) + " " + wsReason + " " + host + path + "  " + sw.ElapsedMilliseconds + "ms  (via " + (ChainEnabled() ? host + " + chain " + ChainLabel() : "direct") + ")");
                }
            }
            catch (Exception ex)
            {
                if (_log != null) _log.Write("WS 失败: " + ex.Message);
            }
        }

        private static void HandlePlainHttp(Stream stream, string method, string target, Dictionary<string, string> headers, byte[] leftover)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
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
            string upstreamUrl = scheme + "://" + upHost + upPath;

            try
            {
                bool useChain = directHost && ChainEnabled();
                var http = GetPlainClient(upHost + "|" + scheme + "|" + (useChain ? ChainLabel() : ""), upHost, useChain);
                {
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
                    if (_log != null) _log.Write((int)resp.StatusCode + " " + method.PadRight(4) + " " + target + "  " + sw.ElapsedMilliseconds + "ms");
                    try
                    {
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
                    finally { try { resp.Dispose(); } catch { } }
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

        internal static bool ChainEnabled() { return ChainWebProxy() != null; }

        private static string ChainLabel()
        {
            var p = ChainWebProxy();
            if (p == null) return "";
            return p.Address.Host + ":" + p.Address.Port;
        }

        // outbound connection used only to fetch the CF IP list itself (never goes through mirrors)
        internal static TcpClient ConnectExternal(string host, int port)
        {
            return ConnectTcp(host, port, ChainEnabled());
        }

        private static TcpClient ConnectIp(string ip, int port)
        {
            var tcp = new TcpClient();
            try
            {
                var conn = tcp.ConnectAsync(ip, port);
                if (Task.WhenAny(conn, Task.Delay(HandshakeTimeout)).GetAwaiter().GetResult() != conn)
                {
                    try { tcp.Close(); } catch { }
                    return null;
                }
                conn.GetAwaiter().GetResult();
                return tcp;
            }
            catch
            {
                try { tcp.Close(); } catch { }
                return null;
            }
        }

        private static TcpClient ConnectTcp(string host, int port, bool useChain, CancellationToken cancel = default(CancellationToken), int connectMs = 0)
        {
            var tcp = new TcpClient();
            var chain = useChain ? ChainWebProxy() : null;
            int timeout = connectMs > 0 ? connectMs : HandshakeTimeout;
            if (chain == null)
            {
                if (cancel.IsCancellationRequested) return null;
                var conn = tcp.ConnectAsync(host, port);
                if (Task.WhenAny(conn, Task.Delay(timeout, cancel)).GetAwaiter().GetResult() != conn)
                {
                    try { tcp.Close(); } catch { }
                    return null;
                }
                try { conn.GetAwaiter().GetResult(); } catch { try { tcp.Close(); } catch { } return null; }
                return tcp;
            }
            try
            {
                var cu = chain.Address;
                var cc = tcp.ConnectAsync(cu.Host, cu.Port);
                if (Task.WhenAny(cc, Task.Delay(3000, cancel)).GetAwaiter().GetResult() != cc)
                {
                    try { tcp.Close(); } catch { }
                    return null;
                }
                try { cc.GetAwaiter().GetResult(); }
                catch { try { tcp.Close(); } catch { } return null; }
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
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (IndexOf(ms.ToArray(), "\r\n\r\n") < 0 && sw.ElapsedMilliseconds < 3000)
                {
                    var rd = ns.ReadAsync(tmp, 0, tmp.Length, cancel);
                    if (Task.WhenAny(rd, Task.Delay(Math.Max(1, 3000 - (int)sw.ElapsedMilliseconds), cancel)).GetAwaiter().GetResult() != rd)
                        break;
                    int n = rd.GetAwaiter().GetResult();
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

        // mirrors return "/https://..." or "/https:/..." as a relative Location (one slash lost);
        // rewrite it so the browser follows the absolute URL instead of <host>/https:/...
        private static string NormalizeMirrorLocation(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            foreach (var scheme in new[] { "https", "http" })
            {
                int i = s.IndexOf("/" + scheme + ":/", StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                string rest = s.Substring(i + 1);
                if (rest.StartsWith(scheme + ":/", StringComparison.OrdinalIgnoreCase) &&
                    !rest.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase))
                    rest = scheme + "://" + rest.Substring(scheme.Length + 2);
                Uri u;
                if (Uri.TryCreate(rest, UriKind.Absolute, out u)) return u.AbsoluteUri;
            }
            return s;
        }

        private static void FixRedirectLocation(HttpResponseMessage resp)
        {
            int code = (int)resp.StatusCode;
            if (code < 300 || code >= 400 || resp.Headers.Location == null) return;
            Uri loc = resp.Headers.Location;
            string s = loc.IsAbsoluteUri ? loc.AbsoluteUri : loc.ToString();
            string fixedLoc = NormalizeMirrorLocation(s);
            if (fixedLoc != s) resp.Headers.Location = new Uri(fixedLoc, UriKind.Absolute);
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

    }

    internal class NoFocusButton : Button
    {
        protected override bool ShowFocusCues { get { return false; } }
    }

    internal class MainForm : Form
    {
        private readonly TextBox log = new TextBox();
        // mirror combo removed
        private readonly TextBox port = new TextBox();
        private readonly Button toggleBtn = new Button();
        private readonly Logger logger = new Logger();
        private Label _caStatus;
        private Button _chainBtn;
        private Button _openDir;
        private Button _proxyListBtn;
        private Panel _top;
        private Label _lblP;
        private Panel _bottom;
        private Label _stats;
        private Button _themeBtn;
        private Button _clearLogBtn;
        private Panel _logWrap;
        private Panel _portWrap;
        private NotifyIcon _tray;
        private bool _exiting;

        public MainForm()
        {
            Text = "GitHub Proxy Client";
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            MinimizeBox = true;
            Width = 960; Height = 620;
            AutoScaleMode = AutoScaleMode.None;
            Font = new System.Drawing.Font("Microsoft YaHei UI", 9F);
            Settings.Load();
            ProxyEngine.Log = logger;
            CfIpProvider.Refresh();
            CfIpProvider.StartBackgroundRefresh();
            // probing takes up to ~30s: run it off the UI thread so startup is not blocked
            Task.Run(() => DetectHtmlMirrors());

            var top = new Panel { Dock = DockStyle.Top, Height = 46 };
            _top = top;
            // mirror selection removed (concurrent all mirrors)

            var chainBtn = new Button { Text = "下级代理", Left = 10, Top = 12, Width = 82 };
            chainBtn.Click += (s, e) => ShowChainDialog();
            _chainBtn = chainBtn;
            var lblP = new Label { Text = "代理端口", Left = 102, Top = 17, AutoSize = true };
            _lblP = lblP;
            port.Text = Settings.Port.ToString(); port.AutoSize = false; port.Dock = DockStyle.Fill;
            var portWrap = new Panel { Left = 166, Top = 12, Width = 57, Height = 20, BackColor = Color.White };
            portWrap.Controls.Add(port);
            AddInputBorder(portWrap);
            _portWrap = portWrap;

            toggleBtn.Text = "开启代理"; toggleBtn.Left = 236; toggleBtn.Top = 12; toggleBtn.Width = 82;

            _proxyListBtn = new Button { Text = "代理列表", Left = 328, Top = 12, Width = 82 };
            _proxyListBtn.Click += (s, e) => ShowProxyListDialog();
            var openDir = new Button { Text = "打开目录", Left = 420, Top = 12, Width = 82 };
            var caStatus = new Label { Text = "CA: 检测中...", Left = 510, Top = 17, AutoSize = true };
            openDir.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            caStatus.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            top.Controls.AddRange(new Control[] { chainBtn, lblP, portWrap, toggleBtn, _proxyListBtn, openDir, caStatus });
            // store reference
            _caStatus = caStatus;
            _openDir = openDir;
            log.Multiline = true; log.ScrollBars = ScrollBars.Vertical; log.Dock = DockStyle.Fill; log.ReadOnly = true; log.BackColor = System.Drawing.Color.White;
            log.Font = new System.Drawing.Font("Consolas", 9);
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 26 };
            var stats = new Label
            {
                Text = "速度 0 B/s   连接 0   总计 0 B   缓存 0.0 M",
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
            var clearLogBtn = new NoFocusButton
            {
                Text = "清理", TabStop = false, FlatStyle = FlatStyle.Flat,
                Font = new System.Drawing.Font("Microsoft YaHei UI", 9F),
                AutoSize = false, Padding = Padding.Empty,
                TextAlign = System.Drawing.ContentAlignment.MiddleCenter
            };
            clearLogBtn.FlatAppearance.BorderSize = 0;
            clearLogBtn.Click += (s, e) =>
            {
                log.Clear();
                ProxyEngine.ClearAssetCache();
                try { if (System.IO.File.Exists(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "run.log")))
                    System.IO.File.Delete(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "run.log")); } catch { }
            };
            bottom.Controls.Add(stats);
            bottom.Controls.Add(themeBtn);
            bottom.Controls.Add(clearLogBtn);
            _bottom = bottom; _stats = stats; _themeBtn = themeBtn; _clearLogBtn = clearLogBtn;
            Action layoutBottom = () =>
            {
                themeBtn.SetBounds(12, 1, 26, bottom.ClientSize.Height - 2);
                clearLogBtn.SetBounds(42, 1, 84, bottom.ClientSize.Height - 2);
                stats.SetBounds(132, 0, Math.Max(0, bottom.ClientSize.Width - 132), bottom.ClientSize.Height);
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
                stats.Text = "速度 " + FmtBytes(speed) + "/s   连接 " + ProxyEngine.ActiveConnections + "   总计 " + FmtBytes(total) +
                    "   缓存 " + (ProxyEngine.AssetCacheBytes / (1024.0 * 1024.0)).ToString("0.0") + " M";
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
            var miSysProxy = new ToolStripMenuItem("系统代理") { CheckOnClick = true };
            Func<bool> sysProxyOn = () =>
            {
                try
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                    {
                        int pp;
                        if (!int.TryParse((port.Text ?? "").Trim(), out pp)) pp = Settings.Port;
                        return k != null && Convert.ToInt32(k.GetValue("ProxyEnable", 0)) == 1 &&
                            string.Equals((k.GetValue("ProxyServer") ?? "").ToString().Trim(),
                                "127.0.0.1:" + pp, StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { return false; }
            };
            miSysProxy.Click += (s, e) =>
            {
                if (miSysProxy.Checked) Start();
                SetSystemProxy(miSysProxy.Checked);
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
            var miLocalLog = new ToolStripMenuItem("本地日志") { CheckOnClick = true, Checked = Settings.LocalLog };
            miLocalLog.Click += (s, e) => { Settings.LocalLog = miLocalLog.Checked; Settings.Save(); };
            var miExit = new ToolStripMenuItem("退出");
            miExit.Click += (s, e) =>
            {
                _exiting = true;
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
                Close();
            };
            Action refreshSysProxy = () => miSysProxy.Checked = sysProxyOn();
            menu.Opening += (s, e) => { refreshStartup(); refreshSysProxy(); refreshGitProxy(); };
            refreshSysProxy();
            menu.Items.Add(miShow);
            menu.Items.Add(miStartup);
            menu.Items.Add(miGitProxy);
            menu.Items.Add(miSysProxy);
            menu.Items.Add(miLocalLog);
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
            _clearLogBtn.FlatStyle = FlatStyle.Flat;
            _clearLogBtn.BackColor = bg;
            _clearLogBtn.ForeColor = fg;
            _clearLogBtn.FlatAppearance.BorderSize = 0;
            _clearLogBtn.FlatAppearance.BorderColor = bg;
            _clearLogBtn.FlatAppearance.MouseOverBackColor = bg;
            _clearLogBtn.FlatAppearance.MouseDownBackColor = bg;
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

        // full=true: re-probe all mirrors; full=false: probe only newly added mirrors and merge results
        public static void DetectHtmlMirrors(bool full = true, IEnumerable<string> onlyNew = null)
        {
            if (full) Mirrors.ResetLatency();
            Mirrors.Prune();
            var snapshot = full ? Mirrors.List : (onlyNew == null ? new string[0] : onlyNew.ToArray());
            var hosts = new ConcurrentBag<string>();
            var assets = new ConcurrentBag<string>();
            var raws = new ConcurrentBag<string>();
            var gits = new ConcurrentBag<string>();
            var apis = new ConcurrentBag<string>();
            var ranges = new ConcurrentBag<string>();
            var probeHosts = new List<string>();
            foreach (var m in snapshot)
            {
                Uri mu;
                if (m != "jsdelivr" && Uri.TryCreate(m, UriKind.Absolute, out mu)) probeHosts.Add(mu.Host);
            }
            Mirrors.BeginProbe(probeHosts);
            try
            {
            Parallel.For(0, snapshot.Length, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
            {
                var m = snapshot[i];
                if (m == "jsdelivr") return;
                Uri mu;
                if (!Uri.TryCreate(m, UriKind.Absolute, out mu)) return;
                try
                {
                // yield to real client traffic before starting each mirror probe
                for (int w = 0; w < 60 && ProxyEngine.ActiveConnections > 0; w++)
                    System.Threading.Thread.Sleep(500);
                if (ProxyEngine.ActiveConnections > 0) return;
                bool htmlOk = ProbeHtmlWithRetry(m);
                if (htmlOk) hosts.Add(mu.Host);
                bool assetOk = ProbeAsset(m);
                if (assetOk) assets.Add(mu.Host);
                bool rawOk = ProbeRaw(m);
                if (rawOk) raws.Add(mu.Host);
                bool gitOk = ProbeGit(m);
                bool apiOk = ProbeApi(m);
                bool rangeOk = ProbeRange(m);
                if (gitOk) gits.Add(mu.Host);
                if (apiOk) apis.Add(mu.Host);
                if (rangeOk) ranges.Add(mu.Host);
                Mirrors.RecordProbe(mu.Host, htmlOk || assetOk || rawOk || gitOk || apiOk || rangeOk);
                }
                finally { Mirrors.EndProbeHost(mu.Host); }
            });
            }
            finally { Mirrors.EndProbe(); }
            Func<HashSet<string>, ConcurrentBag<string>, HashSet<string>> merge = (oldSet, bag) =>
            {
                var set = full ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : new HashSet<string>(oldSet, StringComparer.OrdinalIgnoreCase);
                foreach (var h in bag) set.Add(h);
                return set;
            };
            Mirrors.HtmlHosts = merge(Mirrors.HtmlHosts, hosts);
            Mirrors.AssetHosts = merge(Mirrors.AssetHosts, assets);
            Mirrors.RawHosts = merge(Mirrors.RawHosts, raws);
            Mirrors.GitHosts = merge(Mirrors.GitHosts, gits);
            Mirrors.ApiHosts = merge(Mirrors.ApiHosts, apis);
            Mirrors.RangeHosts = merge(Mirrors.RangeHosts, ranges);
            Mirrors.ProbeDone = true;
            Settings.Save();
            if (ProxyEngine.Log != null) ProxyEngine.Log.Write("探测完成(" + (full ? "全量" : "新增") + ") HTML " + Mirrors.HtmlHosts.Count + " | GIT " + Mirrors.GitHosts.Count + " | API " + Mirrors.ApiHosts.Count + " | RAW " + Mirrors.RawHosts.Count + " | CDN " + Mirrors.AssetHosts.Count + " | RANGE " + Mirrors.RangeHosts.Count);
        }

        // double-click a latency cell: re-probe just this mirror and replace its capability bits
        public static void ProbeSingleMirror(string mirror)
        {
            Uri mu;
            if (!Uri.TryCreate(mirror, UriKind.Absolute, out mu)) return;
            string host = mu.Host;
            var sw = Stopwatch.StartNew();
            bool htmlOk = ProbeHtmlWithRetry(mirror);
            Mirrors.Record(host, htmlOk ? sw.Elapsed.TotalMilliseconds : ProxyEngine.MirrorHeaderTimeout, true);
            sw.Restart();
            bool assetOk = ProbeAsset(mirror);
            bool rawOk = ProbeRaw(mirror);
            Mirrors.Record(host, assetOk || rawOk ? sw.Elapsed.TotalMilliseconds : ProxyEngine.MirrorHeaderTimeout, false);
            bool gitOk = ProbeGit(mirror);
            bool apiOk = ProbeApi(mirror);
            bool rangeOk = ProbeRange(mirror);
            Func<HashSet<string>, bool, HashSet<string>> update = (s, ok) =>
            {
                var copy = new HashSet<string>(s, StringComparer.OrdinalIgnoreCase);
                if (ok) copy.Add(host); else copy.Remove(host);
                return copy;
            };
            Mirrors.HtmlHosts = update(Mirrors.HtmlHosts, htmlOk);
            Mirrors.AssetHosts = update(Mirrors.AssetHosts, assetOk);
            Mirrors.RawHosts = update(Mirrors.RawHosts, rawOk);
            Mirrors.GitHosts = update(Mirrors.GitHosts, gitOk);
            Mirrors.ApiHosts = update(Mirrors.ApiHosts, apiOk);
            Mirrors.RangeHosts = update(Mirrors.RangeHosts, rangeOk);
            Mirrors.RecordProbe(host, htmlOk || assetOk || rawOk || gitOk || apiOk || rangeOk);
            Mirrors.ProbeDone = true;
            Settings.Save();
            if (ProxyEngine.Log != null) ProxyEngine.Log.Write("单探测 " + host + " HTML " + (htmlOk ? "是" : "否") + " | GIT " + (gitOk ? "是" : "否") + " | API " + (apiOk ? "是" : "否") + " | RAW " + (rawOk ? "是" : "否") + " | CDN " + (assetOk ? "是" : "否") + " | RANGE " + (rangeOk ? "是" : "否"));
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
            string probeIp = CfIpProvider.IsCandidateHost(mu.Host) ? CfIpProvider.PickIp(mu.Host) : null;
            if (probeIp != null)
            {
                var hdrs = new Dictionary<string,string>();
                hdrs["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
                try
                {
                    var probe = ProxyEngine.FetchViaIpForProbe(baseUrl + "https://github.com/ifeng369/gh-proxy-client", mu.Host, probeIp, hdrs);
                    if (probe != null)
                    {
                        bool ok = (int)probe.StatusCode == 200 && probe.Headers.Contains("x-github-request-id") &&
                            probe.Content.Headers.ContentType != null && probe.Content.Headers.ContentType.MediaType == "text/html";
                        try { probe.Dispose(); } catch { }
                        if (ok) return true;
                    }
                    probeIp = null;
                }
                catch { probeIp = null; }
            }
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

        private static bool ProbeAsset(string mirror)
        {
            Uri mu;
            if (!Uri.TryCreate(mirror, UriKind.Absolute, out mu)) return false;
            string baseUrl = mirror.EndsWith("/") ? mirror : mirror + "/";
            string url = baseUrl + "https://github.githubassets.com/favicons/favicon.svg";
            var hdrs = new Dictionary<string,string>();
            hdrs["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
            string ip = CfIpProvider.IsCandidateHost(mu.Host) ? CfIpProvider.PickIp(mu.Host) : null;
            if (ip != null)
            {
                var probe = ProxyEngine.FetchViaIpForProbe(url, mu.Host, ip, hdrs);
                if (probe != null)
                {
                    bool ok = (int)probe.StatusCode == 200 &&
                        probe.Content.Headers.ContentType != null &&
                        probe.Content.Headers.ContentType.MediaType.Contains("svg");
                    try { probe.Dispose(); } catch { }
                    if (ok) { CfIpProvider.Report(ip, 300, true); return true; }
                }
                CfIpProvider.Report(ip, ProxyEngine.MirrorHeaderTimeout, false);
            }
            var handler = new HttpClientHandler
            {
                UseProxy = false, AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (m, c, ch, e) => true
            };
            var wp = ProxyEngine.ChainWebProxy();
            if (wp != null) { handler.UseProxy = true; handler.Proxy = wp; }
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) })
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", hdrs["User-Agent"]);
                try
                {
                    var resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                    bool ok = (int)resp.StatusCode == 200 &&
                        resp.Content.Headers.ContentType != null &&
                        resp.Content.Headers.ContentType.MediaType.Contains("svg");
                    try { resp.Dispose(); } catch { }
                    return ok;
                }
                catch { return false; }
            }
        }

        private static bool ProbeRaw(string mirror)
        {
            Uri mu;
            if (!Uri.TryCreate(mirror, UriKind.Absolute, out mu)) return false;
            string baseUrl = mirror.EndsWith("/") ? mirror : mirror + "/";
            string url = baseUrl + "https://raw.githubusercontent.com/LancelotRar/best-cf-ips/main/best-cf-ip-scanned-top200.txt";
            var hdrs = new Dictionary<string,string>();
            hdrs["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
            string ip = CfIpProvider.IsCandidateHost(mu.Host) ? CfIpProvider.PickIp(mu.Host) : null;
            if (ip != null)
            {
                var probe = ProxyEngine.FetchViaIpForProbe(url, mu.Host, ip, hdrs);
                if (probe != null)
                {
                    bool ok = (int)probe.StatusCode == 200 && HasReadmeContent(probe);
                    try { probe.Dispose(); } catch { }
                    if (ok) return true;
                }
            }
            var handler = new HttpClientHandler
            {
                UseProxy = false, AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (m, c, ch, e) => true
            };
            var wp = ProxyEngine.ChainWebProxy();
            if (wp != null) { handler.UseProxy = true; handler.Proxy = wp; }
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) })
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", hdrs["User-Agent"]);
                try
                {
                    var resp = http.SendAsync(req, HttpCompletionOption.ResponseContentRead).GetAwaiter().GetResult();
                    bool ok = (int)resp.StatusCode == 200 && HasReadmeContent(resp);
                    try { resp.Dispose(); } catch { }
                    return ok;
                }
                catch { return false; }
            }
        }

        private static bool HasReadmeContent(HttpResponseMessage resp)
        {
            try
            {
                string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return body != null && body.Length > 100 &&
                    body.IndexOf("best cf ips", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static bool ProbeRequest(string mirror, string target, string method, Dictionary<string,string> hdrs, byte[] body, int timeoutSec, Func<HttpResponseMessage,bool> check)
        {
            Uri mu;
            if (!Uri.TryCreate(mirror, UriKind.Absolute, out mu)) return false;
            string url = (mirror.EndsWith("/") ? mirror : mirror + "/") + target;
            string ip = CfIpProvider.IsCandidateHost(mu.Host) ? CfIpProvider.PickIp(mu.Host) : null;
            if (ip != null)
            {
                var probe = ProxyEngine.FetchViaIpForProbe(url, mu.Host, ip, hdrs, method, body);
                if (probe != null)
                {
                    bool ok = check(probe);
                    try { probe.Dispose(); } catch { }
                    if (ok) return true;
                }
            }
            var handler = new HttpClientHandler
            {
                UseProxy = false, AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (m, c, ch, e) => true
            };
            var wp = ProxyEngine.ChainWebProxy();
            if (wp != null) { handler.UseProxy = true; handler.Proxy = wp; }
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSec) })
            {
                var req = new HttpRequestMessage(new HttpMethod(method), url);
                foreach (var kv in hdrs) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                if (body != null && body.Length > 0) req.Content = new ByteArrayContent(body);
                try
                {
                    var resp = http.SendAsync(req, HttpCompletionOption.ResponseContentRead).GetAwaiter().GetResult();
                    bool ok = check(resp);
                    try { resp.Dispose(); } catch { }
                    return ok;
                }
                catch { return false; }
            }
        }

        private static bool ProbeGit(string mirror)
        {
            var hdrs = new Dictionary<string,string>();
            hdrs["User-Agent"] = "git/2.40.0";
            string target = "https://github.com/ifeng369/mssql-ha.git/info/refs?service=git-upload-pack";
            bool getOk = ProbeRequest(mirror, target, "GET", hdrs, null, 6, r =>
                (int)r.StatusCode == 200 && r.Content.Headers.ContentType != null &&
                r.Content.Headers.ContentType.MediaType == "application/x-git-upload-pack-advertisement");
            if (!getOk) return false;
            var postHdrs = new Dictionary<string,string>();
            postHdrs["User-Agent"] = "git/2.40.0";
            postHdrs["Content-Type"] = "application/x-git-upload-pack-request";
            return ProbeRequest(mirror, "https://github.com/ifeng369/mssql-ha.git/git-upload-pack", "POST", postHdrs,
                Encoding.ASCII.GetBytes("0000"), 6, r =>
                    (int)r.StatusCode == 200 && r.Content.Headers.ContentType != null &&
                    r.Content.Headers.ContentType.MediaType == "application/x-git-upload-pack-result");
        }

        private static bool ProbeApi(string mirror)
        {
            var hdrs = new Dictionary<string,string>();
            hdrs["User-Agent"] = "Mozilla/5.0";
            hdrs["Accept"] = "application/vnd.github+json";
            return ProbeRequest(mirror, "https://api.github.com/repos/ifeng369/mssql-ha", "GET", hdrs, null, 6, r =>
            {
                if ((int)r.StatusCode != 200) return false;
                try { return r.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("\"full_name\""); }
                catch { return false; }
            });
        }

        private static bool ProbeRange(string mirror)
        {
            var hdrs = new Dictionary<string,string>();
            hdrs["User-Agent"] = "Mozilla/5.0";
            hdrs["Range"] = "bytes=0-262143";
            return ProbeRequest(mirror, "https://github.com/immich-app/immich/releases/download/v4.0.1/app-arm64-v8a-release.apk",
                "GET", hdrs, null, 6, r =>
                {
                    if ((int)r.StatusCode != 206) return false;
                    try { return r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult().Length >= 262144; }
                    catch { return false; }
                });
        }

        private void ShowChainDialog()
        {
            float df = 1f;
            using (var g = CreateGraphics()) df = g.DpiX / 96f;
            var dlg = new Form
            {
                Text = "下级代理",
                Width = (int)Math.Round(420 * df), Height = (int)Math.Round(150 * df),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false
            };
            var lbl = new Label { Text = "下级代理地址（留空则不使用，仅作可选加速）", Left = 14, Top = 14, AutoSize = true };
            var tb = new TextBox { Left = 14, Top = 42, Width = dlg.ClientSize.Width - 28, Text = Settings.ChainProxy ?? "" };
            var btn = new NoFocusButton { Text = "保存", Left = dlg.ClientSize.Width - 96, Top = 76, Width = 82, Height = 28, DialogResult = DialogResult.OK };
            dlg.Controls.AddRange(new Control[] { lbl, tb, btn });
            dlg.AcceptButton = btn;
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                Settings.ChainProxy = (tb.Text ?? "").Trim();
                Settings.Save();
                UpdateChainButton();
                logger.Write(Settings.ChainProxy.Length > 0 ? "下级代理已设置: " + Settings.ChainProxy : "下级代理已清空");
            }
        }

        private void UpdateChainButton()
        {
            if (_chainBtn == null) return;
            _chainBtn.Text = string.IsNullOrEmpty(Settings.ChainProxy) ? "下级代理" : "下级代理 ✓";
        }

        private void ShowProxyListDialog()
        {
            float df = 1f;
            using (var g = CreateGraphics()) df = g.DpiX / 96f;
            var dlg = new Form
            {
                Text = "代理列表",
                Width = (int)Math.Round(760 * df), Height = (int)Math.Round(440 * df),
                AutoScaleMode = AutoScaleMode.None,
                MinimumSize = new Size((int)Math.Round(700 * df), (int)Math.Round(360 * df)),
                StartPosition = FormStartPosition.CenterParent,
                MinimizeBox = false,
                Font = Font, Icon = Icon
            };
            var grid = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White, BorderStyle = BorderStyle.None,
                Font = new Font("Microsoft YaHei UI", 9F)
            };
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "rank", HeaderText = "#", Width = (int)Math.Round(40 * df), FillWeight = 6, ReadOnly = true });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "url", HeaderText = "代理地址", FillWeight = 34 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "cfIp", HeaderText = "优选IP", FillWeight = 20, ReadOnly = true });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "latency", HeaderText = "延迟", FillWeight = 12, ReadOnly = true });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "htmlOk", HeaderText = "HTML 支持", FillWeight = 16, ReadOnly = true });
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "errors", HeaderText = "错误数", FillWeight = 12, ReadOnly = true });
            grid.RowTemplate.Height = (int)Math.Round(24 * df);
            grid.ShowCellToolTips = false;
            var tip = new ToolTip { ShowAlways = true, InitialDelay = 150, ReshowDelay = 100, AutoPopDelay = 10000 };
            grid.CellMouseEnter += (s, e) =>
            {
                if (e.ColumnIndex != 1 || e.RowIndex < 0) { tip.Hide(grid); return; }
                Uri mu;
                var v = (grid.Rows[e.RowIndex].Cells[1].Value ?? "").ToString();
                string h = Uri.TryCreate(v, UriKind.Absolute, out mu) ? mu.Host : "";
                var rect = grid.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
                tip.Show(Mirrors.CapabilityText(h), grid, rect.Right + 4, rect.Top);
            };
            grid.CellMouseLeave += (s, e) => tip.Hide(grid);
            var copyMenu = new ContextMenuStrip();
            copyMenu.Items.Add("复制连接", null, (s, e) =>
            {
                if (grid.CurrentRow == null) return;
                var v = (grid.CurrentRow.Cells[1].Value ?? "").ToString().Trim();
                if (v.Length > 0) Clipboard.SetText(v);
            });
            grid.CellFormatting += (s, e) =>
            {
                if (e.ColumnIndex == 2)
                {
                    e.CellStyle.ForeColor = e.Value is string && !string.IsNullOrEmpty((string)e.Value) ? Color.Green : Color.Gray;
                }
                else if (e.ColumnIndex == 3)
                {
                    if (e.Value is string && !string.IsNullOrEmpty((string)e.Value))
                    {
                        e.CellStyle.ForeColor = Color.Gray;
                        return;
                    }
                    double ms = e.Value is double ? (double)e.Value : 0;
                    if (Mirrors.ProbeDone && e.RowIndex >= 0 && e.RowIndex < grid.Rows.Count)
                    {
                        Uri mu;
                        string u = (grid.Rows[e.RowIndex].Cells[1].Value ?? "").ToString();
                        string h = Uri.TryCreate(u, UriKind.Absolute, out mu) ? mu.Host : "";
                        if (Mirrors.IsInvalid(h))
                        {
                            e.Value = "已失效";
                            e.CellStyle.ForeColor = Color.Red;
                            return;
                        }
                    }
                    e.Value = ms > 0 ? Math.Round(ms).ToString("0") + " ms" : "-";
                    e.CellStyle.ForeColor = ms > 0 ? (ms < 1000 ? Color.Green : ms < 3000 ? Color.DarkOrange : Color.Red) : Color.Gray;
                }
                else if (e.ColumnIndex == 1)
                {
                    Uri mu;
                    string u = (e.Value ?? "").ToString();
                    e.CellStyle.ForeColor = Mirrors.IsInvalid(Uri.TryCreate(u, UriKind.Absolute, out mu) ? mu.Host : "") ? Color.Red : grid.DefaultCellStyle.ForeColor;
                }
                else if (e.ColumnIndex == 4)
                {
                    bool ok = e.Value is bool && (bool)e.Value;
                    e.Value = ok ? "是" : "否";
                    e.CellStyle.ForeColor = ok ? Color.Green : Color.Gray;
                }
                else if (e.ColumnIndex == 5)
                {
                    int err = e.Value is int ? (int)e.Value : 0;
                    e.CellStyle.ForeColor = err > 0 ? Color.Red : Color.Gray;
                }
            };
            int bw = (int)Math.Round(80 * df), bh = (int)Math.Round(26 * df), gap = (int)Math.Round(8 * df), pad = (int)Math.Round(10 * df);
            var panel = new Panel { Dock = DockStyle.Bottom, Height = (int)Math.Round(42 * df) };
            var saveBtn = new Button { Text = "保存", Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
            var probe = new Button { Text = "刷新探测", Width = (int)Math.Round(96 * df), Height = bh, Top = (int)Math.Round(8 * df) };
            var add = new Button { Text = "添加", Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
            var del = new Button { Text = "删除", Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
            var cancel = new Button { Text = "取消", Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
            panel.Controls.AddRange(new Control[] { saveBtn, probe, add, del, cancel });
            bool dark = Settings.Dark;
            if (dark)
            {
                dlg.BackColor = panel.BackColor = Color.FromArgb(32, 32, 32);
                grid.BackgroundColor = Color.FromArgb(45, 45, 48);
                grid.GridColor = Color.FromArgb(70, 70, 74);
                grid.DefaultCellStyle.BackColor = Color.FromArgb(45, 45, 48);
                grid.DefaultCellStyle.ForeColor = Color.White;
                grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(70, 70, 74);
                grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(55, 55, 58);
                grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
                grid.EnableHeadersVisualStyles = false;
                foreach (var b in new[] { saveBtn, probe, add, del, cancel })
                {
                    b.FlatStyle = FlatStyle.Flat; b.UseVisualStyleBackColor = false;
                    b.BackColor = Color.FromArgb(60, 60, 64); b.ForeColor = Color.White;
                    b.FlatAppearance.BorderColor = Color.FromArgb(95, 95, 100);
                }
            }
            Action layoutButtons = () =>
            {
                int x = panel.ClientSize.Width - pad;
                cancel.Left = x - cancel.Width; x -= cancel.Width + gap;
                del.Left = x - del.Width; x -= del.Width + gap;
                add.Left = x - add.Width; x -= add.Width + gap;
                probe.Left = x - probe.Width; x -= probe.Width + gap;
                saveBtn.Left = x - saveBtn.Width;
            };
            panel.Resize += (s, e) => layoutButtons();
            dlg.Controls.Add(grid);
            dlg.Controls.Add(panel);

            Func<string, string> hostOf = u => { Uri mu; return Uri.TryCreate(u, UriKind.Absolute, out mu) ? mu.Host : ""; };
            Action fill = () =>
            {
                var urls = new List<string>();
                foreach (var m in Mirrors.List) if (m != "jsdelivr") urls.Add(m);
                urls.Sort((a, b) =>
                {
                    int ea = Mirrors.Errors(hostOf(a)), eb = Mirrors.Errors(hostOf(b));
                    return ea.CompareTo(eb);
                });
                grid.Rows.Clear();
                for (int i = 0; i < urls.Count; i++)
                {
                    string u = urls[i];
                    string host = hostOf(u);
                    grid.Rows.Add((i + 1).ToString(), u, CfIpProvider.PickIp(host) ?? "", Mirrors.IsProbePending(host) ? (object)"探测中" : Mirrors.Latency(host, false), Mirrors.HtmlHosts.Contains(host), Mirrors.Errors(host));
                }
                if (grid.Rows.Count > 0) grid.FirstDisplayedScrollingRowIndex = 0;
            };
            fill();

            cancel.Click += (s, e) => dlg.Close();
            add.Click += (s, e) =>
            {
                var box = new Form
                {
                    Text = "批量添加代理", Width = (int)Math.Round(520 * df), Height = (int)Math.Round(380 * df),
                    StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
                    Font = Font, Icon = Icon
                };
                var input = new TextBox
                {
                    Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true,
                    Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 9F),
                    BackColor = Settings.Dark ? Color.FromArgb(45, 45, 48) : Color.White,
                    ForeColor = Settings.Dark ? Color.White : Color.FromArgb(30, 30, 30)
                };
                var bp = new Panel { Dock = DockStyle.Bottom, Height = (int)Math.Round(42 * df) };
                var okBtn = new Button { Text = "确定", DialogResult = DialogResult.OK, Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
                var noBtn = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Width = bw, Height = bh, Top = (int)Math.Round(8 * df) };
                bp.Controls.AddRange(new Control[] { okBtn, noBtn });
                okBtn.Left = bp.ClientSize.Width - pad - okBtn.Width;
                noBtn.Left = okBtn.Left - gap - noBtn.Width;
                bp.Resize += (s2, e2) => { okBtn.Left = bp.ClientSize.Width - pad - okBtn.Width; noBtn.Left = okBtn.Left - gap - noBtn.Width; };
                box.Controls.Add(input);
                box.Controls.Add(bp);
                box.AcceptButton = okBtn;
                box.CancelButton = noBtn;
                if (Settings.Dark)
                {
                    box.BackColor = bp.BackColor = Color.FromArgb(32, 32, 32);
                    foreach (var b in new[] { okBtn, noBtn })
                    {
                        b.FlatStyle = FlatStyle.Flat; b.UseVisualStyleBackColor = false;
                        b.BackColor = Color.FromArgb(60, 60, 64); b.ForeColor = Color.White;
                        b.FlatAppearance.BorderColor = Color.FromArgb(95, 95, 100);
                    }
                }
                if (box.ShowDialog(dlg) != DialogResult.OK) return;
                var exist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DataGridViewRow row in grid.Rows)
                {
                    var v = (row.Cells[1].Value ?? "").ToString().Trim();
                    if (v.Length > 0) exist.Add(v);
                }
                int count = 0;
                foreach (var raw in (input.Text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string v = raw.Trim();
                    if (v.Length == 0 || v == "jsdelivr") continue;
                    if (!v.Contains("://")) v = "https://" + v;
                    if (!v.EndsWith("/")) v += "/";
                    if (!exist.Add(v)) continue;
                    grid.Rows.Add("", v, "", 0.0, false, 0);
                    count++;
                }
                if (count > 0) logger.Write("批量添加 " + count + " 个代理，待保存");
            };
            del.Click += (s, e) =>
            {
                if (grid.SelectedRows.Count > 0) grid.Rows.Remove(grid.SelectedRows[0]);
            };
            grid.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete && grid.CurrentRow != null) grid.Rows.Remove(grid.CurrentRow); };
            grid.CellMouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right || e.RowIndex < 0) return;
                grid.CurrentCell = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
                var p = Cursor.Position;
                copyMenu.Show(p);
                copyMenu.Location = new Point(p.X, p.Y - copyMenu.Height / 2);
            };
            grid.CellDoubleClick += (s, e) =>
            {
                if (e.ColumnIndex != 3 || e.RowIndex < 0 || grid.Rows[e.RowIndex].IsNewRow) return;
                var v = (grid.Rows[e.RowIndex].Cells[1].Value ?? "").ToString().Trim();
                if (v.Length == 0) return;
                string mirror = v;
                Mirrors.BeginSingleProbe(hostOf(v));
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        ProbeSingleMirror(mirror);
                        try { grid.BeginInvoke((Action)(() => fill())); } catch { }
                    }
                    finally { Mirrors.EndProbeHost(hostOf(v)); }
                });
            };
            Action syncProbeState = () =>
            {
                bool p = Mirrors.Probing;
                probe.Enabled = !p && saveBtn.Enabled;
                probe.Text = p ? "探测中..." : "刷新探测";
            };
            Action onProbe = null;
            Action dlgRefresh = () =>
            {
                try
                {
                    if (dlg.IsDisposed || !dlg.IsHandleCreated) { Mirrors.ProbeStateChanged -= onProbe; return; }
                    dlg.BeginInvoke((Action)(() => { syncProbeState(); fill(); }));
                }
                catch { try { Mirrors.ProbeStateChanged -= onProbe; } catch { } }
            };
            onProbe = () => dlgRefresh();
            Mirrors.ProbeStateChanged += onProbe;
            dlg.FormClosed += (s, e) => Mirrors.ProbeStateChanged -= onProbe;
            syncProbeState();
            probe.Click += (s, e) =>
            {
                if (Mirrors.Probing) return;
                System.Threading.Tasks.Task.Run(() => DetectHtmlMirrors());
            };
            saveBtn.Click += (s, e) =>
            {
                var list = new List<string>();
                foreach (DataGridViewRow row in grid.Rows)
                {
                    var v = (row.Cells[1].Value ?? "").ToString().Trim();
                    if (v.Length == 0 || v == "jsdelivr") continue;
                    if (!v.Contains("://")) v = "https://" + v;
                    if (!v.EndsWith("/")) v += "/";
                    list.Add(v);
                }
                if (list.Count == 0) { MessageBox.Show(dlg, "至少填写一个代理地址", "代理列表"); return; }
                int shown = list.Count;
                var prev = new HashSet<string>(Mirrors.List, StringComparer.OrdinalIgnoreCase);
                int added = 0;
                foreach (var m in list) if (!prev.Contains(m)) added++;
                list.Add("jsdelivr");
                Mirrors.List = list.ToArray();
                Settings.Save();
                logger.Write("代理列表已更新，共 " + shown + " 个（新增 " + added + " 个），正在后台检测新增代理能力");
                dlg.Close();
                var newOnes = new List<string>();
                foreach (var m in list) if (!prev.Contains(m) && m != "jsdelivr") newOnes.Add(m);
                System.Threading.Tasks.Task.Run(() => DetectHtmlMirrors(false, newOnes));
            };
            dlg.Shown += (s, e) =>
            {
                grid.ColumnHeadersHeight = (int)Math.Round(36 * df);
                layoutButtons();
                ApplyDarkChrome(dlg.Handle, grid, Settings.Dark);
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
            UnsetGitProxyGlobal();
        }

        internal static void UnsetGitProxyGlobal()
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
                Settings.Save();
                ProxyEngine.Start(p, 0, logger);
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
            UnsetGitProxy();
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
            _chainBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            UpdateChainButton();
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
            int cy = _top.ClientSize.Height / 2;
            _chainBtn.Top = cy - _chainBtn.Height / 2;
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
            string server = "127.0.0.1:" + port.Text;
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(reg))
            {
                if (on) { k.SetValue("ProxyEnable", 1); k.SetValue("ProxyServer", server); }
                else { k.SetValue("ProxyEnable", 0); }
            }
            logger.Write(on ? "已设置系统代理" : "已取消系统代理");
        }

        internal static void SetSystemProxyGlobal(bool on)
        {
            const string reg = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(reg))
                k.SetValue("ProxyEnable", on ? 1 : 0);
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
            Action cleanup = () =>
            {
                try { MainForm.SetSystemProxyGlobal(false); } catch { }
                try { MainForm.UnsetGitProxyGlobal(); } catch { }
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => cleanup();
            Application.ThreadException += (s, e) => cleanup();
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

