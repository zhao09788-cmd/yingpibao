using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace YingPiBao
{
    public class ScanPairConfig
    {
        public string pair_token { get; set; }
        public string pin { get; set; }
        public string pfx_password { get; set; }
        public string cert_ips { get; set; }
        public int cert_version { get; set; }
        public string ca_thumbprint { get; set; }
        public List<string> session_hashes { get; set; }

        public ScanPairConfig()
        {
            pair_token = "";
            pin = "";
            pfx_password = "";
            cert_ips = "";
            cert_version = 0;
            ca_thumbprint = "";
            session_hashes = new List<string>();
        }
    }

    internal class RawHttpRequest
    {
        public string Method;
        public string RawUrl;
        public string Path;
        public string QueryString;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        public bool IsHttps;
    }

    public static class ScanServer
    {
        public const int ScanPort = 7666;
        private const string ScanCookieName = "ypb_scan_session";
        private const int MaxBodyBytes = 26214400; // 25 MB

        private static readonly object ConfigLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static string _secretsDir;
        private static string _webDir;
        private static string _pairConfigPath;
        private static string _pfxPath;
        private static string _rootCaPfxPath;
        private static string _rootCaCerPath;
        private static ScanPairConfig _config;
        private static X509Certificate2 _tlsCert;
        private static TcpListener _listener;
        private static Thread _acceptThread;
        private static volatile bool _running;
        private static string _lastError = "";

        private static TcpListener _proxyListenerV4;
        private static TcpListener _proxyListenerV6;
        private static Thread _proxyThreadV4;
        private static Thread _proxyThreadV6;
        private static int _proxyListenPort;
        private static int _proxyBackendPort;
        private static volatile bool _proxyRunning;

        public static bool IsRunning { get { return _running; } }
        public static string LastError { get { return _lastError; } }
        internal static X509Certificate2 ServerCertificate { get { return _tlsCert; } }
        internal static string RootCaCerPath { get { return _rootCaCerPath; } }

        public static string RenderQrSvg(string text)
        {
            if (string.IsNullOrEmpty(text)) text = "https://127.0.0.1:7666/";
            byte[] data = Utf8NoBom.GetBytes(text);
            // Version 1..6 ECC-L capacities (byte mode): V1:17, V2:32, V3:53, V4:78, V5:106, V6:134
            int[] cap = { 0, 17, 32, 53, 78, 106, 134 };
            int[] dataCw = { 0, 19, 34, 55, 80, 108, 136 };
            int[] ecCw = { 0, 7, 10, 15, 20, 26, 36 };
            int ver = 1;
            while (ver <= 6 && data.Length > cap[ver]) ver++;
            if (ver > 6)
            {
                return "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 200 200'><rect width='200' height='200' fill='#fff'/><text x='100' y='105' text-anchor='middle' font-size='12'>URL too long</text></svg>";
            }

            // Note: V6-L uses 2 RS blocks (68+68, 18+18 ec); V1..V5-L are all single-block!
            int totalData = dataCw[ver];
            byte[] bits = new byte[totalData * 8];
            int bp = 0;
            Action<int, int> putBits = delegate(int val, int len)
            {
                for (int i = len - 1; i >= 0; i--)
                {
                    if (bp < bits.Length) bits[bp++] = (byte)((val >> i) & 1);
                }
            };
            putBits(4, 4); // byte mode indicator
            putBits(data.Length, 8);
            for (int i = 0; i < data.Length; i++) putBits(data[i], 8);
            putBits(0, Math.Min(4, bits.Length - bp));
            while ((bp % 8) != 0 && bp < bits.Length) bp++;

            byte[] codewords = new byte[totalData];
            for (int i = 0; i < totalData; i++)
            {
                byte v = 0;
                for (int b = 0; b < 8; b++) v = (byte)((v << 1) | bits[i * 8 + b]);
                codewords[i] = v;
            }
            int fillPos = bp / 8;
            bool padToggle = true;
            for (int i = fillPos; i < totalData; i++)
            {
                codewords[i] = padToggle ? (byte)0xEC : (byte)0x11;
                padToggle = !padToggle;
            }

            byte[] allCw;
            if (ver == 6)
            {
                byte[] b1 = new byte[68]; Buffer.BlockCopy(codewords, 0, b1, 0, 68);
                byte[] b2 = new byte[68]; Buffer.BlockCopy(codewords, 68, b2, 0, 68);
                byte[] e1 = RsEncode(b1, 18);
                byte[] e2 = RsEncode(b2, 18);
                allCw = new byte[136 + 36];
                int p = 0;
                for (int i = 0; i < 68; i++) { allCw[p++] = b1[i]; allCw[p++] = b2[i]; }
                for (int i = 0; i < 18; i++) { allCw[p++] = e1[i]; allCw[p++] = e2[i]; }
            }
            else
            {
                byte[] ecc = RsEncode(codewords, ecCw[ver]);
                allCw = new byte[codewords.Length + ecc.Length];
                Buffer.BlockCopy(codewords, 0, allCw, 0, codewords.Length);
                Buffer.BlockCopy(ecc, 0, allCw, codewords.Length, ecc.Length);
            }

            int size = 17 + ver * 4;
            bool[,] mod = new bool[size, size];
            bool[,] isFunc = new bool[size, size];

            Action<int, int, bool> setFunc = delegate(int r, int c, bool dark)
            {
                if (r >= 0 && r < size && c >= 0 && c < size) { mod[r, c] = dark; isFunc[r, c] = true; }
            };

            // Finder patterns + separators
            int[][] finders = { new[] { 0, 0 }, new[] { 0, size - 7 }, new[] { size - 7, 0 } };
            for (int f = 0; f < 3; f++)
            {
                int fr = finders[f][0], fc = finders[f][1];
                for (int r = -1; r <= 7; r++)
                {
                    for (int c = -1; c <= 7; c++)
                    {
                        bool inOuter = (r >= 0 && r <= 6 && c >= 0 && c <= 6);
                        bool dark = inOuter && (r == 0 || r == 6 || c == 0 || c == 6 || (r >= 2 && r <= 4 && c >= 2 && c <= 4));
                        setFunc(fr + r, fc + c, dark);
                    }
                }
            }

            // Alignment pattern (V2..V6 single bottom-right center)
            if (ver >= 2)
            {
                int[] centers = { 0, 0, 18, 22, 26, 30, 34 };
                int ac = centers[ver];
                for (int r = -2; r <= 2; r++)
                {
                    for (int c = -2; c <= 2; c++)
                    {
                        bool dark = Math.Abs(r) == 2 || Math.Abs(c) == 2 || (r == 0 && c == 0);
                        setFunc(ac + r, ac + c, dark);
                    }
                }
            }

            // Timing patterns
            for (int i = 8; i < size - 8; i++)
            {
                if (!isFunc[6, i]) setFunc(6, i, (i % 2) == 0);
                if (!isFunc[i, 6]) setFunc(i, 6, (i % 2) == 0);
            }

            // Dark module & reserve format info
            setFunc(size - 8, 8, true);
            for (int i = 0; i < 9; i++)
            {
                if (!isFunc[8, i]) isFunc[8, i] = true;
                if (!isFunc[i, 8]) isFunc[i, 8] = true;
            }
            for (int i = 0; i < 8; i++)
            {
                if (!isFunc[8, size - 1 - i]) isFunc[8, size - 1 - i] = true;
                if (!isFunc[size - 1 - i, 8]) isFunc[size - 1 - i, 8] = true;
            }

            // Place data bits in zig-zag order
            int bitIdx = 0;
            int totalBits = allCw.Length * 8;
            bool up = true;
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                for (int step = 0; step < size; step++)
                {
                    int r = up ? (size - 1 - step) : step;
                    for (int j = 0; j < 2; j++)
                    {
                        int c = right - j;
                        if (isFunc[r, c]) continue;
                        bool dark = false;
                        if (bitIdx < totalBits)
                        {
                            dark = ((allCw[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) == 1;
                            bitIdx++;
                        }
                        mod[r, c] = dark;
                    }
                }
                up = !up;
            }

            // Apply Mask 0 ((r+c)%2==0) and write ECC-L Mask-0 format info (0x77C4)
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (!isFunc[r, c] && ((r + c) % 2) == 0) mod[r, c] = !mod[r, c];
                }
            }
            int fmt = 0x77C4;
            for (int i = 0; i <= 5; i++) mod[8, i] = ((fmt >> (14 - i)) & 1) == 1;
            mod[8, 7] = ((fmt >> 8) & 1) == 1;
            mod[8, 8] = ((fmt >> 7) & 1) == 1;
            mod[7, 8] = ((fmt >> 6) & 1) == 1;
            for (int i = 0; i <= 5; i++) mod[i, 8] = ((fmt >> i) & 1) == 1;
            for (int i = 0; i <= 6; i++) mod[size - 1 - i, 8] = ((fmt >> (14 - i)) & 1) == 1;
            for (int i = 0; i <= 7; i++) mod[8, size - 8 + i] = ((fmt >> (7 - i)) & 1) == 1;

            int quiet = 4;
            int total = size + quiet * 2;
            var sb = new StringBuilder(4096);
            sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 ").Append(total).Append(' ').Append(total).Append("\" shape-rendering=\"crispEdges\">");
            sb.Append("<rect width=\"").Append(total).Append("\" height=\"").Append(total).Append("\" fill=\"#FFFFFF\"/>");
            sb.Append("<path fill=\"#111111\" d=\"");
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (mod[r, c])
                    {
                        sb.Append('M').Append(c + quiet).Append(' ').Append(r + quiet).Append("h1v1h-1z");
                    }
                }
            }
            sb.Append("\"/></svg>");
            return sb.ToString();
        }

        private static byte[] RsEncode(byte[] data, int ecLen)
        {
            byte[] gen = new byte[ecLen];
            gen[ecLen - 1] = 1;
            int root = 1;
            for (int i = 0; i < ecLen; i++)
            {
                for (int j = 0; j < ecLen; j++)
                {
                    gen[j] = GfMul(gen[j], (byte)root);
                    if (j + 1 < ecLen) gen[j] ^= gen[j + 1];
                }
                root = GfMul((byte)root, 2);
            }

            byte[] rem = new byte[ecLen];
            for (int i = 0; i < data.Length; i++)
            {
                byte factor = (byte)(data[i] ^ rem[0]);
                Buffer.BlockCopy(rem, 1, rem, 0, ecLen - 1);
                rem[ecLen - 1] = 0;
                for (int j = 0; j < ecLen; j++)
                {
                    rem[j] ^= GfMul(gen[j], factor);
                }
            }
            return rem;
        }

        private static byte GfMul(byte x, byte y)
        {
            int z = 0;
            for (int i = 7; i >= 0; i--)
            {
                z = (z << 1) ^ ((z >> 7) * 0x11D);
                z ^= ((y >> i) & 1) * x;
            }
            return (byte)z;
        }

        public static void InitializeAndStart(string secretsDir, string webDir)
        {
            _secretsDir = secretsDir;
            _webDir = webDir;
            _pairConfigPath = Path.Combine(secretsDir, "scan_pair.json");
            _pfxPath = Path.Combine(secretsDir, "scan_tls.pfx");
            _rootCaPfxPath = Path.Combine(secretsDir, "ypb_root_ca.pfx");
            _rootCaCerPath = Path.Combine(secretsDir, "ypb_root_ca.cer");

            try
            {
                EnsurePairConfig();
                EnsureTlsCertificate();

                _listener = new TcpListener(IPAddress.Any, ScanPort);
                _listener.Start();
                _running = true;
                _lastError = "";

                _acceptThread = new Thread(AcceptLoop);
                _acceptThread.IsBackground = true;
                _acceptThread.Start();

                string lanIp = GetPrimaryLanIp();
                Console.WriteLine("英批宝扫描服务已启动: https://" + lanIp + ":" + ScanPort + "/ （局域网 iPhone 专用）");
            }
            catch (Exception ex)
            {
                _running = false;
                _lastError = ex.Message;
                Console.Error.WriteLine("ScanServer 7666 启动失败: " + ex.Message);
            }
        }

        public static void Stop()
        {
            _running = false;
            _proxyRunning = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_proxyListenerV4 != null) _proxyListenerV4.Stop(); } catch { }
            try { if (_proxyListenerV6 != null) _proxyListenerV6.Stop(); } catch { }
        }

        public static Dictionary<string, object> GetConnectInfo()
        {
            string lanIp = GetPrimaryLanIp();
            var allIps = GetLanIpv4List();
            string baseUrl = "https://" + lanIp + ":" + ScanPort;
            var d = new Dictionary<string, object>();
            d["ok"] = true;
            d["running"] = _running;
            d["error"] = _lastError;
            d["port"] = ScanPort;
            d["lan_ip"] = lanIp;
            d["all_ips"] = allIps;
            d["base_url"] = baseUrl;
            d["ca_url"] = "http://" + lanIp + ":" + ScanPort + "/ca.cer";
            d["ca_trusted"] = IsRootCaInstalledInWindows();
            return d;
        }

        public static List<string> GetLanIpv4List()
        {
            var preferred = new List<string>();
            var others = new List<string>();
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    var nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string desc = (nic.Description ?? "").ToLowerInvariant();
                    string name = (nic.Name ?? "").ToLowerInvariant();
                    bool isVirtual = desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vmware") ||
                                     desc.Contains("wsl") || desc.Contains("tunnel") || desc.Contains("wintun") ||
                                     desc.Contains("tap-") || name.Contains("vethernet") || name.Contains("docker") ||
                                     name.Contains("clash") || name.Contains("flclash") || name.Contains("mihomo");

                    var ipProps = nic.GetIPProperties();
                    foreach (var ua in ipProps.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;
                        bool isFakeIp = ip.StartsWith("198.18.") || ip.StartsWith("198.19.");
                        if (isVirtual || isFakeIp) others.Add(ip);
                        else preferred.Add(ip);
                    }
                }
            }
            catch { }

            var merged = new List<string>();
            for (int i = 0; i < preferred.Count; i++) if (!merged.Contains(preferred[i])) merged.Add(preferred[i]);
            for (int i = 0; i < others.Count; i++) if (!merged.Contains(others[i])) merged.Add(others[i]);
            return merged;
        }

        public static string GetPrimaryLanIp()
        {
            var ips = GetLanIpv4List();
            if (ips.Count > 0) return ips[0];
            return "127.0.0.1";
        }

        private static void EnsurePairConfig()
        {
            lock (ConfigLock)
            {
                if (File.Exists(_pairConfigPath))
                {
                    try
                    {
                        string raw = File.ReadAllText(_pairConfigPath, Utf8NoBom);
                        var loaded = Json.Deserialize<ScanPairConfig>(raw);
                        if (loaded != null && !string.IsNullOrEmpty(loaded.pair_token) && !string.IsNullOrEmpty(loaded.pin))
                        {
                            if (loaded.session_hashes == null) loaded.session_hashes = new List<string>();
                            _config = loaded;
                            return;
                        }
                    }
                    catch { }
                }

                byte[] tokBytes = new byte[18];
                byte[] pwdBytes = new byte[16];
                using (var rng = new RNGCryptoServiceProvider())
                {
                    rng.GetBytes(tokBytes);
                    rng.GetBytes(pwdBytes);
                }

                var cfg = new ScanPairConfig();
                cfg.pair_token = BytesToHex(tokBytes);
                cfg.pfx_password = BytesToHex(pwdBytes);
                cfg.pin = GenerateNumericPin(6);
                cfg.session_hashes = new List<string>();
                _config = cfg;
                SavePairConfigUnlocked();
            }
        }

        private static void SavePairConfigUnlocked()
        {
            Directory.CreateDirectory(_secretsDir);
            File.WriteAllText(_pairConfigPath, Json.Serialize(_config), Utf8NoBom);
        }

        private static string GenerateNumericPin(int digits)
        {
            var sb = new StringBuilder(digits);
            using (var rng = new RNGCryptoServiceProvider())
            {
                byte[] b = new byte[4];
                for (int i = 0; i < digits; i++)
                {
                    rng.GetBytes(b);
                    uint v = BitConverter.ToUInt32(b, 0) % 10;
                    sb.Append(v);
                }
            }
            return sb.ToString();
        }

        private static void EnsureTlsCertificate()
        {
            var ips = GetLanIpv4List();
            if (!ips.Contains("127.0.0.1")) ips.Add("127.0.0.1");
            ips.Sort(StringComparer.Ordinal);
            string ipKey = string.Join(",", ips.ToArray());

            bool needGenerate =
                !File.Exists(_rootCaPfxPath) ||
                !File.Exists(_rootCaCerPath) ||
                !File.Exists(_pfxPath) ||
                _config.cert_version < 2 ||
                _config.cert_ips != ipKey;

            if (!needGenerate)
            {
                try
                {
                    _tlsCert = new X509Certificate2(_pfxPath, _config.pfx_password, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
                    if (_tlsCert.NotAfter > DateTime.Now.AddDays(30))
                    {
                        EnsureRootCaInstalledInWindows();
                        return;
                    }
                }
                catch { }
            }

            // Build SAN list: localhost, 127.0.0.1, ::1, and all active LAN IPv4 addresses
            var sanParts = new List<string> { "DNS=localhost", "IPAddress=127.0.0.1", "IPAddress=::1" };
            for (int i = 0; i < ips.Count; i++)
            {
                if (ips[i] == "127.0.0.1") continue;
                sanParts.Add("IPAddress=" + ips[i]);
            }
            string sanExpr = string.Join("&", sanParts.ToArray());

            string caPfxEsc = _rootCaPfxPath.Replace("'", "''");
            string caCerEsc = _rootCaCerPath.Replace("'", "''");
            string leafPfxEsc = _pfxPath.Replace("'", "''");
            string pwdEsc = _config.pfx_password.Replace("'", "''");

            string psCmd =
                "$ErrorActionPreference='Stop'; " +
                "$pwd = ConvertTo-SecureString -String '" + pwdEsc + "' -Force -AsPlainText; " +
                "$caPath = '" + caPfxEsc + "'; " +
                "$cerPath = '" + caCerEsc + "'; " +
                "$leafPath = '" + leafPfxEsc + "'; " +
                "$ca = $null; " +
                "if ((Test-Path $caPath) -and (Test-Path $cerPath)) { " +
                "  $ca = Import-PfxCertificate -FilePath $caPath -CertStoreLocation 'Cert:\\CurrentUser\\My' -Password $pwd -Exportable; " +
                "  if ($ca.NotAfter -le (Get-Date).AddDays(90)) { Remove-Item -Path $ca.PSPath -Force -ErrorAction SilentlyContinue; $ca = $null; } " +
                "} " +
                "if ($null -eq $ca) { " +
                "  $ca = New-SelfSignedCertificate -Subject 'CN=YingPiBao Local Root CA' " +
                "    -FriendlyName 'YingPiBao Local Root CA' " +
                "    -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 " +
                "    -KeyUsageProperty All -KeyUsage CertSign,CRLSign,DigitalSignature " +
                "    -TextExtension @('2.5.29.19={critical}{text}ca=true&pathlength=0') " +
                "    -CertStoreLocation 'Cert:\\CurrentUser\\My' -NotAfter (Get-Date).AddYears(10) " +
                "    -KeyExportPolicy Exportable; " +
                "  Export-Certificate -Cert $ca -FilePath $cerPath -Type CERT | Out-Null; " +
                "  Export-PfxCertificate -Cert $ca -FilePath $caPath -Password $pwd | Out-Null; " +
                "} " +
                "$leaf = New-SelfSignedCertificate -Subject 'CN=YingPiBao Local Server' " +
                "  -FriendlyName 'YingPiBao Local HTTPS' " +
                "  -Signer $ca " +
                "  -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 " +
                "  -KeyUsage DigitalSignature,KeyEncipherment " +
                "  -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1','2.5.29.17={text}" + sanExpr + "') " +
                "  -CertStoreLocation 'Cert:\\CurrentUser\\My' -NotAfter (Get-Date).AddDays(800) " +
                "  -KeyExportPolicy Exportable; " +
                "Export-PfxCertificate -Cert $leaf -FilePath $leafPath -Password $pwd | Out-Null; " +
                "$thumb = $ca.Thumbprint; " +
                "Remove-Item -Path $leaf.PSPath -Force -ErrorAction SilentlyContinue; " +
                "Remove-Item -Path $ca.PSPath -Force -ErrorAction SilentlyContinue; " +
                "Write-Output $thumb;";

            string caThumb = "";
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"" + psCmd.Replace("\"", "\\\"") + "\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var proc = Process.Start(psi))
            {
                string outText = proc.StandardOutput.ReadToEnd();
                string errText = proc.StandardError.ReadToEnd();
                proc.WaitForExit(30000);
                if (proc.ExitCode != 0)
                {
                    throw new Exception("生成本地受信任 HTTPS 证书失败：" + errText);
                }
                if (!string.IsNullOrEmpty(outText))
                {
                    string[] lines = outText.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length > 0) caThumb = lines[lines.Length - 1].Trim();
                }
            }

            _tlsCert = new X509Certificate2(_pfxPath, _config.pfx_password, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
            lock (ConfigLock)
            {
                _config.cert_version = 2;
                _config.cert_ips = ipKey;
                if (!string.IsNullOrEmpty(caThumb)) _config.ca_thumbprint = caThumb;
                SavePairConfigUnlocked();
            }

            EnsureRootCaInstalledInWindows();
        }

        private static bool IsRootCaInstalledInWindows()
        {
            try
            {
                if (string.IsNullOrEmpty(_rootCaCerPath) || !File.Exists(_rootCaCerPath)) return false;
                var caCert = new X509Certificate2(_rootCaCerPath);
                string thumb = (caCert.Thumbprint ?? "").Trim();
                if (string.IsNullOrEmpty(thumb)) return false;

                using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
                {
                    store.Open(OpenFlags.ReadOnly);
                    var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false);
                    return found != null && found.Count > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureRootCaInstalledInWindows()
        {
            try
            {
                if (string.IsNullOrEmpty(_rootCaCerPath) || !File.Exists(_rootCaCerPath)) return;
                if (IsRootCaInstalledInWindows()) return;

                var caCert = new X509Certificate2(_rootCaCerPath);
                using (var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
                {
                    store.Open(OpenFlags.ReadWrite);
                    var found = store.Certificates.Find(X509FindType.FindByThumbprint, caCert.Thumbprint, false);
                    if (found == null || found.Count == 0)
                    {
                        store.Add(caCert);
                        Console.WriteLine("已自动安装本地根证书到系统受信任根证书颁发机构: " + caCert.Thumbprint);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("提示：未能自动安装本地根证书到 LocalMachine\\Root（请以管理员身份运行一次）：" + ex.Message);
            }
        }

        public static void StartHttpsProxy(int listenPort, int backendPort)
        {
            if (_proxyRunning) return;
            _proxyListenPort = listenPort;
            _proxyBackendPort = backendPort;
            _proxyRunning = true;

            _proxyListenerV4 = new TcpListener(IPAddress.Loopback, listenPort);
            _proxyListenerV4.Start();
            _proxyThreadV4 = new Thread(ProxyAcceptLoop);
            _proxyThreadV4.IsBackground = true;
            _proxyThreadV4.Start(_proxyListenerV4);

            try
            {
                _proxyListenerV6 = new TcpListener(IPAddress.IPv6Loopback, listenPort);
                _proxyListenerV6.Start();
                _proxyThreadV6 = new Thread(ProxyAcceptLoop);
                _proxyThreadV6.IsBackground = true;
                _proxyThreadV6.Start(_proxyListenerV6);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("提示：IPv6 回环监听 [::1]:" + listenPort + " 未启用: " + ex.Message);
                _proxyListenerV6 = null;
            }
        }

        private static void ProxyAcceptLoop(object state)
        {
            var listener = state as TcpListener;
            if (listener == null) return;
            while (_proxyRunning)
            {
                TcpClient client = null;
                try
                {
                    client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleProxyClient, client);
                }
                catch
                {
                    if (!_proxyRunning) break;
                    try { if (client != null) client.Close(); } catch { }
                }
            }
        }

        private static void HandleProxyClient(object state)
        {
            TcpClient client = state as TcpClient;
            if (client == null) return;
            try
            {
                client.ReceiveTimeout = 180000;
                client.SendTimeout = 180000;
                client.NoDelay = true;

                NetworkStream netStream = client.GetStream();
                int firstByte = ReadSingleByteWithTimeout(netStream, 10000);
                if (firstByte < 0) return;

                var preStream = new PrefixedStream(netStream, (byte)firstByte);
                if (firstByte == 0x16)
                {
                    using (var ssl = new SslStream(preStream, false))
                    {
                        ssl.AuthenticateAsServer(_tlsCert, false, SslProtocols.Tls12, false);
                        ssl.ReadTimeout = 180000;
                        ssl.WriteTimeout = 180000;
                        ProxyOneHttpsRequest(ssl, _proxyBackendPort);
                    }
                }
                else
                {
                    HandlePlainHttpOnProxy(preStream, _proxyListenPort);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is SocketException))
                {
                    Console.Error.WriteLine("HTTPS proxy client error: " + ex.Message);
                }
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static byte[] ReadHeaderBlock(Stream stream, out byte[] leftover)
        {
            leftover = new byte[0];
            var hdrBuf = new MemoryStream();
            byte[] buf = new byte[4096];
            int total = 0;
            while (total < 65536)
            {
                int n = stream.Read(buf, 0, Math.Min(buf.Length, 65536 - total));
                if (n <= 0) return null;
                hdrBuf.Write(buf, 0, n);
                total += n;

                byte[] arr = hdrBuf.ToArray();
                int endIdx = IndexOfBytes(arr, new byte[] { 13, 10, 13, 10 }, Math.Max(0, total - n - 3));
                if (endIdx >= 0)
                {
                    int headerBytesLen = endIdx + 4;
                    byte[] headerOnly = new byte[headerBytesLen];
                    Buffer.BlockCopy(arr, 0, headerOnly, 0, headerBytesLen);
                    int rem = arr.Length - headerBytesLen;
                    if (rem > 0)
                    {
                        leftover = new byte[rem];
                        Buffer.BlockCopy(arr, headerBytesLen, leftover, 0, rem);
                    }
                    return headerOnly;
                }
            }
            return null;
        }

        private static void HandlePlainHttpOnProxy(Stream stream, int listenPort)
        {
            byte[] leftover;
            byte[] hdrBytes = ReadHeaderBlock(stream, out leftover);
            if (hdrBytes == null) return;

            string hdrText = Encoding.ASCII.GetString(hdrBytes);
            string[] lines = hdrText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrEmpty(lines[0])) return;

            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return;
            string method = reqLine[0].Trim().ToUpperInvariant();
            string rawUrl = reqLine[1].Trim();
            int qIdx = rawUrl.IndexOf('?');
            string path = qIdx >= 0 ? rawUrl.Substring(0, qIdx) : rawUrl;

            if (method == "GET" && path == "/ca.cer")
            {
                if (!string.IsNullOrEmpty(_rootCaCerPath) && File.Exists(_rootCaCerPath))
                {
                    byte[] certBytes = File.ReadAllBytes(_rootCaCerPath);
                    WriteResponse(stream, 200, "OK", "application/x-x509-ca-cert", certBytes, new string[] {
                        "Content-Disposition: attachment; filename=\"YingPiBao-Root-CA.cer\"",
                        "Cache-Control: no-cache"
                    });
                }
                else
                {
                    WriteResponse(stream, 404, "Not Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Root CA not found"), null);
                }
                return;
            }

            string host = "localhost:" + listenPort;
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) break;
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    string k = line.Substring(0, colon).Trim();
                    if (string.Equals(k, "Host", StringComparison.OrdinalIgnoreCase))
                    {
                        string v = line.Substring(colon + 1).Trim();
                        if (!string.IsNullOrEmpty(v)) host = v;
                        break;
                    }
                }
            }
            string httpsUrl = "https://" + host + rawUrl;
            WriteResponse(stream, 302, "Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Redirecting to " + httpsUrl), new string[] { "Location: " + httpsUrl });
        }

        private static void ProxyOneHttpsRequest(Stream ssl, int backendPort)
        {
            byte[] leftover;
            byte[] hdrBytes = ReadHeaderBlock(ssl, out leftover);
            if (hdrBytes == null) return;

            string hdrText = Encoding.ASCII.GetString(hdrBytes);
            string[] lines = hdrText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrEmpty(lines[0])) return;

            long contentLength = -1;
            bool isChunked = false;
            bool expectContinue = false;

            var sb = new StringBuilder();
            sb.Append(lines[0]).Append("\r\n");

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line.Substring(0, colon).Trim();
                string val = line.Substring(colon + 1).Trim();

                if (string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "Proxy-Connection", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (string.Equals(name, "Expect", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0) expectContinue = true;
                    continue;
                }
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    long parsed;
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed >= 0)
                    {
                        contentLength = parsed;
                    }
                }
                if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                    val.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    isChunked = true;
                }

                sb.Append(name).Append(": ").Append(val).Append("\r\n");
            }

            sb.Append("Host: 127.0.0.1:").Append(backendPort).Append("\r\n");
            sb.Append("X-Forwarded-Proto: https\r\n");
            sb.Append("Connection: close\r\n");
            sb.Append("\r\n");

            if (expectContinue)
            {
                byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                ssl.Write(cont, 0, cont.Length);
                ssl.Flush();
            }

            using (var backend = new TcpClient())
            {
                backend.ReceiveTimeout = 180000;
                backend.SendTimeout = 180000;
                backend.NoDelay = true;
                backend.Connect(IPAddress.Loopback, backendPort);

                using (var backStream = backend.GetStream())
                {
                    byte[] outHdr = Encoding.ASCII.GetBytes(sb.ToString());
                    backStream.Write(outHdr, 0, outHdr.Length);

                    if (isChunked)
                    {
                        ForwardChunkedBody(ssl, leftover, backStream);
                    }
                    else if (contentLength > 0)
                    {
                        long remaining = contentLength;
                        if (leftover != null && leftover.Length > 0)
                        {
                            int toWrite = (int)Math.Min(remaining, leftover.Length);
                            backStream.Write(leftover, 0, toWrite);
                            remaining -= toWrite;
                        }
                        byte[] buf = new byte[32768];
                        while (remaining > 0)
                        {
                            int want = (int)Math.Min(buf.Length, remaining);
                            int r = ssl.Read(buf, 0, want);
                            if (r <= 0) break;
                            backStream.Write(buf, 0, r);
                            remaining -= r;
                        }
                    }
                    backStream.Flush();

                    byte[] respBuf = new byte[32768];
                    int n;
                    while ((n = backStream.Read(respBuf, 0, respBuf.Length)) > 0)
                    {
                        ssl.Write(respBuf, 0, n);
                    }
                    ssl.Flush();
                }
            }
        }

        private static void ForwardChunkedBody(Stream src, byte[] leftover, Stream dst)
        {
            var mem = new BufferedReadStream(src, leftover);
            while (true)
            {
                string sizeLine = ReadAsciiLine(mem);
                if (sizeLine == null) break;
                byte[] sizeLineBytes = Encoding.ASCII.GetBytes(sizeLine + "\r\n");
                dst.Write(sizeLineBytes, 0, sizeLineBytes.Length);

                string sizeToken = sizeLine;
                int semi = sizeToken.IndexOf(';');
                if (semi >= 0) sizeToken = sizeToken.Substring(0, semi);
                int chunkSize;
                if (!int.TryParse(sizeToken.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out chunkSize) || chunkSize < 0)
                {
                    break;
                }
                if (chunkSize == 0)
                {
                    // Forward optional trailers until empty line
                    while (true)
                    {
                        string trailer = ReadAsciiLine(mem);
                        if (trailer == null) break;
                        byte[] tb = Encoding.ASCII.GetBytes(trailer + "\r\n");
                        dst.Write(tb, 0, tb.Length);
                        if (trailer.Length == 0) break;
                    }
                    break;
                }

                byte[] buf = new byte[32768];
                int rem = chunkSize;
                while (rem > 0)
                {
                    int r = mem.Read(buf, 0, Math.Min(buf.Length, rem));
                    if (r <= 0) return;
                    dst.Write(buf, 0, r);
                    rem -= r;
                }
                string crlf = ReadAsciiLine(mem);
                if (crlf == null) break;
                dst.Write(new byte[] { 13, 10 }, 0, 2);
            }
        }

        private static string ReadAsciiLine(Stream s)
        {
            var ms = new MemoryStream();
            byte[] one = new byte[1];
            int count = 0;
            while (count < 8192)
            {
                int r = s.Read(one, 0, 1);
                if (r <= 0) return ms.Length > 0 ? Encoding.ASCII.GetString(ms.ToArray()) : null;
                byte b = one[0];
                count++;
                if (b == 10)
                {
                    byte[] arr = ms.ToArray();
                    int len = arr.Length;
                    if (len > 0 && arr[len - 1] == 13) len--;
                    return Encoding.ASCII.GetString(arr, 0, len);
                }
                ms.WriteByte(b);
            }
            return Encoding.ASCII.GetString(ms.ToArray());
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleTcpClient, client);
                }
                catch
                {
                    if (!_running) break;
                    try { if (client != null) client.Close(); } catch { }
                }
            }
        }

        private static void HandleTcpClient(object state)
        {
            TcpClient client = state as TcpClient;
            if (client == null) return;

            try
            {
                client.ReceiveTimeout = 20000;
                client.SendTimeout = 30000;
                client.NoDelay = true;

                NetworkStream netStream = client.GetStream();
                // Peek first byte to auto-detect TLS ClientHello (0x16) vs plain HTTP
                int firstByte = ReadSingleByteWithTimeout(netStream, 5000);
                if (firstByte < 0) return;

                var preStream = new PrefixedStream(netStream, (byte)firstByte);
                if (firstByte == 0x16)
                {
                    // HTTPS (TLS 1.2)
                    using (var ssl = new SslStream(preStream, false))
                    {
                        ssl.AuthenticateAsServer(_tlsCert, false, SslProtocols.Tls12, false);
                        ssl.ReadTimeout = 25000;
                        ssl.WriteTimeout = 30000;
                        ProcessHttpConnection(ssl, true);
                    }
                }
                else
                {
                    // Plain HTTP -> redirect to HTTPS so iPhone camera API works seamlessly
                    ProcessHttpConnection(preStream, false);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is SocketException))
                {
                    Console.Error.WriteLine("ScanServer client error: " + ex.Message);
                }
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static int ReadSingleByteWithTimeout(NetworkStream ns, int timeoutMs)
        {
            ns.ReadTimeout = timeoutMs;
            byte[] b = new byte[1];
            int n = ns.Read(b, 0, 1);
            return n == 1 ? b[0] : -1;
        }

        private static void ProcessHttpConnection(Stream stream, bool isHttps)
        {
            RawHttpRequest req = ReadHttpRequest(stream, isHttps);
            if (req == null) return;

            if (!isHttps && req.Path != "/health" && req.Path != "/ca.cer")
            {
                string host = req.Headers.ContainsKey("Host") ? req.Headers["Host"] : (GetPrimaryLanIp() + ":" + ScanPort);
                string httpsUrl = "https://" + host + req.RawUrl;
                WriteResponse(stream, 302, "Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Redirecting to " + httpsUrl), new string[] { "Location: " + httpsUrl });
                return;
            }

            DispatchSharedRoute(req, delegate(int status, string statusText, string contentType, byte[] body, string[] extraHeaders)
            {
                WriteResponse(stream, status, statusText, contentType, body, extraHeaders);
            });
        }

        public delegate void RawResponseWriter(int status, string statusText, string contentType, byte[] body, string[] extraHeaders);

        internal static void DispatchSharedRoute(RawHttpRequest req, RawResponseWriter write)
        {
            string method = req.Method.ToUpperInvariant();
            string path = req.Path;
            var query = ParseQuery(req.QueryString);

            // Public static/health routes
            if (method == "GET" && path == "/health")
            {
                SendJson(write, 200, "{\"ok\":true,\"port\":" + ScanPort + "}");
                return;
            }
            if (method == "GET" && path == "/ca.cer")
            {
                if (!string.IsNullOrEmpty(_rootCaCerPath) && File.Exists(_rootCaCerPath))
                {
                    byte[] certBytes = File.ReadAllBytes(_rootCaCerPath);
                    write(200, "OK", "application/x-x509-ca-cert", certBytes, new string[] {
                        "Content-Disposition: attachment; filename=\"YingPiBao-Root-CA.cer\"",
                        "Cache-Control: no-cache"
                    });
                }
                else
                {
                    write(404, "Not Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Root CA not found"), null);
                }
                return;
            }
            if (method == "GET" && path == "/icon.png")
            {
                ServeWebFile(write, "icon.png", "image/png", "public, max-age=86400");
                return;
            }
            if (method == "GET" && path == "/favicon.ico")
            {
                ServeWebFile(write, "favicon.ico", "image/x-icon", "public, max-age=86400");
                return;
            }

            // Main mobile scanner page
            if (method == "GET" && (path == "/" || path == "/mobile"))
            {
                ServeWebFile(write, "mobile.html", "text/html; charset=utf-8", "no-store");
                return;
            }

            // Account password login endpoint (keep /api/scan/pair as alias pointing to same password check)
            if (method == "POST" && (path == "/api/scan/login" || path == "/api/scan/pair"))
            {
                HandleScanLoginPost(req, write);
                return;
            }

            // Everything else under /api/scan/* requires either scan cookie or desktop login cookie
            if (method == "GET" && path == "/api/scan/bootstrap")
            {
                HandleBootstrapGet(req, write);
                return;
            }

            if (!IsAuthorized(req))
            {
                SendJson(write, 401, "{\"ok\":false,\"need_login\":true,\"error\":\"请先输入账号密码登录\"}");
                return;
            }

            if (method == "POST" && path == "/api/scan/omr")
            {
                HandleOmrPost(req, write);
            }
            else if (method == "POST" && path == "/api/scan/confirm")
            {
                HandleConfirmPost(req, write);
            }
            else if (method == "GET" && path == "/api/scan/records")
            {
                HandleRecordsGet(query, write);
            }
            else if (method == "POST" && path == "/api/scan/update-grade")
            {
                HandleUpdateGradePost(req, write);
            }
            else if (method == "POST" && path == "/api/scan/delete-record")
            {
                HandleDeleteRecordPost(req, write);
            }
            else if (method == "POST" && path == "/api/scan/retry-ai")
            {
                HandleRetryAiPost(req, write);
            }
            else if (method == "GET" && path == "/api/scan/image")
            {
                HandleImageGet(query, write);
            }
            else if (method == "GET" && path == "/api/scan/hd-zip")
            {
                HandleHdZipGet(query, write);
            }
            else if (method == "GET" && path == "/api/scan/annotation-pdf")
            {
                HandleScanAnnotationPdfGet(query, write);
            }
            else
            {
                write(404, "Not Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Not Found"), null);
            }
        }

        private static void HandleScanLoginPost(RawHttpRequest req, RawResponseWriter write)
        {
            Dictionary<string, object> body = null;
            try { body = Json.Deserialize<Dictionary<string, object>>(Utf8NoBom.GetString(req.Body)); } catch { }
            string username = (body != null && body.ContainsKey("username") && body["username"] != null) ? Convert.ToString(body["username"]).Trim() : "";
            string password = (body != null && body.ContainsKey("password") && body["password"] != null) ? Convert.ToString(body["password"]) : "";

            if (string.IsNullOrEmpty(password))
            {
                SendJson(write, 400, "{\"ok\":false,\"error\":\"请输入登录密码\"}");
                return;
            }

            string matchedUser;
            bool hasUsers;
            bool ok = Program.VerifyAccountPassword(username, password, out matchedUser, out hasUsers);
            if (!hasUsers)
            {
                SendJson(write, 403, "{\"ok\":false,\"error\":\"电脑端尚未注册账号，请先在电脑端完成注册\"}");
                return;
            }
            if (!ok)
            {
                SendJson(write, 403, "{\"ok\":false,\"error\":\"密码错误，请输入英批宝账号密码\"}");
                return;
            }

            string cookieVal = IssueScanSessionCookie();
            string secureAttr = req.IsHttps ? "; Secure" : "";
            string cookieHeader = "Set-Cookie: " + ScanCookieName + "=" + cookieVal + "; Path=/; HttpOnly; SameSite=Lax; Max-Age=7776000" + secureAttr;
            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["username"] = matchedUser ?? "";
            write(200, "OK", "application/json; charset=utf-8", Utf8NoBom.GetBytes(Json.Serialize(resp)), new string[] { cookieHeader, "Cache-Control: no-store" });
        }

        private static void HandleBootstrapGet(RawHttpRequest req, RawResponseWriter write)
        {
            bool authed = IsAuthorized(req);
            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["authenticated"] = authed;
            if (!authed)
            {
                SendJson(write, 200, Json.Serialize(resp));
                return;
            }

            List<ExamRecord> exams;
            List<ClassRecord> classes;
            bool hasApiKey;
            lock (Program.DataLock)
            {
                exams = Program.LoadExamsUnlocked();
                classes = Program.LoadClassesUnlocked();
                var s = Program.LoadSettingsUnlocked();
                hasApiKey = !string.IsNullOrWhiteSpace(s.api_key);
            }

            var examList = new List<Dictionary<string, object>>();
            for (int i = 0; i < exams.Count; i++)
            {
                var ex = exams[i];
                int objCnt = 0, fillCnt = 0, essayCnt = 0;
                double objMax = 0, fillMax = 0, essayMax = 0;
                if (ex.sections != null)
                {
                    for (int si = 0; si < ex.sections.Count; si++)
                    {
                        var sec = ex.sections[si];
                        if (sec == null || sec.questions == null) continue;
                        for (int qi = 0; qi < sec.questions.Count; qi++)
                        {
                            var q = sec.questions[qi];
                            int ph = ExamStructureValidator.GetPhase(q.type);
                            if (ph == 1) { objCnt++; objMax += q.score; }
                            else if (ph == 2) { fillCnt++; fillMax += q.score; }
                            else { essayCnt++; essayMax += q.score; }
                        }
                    }
                }
                var ed = new Dictionary<string, object>();
                ed["id"] = ex.id;
                ed["title"] = ex.title;
                ed["exam_type"] = ex.exam_type;
                ed["date"] = ex.date;
                ed["grade"] = ex.grade;
                ed["class_ids"] = ex.class_ids ?? new List<string>();
                ed["class_names"] = ex.class_names ?? new List<string>();
                ed["total_score"] = ex.total_score;
                ed["obj_count"] = objCnt;
                ed["obj_max"] = Math.Round(objMax, 2);
                ed["fill_count"] = fillCnt;
                ed["fill_max"] = Math.Round(fillMax, 2);
                ed["essay_count"] = essayCnt;
                ed["essay_max"] = Math.Round(essayMax, 2);
                examList.Add(ed);
            }

            resp["exams"] = examList;
            resp["classes"] = classes;
            resp["has_api_key"] = hasApiKey;
            SendJson(write, 200, Json.Serialize(resp));
        }

        private static void HandleOmrPost(RawHttpRequest req, RawResponseWriter write)
        {
            string ct = req.Headers.ContainsKey("Content-Type") ? req.Headers["Content-Type"] : "";
            string boundary = ExtractBoundary(ct);
            if (string.IsNullOrEmpty(boundary))
            {
                SendJson(write, 400, "{\"ok\":false,\"error\":\"请使用 multipart/form-data 上传照片\"}");
                return;
            }

            var parts = ParseMultipart(req.Body, boundary);
            string examId = "";
            string classId = "";
            string guideJson = "";
            byte[] imgBytes = null;

            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p.Name == "exam_id") examId = Utf8NoBom.GetString(p.Data).Trim();
                else if (p.Name == "class_id") classId = Utf8NoBom.GetString(p.Data).Trim();
                else if (p.Name == "guide_rect") guideJson = Utf8NoBom.GetString(p.Data).Trim();
                else if ((p.Name == "image" || p.Name == "file") && p.Data != null && p.Data.Length > 0) imgBytes = p.Data;
            }

            if (string.IsNullOrEmpty(examId) || imgBytes == null)
            {
                SendJson(write, 400, "{\"ok\":false,\"error\":\"缺少测验或图像数据\"}");
                return;
            }

            ExamRecord exam = null;
            List<ClassRecord> classes;
            lock (Program.DataLock)
            {
                var exams = Program.LoadExamsUnlocked();
                for (int i = 0; i < exams.Count; i++)
                {
                    if (exams[i].id == examId) { exam = exams[i]; break; }
                }
                classes = Program.LoadClassesUnlocked();
            }
            if (exam == null)
            {
                SendJson(write, 404, "{\"ok\":false,\"error\":\"未找到对应的测验\"}");
                return;
            }

            double[] guideRect = null;
            if (!string.IsNullOrEmpty(guideJson))
            {
                try
                {
                    var arr = Json.Deserialize<double[]>(guideJson);
                    if (arr != null && arr.Length == 4) guideRect = arr;
                }
                catch { }
            }

            OmrAnalysisResult omr = OmrVisionEngine.Analyze(imgBytes, exam, guideRect);
            if (!omr.ok)
            {
                var errResp = new Dictionary<string, object>();
                errResp["ok"] = false;
                errResp["need_realign"] = omr.need_realign;
                errResp["error"] = omr.error;
                SendJson(write, 200, Json.Serialize(errResp));
                return;
            }

            // Match student ID against selected class roster
            ClassRecord matchedClass;
            StudentRecord student = GradingManager.MatchStudent(classes, classId, omr.student_no, out matchedClass);
            if (matchedClass == null && classes != null && classes.Count > 0 && !string.IsNullOrEmpty(classId))
            {
                for (int i = 0; i < classes.Count; i++) if (classes[i].id == classId) matchedClass = classes[i];
            }

            bool rosterExists = matchedClass != null && matchedClass.students != null && matchedClass.students.Count > 0;
            bool idNeedsConfirm = omr.student_id_uncertain || (rosterExists && student == null);
            string idReason = omr.student_id_reason;
            if (!omr.student_id_uncertain && rosterExists && student == null)
            {
                idReason = "识别为学号 " + omr.student_no + "，但当前班级花名册未找到该学号，请确认";
                if (string.IsNullOrEmpty(omr.student_id_crop_data_url))
                {
                    // Re-expose header crop as fallback visual confirmation
                    if (omr.header_jpeg != null && omr.header_jpeg.Length > 0)
                        omr.student_id_crop_data_url = "data:image/jpeg;base64," + Convert.ToBase64String(omr.header_jpeg);
                }
            }

            var uncertainQuestions = new List<OmrQuestionResult>();
            for (int i = 0; i < omr.questions.Count; i++)
            {
                if (omr.questions[i].uncertain) uncertainQuestions.Add(omr.questions[i]);
            }

            if (idNeedsConfirm || uncertainQuestions.Count > 0)
            {
                string pendingToken = GradingManager.StorePending(examId, matchedClass != null ? matchedClass.id : classId, omr);
                var candidates = GradingManager.FindSimilarStudents(classes, matchedClass != null ? matchedClass.id : classId, omr.student_no);

                var resp = new Dictionary<string, object>();
                resp["ok"] = true;
                resp["needs_confirm"] = true;
                resp["pending_token"] = pendingToken;
                resp["quad_norm"] = omr.quad_norm;
                resp["fingerprint"] = omr.fingerprint;
                resp["student_no"] = omr.student_no;
                resp["student_name"] = student != null ? student.name : "";
                resp["student_id_uncertain"] = idNeedsConfirm;
                resp["student_id_reason"] = idReason;
                resp["student_id_crop_data_url"] = omr.student_id_crop_data_url;
                resp["candidate_students"] = candidates;
                resp["uncertain_questions"] = uncertainQuestions;
                resp["total_objective"] = omr.questions.Count;
                SendJson(write, 200, Json.Serialize(resp));
                return;
            }

            // 100% confident -> commit immediately & enqueue 4-way concurrent DeepSeek subjective grading!
            var record = GradingManager.CommitScan(exam, matchedClass, student != null ? student.no : omr.student_no, student != null ? student.name : "", omr, null);
            var okResp = new Dictionary<string, object>();
            okResp["ok"] = true;
            okResp["needs_confirm"] = false;
            okResp["quad_norm"] = omr.quad_norm;
            okResp["fingerprint"] = omr.fingerprint;
            okResp["record"] = record;
            SendJson(write, 200, Json.Serialize(okResp));
        }

        private static void HandleConfirmPost(RawHttpRequest req, RawResponseWriter write)
        {
            ScanConfirmRequest body;
            try
            {
                body = Json.Deserialize<ScanConfirmRequest>(Utf8NoBom.GetString(req.Body));
            }
            catch
            {
                SendJson(write, 400, "{\"ok\":false,\"error\":\"请求 JSON 格式错误\"}");
                return;
            }
            if (body == null || string.IsNullOrWhiteSpace(body.pending_token))
            {
                SendJson(write, 400, "{\"ok\":false,\"error\":\"缺少待确认凭证\"}");
                return;
            }

            var pending = GradingManager.TakePending(body.pending_token);
            if (pending == null)
            {
                SendJson(write, 404, "{\"ok\":false,\"error\":\"该确认会话已过期，请重新扫描此张答题卡\"}");
                return;
            }

            ExamRecord exam = null;
            List<ClassRecord> classes;
            lock (Program.DataLock)
            {
                var exams = Program.LoadExamsUnlocked();
                for (int i = 0; i < exams.Count; i++) if (exams[i].id == pending.exam_id) { exam = exams[i]; break; }
                classes = Program.LoadClassesUnlocked();
            }
            if (exam == null)
            {
                SendJson(write, 404, "{\"ok\":false,\"error\":\"未找到测验\"}");
                return;
            }

            string clsId = !string.IsNullOrWhiteSpace(body.class_id) ? body.class_id.Trim() : pending.class_id;
            string stuNo = !string.IsNullOrWhiteSpace(body.student_no) ? body.student_no.Trim() : pending.omr.student_no;
            ClassRecord matchedCls;
            StudentRecord matchedStu = GradingManager.MatchStudent(classes, clsId, stuNo, out matchedCls);
            string stuName = !string.IsNullOrWhiteSpace(body.student_name)
                ? body.student_name.Trim()
                : (matchedStu != null ? matchedStu.name : "");

            var record = GradingManager.CommitScan(exam, matchedCls, matchedStu != null ? matchedStu.no : stuNo, stuName, pending.omr, body.overrides);
            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["record"] = record;
            SendJson(write, 200, Json.Serialize(resp));
        }

        private static void HandleRecordsGet(Dictionary<string, string> query, RawResponseWriter write)
        {
            string examId = query.ContainsKey("exam_id") ? query["exam_id"] : "";
            string classId = query.ContainsKey("class_id") ? query["class_id"] : "";
            var list = GradingManager.ListRecords(examId, classId);

            int done = 0, running = 0, pending = 0, failed = 0, none = 0;
            for (int i = 0; i < list.Count; i++)
            {
                string st = list[i].subjective_status;
                if (st == "done") done++;
                else if (st == "running") running++;
                else if (st == "pending") pending++;
                else if (st == "failed") failed++;
                else none++;
            }

            var stats = new Dictionary<string, object>();
            stats["total_scanned"] = list.Count;
            stats["ai_done"] = done;
            stats["ai_running"] = running;
            stats["ai_pending"] = pending;
            stats["ai_failed"] = failed;
            stats["ai_none"] = none;

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["stats"] = stats;
            resp["records"] = list;
            SendJson(write, 200, Json.Serialize(resp));
        }

        private static void HandleUpdateGradePost(RawHttpRequest req, RawResponseWriter write)
        {
            UpdateGradeRequest body;
            try
            {
                body = Json.Deserialize<UpdateGradeRequest>(Utf8NoBom.GetString(req.Body));
            }
            catch
            {
                SendJson(write, 400, "{\"ok\":false,\"error\":\"请求 JSON 格式错误\"}");
                return;
            }

            string err;
            var updated = GradingManager.UpdateGrade(body, out err);
            if (updated == null)
            {
                SendJson(write, 400, Json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", err ?? "保存失败" } }));
                return;
            }

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["record"] = updated;
            SendJson(write, 200, Json.Serialize(resp));
        }

        private static void HandleDeleteRecordPost(RawHttpRequest req, RawResponseWriter write)
        {
            Dictionary<string, object> body = null;
            try { body = Json.Deserialize<Dictionary<string, object>>(Utf8NoBom.GetString(req.Body)); } catch { }
            string id = (body != null && body.ContainsKey("id")) ? Convert.ToString(body["id"]).Trim() : "";
            bool ok = GradingManager.DeleteRecord(id);
            SendJson(write, 200, "{\"ok\":" + (ok ? "true" : "false") + "}");
        }

        private static void HandleRetryAiPost(RawHttpRequest req, RawResponseWriter write)
        {
            Dictionary<string, object> body = null;
            try { body = Json.Deserialize<Dictionary<string, object>>(Utf8NoBom.GetString(req.Body)); } catch { }
            string examId = (body != null && body.ContainsKey("exam_id")) ? Convert.ToString(body["exam_id"]).Trim() : "";
            string id = (body != null && body.ContainsKey("id")) ? Convert.ToString(body["id"]).Trim() : "";
            int queued = GradingManager.RetryFailedForExam(examId, id);
            SendJson(write, 200, "{\"ok\":true,\"queued\":" + queued + "}");
        }

        private static void HandleImageGet(Dictionary<string, string> query, RawResponseWriter write)
        {
            string examId = query.ContainsKey("exam_id") ? query["exam_id"] : "";
            string id = query.ContainsKey("id") ? query["id"] : "";
            string part = query.ContainsKey("part") ? query["part"] : "sub";
            bool isDownload = query.ContainsKey("download") && query["download"] == "1";
            string path = GradingManager.GetImagePath(examId, id, part);
            if (path == null || !File.Exists(path))
            {
                write(404, "Not Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Image not found"), null);
                return;
            }
            byte[] bytes = File.ReadAllBytes(path);
            var headers = new List<string> { "Cache-Control: no-store" };
            if (isDownload)
            {
                string dlName = "answer_sheet.jpg";
                var rec = GradingManager.GetRecord(id);
                if (rec != null)
                {
                    string tag = string.Equals(part, "hd", StringComparison.OrdinalIgnoreCase) ? "高清答题卡" : (string.Equals(part, "hdr", StringComparison.OrdinalIgnoreCase) ? "页眉" : "主观题");
                    dlName = (rec.student_no ?? "") + "-" + (rec.student_name ?? "学生") + "-" + tag + ".jpg";
                }
                string encoded = Uri.EscapeDataString(dlName);
                headers.Add("Content-Disposition: attachment; filename=\"hd_sheet.jpg\"; filename*=UTF-8''" + encoded);
            }
            write(200, "OK", "image/jpeg", bytes, headers.ToArray());
        }

        private static void HandleScanAnnotationPdfGet(Dictionary<string, string> query, RawResponseWriter write)
        {
            string examId = query.ContainsKey("exam_id") ? query["exam_id"] : "";
            string recordId = query.ContainsKey("id") ? query["id"] : "";
            string mode = query.ContainsKey("mode") ? query["mode"] : "full";
            bool download = query.ContainsKey("download") && query["download"] == "1";

            StudentGradeRecord rec = GradingManager.GetRecord(recordId);
            if (rec == null || (!string.IsNullOrEmpty(examId) && rec.exam_id != examId))
            {
                write(404, "Not Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("未找到该学生成绩记录"), null);
                return;
            }

            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (Program.DataLock)
            {
                classes = Program.LoadClassesUnlocked();
                exams = Program.LoadExamsUnlocked();
            }
            var exam = exams.Find(delegate(ExamRecord e) { return e.id == rec.exam_id; });
            var allRecords = GradingManager.ListRecords("", "");

            byte[] pdfBytes = AnnotationPdf.GenerateForStudent(exam, rec, classes, exams, allRecords, mode);
            string fname = (string.IsNullOrWhiteSpace(rec.student_no) ? "000" : rec.student_no.Trim()) + "_" +
                           (string.IsNullOrWhiteSpace(rec.student_name) ? "学生" : rec.student_name.Trim()) + "_留痕批注.pdf";
            string disp = download ? "attachment" : "inline";
            write(200, "OK", "application/pdf", pdfBytes, new string[] {
                "Cache-Control: no-store",
                "Content-Disposition: " + disp + "; filename*=UTF-8''" + Uri.EscapeDataString(fname)
            });
        }

        private static void HandleHdZipGet(Dictionary<string, string> query, RawResponseWriter write)
        {
            string examId = query.ContainsKey("exam_id") ? query["exam_id"] : "";
            string examTitle;
            int fileCount;
            byte[] zipBytes = GradingManager.BuildHdZipForExam(examId, out examTitle, out fileCount);
            if (zipBytes == null || fileCount == 0)
            {
                SendJson(write, 404, "{\"ok\":false,\"error\":\"当前测验暂无已保存的高清答题卡图片\"}");
                return;
            }
            string encoded = Uri.EscapeDataString(examTitle + "-高清答题卡.zip");
            write(200, "OK", "application/zip", zipBytes, new string[]
            {
                "Cache-Control: no-store",
                "Content-Disposition: attachment; filename=\"hd_sheets.zip\"; filename*=UTF-8''" + encoded
            });
        }

        private static bool IsAuthorized(RawHttpRequest req)
        {
            string scanCookie = GetCookie(req, ScanCookieName);
            if (!string.IsNullOrEmpty(scanCookie))
            {
                string hash = Sha256Hex(scanCookie);
                lock (ConfigLock)
                {
                    if (_config != null && _config.session_hashes != null)
                    {
                        for (int i = 0; i < _config.session_hashes.Count; i++)
                        {
                            if (FixedEq(_config.session_hashes[i], hash)) return true;
                        }
                    }
                }
            }

            // Also accept desktop main login session cookie when viewing /mobile on port 8666
            string mainCookie = GetCookie(req, "ypb_session");
            if (!string.IsNullOrEmpty(mainCookie))
            {
                if (Program.GetAuthenticatedUsernameByToken(mainCookie) != null) return true;
            }
            return false;
        }

        private static bool IsValidPairToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            lock (ConfigLock)
            {
                return _config != null && FixedEq(_config.pair_token, token.Trim());
            }
        }

        private static string IssueScanSessionCookie()
        {
            byte[] b = new byte[32];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            string token = BytesToHex(b);
            string hash = Sha256Hex(token);
            lock (ConfigLock)
            {
                if (_config.session_hashes == null) _config.session_hashes = new List<string>();
                _config.session_hashes.Add(hash);
                if (_config.session_hashes.Count > 30)
                {
                    _config.session_hashes.RemoveRange(0, _config.session_hashes.Count - 30);
                }
                SavePairConfigUnlocked();
            }
            return token;
        }

        private static void ServeWebFile(RawResponseWriter write, string fileName, string contentType, string cacheControl)
        {
            string full = Path.Combine(_webDir, fileName);
            if (!File.Exists(full))
            {
                write(404, "Not Found", "text/plain; charset=utf-8", Utf8NoBom.GetBytes("Missing " + fileName), null);
                return;
            }
            byte[] data = File.ReadAllBytes(full);
            write(200, "OK", contentType, data, new string[] { "Cache-Control: " + cacheControl });
        }

        private static void SendJson(RawResponseWriter write, int status, string json)
        {
            string reason = status == 200 ? "OK" : (status == 400 ? "Bad Request" : (status == 401 ? "Unauthorized" : (status == 403 ? "Forbidden" : "Not Found")));
            write(status, reason, "application/json; charset=utf-8", Utf8NoBom.GetBytes(json), new string[] { "Cache-Control: no-store" });
        }

        private static RawHttpRequest ReadHttpRequest(Stream stream, bool isHttps)
        {
            // Read headers up to \r\n\r\n
            var hdrBuf = new MemoryStream();
            int state = 0;
            byte[] one = new byte[1];
            int totalHdr = 0;
            while (totalHdr < 65536)
            {
                int n = stream.Read(one, 0, 1);
                if (n <= 0) return null;
                byte b = one[0];
                hdrBuf.WriteByte(b);
                totalHdr++;

                if ((state == 0 || state == 2) && b == 13) state++;
                else if (state == 1 && b == 10) state = 2;
                else if (state == 3 && b == 10) break;
                else state = (b == 13) ? 1 : 0;
            }

            string hdrText = Encoding.ASCII.GetString(hdrBuf.ToArray());
            string[] lines = hdrText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrEmpty(lines[0])) return null;

            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return null;

            var req = new RawHttpRequest();
            req.Method = reqLine[0].Trim();
            req.RawUrl = reqLine[1].Trim();
            req.IsHttps = isHttps;

            int qIdx = req.RawUrl.IndexOf('?');
            if (qIdx >= 0)
            {
                req.Path = req.RawUrl.Substring(0, qIdx);
                req.QueryString = req.RawUrl.Substring(qIdx + 1);
            }
            else
            {
                req.Path = req.RawUrl;
                req.QueryString = "";
            }

            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line)) break;
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    req.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }
            }

            int contentLen = 0;
            if (req.Headers.ContainsKey("Content-Length"))
            {
                int.TryParse(req.Headers["Content-Length"], NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLen);
            }
            if (contentLen > MaxBodyBytes) return null;
            if (contentLen > 0)
            {
                byte[] body = new byte[contentLen];
                int offset = 0;
                while (offset < contentLen)
                {
                    int r = stream.Read(body, offset, contentLen - offset);
                    if (r <= 0) break;
                    offset += r;
                }
                req.Body = body;
            }
            return req;
        }

        private static void WriteResponse(Stream stream, int status, string statusText, string contentType, byte[] body, string[] extraHeaders)
        {
            if (body == null) body = new byte[0];
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(statusText).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Connection: close\r\n");
            if (extraHeaders != null)
            {
                for (int i = 0; i < extraHeaders.Length; i++)
                {
                    if (!string.IsNullOrEmpty(extraHeaders[i]))
                        sb.Append(extraHeaders[i]).Append("\r\n");
                }
            }
            sb.Append("\r\n");
            byte[] hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(hdrBytes, 0, hdrBytes.Length);
            if (body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static Dictionary<string, string> ParseQuery(string qs)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(qs)) return dict;
            string[] pairs = qs.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (string.IsNullOrEmpty(pair)) continue;
                int eq = pair.IndexOf('=');
                string k = eq >= 0 ? pair.Substring(0, eq) : pair;
                string v = eq >= 0 ? pair.Substring(eq + 1) : "";
                dict[Uri.UnescapeDataString(k.Replace('+', ' '))] = Uri.UnescapeDataString(v.Replace('+', ' '));
            }
            return dict;
        }

        private static string GetCookie(RawHttpRequest req, string name)
        {
            if (!req.Headers.ContainsKey("Cookie")) return null;
            string raw = req.Headers["Cookie"];
            string[] parts = raw.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                int eq = p.IndexOf('=');
                if (eq > 0 && string.Equals(p.Substring(0, eq).Trim(), name, StringComparison.Ordinal))
                {
                    return p.Substring(eq + 1).Trim();
                }
            }
            return null;
        }

        private static string ExtractBoundary(string contentType)
        {
            if (string.IsNullOrEmpty(contentType)) return null;
            string[] parts = contentType.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                if (p.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
                {
                    string b = p.Substring("boundary=".Length).Trim();
                    if (b.Length >= 2 && b[0] == '"' && b[b.Length - 1] == '"') b = b.Substring(1, b.Length - 2);
                    return b;
                }
            }
            return null;
        }

        private static List<MultipartPart> ParseMultipart(byte[] body, string boundary)
        {
            var result = new List<MultipartPart>();
            byte[] marker = Encoding.ASCII.GetBytes("--" + boundary);
            byte[] headerEndMarker = new byte[] { 13, 10, 13, 10 };

            int pos = IndexOfBytes(body, marker, 0);
            while (pos >= 0)
            {
                int after = pos + marker.Length;
                if (after + 1 < body.Length && body[after] == '-' && body[after + 1] == '-') break;
                if (after + 1 < body.Length && body[after] == 13 && body[after + 1] == 10) after += 2;
                else if (after < body.Length && body[after] == 10) after += 1;

                int hdrEnd = IndexOfBytes(body, headerEndMarker, after);
                if (hdrEnd < 0) break;
                string hdrText = Utf8NoBom.GetString(body, after, hdrEnd - after);
                int dataStart = hdrEnd + 4;
                int nextPos = IndexOfBytes(body, marker, dataStart);
                if (nextPos < 0) break;

                int dataEnd = nextPos;
                if (dataEnd >= dataStart + 2 && body[dataEnd - 2] == 13 && body[dataEnd - 1] == 10) dataEnd -= 2;
                else if (dataEnd >= dataStart + 1 && body[dataEnd - 1] == 10) dataEnd -= 1;

                string name = ExtractDispositionParam(hdrText, "name");
                string fileName = ExtractDispositionParam(hdrText, "filename");
                byte[] data = new byte[Math.Max(0, dataEnd - dataStart)];
                if (data.Length > 0) Buffer.BlockCopy(body, dataStart, data, 0, data.Length);
                result.Add(new MultipartPart { Name = name, FileName = fileName, Data = data });
                pos = nextPos;
            }
            return result;
        }

        private static string ExtractDispositionParam(string headersText, string paramName)
        {
            string[] lines = headersText.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase))
                {
                    string token = paramName + "=\"";
                    int idx = line.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int s = idx + token.Length;
                        int e = line.IndexOf('"', s);
                        if (e >= s) return line.Substring(s, e - s);
                    }
                }
            }
            return null;
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
        {
            if (needle.Length == 0 || haystack.Length < needle.Length) return -1;
            int limit = haystack.Length - needle.Length;
            for (int i = start; i <= limit; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        private static string Sha256Hex(string input)
        {
            using (var sha = SHA256.Create())
            {
                return BytesToHex(sha.ComputeHash(Utf8NoBom.GetBytes(input ?? "")));
            }
        }

        private static string BytesToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private static bool FixedEq(string a, string b)
        {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private class PrefixedStream : Stream
        {
            private readonly Stream _inner;
            private bool _hasPrefix;
            private readonly byte _prefix;

            public PrefixedStream(Stream inner, byte prefix)
            {
                _inner = inner;
                _prefix = prefix;
                _hasPrefix = true;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return _inner.CanWrite; } }
            public override bool CanTimeout { get { return _inner.CanTimeout; } }
            public override int ReadTimeout { get { return _inner.ReadTimeout; } set { _inner.ReadTimeout = value; } }
            public override int WriteTimeout { get { return _inner.WriteTimeout; } set { _inner.WriteTimeout = value; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { _inner.Flush(); }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { _inner.Write(buffer, offset, count); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_hasPrefix && count > 0)
                {
                    buffer[offset] = _prefix;
                    _hasPrefix = false;
                    return 1;
                }
                return _inner.Read(buffer, offset, count);
            }
        }

        private class BufferedReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly byte[] _prefix;
            private int _pos;

            public BufferedReadStream(Stream inner, byte[] prefix)
            {
                _inner = inner;
                _prefix = prefix ?? new byte[0];
                _pos = 0;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_pos < _prefix.Length && count > 0)
                {
                    int n = Math.Min(count, _prefix.Length - _pos);
                    Buffer.BlockCopy(_prefix, _pos, buffer, offset, n);
                    _pos += n;
                    return n;
                }
                return _inner.Read(buffer, offset, count);
            }
        }
    }
}
