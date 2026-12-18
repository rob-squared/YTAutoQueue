using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace YTAutoQueue;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, @"Local\YTAutoQueue.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "YT Auto Queue is already running.\n\nLook for its icon next to the clock (you may need to click the ^ arrow).",
                "YT Auto Queue", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        Application.Run(new TrayApp());
    }

    public static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* no default browser */ }
    }
}

/// <summary>Owns the tray icon, its right-click menu and the pop-up window.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly AppState state;
    private readonly NotifyIcon tray;
    private readonly MainForm form;
    private DateTime lastHidden = DateTime.MinValue;

    public TrayApp()
    {
        state = new AppState();
        form = new MainForm(state);
        form.QuitRequested += ExitThread;
        form.Deactivate += (_, _) =>
        {
            if (form.Visible)
            {
                form.Hide();
                lastHidden = DateTime.UtcNow;
            }
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowForm());
        menu.Items.Add("Check now", null, async (_, _) => await state.RunCheckAsync());
        menu.Items.Add("Open playlist", null, (_, _) =>
        {
            if (state.PlaylistUrl is string url) Program.OpenUrl(url);
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => ExitThread());

        tray = new NotifyIcon
        {
            Icon = IconFactory.Idle,
            Text = "YT Auto Queue",
            ContextMenuStrip = menu,
            Visible = true,
        };
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleForm();
        };
        tray.BalloonTipClicked += (_, _) =>
        {
            if (state.PlaylistUrl is string url) Program.OpenUrl(url);
        };

        state.Changed += OnStateChanged;
        state.VideosAdded += OnVideosAdded;

        // Once the message loop is running: start checking, and show the window on first run.
        EventHandler? onFirstIdle = null;
        onFirstIdle = async (_, _) =>
        {
            Application.Idle -= onFirstIdle;
            if (!state.HasCredentials || !state.IsSignedIn) ShowForm();
            await state.StartAsync();
        };
        Application.Idle += onFirstIdle;
    }

    private void ToggleForm()
    {
        // Clicking the tray icon deactivates (hides) the window first; don't immediately re-open it.
        if (form.Visible || (DateTime.UtcNow - lastHidden).TotalMilliseconds < 300)
        {
            form.Hide();
            return;
        }
        ShowForm();
    }

    private void ShowForm()
    {
        form.RefreshUI();
        form.Show();
        form.PlaceNearTray();
        form.Activate();
    }

    private void OnStateChanged()
    {
        tray.Icon = state.IsRunning ? IconFactory.Busy : IconFactory.Idle;
        var text = "YT Auto Queue" + (state.Data.LastResult is string r ? " — " + r : "");
        tray.Text = text.Length > 120 ? text[..117] + "…" : text;
    }

    private void OnVideosAdded(IReadOnlyList<AddedVideo> videos)
    {
        if (!state.Data.ShowNotifications || videos.Count == 0) return;
        var playlist = state.Data.TargetPlaylistTitle ?? "your playlist";
        var body = videos.Count == 1
            ? $"“{videos[0].Title}” ({videos[0].ChannelTitle}) was added to {playlist}."
            : $"{videos.Count} new videos were added to {playlist}.";
        tray.ShowBalloonTip(5000, "YT Auto Queue", body, ToolTipIcon.Info);
    }

    protected override void ExitThreadCore()
    {
        tray.Visible = false;
        tray.Dispose();
        state.Dispose();
        form.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>Draws the tray icon in code, so there's no image file to ship.</summary>
internal static class IconFactory
{
    public static readonly Icon Idle = Create(Color.FromArgb(230, 33, 23));
    public static readonly Icon Busy = Create(Color.FromArgb(240, 140, 0));

    private static Icon Create(Color background)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var path = RoundedRect(new Rectangle(1, 5, 30, 22), 7);
            using var brush = new SolidBrush(background);
            g.FillPath(brush, path);
            g.FillPolygon(Brushes.White, new[] { new Point(12, 10), new Point(12, 22), new Point(22, 16) });
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
