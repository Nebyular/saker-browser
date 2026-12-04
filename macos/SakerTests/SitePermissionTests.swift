import Foundation
import Testing
@testable import Saker

@MainActor
struct SitePermissionTests {
    @Test func originKeysDropDefaultPorts() {
        #expect(SitePermission.origin(scheme: "https", host: "meet.test", port: 443) == "https://meet.test")
        #expect(SitePermission.origin(scheme: "https", host: "meet.test", port: 0) == "https://meet.test")
        #expect(SitePermission.origin(scheme: "http", host: "127.0.0.1", port: 8765) == "http://127.0.0.1:8765")
    }

    @Test func rememberedAnswersPersistAndCanBeForgotten() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        let store = ProfileStore(directory: directory)
        #expect(store.permission(.camera, for: "https://a.test") == nil)
        store.remember(.camera, for: "https://a.test", allowed: true)
        store.remember(.camera, for: "https://a.test", allowed: false)  // replaces, not duplicates
        store.remember(.microphone, for: "https://a.test", allowed: true)
        store.flush()

        let reopened = ProfileStore(directory: directory)
        #expect(reopened.permissions.count == 2)
        #expect(reopened.permission(.camera, for: "https://a.test") == false)
        #expect(reopened.permission(.microphone, for: "https://a.test") == true)
        reopened.forget(reopened.permissions.first { $0.kind == .camera }!)
        #expect(reopened.permission(.camera, for: "https://a.test") == nil)
    }
}
