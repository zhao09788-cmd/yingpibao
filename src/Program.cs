using System;
using System.Collections.Generic;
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

    internal class MultipartPart
    {
        public string Name;
        public string FileName;
        public byte[] Data;
    }

    internal static class Program
    {
        private const int MaxBodyBytes = 1048576; // 1 MB
        private const int SessionDays = 90;
        private const int SessionMaxAgeSeconds = 7776000; // 90 * 86400
        private const string SessionCookieName = "ypb_session";

        private static readonly object DataLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static string _baseDir;
        private static string _dataDir;
        private static string _secretsDir;
        private static string _webDir;
        private static string _authConfigPath;
        private static string _usersPath;
        private static string _sessionsPath;
        private static AuthConfig _authConfig;

        private static void Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            _baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _dataDir = Path.Combine(_baseDir, "data");
            _secretsDir = Path.Combine(_baseDir, "secrets");
            _webDir = Path.Combine(_baseDir, "web");
            _authConfigPath = Path.Combine(_dataDir, "auth_config.json");
            _usersPath = Path.Combine(_dataDir, "users.json");
            _sessionsPath = Path.Combine(_dataDir, "sessions.json");

            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(_secretsDir);

            EnsureSecretsAndConfig();
            EnsureJsonArrayFile(_usersPath);
            EnsureJsonArrayFile(_sessionsPath);

            var listener = new HttpListener();
            listener.Prefixes.Add("http://localhost:8666/");
            listener.Prefixes.Add("http://127.0.0.1:8666/");
            listener.Start();

            Console.WriteLine("英批宝 服务已启动: http://localhost:8666");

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

        private static string GetAuthenticatedUsername(HttpListenerRequest request)
        {
            string token = GetCookieValue(request, SessionCookieName);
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

                if (method == "GET" && path == "/favicon.ico")
                {
                    ServeStaticFile(response, Path.Combine(_webDir, "favicon.ico"), "image/x-icon");
                }
                else if (method == "GET" && path == "/icon.png")
                {
                    ServeStaticFile(response, Path.Combine(_webDir, "icon.png"), "image/png");
                }
                else if (method == "GET" && path == "/")
                {
                    HandleHomeGet(request, response);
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

        private static void ServeStaticFile(HttpListenerResponse response, string filePath, string contentType)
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
            response.Headers.Add("Cache-Control", "public, max-age=86400");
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

            string body =
                "<h1>英批宝</h1>" +
                "<div class=\"box\">" +
                "<p>当前用户：" + HtmlEncode(username) + "</p>" +
                "<p>自动改卷功能待开发。</p>" +
                "<form method=\"post\" action=\"/logout\">" +
                "<button type=\"submit\" class=\"link-btn\">退出登录</button>" +
                "</form>" +
                "</div>";

            SendHtml(response, 200, RenderPage("英批宝", body));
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
