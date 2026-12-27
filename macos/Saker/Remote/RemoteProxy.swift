import CFNetwork
import Foundation

/// The proxy set in macOS, as far as Saker can use it for file servers: FTP and FTPS go through a SOCKS proxy. For any other
/// proxy, and for SFTP, the user is asked before Saker connects directly, which shows the server this Mac's own address.
enum RemoteProxy: Equatable {
    case none
    /// For libcurl. The proxy also looks up the server's name.
    case socks(String)
    case unusable

    static func find(for server: RemoteAddress, settings: CFDictionary? = CFNetworkCopySystemProxySettings()?.takeRetainedValue()) -> RemoteProxy {
        guard let settings else { return .none }
        func proxies(_ scheme: String) -> [[String: Any]] {
            var parts = URLComponents()
            parts.scheme = scheme
            parts.host = server.host.contains(":") ? "[\(server.host)]" : server.host
            guard let url = parts.url else { return [] }
            return CFNetworkCopyProxiesForURL(url as CFURL, settings).takeRetainedValue() as? [[String: Any]] ?? []
        }
        func type(_ proxy: [String: Any]?) -> String { proxy?[kCFProxyTypeKey as String] as? String ?? kCFProxyTypeNone as String }
        let first = proxies("ftp").first
        if type(first) == kCFProxyTypeSOCKS as String {
            guard server.scheme != .sftp, let host = first?[kCFProxyHostNameKey as String] as? String, let port = (first?[kCFProxyPortNumberKey as String] as? NSNumber)?.intValue,
                  RemoteAddress.isValidHost(host), (1...65_535).contains(port) else { return .unusable }
            return .socks("socks5h://\(host.contains(":") ? "[\(host)]" : host):\(port)")
        }
        // A proxy for websites only also means that connections are not meant to be direct.
        return [first, proxies("https").first].allSatisfy { type($0) == kCFProxyTypeNone as String } ? .none : .unusable
    }

    /// The proxy to use, or nil to connect directly.
    static func route(to server: RemoteAddress, allowsDirect: Bool) throws -> String? {
        switch find(for: server) {
        case .none: return nil
        case .socks(let proxy): return proxy
        case .unusable:
            guard allowsDirect else { throw RemoteError.proxyInTheWay }
            return nil
        }
    }
}
