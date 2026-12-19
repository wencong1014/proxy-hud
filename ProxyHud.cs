// ProxyHud —— Clash Verge / mihomo 代理状态悬浮窗
// 纯只读：只调用 mihomo 本地控制接口 + 读取 Windows 自身状态，不修改任何配置、不写注册表。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ProxyHud
{
    // ---------------------------------------------------------------- 配置
    internal sealed class Config
    {
        public string ExpectedCountry = "US";
        public int IpCheckIntervalSeconds = 600;
        public int RateIntervalMs = 1000;
        public int Opacity = 88;
        public bool EdgeDock = true;
        public bool AlertPopup = true;
        public int AlertDelaySeconds = 5;
        public string Secret = "set-your-secret";
        public string PipeName = "";

        public static Config Load(string path)
        {
            Config c = new Config();
            if (!File.Exists(path)) { c.Save(path); return c; }
            try
            {
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    try
                    {
                        switch (k)
                        {
                            case "expectedcountry": c.ExpectedCountry = v.ToUpperInvariant(); break;
                            case "ipcheckintervalseconds": c.IpCheckIntervalSeconds = int.Parse(v, CultureInfo.InvariantCulture); break;
                            case "rateintervalms": c.RateIntervalMs = int.Parse(v, CultureInfo.InvariantCulture); break;
                            case "opacity": c.Opacity = int.Parse(v, CultureInfo.InvariantCulture); break;
                            case "edgedock": c.EdgeDock = !(v == "0" || v.ToLowerInvariant() == "false"); break;
                            case "alertpopup": c.AlertPopup = (v == "1" || v.ToLowerInvariant() == "true"); break;
                            case "alertdelayseconds": c.AlertDelaySeconds = int.Parse(v, CultureInfo.InvariantCulture); break;
                            case "secret": if (v.Length > 0) c.Secret = v; break;
                            case "pipename": c.PipeName = v; break;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            if (c.RateIntervalMs < 200) c.RateIntervalMs = 200;
            if (c.RateIntervalMs > 5000) c.RateIntervalMs = 5000;
            if (c.IpCheckIntervalSeconds < 30) c.IpCheckIntervalSeconds = 30;
            if (c.Opacity < 30) c.Opacity = 30;
            if (c.Opacity > 100) c.Opacity = 100;
            if (c.AlertDelaySeconds < 1) c.AlertDelaySeconds = 1;
            if (c.AlertDelaySeconds > 60) c.AlertDelaySeconds = 60;
            return c;
        }

        public void Save(string path)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# ProxyHud 配置。改完重启程序生效。");
            sb.AppendLine("");
            sb.AppendLine("# 期望出口国家（US / JP / HK / SG ...）。留空 = 不判定国家，不做黄色告警");
            sb.AppendLine("ExpectedCountry=" + ExpectedCountry);
            sb.AppendLine("");
            sb.AppendLine("# 出口 IP 探测间隔（秒）。程序启动、切换节点、手动刷新时会额外探测一次");
            sb.AppendLine("IpCheckIntervalSeconds=" + IpCheckIntervalSeconds.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("");
            sb.AppendLine("# 速率刷新间隔（毫秒，200-5000）");
            sb.AppendLine("RateIntervalMs=" + RateIntervalMs.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("");
            sb.AppendLine("# 窗口不透明度（30-100）");
            sb.AppendLine("Opacity=" + Opacity.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("");
            sb.AppendLine("# 拖到屏幕左 / 上 / 右边缘时自动吸附，鼠标悬停展开、离开自动缩回（true / false）");
            sb.AppendLine("EdgeDock=" + (EdgeDock ? "true" : "false"));
            sb.AppendLine("");
            sb.AppendLine("# 代理状态异常时是否弹窗警告（true / false）");
            sb.AppendLine("AlertPopup=" + (AlertPopup ? "true" : "false"));
            sb.AppendLine("");
            sb.AppendLine("# 异常持续多少秒后弹窗（1-60），避免瞬时抖动误报");
            sb.AppendLine("AlertDelaySeconds=" + AlertDelaySeconds.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("");
            sb.AppendLine("# mihomo 控制接口凭据。一般不用改");
            sb.AppendLine("Secret=" + Secret);
            sb.AppendLine("");
            sb.AppendLine("# 留空 = 自动发现 \\\\.\\pipe\\verge-mihomo-*");
            sb.AppendLine("PipeName=" + PipeName);
            try { File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false)); } catch { }
        }
    }

    // ---------------------------------------------------------------- mihomo 管道 HTTP
    internal sealed class Mihomo
    {
        private string _pipe;
        private readonly string _secret;
        private readonly object _lock = new object();

        public Mihomo(string configuredPipe, string secret)
        {
            _pipe = configuredPipe == null ? "" : configuredPipe.Trim();
            _secret = secret == null ? "" : secret;
        }

        public static string Discover()
        {
            try
            {
                string root = @"\\.\pipe\";
                foreach (string f in Directory.GetFiles(root))
                {
                    string name = f.Substring(root.Length);
                    if (name.StartsWith("verge-mihomo", StringComparison.OrdinalIgnoreCase)) return name;
                }
            }
            catch { }
            return "";
        }

        public string Get(string path, int connectMs, int readMs)
        {
            string pipe;
            lock (_lock) { pipe = _pipe; }
            if (string.IsNullOrEmpty(pipe))
            {
                pipe = Discover();
                if (string.IsNullOrEmpty(pipe)) throw new InvalidOperationException("找不到 mihomo 命名管道（Verge 未运行？）");
                lock (_lock) { _pipe = pipe; }
            }
            try { return DoGet(pipe, path, connectMs, readMs); }
            catch
            {
                string p2 = Discover();
                if (!string.IsNullOrEmpty(p2) && p2 != pipe)
                {
                    lock (_lock) { _pipe = p2; }
                    return DoGet(p2, path, connectMs, readMs);
                }
                throw;
            }
        }

        private string DoGet(string pipe, string path, int connectMs, int readMs)
        {
            using (NamedPipeClientStream ps = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None))
            {
                try
                {
                    ps.Connect(connectMs);
                }
                catch (Exception ex)
                {
                    Dbg.Write("connect '" + pipe + "' len=" + pipe.Length + " ms=" + connectMs
                        + " -> " + ex.GetType().Name + " / " + ex.Message);
                    throw;
                }
                StringBuilder head = new StringBuilder();
                head.Append("GET ").Append(path).Append(" HTTP/1.0\r\n");
                head.Append("Host: localhost\r\n");
                head.Append("Authorization: Bearer ").Append(_secret).Append("\r\n");
                head.Append("Accept: application/json\r\n");
                head.Append("Connection: close\r\n\r\n");
                byte[] hb = Encoding.UTF8.GetBytes(head.ToString());
                ps.Write(hb, 0, hb.Length);
                ps.Flush();

                MemoryStream ms = new MemoryStream();
                byte[] buf = new byte[65536];
                while (true)
                {
                    System.Threading.Tasks.Task<int> t = ps.ReadAsync(buf, 0, buf.Length);
                    if (!t.Wait(readMs)) break;
                    int n = t.Result;
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                }
                byte[] all = ms.ToArray();
                int sep = IndexOfSeq(all, new byte[] { 13, 10, 13, 10 });
                string headers = sep >= 0 ? Encoding.ASCII.GetString(all, 0, sep) : "";
                int start = sep >= 0 ? sep + 4 : 0;
                byte[] body = new byte[Math.Max(0, all.Length - start)];
                if (body.Length > 0) Array.Copy(all, start, body, 0, body.Length);
                if (headers.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) body = Dechunk(body);
                return Encoding.UTF8.GetString(body).Trim();
            }
        }

        private static int IndexOfSeq(byte[] data, byte[] seq)
        {
            for (int i = 0; i + seq.Length <= data.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < seq.Length; j++) { if (data[i + j] != seq[j]) { ok = false; break; } }
                if (ok) return i;
            }
            return -1;
        }

        private static byte[] Dechunk(byte[] data)
        {
            MemoryStream outp = new MemoryStream();
            int i = 0;
            while (i < data.Length)
            {
                int lineEnd = -1;
                for (int j = i; j + 1 < data.Length; j++) { if (data[j] == 13 && data[j + 1] == 10) { lineEnd = j; break; } }
                if (lineEnd < 0) break;
                string line = Encoding.ASCII.GetString(data, i, lineEnd - i).Trim();
                int semi = line.IndexOf(';');
                if (semi >= 0) line = line.Substring(0, semi).Trim();
                int size;
                if (!int.TryParse(line, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out size)) break;
                i = lineEnd + 2;
                if (size == 0) break;
                int take = Math.Min(size, data.Length - i);
                outp.Write(data, i, take);
                i += take + 2;
            }
            return outp.ToArray();
        }
    }

    // ---------------------------------------------------------------- Windows 本机状态
    internal static class NetInfo
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_IPFORWARDROW
        {
            public int dwForwardDest;
            public int dwForwardMask;
            public int dwForwardPolicy;
            public int dwForwardNextHop;
            public int dwForwardIfIndex;
            public int dwForwardType;
            public int dwForwardProto;
            public int dwForwardAge;
            public int dwForwardNextHopAS;
            public int dwForwardMetric1;
            public int dwForwardMetric2;
            public int dwForwardMetric3;
            public int dwForwardMetric4;
            public int dwForwardMetric5;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, bool bOrder);

        // 默认路由是否被 mihomo TUN 接管（next-hop 落在 198.18.0.0/15）
        public static bool HasTunDefaultRoute()
        {
            try
            {
                int size = 0;
                GetIpForwardTable(IntPtr.Zero, ref size, false);
                if (size <= 0) return false;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    int ret = GetIpForwardTable(buf, ref size, false);
                    if (ret != 0) return false;
                    int count = Marshal.ReadInt32(buf);
                    int rowSize = Marshal.SizeOf(typeof(MIB_IPFORWARDROW));
                    long basePtr = buf.ToInt64() + 4;
                    for (int i = 0; i < count; i++)
                    {
                        MIB_IPFORWARDROW row = (MIB_IPFORWARDROW)Marshal.PtrToStructure(
                            new IntPtr(basePtr + (long)i * rowSize), typeof(MIB_IPFORWARDROW));
                        if (row.dwForwardDest == 0 && row.dwForwardMask == 0)
                        {
                            // MIB_IPFORWARDROW 的地址字段是网络字节序，必须转换
                            uint nh = (uint)System.Net.IPAddress.NetworkToHostOrder(row.dwForwardNextHop);
                            if ((nh & 0xFFFE0000u) == 0xC6120000u) return true;
                        }
                    }
                    return false;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return false; }
        }

        // 系统代理（IE / WinINET 设置，Verge 写的就是这里）
        public static bool GetSystemProxy(out string server)
        {
            server = "";
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (k == null) return false;
                    object en = k.GetValue("ProxyEnable");
                    object sv = k.GetValue("ProxyServer");
                    if (sv != null) server = sv.ToString();
                    return en != null && Convert.ToInt32(en, CultureInfo.InvariantCulture) != 0;
                }
            }
            catch { return false; }
        }
    }

    // ---------------------------------------------------------------- 调试日志
    internal static class Dbg
    {
        public static string Path;
        private static readonly object L = new object();

        private static string _last;
        private static DateTime _lastAt = DateTime.MinValue;

        public static void Write(string s)
        {
            if (string.IsNullOrEmpty(Path)) return;
            try
            {
                if (s == _last && (DateTime.UtcNow - _lastAt).TotalSeconds < 30) return;
                _last = s; _lastAt = DateTime.UtcNow;
                lock (L)
                {
                    if (File.Exists(Path))
                    {
                        FileInfo fi = new FileInfo(Path);
                        if (fi.Length > 256 * 1024) File.Delete(Path);
                    }
                    File.AppendAllText(Path,
                        DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " + s + "\r\n",
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 数据快照
    internal sealed class Snapshot
    {
        public bool ApiOk;
        public string ApiError = "";
        public double DownRate;
        public double UpRate;
        public int Conns;
        public string ChainNode = "";
        public string SelectorNode = "";
        public string Mode = "";              // mihomo 实际生效的模式：rule / global / direct
        public bool TunEnabled;
        public int MixedPort;
        public bool SysProxyOn;
        public string SysProxyServer = "";
        public bool TunRoute;
        public string ExitIp = "";
        public string ExitCountry = "";
        public string ExitCity = "";
        public DateTime ExitTime = DateTime.MinValue;
        public bool ExitOk;
        public string ExitError = "";

        public Snapshot Copy()
        {
            Snapshot s = new Snapshot();
            s.ApiOk = ApiOk; s.ApiError = ApiError;
            s.DownRate = DownRate; s.UpRate = UpRate; s.Conns = Conns;
            s.ChainNode = ChainNode; s.SelectorNode = SelectorNode; s.Mode = Mode;
            s.TunEnabled = TunEnabled; s.MixedPort = MixedPort;
            s.SysProxyOn = SysProxyOn; s.SysProxyServer = SysProxyServer;
            s.TunRoute = TunRoute;
            s.ExitIp = ExitIp; s.ExitCountry = ExitCountry; s.ExitCity = ExitCity;
            s.ExitTime = ExitTime; s.ExitOk = ExitOk; s.ExitError = ExitError;
            return s;
        }
    }

    // ---------------------------------------------------------------- 采集器
    internal sealed class Monitor : IDisposable
    {
        private readonly Config _cfg;
        private readonly Mihomo _api;
        private readonly object _lock = new object();
        private readonly Snapshot _snap = new Snapshot();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly AutoResetEvent _probeWake = new AutoResetEvent(false);
        private volatile bool _running = true;
        private Thread _fast, _slow, _geo;
        private long _lastDown, _lastUp;
        private DateTime _lastFast = DateTime.MinValue;
        private DateTime _lastProbe = DateTime.MinValue;
        private string _lastChain = "";
        // 每条连接的累计字节数（key = 连接 id），用来算出“这一秒谁在跑流量”。
        private readonly Dictionary<string, long> _connBytes = new Dictionary<string, long>(StringComparer.Ordinal);
        private bool _chainChanged;
        private bool _forceProbe;
        private int _version;

        public Monitor(Config cfg) { _cfg = cfg; _api = new Mihomo(cfg.PipeName, cfg.Secret); }

        public int Version { get { lock (_lock) { return _version; } } }
        public Snapshot Current { get { lock (_lock) { return _snap.Copy(); } } }

        public void RequestProbe()
        {
            lock (_lock) { _chainChanged = true; }
            _probeWake.Set();
        }

        public void Start()
        {
            _fast = new Thread(FastLoop); _fast.IsBackground = true; _fast.Name = "hud-fast"; _fast.Start();
            _slow = new Thread(SlowLoop); _slow.IsBackground = true; _slow.Name = "hud-slow"; _slow.Start();
            _geo = new Thread(GeoLoop); _geo.IsBackground = true; _geo.Name = "hud-geo"; _geo.Start();
        }

        public void Dispose()
        {
            _running = false;
            _probeWake.Set();
            try { if (_fast != null) _fast.Join(1500); } catch { }
            try { if (_slow != null) _slow.Join(1500); } catch { }
            try { if (_geo != null) _geo.Join(1500); } catch { }
            _probeWake.Close();
        }

        // ---- 速率 / 连接 / 实际链路节点
        private void FastLoop()
        {
            while (_running)
            {
                Stopwatch sw = Stopwatch.StartNew();
                bool apiWasOk;
                lock (_lock) { apiWasOk = _snap.ApiOk; }
                int connectMs = apiWasOk ? 2000 : 700;
                try
                {
                    string body = _api.Get("/connections", connectMs, 2000);
                    long down, up;
                    int conns;
                    string chain;
                    ParseConnections(body, out down, out up, out conns, out chain);

                    lock (_lock)
                    {
                        DateTime now = DateTime.UtcNow;
                        if (_lastFast != DateTime.MinValue && down >= _lastDown && up >= _lastUp)
                        {
                            double secs = (now - _lastFast).TotalSeconds;
                            if (secs > 0.05)
                            {
                                _snap.DownRate = (down - _lastDown) / secs;
                                _snap.UpRate = (up - _lastUp) / secs;
                            }
                        }
                        else { _snap.DownRate = 0; _snap.UpRate = 0; }

                        _lastFast = now; _lastDown = down; _lastUp = up;
                        _snap.Conns = conns;
                        _snap.ChainNode = chain;
                        _snap.ApiOk = true;
                        _snap.ApiError = "";
                        if (chain != _lastChain)
                        {
                            _lastChain = chain;
                            if (chain.Length > 0) _chainChanged = true;
                        }
                        _version++;
                    }
                }
                catch (Exception ex)
                {
                    Dbg.Write("fast: " + ex.GetType().FullName + " / " + ex.Message);
                    lock (_lock)
                    {
                        _snap.ApiOk = false;
                        _snap.ApiError = Friendly(ex);
                        _snap.DownRate = 0; _snap.UpRate = 0;
                        _snap.ChainNode = "";
                        _lastFast = DateTime.MinValue;
                        _version++;
                    }
                }
                int wait = _cfg.RateIntervalMs - (int)sw.ElapsedMilliseconds;
                if (wait < 50) wait = 50;
                Thread.Sleep(wait);
            }
        }

        // ---- 内核配置 / 选中节点 / 系统代理 / 路由（5 秒）
        private void SlowLoop()
        {
            int iter = 0;
            while (_running)
            {
                bool apiOk;
                lock (_lock) { apiOk = _snap.ApiOk; }
                if (apiOk)
                {
                    try
                    {
                        string cfgBody = _api.Get("/configs", 1500, 2000);
                        bool tun = false;
                        int port = 0;
                        string mode = "";
                        ParseConfigs(cfgBody, out tun, out port, out mode);

                        string sel = "";
                        try { sel = ParseSelector(_api.Get("/proxies", 1500, 3000), mode); }
                        catch { }

                        bool selChanged = false, modeChanged = false;
                        lock (_lock)
                        {
                            _snap.TunEnabled = tun;
                            _snap.MixedPort = port;
                            if (mode.Length > 0 && mode != _snap.Mode)
                            {
                                _snap.Mode = mode;
                                modeChanged = true;
                            }
                            if (sel.Length > 0 && sel != _snap.SelectorNode)
                            {
                                _snap.SelectorNode = sel;
                                selChanged = true;
                            }
                            if (selChanged || modeChanged)
                            {
                                // 模式或节点变化后旧的出口数据立刻失效，等新探测结果
                                _snap.ExitIp = "";
                                _snap.ExitCountry = "";
                                _snap.ExitCity = "";
                                _snap.ExitOk = false;
                                _snap.ExitTime = DateTime.MinValue;
                            }
                            _version++;
                        }
                        if (selChanged || modeChanged)
                        {
                            lock (_lock) { _forceProbe = true; }
                            _probeWake.Set();
                            Dbg.Write("state changed -> mode=" + mode + " selector=" + sel);
                        }
                    }
                    catch (Exception ex2) { Dbg.Write("slow: " + ex2.GetType().FullName + " / " + ex2.Message); }
                }

                string srv;
                bool sysOn = NetInfo.GetSystemProxy(out srv);
                bool tunRoute = NetInfo.HasTunDefaultRoute();
                lock (_lock)
                {
                    _snap.SysProxyOn = sysOn;
                    _snap.SysProxyServer = srv;
                    _snap.TunRoute = tunRoute;
                    _version++;
                }

                int waitMs = iter < 6 ? 1000 : 2000;
                iter++;
                for (int i = 0; i < waitMs / 100 && _running; i++) Thread.Sleep(100);
            }
        }

        // ---- 出口 IP（低频 + 事件触发）
        private void GeoLoop()
        {
            while (_running)
            {
                _probeWake.WaitOne(1000);
                if (!_running) break;

                bool force, selForce;
                lock (_lock) { force = _chainChanged; _chainChanged = false; selForce = _forceProbe; _forceProbe = false; }

                DateTime now = DateTime.UtcNow;
                double sinceLast = (now - _lastProbe).TotalSeconds;
                bool due = _lastProbe == DateTime.MinValue || sinceLast >= _cfg.IpCheckIntervalSeconds;
                // 连接链路变化触发的探测，最少间隔 120 秒，避免来回抖动
                bool chainDue = force && (_lastProbe == DateTime.MinValue || sinceLast >= 120);
                // 用户明确切换了节点：无视冷却，立刻重新探测出口
                if (!due && !chainDue && !selForce) continue;

                _lastProbe = now;
                Probe();
            }
        }

        private void Probe()
        {
            string ip = "", country = "", city = "", err = "";
            try
            {
                string body = HttpGet("https://ipinfo.io/json", 8000);
                ip = JsonStr(body, "ip");
                city = JsonStr(body, "city");
                country = JsonStr(body, "country");
            }
            catch (Exception ex) { err = Short(ex.Message); Dbg.Write("probe-ipinfo: " + ex.GetType().FullName + " / " + ex.Message); }

            if (ip.Length == 0)
            {
                try
                {
                    string trace = HttpGet("https://1.1.1.1/cdn-cgi/trace", 8000);
                    ip = TraceVal(trace, "ip");
                    country = TraceVal(trace, "loc");
                    city = "";
                    err = "";
                }
                catch (Exception ex2) { if (err.Length == 0) err = Short(ex2.Message); }
            }

            lock (_lock)
            {
                _snap.ExitOk = ip.Length > 0;
                _snap.ExitIp = ip;
                _snap.ExitCountry = country.ToUpperInvariant();
                _snap.ExitCity = city;
                _snap.ExitError = ip.Length > 0 ? "" : err;
                _snap.ExitTime = DateTime.UtcNow;
                _version++;
            }
        }

        private static string HttpGet(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "ProxyHud/1.0";
            req.KeepAlive = false;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        // ---- 解析
        // 节点名只认“此刻还在跑流量”的那个节点：切节点后旧连接可能还挂着，
        // 它们的历史流量不该继续霸占显示。
        private void ParseConnections(string json, out long down, out long up, out int conns, out string chain)
        {
            down = FindLong(json, "\"downloadTotal\":", 0, json.Length);
            up = FindLong(json, "\"uploadTotal\":", 0, json.Length);
            conns = 0;
            Dictionary<string, long> delta = new Dictionary<string, long>(StringComparer.Ordinal);
            Dictionary<string, long> cur = new Dictionary<string, long>(StringComparer.Ordinal);
            int idx = 0;
            int seq = 0;
            while (true)
            {
                int p = json.IndexOf("\"chains\":[", idx, StringComparison.Ordinal);
                if (p < 0) break;
                conns++;
                int q = p + 10;
                int quote = json.IndexOf('"', q);
                int end = quote >= 0 ? json.IndexOf('"', quote + 1) : -1;
                if (quote >= 0 && end > quote)
                {
                    string node = json.Substring(quote + 1, end - quote - 1);
                    if (node.Length > 0)
                    {
                        long bytes = FindLongBackward(json, "\"download\":", p) + FindLongBackward(json, "\"upload\":", p);
                        string id = FindStrBackward(json, "\"id\":\"", p);
                        if (id.Length == 0) id = "#" + seq.ToString(CultureInfo.InvariantCulture);
                        seq++;
                        long prev;
                        long d = 0;
                        if (_connBytes.TryGetValue(id, out prev) && bytes >= prev) d = bytes - prev;
                        cur[id] = bytes;
                        long acc;
                        delta.TryGetValue(node, out acc);
                        delta[node] = acc + d;
                    }
                }
                idx = q;
            }
            _connBytes.Clear();
            foreach (KeyValuePair<string, long> kv in cur) _connBytes[kv.Key] = kv.Value;

            string best = "";
            long bestVal = 0;
            foreach (KeyValuePair<string, long> kv in delta)
                if (kv.Value > bestVal) { bestVal = kv.Value; best = kv.Key; }
            // 小于 1KB/次轮询视为噪声，避免空闲时来回闪
            chain = bestVal >= 1024 ? best : "";
        }

        private static void ParseConfigs(string json, out bool tun, out int port, out string mode)
        {
            tun = false;
            port = 0;
            int t = json.IndexOf("\"tun\":{", StringComparison.Ordinal);
            if (t >= 0)
            {
                int close = json.IndexOf('}', t);
                if (close > t)
                {
                    string seg = json.Substring(t, close - t);
                    tun = seg.IndexOf("\"enable\":true", StringComparison.Ordinal) >= 0;
                }
            }
            port = (int)FindLong(json, "\"mixed-port\":", 0, json.Length);
            mode = NormalizeMode(JsonStr(json, "mode"));
        }

        private static string NormalizeMode(string s)
        {
            if (s == null) return "";
            s = s.Trim().ToLowerInvariant();
            if (s == "rule" || s == "global" || s == "direct") return s;
            return "";
        }

        private string ParseSelector(string json, string mode)
        {
            try
            {
                Dictionary<string, object> root = _json.DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) return "";
                object po;
                if (!root.TryGetValue("proxies", out po)) return "";
                Dictionary<string, object> proxies = po as Dictionary<string, object>;
                if (proxies == null) return "";

                // 全局模式下真正生效的是 GLOBAL 组的选择，不是“节点选择”。
                if (mode == "global")
                {
                    object go;
                    if (proxies.TryGetValue("GLOBAL", out go))
                    {
                        Dictionary<string, object> global = go as Dictionary<string, object>;
                        object gn;
                        if (global != null && global.TryGetValue("now", out gn) && gn != null)
                        {
                            string now = ResolveNode(proxies, gn.ToString());
                            if (now.Length > 0) return now;
                        }
                    }
                }

                string best = "";
                int bestScore = int.MinValue;
                foreach (KeyValuePair<string, object> kv in proxies)
                {
                    Dictionary<string, object> p = kv.Value as Dictionary<string, object>;
                    if (p == null) continue;
                    object tv, nv;
                    if (!p.TryGetValue("type", out tv) || tv == null || tv.ToString() != "Selector") continue;
                    string now = p.TryGetValue("now", out nv) && nv != null ? ResolveNode(proxies, nv.ToString()) : "";
                    if (now.Length == 0) continue;
                    int score = 0;
                    if (kv.Key == "节点选择") score += 100;
                    if (kv.Key.IndexOf("节点", StringComparison.Ordinal) >= 0) score += 20;
                    if (kv.Key.IndexOf("Proxy", StringComparison.OrdinalIgnoreCase) >= 0) score += 15;
                    if (kv.Key == "GLOBAL") score += 5;
                    if (now == "DIRECT" || now == "REJECT") score -= 50;
                    if (score > bestScore) { bestScore = score; best = now; }
                }
                return best;
            }
            catch { return ""; }
        }

        // 组里选中的可能还是另一个组（例如 GLOBAL -> 节点选择 -> RackNerd-Hy2），
        // 一直追到真实节点为止，别把组名当成节点名显示。
        private static string ResolveNode(Dictionary<string, object> proxies, string name)
        {
            for (int i = 0; i < 6; i++)
            {
                if (name == null || name.Length == 0) return "";
                object po;
                if (!proxies.TryGetValue(name, out po)) return name;
                Dictionary<string, object> p = po as Dictionary<string, object>;
                if (p == null) return name;
                object nv;
                if (!p.TryGetValue("now", out nv) || nv == null) return name;
                string next = nv.ToString();
                if (next.Length == 0 || next == name) return name;
                name = next;
            }
            return name;
        }

        private static long FindLong(string s, string key, int from, int to)
        {
            int p = s.IndexOf(key, from, StringComparison.Ordinal);
            if (p < 0 || p >= to) return 0;
            int i = p + key.Length;
            while (i < s.Length && (s[i] == ' ' || s[i] == '"')) i++;
            long v = 0;
            bool any = false;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                v = v * 10 + (s[i] - '0');
                any = true;
                i++;
                if (v > 900000000000000000L) break;
            }
            return any ? v : 0;
        }

        private static long FindLongBackward(string s, string key, int before)
        {
            int p = s.LastIndexOf(key, Math.Max(0, before - 1), StringComparison.Ordinal);
            if (p < 0) return 0;
            int i = p + key.Length;
            while (i < s.Length && (s[i] == ' ' || s[i] == '"')) i++;
            long v = 0;
            bool any = false;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                v = v * 10 + (s[i] - '0');
                any = true;
                i++;
                if (v > 900000000000000000L) break;
            }
            return any ? v : 0;
        }

        private static string FindStrBackward(string s, string key, int before)
        {
            if (before <= 0) return "";
            int p = s.LastIndexOf(key, before - 1, StringComparison.Ordinal);
            if (p < 0) return "";
            int i = p + key.Length;
            int e = s.IndexOf('"', i);
            if (e <= i) return "";
            return s.Substring(i, e - i);
        }

        private static string JsonStr(string json, string key)
        {
            int p = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (p < 0) return "";
            int colon = json.IndexOf(':', p);
            if (colon < 0) return "";
            int q1 = json.IndexOf('"', colon + 1);
            if (q1 < 0) return "";
            int q2 = json.IndexOf('"', q1 + 1);
            if (q2 < 0) return "";
            return json.Substring(q1 + 1, q2 - q1 - 1);
        }

        private static string TraceVal(string trace, string key)
        {
            foreach (string raw in trace.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith(key + "=", StringComparison.Ordinal)) return line.Substring(key.Length + 1).Trim();
            }
            return "";
        }

        private static string Friendly(Exception ex)
        {
            if (ex is UnauthorizedAccessException) return "权限不足：程序在低完整性目录";
            if (ex is TimeoutException) return "内核响应超时";
            string m = ex.Message == null ? "" : ex.Message;
            if (m.IndexOf("管道", StringComparison.Ordinal) >= 0) return "内核未运行（Verge 已退出？）";
            return Short(m);
        }

        private static string Short(string s)
        {
            if (s == null) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }
    }


    // ---------------------------------------------------------------- 状态判定（可单测）
    internal static class Judge
    {
        public static string Verdict(Snapshot s, string expectedCountry)
        {
            if (!s.ApiOk)
            {
                if (s.ApiError != null && s.ApiError.IndexOf("权限", StringComparison.Ordinal) >= 0) return "权限不足";
                return "内核未运行";
            }

            bool tunOn = s.TunEnabled && s.TunRoute;
            bool tunHalf = s.TunEnabled && !s.TunRoute;
            bool sysOn = s.SysProxyOn;
            bool proxyOn = tunOn || sysOn;
            string exp = expectedCountry == null ? "" : expectedCountry.Trim();
            bool modeDirect = s.Mode == "direct";

            string sel = s.SelectorNode == null ? "" : s.SelectorNode;
            bool selDirect = sel == "DIRECT" || sel == "REJECT" || sel == "REJECT-DROP";

            if (s.ExitTime != DateTime.MinValue && !s.ExitOk) return "出口异常";
            // 直连模式是内核级旁路：即使 TUN / 系统代理开着，流量也不走代理。
            if (modeDirect) return "直连模式";
            if (selDirect) return "未走代理";
            if (tunHalf) return "TUN路由缺失";
            if (proxyOn && exp.Length > 0 && s.ExitOk && s.ExitCountry.Length > 0 && s.ExitCountry != exp)
                return "出口不符(" + s.ExitCountry + ")";
            if (tunOn) return "TUN正常";
            if (sysOn) return "系统代理正常";
            return "未走代理";
        }

        // 内核真实模式的中文短名（只用于中性的模式徽标）
        public static string ModeLabel(string mode)
        {
            if (mode == "rule") return "规则";
            if (mode == "global") return "全局";
            if (mode == "direct") return "直连";
            return "";
        }

        public static bool IsRealProxy(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name != "DIRECT" && name != "REJECT" && name != "REJECT-DROP" && name != "PASS";
        }

        // 显示的节点名：以"你选中的节点"为准；
        // 只有当实际承载流量的链路是"另一个真实代理"时才加 * 提示。
        // DIRECT（国内直连规则）不应该覆盖节点名。
        public static string NodeLabel(Snapshot s)
        {
            string sel = s.SelectorNode == null ? "" : s.SelectorNode;
            string chain = s.ChainNode == null ? "" : s.ChainNode;

            if (s.ApiOk && s.Mode == "direct") return "DIRECT";
            if (sel.Length > 0)
            {
                if (IsRealProxy(chain) && chain != sel) return chain + "*";
                return sel;
            }
            if (chain.Length > 0) return chain;
            return "—";
        }

        // 哪些判定结论算“异常”，需要弹窗提醒。
        // 注意：直连模式 / 未走代理 是用户主动选择（模式直连、选择组选 DIRECT）或代理关闭，
        // 属于灰色中性状态，不算故障，不弹窗。
        public static bool IsAbnormal(string verdict)
        {
            if (string.IsNullOrEmpty(verdict)) return false;
            if (verdict == "内核未运行" || verdict == "权限不足" || verdict == "出口异常" || verdict == "TUN路由缺失") return true;
            return verdict.StartsWith("出口不符", StringComparison.Ordinal);
        }

        // 红色严重异常（内核、权限、出口探测失败）；其余异常为黄色。
        public static bool IsSevere(string verdict)
        {
            return verdict == "内核未运行" || verdict == "权限不足" || verdict == "出口异常";
        }

        public static string AlertAdvice(string verdict, string expectedCountry)
        {
            if (verdict == "内核未运行") return "请检查 Clash Verge 是否在运行，重新打开后会自动恢复。";
            if (verdict == "权限不足") return "ProxyHud 权限不足，读不到 mihomo 管道。请移到普通目录再运行。";
            if (verdict == "出口异常") return "出口探测失败，可能断网或节点故障。点「立即刷新」重测。";
            if (verdict == "TUN路由缺失") return "TUN 开着但路由未接管，流量可能没走代理。请检查 TUN 设置。";
            if (verdict != null && verdict.StartsWith("出口不符", StringComparison.Ordinal))
            {
                string exp = expectedCountry == null ? "" : expectedCountry.Trim();
                return "实际出口不是期望的 " + (exp.Length > 0 ? exp : "目标国家") + "，请切换回正确的节点或模式。";
            }
            return "请检查代理状态。";
        }
    }

    // 异常弹窗的防抖 / 去重状态机（可单测）：
    // 异常必须持续 AlertDelaySeconds 秒才弹一次；同一次异常只弹一次；恢复后才允许下一次。
    internal sealed class AlertPolicy
    {
        private string _pending = "";
        private string _alerted = "";
        private DateTime _pendingSince = DateTime.MinValue;

        public void Reset()
        {
            _pending = "";
            _alerted = "";
            _pendingSince = DateTime.MinValue;
        }

        public bool Evaluate(string verdict, DateTime nowUtc, int delaySeconds, out string alertVerdict)
        {
            alertVerdict = "";
            if (!Judge.IsAbnormal(verdict))
            {
                Reset();
                return false;
            }
            if (_alerted == verdict)
            {
                _pending = "";
                return false;
            }
            if (_pending != verdict)
            {
                _pending = verdict;
                _pendingSince = nowUtc;
            }
            if ((nowUtc - _pendingSince).TotalSeconds < delaySeconds) return false;
            _alerted = verdict;
            _pending = "";
            alertVerdict = verdict;
            return true;
        }
    }

    // ---------------------------------------------------------------- 异常警告弹窗
    internal sealed class AlertForm : Form
    {
        private const int W = 392;
        private const int H = 166;

        private static readonly Color C_BG = Color.FromArgb(255, 22, 24, 29);
        private static readonly Color C_TEXT = Color.FromArgb(255, 235, 237, 240);
        private static readonly Color C_DIM = Color.FromArgb(255, 160, 168, 180);
        private static readonly Color C_RED = Color.FromArgb(255, 239, 68, 68);
        private static readonly Color C_YELLOW = Color.FromArgb(255, 250, 204, 21);
        private static readonly Color C_GREEN = Color.FromArgb(255, 74, 222, 128);

        private readonly Action _onRetry;
        private readonly Button _btnRetry, _btnOk;
        private readonly System.Windows.Forms.Timer _recoverTimer;
        private Font _fTitle, _fBig, _fInfo, _fAdvice, _fIcon;
        private Color _accent = C_RED;
        private string _title = "";
        private string _verdict = "";
        private string _info = "";
        private string _advice = "";
        private bool _recovered;

        public AlertForm(Action onRetry)
        {
            _onRetry = onRetry;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(W, H);
            BackColor = C_BG;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            Text = "ProxyHud 警告";

            _fTitle = MakeFont("Microsoft YaHei UI", 9f, FontStyle.Bold);
            _fBig = MakeFont("Microsoft YaHei UI", 13f, FontStyle.Bold);
            _fInfo = MakeFont("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            _fAdvice = MakeFont("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            _fIcon = MakeFont("Segoe UI", 11f, FontStyle.Bold);

            _btnRetry = MakeButton("立即刷新", 200, 126, 88, 28);
            _btnRetry.Click += delegate
            {
                Hide();
                if (_onRetry != null) _onRetry();
            };
            _btnOk = MakeButton("知道了", 296, 126, 80, 28);
            _btnOk.Click += delegate { Hide(); };
            Controls.Add(_btnRetry);
            Controls.Add(_btnOk);

            _recoverTimer = new System.Windows.Forms.Timer();
            _recoverTimer.Interval = 2500;
            _recoverTimer.Tick += delegate { _recoverTimer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        private static Font MakeFont(string family, float size, FontStyle style)
        {
            try { return new Font(family, size, style, GraphicsUnit.Point); }
            catch { return new Font(FontFamily.GenericSansSerif, size, style, GraphicsUnit.Point); }
        }

        private static Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = Color.FromArgb(255, 43, 48, 58);
            b.ForeColor = C_TEXT;
            b.FlatAppearance.BorderColor = Color.FromArgb(255, 75, 84, 100);
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(255, 56, 63, 76);
            b.FlatAppearance.MouseDownBackColor = Color.FromArgb(255, 36, 41, 50);
            b.TabStop = false;
            b.Cursor = Cursors.Hand;
            try { b.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular); } catch { }
            return b;
        }

        public void ShowAlert(string verdict, Snapshot s, string expectedCountry)
        {
            _recovered = false;
            _recoverTimer.Stop();
            _accent = Judge.IsSevere(verdict) ? C_RED : C_YELLOW;
            _title = "代理状态异常";
            _verdict = verdict;
            _advice = Judge.AlertAdvice(verdict, expectedCountry);
            StringBuilder sb = new StringBuilder();
            if (s != null)
            {
                string node = Judge.NodeLabel(s);
                if (node.Length > 0 && node != "—") sb.Append("节点 ").Append(node);
                if (s.ExitOk && s.ExitCountry.Length > 0)
                {
                    if (sb.Length > 0) sb.Append("  ·  ");
                    sb.Append("出口 ").Append(s.ExitCountry);
                    if (s.ExitIp.Length > 0) sb.Append(" ").Append(s.ExitIp);
                }
                else if (!s.ExitOk && verdict == "出口异常")
                {
                    if (sb.Length > 0) sb.Append("  ·  ");
                    sb.Append("出口探测失败");
                }
            }
            _info = sb.ToString();
            _btnRetry.Visible = true;
            _btnOk.Text = "知道了";
            Invalidate();
        }

        public void ShowRecovered()
        {
            if (_recovered) return;
            _recovered = true;
            _accent = C_GREEN;
            _title = "代理状态恢复";
            _verdict = "已恢复正常";
            _info = "";
            _advice = "刚才的异常已解除，无需处理。";
            _btnRetry.Visible = false;
            _btnOk.Text = "关闭";
            _recoverTimer.Stop();
            _recoverTimer.Start();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            using (SolidBrush bg = new SolidBrush(C_BG)) g.FillRectangle(bg, ClientRectangle);
            using (SolidBrush ab = new SolidBrush(_accent)) g.FillRectangle(ab, 0, 0, Width, 3);
            using (Pen p = new Pen(Color.FromArgb(150, _accent.R, _accent.G, _accent.B), 1))
                g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);

            using (SolidBrush b = new SolidBrush(_accent))
                g.FillEllipse(b, 16, 16, 24, 24);
            if (_recovered)
            {
                using (Pen p = new Pen(C_BG, 2.4f))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    p.LineJoin = LineJoin.Round;
                    g.DrawLines(p, new Point[] { new Point(22, 28), new Point(26, 32), new Point(34, 23) });
                }
            }
            else
            {
                TextRenderer.DrawText(g, "!", _fIcon, new Rectangle(16, 16, 24, 24), C_BG,
                    TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }

            DrawLine(g, _title, _fTitle, _accent, new Rectangle(48, 12, Width - 64, 18));
            DrawLine(g, _verdict, _fBig, C_TEXT, new Rectangle(48, 30, Width - 64, 26));
            DrawLine(g, _info, _fInfo, C_DIM, new Rectangle(16, 62, Width - 32, 18));
            TextRenderer.DrawText(g, _advice, _fAdvice, new Rectangle(16, 82, Width - 32, 38), C_TEXT,
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.Top);
        }

        private static void DrawLine(Graphics g, string s, Font f, Color c, Rectangle r)
        {
            TextRenderer.DrawText(g, s, f, r, c,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis
                | TextFormatFlags.VerticalCenter);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { if (_recoverTimer != null) _recoverTimer.Dispose(); } catch { }
                try { if (_fTitle != null) _fTitle.Dispose(); } catch { }
                try { if (_fBig != null) _fBig.Dispose(); } catch { }
                try { if (_fInfo != null) _fInfo.Dispose(); } catch { }
                try { if (_fAdvice != null) _fAdvice.Dispose(); } catch { }
                try { if (_fIcon != null) _fIcon.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- 悬浮窗
    internal sealed class HudForm : Form
    {
        private const int EXPANDED_H = 106;
        private const int W = 300;
        private const int EDGE_MARGIN = 8;
        private const int DRAG_THRESHOLD = 3;
        private const int PEEL = 4;            // 贴边隐藏后留在屏幕上的细条宽度
        private const int SNAP_DIST = 28;      // 松手时距边缘多少像素内自动吸附
        private const int EDGE_POLL_MS = 80;   // 悬停检测轮询间隔
        private const int HIDE_DELAY_MS = 350; // 鼠标离开后多久缩回

        private enum DockEdge { None, Top, Left, Right }

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_SETTINGCHANGE = 0x001A;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED = 0x02E0;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
            public POINT(int x, int y) { X = x; Y = y; }
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int nValue);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        private static readonly Color C_BG = Color.FromArgb(255, 20, 22, 26);
        private static readonly Color C_TEXT = Color.FromArgb(255, 229, 231, 235);
        private static readonly Color C_DIM = Color.FromArgb(255, 122, 128, 140);
        private static readonly Color C_FAINT = Color.FromArgb(255, 74, 80, 92);
        private static readonly Color C_GREEN = Color.FromArgb(255, 74, 222, 128);
        private static readonly Color C_YELLOW = Color.FromArgb(255, 250, 204, 21);
        private static readonly Color C_RED = Color.FromArgb(255, 239, 68, 68);
        private static readonly Color C_GRAY = Color.FromArgb(255, 156, 163, 175);
        private static readonly Color C_MODE_BG = Color.FromArgb(255, 43, 50, 64);
        private static readonly Color C_MODE_TEXT = Color.FromArgb(255, 176, 186, 204);

        private readonly Config _cfg;
        private readonly Monitor _mon;
        private readonly string _dir;
        private NotifyIcon _tray;
        private ContextMenuStrip _menu;
        private ToolStripMenuItem _miEdge, _miThrough, _miTop, _miRefresh, _miDock, _miAlert;
        private readonly System.Windows.Forms.Timer _ui;
        private readonly System.Windows.Forms.Timer _iconPulse;
        private readonly System.Windows.Forms.Timer _edgePoll;

        private DockEdge _edge = DockEdge.None;
        private bool _edgeHidden;           // 已缩回，只剩细条
        private int _edgePos;               // Top 存 X；Left / Right 存 Y
        private Rectangle _edgeShown;       // 贴边时的完整位置（缩回时窗口也不移动，靠 Region 裁剪）
        private DateTime _edgeLeaveAt = DateTime.MinValue;
        private DateTime _edgeHoldUntil = DateTime.MinValue;
        private DateTime _lastTopMostAt = DateTime.MinValue;
        private bool _docked;
        private bool _dragging;
        private bool _dragMoved;
        private Point _dragOffset;
        private Point _dragStartScreen;
        private bool _boundsPending;
        private int _lastVersion = -1;
        private Color _lastIconColor = Color.Empty;
        private bool _clickThrough;
        private string _lastStatusLine = "";
        private readonly AlertPolicy _alertPolicy = new AlertPolicy();
        private AlertForm _alertForm;

        private Font _fNode, _fBadge, _fMode, _fRate, _fSmall, _fTiny;

        public HudForm(Config cfg, Monitor mon, string dir)
        {
            _cfg = cfg;
            _mon = mon;
            _dir = dir;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = C_BG;
            DoubleBuffered = true;
            MinimumSize = new Size(W, EXPANDED_H);
            MaximumSize = new Size(W, EXPANDED_H);
            Height = EXPANDED_H;
            try { Opacity = _cfg.Opacity / 100.0; } catch { }
            Text = "ProxyHud";

            _fNode = MakeFont("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _fBadge = MakeFont("Consolas", 8f, FontStyle.Bold);
            _fMode = MakeFont("Microsoft YaHei UI", 8f, FontStyle.Bold);
            _fRate = MakeFont("Consolas", 10f, FontStyle.Bold);
            _fSmall = MakeFont("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            _fTiny = MakeFont("Microsoft YaHei UI", 8f, FontStyle.Regular);

            LoadLayout();
            UpdateShape();
            SaveLayout();
            BuildMenu();
            BuildTray();

            _ui = new System.Windows.Forms.Timer();
            _ui.Interval = 250;
            _ui.Tick += delegate { UiTick(); };
            _ui.Start();

            _iconPulse = new System.Windows.Forms.Timer();
            _iconPulse.Interval = 2000;
            _iconPulse.Tick += delegate { UpdateTrayText(); EnsureTopMost(); };
            _iconPulse.Start();

            _edgePoll = new System.Windows.Forms.Timer();
            _edgePoll.Interval = EDGE_POLL_MS;
            _edgePoll.Tick += delegate { EdgeTick(); };
            _edgePoll.Start();
        }

        private static Font MakeFont(string family, float size, FontStyle style)
        {
            try { return new Font(family, size, style, GraphicsUnit.Point); }
            catch { return new Font(FontFamily.GenericSansSerif, size, style, GraphicsUnit.Point); }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW;   // 不出现在 Alt-Tab
                return cp;
            }
        }

        // ---------------- 布局记忆
        private static DockEdge ParseEdge(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            if (v == "top") return DockEdge.Top;
            if (v == "left") return DockEdge.Left;
            if (v == "right") return DockEdge.Right;
            return DockEdge.None;
        }

        private static string EdgeName(DockEdge e)
        {
            if (e == DockEdge.Top) return "top";
            if (e == DockEdge.Left) return "left";
            if (e == DockEdge.Right) return "right";
            return "";
        }

        private static int ClampInt(int v, int lo, int hi)
        {
            if (hi < lo) hi = lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        private void LoadLayout()
        {
            Rectangle wa0 = Screen.PrimaryScreen.WorkingArea;
            Point def = new Point(wa0.Right - W - 16, wa0.Top + 16);
            Point loc = def;
            DockEdge edge = DockEdge.None;
            int edgePos = 0;
            string p = Path.Combine(_dir, "layout.ini");
            if (File.Exists(p))
            {
                try
                {
                    foreach (string raw in File.ReadAllLines(p))
                    {
                        string line = raw.Trim();
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                        string v = line.Substring(eq + 1).Trim();
                        if (k == "x") loc.X = int.Parse(v, CultureInfo.InvariantCulture);
                        else if (k == "y") loc.Y = int.Parse(v, CultureInfo.InvariantCulture);
                        else if (k == "edge") edge = ParseEdge(v);
                        else if (k == "edgepos") edgePos = int.Parse(v, CultureInfo.InvariantCulture);
                        else if (k == "dock") _docked = (v.ToLowerInvariant() == "bottom-right");
                    }
                }
                catch { loc = def; edge = DockEdge.None; }
            }
            if (!_cfg.EdgeDock) edge = DockEdge.None;

            bool visible = false;
            foreach (Screen sc in Screen.AllScreens)
                if (sc.WorkingArea.IntersectsWith(new Rectangle(loc, new Size(80, 24)))) visible = true;

            if (edge != DockEdge.None && visible)
            {
                Screen sc = null;
                foreach (Screen s in Screen.AllScreens)
                    if (s.Bounds.Contains(loc.X + W / 2, loc.Y + EXPANDED_H / 2)) { sc = s; break; }
                if (sc == null) sc = Screen.FromPoint(loc);
                Rectangle wa = sc.WorkingArea;
                _edge = edge;
                _docked = false;
                if (edge == DockEdge.Top) _edgePos = ClampInt(edgePos, wa.Left, Math.Max(wa.Left, wa.Right - W));
                else _edgePos = ClampInt(edgePos, wa.Top, Math.Max(wa.Top, wa.Bottom - EXPANDED_H));
                _edgeShown = EdgeShownRect(wa, _edge, _edgePos);
                _edgeHidden = false;
                Location = _edgeShown.Location;
                // 启动后先完整显示一小会儿，鼠标不在上面再缩回
                _edgeHoldUntil = DateTime.UtcNow.AddMilliseconds(1500);
            }
            else
            {
                if (!visible) loc = def;
                Location = loc;
                _edge = DockEdge.None;
            }
        }

        private void SaveLayout()
        {
            try
            {
                bool edgeOn = _edge != DockEdge.None;
                Point shown = (edgeOn && _edgeShown.Width > 0) ? _edgeShown.Location : Location;
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("x=" + shown.X.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("y=" + shown.Y.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("edge=" + EdgeName(_edge));
                sb.AppendLine("edgepos=" + (edgeOn ? _edgePos : 0).ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("dock=" + (_docked ? "bottom-right" : ""));
                File.WriteAllText(Path.Combine(_dir, "layout.ini"), sb.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        // ---------------- 工作区边界与停靠
        // 窗口只能停在每个显示器的工作区（任务栏之外）里，并留一点缝。
        private Point ClampPoint(Point p, Rectangle wa)
        {
            int x = Math.Max(wa.Left + EDGE_MARGIN, Math.Min(p.X, wa.Right - Width - EDGE_MARGIN));
            int y = Math.Max(wa.Top + EDGE_MARGIN, Math.Min(p.Y, wa.Bottom - Height - EDGE_MARGIN));
            return new Point(x, y);
        }

        private void ConstrainToWorkArea()
        {
            ConstrainToWorkArea(null);
        }

        private void ConstrainToWorkArea(Screen screen)
        {
            if (IsDisposed) return;
            if (_edge != DockEdge.None)
            {
                if (screen == null) screen = Screen.FromRectangle(_edgeShown);
                if (screen == null) screen = Screen.PrimaryScreen;
                Rectangle edgeWa = screen.WorkingArea;
                if (_edge == DockEdge.Top) _edgePos = ClampInt(_edgePos, edgeWa.Left, Math.Max(edgeWa.Left, edgeWa.Right - W));
                else _edgePos = ClampInt(_edgePos, edgeWa.Top, Math.Max(edgeWa.Top, edgeWa.Bottom - EXPANDED_H));
                _edgeShown = EdgeShownRect(edgeWa, _edge, _edgePos);
                // 缩回时窗口也不移出屏幕，只靠 Region 裁剪，双屏交界处不会漏到另一块屏
                Location = _edgeShown.Location;
                return;
            }
            if (screen == null) screen = Screen.FromRectangle(Bounds);
            Rectangle wa = screen.WorkingArea;
            if (_docked)
            {
                // 停靠到任务栏上方：始终贴在工作区右下角。
                Location = new Point(wa.Right - Width - EDGE_MARGIN, wa.Bottom - Height - EDGE_MARGIN);
            }
            else
            {
                Location = ClampPoint(Location, wa);
            }
        }

        private static Rectangle EdgeShownRect(Rectangle wa, DockEdge e, int pos)
        {
            if (e == DockEdge.Top) return new Rectangle(pos, wa.Top, W, EXPANDED_H);
            if (e == DockEdge.Left) return new Rectangle(wa.Left, pos, W, EXPANDED_H);
            return new Rectangle(wa.Right - W, pos, W, EXPANDED_H);
        }

        // 缩回时窗口留在原地，Region 只保留贴边那侧的 PEEL 像素细条；
        // 不能把窗口移出屏幕，否则在双屏交界处会整块漏到相邻显示器上。
        private Rectangle EdgeSliverRect()
        {
            if (_edge == DockEdge.Top) return new Rectangle(0, 0, W, PEEL);
            if (_edge == DockEdge.Left) return new Rectangle(0, 0, PEEL, EXPANDED_H);
            return new Rectangle(W - PEEL, 0, PEEL, EXPANDED_H);
        }

        // 缩回时鼠标进入这个区域就展开（细条 + 内外一点容差，双屏交界处两边都能触发）
        private static Rectangle EdgeTriggerRect(Rectangle wa, DockEdge e, int pos)
        {
            Rectangle r = EdgeShownRect(wa, e, pos);
            if (e == DockEdge.Top) return new Rectangle(r.X - 6, wa.Top - 4, W + 12, PEEL + 10);
            if (e == DockEdge.Left) return new Rectangle(wa.Left - 4, r.Y - 6, PEEL + 12, EXPANDED_H + 12);
            return new Rectangle(wa.Right - PEEL - 8, r.Y - 6, PEEL + 12, EXPANDED_H + 12);
        }

        // 缩回后的 4px 细条用完全不透明显示，避免低不透明度设置下细条看不清
        private void ApplyEdgeOpacity(bool hiddenSliver)
        {
            try { Opacity = hiddenSliver ? 1.0 : _cfg.Opacity / 100.0; } catch { }
        }

        private Screen EdgeScreen()
        {
            Screen sc = Screen.FromRectangle(_edgeShown);
            return sc ?? Screen.PrimaryScreen;
        }

        private void SetDocked(bool on, bool save)
        {
            if (on) ClearEdge();
            _docked = on;
            if (_miDock != null) _miDock.Checked = on;
            ConstrainToWorkArea();
            UpdateShape();
            Invalidate();
            if (save) SaveLayout();
        }

        private void ToggleEdgeDock()
        {
            _cfg.EdgeDock = !_cfg.EdgeDock;
            if (_miEdge != null) _miEdge.Checked = _cfg.EdgeDock;
            if (!_cfg.EdgeDock)
            {
                ClearEdge();
                SaveLayout();
            }
            else
            {
                TrySnapEdge();
            }
        }

        // 取消贴边状态：窗口本来就在屏幕内，恢复完整形状即可
        private void ClearEdge()
        {
            if (_edge == DockEdge.None) return;
            _edge = DockEdge.None;
            _edgeHidden = false;
            _edgeShown = Rectangle.Empty;
            _edgeLeaveAt = DateTime.MinValue;
            _edgeHoldUntil = DateTime.MinValue;
            ApplyEdgeOpacity(false);
            UpdateShape();
            Invalidate();
        }

        // 拖动松手：离上 / 左 / 右工作区边缘够近就吸附
        private void TrySnapEdge()
        {
            if (!_cfg.EdgeDock) { SaveLayout(); return; }
            Screen sc = Screen.FromRectangle(Bounds);
            if (sc == null) sc = Screen.PrimaryScreen;
            Rectangle wa = sc.WorkingArea;
            int dTop = Math.Abs(Top - wa.Top);
            int dLeft = Math.Abs(Left - wa.Left);
            int dRight = Math.Abs(Right - wa.Right);
            DockEdge best = DockEdge.None;
            int bestD = SNAP_DIST + 1;
            if (dTop < bestD) { bestD = dTop; best = DockEdge.Top; }
            if (dLeft < bestD) { bestD = dLeft; best = DockEdge.Left; }
            if (dRight < bestD) { bestD = dRight; best = DockEdge.Right; }
            if (best == DockEdge.None)
            {
                SaveLayout();
                return;
            }
            if (_docked)
            {
                _docked = false;
                if (_miDock != null) _miDock.Checked = false;
            }
            _edge = best;
            if (best == DockEdge.Top) _edgePos = ClampInt(Left, wa.Left, Math.Max(wa.Left, wa.Right - W));
            else _edgePos = ClampInt(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - EXPANDED_H));
            _edgeHidden = false;
            _edgeShown = EdgeShownRect(wa, best, _edgePos);
            Location = _edgeShown.Location;
            _edgeLeaveAt = DateTime.MinValue;
            _edgeHoldUntil = DateTime.MinValue;
            ApplyEdgeOpacity(false);
            UpdateShape();
            Invalidate();
            _lastTopMostAt = DateTime.UtcNow;
            AssertTopMost();
            SaveLayout();
            Dbg.Write("edge dock: " + EdgeName(best));
        }

        // 缩回 / 展开：窗口不动，只切换 Region（细条 ↔ 完整窗口）
        private void SetEdgeHidden(bool hidden)
        {
            if (_edge == DockEdge.None || _edgeHidden == hidden) return;
            _edgeHidden = hidden;
            _edgeLeaveAt = DateTime.MinValue;
            ApplyEdgeOpacity(hidden);
            UpdateShape();
            Invalidate();
            if (!hidden)
            {
                _lastTopMostAt = DateTime.UtcNow;
                AssertTopMost();
            }
        }

        // ---------------- 置顶保护
        // TopMost 只能保证在普通窗口之上；别的“始终置顶”窗口、任务管理器、播放器等
        // 仍然可能压在上面。贴边时定期检查可见区域，被压住就重新置顶，不抢焦点。
        private void EnsureTopMost()
        {
            if (!TopMost || !Visible || !IsHandleCreated || IsDisposed) return;
            if (_edge == DockEdge.None || _dragging) return;
            if (_menu != null && _menu.Visible) return;
            if (_alertForm != null && !_alertForm.IsDisposed && _alertForm.Visible) return;
            if ((DateTime.UtcNow - _lastTopMostAt).TotalMilliseconds < 1200) return;
            bool covered = _clickThrough || IsCoveredByOther();
            if (!covered) return;
            _lastTopMostAt = DateTime.UtcNow;
            AssertTopMost();
        }

        private bool IsCoveredByOther()
        {
            if (_edgeHidden)
            {
                Rectangle sl = EdgeSliverRect();
                Point p = new Point(Left + sl.Left + sl.Width / 2, Top + sl.Top + sl.Height / 2);
                return WindowFromPoint(new POINT(p.X, p.Y)) != Handle;
            }
            int[] xs = { 10, Width / 2, Width - 10 };
            int[] ys = { 10, Height / 2, Height - 10 };
            for (int i = 0; i < xs.Length; i++)
                for (int j = 0; j < ys.Length; j++)
                    if (WindowFromPoint(new POINT(Left + xs[i], Top + ys[j])) != Handle) return true;
            return false;
        }

        private void AssertTopMost()
        {
            if (!TopMost || !IsHandleCreated || IsDisposed) return;
            try { SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }
            catch { }
        }

        // 悬停检测：缩回时等鼠标进细条；展开时等鼠标离开（右键菜单打开 / 拖动中不缩回）
        private void EdgeTick()
        {
            if (!_cfg.EdgeDock || _edge == DockEdge.None || _dragging) return;
            Screen sc = EdgeScreen();
            if (sc == null) return;
            Rectangle wa = sc.WorkingArea;
            Rectangle trigger = EdgeTriggerRect(wa, _edge, _edgePos);
            Point c = Cursor.Position;

            if (_edgeHidden)
            {
                if (trigger.Contains(c)) SetEdgeHidden(false);
                return;
            }
            if (_menu != null && _menu.Visible) { _edgeLeaveAt = DateTime.MinValue; return; }
            if (Bounds.Contains(c) || trigger.Contains(c)) { _edgeLeaveAt = DateTime.MinValue; return; }
            if (_edgeHoldUntil > DateTime.UtcNow) { _edgeLeaveAt = DateTime.MinValue; return; }
            if (_edgeLeaveAt == DateTime.MinValue) { _edgeLeaveAt = DateTime.UtcNow; return; }
            if ((DateTime.UtcNow - _edgeLeaveAt).TotalMilliseconds >= HIDE_DELAY_MS) SetEdgeHidden(true);
        }

        // 托盘左键：贴边缩回时展开并停 4 秒，免得鼠标一离开又立刻缩回
        private void ShowHudFromTray()
        {
            if (_edge == DockEdge.None) return;
            _edgeHoldUntil = DateTime.UtcNow.AddSeconds(4);
            _edgeLeaveAt = DateTime.MinValue;
            if (_edgeHidden) SetEdgeHidden(false);
            _lastTopMostAt = DateTime.UtcNow;
            AssertTopMost();
        }

        // 任务栏位置/大小、分辨率、DPI 变化后重新贴边或钳制。
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_SETTINGCHANGE || m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_DPICHANGED)
                ScheduleConstrain();
        }

        private void ScheduleConstrain()
        {
            if (_boundsPending || IsDisposed || !IsHandleCreated) return;
            _boundsPending = true;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    _boundsPending = false;
                    if (IsDisposed) return;
                    int oldX = Left, oldY = Top;
                    ConstrainToWorkArea();
                    if (Left != oldX || Top != oldY) SaveLayout();
                });
            }
            catch { _boundsPending = false; }
        }

        // ---------------- 圆角
        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath gp = new GraphicsPath();
            if (radius <= 0) { gp.AddRectangle(r); return gp; }
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        private void UpdateShape()
        {
            if (_edge != DockEdge.None && _edgeHidden)
            {
                // 缩回：只保留细条区域，其余部分不绘制也不接收鼠标
                using (GraphicsPath gp = new GraphicsPath())
                {
                    gp.AddRectangle(EdgeSliverRect());
                    Region oldSliver = Region;
                    Region = new Region(gp);
                    if (oldSliver != null) oldSliver.Dispose();
                }
                return;
            }
            // 贴边时为直角（紧贴屏幕边缘），自由放置时圆角
            int radius = _edge != DockEdge.None ? 0 : 11;
            using (GraphicsPath gp = RoundRect(new Rectangle(0, 0, Width, Height), radius))
            {
                Region old = Region;
                Region = new Region(gp);
                if (old != null) old.Dispose();
            }
        }

        // ---------------- 托盘
        private void BuildTray()
        {
            _tray = new NotifyIcon();
            _tray.Icon = MakeIcon(C_GRAY);
            _tray.Text = "ProxyHud";
            _tray.Visible = true;
            _tray.ContextMenuStrip = _menu;
            _tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (!Visible) { Show(); return; }
                ShowHudFromTray();
            };
        }

        private Icon MakeIcon(Color c)
        {
            using (Bitmap bmp = new Bitmap(16, 16))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(90, c.R, c.G, c.B)))
                        g.FillEllipse(b, 1, 1, 14, 14);
                    using (SolidBrush b = new SolidBrush(c))
                        g.FillEllipse(b, 4, 4, 8, 8);
                }
                IntPtr h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { DestroyIcon(h); }
            }
        }

        private void BuildMenu()
        {
            _menu = new ContextMenuStrip();
            _menu.Font = MakeFont("Microsoft YaHei UI", 9f, FontStyle.Regular);

            _miEdge = new ToolStripMenuItem("贴边自动隐藏（悬停展开）", null, delegate { ToggleEdgeDock(); });
            _miEdge.Checked = _cfg.EdgeDock;
            _miRefresh = new ToolStripMenuItem("立即刷新出口 IP", null, delegate { _mon.RequestProbe(); });
            _miAlert = new ToolStripMenuItem("异常时弹窗警告", null, delegate
            {
                _cfg.AlertPopup = !_cfg.AlertPopup;
                _miAlert.Checked = _cfg.AlertPopup;
                if (!_cfg.AlertPopup)
                {
                    _alertPolicy.Reset();
                    if (_alertForm != null) _alertForm.Hide();
                }
            });
            _miAlert.Checked = _cfg.AlertPopup;
            _miThrough = new ToolStripMenuItem("鼠标穿透（点不到窗口）", null, delegate
            {
                SetClickThrough(!_clickThrough);
            });
            _miTop = new ToolStripMenuItem("始终置顶", null, delegate { TopMost = !TopMost; _miTop.Checked = TopMost; });
            _miTop.Checked = true;
            _miDock = new ToolStripMenuItem("停靠到任务栏上方", null, delegate
            {
                SetDocked(!_docked, true);
            });
            _miDock.Checked = _docked;

            ToolStripMenuItem miCfg = new ToolStripMenuItem("打开 config.txt", null, delegate
            {
                try { Process.Start("notepad.exe", "\"" + Path.Combine(_dir, "config.txt") + "\""); } catch { }
            });
            ToolStripMenuItem miDir = new ToolStripMenuItem("打开所在文件夹", null, delegate
            {
                try { Process.Start("explorer.exe", "\"" + _dir + "\""); } catch { }
            });
            ToolStripMenuItem miExit = new ToolStripMenuItem("退出", null, delegate { Close(); });

            _menu.Items.Add(_miEdge);
            _menu.Items.Add(_miRefresh);
            _menu.Items.Add(_miAlert);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_miTop);
            _menu.Items.Add(_miDock);
            _menu.Items.Add(_miThrough);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miCfg);
            _menu.Items.Add(miDir);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(miExit);
        }

        private void SetClickThrough(bool on)
        {
            _clickThrough = on;
            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            if (on) ex |= WS_EX_TRANSPARENT | WS_EX_LAYERED;
            else ex &= ~WS_EX_TRANSPARENT;
            SetWindowLong(Handle, GWL_EXSTYLE, ex);
            if (_miThrough != null) _miThrough.Checked = on;
        }

        private void UpdateTrayText()
        {
            Snapshot s = _mon.Current;
            Color dot;
            string badge;
            Resolve(s, out dot, out badge);
            if (dot != _lastIconColor)
            {
                _lastIconColor = dot;
                Icon old = _tray.Icon;
                _tray.Icon = MakeIcon(dot);
                if (old != null) old.Dispose();
            }
            string text = TooltipText(s);
            _tray.Text = text;

            // 状态文字或出口信息变化时记一行日志，便于日后排查
            string sig = Verdict(s) + "|" + (s.ExitOk ? s.ExitCountry + s.ExitIp : "?");
            if (sig != _lastStatusLine)
            {
                _lastStatusLine = sig;
                Dbg.Write("tip(" + text.Length + "): " + text);
            }
        }

        // 判定结论（托盘 tooltip 主文案）——和圆点颜色一一对应
        private string Verdict(Snapshot s)
        {
            return Judge.Verdict(s, _cfg.ExpectedCountry);
        }



        // 托盘 tooltip：Windows 限制 63 字符，按 状态 > 节点+速率 > 出口IP 的优先级拼装
        private string TooltipText(Snapshot s)
        {
            string v = Verdict(s);
            if (!s.ApiOk) return v;
            string mode = Judge.ModeLabel(s.Mode);
            string head = v;
            if (mode.Length > 0 && v != "直连模式") head = mode + "·" + v;
            if (s.SysProxyOn && (v == "TUN正常" || v == "TUN路由缺失")) head += "·系统代理开";

            string body = NodeLabel(s) + " ↓" + FmtShort(s.DownRate) + " ↑" + FmtShort(s.UpRate);
            string exit = (s.ExitOk && s.ExitIp.Length > 0) ? s.ExitCountry + " " + s.ExitIp : "";

            string t = head;
            if ((t + " | " + body).Length <= 63) t += " | " + body;
            if (exit.Length > 0 && (t + " | " + exit).Length <= 63) t += " | " + exit;
            if (t.Length > 63) t = t.Substring(0, 63);
            return t;
        }

        // ---------------- 状态判定
        private void Resolve(Snapshot s, out Color dot, out string badge)
        {
            string v = Verdict(s);
            badge = v;
            if (v == "TUN正常" || v == "系统代理正常") dot = C_GREEN;
            else if (v == "直连模式" || v == "未走代理") dot = C_GRAY;
            else if (v.StartsWith("出口不符", StringComparison.Ordinal) || v == "TUN路由缺失") dot = C_YELLOW;
            else dot = C_RED;
        }

        private static string NodeLabel(Snapshot s)
        {
            return Judge.NodeLabel(s);
        }

        // ---------------- 格式化
        private static string FmtRate(double bps)
        {
            if (bps < 0) bps = 0;
            if (bps >= 1048576) return string.Format(CultureInfo.InvariantCulture, "{0:0.00} MB/s", bps / 1048576.0);
            if (bps >= 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0} KB/s", bps / 1024.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:0} B/s", bps);
        }

        private static string FmtShort(double bps)
        {
            if (bps < 0) bps = 0;
            if (bps >= 1048576) return string.Format(CultureInfo.InvariantCulture, "{0:0.0}M", bps / 1048576.0);
            if (bps >= 1024) return string.Format(CultureInfo.InvariantCulture, "{0:0}K", bps / 1024.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:0}B", bps);
        }

        private static string AgeText(DateTime t)
        {
            if (t == DateTime.MinValue) return "";
            double sec = (DateTime.UtcNow - t).TotalSeconds;
            if (sec < 60) return string.Format(CultureInfo.InvariantCulture, "{0:0}s", sec);
            if (sec < 3600) return string.Format(CultureInfo.InvariantCulture, "{0:0}m", sec / 60);
            return string.Format(CultureInfo.InvariantCulture, "{0:0}h", sec / 3600);
        }

        // ---------------- 刷新
        private void UiTick()
        {
            int v = _mon.Version;
            if (v != _lastVersion)
            {
                _lastVersion = v;
                Invalidate();
            }
            CheckAlert();
        }

        // 判定为异常并稳定持续 AlertDelaySeconds 后，弹一次置顶警告窗。
        private void CheckAlert()
        {
            Snapshot s = _mon.Current;
            string verdict = Verdict(s);
            if (!_cfg.AlertPopup)
            {
                _alertPolicy.Reset();
                return;
            }
            string alertVerdict;
            if (_alertPolicy.Evaluate(verdict, DateTime.UtcNow, _cfg.AlertDelaySeconds, out alertVerdict))
            {
                Dbg.Write("alert: " + alertVerdict);
                ShowAlert(alertVerdict, s);
            }
            else if (!Judge.IsAbnormal(verdict) && _alertForm != null && _alertForm.Visible)
            {
                _alertForm.ShowRecovered();
            }
        }

        private void ShowAlert(string verdict, Snapshot s)
        {
            if (_alertForm == null)
                _alertForm = new AlertForm(delegate { _mon.RequestProbe(); });
            _alertForm.ShowAlert(verdict, s, _cfg.ExpectedCountry);

            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int x = wa.Right - _alertForm.Width - 16;
            int y = wa.Bottom - _alertForm.Height - 16;
            Rectangle target = new Rectangle(x, y, _alertForm.Width, _alertForm.Height);
            if (target.IntersectsWith(Bounds))
            {
                // 避开悬浮窗：优先放到悬浮窗下方，放不下就放到上方。
                int below = Bottom + 12;
                if (below + _alertForm.Height <= wa.Bottom - 8) y = below;
                else y = Top - _alertForm.Height - 12;
                if (y < wa.Top + 8) y = wa.Top + 8;
            }
            _alertForm.Location = new Point(x, y);
            if (!_alertForm.Visible) _alertForm.Show();
            else _alertForm.BringToFront();
            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        }

        // ---------------- 绘制
        private static void DrawT(Graphics g, string s, Font f, Color c, Rectangle r, StringAlignment align)
        {
            TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine
                | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            if (align == StringAlignment.Far) flags |= TextFormatFlags.Right;
            else if (align == StringAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
            TextRenderer.DrawText(g, s, f, r, c, flags);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Snapshot s = _mon.Current;
            Color dot;
            string badge;
            Resolve(s, out dot, out badge);

            // 贴边缩回时只在屏幕边缘露出 PEEL 像素宽的细条，用状态色显示，方便发现
            if (_edge != DockEdge.None && _edgeHidden)
            {
                using (SolidBrush b = new SolidBrush(dot)) g.FillRectangle(b, ClientRectangle);
                return;
            }

            using (SolidBrush bg = new SolidBrush(C_BG)) g.FillRectangle(bg, ClientRectangle);

            // 顶部一条极细的状态色线
            using (SolidBrush b = new SolidBrush(Color.FromArgb(150, dot.R, dot.G, dot.B)))
                g.FillRectangle(b, 0, 0, Width, 1);

            // 圆点
            using (SolidBrush b = new SolidBrush(dot))
                g.FillEllipse(b, 12, 13, 8, 8);

            // 第一行：节点 + 模式 + TUN / SYS 徽标
            DrawT(g, NodeLabel(s), _fNode, C_TEXT, new Rectangle(26, 6, 132, 22), StringAlignment.Near);
            string modeText = s.ApiOk ? Judge.ModeLabel(s.Mode) : "";
            if (modeText.Length > 0)
            {
                Rectangle pill = new Rectangle(162, 8, 38, 18);
                using (GraphicsPath gp = RoundRect(pill, 5))
                using (SolidBrush b = new SolidBrush(C_MODE_BG))
                    g.FillPath(b, gp);
                DrawT(g, modeText, _fMode, C_MODE_TEXT, new Rectangle(162, 6, 38, 22), StringAlignment.Center);
            }
            DrawT(g, "TUN", _fBadge, s.TunEnabled ? (s.TunRoute ? C_GREEN : C_YELLOW) : C_FAINT,
                new Rectangle(206, 6, 34, 22), StringAlignment.Far);
            DrawT(g, "SYS", _fBadge, s.SysProxyOn ? C_GREEN : C_FAINT,
                new Rectangle(246, 6, 42, 22), StringAlignment.Far);

            // 第二行：速率 + 连接数
            string down = "↓ " + FmtRate(s.DownRate);
            string up = "↑ " + FmtRate(s.UpRate);
            DrawT(g, down, _fRate, s.ApiOk ? C_GREEN : C_FAINT, new Rectangle(12, 28, 120, 20), StringAlignment.Near);
            DrawT(g, up, _fRate, s.ApiOk ? Color.FromArgb(255, 96, 165, 250) : C_FAINT,
                new Rectangle(132, 28, 118, 20), StringAlignment.Near);
            DrawT(g, "c " + s.Conns.ToString(CultureInfo.InvariantCulture), _fTiny, C_DIM,
                new Rectangle(250, 28, 38, 20), StringAlignment.Far);

            // 第三行：出口 IP
            Color exitColor = C_DIM;
            string exitText;
            if (!s.ApiOk)
            {
                exitText = s.ApiError.Length > 0 ? s.ApiError : "内核不可达";
                exitColor = C_RED;
            }
            else if (s.ExitTime == DateTime.MinValue)
            {
                exitText = "出口探测中…";
            }
            else if (!s.ExitOk)
            {
                exitText = "出口探测失败" + (s.ExitError.Length > 0 ? " · " + s.ExitError : "");
                exitColor = C_RED;
            }
            else
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(s.ExitCountry);
                if (s.ExitCountry.Length > 0) sb.Append(" · ");
                sb.Append(s.ExitIp);
                if (s.ExitCity.Length > 0) sb.Append(" · ").Append(s.ExitCity);
                exitText = sb.ToString();
                if (s.Mode != "direct" && _cfg.ExpectedCountry.Length > 0 && s.ExitCountry.Length > 0
                    && s.ExitCountry != _cfg.ExpectedCountry) exitColor = C_YELLOW;
                else exitColor = C_TEXT;
            }
            DrawT(g, exitText, _fSmall, exitColor, new Rectangle(12, 50, 244, 20), StringAlignment.Near);
            DrawT(g, AgeText(s.ExitTime), _fTiny, C_FAINT, new Rectangle(258, 50, 30, 20), StringAlignment.Far);

            // 第四行：系统代理 + TUN 路由
            Color sysColor = s.SysProxyOn ? C_GREEN : C_FAINT;
            string sysText;
            if (s.SysProxyOn)
                sysText = "系统代理 " + (s.SysProxyServer.Length > 0 ? s.SysProxyServer : "已开");
            else
                sysText = "系统代理 关闭";
            DrawT(g, sysText, _fTiny, sysColor, new Rectangle(12, 72, 170, 20), StringAlignment.Near);

            DrawT(g, Verdict(s), _fTiny, dot, new Rectangle(170, 72, 118, 20), StringAlignment.Far);
        }

        // ---------------- 交互
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                Point mouseScreen = PointToScreen(e.Location);
                if (_edge != DockEdge.None && _edgeHidden)
                {
                    // 在细条上按下：先恢复完整窗口，窗口位置本身不变
                    SetEdgeHidden(false);
                }
                _dragging = true;
                _dragMoved = false;
                _dragOffset = new Point(mouseScreen.X - Left, mouseScreen.Y - Top);
                _dragStartScreen = mouseScreen;
            }
            else if (e.Button == MouseButtons.Right)
            {
                _menu.Show(this, e.Location);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            Point p = PointToScreen(new Point(e.X, e.Y));
            if (!_dragMoved)
            {
                if (Math.Abs(p.X - _dragStartScreen.X) < DRAG_THRESHOLD
                    && Math.Abs(p.Y - _dragStartScreen.Y) < DRAG_THRESHOLD) return;
                _dragMoved = true;
                // 手动拖动 = 离开贴边 / 停靠，之后按自由位置记忆。
                if (_edge != DockEdge.None) ClearEdge();
                if (_docked)
                {
                    _docked = false;
                    if (_miDock != null) _miDock.Checked = false;
                }
            }
            Point target = new Point(p.X - _dragOffset.X, p.Y - _dragOffset.Y);
            Location = ClampPoint(target, Screen.FromPoint(p).WorkingArea);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                if (_dragMoved)
                {
                    _dragMoved = false;
                    if (_cfg.EdgeDock) TrySnapEdge();
                    else SaveLayout();
                }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveLayout();
            try { _ui.Stop(); _iconPulse.Stop(); } catch { }
            try { if (_edgePoll != null) { _edgePoll.Stop(); _edgePoll.Dispose(); } } catch { }
            try { if (_alertForm != null && !_alertForm.IsDisposed) _alertForm.Close(); } catch { }
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); } } catch { }
            try { _mon.Dispose(); } catch { }
            try
            {
                if (_fNode != null) _fNode.Dispose();
                if (_fBadge != null) _fBadge.Dispose();
                if (_fMode != null) _fMode.Dispose();
                if (_fRate != null) _fRate.Dispose();
                if (_fSmall != null) _fSmall.Dispose();
                if (_fTiny != null) _fTiny.Dispose();
            }
            catch { }
            base.OnFormClosing(e);
        }
    }

    // ---------------------------------------------------------------- 入口
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool created;
            using (Mutex mtx = new Mutex(true, "ProxyHud.SingleInstance.v1", out created))
            {
                if (!created)
                {
                    MessageBox.Show("ProxyHud 已经在运行了，看右下角系统托盘。", "ProxyHud",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
                catch { }

                string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                Dbg.Path = Path.Combine(dir, "hud.log");
                Config cfg = Config.Load(Path.Combine(dir, "config.txt"));
                Dbg.Write("start dir=" + dir + " pipe=" + (cfg.PipeName.Length > 0 ? cfg.PipeName : "(auto)"));

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                Monitor mon = new Monitor(cfg);
                mon.Start();

                using (HudForm form = new HudForm(cfg, mon, dir))
                {
                    Application.Run(form);
                }

                try { mon.Dispose(); } catch { }
            }
        }
    }
}
