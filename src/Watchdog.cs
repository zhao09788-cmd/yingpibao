using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace YingPiBaoWatchdog
{
    public class WatchdogConfig
    {
        public string public_health_url { get; set; }
        public string tunnel_service_name { get; set; }
        public string tunnel_ready_url { get; set; }
        public string local_scan_url { get; set; }
        public string local_web_url { get; set; }
        public string app_exe { get; set; }
        public int interval_minutes { get; set; }
        public int timeout_ms { get; set; }
        public int retry_count { get; set; }
        public int retry_delay_ms { get; set; }
        public int recover_wait_ms { get; set; }
        public int max_log_bytes { get; set; }

        public WatchdogConfig()
        {
            public_health_url = "";
            tunnel_service_name = "Cloudflared";
            tunnel_ready_url = "http://127.0.0.1:20241/ready";
            local_scan_url = "https://127.0.0.1:7666/health";
            local_web_url = "https://localhost:8666/login";
            app_exe = "YingPiBao.exe";
            interval_minutes = 5;
            timeout_ms = 12000;
            retry_count = 2;
            retry_delay_ms = 3000;
            recover_wait_ms = 8000;
            max_log_bytes = 2097152;
        }
    }

    public class WatchdogStatus
    {
        public string last_check_at { get; set; }
        public bool healthy { get; set; }
        public bool local_scan_ok { get; set; }
        public bool local_web_ok { get; set; }
        public bool service_ok { get; set; }
        public bool tunnel_ready_ok { get; set; }
        public bool public_ok { get; set; }
        public int public_latency_ms { get; set; }
        public int consecutive_failures { get; set; }
        public long total_checks { get; set; }
        public long total_recoveries { get; set; }
        public string last_recovery_at { get; set; }
        public string last_recovery_action { get; set; }
        public string last_error { get; set; }

        public WatchdogStatus()
        {
            last_check_at = "";
            last_recovery_at = "";
            last_recovery_action = "";
            last_error = "";
        }
    }

    internal static class WatchdogProgram
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static string _baseDir;
        private static string _dataDir;
        private static string _configPath;
        private static string _statusPath;
        private static string _logPath;
        private static WatchdogConfig _cfg;

        [STAThread]
        private static int Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\YingPiBaoWatchdog_Run", out createdNew))
            {
                if (!createdNew)
                {
                    return 0;
                }

                try
                {
                    ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls;
                }
                catch { }

                _baseDir = AppDomain.CurrentDomain.BaseDirectory;
                _dataDir = Path.Combine(_baseDir, "data");
                _configPath = Path.Combine(_dataDir, "watchdog.json");
                _statusPath = Path.Combine(_dataDir, "watchdog_status.json");
                _logPath = Path.Combine(_dataDir, "watchdog.log");

                Directory.CreateDirectory(_dataDir);
                _cfg = LoadOrCreateConfig();
                WatchdogStatus status = LoadStatus();

                status.total_checks++;
                status.last_check_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                var errors = new StringBuilder();
                var actions = new StringBuilder();
                bool recoveredSomething = false;

                string scanErr, webErr, svcErr, pubErr;
                int pubLatency = -1;

                bool localScanOk = ProbeUrl(_cfg.local_scan_url, true, true, _cfg.timeout_ms, 1, 0, out scanErr, out pubLatency);
                int dummyLatency;
                bool localWebOk = ProbeUrl(_cfg.local_web_url, true, false, _cfg.timeout_ms, 1, 0, out webErr, out dummyLatency);

                // Step 1: Check and recover local YingPiBao.exe if needed
                if (!localScanOk || !localWebOk)
                {
                    AppendNote(actions, "重启 YingPiBao.exe");
                    AppendNote(errors, "本地异常：" + JoinNonEmpty(scanErr, webErr));
                    RestartMainApp();
                    recoveredSomething = true;
                    Thread.Sleep(4500);
                    localScanOk = ProbeUrl(_cfg.local_scan_url, true, true, _cfg.timeout_ms, 2, 2000, out scanErr, out dummyLatency);
                    localWebOk = ProbeUrl(_cfg.local_web_url, true, false, _cfg.timeout_ms, 2, 2000, out webErr, out dummyLatency);
                }

                // Step 2: Check tunnel Windows service and local /ready endpoint
                bool hasSvc = !string.IsNullOrWhiteSpace(_cfg.tunnel_service_name);
                bool hasReady = !string.IsNullOrWhiteSpace(_cfg.tunnel_ready_url);
                bool serviceOk = true;
                bool tunnelReadyOk = true;
                svcErr = "";
                string readyErr = "";
                if (hasSvc)
                {
                    serviceOk = IsWindowsServiceRunning(_cfg.tunnel_service_name, out svcErr);
                    if (!serviceOk)
                    {
                        AppendNote(actions, "启动隧道服务 " + _cfg.tunnel_service_name);
                        AppendNote(errors, "隧道服务异常：" + svcErr);
                        string startErr;
                        if (StartWindowsService(_cfg.tunnel_service_name, 25000, out startErr))
                        {
                            recoveredSomething = true;
                            Thread.Sleep(_cfg.recover_wait_ms > 0 ? _cfg.recover_wait_ms : 8000);
                            serviceOk = IsWindowsServiceRunning(_cfg.tunnel_service_name, out svcErr);
                        }
                        else
                        {
                            AppendNote(errors, "启动失败：" + startErr);
                        }
                    }
                }
                if (hasReady && serviceOk)
                {
                    tunnelReadyOk = ProbeUrl(_cfg.tunnel_ready_url, true, false, 5000, 2, 1500, out readyErr, out dummyLatency);
                    if (!tunnelReadyOk && hasSvc)
                    {
                        AppendNote(actions, "隧道未就绪，重启 " + _cfg.tunnel_service_name);
                        AppendNote(errors, "隧道就绪异常：" + readyErr);
                        string rErr;
                        RestartWindowsService(_cfg.tunnel_service_name, 25000, out rErr);
                        if (!string.IsNullOrEmpty(rErr)) AppendNote(errors, "重启隧道报错：" + rErr);
                        recoveredSomething = true;
                        Thread.Sleep(_cfg.recover_wait_ms > 0 ? _cfg.recover_wait_ms : 8000);
                        serviceOk = IsWindowsServiceRunning(_cfg.tunnel_service_name, out svcErr);
                        tunnelReadyOk = ProbeUrl(_cfg.tunnel_ready_url, true, false, 5000, 3, 2000, out readyErr, out dummyLatency);
                    }
                }

                // Step 3: Check public tunnel health URL (informational when local + tunnel /ready are already healthy)
                bool hasPub = !string.IsNullOrWhiteSpace(_cfg.public_health_url);
                bool publicOk = true;
                pubErr = "";
                pubLatency = -1;
                if (hasPub)
                {
                    publicOk = ProbePublicUrl(_cfg.public_health_url, _cfg.timeout_ms, _cfg.retry_count, _cfg.retry_delay_ms, out pubErr, out pubLatency);
                    if (!publicOk && (!localScanOk || !localWebOk || !serviceOk || !tunnelReadyOk))
                    {
                        AppendNote(errors, "公网断连：" + pubErr);
                    }
                }

                bool coreHealthy = localScanOk && localWebOk && serviceOk && tunnelReadyOk;
                status.healthy = coreHealthy;
                status.local_scan_ok = localScanOk;
                status.local_web_ok = localWebOk;
                status.service_ok = serviceOk;
                status.tunnel_ready_ok = tunnelReadyOk;
                status.public_ok = publicOk;
                status.public_latency_ms = pubLatency;

                if (recoveredSomething)
                {
                    status.total_recoveries++;
                    status.last_recovery_at = status.last_check_at;
                    status.last_recovery_action = actions.ToString();
                }

                if (coreHealthy && publicOk)
                {
                    status.consecutive_failures = 0;
                    status.last_error = "";
                    string msg = recoveredSomething
                        ? string.Format("[已自愈] 动作：{0} | 复检全部正常（本地7666/8666/隧道就绪/公网，延迟 {1}ms）", actions.ToString(), pubLatency)
                        : string.Format("[正常] 本地7666=OK 本地8666=OK 服务={0} 隧道={1} 公网={2}({3}ms)",
                            hasSvc ? "OK" : "跳过", hasReady ? "OK" : "跳过", hasPub ? "OK" : "跳过", pubLatency);
                    WriteLog(msg);
                }
                else if (coreHealthy && !publicOk)
                {
                    status.consecutive_failures = 0;
                    string hint = "本地与隧道均已就绪，但本机探测公网域名失败（可能未开代理、DNS 返回 Fake-IP 或域名在国内直连受阻）：" + pubErr;
                    status.last_error = hint;
                    WriteLog(string.Format("[提示] {0}", hint));
                }
                else
                {
                    status.consecutive_failures++;
                    if (!localScanOk && !string.IsNullOrEmpty(scanErr)) AppendNote(errors, "复检7666：" + scanErr);
                    if (!localWebOk && !string.IsNullOrEmpty(webErr)) AppendNote(errors, "复检8666：" + webErr);
                    if (!serviceOk && !string.IsNullOrEmpty(svcErr)) AppendNote(errors, "复检服务：" + svcErr);
                    if (!tunnelReadyOk && !string.IsNullOrEmpty(readyErr)) AppendNote(errors, "复检隧道：" + readyErr);
                    if (!publicOk && !string.IsNullOrEmpty(pubErr)) AppendNote(errors, "复检公网：" + pubErr);
                    status.last_error = errors.ToString();
                    WriteLog(string.Format("[异常] 连续失败 {0} 次 | 动作：{1} | 详情：{2}",
                        status.consecutive_failures,
                        actions.Length > 0 ? actions.ToString() : "无",
                        status.last_error));
                }

                SaveStatus(status);
                return coreHealthy ? 0 : 1;
            }
        }

        private static WatchdogConfig LoadOrCreateConfig()
        {
            if (File.Exists(_configPath))
            {
                try
                {
                    string raw = File.ReadAllText(_configPath, Utf8NoBom);
                    var loaded = Json.Deserialize<WatchdogConfig>(raw);
                    if (loaded != null)
                    {
                        if (string.IsNullOrWhiteSpace(loaded.tunnel_ready_url)) loaded.tunnel_ready_url = "http://127.0.0.1:20241/ready";
                        if (string.IsNullOrWhiteSpace(loaded.local_scan_url)) loaded.local_scan_url = "https://127.0.0.1:7666/health";
                        if (string.IsNullOrWhiteSpace(loaded.local_web_url)) loaded.local_web_url = "https://localhost:8666/login";
                        if (string.IsNullOrWhiteSpace(loaded.app_exe)) loaded.app_exe = "YingPiBao.exe";
                        if (loaded.interval_minutes <= 0) loaded.interval_minutes = 5;
                        if (loaded.timeout_ms < 2000) loaded.timeout_ms = 12000;
                        if (loaded.retry_count < 1) loaded.retry_count = 2;
                        if (loaded.retry_delay_ms < 0) loaded.retry_delay_ms = 3000;
                        if (loaded.recover_wait_ms < 1000) loaded.recover_wait_ms = 8000;
                        if (loaded.max_log_bytes < 65536) loaded.max_log_bytes = 2097152;
                        return loaded;
                    }
                }
                catch { }
            }
            var def = new WatchdogConfig();
            WriteAllTextAtomic(_configPath, Json.Serialize(def));
            return def;
        }

        private static WatchdogStatus LoadStatus()
        {
            if (File.Exists(_statusPath))
            {
                try
                {
                    string raw = File.ReadAllText(_statusPath, Utf8NoBom);
                    var s = Json.Deserialize<WatchdogStatus>(raw);
                    if (s != null) return s;
                }
                catch { }
            }
            return new WatchdogStatus();
        }

        private static void SaveStatus(WatchdogStatus status)
        {
            try
            {
                WriteAllTextAtomic(_statusPath, Json.Serialize(status));
            }
            catch { }
        }

        private static bool ProbePublicUrl(string url, int timeoutMs, int retries, int retryDelayMs, out string err, out int latencyMs)
        {
            bool ok = ProbeUrl(url, false, true, timeoutMs, retries, retryDelayMs, out err, out latencyMs);
            if (ok) return true;

            // If default proxy failed, try one direct connection fallback
            string directErr;
            int directLatency;
            if (ProbeUrl(url, true, true, timeoutMs, 1, 0, out directErr, out directLatency))
            {
                err = "";
                latencyMs = directLatency;
                return true;
            }
            if (!string.IsNullOrEmpty(directErr))
            {
                err = err + " / 直连: " + directErr;
            }
            return false;
        }

        private static bool ProbeUrl(string url, bool bypassProxy, bool expectOkJson, int timeoutMs, int attempts, int retryDelayMs, out string err, out int latencyMs)
        {
            err = "";
            latencyMs = -1;
            if (string.IsNullOrWhiteSpace(url)) return true;

            if (attempts < 1) attempts = 1;
            for (int i = 0; i < attempts; i++)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "GET";
                    req.Timeout = timeoutMs;
                    req.ReadWriteTimeout = timeoutMs;
                    req.AllowAutoRedirect = false;
                    req.KeepAlive = false;
                    req.UserAgent = "YingPiBaoWatchdog/1.0";
                    if (bypassProxy) req.Proxy = null;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        sw.Stop();
                        latencyMs = (int)sw.ElapsedMilliseconds;
                        int code = (int)resp.StatusCode;
                        if (code >= 200 && code < 300)
                        {
                            if (expectOkJson)
                            {
                                using (var sr = new StreamReader(resp.GetResponseStream(), Utf8NoBom))
                                {
                                    string body = sr.ReadToEnd();
                                    if (body != null && body.Replace(" ", "").IndexOf("\"ok\":true", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        err = "";
                                        return true;
                                    }
                                    err = "响应缺少 ok:true";
                                }
                            }
                            else
                            {
                                err = "";
                                return true;
                            }
                        }
                        else
                        {
                            err = "HTTP " + code;
                        }
                    }
                }
                catch (WebException wex)
                {
                    sw.Stop();
                    latencyMs = (int)sw.ElapsedMilliseconds;
                    var hr = wex.Response as HttpWebResponse;
                    if (hr != null)
                    {
                        err = "HTTP " + (int)hr.StatusCode;
                        try { hr.Close(); } catch { }
                    }
                    else
                    {
                        err = wex.Message;
                    }
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    latencyMs = (int)sw.ElapsedMilliseconds;
                    err = ex.Message;
                }

                if (i + 1 < attempts && retryDelayMs > 0)
                {
                    Thread.Sleep(retryDelayMs);
                }
            }
            return false;
        }

        private static bool IsWindowsServiceRunning(string serviceName, out string err)
        {
            err = "";
            try
            {
                using (var sc = new ServiceController(serviceName))
                {
                    var st = sc.Status;
                    if (st == ServiceControllerStatus.Running) return true;
                    err = "状态=" + st.ToString();
                    return false;
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        private static bool StartWindowsService(string serviceName, int timeoutMs, out string err)
        {
            err = "";
            try
            {
                using (var sc = new ServiceController(serviceName))
                {
                    if (sc.Status == ServiceControllerStatus.Running) return true;
                    if (sc.Status == ServiceControllerStatus.StartPending)
                    {
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(timeoutMs));
                        return sc.Status == ServiceControllerStatus.Running;
                    }
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(timeoutMs));
                    return sc.Status == ServiceControllerStatus.Running;
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        private static bool RestartWindowsService(string serviceName, int timeoutMs, out string err)
        {
            err = "";
            try
            {
                using (var sc = new ServiceController(serviceName))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                    {
                        sc.Stop();
                    }
                    try
                    {
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMilliseconds(timeoutMs));
                    }
                    catch { }
                    sc.Refresh();
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                    }
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMilliseconds(timeoutMs));
                    return sc.Status == ServiceControllerStatus.Running;
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        private static void RestartMainApp()
        {
            string exeName = Path.GetFileNameWithoutExtension(_cfg.app_exe);
            string exePath = Path.IsPathRooted(_cfg.app_exe) ? _cfg.app_exe : Path.Combine(_baseDir, _cfg.app_exe);
            try
            {
                var procs = Process.GetProcessesByName(exeName);
                for (int i = 0; i < procs.Length; i++)
                {
                    try { procs[i].Kill(); procs[i].WaitForExit(5000); } catch { }
                    try { procs[i].Dispose(); } catch { }
                }
            }
            catch { }

            if (!File.Exists(exePath))
            {
                WriteLog("[错误] 未找到主程序：" + exePath);
                return;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = _baseDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                WriteLog("[错误] 启动主程序失败：" + ex.Message);
            }
        }

        private static void WriteLog(string text)
        {
            try
            {
                TrimLogIfTooLarge();
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine;
                File.AppendAllText(_logPath, line, Utf8NoBom);
            }
            catch { }
        }

        private static void TrimLogIfTooLarge()
        {
            try
            {
                if (!File.Exists(_logPath)) return;
                var fi = new FileInfo(_logPath);
                if (fi.Length <= _cfg.max_log_bytes) return;
                int keepBytes = 524288;
                byte[] all = File.ReadAllBytes(_logPath);
                if (all.Length <= keepBytes) return;
                int start = all.Length - keepBytes;
                // Advance to next newline to avoid splitting a UTF-8 line
                while (start < all.Length && all[start] != 10) start++;
                if (start < all.Length) start++;
                byte[] tail = new byte[all.Length - start];
                Buffer.BlockCopy(all, start, tail, 0, tail.Length);
                File.WriteAllBytes(_logPath, tail);
            }
            catch { }
        }

        private static void WriteAllTextAtomic(string path, string content)
        {
            string tmpPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmpPath, content, Utf8NoBom);
            if (File.Exists(path)) File.Replace(tmpPath, path, null);
            else File.Move(tmpPath, path);
        }

        private static void AppendNote(StringBuilder sb, string note)
        {
            if (string.IsNullOrEmpty(note)) return;
            if (sb.Length > 0) sb.Append("；");
            sb.Append(note);
        }

        private static string JoinNonEmpty(string a, string b)
        {
            if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)) return a + " / " + b;
            return !string.IsNullOrEmpty(a) ? a : (b ?? "");
        }
    }
}
