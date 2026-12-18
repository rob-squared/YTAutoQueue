import SwiftUI
import AppKit
import ServiceManagement

@MainActor
final class AppState: ObservableObject {
    @Published private(set) var data: PersistedState
    @Published private(set) var isSignedIn: Bool
    @Published private(set) var hasCredentials: Bool
    @Published private(set) var accountName: String?
    @Published private(set) var isRunning = false
    @Published private(set) var isBusy = false
    @Published private(set) var nextRun: Date?
    @Published private(set) var launchAtLogin = SMAppService.mainApp.status == .enabled
    @Published var message: String?

    static let checkInterval: TimeInterval = 3600 // every hour
    static let defaultPlaylistTitle = "Auto Watch Later"

    let auth: GoogleAuth
    let api: YouTubeAPI
    private var timer: Timer?
    private var activity: NSObjectProtocol?
    private var wakeObserver: NSObjectProtocol?

    init() {
        let auth = GoogleAuth()
        self.auth = auth
        self.api = YouTubeAPI(auth: auth)
        self.data = Store.load()
        self.isSignedIn = auth.isSignedIn
        self.hasCredentials = auth.credentials != nil

        // Keep App Nap from delaying the hourly timer (still lets the Mac sleep).
        activity = ProcessInfo.processInfo.beginActivity(
            options: [.userInitiatedAllowingIdleSystemSleep],
            reason: "Hourly YouTube channel check"
        )

        // After the Mac wakes, catch up if a check is overdue.
        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification, object: nil, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in await self?.handleWake() }
        }

        scheduleTimer()
        if isSignedIn {
            Task {
                await self.refreshAccount()
                await self.runCheck()
            }
        }
    }

    // MARK: Scheduling

    private func scheduleTimer() {
        timer?.invalidate()
        let t = Timer(timeInterval: Self.checkInterval, repeats: true) { [weak self] _ in
            Task { @MainActor in await self?.runCheck() }
        }
        t.tolerance = 10
        RunLoop.main.add(t, forMode: .common)
        timer = t
        nextRun = Date().addingTimeInterval(Self.checkInterval)
    }

    private func handleWake() async {
        let overdue = data.lastRun.map { Date().timeIntervalSince($0) >= Self.checkInterval } ?? true
        if overdue { await runCheck() }
    }

    // MARK: The hourly job

    func runCheck() async {
        guard auth.isSignedIn, !isRunning else { return }
        scheduleTimer() // next check is one hour after this one, so windows line up

        guard !data.channels.isEmpty else {
            data.lastRun = Date()
            data.lastResult = "No channels added yet."
            save()
            return
        }

        isRunning = true
        defer { isRunning = false }

        let cutoff = Date().addingTimeInterval(-Double(data.maxAgeMinutes) * 60)
        let seen = Set(data.seenVideoIDs)
        var candidates: [(video: UploadedVideo, channel: TrackedChannel)] = []
        var problems: [String] = []

        for channel in data.channels {
            do {
                let videos = try await api.recentUploads(playlistID: channel.uploadsPlaylistID)
                for video in videos where video.publishedAt >= cutoff && !seen.contains(video.id) {
                    candidates.append((video: video, channel: channel))
                }
            } catch {
                problems.append("\(channel.title): \(error.localizedDescription)")
                if error is AuthError { break }
            }
        }

        // Oldest first, so the end of the playlist stays in upload order.
        candidates.sort { $0.video.publishedAt < $1.video.publishedAt }

        var added = 0
        if !candidates.isEmpty {
            do {
                let playlistID = try await ensurePlaylist(verify: false)
                for item in candidates {
                    do {
                        try await api.addToPlaylist(videoID: item.video.id, playlistID: playlistID)
                        added += 1
                        markSeen(item.video.id)
                        data.recentAdds.insert(
                            AddedVideo(id: item.video.id, title: item.video.title,
                                       channelTitle: item.channel.title, addedAt: Date()),
                            at: 0
                        )
                    } catch let error as APIError where error.reason == "quotaExceeded" {
                        problems.append("Daily YouTube API quota used up; will retry next hour.")
                        break
                    } catch let error as APIError where error.reason == "playlistNotFound" {
                        data.targetPlaylistID = nil
                        data.targetPlaylistTitle = nil
                        problems.append("Target playlist is gone; a new one will be created next run.")
                        break
                    } catch {
                        problems.append("\(item.video.title): \(error.localizedDescription)")
                        if error is AuthError { break }
                    }
                }
            } catch {
                problems.append(error.localizedDescription)
            }
        }

        data.recentAdds = Array(data.recentAdds.prefix(20))
        data.lastRun = Date()
        if problems.isEmpty {
            data.lastResult = added == 0 ? "No new videos." : "Added \(added) video\(added == 1 ? "" : "s")."
        } else {
            data.lastResult = "Added \(added). " + problems.prefix(2).joined(separator: " · ")
        }
        isSignedIn = auth.isSignedIn
        save()
    }

    private func markSeen(_ id: String) {
        data.seenVideoIDs.append(id)
        if data.seenVideoIDs.count > 5000 {
            data.seenVideoIDs.removeFirst(data.seenVideoIDs.count - 5000)
        }
    }

    /// Returns the playlist to add to, creating a private one if needed.
    @discardableResult
    private func ensurePlaylist(verify: Bool) async throws -> String {
        if let id = data.targetPlaylistID {
            if !verify { return id }
            if let title = try await api.playlistTitle(id: id) {
                data.targetPlaylistTitle = title
                save()
                return id
            }
            // Saved playlist doesn't belong to this account (or was deleted).
        }
        let created = try await api.createPlaylist(
            title: Self.defaultPlaylistTitle,
            description: "Videos added automatically by YT Auto Queue."
        )
        data.targetPlaylistID = created.id
        data.targetPlaylistTitle = created.title
        save()
        return created.id
    }

    // MARK: Account

    func saveCredentials(clientID: String, clientSecret: String) {
        let id = clientID.trimmingCharacters(in: .whitespacesAndNewlines)
        let secret = clientSecret.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !id.isEmpty, !secret.isEmpty else { return }
        auth.setCredentials(ClientCredentials(clientID: id, clientSecret: secret))
        hasCredentials = true
        message = nil
    }

    func resetCredentials() async {
        await signOut()
        auth.setCredentials(nil)
        hasCredentials = false
    }

    func signIn() async {
        isBusy = true
        defer { isBusy = false }
        message = "Finish signing in in your browser…"
        do {
            try await auth.signIn()
            isSignedIn = true
            message = nil
            await refreshAccount()
            try await ensurePlaylist(verify: true)
        } catch {
            message = error.localizedDescription
            isSignedIn = auth.isSignedIn
            return
        }
        await runCheck()
    }

    func signOut() async {
        await auth.signOut()
        isSignedIn = false
        accountName = nil
    }

    private func refreshAccount() async {
        accountName = try? await api.myChannelTitle()
        isSignedIn = auth.isSignedIn
    }

    // MARK: Channels

    @discardableResult
    func addChannel(_ input: String) async -> Bool {
        isBusy = true
        defer { isBusy = false }
        do {
            let channel = try await api.resolveChannel(input)
            if data.channels.contains(where: { $0.id == channel.id }) {
                message = "\(channel.title) is already on your list."
                return false
            }
            data.channels.append(channel)
            data.channels.sort { $0.title.localizedCaseInsensitiveCompare($1.title) == .orderedAscending }
            save()
            message = "Added \(channel.title)."
            return true
        } catch {
            message = error.localizedDescription
            isSignedIn = auth.isSignedIn
            return false
        }
    }

    func removeChannel(_ channel: TrackedChannel) {
        data.channels.removeAll { $0.id == channel.id }
        save()
    }

    // MARK: Settings

    func setMaxAge(_ minutes: Int) {
        data.maxAgeMinutes = minutes
        save()
    }

    func setPlaylist(_ input: String) async {
        let trimmed = input.trimmingCharacters(in: .whitespacesAndNewlines)
        var id = trimmed
        if let comps = URLComponents(string: trimmed),
           let list = comps.queryItems?.first(where: { $0.name == "list" })?.value {
            id = list
        }
        guard !id.isEmpty else { return }
        if id == "WL" {
            message = "YouTube doesn’t allow apps to add to Watch Later. Use one of your own playlists."
            return
        }
        isBusy = true
        defer { isBusy = false }
        do {
            guard let title = try await api.playlistTitle(id: id) else {
                message = "Couldn’t find that playlist in your account."
                return
            }
            data.targetPlaylistID = id
            data.targetPlaylistTitle = title
            save()
            message = "New videos will go to “\(title)”."
        } catch {
            message = error.localizedDescription
        }
    }

    func setLaunchAtLogin(_ enabled: Bool) {
        do {
            if enabled {
                try SMAppService.mainApp.register()
            } else {
                try SMAppService.mainApp.unregister()
            }
        } catch {
            message = "Couldn’t change login item: \(error.localizedDescription)"
        }
        launchAtLogin = SMAppService.mainApp.status == .enabled
    }

    var playlistURL: URL? {
        data.targetPlaylistID.flatMap { URL(string: "https://www.youtube.com/playlist?list=\($0)") }
    }

    private func save() {
        Store.save(data)
    }
}
