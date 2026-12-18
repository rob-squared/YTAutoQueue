import Foundation
import Network

/// Tiny HTTP server on 127.0.0.1 that receives Google's OAuth redirect
/// (http://127.0.0.1:<port>/?code=…&state=…) after you sign in in your browser.
final class LoopbackServer {
    private let listener: NWListener
    private let queue = DispatchQueue(label: "YTAutoQueue.loopback")
    private var pending: Result<URLComponents, Error>?
    private var waiter: CheckedContinuation<URLComponents, Error>?
    private var delivered = false

    init() throws {
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: .any)
        listener = try NWListener(using: params)
    }

    /// Starts listening and returns the port the system picked.
    func start() async throws -> UInt16 {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<UInt16, Error>) in
            var resumed = false
            listener.stateUpdateHandler = { [weak self] state in
                guard !resumed else { return }
                switch state {
                case .ready:
                    resumed = true
                    cont.resume(returning: self?.listener.port?.rawValue ?? 0)
                case .failed(let error):
                    resumed = true
                    cont.resume(throwing: error)
                case .cancelled:
                    resumed = true
                    cont.resume(throwing: CancellationError())
                default:
                    break
                }
            }
            listener.newConnectionHandler = { [weak self] connection in
                self?.handle(connection)
            }
            listener.start(queue: queue)
        }
    }

    /// Waits for the browser to hit the redirect URL.
    func waitForCallback(timeout: TimeInterval) async throws -> URLComponents {
        queue.asyncAfter(deadline: .now() + timeout) { [weak self] in
            self?.deliver(.failure(AuthError.timedOut))
        }
        return try await withCheckedThrowingContinuation { cont in
            queue.async {
                if let result = self.pending {
                    self.pending = nil
                    cont.resume(with: result)
                } else {
                    self.waiter = cont
                }
            }
        }
    }

    func stop() {
        listener.cancel()
    }

    // Runs on `queue`.
    private func deliver(_ result: Result<URLComponents, Error>) {
        guard !delivered else { return }
        delivered = true
        if let waiter {
            self.waiter = nil
            waiter.resume(with: result)
        } else {
            pending = result
        }
    }

    private func handle(_ connection: NWConnection) {
        connection.start(queue: queue)
        connection.receive(minimumIncompleteLength: 1, maximumLength: 65_536) { [weak self] data, _, _, _ in
            guard let self,
                  let data,
                  let request = String(data: data, encoding: .utf8),
                  let firstLine = request.components(separatedBy: "\r\n").first
            else {
                connection.cancel()
                return
            }

            let parts = firstLine.split(separator: " ")
            let path = parts.count >= 2 ? String(parts[1]) : "/"
            let components = URLComponents(string: "http://127.0.0.1" + path)
            let isOAuthReply = components?.queryItems?.contains { $0.name == "code" || $0.name == "error" } ?? false

            let body: String
            let status: String
            if isOAuthReply {
                status = "200 OK"
                body = """
                <!doctype html><html><head><meta charset="utf-8"><title>YT Auto Queue</title></head>
                <body style="font-family:-apple-system,sans-serif;text-align:center;padding-top:80px">
                <h2>You’re signed in.</h2><p>You can close this tab and go back to the menu bar app.</p>
                </body></html>
                """
            } else {
                status = "404 Not Found"
                body = "Not found"
            }

            let response = "HTTP/1.1 \(status)\r\nContent-Type: text/html; charset=utf-8\r\n"
                + "Content-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n\(body)"
            connection.send(content: Data(response.utf8), completion: .contentProcessed { _ in
                connection.cancel()
            })

            if isOAuthReply, let components {
                self.deliver(.success(components))
            }
        }
    }
}
