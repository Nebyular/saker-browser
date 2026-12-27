import Foundation
import WebKit

/// The names and passwords given to websites' own sign-in prompts (HTTP sign-in), in memory only and apart for each data
/// store. WebKit has no way to forget one it keeps, so Saker keeps them and clearing cookies and website data empties this.
@MainActor
enum HTTPSignIns {
    private struct Space: Hashable {
        let host: String, port: Int, scheme: String?, method: String, realm: String?, isProxy: Bool

        init(_ space: URLProtectionSpace) {
            host = space.host.lowercased()
            port = space.port
            scheme = space.protocol?.lowercased()
            method = space.authenticationMethod
            realm = space.realm
            isProxy = space.isProxy()
        }
    }

    private final class Entries { var credentials: [Space: URLCredential] = [:] }

    /// By the store itself, not its address, which another store can get later. A private window's go with its store.
    private static let stores = NSMapTable<WKWebsiteDataStore, Entries>(keyOptions: [.weakMemory, .objectPointerPersonality], valueOptions: .strongMemory)

    static func remember(_ credential: URLCredential, for space: URLProtectionSpace, in store: WKWebsiteDataStore) {
        let entries = stores.object(forKey: store) ?? Entries()
        entries.credentials[Space(space)] = credential
        stores.setObject(entries, forKey: store)
    }

    static func credential(for space: URLProtectionSpace, in store: WKWebsiteDataStore) -> URLCredential? {
        stores.object(forKey: store)?.credentials[Space(space)]
    }

    static func clear(in store: WKWebsiteDataStore) { stores.removeObject(forKey: store) }
}
