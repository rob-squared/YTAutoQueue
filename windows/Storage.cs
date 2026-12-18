using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace YTAutoQueue;

public sealed class TrackedChannel
{
    public string Id { get; set; } = "";               // UC… channel ID
    public string Title { get; set; } = "";
    public string UploadsPlaylistId { get; set; } = ""; // UU… playlist of the channel's uploads
    public override string ToString() => Title;
}

public sealed class AddedVideo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string ChannelTitle { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
    public override string ToString() => $"{Title}  ·  {ChannelTitle}";
}

public sealed class PersistedState
{
    public List<TrackedChannel> Channels { get; set; } = new();
    public string? TargetPlaylistId { get; set; }
    public string? TargetPlaylistTitle { get; set; }
    public List<string> SeenVideoIds { get; set; } = new(); // already added (prevents duplicates)
    public List<AddedVideo> RecentAdds { get; set; } = new();
    public DateTimeOffset? LastRun { get; set; }
    public string? LastResult { get; set; }
    public int MaxAgeMinutes { get; set; } = 60;
    public bool ShowNotifications { get; set; } = true;
}

internal static class AppPaths
{
    public static string Folder
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "YTAutoQueue");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}

/// <summary>Channels, history and settings in %APPDATA%\YTAutoQueue\state.json.</summary>
internal static class Store
{
    private static string FilePath => Path.Combine(AppPaths.Folder, "state.json");

    public static PersistedState Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(FilePath)) ?? new PersistedState();
        }
        catch { /* corrupt file: start fresh */ }
        return new PersistedState();
    }

    public static void Save(PersistedState state)
    {
        try
        {
            var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch { /* disk issue: try again next save */ }
    }
}

/// <summary>
/// Small secrets (OAuth client, tokens) encrypted with Windows DPAPI, so only your
/// Windows user account on this PC can decrypt them.
/// </summary>
internal static class SecureStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("YTAutoQueue.v1");

    private static string PathFor(string name) => Path.Combine(AppPaths.Folder, name + ".bin");

    public static void Set<T>(string name, T value)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        var encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(PathFor(name), encrypted);
    }

    public static T? Get<T>(string name) where T : class
    {
        try
        {
            var path = PathFor(name);
            if (!File.Exists(path)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(plain);
        }
        catch
        {
            return null;
        }
    }

    public static void Delete(string name)
    {
        try { File.Delete(PathFor(name)); } catch { }
    }
}
