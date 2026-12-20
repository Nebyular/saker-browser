import CryptoKit
import Foundation
import Observation
import Security
import WebKit

/// A saved address: contact details Saker fills into a page's form when the user asks (Edit › Fill Address).
struct AddressCard: Codable, Equatable, Identifiable, Sendable {
    var id = UUID()
    var givenName = ""
    var familyName = ""
    var organisation = ""
    var email = ""
    var phone = ""
    var addressLine1 = ""
    var addressLine2 = ""
    var city = ""
    var region = ""
    var postcode = ""
    var country = ""

    var fullName: String { [givenName, familyName].filter { !$0.isEmpty }.joined(separator: " ") }

    /// A short label for menus and lists.
    var label: String {
        let parts = [fullName, organisation, addressLine1, email].filter { !$0.isEmpty }
        return parts.prefix(2).joined(separator: ", ").isEmpty ? "Empty address" : parts.prefix(2).joined(separator: ", ")
    }

    var isEmpty: Bool {
        [givenName, familyName, organisation, email, phone, addressLine1, addressLine2, city, region, postcode, country]
            .allSatisfy { $0.trimmingCharacters(in: .whitespaces).isEmpty }
    }

    /// The values the fill script uses, by field kind.
    var fillValues: [String: String] {
        ["name": fullName, "given": givenName, "family": familyName, "org": organisation, "email": email, "tel": phone,
         "street": [addressLine1, addressLine2].filter { !$0.isEmpty }.joined(separator: "\n"),
         "line1": addressLine1, "line2": addressLine2, "city": city, "region": region, "postcode": postcode, "country": country]
    }
}

/// Saved addresses, kept encrypted (AES-GCM) in the profile with a key in the user's login keychain, as Windows keeps
/// contacts encrypted. Nothing is filled automatically; the user picks an address for the page in front.
@MainActor @Observable
final class AddressBook {
    static let shared = AddressBook(directory: ProfileStore.shared.directory)

    private(set) var cards: [AddressCard] = []
    private(set) var problem: String?
    @ObservationIgnored private let file: URL
    @ObservationIgnored private let account: String

    /// The keychain is read only when the user turns to saved addresses (Fill Address, Settings › Autofill), or when
    /// Saker Sync runs for a profile that has sync turned on (which can be at launch, when the profile has saved
    /// addresses), so Saker doesn't touch the key, or ask macOS for it, until it is needed. Never with sync off, or in
    /// tests.
    private(set) var isOpen = false

    /// Whether this profile has saved addresses, known without opening them.
    var hasSavedFile: Bool { FileManager.default.fileExists(atPath: file.path) }

    /// Told when the user changes saved addresses (not when Saker Sync does), so sync can send them.
    @ObservationIgnored var syncObserver: (@MainActor () -> Void)?

    /// The cards for Saker Sync, opening the book first; nil while it can't be read, so sync leaves addresses alone.
    /// Only called when sync runs for a profile that has it turned on.
    func cardsForSync() -> [AddressCard]? {
        open()
        return problem == nil ? cards : nil
    }

    /// Applies addresses from Saker Sync and saves them, encrypted as always.
    func applySynced(_ cards: [AddressCard]) {
        open()
        guard problem == nil, cards != self.cards else { return }
        self.cards = cards
        save()
    }

    init(directory: URL, keychainAccount: String? = nil) {
        file = directory.appendingPathComponent("addresses.sealed")
        account = keychainAccount ?? directory.lastPathComponent
    }

    /// Reads the saved addresses (and the key from the keychain) once.
    func open() {
        guard !isOpen else { return }
        load()
        isOpen = true
    }

    // MARK: Storage

    /// "io.github.nebyular.saker.addresses" for Saker itself; a build with another bundle ID (a test copy) gets its own item.
    private static let service = (Bundle.main.bundleIdentifier ?? "io.github.nebyular.saker") + ".addresses"

    /// The profile's key, made on first use; stays on this Mac (ThisDeviceOnly) and opens after the first unlock.
    private func key(create: Bool) throws -> SymmetricKey? {
        var query: [CFString: Any] = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service,
                                      kSecAttrAccount: account, kSecReturnData: true, kSecMatchLimit: kSecMatchLimitOne]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        if status == errSecSuccess, let data = item as? Data, data.count == 32 { return SymmetricKey(data: data) }
        guard status == errSecItemNotFound, create else {
            if status == errSecItemNotFound { return nil }
            throw AddressError(message: "The keychain did not give Saker the address key (\(status)).")
        }
        let key = SymmetricKey(size: .bits256)
        query = [kSecClass: kSecClassGenericPassword, kSecAttrService: Self.service, kSecAttrAccount: account,
                 kSecAttrAccessible: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
                 kSecAttrLabel: "Saker saved addresses",
                 kSecValueData: key.withUnsafeBytes { Data($0) }]
        let added = SecItemAdd(query as CFDictionary, nil)
        guard added == errSecSuccess else { throw AddressError(message: "The keychain did not store the address key (\(added)).") }
        return key
    }

    struct AddressError: LocalizedError { let message: String; var errorDescription: String? { message } }

    private func load() {
        guard let sealed = try? Data(contentsOf: file) else { cards = []; return }
        do {
            guard let key = try key(create: false) else { throw AddressError(message: "The address key is missing from the keychain.") }
            let data = try AES.GCM.open(try AES.GCM.SealedBox(combined: sealed), using: key)
            cards = try JSONDecoder().decode([AddressCard].self, from: data)
            problem = nil
        } catch {
            // Kept as it is on disk: never overwritten while it cannot be read.
            problem = "Saved addresses could not be opened: \(error.localizedDescription)"
            cards = []
        }
    }

    private func save() {
        guard problem == nil else { return }
        do {
            guard let key = try key(create: true) else { return }
            let sealed = try AES.GCM.seal(try JSONEncoder().encode(cards), using: key)
            guard let combined = sealed.combined else { return }
            try combined.write(to: file, options: .atomic)
        } catch {
            problem = "Saved addresses could not be saved: \(error.localizedDescription)"
        }
    }

    func save(_ card: AddressCard) {
        guard !card.isEmpty else { return }
        open()
        if let index = cards.firstIndex(where: { $0.id == card.id }) { cards[index] = card } else { cards.append(card) }
        save()
        syncObserver?()
    }

    func remove(_ ids: Set<UUID>) {
        open()
        cards.removeAll { ids.contains($0.id) }
        save()
        syncObserver?()
    }

    /// Adds the cards from a vCard file, skipping ones already saved. Returns how many were added.
    @discardableResult
    func importVCard(_ text: String) -> Int {
        open()
        let new = Self.parseVCard(text).filter { card in !cards.contains { $0.fillValues == card.fillValues } }
        guard !new.isEmpty else { return 0 }
        cards += new
        save()
        syncObserver?()
        return new.count
    }

    // MARK: vCard

    /// The address book fields of each card in a vCard (3.0 or 4.0) file: N/FN, ORG, the first EMAIL, TEL and ADR.
    nonisolated static func parseVCard(_ text: String) -> [AddressCard] {
        // Unfold continuation lines (a line starting with a space or tab continues the previous one).
        var lines: [String] = []
        for raw in text.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n", omittingEmptySubsequences: false) {
            if let first = raw.first, first == " " || first == "\t", !lines.isEmpty { lines[lines.count - 1] += raw.dropFirst() }
            else { lines.append(String(raw)) }
        }
        func unescape(_ value: Substring) -> String {
            var out = "", escaped = false
            for character in value {
                if escaped { out.append(character == "n" || character == "N" ? "\n" : character); escaped = false }
                else if character == "\\" { escaped = true } else { out.append(character) }
            }
            return out.trimmingCharacters(in: .whitespaces)
        }
        func components(_ value: Substring) -> [String] {
            var parts: [String] = [], current = "", escaped = false
            for character in value {
                if escaped { current.append("\\"); current.append(character); escaped = false }
                else if character == "\\" { escaped = true }
                else if character == ";" { parts.append(unescape(Substring(current))); current = "" }
                else { current.append(character) }
            }
            parts.append(unescape(Substring(current)))
            return parts
        }
        var cards: [AddressCard] = []
        var card: AddressCard?
        var formatted = ""
        for line in lines {
            guard let colon = line.firstIndex(of: ":") else { continue }
            let name = line[..<colon].split(separator: ";").first.map { $0.split(separator: ".").last.map(String.init) ?? "" }?.uppercased() ?? ""
            let value = line[line.index(after: colon)...]
            switch name {
            case "BEGIN" where value.uppercased() == "VCARD": card = AddressCard(); formatted = ""
            case "END" where value.uppercased() == "VCARD":
                if var finished = card {
                    if finished.givenName.isEmpty && finished.familyName.isEmpty { finished.givenName = formatted }
                    if !finished.isEmpty { cards.append(finished) }
                }
                card = nil
            case "FN": formatted = unescape(value)
            case "N":
                let parts = components(value)
                card?.familyName = parts.first ?? ""
                card?.givenName = parts.count > 1 ? parts[1] : ""
            case "ORG": card?.organisation = components(value).first ?? ""
            case "EMAIL" where card?.email.isEmpty == true: card?.email = unescape(value)
            case "TEL" where card?.phone.isEmpty == true: card?.phone = unescape(value).replacingOccurrences(of: "tel:", with: "")
            case "ADR" where card?.addressLine1.isEmpty == true:
                // post office box; extended address; street; locality; region; postal code; country
                let parts = components(value) + Array(repeating: "", count: 7)
                let street = parts[2].split(separator: "\n", maxSplits: 1).map(String.init)
                card?.addressLine1 = street.first ?? ""
                card?.addressLine2 = street.count > 1 ? street[1] : parts[1]
                card?.city = parts[3]
                card?.region = parts[4]
                card?.postcode = parts[5]
                card?.country = parts[6]
            default: break
            }
            if cards.count >= 1000 { break }
        }
        return cards
    }

    // MARK: Filling

    /// Fills the visible, editable fields of the focused field's form from `card`, in Saker's own script world so the
    /// page cannot see the script. Hidden, transparent, tiny, clipped, covered and off-page fields are left alone, so an
    /// invisible form cannot collect the whole card. Returns how many fields were filled, or -1 with no field focused.
    static let fillScript = """
    const kinds = { "name": "name", "given-name": "given", "family-name": "family", "organization": "org", "email": "email",
      "tel": "tel", "tel-national": "tel", "street-address": "street", "address-line1": "line1", "address-line2": "line2",
      "address-level2": "city", "address-level1": "region", "postal-code": "postcode", "country": "country", "country-name": "country" };
    const rules = [["email", /e-?mail/], ["tel", /phone|tel\\b|mobile/], ["given", /first.?name|given/], ["family", /last.?name|surname|family/],
      ["org", /company|organi[sz]ation/], ["postcode", /zip|post.?code|postal/], ["city", /city|town|suburb|locality/],
      ["region", /state|province|region|county/], ["country", /country/], ["line2", /address.?(line)?.?2|apartment|suite|unit/],
      ["line1", /address.?(line)?.?1|street|address/], ["name", /full.?name|\\bname\\b/]];
    const kind = field => {
      const tokens = (field.getAttribute("autocomplete") || "").toLowerCase().split(/\\s+/).filter(Boolean);
      const token = tokens.reverse().find(t => t in kinds);
      if (token) return kinds[token];
      const hint = [field.name, field.id, field.placeholder, field.getAttribute("aria-label"), field.labels?.[0]?.textContent]
        .filter(Boolean).join(" ").toLowerCase();
      for (const [name, pattern] of rules) if (pattern.test(hint)) return name;
      return null;
    };
    const tags = ["INPUT", "SELECT", "TEXTAREA"];
    const skipped = ["hidden", "password", "submit", "button", "reset", "image", "checkbox", "radio", "file"];
    const fillable = field => tags.includes(field?.tagName) && !field.disabled && !field.readOnly && !skipped.includes(field.type);
    // A field the user can see: a real size, not hidden, transparent, clipped, covered or off the page.
    const visible = field => {
      const rect = field.getBoundingClientRect();
      if (rect.width < 4 || rect.height < 4) return false;
      if (field.checkVisibility && !field.checkVisibility({ opacityProperty: true, visibilityProperty: true, contentVisibilityAuto: true })) return false;
      // Across the page as wide as the window (no form scrolls sideways), and within the page's height.
      const pageHeight = Math.max(document.documentElement.scrollHeight, innerHeight);
      if (rect.right <= 0 || rect.left >= innerWidth || rect.bottom + scrollY <= 0 || rect.top + scrollY >= pageHeight) return false;
      let opacity = 1;
      for (let node = field; node; node = node.parentElement) {
        if (node.inert || node.getAttribute("aria-hidden") === "true") return false;
        const style = getComputedStyle(node);
        if (style.visibility !== "visible" && node === field) return false;
        opacity *= parseFloat(style.opacity);
        if (opacity < 0.1) return false;
        if ((style.clip && style.clip !== "auto") || (node === field && style.clipPath !== "none")) return false;
        if (node !== field && (style.overflowX !== "visible" || style.overflowY !== "visible")) {
          const box = node.getBoundingClientRect();
          if (Math.min(rect.right, box.right) - Math.max(rect.left, box.left) < 4 ||
              Math.min(rect.bottom, box.bottom) - Math.max(rect.top, box.top) < 4) return false;
        }
      }
      // Where the field is in the window, something there must be the field (or its label), not a cover over it.
      let inView = false, seen = false;
      for (const share of [0.5, 0.2, 0.8]) {
        const x = rect.left + rect.width * share, y = rect.top + rect.height / 2;
        if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) continue;
        inView = true;
        const hit = document.elementFromPoint(x, y);
        if (hit && (hit === field || field.contains(hit) || [...(field.labels ?? [])].some(label => label.contains(hit)))) seen = true;
      }
      return !inView || seen;
    };
    // Only the focused field's form; without a form, the nearest element around it holding other fields (never the
    // whole page, so only the focused field when there is none).
    const active = document.activeElement;
    if (!fillable(active)) return -1;
    let scope = [active];
    if (active.form) {
      scope = [...active.form.elements];
    } else {
      let container = active.parentElement;
      while (container && container !== document.body && container !== document.documentElement &&
             container.querySelectorAll("input, select, textarea").length < 2) container = container.parentElement;
      if (container && container !== document.body && container !== document.documentElement) {
        scope = [...container.querySelectorAll("input, select, textarea")].filter(field => !field.form);
      }
    }
    let filled = 0;
    for (const field of scope) {
      if (!fillable(field) || !visible(field)) continue;
      const name = kind(field);
      let value = name ? values[name] : "";
      if (!value) continue;
      if (field.tagName !== "TEXTAREA" && name === "street") value = value.replace(/\\n/g, ", ");
      if (field.tagName === "SELECT") {
        const lower = value.toLowerCase();
        const option = [...field.options].find(o => o.value.toLowerCase() === lower || o.text.trim().toLowerCase() === lower);
        if (!option) continue;
        field.value = option.value;
      } else {
        const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value")?.set;
        if (setter) setter.call(field, value); else field.value = value;
      }
      field.dispatchEvent(new Event("input", { bubbles: true }));
      field.dispatchEvent(new Event("change", { bubbles: true }));
      filled++;
    }
    return filled;
    """

    static let fillWorld = WKContentWorld.world(name: "SakerAutofill")
}

extension BrowserTab {
    /// Edit › Fill Address: fills this page's form from a saved address, when the user chooses one.
    func fillAddress(_ card: AddressCard) {
        guard let url = webView.url, ["http", "https"].contains(url.scheme?.lowercased() ?? "") else { return }
        Task { @MainActor in
            let result = try? await webView.callAsyncJavaScript(AddressBook.fillScript, arguments: ["values": card.fillValues],
                                                                in: nil, contentWorld: AddressBook.fillWorld)
            let count = (result as? NSNumber)?.intValue ?? 0
            statusMessage = switch count {
            case ..<0: "Click a field in the address form, then choose Fill Address."
            case 0: "No visible address fields found in this form."
            default: "Filled \(count) field\(count == 1 ? "" : "s") from “\(card.label)”."
            }
        }
    }
}
