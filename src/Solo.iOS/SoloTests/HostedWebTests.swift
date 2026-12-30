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

    @Test func hostedPathsResolveOnlyInsideTheInstanceOrigin() throws {
        let instance = try #require(URL(string: "https://solo.example.com/"))
        #expect(HostedWeb.resolve(path: "/projects/GAME/roadmap", relativeTo: instance)?.absoluteString ==
            "https://solo.example.com/projects/GAME/roadmap")
        #expect(HostedWeb.resolve(path: "ext/page", relativeTo: instance)?.absoluteString ==
            "https://solo.example.com/ext/page")

        for external in [
            "https://evil.example/page",
            "http://solo.example.com/page",
            "//evil.example/page",
            "/\\evil.example/page",
            "\\evil.example/page",
            "javascript:alert(1)",
            "https://user@solo.example.com/page",
        ] {
            #expect(HostedWeb.resolve(path: external, relativeTo: instance) == nil, "Accepted \(external)")
        }
    }
}
