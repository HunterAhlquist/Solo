import Foundation
import Testing
@testable import Solo

/// The origin a hosted page's script is handed has to be `location.origin` to the letter, or
/// the page is never given its session.
@Suite struct HostedOriginTests {
    private func origin(_ address: String) throws -> String {
        HostedWeb.address(of: try #require(URL(string: address)))
    }

    @Test func caseIsTheBrowsers() throws {
        #expect(try origin("https://Solo.Example.com") == "https://solo.example.com")
        #expect(try origin("HTTPS://solo.example.com/app") == "https://solo.example.com")
    }

    @Test func aSchemesOwnPortIsLeftOut() throws {
        #expect(try origin("https://solo.example:443") == "https://solo.example")
        #expect(try origin("http://solo.example:80/") == "http://solo.example")
        // Each scheme's own, not the other's.
        #expect(try origin("http://solo.example:443") == "http://solo.example:443")
    }

    @Test func anyOtherPortIsKept() throws {
        #expect(try origin("https://solo.example:8443/x") == "https://solo.example:8443")
        #expect(try origin("http://localhost:5156") == "http://localhost:5156")
    }

    @Test func anIPv6HostIsBracketed() throws {
        #expect(try origin("http://[::1]:5156") == "http://[::1]:5156")
        #expect(try origin("https://[FE80::1]:443") == "https://[fe80::1]")
    }

    @Test func sameOriginRequiresHttpOrHttpsAndNormalizedOrigin() throws {
        let instance = try #require(URL(string: "https://solo.example.com"))
        #expect(HostedWeb.isSameOrigin(try #require(URL(string: "HTTPS://Solo.Example.com:443/projects/demo")), as: instance))
        #expect(!HostedWeb.isSameOrigin(try #require(URL(string: "http://solo.example.com/projects/demo")), as: instance))
        #expect(!HostedWeb.isSameOrigin(try #require(URL(string: "javascript://solo.example.com/projects/demo")), as: instance))
        #expect(!HostedWeb.isSameOrigin(try #require(URL(string: "https://evil.example/projects/demo")), as: instance))
    }

    @Test func externalSchemesAreCaseInsensitiveAndBounded() throws {
        #expect(HostedWeb.isAllowedExternalScheme(try #require(URL(string: "HTTPS://example.com"))))
        #expect(HostedWeb.isAllowedExternalScheme(try #require(URL(string: "Mailto:user@example.com"))))
        #expect(!HostedWeb.isAllowedExternalScheme(try #require(URL(string: "javascript:alert(1)"))))
        #expect(!HostedWeb.isAllowedExternalScheme(try #require(URL(string: "file:///etc/passwd"))))
    }

    @Test @MainActor func hostedPageRefusesOffOriginPaths() throws {
        let instance = try #require(URL(string: "https://solo.example.com"))
        let user = User(id: UUID(), email: "a@example.com", displayName: "A", avatarUrl: nil, isSuperAdmin: false)
        let setup = HostedWeb.Setup(instance: instance, user: user, routes: [])
        let page = HostedPage()

        for path in ["https://evil.example/phish", "//evil.example/phish", "javascript:alert(1)"] {
            page.open(path: path, setup: setup, token: "solo_hosted_test", siteName: "Solo")
            #expect(page.webView == nil)
            #expect(page.problem != nil)
        }
    }

    @Test func soloLinksRouteRequiresMatchingOriginAndScheme() throws {
        let instance = try #require(URL(string: "https://solo.example.com"))
        #expect(SoloLinks.route(for: try #require(URL(string: "HTTPS://Solo.Example.com:443/projects/demo")), instance: instance) == .project(alias: "DEMO"))
        #expect(SoloLinks.route(for: try #require(URL(string: "http://solo.example.com/projects/demo")), instance: instance) == nil)
        #expect(SoloLinks.route(for: try #require(URL(string: "custom://solo.example.com/projects/demo")), instance: instance) == nil)
    }
}
