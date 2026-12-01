using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace InGameModBrowser.Nexus
{
    public enum NexusLoginState { LoggedOut, WaitingForBrowser, Finishing, LoggedIn }

    /// <summary>
    /// "Log in with Nexus Mods" using OAuth 2.0 with PKCE, as Nexus Mods requires for public apps: the player
    /// approves the app in their browser, Nexus redirects to a one-shot listener on 127.0.0.1, and the code is
    /// exchanged for tokens. Players never type or paste an API key.
    ///
    /// Tokens are stored only on this PC, outside the mod profile (so sharing or exporting a profile never includes
    /// them), and are only used for actions the player starts.
    /// </summary>
    public class NexusAuth
    {
        /// <summary>
        /// Issued by Nexus Mods when the app is registered. Empty until then, which turns login off. For testing a
        /// development build, the INGAMEMODMANAGER_NEXUS_CLIENT_ID environment variable overrides it.
        /// </summary>
        private const string RegisteredClientId = "";

        public const int CallbackPort = 37542;
        public const string RedirectUri = "http://127.0.0.1:37542/callback";

        private const string AuthorizeUrl = "https://users.nexusmods.com/oauth/authorize";
        private const string TokenUrl = "https://users.nexusmods.com/oauth/token";
        private const string RevokeUrl = "https://users.nexusmods.com/oauth/revoke";
        private const int LoginTimeoutSeconds = 300;

        private readonly MonoBehaviour _host;
        private readonly string _tokenFile;

        private string _accessToken, _refreshToken;
        private DateTime _expiresUtc;

        public NexusLoginState State { get; private set; } = NexusLoginState.LoggedOut;
        public string UserName { get; private set; }
        public bool IsPremium { get; private set; }
        public string Error { get; private set; }

        public static string ClientId
        {
            get
            {
                var overridden = Environment.GetEnvironmentVariable("INGAMEMODMANAGER_NEXUS_CLIENT_ID");
                return !string.IsNullOrWhiteSpace(overridden) ? overridden.Trim() : RegisteredClientId;
            }
        }

        // ---------------------------------------------------------------- personal API key (testing builds only)

        // Nexus Mods doesn't allow public apps to ask for personal API keys, so this only exists in builds made for
        // testing (NEXUS_TESTING, set when building into the r2modman profile). The release zip doesn't contain it.
        // The key is saved next to the login, outside the mod profile, so exporting a profile never includes it.
        private static string _devApiKey;
        private string DevKeyFile => Path.Combine(Path.GetDirectoryName(_tokenFile), "nexus-testing-key.txt");

#if NEXUS_TESTING
        public static bool TestingKeyAllowed => true;
#else
        public static bool TestingKeyAllowed => false;
#endif

        public static bool UsesDevApiKey => _devApiKey != null;

        /// <summary>False until the app has a client id from Nexus Mods (or a testing key is set).</summary>
        public static bool Available => ClientId.Length > 0 || UsesDevApiKey;

        /// <summary>Adds the right credentials to a Nexus Mods REST request.</summary>
        public static void Authorize(UnityWebRequest req, string token)
        {
            if (UsesDevApiKey) req.SetRequestHeader("apikey", token);
            else req.SetRequestHeader("Authorization", "Bearer " + token);
        }

        public bool LoggedIn => State == NexusLoginState.LoggedIn;

        public NexusAuth(MonoBehaviour host)
        {
            _host = host;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InGameModManager");
            _tokenFile = Path.Combine(dir, "nexus-login.json");
            if (TestingKeyAllowed)
            {
                try
                {
                    var saved = File.Exists(DevKeyFile) ? File.ReadAllText(DevKeyFile).Trim() : "";
                    if (saved.Length > 0) { UseDevApiKey(saved); return; }
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Couldn't read the testing API key: {e.Message}"); }
            }
            LoadSaved();
        }

        /// <summary>Testing builds: use (and remember) a personal API key instead of logging in.</summary>
        public void SetDevApiKey(string key)
        {
            key = key?.Trim() ?? "";
            if (!TestingKeyAllowed || key.Length == 0) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DevKeyFile));
                File.WriteAllText(DevKeyFile, key);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Couldn't save the testing API key: {e.Message}"); }
            UseDevApiKey(key);
        }

        /// <summary>Forgets the testing key and goes back to the normal login (if any).</summary>
        public void ClearDevApiKey()
        {
            try { if (File.Exists(DevKeyFile)) File.Delete(DevKeyFile); }
            catch (Exception e) { Plugin.Log.LogWarning($"Couldn't delete the testing API key: {e.Message}"); }
            _devApiKey = null;
            State = NexusLoginState.LoggedOut;
            UserName = null;
            IsPremium = false;
            Error = null;
            LoadSaved();
        }

        private void UseDevApiKey(string key)
        {
            _devApiKey = key;
            State = NexusLoginState.LoggedIn;
            UserName = "(checking key…)";
            IsPremium = false;
            Error = null;
            _host.StartCoroutine(ValidateDevApiKey(key));
        }

        private IEnumerator ValidateDevApiKey(string key)
        {
            using (var req = UnityWebRequest.Get("https://api.nexusmods.com/v1/users/validate.json"))
            {
                NexusClient.SetHeaders(req);
                req.SetRequestHeader("apikey", key);
                yield return req.SendWebRequest();
                if (_devApiKey != key) yield break; // changed meanwhile
                if (req.result != UnityWebRequest.Result.Success)
                {
                    // Drop the key so the key box shows again (with this message) instead of the login screen.
                    _devApiKey = null;
                    State = NexusLoginState.LoggedOut;
                    UserName = null;
                    var refused = req.responseCode == 401 || req.responseCode == 403;
                    if (refused)
                    {
                        try { if (File.Exists(DevKeyFile)) File.Delete(DevKeyFile); }
                        catch (Exception e) { Plugin.Log.LogWarning($"Couldn't delete the testing API key: {e.Message}"); }
                    }
                    Error = refused
                        ? "Nexus Mods refused that API key. Copy the whole key from nexusmods.com (Site preferences → API Keys) and paste it again."
                        : $"Couldn't check the API key ({req.error}). It's still saved; restart the game to try again, or enter it again.";
                    Plugin.Log.LogWarning(Error);
                    yield break;
                }
                try
                {
                    var json = JObject.Parse(req.downloadHandler.text);
                    UserName = (string)json["name"] ?? "unknown";
                    IsPremium = (bool?)json["is_premium"] ?? false;
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Bad Nexus key check reply: {e.Message}"); }
                Plugin.Log.LogInfo($"Using a personal Nexus Mods API key for testing ({UserName}, Premium: {IsPremium}).");
            }
        }

        // ---------------------------------------------------------------- login

        private Thread _listener;
        private volatile string _callbackCode, _callbackError;
        private volatile bool _cancel;

        public void Login()
        {
            if (!Available || State == NexusLoginState.WaitingForBrowser || State == NexusLoginState.Finishing) return;
            Error = null;
            _host.StartCoroutine(LoginRoutine());
        }

        public void CancelLogin()
        {
            _cancel = true;
            if (State == NexusLoginState.WaitingForBrowser) State = NexusLoginState.LoggedOut;
        }

        private IEnumerator LoginRoutine()
        {
            var verifier = RandomHex(48);           // 96 characters (PKCE allows 43–128)
            var challenge = CodeChallenge(verifier);
            var state = RandomHex(16);

            TcpListener socket;
            try
            {
                socket = new TcpListener(IPAddress.Loopback, CallbackPort);
                socket.Start();
            }
            catch (Exception e)
            {
                Error = $"Couldn't start the login listener on port {CallbackPort} (is another program using it?): {e.Message}";
                yield break;
            }

            _callbackCode = null;
            _callbackError = null;
            _cancel = false;
            State = NexusLoginState.WaitingForBrowser;
            _listener = new Thread(() => Listen(socket, state)) { IsBackground = true, Name = "Nexus login" };
            _listener.Start();

            Application.OpenURL(BuildAuthorizeUrl(ClientId, challenge, state));

            var deadline = Time.realtimeSinceStartup + LoginTimeoutSeconds;
            while (_callbackCode == null && _callbackError == null && !_cancel && Time.realtimeSinceStartup < deadline)
                yield return null;

            try { socket.Stop(); } catch (Exception) { }

            if (_cancel) { State = NexusLoginState.LoggedOut; yield break; }
            if (_callbackCode == null)
            {
                State = NexusLoginState.LoggedOut;
                Error = _callbackError ?? "Login timed out. Try again.";
                yield break;
            }

            State = NexusLoginState.Finishing;
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = ClientId,
                ["redirect_uri"] = RedirectUri,
                ["code"] = _callbackCode,
                ["code_verifier"] = verifier,
                ["scope"] = "",
            };
            string failure = null;
            yield return TokenRequest(form, e => failure = e);
            if (failure != null)
            {
                State = NexusLoginState.LoggedOut;
                Error = failure;
                yield break;
            }
            Plugin.Log.LogInfo($"Logged in to Nexus Mods as {UserName}{(IsPremium ? " (Premium)" : "")}.");
        }

        public static string BuildAuthorizeUrl(string clientId, string challenge, string state) =>
            AuthorizeUrl + "?" + string.Join("&", new[]
            {
                "client_id=" + Uri.EscapeDataString(clientId),
                "response_type=code",
                "scope=",
                "redirect_uri=" + Uri.EscapeDataString(RedirectUri),
                "state=" + Uri.EscapeDataString(state),
                "code_challenge_method=S256",
                "code_challenge=" + Uri.EscapeDataString(challenge),
            });

        /// <summary>Answers browser requests on 127.0.0.1 until the OAuth redirect arrives (or login is cancelled).</summary>
        private void Listen(TcpListener socket, string expectedState)
        {
            while (!_cancel && _callbackCode == null && _callbackError == null)
            {
                TcpClient client;
                try { client = socket.AcceptTcpClient(); }
                catch (Exception) { return; } // socket stopped

                using (client)
                {
                    try
                    {
                        client.ReceiveTimeout = 5000;
                        var stream = client.GetStream();
                        var requestLine = ReadLine(stream);
                        // Read the rest of the request headers too: closing with unread data makes the OS reset
                        // the connection, and the browser then shows an error instead of our page.
                        for (var i = 0; i < 100 && ReadLine(stream).Length > 0; i++) { }
                        var result = HandleCallback(requestLine, expectedState, out var code, out var error);
                        Respond(stream, result.status, result.html);
                        if (code != null) _callbackCode = code;
                        else if (error != null) _callbackError = error;
                    }
                    catch (Exception) { /* a stray or broken connection; keep waiting */ }
                }
            }
        }

        /// <summary>Parses "GET /callback?code=…&amp;state=… HTTP/1.1". Public for tests.</summary>
        public static (int status, string html) HandleCallback(string requestLine, string expectedState, out string code, out string error)
        {
            code = null;
            error = null;
            var parts = (requestLine ?? "").Split(' ');
            var target = parts.Length >= 2 ? parts[1] : "";
            var q = target.IndexOf('?');
            var path = q >= 0 ? target.Substring(0, q) : target;
            if (!path.Equals("/callback", StringComparison.OrdinalIgnoreCase))
                return (404, Page("Not found", "This address is only used to finish logging in to Nexus Mods."));

            var query = ParseQuery(q >= 0 ? target.Substring(q + 1) : "");
            query.TryGetValue("state", out var state);
            if (query.TryGetValue("error", out var oauthError))
            {
                query.TryGetValue("error_description", out var description);
                error = oauthError == "access_denied" ? "Login was cancelled in the browser." : $"Nexus Mods login failed: {description ?? oauthError}";
                return (200, Page("Login cancelled", "You can close this tab and return to Valheim."));
            }
            if (state != expectedState)
                return (400, Page("Login link expired", "Start the login again from Valheim."));
            if (!query.TryGetValue("code", out code) || string.IsNullOrEmpty(code))
            {
                code = null;
                error = "Nexus Mods didn't send a login code.";
                return (400, Page("Login failed", "Start the login again from Valheim."));
            }
            return (200, Page("Logged in", "You're logged in to Nexus Mods. You can close this tab and return to Valheim."));
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString((eq >= 0 ? pair.Substring(0, eq) : pair).Replace('+', ' '));
                var value = eq >= 0 ? Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' ')) : "";
                result[key] = value;
            }
            return result;
        }

        private static string Page(string title, string message) =>
            "<!doctype html><html><head><meta charset=\"utf-8\"><title>In-Game Mod Manager</title>" +
            "<style>body{font-family:sans-serif;background:#330507;color:#fff;display:flex;align-items:center;justify-content:center;height:90vh}" +
            "div{background:#4d0a0c;padding:32px 40px;border-radius:8px;max-width:460px}h1{margin-top:0;font-size:22px}</style></head>" +
            $"<body><div><h1>{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(message)}</p></div></body></html>";

        private static string ReadLine(NetworkStream stream)
        {
            var sb = new StringBuilder();
            int b;
            while (sb.Length < 8192 && (b = stream.ReadByte()) >= 0 && b != '\n')
                if (b != '\r') sb.Append((char)b);
            return sb.ToString();
        }

        private static void Respond(NetworkStream stream, int status, string html)
        {
            var body = Encoding.UTF8.GetBytes(html);
            var reason = status == 200 ? "OK" : status == 404 ? "Not Found" : "Bad Request";
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            stream.Write(head, 0, head.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        // ---------------------------------------------------------------- tokens

        /// <summary>Calls back with a valid access token, refreshing it first if it's about to expire.</summary>
        public IEnumerator WithAccessToken(Action<string> onToken, Action<string> onError)
        {
            if (!LoggedIn) { onError("Log in with Nexus Mods first."); yield break; }
            if (UsesDevApiKey) { onToken(_devApiKey); yield break; }

            if (DateTime.UtcNow > _expiresUtc - TimeSpan.FromMinutes(1))
            {
                string failure = null;
                yield return TokenRequest(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = ClientId,
                    ["refresh_token"] = _refreshToken ?? "",
                }, e => failure = e);

                if (failure != null)
                {
                    // Revoked on the website or expired for good: treat as logged out.
                    ForgetLogin();
                    Error = "Your Nexus Mods login has expired. Log in again.";
                    onError(Error);
                    yield break;
                }
            }
            onToken(_accessToken);
        }

        private IEnumerator TokenRequest(Dictionary<string, string> form, Action<string> onError)
        {
            using (var req = UnityWebRequest.Post(TokenUrl, form))
            {
                NexusClient.SetHeaders(req);
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    Plugin.Log.LogWarning($"Nexus Mods token request failed: {req.responseCode} {req.error}");
                    onError($"Nexus Mods login failed ({req.responseCode}).");
                    yield break;
                }
                try
                {
                    var json = JObject.Parse(req.downloadHandler.text);
                    var access = (string)json["access_token"];
                    if (string.IsNullOrEmpty(access)) throw new InvalidDataException("no access_token");
                    var refresh = (string)json["refresh_token"] ?? _refreshToken;
                    var expiresIn = (double?)json["expires_in"] ?? 3600;
                    Accept(access, refresh, DateTime.UtcNow.AddSeconds(expiresIn));
                    Save();
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Bad Nexus Mods token response: {e.Message}");
                    onError("Nexus Mods sent an unexpected login reply.");
                }
            }
        }

        private void Accept(string access, string refresh, DateTime expiresUtc)
        {
            _accessToken = access;
            _refreshToken = refresh;
            _expiresUtc = expiresUtc;
            var user = ReadJwtUser(access);
            UserName = user.name ?? "Nexus Mods user";
            IsPremium = user.premium;
            State = NexusLoginState.LoggedIn;
        }

        /// <summary>Reads the user name and Premium status from the access token (a JWT). Public for tests.</summary>
        public static (string name, bool premium) ReadJwtUser(string jwt)
        {
            try
            {
                var parts = (jwt ?? "").Split('.');
                if (parts.Length < 2) return (null, false);
                var payload = JObject.Parse(Encoding.UTF8.GetString(Base64UrlDecode(parts[1])));
                var user = payload["user"];
                var roles = user?["membership_roles"]?.Values<string>().ToList() ?? new List<string>();
                var premium = roles.Any(r => r == "premium" || r == "lifetimepremium");
                return ((string)user?["username"] ?? (string)payload["name"], premium);
            }
            catch (Exception)
            {
                return (null, false);
            }
        }

        public void Logout()
        {
            if (UsesDevApiKey)
            {
                ClearDevApiKey();
                return;
            }
            if (_refreshToken != null && Available)
                _host.StartCoroutine(Revoke(_refreshToken));
            ForgetLogin();
            Plugin.Log.LogInfo("Logged out of Nexus Mods.");
        }

        private static IEnumerator Revoke(string token)
        {
            using (var req = UnityWebRequest.Post(RevokeUrl, new Dictionary<string, string> { ["token"] = token, ["client_id"] = ClientId }))
            {
                NexusClient.SetHeaders(req);
                yield return req.SendWebRequest(); // best effort; the token is forgotten either way
            }
        }

        private void ForgetLogin()
        {
            _accessToken = _refreshToken = null;
            UserName = null;
            IsPremium = false;
            State = NexusLoginState.LoggedOut;
            try { if (File.Exists(_tokenFile)) File.Delete(_tokenFile); }
            catch (Exception e) { Plugin.Log.LogWarning($"Couldn't delete the saved Nexus Mods login: {e.Message}"); }
        }

        private void LoadSaved()
        {
            if (!Available || !File.Exists(_tokenFile)) return;
            try
            {
                var json = JObject.Parse(File.ReadAllText(_tokenFile));
                var expires = DateTimeOffset.FromUnixTimeSeconds((long?)json["expires_at"] ?? 0).UtcDateTime;
                Accept((string)json["access_token"], (string)json["refresh_token"], expires);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Ignoring the saved Nexus Mods login: {e.Message}");
            }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_tokenFile));
                var json = new JObject
                {
                    ["access_token"] = _accessToken,
                    ["refresh_token"] = _refreshToken,
                    ["expires_at"] = new DateTimeOffset(_expiresUtc).ToUnixTimeSeconds(),
                };
                File.WriteAllText(_tokenFile, json.ToString());
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Couldn't save the Nexus Mods login (you'll need to log in again next time): {e.Message}");
            }
        }

        // ---------------------------------------------------------------- PKCE helpers (public for tests)

        public static string RandomHex(int bytes)
        {
            var data = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(data);
            return string.Concat(data.Select(b => b.ToString("x2")));
        }

        /// <summary>S256 code challenge: base64url(sha256(verifier)) without padding.</summary>
        public static string CodeChallenge(string verifier)
        {
            using (var sha = SHA256.Create())
                return Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
        }

        private static string Base64Url(byte[] data) =>
            Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] Base64UrlDecode(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
            return Convert.FromBase64String(s);
        }
    }
}
