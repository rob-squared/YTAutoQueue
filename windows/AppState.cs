using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace YTAutoQueue;

/// <summary>All app logic. Lives on the UI thread; raises Changed whenever something visible changes.</summary>
public sealed class AppState : IDisposable
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);
    private const string DefaultPlaylistTitle = "Auto Watch Later";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "YTAutoQueue";

    public event Action? Changed;
    public event Action<IReadOnlyList<AddedVideo>>? VideosAdded;

    public PersistedState Data { get; }
    public bool HasCredentials => auth.Credentials != null;
    public bool IsSignedIn => auth.IsSignedIn;
    public string? AccountName { get; private set; }
    public bool IsRunning { get; private set; }
    public bool IsBusy { get; private set; }
    public string? Message { get; private set; }
    public DateTimeOffset? NextRun { get; private set; }

    public string? PlaylistUrl =>
        Data.TargetPlaylistId is string id ? $"https://www.youtube.com/playlist?list={id}" : null;

    private readonly GoogleAuth auth = new();
    private readonly YouTubeApi api;
    private readonly System.Windows.Forms.Timer timer = new();
    private readonly SynchronizationContext ui;

    public AppState()
    {
        api = new YouTubeApi(auth);
        Data = Store.Load();
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        timer.Interval = (int)CheckInterval.TotalMilliseconds;
        timer.Tick += async (_, _) => await RunCheckAsync();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        ScheduleTimer();
    }

    public async Task StartAsync()
    {
        if (!IsSignedIn) return;
        await RefreshAccountAsync();
        await RunCheckAsync();
    }

    // ---------- Scheduling ----------

    private void ScheduleTimer()
    {
        timer.Stop();
        timer.Start();
        NextRun = DateTimeOffset.Now + CheckInterval;
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        // Raised on a background thread; hop back to the UI thread.
        ui.Post(async _ =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20)); // give Wi-Fi a moment to reconnect
            bool overdue = Data.LastRun is not DateTimeOffset last || DateTimeOffset.Now - last >= CheckInterval;
            if (overdue) await RunCheckAsync();
        }, null);
    }

    // ---------- The hourly job ----------

    public async Task RunCheckAsync()
    {
        if (!auth.IsSignedIn || IsRunning) return;
        ScheduleTimer(); // next check is one hour after this one, so the windows line up

        if (Data.Channels.Count == 0)
        {
            Data.LastRun = DateTimeOffset.Now;
            Data.LastResult = "No channels added yet.";
            Save();
            return;
        }

        IsRunning = true;
        Notify();

        var added = new List<AddedVideo>();
        var problems = new List<string>();
        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-Data.MaxAgeMinutes);
            var seen = new HashSet<string>(Data.SeenVideoIds);
            var candidates = new List<(UploadedVideo Video, TrackedChannel Channel)>();

            foreach (var channel in Data.Channels.ToList())
            {
                try
                {
                    var videos = await api.GetRecentUploadsAsync(channel.UploadsPlaylistId);
                    foreach (var video in videos)
                        if (video.PublishedAt >= cutoff && !seen.Contains(video.Id))
                            candidates.Add((video, channel));
                }
                catch (AuthException ex) { problems.Add(ex.Message); break; }
                catch (Exception ex) { problems.Add($"{channel.Title}: {ex.Message}"); }
            }

            // Oldest first, so the end of the playlist stays in upload order.
            candidates.Sort((a, b) => a.Video.PublishedAt.CompareTo(b.Video.PublishedAt));

            if (candidates.Count > 0)
            {
                var playlistId = await EnsurePlaylistAsync(verify: false);
                foreach (var (video, channel) in candidates)
                {
                    try
                    {
                        await api.AddToPlaylistAsync(video.Id, playlistId);
                        var entry = new AddedVideo
                        {
                            Id = video.Id, Title = video.Title, ChannelTitle = channel.Title, AddedAt = DateTimeOffset.Now,
                        };
                        added.Add(entry);
                        MarkSeen(video.Id);
                        Data.RecentAdds.Insert(0, entry);
                    }
                    catch (ApiException ex) when (ex.Reason == "quotaExceeded")
                    {
                        problems.Add("Daily YouTube API quota used up; will retry next hour.");
                        break;
                    }
                    catch (ApiException ex) when (ex.Reason == "playlistNotFound")
                    {
                        Data.TargetPlaylistId = null;
                        Data.TargetPlaylistTitle = null;
                        problems.Add("Target playlist is gone; a new one will be created next run.");
                        break;
                    }
                    catch (AuthException ex) { problems.Add(ex.Message); break; }
                    catch (Exception ex) { problems.Add($"{video.Title}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            problems.Add(ex.Message);
        }
        finally
        {
            if (Data.RecentAdds.Count > 20) Data.RecentAdds.RemoveRange(20, Data.RecentAdds.Count - 20);
            Data.LastRun = DateTimeOffset.Now;
            Data.LastResult = problems.Count == 0
                ? (added.Count == 0 ? "No new videos." : $"Added {added.Count} video{(added.Count == 1 ? "" : "s")}.")
                : $"Added {added.Count}. " + string.Join(" · ", problems.Take(2));
            IsRunning = false;
            Save();
        }

        if (added.Count > 0) VideosAdded?.Invoke(added);
    }

    private void MarkSeen(string videoId)
    {
        Data.SeenVideoIds.Add(videoId);
        if (Data.SeenVideoIds.Count > 5000)
            Data.SeenVideoIds.RemoveRange(0, Data.SeenVideoIds.Count - 5000);
    }

    /// <summary>The playlist to add to, creating a private one if needed.</summary>
    private async Task<string> EnsurePlaylistAsync(bool verify)
    {
        if (Data.TargetPlaylistId is string id)
        {
            if (!verify) return id;
            if (await api.GetPlaylistTitleAsync(id) is string title)
            {
                Data.TargetPlaylistTitle = title;
                Save();
                return id;
            }
            // Saved playlist belongs to another account or was deleted: make a new one.
        }
        var created = await api.CreatePlaylistAsync(DefaultPlaylistTitle, "Videos added automatically by YT Auto Queue.");
        Data.TargetPlaylistId = created.Id;
        Data.TargetPlaylistTitle = created.Title;
        Save();
        return created.Id;
    }

    // ---------- Account ----------

    public void SaveCredentials(string clientId, string clientSecret)
    {
        clientId = clientId.Trim();
        clientSecret = clientSecret.Trim();
        if (clientId.Length == 0 || clientSecret.Length == 0) return;
        auth.SetCredentials(new ClientCredentials(clientId, clientSecret));
        Message = null;
        Notify();
    }

    public async Task ResetCredentialsAsync()
    {
        await SignOutAsync();
        auth.SetCredentials(null);
        Notify();
    }

    public async Task SignInAsync()
    {
        IsBusy = true;
        Message = "Finish signing in in your browser…";
        Notify();
        try
        {
            await auth.SignInAsync();
            Message = null;
            await RefreshAccountAsync();
            await EnsurePlaylistAsync(verify: true);
        }
        catch (Exception ex)
        {
            Message = ex.Message;
            return;
        }
        finally
        {
            IsBusy = false;
            Notify();
        }
        await RunCheckAsync();
    }

    public async Task SignOutAsync()
    {
        await auth.SignOutAsync();
        AccountName = null;
        Notify();
    }

    private async Task RefreshAccountAsync()
    {
        try { AccountName = await api.GetMyChannelTitleAsync(); }
        catch { /* not critical */ }
        Notify();
    }

    // ---------- Channels ----------

    public async Task<bool> AddChannelAsync(string input)
    {
        IsBusy = true;
        Notify();
        try
        {
            var channel = await api.ResolveChannelAsync(input);
            if (Data.Channels.Any(c => c.Id == channel.Id))
            {
                Message = $"{channel.Title} is already on your list.";
                return false;
            }
            Data.Channels.Add(channel);
            Data.Channels.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
            Save();
            Message = $"Added {channel.Title}.";
            return true;
        }
        catch (Exception ex)
        {
            Message = ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
            Notify();
        }
    }

    public void RemoveChannel(TrackedChannel channel)
    {
        Data.Channels.RemoveAll(c => c.Id == channel.Id);
        Save();
    }

    // ---------- Settings ----------

    public void SetMaxAge(int minutes)
    {
        Data.MaxAgeMinutes = minutes;
        Save();
    }

    public void SetNotifications(bool enabled)
    {
        Data.ShowNotifications = enabled;
        Save();
    }

    public async Task SetPlaylistAsync(string input)
    {
        var id = input.Trim();
        var match = Regex.Match(id, @"[?&]list=([^&#]+)");
        if (match.Success) id = Uri.UnescapeDataString(match.Groups[1].Value);
        if (id.Length == 0) return;

        if (id == "WL")
        {
            Message = "YouTube doesn’t allow apps to add to Watch Later. Use one of your own playlists.";
            Notify();
            return;
        }

        IsBusy = true;
        Notify();
        try
        {
            if (await api.GetPlaylistTitleAsync(id) is string title)
            {
                Data.TargetPlaylistId = id;
                Data.TargetPlaylistTitle = title;
                Save();
                Message = $"New videos will go to “{title}”.";
            }
            else
            {
                Message = "Couldn’t find that playlist in your account.";
            }
        }
        catch (Exception ex)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
            Notify();
        }
    }

    public static bool LaunchAtLogin
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) != null;
        }
    }

    public void SetLaunchAtLogin(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enabled) key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Message = "Couldn’t change the startup setting: " + ex.Message;
        }
        Notify();
    }

    // ---------- Plumbing ----------

    private void Save()
    {
        Store.Save(Data);
        Notify();
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        timer.Dispose();
    }
}
