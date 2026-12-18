# YT Auto Queue for Windows 11

A system tray app for Windows 11 (x64). Once an hour it checks the YouTube channels you've added. Any video uploaded in the last hour gets added to the end of a private playlist in your account.

**Why not Watch Later?** YouTube blocked apps from using the Watch Later list in 2016. The API can no longer read it or add videos to it. So on first sign-in, the app creates a private playlist called **Auto Watch Later**. You can also point the app at any playlist you own, under Settings.

## What you need (all free)

- **The .NET 10 SDK.** Download it from https://dotnet.microsoft.com/download (choose "SDK", Windows x64).
- **That's all.** You don't need Visual Studio. If you want an editor, VS Code is free, but optional.

The finished `YTAutoQueue.exe` is self-contained, so the PC that runs it doesn't need .NET installed.

## 1. Create your Google OAuth client (one time, about 5 minutes)

1. Go to https://console.cloud.google.com/ and create a new project, for example "YT Auto Queue".
2. Open **APIs & Services → Library**. Search for **YouTube Data API v3** and click **Enable**.
3. Open **Google Auth Platform** (called **OAuth consent screen** in older consoles) and click **Get started**.
   - App name: anything you like. Support email: your email.
   - Audience: **External**.
   - Under **Audience → Test users**, add your own Google account.
4. Open **Clients → Create client**.
   - Application type: **Desktop app**.
   - Copy the **Client ID** and **Client secret**.
5. **Important:** go to **Audience** and click **Publish app** to move it to "In production".
   - Apps left in "Testing" mode get sign-ins that expire after 7 days, so you'd have to sign in again every week.
   - Once published, Google shows a "Google hasn't verified this app" screen when you sign in. That's expected for a personal app. Click **Advanced → Go to (your app)**.

If you already did this for the Mac version, you can reuse the same client ID and secret.

## 2. Build

Open the project folder and double-click `build.bat`. You can also run it from a terminal:

```
build.bat
```

The first build downloads a few packages and takes a minute or two. When it's done, you'll have `publish\YTAutoQueue.exe`.

Copy that exe to a permanent spot, such as `%LOCALAPPDATA%\YTAutoQueue\`, before you turn on "Start with Windows". The startup setting remembers where the exe is, so it stops working if you move the file later.

To try the app without building the exe first, run `dotnet run` in the project folder.

## 3. Put the icon next to the clock

Windows 11 hides new tray icons behind the **^** arrow at first. To keep this one next to the clock, do either of these:

- Open **Settings → Personalization → Taskbar → Other system tray icons** and switch **YTAutoQueue** on.
- Or click the **^** arrow and drag the red play icon down onto the taskbar.

## 4. Use

1. Click the tray icon. Paste your **Client ID** and **Client secret**, then click **Save**.
2. Click **Sign in with Google**. Your browser opens. Pick your account (or the right channel, if you have several) and allow access. When the browser says you're signed in, you can close that tab.
3. Add channels. You can paste any of these:
   - an @handle (`@mkbhd`)
   - a channel URL (`https://www.youtube.com/@mkbhd` or `/channel/UC…`)
   - a raw channel ID (`UC…`)
4. That's it. The app checks right away and then once an hour.
   - **Left-click** the icon to open the window. Press **Esc** or click anywhere else to close it.
   - **Right-click** the icon for **Check now**, **Open playlist** and **Quit**.
5. Turn on **Settings → Start with Windows** to keep the app running.

## How it works

- **Checking channels:** each channel is checked through its "uploads" playlist. Each check costs 1 API quota unit.
- **Age limit:** videos published more than 1 hour before the check are skipped. You can change this in Settings.
- **Order:** new videos are added oldest-first, at the end of the playlist.
- **No duplicates:** the app remembers videos it already added, so the same video is never added twice.
- **Sleep:** if your PC was asleep, the app checks about 20 seconds after it wakes up, once the network is back. Videos older than the age limit by then are skipped, just like any other old video.
- **Notifications:** when videos are added, a Windows notification appears. Click it to open the playlist. You can turn this off in Settings.
- **Where things are stored:**
  - Everything lives in `%APPDATA%\YTAutoQueue\`.
  - Your OAuth client and sign-in tokens are encrypted with Windows DPAPI, so only your Windows account can read them.
  - Your channels and history are in `state.json`.

## Notes

- **Quota.** Google gives you 10,000 API units per day for free. Each added video costs 50 units, so the app can add about 190 videos a day. Checks cost 1 unit per channel per hour, so 20 channels use about 480 units a day.
- **YouTube's delay.** A new upload can take a few minutes to show up in the API. If a video shows up late, it might already be more than an hour old by the next check, and it will be skipped. If you notice missed videos, set the age limit to 90 minutes. Duplicates are still prevented.
- **Running the Mac and Windows apps together.** Each app keeps its own list of videos it has added. If both run on the same account, the same video can be added twice, so run just one of them.
