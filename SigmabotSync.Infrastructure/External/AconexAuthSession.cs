using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using SigmabotSync.Domain.Config;
using SigmabotSync.Domain.Entities;

namespace SigmabotSync.Infrastructure.External
{
    /// <summary>
    /// Sesión de autenticación Aconex del proceso. Con OAuth pide y renueva el token;
    /// sin OAuth conserva Basic.
    /// </summary>
    public static class AconexAuthSession
    {
        public const string ResourceServer = "https://api.aconex.com";
        private const string DefaultLobby = "https://constructionandengineering.oraclecloud.com";
        private static readonly object Sync = new object();
        private static readonly HttpClient TokenClient = CreateTokenClient();

        private static bool _oauthEnabled;
        private static string _clientId;
        private static string _clientSecret;
        private static string _lobbyUrl;
        private static string _userId;
        private static string _userSite;
        private static string _instanceHost;
        private static string _accessToken;
        private static DateTime _expiresAtUtc;

        public static bool IsOAuthEnabled
        {
            get { lock (Sync) return _oauthEnabled; }
        }

        public static void Configure(AconexOAuthSettings oauth, Credencial credencial)
        {
            lock (Sync)
            {
                AconexOAuthSettings resolved = MergeFromEnvironment(oauth);
                _oauthEnabled = resolved != null && resolved.EstaConfigurado();
                _accessToken = null;
                _expiresAtUtc = DateTime.MinValue;
                _instanceHost = HostOf(credencial?.GetAconexBaseUrl());

                if (!_oauthEnabled)
                    return;

                _clientId = resolved.ClientId.Trim();
                _clientSecret = resolved.ClientSecret.Trim();
                _lobbyUrl = string.IsNullOrWhiteSpace(resolved.LobbyUrl) ? DefaultLobby : resolved.LobbyUrl.Trim().TrimEnd('/');
                // user_id de OAuth no es el Aconex_UserId de la credencial. Solo se envía si viene explícito.
                _userId = FirstNonEmpty(resolved.UserId);
                _userSite = FirstNonEmpty(resolved.UserSite);
                if (!string.IsNullOrWhiteSpace(_userSite))
                    _userSite = _userSite.Trim().TrimEnd('/');
            }
        }

        public static string ResolveApiBaseUrl(string fallbackBaseUrl)
        {
            return IsOAuthEnabled ? ResourceServer : fallbackBaseUrl;
        }

        public static string RewriteUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !IsOAuthEnabled)
                return url;

            string rewritten = url;
            if (!string.IsNullOrWhiteSpace(_instanceHost))
            {
                rewritten = ReplaceHost(rewritten, _instanceHost, "api.aconex.com");
            }

            rewritten = ReplaceHost(rewritten, "us1.aconex.com", "api.aconex.com");
            return rewritten;
        }

        public static void Apply(HttpRequestHeaders headers, string basicFallbackBase64)
        {
            if (headers == null)
                return;

            if (IsOAuthEnabled)
            {
                headers.Authorization = new AuthenticationHeaderValue("Bearer", GetAccessToken());
                return;
            }

            headers.Authorization = new AuthenticationHeaderValue("Basic", basicFallbackBase64 ?? "");
        }

        public static string GetAccessToken()
        {
            lock (Sync)
            {
                if (!_oauthEnabled)
                    throw new InvalidOperationException("OAuth de Aconex no está configurado.");

                if (!string.IsNullOrWhiteSpace(_accessToken) && DateTime.UtcNow < _expiresAtUtc.AddMinutes(-2))
                    return _accessToken;

                TokenResponse token = RequestTokenAsync().GetAwaiter().GetResult();
                _accessToken = token.AccessToken;
                _expiresAtUtc = DateTime.UtcNow.AddSeconds(token.ExpiresIn > 0 ? token.ExpiresIn : 3600);
                return _accessToken;
            }
        }

        private static async Task<TokenResponse> RequestTokenAsync()
        {
            bool sendAccount = !string.IsNullOrWhiteSpace(_userId) && !string.IsNullOrWhiteSpace(_userSite);
            TokenResponse token = await RequestTokenOnceAsync(sendAccount).ConfigureAwait(false);
            if (token != null)
                return token;

            if (sendAccount)
            {
                token = await RequestTokenOnceAsync(false).ConfigureAwait(false);
                if (token != null)
                    return token;
            }

            throw new InvalidOperationException("No se pudo obtener el token OAuth de Aconex.");
        }

        private static async Task<TokenResponse> RequestTokenOnceAsync(bool sendAccount)
        {
            var body = new StringBuilder("grant_type=client_credentials");
            if (sendAccount)
            {
                body.Append("&user_id=").Append(Uri.EscapeDataString(_userId.Trim()));
                body.Append("&user_site=").Append(Uri.EscapeDataString(_userSite.Trim().TrimEnd('/')));
            }

            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(_clientId + ":" + _clientSecret));
            using (var request = new HttpRequestMessage(HttpMethod.Post, _lobbyUrl + "/auth/token"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/x-www-form-urlencoded");

                using (var response = await TokenClient.SendAsync(request).ConfigureAwait(false))
                {
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        if (sendAccount && IsInvalidAccountError(json))
                            return null;
                        throw new InvalidOperationException("No se pudo obtener el token OAuth de Aconex. HTTP " + (int)response.StatusCode + ". " + TrimError(json));
                    }

                    JObject parsed = JObject.Parse(json);
                    string accessToken = (string)parsed["access_token"];
                    if (string.IsNullOrWhiteSpace(accessToken))
                        throw new InvalidOperationException("La respuesta del Lobby no trajo access_token.");

                    int expiresIn = 3600;
                    if (parsed["expires_in"] != null)
                        int.TryParse(parsed["expires_in"].ToString(), out expiresIn);

                    return new TokenResponse { AccessToken = accessToken.Trim(), ExpiresIn = expiresIn };
                }
            }
        }

        private static bool IsInvalidAccountError(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return false;
            string text = json.ToLowerInvariant();
            return text.Contains("invalid_aconex_account")
                || text.Contains("invalid aconex account")
                || text.Contains("invalid_request");
        }

        private static HttpClient CreateTokenClient()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        }

        private static string ReplaceHost(string url, string fromHost, string toHost)
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(fromHost))
                return url;
            return url.Replace("https://" + fromHost, "https://" + toHost)
                      .Replace("http://" + fromHost, "https://" + toHost);
        }

        private static string HostOf(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                return null;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri uri))
                return baseUrl.Trim().TrimEnd('/');
            return uri.Host;
        }

        private static AconexOAuthSettings MergeFromEnvironment(AconexOAuthSettings oauth)
        {
            var resolved = new AconexOAuthSettings
            {
                ClientId = FirstNonEmpty(oauth?.ClientId, Environment.GetEnvironmentVariable("ACONEX_CLIENT_ID")),
                ClientSecret = FirstNonEmpty(oauth?.ClientSecret, Environment.GetEnvironmentVariable("ACONEX_CLIENT_SECRET")),
                LobbyUrl = FirstNonEmpty(oauth?.LobbyUrl, Environment.GetEnvironmentVariable("ACONEX_LOBBY_URL")),
                UserId = FirstNonEmpty(oauth?.UserId, Environment.GetEnvironmentVariable("ACONEX_USER_ID")),
                UserSite = FirstNonEmpty(oauth?.UserSite, Environment.GetEnvironmentVariable("ACONEX_USER_SITE"))
            };
            return resolved;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            if (values == null)
                return null;
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        private static string TrimError(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return "";
            string text = json.Trim();
            return text.Length <= 300 ? text : text.Substring(0, 300);
        }

        private sealed class TokenResponse
        {
            public string AccessToken { get; set; }
            public int ExpiresIn { get; set; }
        }
    }
}
