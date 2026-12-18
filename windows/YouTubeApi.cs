using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace YTAutoQueue;

public sealed record UploadedVideo(string Id, string Title, DateTimeOffset PublishedAt);

public sealed class ApiException : Exception
{
    public int Status { get; }
    public string? Reason { get; }

    public ApiException(string message, int status = 0, string? reason = null) : base(message)
    {
        Status = status;
        Reason = reason;
    }

    public static ApiException From(string body, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var error = doc.RootElement.GetProperty("error");
            string message = error.TryGetProperty("message", out var m) ? m.GetString() ?? $"HTTP {status}" : $"HTTP {status}";
            string? reason = null;
            if (error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                && errors[0].TryGetProperty("reason", out var r))
                reason = r.GetString();
            return new ApiException(message, status, reason);
        }
        catch
        {
            return new ApiException($"HTTP {status}", status);
        }
    }
}

/// <summary>
/// Quota costs (default 10,000 units/day): list calls = 1 unit, insert/create = 50 units.
/// </summary>
public sealed class YouTubeApi
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly GoogleAuth auth;

    public YouTubeApi(GoogleAuth auth) => this.auth = auth;

    public async Task<string?> GetMyChannelTitleAsync()
    {
        using var doc = await SendAsync(HttpMethod.Get, "channels", new() { ["part"] = "snippet", ["mine"] = "true" });
        return FirstItem(doc) is JsonElement item ? Str(item, "snippet", "title") : null;
    }

    public async Task<TrackedChannel> ResolveChannelAsync(string input)
    {
        var parsed = ParseChannelInput(input)
            ?? throw new ApiException("Paste a channel URL, an @handle, or a channel ID (starts with UC).");

        using var doc = await SendAsync(HttpMethod.Get, "channels", new()
        {
            ["part"] = "snippet,contentDetails",
            [parsed.Key] = parsed.Value,
        });
        if (FirstItem(doc) is not JsonElement item
            || Str(item, "id") is not string id
            || Str(item, "contentDetails", "relatedPlaylists", "uploads") is not string uploads)
            throw new ApiException("Couldn’t find that channel.", 404, "channelNotFound");

        return new TrackedChannel { Id = id, Title = Str(item, "snippet", "title") ?? id, UploadsPlaylistId = uploads };
    }

    /// <summary>Most recent uploads of a channel, via its uploads playlist. Costs 1 unit.</summary>
    public async Task<List<UploadedVideo>> GetRecentUploadsAsync(string uploadsPlaylistId)
    {
        using var doc = await SendAsync(HttpMethod.Get, "playlistItems", new()
        {
            ["part"] = "snippet,contentDetails",
            ["playlistId"] = uploadsPlaylistId,
            ["maxResults"] = "15",
        });

        var videos = new List<UploadedVideo>();
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return videos;

        foreach (var item in items.EnumerateArray())
        {
            var id = Str(item, "contentDetails", "videoId");
            var published = Str(item, "contentDetails", "videoPublishedAt");
            if (id == null || published == null) continue;
            if (!DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                continue;
            videos.Add(new UploadedVideo(id, Str(item, "snippet", "title") ?? id, date));
        }
        return videos;
    }

    /// <summary>The playlist's title if it exists and you can see it, else null.</summary>
    public async Task<string?> GetPlaylistTitleAsync(string playlistId)
    {
        using var doc = await SendAsync(HttpMethod.Get, "playlists", new() { ["part"] = "snippet", ["id"] = playlistId });
        return FirstItem(doc) is JsonElement item ? Str(item, "snippet", "title") : null;
    }

    public async Task<(string Id, string Title)> CreatePlaylistAsync(string title, string description)
    {
        var body = new
        {
            snippet = new { title, description },
            status = new { privacyStatus = "private" },
        };
        using var doc = await SendAsync(HttpMethod.Post, "playlists", new() { ["part"] = "snippet,status" }, body);
        var id = Str(doc.RootElement, "id") ?? throw new ApiException("YouTube didn’t return the new playlist’s ID.");
        return (id, Str(doc.RootElement, "snippet", "title") ?? title);
    }

    /// <summary>Appends a video to the end of a playlist (no position = end). Costs 50 units.</summary>
    public async Task AddToPlaylistAsync(string videoId, string playlistId)
    {
        var body = new
        {
            snippet = new
            {
                playlistId,
                resourceId = new { kind = "youtube#video", videoId },
            },
        };
        using var _ = await SendAsync(HttpMethod.Post, "playlistItems", new() { ["part"] = "snippet" }, body);
    }

    // ---------- Plumbing ----------

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, Dictionary<string, string> query,
                                               object? body = null, bool retryOn401 = true)
    {
        var url = $"https://www.googleapis.com/youtube/v3/{path}?" +
                  string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

        var token = await auth.GetAccessTokenAsync();
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        if (response.StatusCode == HttpStatusCode.Unauthorized && retryOn401)
        {
            auth.ExpireAccessToken();
            return await SendAsync(method, path, query, body, retryOn401: false);
        }
        if (!response.IsSuccessStatusCode)
            throw ApiException.From(text, (int)response.StatusCode);

        return JsonDocument.Parse(text);
    }

    private static JsonElement? FirstItem(JsonDocument doc) =>
        doc.RootElement.TryGetProperty("items", out var items)
        && items.ValueKind == JsonValueKind.Array
        && items.GetArrayLength() > 0
            ? items[0]
            : null;

    private static string? Str(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    /// <summary>Turns what you typed into the right channels.list filter.</summary>
    public static KeyValuePair<string, string>? ParseChannelInput(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return null;

        if (s.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            if (!s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                                        .Select(p => Uri.UnescapeDataString(p)).ToArray();
            if (parts.Length == 0) return null;
            if (parts[0].StartsWith('@')) return KV("forHandle", parts[0]);
            if (parts[0] == "channel" && parts.Length > 1) return KV("id", parts[1]);
            if (parts[0] == "user" && parts.Length > 1) return KV("forUsername", parts[1]);
            return null;
        }
        if (s.StartsWith("UC") && s.Length == 24) return KV("id", s);
        if (s.StartsWith('@')) return KV("forHandle", s);
        if (!s.Contains(' ') && !s.Contains('/')) return KV("forHandle", "@" + s);
        return null;
    }

    private static KeyValuePair<string, string> KV(string key, string value) => new(key, value);
}
