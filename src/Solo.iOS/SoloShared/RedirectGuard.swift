import Foundation

/// Keeps authenticated requests on the instance, allowing a local HTTP to HTTPS upgrade.
nonisolated final class RedirectGuard: NSObject, URLSessionTaskDelegate {
    // The form with a completion handler: the compiler falls over on the async one in a class like this.
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse,
                    newRequest request: URLRequest, completionHandler: @escaping @Sendable (URLRequest?) -> Void) {
        let carriesSession = task.originalRequest?.value(forHTTPHeaderField: "Authorization") != nil
        completionHandler(!carriesSession || Self.staysHome(from: task.originalRequest?.url, to: request.url) ? request : nil)
    }

    static func sameOrigin(_ url: URL, as instance: URL) -> Bool {
        guard let scheme = instance.scheme?.lowercased(), scheme == "https" || scheme == "http",
              url.scheme?.lowercased() == scheme, port(of: url) == port(of: instance) else { return false }
        return sameHost(url, as: instance)
    }

    static func staysHome(from origin: URL?, to destination: URL?) -> Bool {
        guard let origin, let destination else { return false }
        if sameOrigin(destination, as: origin) { return true }
        // A reverse proxy can upgrade to its TLS port. Other ports can serve unrelated apps.
        return origin.scheme?.lowercased() == "http" && destination.scheme?.lowercased() == "https"
            && (port(of: destination) == 443 || port(of: destination) == port(of: origin))
            && sameHost(destination, as: origin)
    }

    private static func sameHost(_ url: URL, as instance: URL) -> Bool {
        guard let host = instance.host(), !host.isEmpty, url.user() == nil, url.password() == nil else { return false }
        return url.host()?.lowercased() == host.lowercased()
    }

    private static func port(of url: URL) -> Int {
        url.port ?? (url.scheme?.lowercased() == "https" ? 443 : 80)
    }
}
