import CryptoKit
import Foundation
import Security
import Testing
@testable import Saker

struct AutofillAndDownloadTests {
    @Test func vCardsReadAsContactsWritesThem() {
        let text = """
        BEGIN:VCARD\r
        VERSION:3.0\r
        N:Citizen;Jane;;;\r
        FN:Jane Citizen\r
        ORG:Example Pty Ltd;\r
        EMAIL;type=INTERNET;type=HOME;type=pref:jane@example.com\r
        TEL;type=CELL:+61 400 000 000\r
        item1.ADR;type=HOME;type=pref:;;1 Example Street\\nLevel 2;Sydney;NSW;2000;Australia\r
        END:VCARD\r
        BEGIN:VCARD\r
        VERSION:4.0\r
        FN:Only A Name\r
        EMAIL:only@exam\r
         ple.com\r
        END:VCARD
        """
        let cards = AddressBook.parseVCard(text)
        #expect(cards.count == 2)
        #expect(cards[0].givenName == "Jane" && cards[0].familyName == "Citizen" && cards[0].organisation == "Example Pty Ltd")
        #expect(cards[0].email == "jane@example.com" && cards[0].phone == "+61 400 000 000")
        #expect(cards[0].addressLine1 == "1 Example Street" && cards[0].addressLine2 == "Level 2")
        #expect(cards[0].city == "Sydney" && cards[0].region == "NSW" && cards[0].postcode == "2000" && cards[0].country == "Australia")
        #expect(cards[1].givenName == "Only A Name" && cards[1].email == "only@example.com")
    }

    @Test @MainActor func addressesAreStoredEncrypted() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("saker-addresses-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let account = "saker-test-\(UUID().uuidString)"
        defer {
            try? FileManager.default.removeItem(at: folder)
            SecItemDelete([kSecClass: kSecClassGenericPassword, kSecAttrService: (Bundle.main.bundleIdentifier ?? "") + ".addresses",
                           kSecAttrAccount: account] as CFDictionary)
        }
        let book = AddressBook(directory: folder, keychainAccount: account)
        var card = AddressCard()
        card.givenName = "Jane"
        card.email = "jane-secret@example.com"
        book.save(card)
        let stored = try Data(contentsOf: folder.appendingPathComponent("addresses.sealed"))
        #expect(stored.range(of: Data("jane-secret".utf8)) == nil)
        let reopened = AddressBook(directory: folder, keychainAccount: account)
        // Nothing is read, and the keychain isn't touched, until the addresses are opened.
        #expect(!reopened.isOpen && reopened.cards.isEmpty && reopened.hasSavedFile)
        reopened.open()
        #expect(reopened.cards == [card])
        #expect(reopened.problem == nil)
        // Without its key the file is reported, not replaced.
        let other = AddressBook(directory: folder, keychainAccount: account + "-other")
        other.open()
        #expect(other.cards.isEmpty && other.problem != nil)
        #expect(try Data(contentsOf: folder.appendingPathComponent("addresses.sealed")) == stored)
        // Nor when the disk refuses to read it: that isn't the same as having none.
        let file = folder.appendingPathComponent("addresses.sealed").path
        chmod(file, 0)
        let unread = AddressBook(directory: folder, keychainAccount: account)
        unread.save(card)
        chmod(file, 0o600)
        #expect(unread.problem != nil)
        #expect(try Data(contentsOf: URL(fileURLWithPath: file)) == stored)
    }

    @Test func downloadsStayQuarantinedAndRecordWhereTheyCameFrom() throws {
        let file = FileManager.default.temporaryDirectory.appendingPathComponent("saker-quarantine-\(UUID().uuidString).txt")
        try Data("x".utf8).write(to: file)
        defer { try? FileManager.default.removeItem(at: file) }
        DownloadManager.recordSource(file, source: URL(string: "https://example.com/file.txt"), page: URL(string: "https://example.com/"))
        // macOS's own quarantine from the App Sandbox is untouched.
        let properties = try #require(try file.resourceValues(forKeys: [.quarantinePropertiesKey]).quarantineProperties)
        #expect(properties[kLSQuarantineTypeKey as String] as? String == "LSQuarantineTypeSandboxed")
        #expect(properties[kLSQuarantineAgentNameKey as String] as? String == "Saker")
        // Finder's "Where from".
        let size = getxattr(file.path, "com.apple.metadata:kMDItemWhereFroms", nil, 0, 0, 0)
        #expect(size > 0)
        var data = Data(count: max(size, 0))
        _ = data.withUnsafeMutableBytes { getxattr(file.path, "com.apple.metadata:kMDItemWhereFroms", $0.baseAddress, size, 0, 0) }
        let sources = try PropertyListSerialization.propertyList(from: data, format: nil) as? [String]
        #expect(sources == ["https://example.com/file.txt", "https://example.com/"])
    }
}
