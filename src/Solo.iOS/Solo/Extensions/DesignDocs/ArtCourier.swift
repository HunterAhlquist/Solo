import Foundation
import Synchronization

// Concept art can be hundreds of megabytes, which nobody keeps an app open for. The courier
// carries its files in a background URLSession: the system goes on with those while the app is
// suspended, picks up where it was when a connection comes back, and starts the app again when
// they have arrived. One for each instance and person, for as long as the app runs — a session
// of this kind can't be made twice — whoever is listening, or nobody.

/// One thing being carried: an original to this device, or a piece of one to the instance.
nonisolated enum ArtErrand: Hashable, Sendable {
    case fetch(UUID)
    case piece(upload: UUID, number: Int)

    /// What the system keeps with the task, which outlasts the app.
    var text: String {
        switch self {
        case .fetch(let id): "fetch|\(id.api)"
        case .piece(let upload, let number): "piece|\(upload.api)|\(number)"
        }
    }

    init?(_ text: String?) {
        let parts = (text ?? "").split(separator: "|").map(String.init)
        if parts.count == 2, parts[0] == "fetch", let id = UUID(uuidString: parts[1]) {
            self = .fetch(id)
        } else if parts.count == 3, parts[0] == "piece", let upload = UUID(uuidString: parts[1]), let number = Int(parts[2]) {
            self = .piece(upload: upload, number: number)
        } else {
            return nil
        }
    }
}

nonisolated final class ArtCourier: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
    enum News: Sendable {
        case arrived(ArtErrand)
        /// The instance answered, and not with the file: its status.
        case refused(ArtErrand, Int)
        case failed(ArtErrand)
        case moved(ArtErrand, Int64)
    }

    typealias Listener = @MainActor @Sendable (News) -> Void

    static let prefix = (Bundle.main.bundleIdentifier ?? "com.hunterahlquist.solo.native") + ".art."

    private static let couriers = Mutex<[String: ArtCourier]>([:])

    /// `folder` holds the files, each under its id, with what is on its way out in `pieces`.
    static func of(_ scope: String, folder: URL) -> ArtCourier {
        couriers.withLock { known in
            if let courier = known[scope] { return courier }
            let courier = ArtCourier(scope, folder: folder)
            known[scope] = courier
            return courier
        }
    }

    private struct State {
        var listener: Listener?
        var told: [ArtErrand: Date] = [:]
        var unwanted: Set<ArtErrand> = []
        var idle: [CheckedContinuation<Void, Never>] = []
    }

    private let folder: URL
    private let state = Mutex(State())
    private let redirects = RedirectGuard()
    private var session: URLSession!

    private init(_ scope: String, folder: URL) {
        self.folder = folder
        super.init()
        let configuration = URLSessionConfiguration.background(withIdentifier: Self.prefix + scope)
        configuration.sessionSendsLaunchEvents = true
        // Not when the system thinks best: someone is waiting for it.
        configuration.isDiscretionary = false
        configuration.httpMaximumConnectionsPerHost = 3
        configuration.urlCache = nil
        session = URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
    }

    func listen(_ listener: Listener?) { state.withLock { $0.listener = listener } }

    func underway() async -> Set<ArtErrand> {
        Set(await session.allTasks.filter { $0.state == .running || $0.state == .suspended }.compactMap { ArtErrand($0.taskDescription) })
    }

    // MARK: Files

    private func resume(_ id: UUID) -> URL { folder.appending(path: "\(id.api).resume") }
    private func piece(_ upload: UUID, _ number: Int) -> URL { folder.appending(path: "pieces/\(upload.api)-\(number)") }

    func fetch(_ id: UUID, _ request: URLRequest) {
        let errand = ArtErrand.fetch(id)
        _ = state.withLock { $0.unwanted.remove(errand) }
        let task: URLSessionDownloadTask
        if let data = try? Data(contentsOf: resume(id)) {
            // Used once: should it be no good, the next try is from the beginning.
            try? FileManager.default.removeItem(at: resume(id))
            task = session.downloadTask(withResumeData: data)
        } else {
            task = session.downloadTask(with: request)
        }
        task.taskDescription = errand.text
        task.priority = URLSessionTask.lowPriority
        task.resume()
    }

    /// The system takes what it uploads in the background from a file.
    func send(_ data: Data, of upload: UUID, _ number: Int, _ request: URLRequest) throws {
        let errand = ArtErrand.piece(upload: upload, number: number), file = piece(upload, number)
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: file)
        _ = state.withLock { $0.unwanted.remove(errand) }
        let task = session.uploadTask(with: request, fromFile: file)
        task.taskDescription = errand.text
        task.priority = URLSessionTask.highPriority
        task.resume()
    }

    func drop(_ wrong: @escaping @Sendable (ArtErrand) -> Bool) async {
        for task in await session.allTasks {
            guard let errand = ArtErrand(task.taskDescription), wrong(errand) else { continue }
            _ = state.withLock { $0.unwanted.insert(errand) }
            task.cancel()
        }
    }

    /// Returns once everything the system had to say of what happened while the app was away has been said.
    func caughtUp() async {
        await withCheckedContinuation { waiting in state.withLock { $0.idle.append(waiting) } }
    }

    func stopWaiting() {
        let waiting = state.withLock { state in
            defer { state.idle = [] }
            return state.idle
        }
        waiting.forEach { $0.resume() }
    }

    // MARK: What the session tells

    private func tell(_ news: News) {
        guard let listener = state.withLock({ $0.listener }) else { return }
        Task { @MainActor in listener(news) }
    }

    private func moved(_ task: URLSessionTask, _ bytes: Int64) {
        guard let errand = ArtErrand(task.taskDescription) else { return }
        let now = Date()
        let due = state.withLock { state in
            guard now.timeIntervalSince(state.told[errand] ?? .distantPast) > 0.3 else { return false }
            state.told[errand] = now
            return true
        }
        if due { tell(.moved(errand, bytes)) }
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                    totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        moved(downloadTask, totalBytesWritten)
    }

    /// Background URLSessions auto-follow redirects in nsurlsessiond without invoking
    /// willPerformHTTPRedirection, so verify the final response origin before accepting data.
    static func acceptsResponse(originalURL: URL?, response: URLResponse?) -> Bool {
        guard let http = response as? HTTPURLResponse,
              (200..<300).contains(http.statusCode),
              let origin = originalURL else { return false }
        return RedirectGuard.staysHome(from: origin, to: http.url)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        // Defense-in-depth if invoked; acceptsResponse enforces origin for background completions.
        redirects.urlSession(session, task: task, willPerformHTTPRedirection: response, newRequest: request, completionHandler: completionHandler)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64, totalBytesSent: Int64,
                    totalBytesExpectedToSend: Int64) {
        moved(task, totalBytesSent)
    }

    // The file is the system's again when this returns, so it is moved here.
    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        guard case .fetch(let id)? = ArtErrand(downloadTask.taskDescription),
              Self.acceptsResponse(originalURL: downloadTask.originalRequest?.url, response: downloadTask.response) else { return }
        let place = folder.appending(path: id.api)
        try? FileManager.default.removeItem(at: place)
        try? FileManager.default.moveItem(at: location, to: place)
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: (any Error)?) {
        guard let errand = ArtErrand(task.taskDescription) else { return }
        let unwanted = state.withLock { state in
            state.told[errand] = nil
            return state.unwanted.remove(errand) != nil
        }
        if case .piece(let upload, let number) = errand { try? FileManager.default.removeItem(at: piece(upload, number)) }
        if let error {
            guard !unwanted else { return }
            // What has come of it, for the next try to go on from: the app was swiped away, say.
            if case .fetch(let id) = errand, let data = (error as NSError).userInfo[NSURLSessionDownloadTaskResumeData] as? Data {
                try? data.write(to: resume(id))
            }
            tell(.failed(errand))
            return
        }
        let status = (task.response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200..<300).contains(status) else { return tell(.refused(errand, status)) }
        guard Self.acceptsResponse(originalURL: task.originalRequest?.url, response: task.response) else {
            return tell(.failed(errand))
        }
        if case .fetch(let id) = errand, !FileManager.default.fileExists(atPath: folder.appending(path: id.api).path) {
            return tell(.failed(errand))
        }
        tell(.arrived(errand))
    }

    func urlSessionDidFinishEvents(forBackgroundURLSession session: URLSession) { stopWaiting() }
}
