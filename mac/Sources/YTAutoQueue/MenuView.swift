import SwiftUI
import AppKit

struct MenuView: View {
    @EnvironmentObject var state: AppState

    @State private var channelInput = ""
    @State private var clientID = ""
    @State private var clientSecret = ""
    @State private var playlistInput = ""
    @State private var showSettings = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            header
            Divider()

            if !state.hasCredentials {
                credentialsForm
            } else if !state.isSignedIn {
                signInSection
            } else {
                mainSection
            }

            if let message = state.message {
                Text(message)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }

            Divider()
            footer
        }
        .padding(14)
        .frame(width: 340)
    }

    // MARK: Sections

    private var header: some View {
        HStack {
            Image(systemName: "play.rectangle.on.rectangle.fill")
                .foregroundStyle(.red)
            Text("YT Auto Queue").font(.headline)
            Spacer()
            if state.isRunning || state.isBusy {
                ProgressView().controlSize(.small)
            }
        }
    }

    private var credentialsForm: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Connect a Google OAuth client").font(.subheadline.bold())
            Text("Paste the client ID and secret of a “Desktop app” OAuth client from Google Cloud Console. The README walks you through it.")
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            TextField("Client ID", text: $clientID)
                .textFieldStyle(.roundedBorder)
            SecureField("Client secret", text: $clientSecret)
                .textFieldStyle(.roundedBorder)
            Button("Save") {
                state.saveCredentials(clientID: clientID, clientSecret: clientSecret)
                clientSecret = ""
            }
            .disabled(clientID.isEmpty || clientSecret.isEmpty)
        }
    }

    private var signInSection: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Sign in so videos are saved to your YouTube account.")
                .font(.caption)
                .foregroundStyle(.secondary)
            Button {
                Task { await state.signIn() }
            } label: {
                Label("Sign in with Google", systemImage: "person.badge.key")
            }
            .buttonStyle(.borderedProminent)
            .disabled(state.isBusy)

            Button("Use a different OAuth client…") {
                Task { await state.resetCredentials() }
            }
            .buttonStyle(.link)
            .font(.caption)
        }
    }

    private var mainSection: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Image(systemName: "person.crop.circle")
                Text(state.accountName ?? "Signed in").lineLimit(1)
                Spacer()
                Button("Sign out") { Task { await state.signOut() } }
                    .buttonStyle(.link)
            }

            if let title = state.data.targetPlaylistTitle {
                HStack {
                    Image(systemName: "list.bullet.rectangle")
                    Text(title).lineLimit(1)
                    Spacer()
                    Button("Open") {
                        if let url = state.playlistURL { NSWorkspace.shared.open(url) }
                    }
                    .buttonStyle(.link)
                }
            }

            Text("Channels (\(state.data.channels.count))").font(.subheadline.bold())
            channelList

            HStack {
                TextField("@handle, channel URL or ID", text: $channelInput)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit(addChannel)
                Button("Add", action: addChannel)
                    .disabled(channelInput.isEmpty || state.isBusy)
            }

            if !state.data.recentAdds.isEmpty {
                Text("Recently added").font(.subheadline.bold())
                ForEach(Array(state.data.recentAdds.prefix(5))) { video in
                    Button {
                        if let url = URL(string: "https://www.youtube.com/watch?v=\(video.id)") {
                            NSWorkspace.shared.open(url)
                        }
                    } label: {
                        VStack(alignment: .leading, spacing: 1) {
                            Text(video.title).lineLimit(1)
                            Text("\(video.channelTitle) · \(video.addedAt, style: .relative) ago")
                                .font(.caption2)
                                .foregroundStyle(.secondary)
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
            }

            DisclosureGroup("Settings", isExpanded: $showSettings) {
                VStack(alignment: .leading, spacing: 8) {
                    Picker("Skip videos older than", selection: Binding(
                        get: { state.data.maxAgeMinutes },
                        set: { state.setMaxAge($0) }
                    )) {
                        Text("1 hour").tag(60)
                        Text("90 minutes").tag(90)
                        Text("2 hours").tag(120)
                        Text("3 hours").tag(180)
                    }
                    Toggle("Launch at login", isOn: Binding(
                        get: { state.launchAtLogin },
                        set: { state.setLaunchAtLogin($0) }
                    ))
                    Text("Send videos to one of your own playlists instead:")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    HStack {
                        TextField("Playlist URL or ID", text: $playlistInput)
                            .textFieldStyle(.roundedBorder)
                        Button("Set") {
                            let input = playlistInput
                            playlistInput = ""
                            Task { await state.setPlaylist(input) }
                        }
                        .disabled(playlistInput.isEmpty || state.isBusy)
                    }
                }
                .padding(.top, 6)
            }
        }
    }

    @ViewBuilder
    private var channelList: some View {
        if state.data.channels.isEmpty {
            Text("No channels yet. Add one below.")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else if state.data.channels.count > 6 {
            ScrollView { channelRows }
                .frame(height: 150)
        } else {
            channelRows
        }
    }

    private var channelRows: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(state.data.channels) { channel in
                HStack {
                    Text(channel.title).lineLimit(1)
                    Spacer()
                    Button {
                        state.removeChannel(channel)
                    } label: {
                        Image(systemName: "minus.circle")
                    }
                    .buttonStyle(.borderless)
                    .help("Stop watching this channel")
                }
            }
        }
    }

    private var footer: some View {
        VStack(alignment: .leading, spacing: 6) {
            if let last = state.data.lastRun {
                Text("Last check \(last, style: .relative) ago. \(state.data.lastResult ?? "")")
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if state.isSignedIn, let next = state.nextRun {
                Text("Next check at \(next, style: .time)")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            HStack {
                Button("Check now") { Task { await state.runCheck() } }
                    .disabled(!state.isSignedIn || state.isRunning)
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }
            }
        }
    }

    private func addChannel() {
        let input = channelInput
        guard !input.isEmpty else { return }
        Task {
            if await state.addChannel(input) {
                channelInput = ""
            }
        }
    }
}
