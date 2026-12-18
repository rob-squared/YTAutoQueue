import Foundation
import AppKit
import CryptoKit
import Security

struct ClientCredentials: Codable {
    var clientID: String
    var clientSecret: String
}

struct OAuthTokens: Codable {
    var accessToken: String
    var refreshToken: String
    var expiry: Date
}

enum AuthError: LocalizedError {
    case missingCredentials
    case notSignedIn
    case sessionExpired
    case stateMismatch
    case denied(String)
    case tokenEndpoint(code: String, message: String)
    case timedOut
    case noPort

    var errorDescription: String? {
        switch self {
        case .missingCredentials: return "Add your Google OAuth client ID and secret first."
        case .notSignedIn: return "Not signed in to Google."
        case .sessionExpired: return "Your Google sign-in expired or was revoked. Please sign in again."
        case .stateMismatch: return "The sign-in response didn’t match the request. Please try again."
        case .denied(let reason): return "Google sign-in was cancelled or denied (\(reason))."
        case .tokenEndpoint(_, let message): return "Google sign-in error: \(message)"
        case .timedOut: return "Sign-in timed out. Please try again."
        case .noPort: return "Couldn’t open a local port for the sign-in redirect."
        }
    }
}

/// Google "installed app" OAuth flow: opens your browser, receives the redirect on
/// 127.0.0.1, exchanges the code (with PKCE) and keeps a refresh token in the Keychain.
@MainActor
final class GoogleAuth {
    static let scope = "https://www.googleapis.com/auth/youtube"

    private(set) var credentials: ClientCredentials?
    private(set) var tokens: OAuthTokens?

    init() {
        credentials = Keychain.codable(ClientCredentials.self, for: "client")
        tokens = Keychain.codable(OAuthTokens.self, for: "tokens")
    }

    var isSignedIn: Bool { tokens != nil }

    func setCredentials(_ creds: ClientCredentials?) {
        credentials = creds
        if let creds {
            Keychain.setCodable(creds, for: "client")
        } else {
            Keychain.delete("client")
        }
    }

    // MARK: Sign in

    func signIn() async throws {
        guard let creds = credentials else { throw AuthError.missingCredentials }

        let server = try LoopbackServer()
        let port = try await server.start()
        defer { server.stop() }
        guard port != 0 else { throw AuthError.noPort }

        let redirectURI = "http://127.0.0.1:\(port)"
        let verifier = Self.randomURLSafe(bytes: 48)
        let challenge = Self.base64URL(Data(SHA256.hash(data: Data(verifier.utf8))))
        let state = Self.randomURLSafe(bytes: 16)

        var comps = URLComponents(string: "https://accounts.google.com/o/oauth2/v2/auth")!
        comps.queryItems = [
            URLQueryItem(name: "client_id", value: creds.clientID),
            URLQueryItem(name: "redirect_uri", value: redirectURI),
            URLQueryItem(name: "response_type", value: "code"),
            URLQueryItem(name: "scope", value: Self.scope),
            URLQueryItem(name: "code_challenge", value: challenge),
            URLQueryItem(name: "code_challenge_method", value: "S256"),
            URLQueryItem(name: "access_type", value: "offline"),
            URLQueryItem(name: "prompt", value: "consent select_account"),
            URLQueryItem(name: "state", value: state),
        ]
        NSWorkspace.shared.open(comps.url!)

        let callback = try await server.waitForCallback(timeout: 300)
        let items = callback.queryItems ?? []
        let value: (String) -> String? = { name in items.first { $0.name == name }?.value }

        if let error = value("error") { throw AuthError.denied(error) }
        guard value("state") == state else { throw AuthError.stateMismatch }
        guard let code = value("code") else { throw AuthError.denied("no authorization code") }

        let response = try await tokenRequest([
            "code": code,
            "client_id": creds.clientID,
            "client_secret": creds.clientSecret,
            "redirect_uri": redirectURI,
            "grant_type": "authorization_code",
            "code_verifier": verifier,
        ])
        guard let access = response.access_token, let refresh = response.refresh_token else {
            throw AuthError.tokenEndpoint(code: "missing_token", message: "Google didn’t return a refresh token.")
        }
        let newTokens = OAuthTokens(
            accessToken: access,
            refreshToken: refresh,
            expiry: Date().addingTimeInterval(response.expires_in ?? 3600)
        )
        tokens = newTokens
        Keychain.setCodable(newTokens, for: "tokens")
    }

    // MARK: Tokens

    func validAccessToken() async throws -> String {
        guard let creds = credentials else { throw AuthError.missingCredentials }
        guard var current = tokens else { throw AuthError.notSignedIn }
        if current.expiry.timeIntervalSinceNow > 60 { return current.accessToken }

        let response: TokenResponse
        do {
            response = try await tokenRequest([
                "refresh_token": current.refreshToken,
                "client_id": creds.clientID,
                "client_secret": creds.clientSecret,
                "grant_type": "refresh_token",
            ])
        } catch AuthError.tokenEndpoint(let code, _) where code == "invalid_grant" {
            tokens = nil
            Keychain.delete("tokens")
            throw AuthError.sessionExpired
        }

        guard let access = response.access_token else {
            throw AuthError.tokenEndpoint(code: "missing_token", message: "No access token in refresh response.")
        }
        current.accessToken = access
        current.expiry = Date().addingTimeInterval(response.expires_in ?? 3600)
        if let newRefresh = response.refresh_token { current.refreshToken = newRefresh }
        tokens = current
        Keychain.setCodable(current, for: "tokens")
        return access
    }

    /// Forces a refresh on the next request (used after a 401).
    func expireAccessToken() {
        tokens?.expiry = .distantPast
    }

    func signOut() async {
        if let refresh = tokens?.refreshToken {
            var req = URLRequest(url: URL(string: "https://oauth2.googleapis.com/revoke")!)
            req.httpMethod = "POST"
            req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
            req.httpBody = Data(Self.formEncode(["token": refresh]).utf8)
            _ = try? await URLSession.shared.data(for: req)
        }
        tokens = nil
        Keychain.delete("tokens")
    }

    // MARK: Helpers

    private struct TokenResponse: Decodable {
        let access_token: String?
        let refresh_token: String?
        let expires_in: Double?
        let error: String?
        let error_description: String?
    }

    private func tokenRequest(_ params: [String: String]) async throws -> TokenResponse {
        var req = URLRequest(url: URL(string: "https://oauth2.googleapis.com/token")!)
        req.httpMethod = "POST"
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        req.httpBody = Data(Self.formEncode(params).utf8)
        let (data, _) = try await URLSession.shared.data(for: req)
        let response = try JSONDecoder().decode(TokenResponse.self, from: data)
        if let error = response.error {
            throw AuthError.tokenEndpoint(code: error, message: response.error_description ?? error)
        }
        return response
    }

    static func formEncode(_ params: [String: String]) -> String {
        let allowed = CharacterSet(charactersIn:
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
        return params.map { key, value in
            "\(key)=\(value.addingPercentEncoding(withAllowedCharacters: allowed) ?? "")"
        }.joined(separator: "&")
    }

    static func randomURLSafe(bytes count: Int) -> String {
        var data = Data(count: count)
        _ = data.withUnsafeMutableBytes { buffer in
            SecRandomCopyBytes(kSecRandomDefault, count, buffer.baseAddress!)
        }
        return base64URL(data)
    }

    static func base64URL(_ data: Data) -> String {
        data.base64EncodedString()
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }
}
