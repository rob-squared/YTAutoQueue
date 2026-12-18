import Foundation

struct UploadedVideo {
    let id: String
    let title: String
    let publishedAt: Date
}

struct APIError: LocalizedError {
    let status: Int
    let reason: String?
    let message: String
    var errorDescription: String? { message }

    static func from(data: Data, status: Int) -> APIError {
        struct Envelope: Decodable {
            struct Body: Decodable {
                struct Item: Decodable { let reason: String? }
                let message: String?
                let errors: [Item]?
            }
            let error: Body
        }
        if let env = try? JSONDecoder().decode(Envelope.self, from: data) {
            return APIError(status: status,
                            reason: env.error.errors?.first?.reason,
                            message: env.error.message ?? "HTTP \(status)")
        }
        return APIError(status: status, reason: nil, message: "HTTP \(status)")
    }
}

/// Parses what the user types into the "add channel" box.
enum ChannelInput {
    case id(String), handle(String), username(String), invalid

    static func parse(_ raw: String) -> ChannelInput {
        let s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if s.isEmpty { return .invalid }

        if s.contains("youtube.com"),
           let url = URL(string: s.hasPrefix("http") ? s : "https://" + s) {
            let parts = url.pathComponents.filter { $0 != "/" }
            guard let first = parts.first else { return .invalid }
            if first.hasPrefix("@") { return .handle(first) }
            if first == "channel", parts.count > 1 { return .id(parts[1]) }
            if first == "user", parts.count > 1 { return .username(parts[1]) }
            return .invalid
        }
        if s.hasPrefix("UC"), s.count == 24 { return .id(s) }
        if s.hasPrefix("@") { return .handle(s) }
        if !s.contains(" "), !s.contains("/") { return .handle("@" + s) }
        return .invalid
    }
}

/// Quota costs (default 10,000 units/day): list calls = 1 unit, insert/create = 50 units.
@MainActor
final class YouTubeAPI {
    private let auth: GoogleAuth

    init(auth: GoogleAuth) {
        self.auth = auth
    }

    // MARK: Response shapes

    private struct ListResponse<T: Decodable>: Decodable { let items: [T]? }

    private struct ChannelResource: Decodable {
        struct Snippet: Decodable { let title: String }
        struct ContentDetails: Decodable {
            struct Related: Decodable { let uploads: String? }
            let relatedPlaylists: Related?
        }
        let id: String
        let snippet: Snippet?
        let contentDetails: ContentDetails?
    }

    private struct PlaylistItemResource: Decodable {
        struct Snippet: Decodable { let title: String? }
        struct ContentDetails: Decodable {
            let videoId: String
            let videoPublishedAt: String?
        }
        let snippet: Snippet?
        let contentDetails: ContentDetails?
    }

    private struct PlaylistResource: Decodable {
        struct Snippet: Decodable { let title: String }
        let id: String
        let snippet: Snippet?
    }

    // MARK: Calls

    func myChannelTitle() async throws -> String? {
        let data = try await send("GET", "channels", ["part": "snippet", "mine": "true"])
        return try JSONDecoder().decode(ListResponse<ChannelResource>.self, from: data).items?.first?.snippet?.title
    }

    func resolveChannel(_ input: String) async throws -> TrackedChannel {
        var query = ["part": "snippet,contentDetails"]
        switch ChannelInput.parse(input) {
        case .id(let id): query["id"] = id
        case .handle(let handle): query["forHandle"] = handle
        case .username(let name): query["forUsername"] = name
        case .invalid:
            throw APIError(status: 0, reason: nil,
                           message: "Paste a channel URL, an @handle, or a channel ID (starts with UC).")
        }
        let data = try await send("GET", "channels", query)
        let items = try JSONDecoder().decode(ListResponse<ChannelResource>.self, from: data).items ?? []
        guard let item = items.first, let uploads = item.contentDetails?.relatedPlaylists?.uploads else {
            throw APIError(status: 404, reason: "channelNotFound", message: "Couldn’t find that channel.")
        }
        return TrackedChannel(id: item.id, title: item.snippet?.title ?? item.id, uploadsPlaylistID: uploads)
    }

    /// Most recent uploads of a channel (newest first), via its uploads playlist. Costs 1 unit.
    func recentUploads(playlistID: String) async throws -> [UploadedVideo] {
        let data = try await send("GET", "playlistItems", [
            "part": "snippet,contentDetails",
            "playlistId": playlistID,
            "maxResults": "15",
        ])
        let items = try JSONDecoder().decode(ListResponse<PlaylistItemResource>.self, from: data).items ?? []
        return items.compactMap { item in
            guard let details = item.contentDetails,
                  let published = details.videoPublishedAt,
                  let date = YouTubeAPI.parseDate(published)
            else { return nil }
            return UploadedVideo(id: details.videoId, title: item.snippet?.title ?? details.videoId, publishedAt: date)
        }
    }

    /// Returns the playlist's title if it exists and is visible to you, else nil.
    func playlistTitle(id: String) async throws -> String? {
        let data = try await send("GET", "playlists", ["part": "snippet", "id": id])
        return try JSONDecoder().decode(ListResponse<PlaylistResource>.self, from: data).items?.first?.snippet?.title
    }

    func createPlaylist(title: String, description: String) async throws -> (id: String, title: String) {
        let body: [String: Any] = [
            "snippet": ["title": title, "description": description],
            "status": ["privacyStatus": "private"],
        ]
        let data = try await send("POST", "playlists", ["part": "snippet,status"], body: body)
        let playlist = try JSONDecoder().decode(PlaylistResource.self, from: data)
        return (playlist.id, playlist.snippet?.title ?? title)
    }

    /// Appends a video to the end of a playlist (no position given = end). Costs 50 units.
    func addToPlaylist(videoID: String, playlistID: String) async throws {
        let body: [String: Any] = [
            "snippet": [
                "playlistId": playlistID,
                "resourceId": ["kind": "youtube#video", "videoId": videoID],
            ],
        ]
        _ = try await send("POST", "playlistItems", ["part": "snippet"], body: body)
    }

    // MARK: Plumbing

    private func send(_ method: String, _ path: String, _ query: [String: String],
                      body: [String: Any]? = nil, retryOn401: Bool = true) async throws -> Data {
        var comps = URLComponents(string: "https://www.googleapis.com/youtube/v3/\(path)")!
        comps.queryItems = query.map { URLQueryItem(name: $0.key, value: $0.value) }

        var req = URLRequest(url: comps.url!)
        req.httpMethod = method
        let token = try await auth.validAccessToken()
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        if let body {
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
            req.httpBody = try JSONSerialization.data(withJSONObject: body)
        }

        let (data, response) = try await URLSession.shared.data(for: req)
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0

        if status == 401 && retryOn401 {
            auth.expireAccessToken()
            return try await send(method, path, query, body: body, retryOn401: false)
        }
        guard (200..<300).contains(status) else {
            throw APIError.from(data: data, status: status)
        }
        return data
    }

    static func parseDate(_ string: String) -> Date? {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: string) { return date }
        formatter.formatOptions = [.withInternetDateTime]
        return formatter.date(from: string)
    }
}
