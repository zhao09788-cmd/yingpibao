using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace YingPiBao
{
    public class AuthConfig
    {
        public string key_salt { get; set; }
        public string key_hash { get; set; }
        public string invite_salt { get; set; }
        public string invite_hash { get; set; }
    }

    public class UserRecord
    {
        public string username { get; set; }
        public string password_salt { get; set; }
        public string password_hash { get; set; }
        public string created_at { get; set; }
    }

    public class SessionRecord
    {
        public string token_hash { get; set; }
        public string username { get; set; }
        public string expires_at { get; set; }
    }

    public class ClassRecord
    {
        public string id { get; set; }
        public int grade { get; set; }
        public int class_no { get; set; }
        public string name { get; set; }
        public string short_name { get; set; }
        public string created_at { get; set; }
        public List<StudentRecord> students { get; set; }

        public ClassRecord()
        {
            students = new List<StudentRecord>();
        }
    }

    public class CreateClassRequest
    {
        public int grade { get; set; }
        public int class_no { get; set; }
        public List<StudentRecord> students { get; set; }
    }

    public class UpdateRosterRequest
    {
        public string id { get; set; }
        public string mode { get; set; }
        public List<StudentRecord> students { get; set; }
    }

    public class DeleteClassRequest
    {
        public string id { get; set; }
    }

    public class SaveSettingsRequest
    {
        public string api_base_url { get; set; }
        public string api_key { get; set; }
        public bool clear_api_key { get; set; }
        public string model { get; set; }
        public string teacher_name { get; set; }
        public string scan_exe_path { get; set; }
        public string scan_output_dir { get; set; }
    }

    public class DeleteExamRequest
    {
        public string id { get; set; }
    }

    internal class MultipartPart
    {
        public string Name;
        public string FileName;
        public byte[] Data;
    }

    internal static class Program
    {
        private const int MaxBodyBytes = 31457280; // 30 MB
        private const int SessionDays = 90;
        private const int SessionMaxAgeSeconds = 7776000; // 90 * 86400
        private const string SessionCookieName = "ypb_session";

        internal static readonly object DataLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static string _baseDir;
        private static string _dataDir;
        private static string _secretsDir;
        private static string _webDir;
        private static string _authConfigPath;
        private static string _usersPath;
        private static string _sessionsPath;
        private static string _dashboardPath;
        private static string _classesPath;
        private static string _settingsPath;
        private static string _examsPath;
        private static AuthConfig _authConfig;

        private static void Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls;
            }
            catch { }

            _baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _dataDir = Path.Combine(_baseDir, "data");
            _secretsDir = Path.Combine(_baseDir, "secrets");
            _webDir = Path.Combine(_baseDir, "web");
            _authConfigPath = Path.Combine(_dataDir, "auth_config.json");
            _usersPath = Path.Combine(_dataDir, "users.json");
            _sessionsPath = Path.Combine(_dataDir, "sessions.json");
            _dashboardPath = Path.Combine(_dataDir, "dashboard.json");
            _classesPath = Path.Combine(_dataDir, "classes.json");
            _settingsPath = Path.Combine(_dataDir, "settings.json");
            _examsPath = Path.Combine(_dataDir, "exams.json");

            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(_secretsDir);

            EnsureSecretsAndConfig();
            EnsureJsonArrayFile(_usersPath);
            EnsureJsonArrayFile(_sessionsPath);
            EnsureJsonArrayFile(_classesPath);
            EnsureJsonArrayFile(_examsPath);
            EnsureSettingsFile();
            EnsureDashboardData();
            GradingManager.Initialize(_dataDir);
            AnalyticsEngine.Initialize(_dataDir);
            ScanServer.InitializeAndStart(_secretsDir, _webDir);

            var listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:8667/");
            listener.Start();

            ScanServer.StartHttpsProxy(8666, 8667);

            Console.WriteLine("英批宝 服务已启动: https://localhost:8666 （HTTP 自动跳转 HTTPS）");

            while (listener.IsListening)
            {
                try
                {
                    var context = listener.GetContext();
                    ThreadPool.QueueUserWorkItem(HandleContext, context);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Listener error: " + ex.Message);
                }
            }
        }

        private static void EnsureSecretsAndConfig()
        {
            lock (DataLock)
            {
                if (File.Exists(_authConfigPath))
                {
                    string raw = File.ReadAllText(_authConfigPath, Utf8NoBom);
                    _authConfig = Json.Deserialize<AuthConfig>(raw);
                    if (_authConfig != null &&
                        !string.IsNullOrEmpty(_authConfig.key_salt) &&
                        !string.IsNullOrEmpty(_authConfig.key_hash) &&
                        !string.IsNullOrEmpty(_authConfig.invite_salt) &&
                        !string.IsNullOrEmpty(_authConfig.invite_hash))
                    {
                        return;
                    }
                }

                byte[] keyBytes = RandomBytes(64);
                string keyPlain = Convert.ToBase64String(keyBytes);
                string invitePlain = GenerateInviteCode(32);

                string keyFilePath = Path.Combine(_secretsDir, "yingpibao.key");
                string inviteFilePath = Path.Combine(_secretsDir, "invite_code.txt");

                WriteAllTextAtomic(keyFilePath, keyPlain);
                WriteAllTextAtomic(inviteFilePath, invitePlain);

                string keySalt = ToHex(RandomBytes(16));
                string inviteSalt = ToHex(RandomBytes(16));

                _authConfig = new AuthConfig
                {
                    key_salt = keySalt,
                    key_hash = Sha256Hex(keySalt + ":" + keyPlain),
                    invite_salt = inviteSalt,
                    invite_hash = Sha256Hex(inviteSalt + ":" + invitePlain)
                };

                WriteAllTextAtomic(_authConfigPath, Json.Serialize(_authConfig));
                Console.WriteLine("本地密钥与邀请码已初始化至 secrets 目录。");
            }
        }

        private static void EnsureJsonArrayFile(string path)
        {
            lock (DataLock)
            {
                if (!File.Exists(path))
                {
                    WriteAllTextAtomic(path, "[]");
                }
            }
        }

        private static void EnsureSettingsFile()
        {
            lock (DataLock)
            {
                if (!File.Exists(_settingsPath))
                {
                    WriteAllTextAtomic(_settingsPath, Json.Serialize(new AppSettings()));
                }
            }
        }

        internal static AppSettings LoadSettingsUnlocked()
        {
            if (!File.Exists(_settingsPath)) return new AppSettings();
            string raw = File.ReadAllText(_settingsPath, Utf8NoBom);
            var s = Json.Deserialize<AppSettings>(raw) ?? new AppSettings();
            if (string.IsNullOrWhiteSpace(s.api_base_url)) s.api_base_url = "https://api.deepseek.com";
            if (string.IsNullOrWhiteSpace(s.model)) s.model = "deepseek-flash";
            if (s.api_key == null) s.api_key = "";
            return s;
        }

        private static void SaveSettingsUnlocked(AppSettings s)
        {
            WriteAllTextAtomic(_settingsPath, Json.Serialize(s));
        }

        internal static List<ExamRecord> LoadExamsUnlocked()
        {
            if (!File.Exists(_examsPath)) return new List<ExamRecord>();
            string raw = File.ReadAllText(_examsPath, Utf8NoBom);
            var list = Json.Deserialize<List<ExamRecord>>(raw) ?? new List<ExamRecord>();
            list.Sort(delegate(ExamRecord a, ExamRecord b)
            {
                return string.Compare(b.created_at ?? "", a.created_at ?? "", StringComparison.Ordinal);
            });
            return list;
        }

        private static void SaveExamsUnlocked(List<ExamRecord> exams)
        {
            exams.Sort(delegate(ExamRecord a, ExamRecord b)
            {
                return string.Compare(b.created_at ?? "", a.created_at ?? "", StringComparison.Ordinal);
            });
            WriteAllTextAtomic(_examsPath, Json.Serialize(exams));
        }

        private static string GetTeacherNameFromDashboardUnlocked()
        {
            try
            {
                if (!File.Exists(_dashboardPath)) return "老师";
                var dict = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_dashboardPath, Utf8NoBom));
                if (dict != null && dict.ContainsKey("teacher_name") && dict["teacher_name"] != null)
                {
                    string n = Convert.ToString(dict["teacher_name"]).Trim();
                    if (n.Length > 0) return n;
                }
            }
            catch { }
            return "老师";
        }

        private static void SetTeacherNameInDashboardUnlocked(string teacherName)
        {
            if (!File.Exists(_dashboardPath)) EnsureDashboardData();
            var dict = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_dashboardPath, Utf8NoBom))
                       ?? new Dictionary<string, object>();
            dict["teacher_name"] = teacherName;
            WriteAllTextAtomic(_dashboardPath, Json.Serialize(dict));
        }

        private static void EnsureDashboardData()
        {
            lock (DataLock)
            {
                if (File.Exists(_dashboardPath)) return;
                WriteAllTextAtomic(_dashboardPath, "{\"teacher_name\":\"老师\"}");
            }
        }

        private static string GenerateInviteCode(int length)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
            int maxValid = (256 / alphabet.Length) * alphabet.Length; // 248
            var sb = new StringBuilder(length);
            using (var rng = new RNGCryptoServiceProvider())
            {
                byte[] buf = new byte[64];
                while (sb.Length < length)
                {
                    rng.GetBytes(buf);
                    for (int i = 0; i < buf.Length && sb.Length < length; i++)
                    {
                        if (buf[i] < maxValid)
                        {
                            sb.Append(alphabet[buf[i] % alphabet.Length]);
                        }
                    }
                }
            }
            return sb.ToString();
        }

        private static byte[] RandomBytes(int count)
        {
            byte[] buf = new byte[count];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(buf);
            }
            return buf;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                sb.Append(bytes[i].ToString("x2"));
            }
            return sb.ToString();
        }

        private static string Sha256Hex(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Utf8NoBom.GetBytes(input));
                return ToHex(hash);
            }
        }

        private static string HashPassword(string password, string saltHex)
        {
            byte[] saltBytes = FromHex(saltHex);
            using (var pbkdf2 = new Rfc2898DeriveBytes(password, saltBytes, 100000))
            {
                return ToHex(pbkdf2.GetBytes(32));
            }
        }

        internal static bool VerifyAccountPassword(string username, string password, out string matchedUsername, out bool hasRegisteredUsers)
        {
            matchedUsername = null;
            hasRegisteredUsers = false;
            if (string.IsNullOrEmpty(password)) return false;

            List<UserRecord> users;
            lock (DataLock)
            {
                users = LoadUsersUnlocked();
            }
            hasRegisteredUsers = users != null && users.Count > 0;
            if (!hasRegisteredUsers) return false;

            string targetUser = (username ?? "").Trim();
            for (int i = 0; i < users.Count; i++)
            {
                var u = users[i];
                if (u == null || string.IsNullOrEmpty(u.password_salt) || string.IsNullOrEmpty(u.password_hash)) continue;
                if (targetUser.Length > 0 && !string.Equals(u.username, targetUser, StringComparison.OrdinalIgnoreCase)) continue;
                string computedHash = HashPassword(password, u.password_salt);
                if (FixedTimeEquals(computedHash, u.password_hash))
                {
                    matchedUsername = u.username;
                    return true;
                }
            }
            return false;
        }

        private static byte[] FromHex(string hex)
        {
            byte[] result = new byte[hex.Length / 2];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return result;
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            byte[] ba = Utf8NoBom.GetBytes(a);
            byte[] bb = Utf8NoBom.GetBytes(b);
            int diff = ba.Length ^ bb.Length;
            int len = Math.Min(ba.Length, bb.Length);
            for (int i = 0; i < len; i++)
            {
                diff |= ba[i] ^ bb[i];
            }
            return diff == 0;
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private static void WriteAllTextAtomic(string path, string content)
        {
            string tmpPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmpPath, content, Utf8NoBom);
            if (File.Exists(path))
            {
                File.Replace(tmpPath, path, null);
            }
            else
            {
                File.Move(tmpPath, path);
            }
        }

        private static List<UserRecord> LoadUsersUnlocked()
        {
            if (!File.Exists(_usersPath)) return new List<UserRecord>();
            string raw = File.ReadAllText(_usersPath, Utf8NoBom);
            var list = Json.Deserialize<List<UserRecord>>(raw);
            return list ?? new List<UserRecord>();
        }

        private static void SaveUsersUnlocked(List<UserRecord> users)
        {
            WriteAllTextAtomic(_usersPath, Json.Serialize(users));
        }

        private static List<SessionRecord> LoadAndPruneSessionsUnlocked()
        {
            if (!File.Exists(_sessionsPath)) return new List<SessionRecord>();
            string raw = File.ReadAllText(_sessionsPath, Utf8NoBom);
            var list = Json.Deserialize<List<SessionRecord>>(raw) ?? new List<SessionRecord>();
            DateTime now = DateTime.UtcNow;
            var valid = new List<SessionRecord>();
            bool changed = false;
            foreach (var s in list)
            {
                DateTime exp;
                if (s != null && !string.IsNullOrEmpty(s.token_hash) && !string.IsNullOrEmpty(s.username) &&
                    DateTime.TryParse(s.expires_at, null, System.Globalization.DateTimeStyles.RoundtripKind, out exp) &&
                    exp > now)
                {
                    valid.Add(s);
                }
                else
                {
                    changed = true;
                }
            }
            if (changed)
            {
                WriteAllTextAtomic(_sessionsPath, Json.Serialize(valid));
            }
            return valid;
        }

        private static void SaveSessionsUnlocked(List<SessionRecord> sessions)
        {
            WriteAllTextAtomic(_sessionsPath, Json.Serialize(sessions));
        }

        internal static List<ClassRecord> LoadClassesUnlocked()
        {
            if (!File.Exists(_classesPath)) return new List<ClassRecord>();
            string raw = File.ReadAllText(_classesPath, Utf8NoBom);
            var list = Json.Deserialize<List<ClassRecord>>(raw) ?? new List<ClassRecord>();
            list.Sort(delegate(ClassRecord a, ClassRecord b)
            {
                int g = a.grade.CompareTo(b.grade);
                return g != 0 ? g : a.class_no.CompareTo(b.class_no);
            });
            return list;
        }

        private static void SaveClassesUnlocked(List<ClassRecord> classes)
        {
            classes.Sort(delegate(ClassRecord a, ClassRecord b)
            {
                int g = a.grade.CompareTo(b.grade);
                return g != 0 ? g : a.class_no.CompareTo(b.class_no);
            });
            WriteAllTextAtomic(_classesPath, Json.Serialize(classes));
        }

        private static string GradeToChineseShort(int grade)
        {
            string[] names = new string[] { "", "一", "二", "三", "四", "五", "六", "七", "八", "九" };
            if (grade >= 1 && grade <= 9) return names[grade];
            return grade.ToString();
        }

        private static List<StudentRecord> NormalizeStudentsList(List<StudentRecord> input)
        {
            var seen = new Dictionary<string, StudentRecord>(StringComparer.Ordinal);
            if (input != null)
            {
                for (int i = 0; i < input.Count; i++)
                {
                    var st = input[i];
                    if (st == null) continue;
                    string normNo = RosterParser.NormalizeStudentNo(st.no, false);
                    string cleanName = RosterParser.CleanName(st.name);
                    if (normNo == null || cleanName == null) continue;
                    seen[normNo] = new StudentRecord { no = normNo, name = cleanName };
                }
            }
            var list = new List<StudentRecord>(seen.Values);
            list.Sort(delegate(StudentRecord a, StudentRecord b)
            {
                return string.Compare(a.no, b.no, StringComparison.Ordinal);
            });
            return list;
        }

        internal static string GetAuthenticatedUsernameByToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            string tokenHash = Sha256Hex(token);
            lock (DataLock)
            {
                var sessions = LoadAndPruneSessionsUnlocked();
                foreach (var s in sessions)
                {
                    if (FixedTimeEquals(s.token_hash, tokenHash))
                    {
                        return s.username;
                    }
                }
            }
            return null;
        }

        private static string GetAuthenticatedUsername(HttpListenerRequest request)
        {
            string token = GetCookieValue(request, SessionCookieName);
            return GetAuthenticatedUsernameByToken(token);
        }

        private static string GetCookieValue(HttpListenerRequest request, string cookieName)
        {
            string header = request.Headers["Cookie"];
            if (string.IsNullOrEmpty(header)) return null;
            string[] parts = header.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                int eq = part.IndexOf('=');
                if (eq > 0)
                {
                    string name = part.Substring(0, eq).Trim();
                    if (string.Equals(name, cookieName, StringComparison.Ordinal))
                    {
                        return part.Substring(eq + 1).Trim();
                    }
                }
            }
            return null;
        }

        private static void HandleContext(object state)
        {
            var context = (HttpListenerContext)state;
            var request = context.Request;
            var response = context.Response;

            try
            {
                string path = request.Url.AbsolutePath;
                string method = request.HttpMethod.ToUpperInvariant();

                if (method == "GET" && path == "/ca.cer")
                {
                    if (!string.IsNullOrEmpty(ScanServer.RootCaCerPath) && File.Exists(ScanServer.RootCaCerPath))
                    {
                        byte[] certBytes = File.ReadAllBytes(ScanServer.RootCaCerPath);
                        response.StatusCode = 200;
                        response.ContentType = "application/x-x509-ca-cert";
                        response.AddHeader("Content-Disposition", "attachment; filename=\"YingPiBao-Root-CA.cer\"");
                        response.AddHeader("Cache-Control", "no-cache");
                        response.ContentLength64 = certBytes.Length;
                        response.OutputStream.Write(certBytes, 0, certBytes.Length);
                    }
                    else
                    {
                        response.StatusCode = 404;
                    }
                }
                else if (method == "GET" && path == "/favicon.ico")
                {
                    ServeStaticFile(response, Path.Combine(_webDir, "favicon.ico"), "image/x-icon", "public, max-age=86400");
                }
                else if (method == "GET" && path == "/icon.png")
                {
                    ServeStaticFile(response, Path.Combine(_webDir, "icon.png"), "image/png", "public, max-age=86400");
                }
                else if (method == "GET" && path == "/static/style.css")
                {
                    ServeStaticFile(response, Path.Combine(_webDir, "style.css"), "text/css; charset=utf-8", "no-cache, no-store, must-revalidate");
                }
                else if (method == "GET" && path == "/")
                {
                    HandleHomeGet(request, response);
                }
                else if (method == "GET" && path == "/api/dashboard")
                {
                    HandleDashboardApiGet(request, response);
                }
                else if (method == "GET" && path == "/classes")
                {
                    HandleClassesPageGet(request, response);
                }
                else if (method == "GET" && path == "/api/classes")
                {
                    HandleClassesApiGet(request, response);
                }
                else if (method == "POST" && path == "/api/classes/parse-roster")
                {
                    HandleParseRosterPost(request, response);
                }
                else if (method == "POST" && path == "/api/classes")
                {
                    HandleCreateClassPost(request, response);
                }
                else if (method == "POST" && path == "/api/classes/roster")
                {
                    HandleUpdateRosterPost(request, response);
                }
                else if (method == "POST" && path == "/api/classes/delete")
                {
                    HandleDeleteClassPost(request, response);
                }
                else if (method == "GET" && path == "/settings")
                {
                    HandleWebPageGet(request, response, "settings.html");
                }
                else if (method == "GET" && path == "/api/settings")
                {
                    HandleSettingsApiGet(request, response);
                }
                else if (method == "POST" && path == "/api/settings")
                {
                    HandleSettingsApiPost(request, response);
                }
                else if (method == "POST" && path == "/api/settings/test")
                {
                    HandleSettingsTestPost(request, response);
                }
                else if (method == "GET" && path == "/exams")
                {
                    HandleWebPageGet(request, response, "exams.html");
                }
                else if (method == "GET" && path == "/api/exams")
                {
                    HandleExamsApiGet(request, response);
                }
                else if (method == "POST" && path == "/api/exams/parse-paper")
                {
                    HandleParsePaperPost(request, response);
                }
                else if (method == "POST" && path == "/api/exams")
                {
                    HandleSaveExamPost(request, response);
                }
                else if (method == "POST" && path == "/api/exams/delete")
                {
                    HandleDeleteExamPost(request, response);
                }
                else if (method == "GET" && path == "/api/exams/pdf")
                {
                    HandleExamPdfGet(request, response);
                }
                else if (method == "POST" && path == "/api/exams/pdf-preview")
                {
                    HandleExamPdfPreviewPost(request, response);
                }
                else if (method == "GET" && path == "/api/scanner/status")
                {
                    HandleScannerStatusGet(request, response);
                }
                else if (method == "POST" && path == "/api/scanner/start")
                {
                    HandleScannerStartPost(request, response);
                }
                else if (method == "GET" && path == "/api/scanner/poll")
                {
                    HandleScannerPollGet(request, response);
                }
                else if (method == "GET" && path == "/api/scanner/preview")
                {
                    HandleScannerPreviewGet(request, response);
                }
                else if (method == "POST" && path == "/api/exams/recognize-answers")
                {
                    HandleRecognizeAnswersPost(request, response);
                }
                else if (method == "GET" && path == "/api/scan/connect-info")
                {
                    HandleScanConnectInfoGet(request, response);
                }
                else if (method == "GET" && path == "/api/scan/qr")
                {
                    HandleScanQrGet(request, response);
                }
                else if (path == "/mobile" || path.StartsWith("/api/scan/", StringComparison.Ordinal))
                {
                    DelegateToScanServer(request, response);
                }
                else if (method == "GET" && path == "/analytics")
                {
                    HandleWebPageGet(request, response, "analytics.html");
                }
                else if (method == "GET" && path == "/api/analytics/overview")
                {
                    HandleAnalyticsOverviewGet(request, response);
                }
                else if (method == "GET" && path == "/api/analytics/exam")
                {
                    HandleAnalyticsExamGet(request, response);
                }
                else if (method == "GET" && path == "/api/analytics/student")
                {
                    HandleAnalyticsStudentGet(request, response);
                }
                else if (method == "POST" && path == "/api/analytics/student-ai")
                {
                    HandleAnalyticsStudentAiPost(request, response);
                }
                else if (method == "GET" && path == "/api/annotations/pdf")
                {
                    HandleAnnotationPdfGet(request, response);
                }
                else if (method == "GET" && path == "/api/annotations/batch-pdf")
                {
                    HandleAnnotationBatchPdfGet(request, response);
                }
                else if (method == "GET" && path == "/api/annotations/batch-zip")
                {
                    HandleAnnotationBatchZipGet(request, response);
                }
                else if (method == "POST" && path == "/api/annotations/note")
                {
                    HandleAnnotationNotePost(request, response);
                }
                else if (method == "GET" && path == "/login")
                {
                    HandleLoginGet(request, response);
                }
                else if (method == "POST" && path == "/login")
                {
                    HandleLoginPost(request, response);
                }
                else if (method == "GET" && path == "/register")
                {
                    HandleRegisterGet(response);
                }
                else if (method == "POST" && path == "/register")
                {
                    HandleRegisterPost(request, response);
                }
                else if (method == "POST" && path == "/logout")
                {
                    HandleLogoutPost(request, response);
                }
                else
                {
                    SendText(response, 404, "Not Found");
                }
            }
            catch (Exception ex)
            {
                try
                {
                    SendText(response, 500, "Server Error");
                }
                catch { }
                Console.Error.WriteLine("Request error: " + ex.Message);
            }
            finally
            {
                try { response.OutputStream.Close(); } catch { }
            }
        }

        private static void ServeStaticFile(HttpListenerResponse response, string filePath, string contentType, string cacheControl)
        {
            if (!File.Exists(filePath))
            {
                SendText(response, 404, "Not Found");
                return;
            }
            byte[] data = File.ReadAllBytes(filePath);
            response.StatusCode = 200;
            response.ContentType = contentType;
            response.ContentLength64 = data.Length;
            response.Headers.Add("Cache-Control", cacheControl);
            response.OutputStream.Write(data, 0, data.Length);
        }

        private static void HandleHomeGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                Redirect(response, 302, "/login");
                return;
            }

            string homePath = Path.Combine(_webDir, "home.html");
            if (!File.Exists(homePath))
            {
                SendText(response, 500, "Home page missing");
                return;
            }

            string html = File.ReadAllText(homePath, Utf8NoBom);
            response.Headers.Add("Cache-Control", "no-store");
            SendHtml(response, 200, html);
        }

        private static void HandleDashboardApiGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"error\":\"unauthorized\"}");
                return;
            }

            string teacherName;
            List<ClassRecord> realClasses;
            List<ExamRecord> realExams;
            lock (DataLock)
            {
                EnsureDashboardData();
                teacherName = GetTeacherNameFromDashboardUnlocked();
                realClasses = LoadClassesUnlocked();
                realExams = LoadExamsUnlocked();
            }

            List<StudentGradeRecord> allRecords = GradingManager.ListRecords("", "");
            var payload = AnalyticsEngine.BuildRealDashboard(username, teacherName, realClasses, realExams, allRecords);
            SendJson(response, 200, Json.Serialize(payload));
        }

        private static void HandleWebPageGet(HttpListenerRequest request, HttpListenerResponse response, string fileName)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                Redirect(response, 302, "/login");
                return;
            }

            string pagePath = Path.Combine(_webDir, fileName);
            if (!File.Exists(pagePath))
            {
                SendText(response, 404, "Page missing");
                return;
            }

            string html = File.ReadAllText(pagePath, Utf8NoBom);
            response.Headers.Add("Cache-Control", "no-store");
            SendHtml(response, 200, html);
        }

        private static void HandleSettingsApiGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"unauthorized\"}");
                return;
            }

            AppSettings s;
            string teacherName;
            lock (DataLock)
            {
                s = LoadSettingsUnlocked();
                teacherName = GetTeacherNameFromDashboardUnlocked();
            }

            string scanExe = CanonScanner.ResolveScanExePath(s);
            string scanDir = CanonScanner.ResolveScanOutputDir(s);
            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["username"] = username;
            resp["api_base_url"] = s.api_base_url;
            resp["has_api_key"] = !string.IsNullOrWhiteSpace(s.api_key);
            resp["masked_api_key"] = DeepSeekClient.MaskApiKey(s.api_key);
            resp["model"] = s.model;
            resp["teacher_name"] = teacherName;
            resp["scan_exe_path"] = scanExe;
            resp["scan_output_dir"] = scanDir;
            resp["scan_exe_exists"] = File.Exists(scanExe);
            resp["scan_dir_exists"] = Directory.Exists(scanDir);
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleSettingsApiPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }

            SaveSettingsRequest req;
            try
            {
                req = Json.Deserialize<SaveSettingsRequest>(Utf8NoBom.GetString(bodyBytes));
            }
            catch
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"JSON 格式错误\"}");
                return;
            }
            if (req == null) req = new SaveSettingsRequest();

            AppSettings saved;
            string savedTeacher;
            lock (DataLock)
            {
                saved = LoadSettingsUnlocked();
                if (req.api_base_url != null)
                {
                    saved.api_base_url = string.IsNullOrWhiteSpace(req.api_base_url)
                        ? "https://api.deepseek.com"
                        : req.api_base_url.Trim();
                }

                if (req.model != null)
                {
                    saved.model = string.IsNullOrWhiteSpace(req.model)
                        ? "deepseek-flash"
                        : req.model.Trim();
                }

                if (req.scan_exe_path != null)
                {
                    saved.scan_exe_path = req.scan_exe_path.Trim();
                }

                if (req.scan_output_dir != null)
                {
                    saved.scan_output_dir = req.scan_output_dir.Trim();
                }

                if (req.clear_api_key)
                {
                    saved.api_key = "";
                }
                else if (!string.IsNullOrWhiteSpace(req.api_key))
                {
                    saved.api_key = req.api_key.Trim();
                }

                SaveSettingsUnlocked(saved);

                if (req.teacher_name != null)
                {
                    string tn = req.teacher_name.Trim();
                    if (tn.Length > 0 && tn.Length <= 20)
                    {
                        SetTeacherNameInDashboardUnlocked(tn);
                    }
                }
                savedTeacher = GetTeacherNameFromDashboardUnlocked();
            }

            string savedScanExe = CanonScanner.ResolveScanExePath(saved);
            string savedScanDir = CanonScanner.ResolveScanOutputDir(saved);
            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["api_base_url"] = saved.api_base_url;
            resp["has_api_key"] = !string.IsNullOrWhiteSpace(saved.api_key);
            resp["masked_api_key"] = DeepSeekClient.MaskApiKey(saved.api_key);
            resp["model"] = saved.model;
            resp["teacher_name"] = savedTeacher;
            resp["scan_exe_path"] = savedScanExe;
            resp["scan_output_dir"] = savedScanDir;
            resp["scan_exe_exists"] = File.Exists(savedScanExe);
            resp["scan_dir_exists"] = Directory.Exists(savedScanDir);
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleSettingsTestPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            SaveSettingsRequest req = null;
            if (TryReadBody(request, out bodyBytes, out tooLarge) && bodyBytes.Length > 0)
            {
                try { req = Json.Deserialize<SaveSettingsRequest>(Utf8NoBom.GetString(bodyBytes)); } catch { }
            }

            AppSettings effective;
            lock (DataLock)
            {
                var stored = LoadSettingsUnlocked();
                effective = new AppSettings
                {
                    api_base_url = (req != null && !string.IsNullOrWhiteSpace(req.api_base_url)) ? req.api_base_url.Trim() : stored.api_base_url,
                    api_key = (req != null && !string.IsNullOrWhiteSpace(req.api_key)) ? req.api_key.Trim() : stored.api_key,
                    model = (req != null && !string.IsNullOrWhiteSpace(req.model)) ? req.model.Trim() : stored.model
                };
            }

            var testRes = DeepSeekClient.TestConnection(effective);
            SendJson(response, 200, Json.Serialize(testRes));
        }

        private static void HandleExamsApiGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"unauthorized\"}");
                return;
            }

            List<ExamRecord> exams;
            List<ClassRecord> classes;
            AppSettings s;
            lock (DataLock)
            {
                exams = LoadExamsUnlocked();
                classes = LoadClassesUnlocked();
                s = LoadSettingsUnlocked();
            }

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["username"] = username;
            resp["exams"] = exams;
            resp["classes"] = classes;
            resp["has_api_key"] = !string.IsNullOrWhiteSpace(s.api_key);
            resp["model"] = s.model;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleParsePaperPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, tooLarge ? 413 : 400, "{\"ok\":false,\"error\":\"文件过大或请求无效\"}");
                return;
            }

            string boundary = ExtractBoundary(request.ContentType);
            if (string.IsNullOrEmpty(boundary))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请使用 multipart/form-data 上传试卷\"}");
                return;
            }

            var parts = ParseMultipart(bodyBytes, boundary);
            string title = "";
            string paperText = "";
            string mode = "ai";
            MultipartPart filePart = null;

            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p.Name == "title") title = Utf8NoBom.GetString(p.Data).Trim();
                else if (p.Name == "paper_text") paperText = Utf8NoBom.GetString(p.Data).Trim();
                else if (p.Name == "mode") mode = Utf8NoBom.GetString(p.Data).Trim().ToLowerInvariant();
                else if (p.Name == "file" && p.Data != null && p.Data.Length > 0) filePart = p;
            }

            if (filePart != null)
            {
                string extractErr;
                string extracted = ExamFileExtractor.ExtractText(filePart.FileName, filePart.Data, out extractErr);
                if (!string.IsNullOrEmpty(extractErr))
                {
                    SendJson(response, 200, Json.Serialize(new ParsePaperResult { ok = false, error = extractErr }));
                    return;
                }
                paperText = string.IsNullOrEmpty(paperText) ? extracted : (extracted + "\n\n" + paperText);
            }

            if (string.IsNullOrWhiteSpace(paperText))
            {
                SendJson(response, 200, Json.Serialize(new ParsePaperResult { ok = false, error = "请上传试卷文件（.doc/.docx/.txt/.md/.pdf）或粘贴试卷内容。" }));
                return;
            }

            ParsePaperResult parsed;
            if (mode == "local")
            {
                parsed = ExamPaperLocalParser.ParseLocally(paperText);
            }
            else
            {
                AppSettings settings;
                lock (DataLock)
                {
                    settings = LoadSettingsUnlocked();
                }
                parsed = DeepSeekClient.ParseExamPaper(settings, title, paperText);
                parsed.paper_text = paperText;
            }
            SendJson(response, 200, Json.Serialize(parsed));
        }

        private static List<ExamSection> NormalizeExamSections(List<ExamSection> rawSections, out double totalScore, out int qCount)
        {
            var cleanSections = new List<ExamSection>();
            totalScore = 0;
            qCount = 0;
            if (rawSections == null) return cleanSections;

            for (int i = 0; i < rawSections.Count; i++)
            {
                var s = rawSections[i];
                if (s == null || s.questions == null || s.questions.Count == 0) continue;
                var cleanSec = new ExamSection();
                cleanSec.title = string.IsNullOrWhiteSpace(s.title) ? ("第 " + (i + 1) + " 大题") : s.title.Trim();
                cleanSec.hide_title = s.hide_title;
                cleanSec.subtitle = s.subtitle == null ? "" : s.subtitle.Trim();
                cleanSec.row_height_mm = (s.row_height_mm >= 8.0 && s.row_height_mm <= 22.0) ? Math.Round(s.row_height_mm, 1) : 0;
                cleanSec.item_gap_mm = (s.item_gap_mm >= 2.5 && s.item_gap_mm <= 22.0) ? Math.Round(s.item_gap_mm, 1) : 0;

                for (int j = 0; j < s.questions.Count; j++)
                {
                    var q = s.questions[j];
                    if (q == null) continue;
                    var cq = new ExamQuestion();
                    cq.no = string.IsNullOrWhiteSpace(q.no) ? (qCount + 1).ToString() : q.no.Trim();
                    string t = (q.type ?? "choice").Trim().ToLowerInvariant();
                    if (t != "choice" && t != "judge" && t != "fill" && t != "short_answer" && t != "essay") t = "choice";
                    cq.type = t;
                    cq.score = q.score >= 0 ? Math.Round(q.score, 2) : 0;
                    cq.prompt_hint = q.prompt_hint == null ? "" : q.prompt_hint.Trim();
                    cq.answer = t == "essay" ? "" : (q.answer == null ? "" : q.answer.Trim());
                    cq.lines = t == "essay" ? (q.lines >= 1 && q.lines <= 24 ? q.lines : 6) : 0;
                    cq.custom_width_mm = (t != "choice" && t != "judge" && t != "essay" && q.custom_width_mm > 0)
                        ? Math.Round(Math.Max(15.0, Math.Min(600.0, q.custom_width_mm)), 1)
                        : 0;
                    cq.force_new_line = (t == "fill" || t == "short_answer") && q.force_new_line;
                    cq.essay_topic = t == "essay" && q.essay_topic != null ? q.essay_topic.Trim() : "";
                    cq.essay_no_lines = t == "essay" && q.essay_no_lines;
                    cq.line_spacing_mm = (t == "essay" && q.line_spacing_mm >= 7.0 && q.line_spacing_mm <= 16.0)
                        ? Math.Round(q.line_spacing_mm, 1)
                        : 0;

                    if (t == "choice")
                    {
                        cq.options = (q.options != null && q.options.Count >= 2) ? q.options : new List<string> { "A", "B", "C", "D" };
                    }
                    else if (t == "judge")
                    {
                        cq.options = new List<string> { "T", "F" };
                    }
                    else
                    {
                        cq.options = new List<string>();
                    }

                    totalScore += cq.score;
                    qCount++;
                    cleanSec.questions.Add(cq);
                }
                if (cleanSec.questions.Count > 0) cleanSections.Add(cleanSec);
            }
            return cleanSections;
        }

        private static void HandleSaveExamPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }

            ExamRecord req;
            try
            {
                req = Json.Deserialize<ExamRecord>(Utf8NoBom.GetString(bodyBytes));
            }
            catch
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"JSON 格式错误\"}");
                return;
            }

            if (req == null || string.IsNullOrWhiteSpace(req.title))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请输入考试名称\"}");
                return;
            }

            double totalScore;
            int qCount;
            var cleanSections = NormalizeExamSections(req.sections, out totalScore, out qCount);

            if (qCount == 0)
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请至少包含一道题目\"}");
                return;
            }

            string orderErr;
            if (!ExamStructureValidator.ValidateOrder(cleanSections, out orderErr))
            {
                var errResp = new Dictionary<string, object>();
                errResp["ok"] = false;
                errResp["error"] = orderErr;
                SendJson(response, 400, Json.Serialize(errResp));
                return;
            }

            ExamRecord saved;
            lock (DataLock)
            {
                var exams = LoadExamsUnlocked();
                var classes = LoadClassesUnlocked();
                ExamRecord existing = null;
                if (!string.IsNullOrWhiteSpace(req.id))
                {
                    for (int i = 0; i < exams.Count; i++)
                    {
                        if (exams[i].id == req.id) { existing = exams[i]; break; }
                    }
                }

                // Resolve & validate mandatory grade & class bindings (allow existing legacy exams to keep old values when editing sheet layout)
                int targetGrade = req.grade;
                List<string> rawClassIds = req.class_ids ?? new List<string>();
                if (existing != null)
                {
                    if (targetGrade < 1 || targetGrade > 9) targetGrade = existing.grade;
                    if (rawClassIds.Count == 0 && existing.class_ids != null && existing.class_ids.Count > 0)
                        rawClassIds = existing.class_ids;
                }
                else
                {
                    if (targetGrade < 1 || targetGrade > 9)
                    {
                        SendJson(response, 400, "{\"ok\":false,\"error\":\"请选择测验年级（1-9年级）\"}");
                        return;
                    }
                    if (rawClassIds.Count == 0)
                    {
                        SendJson(response, 400, "{\"ok\":false,\"error\":\"请至少选择一个关联班级\"}");
                        return;
                    }
                }

                var validIds = new List<string>();
                var validNames = new List<string>();
                for (int i = 0; i < rawClassIds.Count; i++)
                {
                    string cid = (rawClassIds[i] ?? "").Trim();
                    if (cid.Length == 0 || validIds.Contains(cid)) continue;
                    for (int k = 0; k < classes.Count; k++)
                    {
                        if (classes[k].id == cid)
                        {
                            validIds.Add(classes[k].id);
                            validNames.Add(classes[k].name);
                            break;
                        }
                    }
                }
                if (existing == null && validIds.Count == 0)
                {
                    SendJson(response, 400, "{\"ok\":false,\"error\":\"所选班级不存在，请先在「班级」页面创建班级\"}");
                    return;
                }

                if (existing != null)
                {
                    existing.title = req.title.Trim();
                    existing.sheet_title = req.sheet_title == null ? existing.sheet_title : req.sheet_title.Trim();
                    existing.exam_type = string.IsNullOrWhiteSpace(req.exam_type) ? existing.exam_type : req.exam_type.Trim();
                    if (targetGrade >= 1 && targetGrade <= 9) existing.grade = targetGrade;
                    if (validIds.Count > 0) { existing.class_ids = validIds; existing.class_names = validNames; }
                    existing.date = string.IsNullOrWhiteSpace(req.date) ? existing.date : req.date.Trim();
                    if (req.paper_text != null) existing.paper_text = req.paper_text;
                    existing.sections = cleanSections;
                    existing.total_score = Math.Round(totalScore, 2);
                    existing.question_count = qCount;
                    saved = existing;
                }
                else
                {
                    saved = new ExamRecord
                    {
                        id = "ex_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                        title = req.title.Trim(),
                        sheet_title = req.sheet_title == null ? "" : req.sheet_title.Trim(),
                        exam_type = string.IsNullOrWhiteSpace(req.exam_type) ? "小测" : req.exam_type.Trim(),
                        grade = targetGrade,
                        class_ids = validIds,
                        class_names = validNames,
                        date = string.IsNullOrWhiteSpace(req.date) ? DateTime.Now.ToString("yyyy-MM-dd") : req.date.Trim(),
                        created_at = DateTime.UtcNow.ToString("o"),
                        total_score = Math.Round(totalScore, 2),
                        question_count = qCount,
                        paper_text = req.paper_text ?? "",
                        sections = cleanSections
                    };
                    exams.Add(saved);
                }
                SaveExamsUnlocked(exams);
            }

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["exam"] = saved;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleExamPdfPreviewPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendText(response, 400, "Bad request");
                return;
            }

            ExamRecord req;
            try
            {
                req = Json.Deserialize<ExamRecord>(Utf8NoBom.GetString(bodyBytes));
            }
            catch
            {
                SendText(response, 400, "Invalid JSON");
                return;
            }
            if (req == null)
            {
                SendText(response, 400, "Empty exam");
                return;
            }

            double totalScore;
            int qCount;
            var cleanSections = NormalizeExamSections(req.sections, out totalScore, out qCount);
            if (qCount == 0)
            {
                SendText(response, 400, "No questions");
                return;
            }

            string orderErr;
            if (!ExamStructureValidator.ValidateOrder(cleanSections, out orderErr))
            {
                SendText(response, 400, orderErr);
                return;
            }

            var previewExam = new ExamRecord
            {
                title = string.IsNullOrWhiteSpace(req.title) ? "英语测验答题卡" : req.title.Trim(),
                sheet_title = req.sheet_title == null ? "" : req.sheet_title.Trim(),
                sections = cleanSections
            };

            byte[] pdfBytes = AnswerSheetPdf.Generate(previewExam);
            response.StatusCode = 200;
            response.ContentType = "application/pdf";
            response.Headers.Add("Cache-Control", "no-store");
            response.ContentLength64 = pdfBytes.Length;
            response.OutputStream.Write(pdfBytes, 0, pdfBytes.Length);
        }

        private static void HandleScannerStatusGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            AppSettings settings;
            lock (DataLock)
            {
                settings = LoadSettingsUnlocked();
            }

            string exePath = CanonScanner.ResolveScanExePath(settings);
            string outputDir = CanonScanner.ResolveScanOutputDir(settings);
            var recent = CanonScanner.ListFiles(outputDir, 0, 6, false);

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["exe_path"] = exePath;
            resp["exe_exists"] = File.Exists(exePath);
            resp["output_dir"] = outputDir;
            resp["dir_exists"] = Directory.Exists(outputDir);
            resp["now_ticks"] = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            resp["recent_files"] = recent;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleScannerStartPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            AppSettings settings;
            lock (DataLock)
            {
                settings = LoadSettingsUnlocked();
            }

            string outputDir = CanonScanner.ResolveScanOutputDir(settings);
            long listenSinceTicks = DateTime.UtcNow.AddSeconds(-3).Ticks;
            string exePath;
            bool alreadyRunning;
            string err;
            bool launched = CanonScanner.LaunchOrFocusScanUtility(settings, out exePath, out alreadyRunning, out err);

            var resp = new Dictionary<string, object>();
            resp["ok"] = launched;
            resp["already_running"] = alreadyRunning;
            resp["exe_path"] = exePath;
            resp["output_dir"] = outputDir;
            resp["listen_since_ticks"] = listenSinceTicks.ToString(CultureInfo.InvariantCulture);
            if (!launched) resp["error"] = err;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleScannerPollGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            string sinceRaw = request.QueryString["since"] ?? "0";
            long sinceTicks = 0;
            long.TryParse(sinceRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out sinceTicks);

            AppSettings settings;
            lock (DataLock)
            {
                settings = LoadSettingsUnlocked();
            }

            string outputDir = CanonScanner.ResolveScanOutputDir(settings);
            var files = CanonScanner.ListFiles(outputDir, sinceTicks, 12, sinceTicks > 0);

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["output_dir"] = outputDir;
            resp["files"] = files;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleScannerPreviewGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendText(response, 401, "Unauthorized");
                return;
            }

            string fileName = request.QueryString["file"] ?? "";
            AppSettings settings;
            lock (DataLock)
            {
                settings = LoadSettingsUnlocked();
            }

            string outputDir = CanonScanner.ResolveScanOutputDir(settings);
            string fullPath;
            if (!CanonScanner.TryResolveSafeFilePath(outputDir, fileName, out fullPath))
            {
                SendText(response, 400, "Invalid file");
                return;
            }

            string err;
            byte[] thumb = CanonScanner.BuildThumbnailJpeg(fullPath, out err);
            if (thumb == null || thumb.Length == 0)
            {
                SendText(response, 404, string.IsNullOrEmpty(err) ? "Preview unavailable" : err);
                return;
            }

            response.StatusCode = 200;
            response.ContentType = "image/jpeg";
            response.Headers.Add("Cache-Control", "no-store");
            response.ContentLength64 = thumb.Length;
            response.OutputStream.Write(thumb, 0, thumb.Length);
        }

        private static void HandleRecognizeAnswersPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, tooLarge ? 413 : 400, "{\"ok\":false,\"error\":\"文件过大（超过 30MB）或请求无效\"}");
                return;
            }

            string boundary = ExtractBoundary(request.ContentType);
            if (string.IsNullOrEmpty(boundary))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请使用 multipart/form-data 上传扫描件\"}");
                return;
            }

            var parts = ParseMultipart(bodyBytes, boundary);
            string examTitle = "";
            string sectionsJson = "";
            string scanFilesJson = "";
            var uploadedFiles = new List<MultipartPart>();

            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                if (p.Name == "exam_title") examTitle = Utf8NoBom.GetString(p.Data).Trim();
                else if (p.Name == "sections_json") sectionsJson = Utf8NoBom.GetString(p.Data);
                else if (p.Name == "scan_files_json") scanFilesJson = Utf8NoBom.GetString(p.Data);
                else if ((p.Name == "files" || p.Name == "file") && p.Data != null && p.Data.Length > 0) uploadedFiles.Add(p);
            }

            List<ExamSection> sections = null;
            if (!string.IsNullOrWhiteSpace(sectionsJson))
            {
                try
                {
                    sections = Json.Deserialize<List<ExamSection>>(sectionsJson);
                }
                catch
                {
                    SendJson(response, 400, "{\"ok\":false,\"error\":\"题目清单 JSON 格式无效\"}");
                    return;
                }
            }
            if (sections == null || sections.Count == 0)
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"当前测验没有题目可匹配\"}");
                return;
            }

            AppSettings settings;
            lock (DataLock)
            {
                settings = LoadSettingsUnlocked();
            }
            string outputDir = CanonScanner.ResolveScanOutputDir(settings);

            var allPages = new List<ScanPageImage>();
            var pageErrors = new List<string>();

            if (!string.IsNullOrWhiteSpace(scanFilesJson))
            {
                List<string> scanNames = null;
                try { scanNames = Json.Deserialize<List<string>>(scanFilesJson); } catch { }
                if (scanNames != null)
                {
                    for (int i = 0; i < scanNames.Count && allPages.Count < 8; i++)
                    {
                        string fname = scanNames[i];
                        string fullPath;
                        if (!CanonScanner.TryResolveSafeFilePath(outputDir, fname, out fullPath))
                        {
                            pageErrors.Add("无法访问扫描件：" + fname);
                            continue;
                        }
                        try
                        {
                            byte[] fbytes = File.ReadAllBytes(fullPath);
                            string exErr;
                            var pages = CanonScanner.ExtractPageImages(fname, fbytes, 1800, 8 - allPages.Count, out exErr);
                            if (pages != null && pages.Count > 0) allPages.AddRange(pages);
                            else if (!string.IsNullOrEmpty(exErr)) pageErrors.Add(fname + "：" + exErr);
                        }
                        catch (Exception ex)
                        {
                            pageErrors.Add(fname + " 读取失败：" + ex.Message);
                        }
                    }
                }
            }

            for (int i = 0; i < uploadedFiles.Count && allPages.Count < 8; i++)
            {
                var uf = uploadedFiles[i];
                string exErr;
                var pages = CanonScanner.ExtractPageImages(uf.FileName ?? ("upload_" + (i + 1)), uf.Data, 1800, 8 - allPages.Count, out exErr);
                if (pages != null && pages.Count > 0) allPages.AddRange(pages);
                else if (!string.IsNullOrEmpty(exErr)) pageErrors.Add((uf.FileName ?? "文件") + "：" + exErr);
            }

            if (allPages.Count == 0)
            {
                string errMsg = pageErrors.Count > 0 ? string.Join("；", pageErrors.ToArray()) : "请先扫描或选择教师手写答案文件。";
                SendJson(response, 200, Json.Serialize(new RecognizeAnswersResult { ok = false, error = errMsg }));
                return;
            }

            var recRes = DeepSeekClient.RecognizeHandwrittenAnswers(settings, examTitle, sections, allPages);
            SendJson(response, 200, Json.Serialize(recRes));
        }

        private static void HandleScanConnectInfoGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }
            SendJson(response, 200, Json.Serialize(ScanServer.GetConnectInfo()));
        }

        private static List<StudentGradeRecord> SortAnnotationTargets(List<StudentGradeRecord> list, string sortBy)
        {
            string s = (sortBy ?? "no").Trim().ToLowerInvariant();
            list.Sort(delegate(StudentGradeRecord a, StudentGradeRecord b)
            {
                if (s == "score" || s == "rank" || s == "grade_rank")
                {
                    int cmp = b.total_score.CompareTo(a.total_score);
                    if (cmp != 0) return cmp;
                }
                else if (s == "seq")
                {
                    int cmp = a.scan_seq.CompareTo(b.scan_seq);
                    if (cmp != 0) return cmp;
                }
                int cNo = string.Compare(a.student_no ?? "", b.student_no ?? "", StringComparison.Ordinal);
                return cNo != 0 ? cNo : a.scan_seq.CompareTo(b.scan_seq);
            });
            return list;
        }

        private static void SendPdfBytes(HttpListenerResponse response, byte[] pdfBytes, string fileName, bool download)
        {
            response.StatusCode = 200;
            response.ContentType = "application/pdf";
            response.Headers.Add("Cache-Control", "no-store");
            string disp = download ? "attachment" : "inline";
            response.Headers.Add("Content-Disposition", disp + "; filename*=UTF-8''" + Uri.EscapeDataString(fileName));
            response.ContentLength64 = pdfBytes.Length;
            response.OutputStream.Write(pdfBytes, 0, pdfBytes.Length);
        }

        private static void HandleAnnotationPdfGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null) { SendText(response, 401, "未登录"); return; }

            string examId = request.QueryString["exam_id"] ?? "";
            string recordId = request.QueryString["id"] ?? "";
            string mode = request.QueryString["mode"] ?? "full";
            bool download = request.QueryString["download"] == "1";

            StudentGradeRecord rec = GradingManager.GetRecord(recordId);
            if (rec == null || (!string.IsNullOrEmpty(examId) && rec.exam_id != examId))
            {
                SendText(response, 404, "未找到该学生的成绩记录");
                return;
            }

            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var exam = exams.Find(delegate(ExamRecord e) { return e.id == rec.exam_id; });
            var allRecords = GradingManager.ListRecords("", "");

            byte[] pdfBytes = AnnotationPdf.GenerateForStudent(exam, rec, classes, exams, allRecords, mode);
            string fname = (string.IsNullOrWhiteSpace(rec.student_no) ? "000" : rec.student_no.Trim()) + "_" +
                           (string.IsNullOrWhiteSpace(rec.student_name) ? "学生" : rec.student_name.Trim()) + "_留痕批注.pdf";
            SendPdfBytes(response, pdfBytes, fname, download);
        }

        private static void HandleAnnotationBatchPdfGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null) { SendText(response, 401, "未登录"); return; }

            string examId = request.QueryString["exam_id"] ?? "";
            string classId = request.QueryString["class_id"] ?? "";
            if (string.Equals(classId, "all", StringComparison.OrdinalIgnoreCase)) classId = "";
            string sortBy = request.QueryString["sort"] ?? "no";
            string mode = request.QueryString["mode"] ?? "full";
            bool duplex = request.QueryString["duplex"] == "1" || string.Equals(request.QueryString["duplex"], "true", StringComparison.OrdinalIgnoreCase);
            bool download = request.QueryString["download"] == "1";

            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var exam = exams.Find(delegate(ExamRecord e) { return e.id == examId; });
            if (exam == null) { SendText(response, 404, "未找到测验"); return; }

            var allRecords = GradingManager.ListRecords("", "");
            var targets = new List<StudentGradeRecord>();
            for (int i = 0; i < allRecords.Count; i++)
            {
                var r = allRecords[i];
                if (r.exam_id != examId) continue;
                if (!string.IsNullOrEmpty(classId) && r.class_id != classId) continue;
                targets.Add(r);
            }
            targets = SortAnnotationTargets(targets, sortBy);

            byte[] pdfBytes = AnnotationPdf.GenerateBatchPdf(exam, targets, classes, exams, allRecords, mode, duplex);
            string clsSuffix = "";
            if (!string.IsNullOrEmpty(classId))
            {
                var cls = classes.Find(delegate(ClassRecord c) { return c.id == classId; });
                if (cls != null && !string.IsNullOrWhiteSpace(cls.name)) clsSuffix = "_" + cls.name.Trim();
            }
            string fname = (string.IsNullOrWhiteSpace(exam.title) ? "测验" : exam.title.Trim()) + clsSuffix + "_留痕批注批量打印.pdf";
            SendPdfBytes(response, pdfBytes, fname, download);
        }

        private static void HandleAnnotationBatchZipGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null) { SendText(response, 401, "未登录"); return; }

            string examId = request.QueryString["exam_id"] ?? "";
            string classId = request.QueryString["class_id"] ?? "";
            if (string.Equals(classId, "all", StringComparison.OrdinalIgnoreCase)) classId = "";
            string sortBy = request.QueryString["sort"] ?? "no";
            string mode = request.QueryString["mode"] ?? "full";

            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var exam = exams.Find(delegate(ExamRecord e) { return e.id == examId; });
            if (exam == null) { SendText(response, 404, "未找到测验"); return; }

            var allRecords = GradingManager.ListRecords("", "");
            var targets = new List<StudentGradeRecord>();
            for (int i = 0; i < allRecords.Count; i++)
            {
                var r = allRecords[i];
                if (r.exam_id != examId) continue;
                if (!string.IsNullOrEmpty(classId) && r.class_id != classId) continue;
                targets.Add(r);
            }
            targets = SortAnnotationTargets(targets, sortBy);

            int count;
            byte[] zipBytes = AnnotationPdf.GenerateBatchZip(exam, targets, classes, exams, allRecords, mode, out count);
            string clsSuffix = "";
            if (!string.IsNullOrEmpty(classId))
            {
                var cls = classes.Find(delegate(ClassRecord c) { return c.id == classId; });
                if (cls != null && !string.IsNullOrWhiteSpace(cls.name)) clsSuffix = "_" + cls.name.Trim();
            }
            string fname = (string.IsNullOrWhiteSpace(exam.title) ? "测验" : exam.title.Trim()) + clsSuffix + "_每人留痕批注PDF.zip";
            response.StatusCode = 200;
            response.ContentType = "application/zip";
            response.Headers.Add("Cache-Control", "no-store");
            response.Headers.Add("Content-Disposition", "attachment; filename*=UTF-8''" + Uri.EscapeDataString(fname));
            response.ContentLength64 = zipBytes.Length;
            response.OutputStream.Write(zipBytes, 0, zipBytes.Length);
        }

        private static void HandleAnnotationNotePost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }
            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }
            Dictionary<string, object> body = null;
            try { body = Json.Deserialize<Dictionary<string, object>>(Utf8NoBom.GetString(bodyBytes)); } catch { }
            string id = (body != null && body.ContainsKey("id") && body["id"] != null) ? Convert.ToString(body["id"]).Trim() : "";
            string note = (body != null && body.ContainsKey("teacher_note") && body["teacher_note"] != null) ? Convert.ToString(body["teacher_note"]) : "";

            string err;
            var updated = GradingManager.UpdateTeacherNote(id, note, out err);
            if (updated == null)
            {
                SendJson(response, 404, Json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", err ?? "保存失败" } }));
                return;
            }
            SendJson(response, 200, Json.Serialize(new Dictionary<string, object> {
                { "ok", true },
                { "id", updated.id },
                { "teacher_note", updated.teacher_note ?? "" }
            }));
        }

        private static void HandleAnalyticsOverviewGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }
            int grade = 0;
            int.TryParse(request.QueryString["grade"] ?? "0", out grade);
            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var records = GradingManager.ListRecords("", "");
            var resp = AnalyticsEngine.BuildOverview(classes, exams, records, grade);
            resp["username"] = username;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleAnalyticsExamGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }
            string examId = request.QueryString["id"] ?? "";
            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var records = GradingManager.ListRecords("", "");
            var resp = AnalyticsEngine.BuildExamDetail(examId, classes, exams, records);
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleAnalyticsStudentGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }
            string examId = request.QueryString["exam_id"] ?? "";
            string recordId = request.QueryString["record_id"] ?? "";
            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var records = GradingManager.ListRecords("", "");
            var resp = AnalyticsEngine.BuildStudentReport(examId, recordId, classes, exams, records);
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleAnalyticsStudentAiPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }
            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }
            Dictionary<string, object> body = null;
            try { body = Json.Deserialize<Dictionary<string, object>>(Utf8NoBom.GetString(bodyBytes)); } catch { }
            string examId = (body != null && body.ContainsKey("exam_id")) ? Convert.ToString(body["exam_id"]).Trim() : "";
            string recordId = (body != null && body.ContainsKey("record_id")) ? Convert.ToString(body["record_id"]).Trim() : "";
            bool refresh = body != null && body.ContainsKey("refresh") && Convert.ToBoolean(body["refresh"]);

            AppSettings settings;
            List<ClassRecord> classes;
            List<ExamRecord> exams;
            lock (DataLock)
            {
                settings = LoadSettingsUnlocked();
                classes = LoadClassesUnlocked();
                exams = LoadExamsUnlocked();
            }
            var records = GradingManager.ListRecords("", "");
            string err;
            string text = AnalyticsEngine.GetOrGenerateStudentAiAnalysis(settings, examId, recordId, refresh, classes, exams, records, out err);
            if (string.IsNullOrEmpty(text))
            {
                SendJson(response, 200, Json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", err ?? "生成失败" } }));
                return;
            }
            SendJson(response, 200, Json.Serialize(new Dictionary<string, object> { { "ok", true }, { "ai_analysis", text } }));
        }

        private static void HandleScanQrGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendText(response, 401, "Unauthorized");
                return;
            }
            var info = ScanServer.GetConnectInfo();
            string baseUrl = info.ContainsKey("base_url") ? Convert.ToString(info["base_url"]) : "";
            string svg = ScanServer.RenderQrSvg(baseUrl);
            byte[] data = Utf8NoBom.GetBytes(svg);
            response.StatusCode = 200;
            response.ContentType = "image/svg+xml; charset=utf-8";
            response.Headers.Add("Cache-Control", "no-store");
            response.ContentLength64 = data.Length;
            response.OutputStream.Write(data, 0, data.Length);
        }

        private static void DelegateToScanServer(HttpListenerRequest request, HttpListenerResponse response)
        {
            var raw = new RawHttpRequest();
            raw.Method = request.HttpMethod;
            raw.RawUrl = request.RawUrl;
            raw.Path = request.Url.AbsolutePath;
            raw.QueryString = request.Url.Query.StartsWith("?") ? request.Url.Query.Substring(1) : request.Url.Query;
            raw.IsHttps = false;
            foreach (string key in request.Headers.AllKeys)
            {
                if (!string.IsNullOrEmpty(key)) raw.Headers[key] = request.Headers[key];
            }

            if (request.HasEntityBody)
            {
                byte[] bodyBytes;
                bool tooLarge;
                if (!TryReadBody(request, out bodyBytes, out tooLarge))
                {
                    SendJson(response, tooLarge ? 413 : 400, "{\"ok\":false,\"error\":\"请求过大或无效\"}");
                    return;
                }
                raw.Body = bodyBytes;
            }

            ScanServer.DispatchSharedRoute(raw, delegate(int status, string statusText, string contentType, byte[] body, string[] extraHeaders)
            {
                response.StatusCode = status;
                response.ContentType = contentType;
                if (extraHeaders != null)
                {
                    for (int i = 0; i < extraHeaders.Length; i++)
                    {
                        string h = extraHeaders[i];
                        if (string.IsNullOrEmpty(h)) continue;
                        int colon = h.IndexOf(':');
                        if (colon > 0)
                        {
                            string hn = h.Substring(0, colon).Trim();
                            string hv = h.Substring(colon + 1).Trim();
                            if (string.Equals(hn, "Location", StringComparison.OrdinalIgnoreCase))
                                response.RedirectLocation = hv;
                            else
                                response.Headers.Add(hn, hv);
                        }
                    }
                }
                byte[] safeBody = body ?? new byte[0];
                response.ContentLength64 = safeBody.Length;
                if (safeBody.Length > 0) response.OutputStream.Write(safeBody, 0, safeBody.Length);
            });
        }

        private static void HandleDeleteExamPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }

            DeleteExamRequest req;
            try { req = Json.Deserialize<DeleteExamRequest>(Utf8NoBom.GetString(bodyBytes)); }
            catch
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"JSON 格式错误\"}");
                return;
            }

            if (req == null || string.IsNullOrWhiteSpace(req.id))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"缺少测验 ID\"}");
                return;
            }

            bool removed = false;
            lock (DataLock)
            {
                var exams = LoadExamsUnlocked();
                var keep = new List<ExamRecord>();
                for (int i = 0; i < exams.Count; i++)
                {
                    if (exams[i].id == req.id) removed = true;
                    else keep.Add(exams[i]);
                }
                if (removed) SaveExamsUnlocked(keep);
            }

            if (!removed)
            {
                SendJson(response, 404, "{\"ok\":false,\"error\":\"未找到指定测验\"}");
                return;
            }

            SendJson(response, 200, "{\"ok\":true}");
        }

        private static void HandleExamPdfGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                Redirect(response, 302, "/login");
                return;
            }

            string examId = request.QueryString["id"];
            if (string.IsNullOrWhiteSpace(examId))
            {
                SendText(response, 400, "Missing exam id");
                return;
            }

            ExamRecord exam = null;
            lock (DataLock)
            {
                var exams = LoadExamsUnlocked();
                for (int i = 0; i < exams.Count; i++)
                {
                    if (exams[i].id == examId) { exam = exams[i]; break; }
                }
            }

            if (exam == null)
            {
                SendText(response, 404, "Exam not found");
                return;
            }

            string orderErr;
            if (!ExamStructureValidator.ValidateOrder(exam.sections, out orderErr))
            {
                SendText(response, 400, orderErr);
                return;
            }

            byte[] pdfBytes = AnswerSheetPdf.Generate(exam);
            bool isDownload = string.Equals(request.QueryString["download"], "1", StringComparison.Ordinal);
            string encodedName = Uri.EscapeDataString(exam.title + "-答题卡.pdf");

            response.StatusCode = 200;
            response.ContentType = "application/pdf";
            response.Headers.Add("Cache-Control", "no-store");
            response.Headers.Add("Content-Disposition", (isDownload ? "attachment" : "inline") + "; filename=\"answer_sheet.pdf\"; filename*=UTF-8''" + encodedName);
            response.ContentLength64 = pdfBytes.Length;
            response.OutputStream.Write(pdfBytes, 0, pdfBytes.Length);
        }

        private static void HandleClassesPageGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                Redirect(response, 302, "/login");
                return;
            }

            string pagePath = Path.Combine(_webDir, "classes.html");
            if (!File.Exists(pagePath))
            {
                SendText(response, 500, "Classes page missing");
                return;
            }

            string html = File.ReadAllText(pagePath, Utf8NoBom);
            response.Headers.Add("Cache-Control", "no-store");
            SendHtml(response, 200, html);
        }

        private static void HandleClassesApiGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"error\":\"unauthorized\"}");
                return;
            }

            List<ClassRecord> classes;
            lock (DataLock)
            {
                classes = LoadClassesUnlocked();
            }

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["username"] = username;
            resp["classes"] = classes;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleParseRosterPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, tooLarge ? 413 : 400, tooLarge ? "{\"ok\":false,\"error\":\"文件超过 10MB 限制\"}" : "{\"ok\":false,\"error\":\"请求体读取失败\"}");
                return;
            }

            string boundary = ExtractBoundary(request.ContentType);
            if (string.IsNullOrEmpty(boundary))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请使用 multipart/form-data 上传花名册文件\"}");
                return;
            }

            var parts = ParseMultipart(bodyBytes, boundary);
            MultipartPart filePart = null;
            for (int i = 0; i < parts.Count; i++)
            {
                if (parts[i].Name == "file")
                {
                    filePart = parts[i];
                    break;
                }
            }

            if (filePart == null || filePart.Data == null || filePart.Data.Length == 0)
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请选择需要上传的花名册文件\"}");
                return;
            }

            var parsed = RosterParser.Parse(filePart.FileName, filePart.Data);
            SendJson(response, 200, Json.Serialize(parsed));
        }

        private static void HandleCreateClassPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, tooLarge ? 413 : 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }

            CreateClassRequest req;
            try
            {
                req = Json.Deserialize<CreateClassRequest>(Utf8NoBom.GetString(bodyBytes));
            }
            catch
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"JSON 格式错误\"}");
                return;
            }

            if (req == null || req.grade < 1 || req.grade > 9 || req.class_no < 1 || req.class_no > 20)
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"请选择有效年级（1-9）和班级（1-20）\"}");
                return;
            }

            var normalizedStudents = NormalizeStudentsList(req.students);
            string gradeShort = GradeToChineseShort(req.grade);

            ClassRecord created;
            lock (DataLock)
            {
                var classes = LoadClassesUnlocked();
                for (int i = 0; i < classes.Count; i++)
                {
                    if (classes[i].grade == req.grade && classes[i].class_no == req.class_no)
                    {
                        SendJson(response, 409, "{\"ok\":false,\"error\":\"该年级班级已存在，请直接管理其花名册\"}");
                        return;
                    }
                }

                created = new ClassRecord
                {
                    id = "cls_" + Guid.NewGuid().ToString("N").Substring(0, 12),
                    grade = req.grade,
                    class_no = req.class_no,
                    name = gradeShort + "(" + req.class_no + ")班",
                    short_name = gradeShort + req.class_no,
                    created_at = DateTime.UtcNow.ToString("o"),
                    students = normalizedStudents
                };
                classes.Add(created);
                SaveClassesUnlocked(classes);
            }

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["class_item"] = created;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleUpdateRosterPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, tooLarge ? 413 : 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }

            UpdateRosterRequest req;
            try
            {
                req = Json.Deserialize<UpdateRosterRequest>(Utf8NoBom.GetString(bodyBytes));
            }
            catch
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"JSON 格式错误\"}");
                return;
            }

            if (req == null || string.IsNullOrWhiteSpace(req.id))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"缺少班级 ID\"}");
                return;
            }

            ClassRecord updated = null;
            string mode = string.IsNullOrEmpty(req.mode) ? "replace" : req.mode.ToLowerInvariant();
            lock (DataLock)
            {
                var classes = LoadClassesUnlocked();
                for (int i = 0; i < classes.Count; i++)
                {
                    if (classes[i].id == req.id)
                    {
                        var incoming = NormalizeStudentsList(req.students);
                        if (mode == "merge")
                        {
                            var combined = new List<StudentRecord>();
                            if (classes[i].students != null) combined.AddRange(classes[i].students);
                            combined.AddRange(incoming);
                            classes[i].students = NormalizeStudentsList(combined);
                        }
                        else
                        {
                            classes[i].students = incoming;
                        }
                        updated = classes[i];
                        SaveClassesUnlocked(classes);
                        break;
                    }
                }
            }

            if (updated == null)
            {
                SendJson(response, 404, "{\"ok\":false,\"error\":\"未找到指定班级\"}");
                return;
            }

            var resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["class_item"] = updated;
            SendJson(response, 200, Json.Serialize(resp));
        }

        private static void HandleDeleteClassPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                SendJson(response, 401, "{\"ok\":false,\"error\":\"未登录\"}");
                return;
            }

            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendJson(response, tooLarge ? 413 : 400, "{\"ok\":false,\"error\":\"请求无效\"}");
                return;
            }

            DeleteClassRequest req;
            try
            {
                req = Json.Deserialize<DeleteClassRequest>(Utf8NoBom.GetString(bodyBytes));
            }
            catch
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"JSON 格式错误\"}");
                return;
            }

            if (req == null || string.IsNullOrWhiteSpace(req.id))
            {
                SendJson(response, 400, "{\"ok\":false,\"error\":\"缺少班级 ID\"}");
                return;
            }

            bool removed = false;
            lock (DataLock)
            {
                var classes = LoadClassesUnlocked();
                var keep = new List<ClassRecord>();
                for (int i = 0; i < classes.Count; i++)
                {
                    if (classes[i].id == req.id) removed = true;
                    else keep.Add(classes[i]);
                }
                if (removed) SaveClassesUnlocked(keep);
            }

            if (!removed)
            {
                SendJson(response, 404, "{\"ok\":false,\"error\":\"未找到指定班级\"}");
                return;
            }

            SendJson(response, 200, "{\"ok\":true}");
        }

        private static void HandleSubpageGet(HttpListenerRequest request, HttpListenerResponse response, string path)
        {
            string username = GetAuthenticatedUsername(request);
            if (username == null)
            {
                Redirect(response, 302, "/login");
                return;
            }

            string title = "模块";
            if (path == "/classes") title = "班级";
            else if (path == "/exams") title = "测验";
            else if (path == "/analytics") title = "学情";
            else if (path == "/settings") title = "设置";

            string avatarChar = string.IsNullOrEmpty(username) ? "师" : username.Substring(0, 1).ToUpperInvariant();
            string html =
                "<!DOCTYPE html><html lang=\"zh-CN\"><head>" +
                "<meta charset=\"utf-8\" />" +
                "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />" +
                "<title>英批宝 - " + HtmlEncode(title) + "</title>" +
                "<link rel=\"icon\" href=\"/favicon.ico\" />" +
                "<link rel=\"icon\" type=\"image/png\" href=\"/icon.png\" />" +
                "<link rel=\"stylesheet\" href=\"/static/style.css?v=10\" />" +
                "</head><body>" +
                "<header class=\"topbar\"><div class=\"topbar-inner\">" +
                "<a class=\"brand\" href=\"/\"><img src=\"/icon.png\" alt=\"英批宝图标\" /><span class=\"brand-name\">英批宝</span></a>" +
                "<nav class=\"nav-pills\" aria-label=\"主导航\">" +
                "<a class=\"nav-pill" + (path == "/" ? " active" : "") + "\" href=\"/\">首页</a>" +
                "<a class=\"nav-pill" + (path == "/classes" ? " active" : "") + "\" href=\"/classes\">班级</a>" +
                "<a class=\"nav-pill" + (path == "/exams" ? " active" : "") + "\" href=\"/exams\">测验</a>" +
                "<a class=\"nav-pill" + (path == "/analytics" ? " active" : "") + "\" href=\"/analytics\">学情</a>" +
                "<a class=\"nav-pill" + (path == "/settings" ? " active" : "") + "\" href=\"/settings\">设置</a>" +
                "</nav>" +
                "<div class=\"user-bar\">" +
                "<div class=\"user-chip\"><span class=\"user-avatar\">" + HtmlEncode(avatarChar) + "</span><span>" + HtmlEncode(username) + "</span></div>" +
                "<form method=\"post\" action=\"/logout\" style=\"margin:0;\"><button type=\"submit\" class=\"logout-btn\">退出登录</button></form>" +
                "</div></div></header>" +
                "<main class=\"page\"><section class=\"card placeholder-card\">" +
                "<span class=\"badge badge-teal\">即将上线</span>" +
                "<h2>" + HtmlEncode(title) + "</h2>" +
                "<p>" + HtmlEncode(title) + " 模块开发中，当前可先在首页查看总览。</p>" +
                "<a class=\"btn-primary\" href=\"/\">返回首页</a>" +
                "</section></main></body></html>";

            response.Headers.Add("Cache-Control", "no-store");
            SendHtml(response, 200, html);
        }

        private static void HandleLoginGet(HttpListenerRequest request, HttpListenerResponse response)
        {
            string username = GetAuthenticatedUsername(request);
            if (username != null)
            {
                Redirect(response, 302, "/");
                return;
            }

            string msg = null;
            if (string.Equals(request.QueryString["registered"], "1", StringComparison.Ordinal))
            {
                msg = "注册成功，请登录";
            }

            SendHtml(response, 200, RenderLoginPage(msg, ""));
        }

        private static void HandleLoginPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendText(response, tooLarge ? 413 : 400, tooLarge ? "Payload Too Large" : "Bad Request");
                return;
            }

            string boundary = ExtractBoundary(request.ContentType);
            if (string.IsNullOrEmpty(boundary))
            {
                SendHtml(response, 200, RenderLoginPage("请使用正确的表单提交并上传 .key 文件", ""));
                return;
            }

            List<MultipartPart> parts = ParseMultipart(bodyBytes, boundary);
            string username = "";
            string password = "";
            MultipartPart keyPart = null;

            foreach (var p in parts)
            {
                if (p.Name == "username")
                {
                    username = Utf8NoBom.GetString(p.Data).Trim();
                }
                else if (p.Name == "password")
                {
                    password = Utf8NoBom.GetString(p.Data);
                }
                else if (p.Name == "keyfile")
                {
                    keyPart = p;
                }
            }

            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password) || keyPart == null || keyPart.Data.Length == 0)
            {
                SendHtml(response, 200, RenderLoginPage("请填写用户名、密码并上传 .key 文件", username));
                return;
            }

            if (string.IsNullOrEmpty(keyPart.FileName) || !keyPart.FileName.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
            {
                SendHtml(response, 200, RenderLoginPage("请上传后缀为 .key 的密钥文件", username));
                return;
            }

            string uploadedKey = Utf8NoBom.GetString(keyPart.Data).TrimStart('\uFEFF').Trim('\r', '\n', ' ', '\t');
            string expectedKeyHash;
            string keySalt;
            lock (DataLock)
            {
                keySalt = _authConfig.key_salt;
                expectedKeyHash = _authConfig.key_hash;
            }
            string uploadedKeyHash = Sha256Hex(keySalt + ":" + uploadedKey);
            bool keyValid = FixedTimeEquals(uploadedKeyHash, expectedKeyHash);

            UserRecord matchedUser = null;
            lock (DataLock)
            {
                var users = LoadUsersUnlocked();
                foreach (var u in users)
                {
                    if (string.Equals(u.username, username, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedUser = u;
                        break;
                    }
                }
            }

            bool passwordValid = false;
            if (matchedUser != null)
            {
                string computedHash = HashPassword(password, matchedUser.password_salt);
                passwordValid = FixedTimeEquals(computedHash, matchedUser.password_hash);
            }

            if (!keyValid || matchedUser == null || !passwordValid)
            {
                SendHtml(response, 200, RenderLoginPage("用户名、密码或 .key 文件错误", username));
                return;
            }

            string rawToken = Base64UrlEncode(RandomBytes(32));
            string tokenHash = Sha256Hex(rawToken);
            DateTime expiresAt = DateTime.UtcNow.AddDays(SessionDays);

            lock (DataLock)
            {
                var sessions = LoadAndPruneSessionsUnlocked();
                sessions.Add(new SessionRecord
                {
                    token_hash = tokenHash,
                    username = matchedUser.username,
                    expires_at = expiresAt.ToString("o")
                });
                SaveSessionsUnlocked(sessions);
            }

            response.AppendHeader(
                "Set-Cookie",
                string.Format("{0}={1}; Path=/; HttpOnly; SameSite=Lax; Max-Age={2}", SessionCookieName, rawToken, SessionMaxAgeSeconds)
            );
            Redirect(response, 303, "/");
        }

        private static void HandleRegisterGet(HttpListenerResponse response)
        {
            SendHtml(response, 200, RenderRegisterPage(null, ""));
        }

        private static void HandleRegisterPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            byte[] bodyBytes;
            bool tooLarge;
            if (!TryReadBody(request, out bodyBytes, out tooLarge))
            {
                SendText(response, tooLarge ? 413 : 400, tooLarge ? "Payload Too Large" : "Bad Request");
                return;
            }

            string bodyStr = Utf8NoBom.GetString(bodyBytes);
            var form = ParseFormUrlEncoded(bodyStr);

            string username = form.ContainsKey("username") ? form["username"].Trim() : "";
            string password = form.ContainsKey("password") ? form["password"] : "";
            string inviteCode = form.ContainsKey("invite_code") ? form["invite_code"].Trim() : "";

            if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password) || string.IsNullOrEmpty(inviteCode))
            {
                SendHtml(response, 200, RenderRegisterPage("请完整填写用户名、密码和邀请码", username));
                return;
            }

            if (username.Length > 50 || password.Length > 128)
            {
                SendHtml(response, 200, RenderRegisterPage("用户名或密码长度超出限制", username));
                return;
            }

            string inviteSalt;
            string expectedInviteHash;
            lock (DataLock)
            {
                inviteSalt = _authConfig.invite_salt;
                expectedInviteHash = _authConfig.invite_hash;
            }

            string providedInviteHash = Sha256Hex(inviteSalt + ":" + inviteCode);
            if (!FixedTimeEquals(providedInviteHash, expectedInviteHash))
            {
                SendHtml(response, 200, RenderRegisterPage("邀请码不正确", username));
                return;
            }

            lock (DataLock)
            {
                var users = LoadUsersUnlocked();
                foreach (var u in users)
                {
                    if (string.Equals(u.username, username, StringComparison.OrdinalIgnoreCase))
                    {
                        SendHtml(response, 200, RenderRegisterPage("该用户名已被注册", username));
                        return;
                    }
                }

                string saltHex = ToHex(RandomBytes(16));
                string pwHash = HashPassword(password, saltHex);

                users.Add(new UserRecord
                {
                    username = username,
                    password_salt = saltHex,
                    password_hash = pwHash,
                    created_at = DateTime.UtcNow.ToString("o")
                });
                SaveUsersUnlocked(users);
            }

            Redirect(response, 303, "/login?registered=1");
        }

        private static void HandleLogoutPost(HttpListenerRequest request, HttpListenerResponse response)
        {
            string token = GetCookieValue(request, SessionCookieName);
            if (!string.IsNullOrEmpty(token))
            {
                string tokenHash = Sha256Hex(token);
                lock (DataLock)
                {
                    var sessions = LoadAndPruneSessionsUnlocked();
                    var remaining = new List<SessionRecord>();
                    foreach (var s in sessions)
                    {
                        if (!FixedTimeEquals(s.token_hash, tokenHash))
                        {
                            remaining.Add(s);
                        }
                    }
                    SaveSessionsUnlocked(remaining);
                }
            }

            response.AppendHeader("Set-Cookie", SessionCookieName + "=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0");
            Redirect(response, 303, "/login");
        }

        private static bool TryReadBody(HttpListenerRequest request, out byte[] body, out bool tooLarge)
        {
            body = null;
            tooLarge = false;
            if (request.ContentLength64 > MaxBodyBytes)
            {
                tooLarge = true;
                return false;
            }

            using (var ms = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int total = 0;
                int read;
                while ((read = request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxBodyBytes)
                    {
                        tooLarge = true;
                        return false;
                    }
                    ms.Write(buffer, 0, read);
                }
                body = ms.ToArray();
                return true;
            }
        }

        private static Dictionary<string, string> ParseFormUrlEncoded(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(query)) return dict;
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (string.IsNullOrEmpty(pair)) continue;
                int eq = pair.IndexOf('=');
                string rawKey = eq >= 0 ? pair.Substring(0, eq) : pair;
                string rawVal = eq >= 0 ? pair.Substring(eq + 1) : "";
                string key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                string val = Uri.UnescapeDataString(rawVal.Replace('+', ' '));
                dict[key] = val;
            }
            return dict;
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
                    if (b.Length >= 2 && b[0] == '"' && b[b.Length - 1] == '"')
                    {
                        b = b.Substring(1, b.Length - 2);
                    }
                    return b;
                }
            }
            return null;
        }

        private static List<MultipartPart> ParseMultipart(byte[] body, string boundary)
        {
            var result = new List<MultipartPart>();
            byte[] marker = Encoding.ASCII.GetBytes("--" + boundary);
            byte[] headerEndMarker = new byte[] { 13, 10, 13, 10 }; // \r\n\r\n

            int pos = IndexOfBytes(body, marker, 0);
            while (pos >= 0)
            {
                int afterMarker = pos + marker.Length;
                if (afterMarker + 1 < body.Length && body[afterMarker] == '-' && body[afterMarker + 1] == '-')
                {
                    break; // closing boundary
                }
                if (afterMarker + 1 < body.Length && body[afterMarker] == 13 && body[afterMarker + 1] == 10)
                {
                    afterMarker += 2;
                }
                else if (afterMarker < body.Length && body[afterMarker] == 10)
                {
                    afterMarker += 1;
                }

                int headerEnd = IndexOfBytes(body, headerEndMarker, afterMarker);
                if (headerEnd < 0) break;

                string headersText = Utf8NoBom.GetString(body, afterMarker, headerEnd - afterMarker);
                int dataStart = headerEnd + 4;

                int nextBoundary = IndexOfBytes(body, marker, dataStart);
                if (nextBoundary < 0) break;

                int dataEnd = nextBoundary;
                if (dataEnd >= dataStart + 2 && body[dataEnd - 2] == 13 && body[dataEnd - 1] == 10)
                {
                    dataEnd -= 2;
                }
                else if (dataEnd >= dataStart + 1 && body[dataEnd - 1] == 10)
                {
                    dataEnd -= 1;
                }

                string partName = ExtractHeaderParam(headersText, "name");
                string fileName = ExtractHeaderParam(headersText, "filename");

                byte[] partData = new byte[Math.Max(0, dataEnd - dataStart)];
                if (partData.Length > 0)
                {
                    Buffer.BlockCopy(body, dataStart, partData, 0, partData.Length);
                }

                result.Add(new MultipartPart
                {
                    Name = partName,
                    FileName = fileName,
                    Data = partData
                });

                pos = nextBoundary;
            }
            return result;
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
        {
            if (needle.Length == 0 || haystack.Length < needle.Length) return -1;
            int limit = haystack.Length - needle.Length;
            for (int i = start; i <= limit; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return i;
            }
            return -1;
        }

        private static string ExtractHeaderParam(string headersText, string paramName)
        {
            string[] lines = headersText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase))
                {
                    string token = paramName + "=\"";
                    int idx = line.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        int valStart = idx + token.Length;
                        int valEnd = line.IndexOf('"', valStart);
                        if (valEnd >= valStart)
                        {
                            return line.Substring(valStart, valEnd - valStart);
                        }
                    }
                }
            }
            return null;
        }

        private static string RenderLoginPage(string message, string username)
        {
            string msgHtml = string.IsNullOrEmpty(message) ? "" : "<div class=\"msg\">" + HtmlEncode(message) + "</div>";
            string body =
                "<h1>登录</h1>" +
                "<div class=\"box\">" +
                msgHtml +
                "<form method=\"post\" action=\"/login\" enctype=\"multipart/form-data\">" +
                "<div class=\"row\"><label for=\"username\">用户名</label><input type=\"text\" id=\"username\" name=\"username\" value=\"" + HtmlEncode(username) + "\" required /></div>" +
                "<div class=\"row\"><label for=\"password\">密码</label><input type=\"password\" id=\"password\" name=\"password\" required /></div>" +
                "<div class=\"row\"><label for=\"keyfile\">上传 .key 文件</label><input type=\"file\" id=\"keyfile\" name=\"keyfile\" accept=\".key\" required /></div>" +
                "<div class=\"row\"><button type=\"submit\">登录</button></div>" +
                "</form>" +
                "<div class=\"foot\">没有账号？<a href=\"/register\">注册一个</a></div>" +
                "</div>";
            return RenderPage("登录 - 英批宝", body);
        }

        private static string RenderRegisterPage(string message, string username)
        {
            string msgHtml = string.IsNullOrEmpty(message) ? "" : "<div class=\"msg\">" + HtmlEncode(message) + "</div>";
            string body =
                "<h1>注册</h1>" +
                "<div class=\"box\">" +
                msgHtml +
                "<form method=\"post\" action=\"/register\">" +
                "<div class=\"row\"><label for=\"username\">用户名</label><input type=\"text\" id=\"username\" name=\"username\" value=\"" + HtmlEncode(username) + "\" required /></div>" +
                "<div class=\"row\"><label for=\"password\">密码</label><input type=\"password\" id=\"password\" name=\"password\" required /></div>" +
                "<div class=\"row\"><label for=\"invite_code\">邀请码</label><input type=\"password\" id=\"invite_code\" name=\"invite_code\" required /></div>" +
                "<div class=\"row\"><button type=\"submit\">注册</button></div>" +
                "</form>" +
                "<div class=\"foot\">已有账号？<a href=\"/login\">返回登录</a></div>" +
                "</div>";
            return RenderPage("注册 - 英批宝", body);
        }

        private static string RenderPage(string title, string bodyHtml)
        {
            return "<!DOCTYPE html>" +
                "<html lang=\"zh-CN\">" +
                "<head>" +
                "<meta charset=\"utf-8\" />" +
                "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />" +
                "<title>" + HtmlEncode(title) + "</title>" +
                "<link rel=\"icon\" href=\"/favicon.ico\" />" +
                "<link rel=\"icon\" type=\"image/png\" href=\"/icon.png\" />" +
                "<style>" +
                "body { background: #ffffff; color: #000000; font-family: \"SimSun\", \"Microsoft YaHei\", sans-serif; font-size: 15px; margin: 0; padding: 24px 16px; }" +
                "h1 { text-align: center; font-size: 22px; font-weight: bold; margin: 0 0 28px 0; color: #000000; }" +
                ".box { width: 320px; margin: 0 auto; }" +
                ".row { margin-bottom: 14px; }" +
                "label { display: block; margin-bottom: 4px; color: #000000; }" +
                "input[type=\"text\"], input[type=\"password\"] { width: 100%; box-sizing: border-box; padding: 6px; border: 1px solid #000000; background: #ffffff; color: #000000; font-size: 15px; border-radius: 0; outline: none; }" +
                "input[type=\"file\"] { width: 100%; color: #000000; background: #ffffff; font-size: 14px; }" +
                "button { width: 100%; padding: 7px 0; border: 1px solid #000000; background: #ffffff; color: #000000; font-size: 15px; cursor: pointer; border-radius: 0; }" +
                "a, .link-btn { color: #0000ee; text-decoration: underline; background: none; border: none; padding: 0; font: inherit; cursor: pointer; width: auto; }" +
                ".msg { margin-bottom: 14px; color: #000000; font-weight: bold; }" +
                ".foot { margin-top: 16px; color: #000000; }" +
                "</style>" +
                "</head>" +
                "<body>" +
                bodyHtml +
                "</body>" +
                "</html>";
        }

        private static string HtmlEncode(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&#39;");
        }

        private static void Redirect(HttpListenerResponse response, int statusCode, string location)
        {
            response.StatusCode = statusCode;
            response.RedirectLocation = location;
            byte[] data = Utf8NoBom.GetBytes("Redirecting to " + location);
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = data.Length;
            response.OutputStream.Write(data, 0, data.Length);
        }

        private static void SendHtml(HttpListenerResponse response, int statusCode, string html)
        {
            byte[] data = Utf8NoBom.GetBytes(html);
            response.StatusCode = statusCode;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = data.Length;
            response.OutputStream.Write(data, 0, data.Length);
        }

        private static void SendJson(HttpListenerResponse response, int statusCode, string json)
        {
            byte[] data = Utf8NoBom.GetBytes(json);
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers.Add("Cache-Control", "no-store");
            response.ContentLength64 = data.Length;
            response.OutputStream.Write(data, 0, data.Length);
        }

        private static void SendText(HttpListenerResponse response, int statusCode, string text)
        {
            byte[] data = Utf8NoBom.GetBytes(text);
            response.StatusCode = statusCode;
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = data.Length;
            response.OutputStream.Write(data, 0, data.Length);
        }
    }
}
