using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YTAutoQueue;

public sealed record ClientCredentials(string ClientId, string ClientSecret);

public sealed class OAuthTokens
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset Expiry { get; set; }
}

public sealed class AuthException : Exception
{
    public string? Code { get; }
    public AuthException(string message, string? code = null) : base(message) => Code = code;
}

/// <summary>
/// Google "installed app" OAuth: opens your browser, receives the redirect on
/// http://127.0.0.1:&lt;port&gt;/, exchanges the code (with PKCE) and keeps a refresh token.
/// </summary>
public sealed class GoogleAuth
{
    private const string Scope = "https://www.googleapis.com/auth/youtube";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly SemaphoreSlim refreshLock = new(1, 1);

    public ClientCredentials? Credentials { get; private set; }
    public OAuthTokens? Tokens { get; private set; }
    public bool IsSignedIn => Tokens != null;

    public GoogleAuth()
    {
        Credentials = SecureStore.Get<ClientCredentials>("client");
        Tokens = SecureStore.Get<OAuthTokens>("tokens");
    }

    public void SetCredentials(ClientCredentials? credentials)
    {
        Credentials = credentials;
        if (credentials != null) SecureStore.Set("client", credentials);
        else SecureStore.Delete("client");
    }

    // ---------- Sign in ----------

    public async Task SignInAsync()
    {
        var creds = Credentials ?? throw new AuthException("Add your Google OAuth client ID and secret first.");

        int port = GetFreePort();
        string redirectUri = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        string verifier = RandomUrlSafe(48);
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = RandomUrlSafe(16);

        var query = new Dictionary<string, string>
        {
            ["client_id"] = creds.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = Scope,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["access_type"] = "offline",
            ["prompt"] = "consent select_account",
            ["state"] = state,
        };
        Program.OpenUrl("https://accounts.google.com/o/oauth2/v2/auth?" + QueryString(query));

        NameValueCollection reply = await WaitForRedirectAsync(listener, TimeSpan.FromMinutes(5));

        if (reply["error"] is string error)
            throw new AuthException($"Google sign-in was cancelled or denied ({error}).");
        if (reply["state"] != state)
            throw new AuthException("The sign-in response didn’t match the request. Please try again.");
        string code = reply["code"] ?? throw new AuthException("Google didn’t return an authorization code.");

        var response = await TokenRequestAsync(new()
        {
            ["code"] = code,
            ["client_id"] = creds.ClientId,
            ["client_secret"] = creds.ClientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = verifier,
        });
        if (response.AccessToken == null || response.RefreshToken == null)
            throw new AuthException("Google didn’t return a refresh token. Please try again.");

        Tokens = new OAuthTokens
        {
            AccessToken = response.AccessToken,
            RefreshToken = response.RefreshToken,
            Expiry = DateTimeOffset.UtcNow.AddSeconds(response.ExpiresIn ?? 3600),
        };
        SecureStore.Set("tokens", Tokens);
    }

    private static async Task<NameValueCollection> WaitForRedirectAsync(HttpListener listener, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new AuthException("Sign-in timed out. Please try again.");

            var getContext = listener.GetContextAsync();
            if (await Task.WhenAny(getContext, Task.Delay(remaining)) != getContext)
                throw new AuthException("Sign-in timed out. Please try again.");

            var context = await getContext;
            var query = context.Request.QueryString;
            bool isReply = query["code"] != null || query["error"] != null;

            string html = isReply
                ? "<!doctype html><html><head><meta charset=\"utf-8\"><title>YT Auto Queue</title></head>" +
                  "<body style=\"font-family:Segoe UI,sans-serif;text-align:center;padding-top:80px\">" +
                  "<h2>You’re signed in.</h2><p>You can close this tab and go back to YT Auto Queue.</p></body></html>"
                : "Not found";
            var bytes = Encoding.UTF8.GetBytes(html);
            context.Response.StatusCode = isReply ? 200 : 404;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();

            if (isReply) return query;
        }
    }

    // ---------- Tokens ----------

    public async Task<string> GetAccessTokenAsync()
    {
        var creds = Credentials ?? throw new AuthException("Add your Google OAuth client ID and secret first.");
        await refreshLock.WaitAsync();
        try
        {
            var tokens = Tokens ?? throw new AuthException("Not signed in to Google.");
            if (tokens.Expiry - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(60)) return tokens.AccessToken;

            TokenResponse response;
            try
            {
                response = await TokenRequestAsync(new()
                {
                    ["refresh_token"] = tokens.RefreshToken,
                    ["client_id"] = creds.ClientId,
                    ["client_secret"] = creds.ClientSecret,
                    ["grant_type"] = "refresh_token",
                });
            }
            catch (AuthException ex) when (ex.Code == "invalid_grant")
            {
                Tokens = null;
                SecureStore.Delete("tokens");
                throw new AuthException("Your Google sign-in expired or was revoked. Please sign in again.", "session_expired");
            }

            tokens.AccessToken = response.AccessToken
                ?? throw new AuthException("Google didn’t return an access token.");
            tokens.Expiry = DateTimeOffset.UtcNow.AddSeconds(response.ExpiresIn ?? 3600);
            if (response.RefreshToken != null) tokens.RefreshToken = response.RefreshToken;
            SecureStore.Set("tokens", tokens);
            return tokens.AccessToken;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    /// <summary>Forces a refresh on the next request (used after a 401).</summary>
    public void ExpireAccessToken()
    {
        if (Tokens != null) Tokens.Expiry = DateTimeOffset.MinValue;
    }

    public async Task SignOutAsync()
    {
        if (Tokens?.RefreshToken is string refresh)
        {
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refresh });
                using var _ = await Http.PostAsync("https://oauth2.googleapis.com/revoke", content);
            }
            catch { /* offline: just forget the tokens */ }
        }
        Tokens = null;
        SecureStore.Delete("tokens");
    }

    // ---------- Helpers ----------

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("expires_in")] public double? ExpiresIn { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
    }

    private static async Task<TokenResponse> TokenRequestAsync(Dictionary<string, string> form)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await Http.PostAsync("https://oauth2.googleapis.com/token", content);
        var text = await response.Content.ReadAsStringAsync();

        TokenResponse? parsed = null;
        try { parsed = JsonSerializer.Deserialize<TokenResponse>(text); } catch (JsonException) { }
        if (parsed == null)
            throw new AuthException($"Unexpected response from Google (HTTP {(int)response.StatusCode}).");
        if (parsed.Error != null)
            throw new AuthException("Google sign-in error: " + (parsed.ErrorDescription ?? parsed.Error), parsed.Error);
        return parsed;
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string QueryString(Dictionary<string, string> values) =>
        string.Join("&", values.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

    private static string RandomUrlSafe(int byteCount) => Base64Url(RandomNumberGenerator.GetBytes(byteCount));

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
