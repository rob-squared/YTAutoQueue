import Foundation
import Security

// MARK: - Keychain (OAuth client + tokens)

enum Keychain {
    private static let service = "com.local.ytautoqueue"

    private static func baseQuery(_ key: String) -> [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: key,
        ]
    }

    static func setData(_ data: Data, for key: String) {
        SecItemDelete(baseQuery(key) as CFDictionary)
        var query = baseQuery(key)
        query[kSecValueData as String] = data
        SecItemAdd(query as CFDictionary, nil)
    }

    static func data(for key: String) -> Data? {
        var query = baseQuery(key)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess else { return nil }
        return result as? Data
    }

    static func delete(_ key: String) {
        SecItemDelete(baseQuery(key) as CFDictionary)
    }

    static func setCodable<T: Encodable>(_ value: T, for key: String) {
        if let data = try? JSONEncoder().encode(value) { setData(data, for: key) }
    }

    static func codable<T: Decodable>(_ type: T.Type, for key: String) -> T? {
        guard let data = data(for: key) else { return nil }
        return try? JSONDecoder().decode(type, from: data)
    }
}

// MARK: - App data (channels, playlist, history)

struct TrackedChannel: Codable, Identifiable, Hashable {
    let id: String               // UC… channel ID
    var title: String
    var uploadsPlaylistID: String // UU… playlist of the channel's uploads
}

struct AddedVideo: Codable, Identifiable, Hashable {
    let id: String
    let title: String
    let channelTitle: String
    let addedAt: Date
}

struct PersistedState: Codable {
    var channels: [TrackedChannel] = []
    var targetPlaylistID: String? = nil
    var targetPlaylistTitle: String? = nil
    var seenVideoIDs: [String] = []   // videos already added (prevents duplicates)
    var recentAdds: [AddedVideo] = []
    var lastRun: Date? = nil
    var lastResult: String? = nil
    var maxAgeMinutes: Int = 60
}

enum Store {
    private static var fileURL: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("YTAutoQueue", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("state.json")
    }

    static func load() -> PersistedState {
        guard let data = try? Data(contentsOf: fileURL),
              let state = try? JSONDecoder().decode(PersistedState.self, from: data)
        else { return PersistedState() }
        return state
    }

    static func save(_ state: PersistedState) {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted]
        if let data = try? encoder.encode(state) {
            try? data.write(to: fileURL, options: .atomic)
        }
    }
}
