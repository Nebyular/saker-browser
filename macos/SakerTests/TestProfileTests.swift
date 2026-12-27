import Testing
@testable import Saker

/// The tests run inside the app, so its profile must never be the user's.
@MainActor struct TestProfileTests {
    @Test func testsHaveAProfileOfTheirOwn() {
        #expect(ProfileStore.shared.directory.path.contains("/saker-tests-"))
        #expect(ActiveProfile.shared.websiteDataStore.isPersistent == false)
        #expect(ProfileStore.shared.history.isEmpty && ProfileStore.shared.bookmarks.isEmpty)
    }
}
