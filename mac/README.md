# YT Auto Queue

A macOS menu bar app. Once an hour it checks the YouTube channels you've added. Any video uploaded in the last hour gets added to the end of a private playlist in your account.

**Why not Watch Later?** YouTube blocked apps from using the Watch Later list in 2016. The API can no longer read it or add videos to it. So on first sign-in, the app creates a private playlist called **Auto Watch Later**. You can also point the app at any playlist you own, under Settings.

## Requirements

- macOS 13 (Ventura) or newer.
- Swift 5.9 or newer. You get it with Xcode 15+, or by running `xcode-select --install` for the Command Line Tools only.
- A Google account. Setting up a Google Cloud project is free.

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

## 2. Build

```bash
cd YTAutoQueue
./build.sh
```

This creates `build/YT Auto Queue.app`. Drag it into `/Applications` and open it. A play-button icon appears in your menu bar.

For quick testing, you can also run `swift run`.

## 3. Use

1. Click the menu bar icon. Paste your **Client ID** and **Client secret**, then click **Save**.
2. Click **Sign in with Google**. Your browser opens. Pick your account (or the right channel, if you have several) and allow access. When the browser says you're signed in, you can close that tab.
3. Add channels. You can paste any of these:
   - an @handle (`@mkbhd`)
   - a channel URL (`https://www.youtube.com/@mkbhd` or `/channel/UC…`)
   - a raw channel ID (`UC…`)
4. That's it. The app checks right away and then once an hour. Click **Check now** to run a check whenever you want.
5. Turn on **Settings → Launch at login** to keep the app running.

## How it works

- **Checking channels:** each channel is checked through its "uploads" playlist. Each check costs 1 API quota unit.
- **Age limit:** videos published more than 1 hour before the check are skipped. You can change this in Settings.
- **Order:** new videos are added oldest-first, at the end of the playlist.
- **No duplicates:** the app remembers videos it already added, so the same video is never added twice.
- **Sleep:** if your Mac was asleep, the app checks right after it wakes up. Videos older than the age limit by then are skipped, just like any other old video.
- **Where things are stored:**
  - Your OAuth client and sign-in tokens are kept in your macOS Keychain.
  - Your channels and history are kept in `~/Library/Application Support/YTAutoQueue/state.json`.

## Notes

- **Quota.** Google gives you 10,000 API units per day for free. Each added video costs 50 units, so the app can add about 190 videos a day. Checks cost 1 unit per channel per hour, so 20 channels use about 480 units a day.
- **YouTube's delay.** A new upload can take a few minutes to show up in the API. If a video shows up late, it might already be more than an hour old by the next check, and it will be skipped. If you notice missed videos, set the age limit to 90 minutes. Duplicates are still prevented.
- **Keychain prompt.** The build is signed ad hoc. After you rebuild, macOS may ask whether the app can use its Keychain items. Click **Always Allow**.
