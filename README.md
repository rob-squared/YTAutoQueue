# YT Auto Queue

Checks the YouTube channels you follow once an hour and adds any new uploads to a private playlist in your account (YouTube's API no longer allows adding to Watch Later, so it uses a playlist called **Auto Watch Later** by default).

| Platform | Folder | Type | Build |
|---|---|---|---|
| macOS 13+ | [`mac/`](mac/) | Menu bar app (Swift) | `cd mac && ./build.sh` |
| Windows 11 x64 | [`windows/`](windows/) | System tray app (.NET 10) | `cd windows && build.bat` |

Both versions need your own Google OAuth "Desktop app" client with the YouTube Data API v3 enabled. The same client ID and secret work for both. Setup steps are in each platform's README.

## License

MIT. See [LICENSE](LICENSE).
