namespace YTAutoQueue;

/// <summary>The small window that pops up above the tray icon.</summary>
internal sealed class MainForm : Form
{
    private const int ContentWidth = 360;

    private sealed record AgeOption(int Minutes, string Text)
    {
        public override string ToString() => Text;
    }

    private static readonly AgeOption[] AgeOptions =
    {
        new(60, "1 hour"), new(90, "90 minutes"), new(120, "2 hours"), new(180, "3 hours"),
    };

    public event Action? QuitRequested;

    private readonly AppState state;
    private bool updating;

    private readonly Label statusLabel = Muted("");
    private readonly Label messageLabel = Muted("");
    private readonly Label footerLabel = Muted("");
    private readonly Label accountLabel = Plain("");
    private readonly Label playlistLabel = Plain("");

    private readonly FlowLayoutPanel credsPanel = Stack();
    private readonly FlowLayoutPanel signInPanel = Stack();
    private readonly FlowLayoutPanel mainPanel = Stack();

    private readonly TextBox clientIdBox = new() { Width = ContentWidth };
    private readonly TextBox clientSecretBox = new() { Width = ContentWidth, UseSystemPasswordChar = true };
    private readonly TextBox channelBox = new() { Width = ContentWidth - 80, PlaceholderText = "@handle, channel URL or ID" };
    private readonly TextBox playlistBox = new() { Width = ContentWidth - 80, PlaceholderText = "Playlist URL or ID" };
    private readonly ListBox channelList = new() { Width = ContentWidth, Height = 120, IntegralHeight = false };
    private readonly ListBox recentList = new() { Width = ContentWidth, Height = 90, IntegralHeight = false };
    private readonly ComboBox maxAgeBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly CheckBox loginCheck = new() { Text = "Start with Windows", AutoSize = true };
    private readonly CheckBox notifyCheck = new() { Text = "Show a notification when videos are added", AutoSize = true };

    private readonly Button saveCredsButton = MakeButton("Save");
    private readonly Button signInButton = MakeButton("Sign in with Google");
    private readonly Button addButton = MakeButton("Add");
    private readonly Button removeButton = MakeButton("Remove selected");
    private readonly Button setPlaylistButton = MakeButton("Set");
    private readonly Button checkNowButton = MakeButton("Check now");
    private readonly Button quitButton = MakeButton("Quit");

    public MainForm(AppState state)
    {
        this.state = state;

        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "YT Auto Queue";
        Icon = IconFactory.Idle;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        KeyPreview = true;

        SuspendLayout();
        var root = Stack();

        root.Controls.Add(new Label
        {
            Text = "YT Auto Queue",
            AutoSize = true,
            Font = new Font(Font.FontFamily, 12f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 2),
        });
        root.Controls.Add(statusLabel);

        // Step 1: OAuth client
        credsPanel.Controls.Add(Bold("Connect a Google OAuth client"));
        credsPanel.Controls.Add(Muted("Paste the client ID and secret of a “Desktop app” OAuth client from Google Cloud Console. The README walks you through it."));
        credsPanel.Controls.Add(Plain("Client ID"));
        credsPanel.Controls.Add(clientIdBox);
        credsPanel.Controls.Add(Plain("Client secret"));
        credsPanel.Controls.Add(clientSecretBox);
        credsPanel.Controls.Add(saveCredsButton);
        root.Controls.Add(credsPanel);

        // Step 2: sign in
        var otherClientLink = Link("Use a different OAuth client…");
        signInPanel.Controls.Add(Muted("Sign in so videos are saved to your YouTube account."));
        signInPanel.Controls.Add(signInButton);
        signInPanel.Controls.Add(otherClientLink);
        root.Controls.Add(signInPanel);

        // Main view
        var signOutLink = Link("Sign out");
        var openPlaylistLink = Link("Open");
        mainPanel.Controls.Add(Row(accountLabel, signOutLink));
        mainPanel.Controls.Add(Row(playlistLabel, openPlaylistLink));
        mainPanel.Controls.Add(Bold("Channels"));
        mainPanel.Controls.Add(channelList);
        mainPanel.Controls.Add(Row(channelBox, addButton));
        mainPanel.Controls.Add(removeButton);
        mainPanel.Controls.Add(Bold("Recently added (double-click to open)"));
        mainPanel.Controls.Add(recentList);
        mainPanel.Controls.Add(Bold("Settings"));
        mainPanel.Controls.Add(Row(Plain("Skip videos older than"), maxAgeBox));
        mainPanel.Controls.Add(loginCheck);
        mainPanel.Controls.Add(notifyCheck);
        mainPanel.Controls.Add(Muted("Send videos to one of your own playlists instead:"));
        mainPanel.Controls.Add(Row(playlistBox, setPlaylistButton));
        root.Controls.Add(mainPanel);

        root.Controls.Add(messageLabel);
        root.Controls.Add(footerLabel);
        root.Controls.Add(Row(checkNowButton, quitButton));

        Controls.Add(root);
        ResumeLayout(true);

        foreach (var option in AgeOptions) maxAgeBox.Items.Add(option);

        // Events
        saveCredsButton.Click += (_, _) =>
        {
            state.SaveCredentials(clientIdBox.Text, clientSecretBox.Text);
            clientSecretBox.Clear();
        };
        signInButton.Click += async (_, _) => await state.SignInAsync();
        otherClientLink.LinkClicked += async (_, _) => await state.ResetCredentialsAsync();
        signOutLink.LinkClicked += async (_, _) => await state.SignOutAsync();
        openPlaylistLink.LinkClicked += (_, _) =>
        {
            if (state.PlaylistUrl is string url) Program.OpenUrl(url);
        };
        addButton.Click += async (_, _) => await AddChannelAsync();
        channelBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await AddChannelAsync();
        };
        removeButton.Click += (_, _) =>
        {
            if (channelList.SelectedItem is TrackedChannel channel) state.RemoveChannel(channel);
        };
        recentList.DoubleClick += (_, _) =>
        {
            if (recentList.SelectedItem is AddedVideo video) Program.OpenUrl($"https://www.youtube.com/watch?v={video.Id}");
        };
        maxAgeBox.SelectedIndexChanged += (_, _) =>
        {
            if (!updating && maxAgeBox.SelectedItem is AgeOption option) state.SetMaxAge(option.Minutes);
        };
        loginCheck.CheckedChanged += (_, _) =>
        {
            if (!updating) state.SetLaunchAtLogin(loginCheck.Checked);
        };
        notifyCheck.CheckedChanged += (_, _) =>
        {
            if (!updating) state.SetNotifications(notifyCheck.Checked);
        };
        setPlaylistButton.Click += async (_, _) =>
        {
            var input = playlistBox.Text;
            playlistBox.Clear();
            await state.SetPlaylistAsync(input);
        };
        checkNowButton.Click += async (_, _) => await state.RunCheckAsync();
        quitButton.Click += (_, _) => QuitRequested?.Invoke();

        SizeChanged += (_, _) =>
        {
            if (Visible) PlaceNearTray();
        };
        state.Changed += () =>
        {
            if (!IsDisposed) RefreshUI();
        };

        RefreshUI();
    }

    public void RefreshUI()
    {
        updating = true;
        try
        {
            credsPanel.Visible = !state.HasCredentials;
            signInPanel.Visible = state.HasCredentials && !state.IsSignedIn;
            mainPanel.Visible = state.HasCredentials && state.IsSignedIn;

            statusLabel.Text = state.IsRunning ? "Checking channels…" : state.IsBusy ? "Working…" : "";
            statusLabel.Visible = statusLabel.Text.Length > 0;

            accountLabel.Text = "Signed in as " + (state.AccountName ?? "your Google account");
            playlistLabel.Text = "Playlist: " + (state.Data.TargetPlaylistTitle ?? "(not created yet)");

            var selected = channelList.SelectedItem as TrackedChannel;
            channelList.BeginUpdate();
            channelList.Items.Clear();
            foreach (var channel in state.Data.Channels) channelList.Items.Add(channel);
            if (selected != null)
            {
                var match = state.Data.Channels.FirstOrDefault(c => c.Id == selected.Id);
                if (match != null) channelList.SelectedItem = match;
            }
            channelList.EndUpdate();

            recentList.BeginUpdate();
            recentList.Items.Clear();
            foreach (var video in state.Data.RecentAdds.Take(10)) recentList.Items.Add(video);
            recentList.EndUpdate();

            maxAgeBox.SelectedItem = AgeOptions.FirstOrDefault(o => o.Minutes == state.Data.MaxAgeMinutes) ?? AgeOptions[0];
            loginCheck.Checked = AppState.LaunchAtLogin;
            notifyCheck.Checked = state.Data.ShowNotifications;

            messageLabel.Text = state.Message ?? "";
            messageLabel.Visible = messageLabel.Text.Length > 0;

            var footer = new List<string>();
            if (state.Data.LastRun is DateTimeOffset last)
                footer.Add($"Last check {FormatAgo(last)}. {state.Data.LastResult}");
            if (state.IsSignedIn && state.NextRun is DateTimeOffset next)
                footer.Add($"Next check at {next.LocalDateTime:t}");
            footerLabel.Text = string.Join(Environment.NewLine, footer);
            footerLabel.Visible = footer.Count > 0;

            checkNowButton.Enabled = state.IsSignedIn && !state.IsRunning;
            addButton.Enabled = !state.IsBusy;
            signInButton.Enabled = !state.IsBusy;
            setPlaylistButton.Enabled = !state.IsBusy;
        }
        finally
        {
            updating = false;
        }
    }

    public void PlaceNearTray()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
    }

    private async Task AddChannelAsync()
    {
        var input = channelBox.Text;
        if (string.IsNullOrWhiteSpace(input)) return;
        if (await state.AddChannelAsync(input)) channelBox.Clear();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The X button just hides the window; quitting is in the menu.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) Hide();
        base.OnKeyDown(e);
    }

    private static string FormatAgo(DateTimeOffset time)
    {
        var span = DateTimeOffset.Now - time;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} min ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} h ago";
        return "on " + time.LocalDateTime.ToString("g");
    }

    // ---------- Small control factories ----------

    private static FlowLayoutPanel Stack() => new()
    {
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Margin = new Padding(0),
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 2, 0, 2),
        };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Label Plain(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(ContentWidth, 0),
        Margin = new Padding(0, 6, 6, 3),
    };

    private static Label Muted(string text)
    {
        var label = Plain(text);
        label.ForeColor = SystemColors.GrayText;
        return label;
    }

    private static Label Bold(string text)
    {
        var label = Plain(text);
        label.Font = new Font(label.Font, FontStyle.Bold);
        label.Margin = new Padding(0, 10, 0, 2);
        return label;
    }

    private static LinkLabel Link(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(0, 6, 0, 3),
    };

    private static Button MakeButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Padding = new Padding(8, 2, 8, 2),
        Margin = new Padding(0, 4, 8, 4),
    };
}
