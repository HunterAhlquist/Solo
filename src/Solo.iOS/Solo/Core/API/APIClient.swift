import Foundation

/// What the API said when it refused: RFC 7807 problem details where the body
/// has them, the bare status where it does not (a proxy's error page, say).
nonisolated struct APIError: LocalizedError, Sendable {
    var status: Int
    var title: String?
    var detail: String?
    var retryAfter: TimeInterval?

    var isConflict: Bool { status == 409 }
    /// A conflict over a version that is no longer the current one, which not every 409 is.
    var isStale: Bool { isConflict && title == "Content changed" }
    var isUnauthorized: Bool { status == 401 }
    var isForbidden: Bool { status == 403 }
    var isNotFound: Bool { status == 404 }

    var errorDescription: String? {
        detail ?? title ?? HTTPURLResponse.localizedString(forStatusCode: status).capitalized
    }
}

/// The request never reached the instance, or its answer never reached us.
nonisolated struct ConnectionError: LocalizedError, Sendable {
    var host: String

    var errorDescription: String? { "Couldn't reach \(host). Check your connection and try again." }
}

nonisolated enum SoloJSON {
    static let encoder: JSONEncoder = {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .custom { date, encoder in
            var container = encoder.singleValueContainer()
            try container.encode(date.formatted(.iso8601.year().month().day()
                .timeZone(separator: .omitted).time(includingFractionalSeconds: true)))
        }
        return encoder
    }()

    static let decoder: JSONDecoder = {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let text = try decoder.singleValueContainer().decode(String.self)
            guard let date = parseDate(text) else {
                throw DecodingError.dataCorrupted(.init(codingPath: decoder.codingPath, debugDescription: "Not a date: \(text)"))
            }
            return date
        }
        return decoder
    }()

    /// .NET writes up to seven fractional digits and, for an unspecified-kind
    /// DateTime, no zone at all. Foundation's ISO 8601 parsers accept neither,
    /// so the string is normalized to milliseconds and UTC first.
    static func parseDate(_ text: String) -> Date? {
        var value = text
        var zone = "Z"
        if value.hasSuffix("Z") {
            value.removeLast()
        } else if let match = value.firstMatch(of: /[+-]\d{2}:\d{2}$/) {
            zone = String(match.output)
            value.removeSubrange(match.range)
        }

        var fraction = "000"
        if let dot = value.firstIndex(of: ".") {
            fraction = String(value[value.index(after: dot)...].prefix(3)).padding(toLength: 3, withPad: "0", startingAt: 0)
            value = String(value[..<dot])
        }

        return try? Date("\(value).\(fraction)\(zone)", strategy: .iso8601.year().month().day()
            .timeZone(separator: .colon).time(includingFractionalSeconds: true))
    }

    @concurrent static func decode<T: Decodable & Sendable>(_ type: T.Type, from data: Data) async throws -> T {
        try decoder.decode(type, from: data)
    }
}

/// The one way the app talks to an instance. Every request resolves against the
/// instance's base address, carries the session token, and names this client's
/// hub connection so the server can leave it out of its own change broadcasts.
final class APIClient {
    let baseURL: URL
    private let session: URLSession
    private let cache: ResponseCache

    /// The `solo_` session token, once signed in.
    var token: String?
    /// The live hub connection, when there is one (see HubClient).
    var connectionId: String?
    /// Raised when a request carrying the token comes back 401: the session ended somewhere else.
    var onUnauthorized: (() -> Void)?
    /// Raised as requests succeed or fail to connect, for the connection indicator.
    var onReachabilityChanged: ((Bool) -> Void)?
    /// How the last request fared: whether it got to the instance at all. Nil until one is made.
    /// A session that starts on what was kept from last time reads this to know that it did.
    private(set) var reachable: Bool?

    init(baseURL: URL, token: String? = nil) {
        // A trailing slash makes relative composition behave: without it the
        // base's last path segment is discarded.
        self.baseURL = baseURL.absoluteString.hasSuffix("/") ? baseURL : URL(string: baseURL.absoluteString + "/")!
        self.token = token
        let configuration = URLSessionConfiguration.default
        configuration.timeoutIntervalForRequest = 20
        configuration.waitsForConnectivity = false
        configuration.httpAdditionalHeaders = ["Accept": "application/json"]
        // The session goes to the instance and nowhere a redirect might send it.
        session = URLSession(configuration: configuration, delegate: RedirectGuard(), delegateQueue: nil)
        cache = ResponseCache(namespace: self.baseURL.absoluteString)
    }

    func url(_ path: String) -> URL {
        if path.hasPrefix("//") || path.hasPrefix("/\\") || path.hasPrefix("\\") {
            return baseURL.appending(path: "__invalid_path__")
        }
        let relative = path.hasPrefix("/") ? String(path.dropFirst()) : path
        if let candidate = URL(string: relative, relativeTo: baseURL)?.absoluteURL,
           Self.isSameOrigin(candidate, as: baseURL) {
            return candidate
        }
        return baseURL.appending(path: "__invalid_path__")
    }

    static func isSameOrigin(_ candidate: URL, as origin: URL) -> Bool {
        guard candidate.user == nil, candidate.password == nil,
              let candidateScheme = candidate.scheme?.lowercased(),
              let originScheme = origin.scheme?.lowercased(),
              candidateScheme == originScheme,
              let candidateHost = candidate.host()?.lowercased(),
              let originHost = origin.host()?.lowercased(),
              candidateHost == originHost else {
            return false
        }
        let defaultPort = originScheme == "https" ? 443 : 80
        return (candidate.port ?? defaultPort) == (origin.port ?? defaultPort)
    }

    static func sanitizeHeaderParam(_ value: String) -> String {
        var result = ""
        result.reserveCapacity(value.count)
        for scalar in value.unicodeScalars {
            if scalar.value < 0x20 || scalar.value == 0x7F {
                continue
            }
            if scalar == "\"" || scalar == "\\" {
                result.append("_")
            } else {
                result.unicodeScalars.append(scalar)
            }
        }
        return result
    }

    static func sanitizeHeaderLine(_ value: String) -> String {
        String(value.unicodeScalars.filter { $0.value >= 0x20 && $0.value != 0x7F })
    }

    var host: String { baseURL.host() ?? baseURL.absoluteString }

    // MARK: Verbs

    func get<T: Decodable & Sendable>(_ path: String, as type: T.Type = T.self) async throws -> T {
        let data = try await data(for: request("GET", path), cacheKey: path)
        return try await SoloJSON.decode(type, from: data)
    }

    /// As the instance has it now, or an error: never the last answer. A good one is kept as `get` keeps it.
    func getNow<T: Decodable & Sendable>(_ path: String, as type: T.Type = T.self) async throws -> T {
        let data = try await data(for: request("GET", path))
        let made = try await SoloJSON.decode(type, from: data)
        await cache.store(data, for: path)
        return made
    }

    func send<T: Decodable & Sendable>(_ method: String, _ path: String, body: (any Encodable & Sendable)? = nil,
                                       as type: T.Type = T.self) async throws -> T {
        let data = try await data(for: request(method, path, body: body))
        return try await SoloJSON.decode(type, from: data)
    }

    func send(_ method: String, _ path: String, body: (any Encodable & Sendable)? = nil) async throws {
        _ = try await data(for: request(method, path, body: body))
    }

    func bytes(_ path: String) async throws -> (Data, String?) {
        var request = request("GET", path)
        request.setValue("*/*", forHTTPHeaderField: "Accept")
        let (data, response) = try await perform(request)
        return (data, response.value(forHTTPHeaderField: "Content-Type"))
    }

    func upload<T: Decodable & Sendable>(_ method: String = "POST", _ path: String, data body: Data, contentType: String,
                                         as type: T.Type = T.self) async throws -> T {
        var request = request(method, path)
        request.setValue(contentType, forHTTPHeaderField: "Content-Type")
        request.httpBody = body
        return try await SoloJSON.decode(type, from: try await data(for: request))
    }

    /// A multipart form with one file part, which is how images are uploaded.
    func uploadFile<T: Decodable & Sendable>(_ path: String, method: String = "POST", field: String = "file", fileName: String,
                                             contentType: String, data file: Data, as type: T.Type = T.self) async throws -> T {
        let boundary = "solo-\(UUID().uuidString)"
        let safeField = Self.sanitizeHeaderParam(field)
        let safeFileName = Self.sanitizeHeaderParam(fileName)
        let safeContentType = Self.sanitizeHeaderLine(contentType)
        var body = Data()
        body.append("--\(boundary)\r\nContent-Disposition: form-data; name=\"\(safeField)\"; filename=\"\(safeFileName)\"\r\n".data(using: .utf8)!)
        body.append("Content-Type: \(safeContentType)\r\n\r\n".data(using: .utf8)!)
        body.append(file)
        body.append("\r\n--\(boundary)--\r\n".data(using: .utf8)!)
        return try await upload(method, path, data: body, contentType: "multipart/form-data; boundary=\(boundary)")
    }

    func clearCache() async {
        await cache.clear()
    }

    /// Asks the instance whether it is there, and nothing else: never answered from what is
    /// kept, and not waited on for long. Any answer at all is a yes.
    func ping() async -> Bool {
        var request = request("GET", "api/config/version")
        request.timeoutInterval = 6
        request.cachePolicy = .reloadIgnoringLocalAndRemoteCacheData
        do {
            _ = try await perform(request)
            return true
        } catch is ConnectionError {
            return false
        } catch {
            return true
        }
    }

    // MARK: Plumbing

    func request(_ method: String, _ path: String, body: (any Encodable & Sendable)? = nil) -> URLRequest {
        var request = URLRequest(url: url(path))
        request.httpMethod = method
        if let token {
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        if let connectionId {
            request.setValue(connectionId, forHTTPHeaderField: "X-Connection-Id")
        }
        if let body {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try? SoloJSON.encoder.encode(body)
        }
        return request
    }

    /// `cacheKey` is set for reads: their last good answer is kept on disk and
    /// stands in when the instance can't be reached, so the app opens to what
    /// it last showed rather than to nothing.
    private func data(for request: URLRequest, cacheKey: String? = nil) async throws -> Data {
        do {
            let (data, _) = try await perform(request)
            if let cacheKey {
                await cache.store(data, for: cacheKey)
            }
            return data
        } catch let error as ConnectionError {
            if let cacheKey, let cached = await cache.load(cacheKey) {
                return cached
            }
            throw error
        }
    }

    private func perform(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await reaching { try await session.data(for: request) }
        return (data, try answered(response, data, to: request))
    }

    /// Runs a request, and tells an instance that can't be reached from one that answers.
    private func reaching<T: Sendable>(_ request: () async throws -> T) async throws -> T {
        do {
            return try await request()
        } catch let error as URLError where error.code != .cancelled {
            reachable = false
            onReachabilityChanged?(false)
            throw ConnectionError(host: host)
        }
    }

    /// The answer's head, or what the instance refused with, which its body says.
    private func answered(_ response: URLResponse, _ data: Data, to request: URLRequest) throws -> HTTPURLResponse {
        guard let http = response as? HTTPURLResponse else {
            throw ConnectionError(host: host)
        }
        reachable = true
        onReachabilityChanged?(true)

        guard (200..<300).contains(http.statusCode) else {
            let problem = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
            let retry = http.value(forHTTPHeaderField: "Retry-After").flatMap(TimeInterval.init)
            let error = APIError(status: http.statusCode, title: problem?["title"] as? String,
                                 detail: problem?["detail"] as? String, retryAfter: retry)
            if error.isUnauthorized, request.value(forHTTPHeaderField: "Authorization") != nil {
                onUnauthorized?()
            }
            throw error
        }
        return http
    }

    // MARK: Events

    /// Sends a request that is answered a piece at a time, for as long as the answer is being
    /// made. Cancelling the task that reads it closes the connection.
    func events(_ method: String, _ path: String, body: (any Encodable & Sendable)? = nil) -> AsyncThrowingStream<ServerSentEvent, any Error> {
        var request = request(method, path, body: body)
        request.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        // Counted from the last sign of life, which an instance with nothing to tell still gives.
        request.timeoutInterval = 60
        let asked = request
        return AsyncThrowingStream { continuation in
            let reading = Task {
                do {
                    let (bytes, response) = try await reaching { try await session.bytes(for: asked) }
                    var refusal = Data()
                    if (response as? HTTPURLResponse).map({ (200..<300).contains($0.statusCode) }) != true {
                        for try await byte in bytes.prefix(65_536) { refusal.append(byte) }
                    }
                    let head = try answered(response, refusal, to: asked)
                    // A page from whatever is between here and the instance. Read as events it would be none
                    // at all, which looks like an answer that was lost on the way.
                    guard head.mimeType == "text/event-stream" else {
                        throw APIError(status: head.statusCode, title: "Not a stream",
                                       detail: "Something between this device and \(host) answered in its place. Check the connection and try again.")
                    }
                    try await Self.read(bytes, into: continuation)
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            continuation.onTermination = { _ in reading.cancel() }
        }
    }

    /// Off the main actor: it is a loop over every byte.
    @concurrent private nonisolated static func read(
        _ bytes: URLSession.AsyncBytes, into continuation: AsyncThrowingStream<ServerSentEvent, any Error>.Continuation) async throws {
        var reader = ServerSentEventReader()
        for try await byte in bytes {
            if let event = reader.take(byte) { continuation.yield(event) }
            if reader.overflowed {
                throw APIError(status: 502, title: "Event too large",
                               detail: "The server sent a stream event exceeding the 4 MB limit.")
            }
        }
    }

    // MARK: Large files

    /// Sends a file's bytes from memory a piece at a time (FileStorage.swift), telling how much of them has gone.
    func send(piece: Data, _ path: String, progress: @escaping @Sendable (Double) -> Void) async throws -> Data {
        var request = request("PUT", path)
        request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
        // Counted from the last sign of life. The answer waits for the instance's disk.
        request.timeoutInterval = 60
        let (data, response) = try await reaching {
            try await session.upload(for: request, from: piece, delegate: TransferDelegate(progress))
        }
        _ = try answered(response, data, to: request)
        return data
    }

    /// Downloads to a file, never through memory. The file is the caller's to move or remove.
    func download(_ path: String, progress: @escaping @Sendable (Double) -> Void) async throws -> URL {
        var request = request("GET", path)
        request.setValue("*/*", forHTTPHeaderField: "Accept")
        request.timeoutInterval = 60
        let (file, response) = try await reaching {
            try await session.download(for: request, delegate: TransferDelegate(progress))
        }
        let refusal = (response as? HTTPURLResponse).map { (200..<300).contains($0.statusCode) } == true ? Data() : (try? Data(contentsOf: file)) ?? Data()
        do {
            _ = try answered(response, refusal, to: request)
        } catch {
            try? FileManager.default.removeItem(at: file)
            throw error
        }
        return file
    }
}

/// Tells how far one transfer has got. It stands in the session's delegate's place for its
/// task, so it keeps the session's rule about redirects too.
nonisolated private final class TransferDelegate: NSObject, URLSessionTaskDelegate, @unchecked Sendable {
    private let progress: @Sendable (Double) -> Void
    private let redirects = RedirectGuard()
    private var observation: NSKeyValueObservation?

    init(_ progress: @escaping @Sendable (Double) -> Void) {
        self.progress = progress
    }

    func urlSession(_ session: URLSession, didCreateTask task: URLSessionTask) {
        observation = task.progress.observe(\.fractionCompleted) { [progress] now, _ in progress(now.fractionCompleted) }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        redirects.urlSession(session, task: task, willPerformHTTPRedirection: response, newRequest: request, completionHandler: completionHandler)
    }
}

/// The last good answer to each read, on disk. Not a sync engine: it only keeps
/// the app legible while the instance is out of reach.
actor ResponseCache {
    private let directory: URL

    init(namespace: String) {
        let root = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        directory = root.appending(path: "responses/\(Self.fileName(namespace))", directoryHint: .isDirectory)
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
    }

    func store(_ data: Data, for key: String) {
        try? data.write(to: file(key), options: .atomic)
    }

    func load(_ key: String) -> Data? {
        try? Data(contentsOf: file(key))
    }

    func clear() {
        try? FileManager.default.removeItem(at: directory)
        try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
    }

    private func file(_ key: String) -> URL {
        directory.appending(path: Self.fileName(key))
    }

    private static func fileName(_ text: String) -> String {
        var hash: UInt64 = 0xcbf2_9ce4_8422_2325
        for byte in text.utf8 {
            hash = (hash ^ UInt64(byte)) &* 0x100_0000_01b3
        }
        return String(hash, radix: 16)
    }
}
