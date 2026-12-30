import AppKit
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

    /// For a removed profile.
    static func deleteKey(account: String) {
        SecItemDelete([kSecClass: kSecClassGenericPassword, kSecAttrService: service, kSecAttrAccount: account] as [CFString: Any] as CFDictionary)
    }

    struct AddressError: LocalizedError { let message: String; var errorDescription: String? { message } }

    private func load() {
        do {
            let sealed: Data
            do { sealed = try Data(contentsOf: file) } catch CocoaError.fileReadNoSuchFile { cards = []; return }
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

    /// Two steps, in Saker's own script world so the page cannot see the scripts: `planScript` chooses the visible,
    /// editable fields of the focused field's form and says which details they ask for; `fillScript` fills exactly
    /// those, with the details the user agreed to. No check finds every way a page can hide a field, so the user always
    /// sees the list of details first.
    ///
    /// Hidden, transparent, tiny, clipped, covered and off-page fields are left alone. Every field is chosen, and checked
    /// again before filling, before the page hears of any change, so a page cannot reveal hidden fields along the way.
    /// Properties are read through their prototypes: a form control named "elements" or "parentNode" replaces the form's own.
    private static let fieldScript = """
    const getter = (type, name) => { const get = Object.getOwnPropertyDescriptor(type.prototype, name).get; return node => get.call(node); };
    const parentOf = getter(Node, "parentNode"), slotOf = getter(Element, "assignedSlot"), hostOf = getter(ShadowRoot, "host");
    const elementsOf = getter(HTMLFormElement, "elements"), bodyOf = getter(Document, "body"), rootOf = getter(Document, "documentElement");
    const inertOf = getter(HTMLElement, "inert"), activeOf = getter(Document, "activeElement");
    const attribute = (node, name) => Element.prototype.getAttribute.call(node, name);
    const boxOf = node => Element.prototype.getBoundingClientRect.call(node);
    const fieldsIn = node => [...Element.prototype.querySelectorAll.call(node, "input, select, textarea")];
    const at = (x, y) => Document.prototype.elementFromPoint.call(document, x, y);
    // The tree as drawn: through the slot a field is shown in, and from a shadow tree to its host.
    const above = node => (node instanceof Element && slotOf(node)) || parentOf(node) || (node instanceof ShadowRoot ? hostOf(node) : null);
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
    const fillable = field => tags.includes(field?.tagName) && field.isConnected && !field.disabled && !field.readOnly && !skipped.includes(field.type);
    // Something at the field must be the field (or its label), not a cover over it.
    const uncovered = field => {
      const rect = boxOf(field);
      return [0.5, 0.2, 0.8].some(share => {
        const x = rect.left + rect.width * share, y = rect.top + rect.height / 2;
        if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) return false;
        const hit = at(x, y);
        return hit && (hit === field || field.contains(hit) || [...(field.labels ?? [])].some(label => label.contains(hit)));
      });
    };
    // A field the user can see: a real size, not hidden, transparent, clipped, covered or off the page.
    const visible = field => {
      const rect = boxOf(field);
      if (rect.width < 4 || rect.height < 4) return false;
      if (field.checkVisibility && !field.checkVisibility({ opacityProperty: true, visibilityProperty: true, contentVisibilityAuto: true })) return false;
      // Across the page as wide as the window (no form scrolls sideways), and within the page's height.
      const pageHeight = Math.max(rootOf(document).scrollHeight, innerHeight);
      if (rect.right <= 0 || rect.left >= innerWidth || rect.bottom + scrollY <= 0 || rect.top + scrollY >= pageHeight) return false;
      let opacity = 1;
      const parents = [];
      for (let node = field; node; node = above(node)) {
        if (!(node instanceof Element)) continue;
        if (node !== field) parents.push(node);
        if ((node instanceof HTMLElement && inertOf(node)) || attribute(node, "aria-hidden") === "true") return false;
        const style = getComputedStyle(node);
        if (style.visibility !== "visible" && node === field) return false;
        opacity *= parseFloat(style.opacity);
        if (opacity < 0.1) return false;
        // Shadows are common on forms; other filters, masks and blending can make a field vanish.
        if (style.filter && !/^(none|(drop-shadow\\((rgba?\\([^)]*\\)|[^()])*\\)\\s*)+)$/.test(style.filter)) return false;
        if ((style.maskImage || style.webkitMaskImage || "none") !== "none") return false;
        if ((style.mixBlendMode || "normal") !== "normal") return false;
        if ((style.clip && style.clip !== "auto") || (node === field && style.clipPath !== "none")) return false;
        if (node !== field && (style.overflowX !== "visible" || style.overflowY !== "visible")) {
          const box = boxOf(node);
          if (Math.min(rect.right, box.right) - Math.max(rect.left, box.left) < 4) return false;
        }
      }
      const middle = rect.top + rect.height / 2;
      if (middle >= 0 && middle < innerHeight && uncovered(field)) return true;
      // Below or above what the window (or a scrolling part of the page) shows: bring it there to look, then put
      // everything back. Nothing is drawn in between.
      const places = parents.map(node => [node, node.scrollLeft, node.scrollTop]);
      const [left, top] = [scrollX, scrollY];
      Element.prototype.scrollIntoView.call(field, { block: "center", inline: "nearest", behavior: "instant" });
      const seen = uncovered(field);
      for (const [node, x, y] of places) {
        if (node.scrollLeft !== x || node.scrollTop !== y) Element.prototype.scrollTo.call(node, { left: x, top: y, behavior: "instant" });
      }
      window.scrollTo({ left, top, behavior: "instant" });
      return seen;
    };
    const chosenOption = (field, value) => {
      const lower = value.toLowerCase();
      return [...field.options].find(o => o.value.toLowerCase() === lower || o.text.trim().toLowerCase() === lower);
    };
    """

    /// Returns the kinds of detail (`fillValues` keys) the form asks for and the card has, or nil with no field focused.
    static let planScript = fieldScript + """
    globalThis.sakerFillPlan = null;
    // Only the focused field's form; without a form, the nearest element around it holding other fields (never the
    // whole page, so only the focused field when there is none).
    const active = activeOf(document);
    if (!fillable(active)) return null;
    let scope = [active];
    if (active.form) {
      scope = [...elementsOf(active.form)];
    } else {
      const top = [bodyOf(document), rootOf(document), document];
      let container = parentOf(active);
      while (container instanceof Element && !top.includes(container) && fieldsIn(container).length < 2) container = parentOf(container);
      if (container instanceof Element && !top.includes(container)) scope = fieldsIn(container).filter(field => !field.form);
    }
    const plan = scope.filter(field => fillable(field)).map(field => ({ field, name: kind(field) }))
      .filter(({ field, name }) => name && values[name] && (field.tagName !== "SELECT" || chosenOption(field, values[name])) && visible(field));
    globalThis.sakerFillPlan = plan;
    return [...new Set(plan.map(({ name }) => name))];
    """

    /// Fills the planned fields and returns how many, or -1 when the plan is gone (the page was replaced).
    static let fillScript = fieldScript + """
    const plan = globalThis.sakerFillPlan;
    globalThis.sakerFillPlan = null;
    if (!plan) return -1;
    const ready = plan.filter(({ field, name }) => values[name] && fillable(field) && visible(field));
    const filled = [];
    for (const { field, name } of ready) {
      let value = values[name];
      if (field.tagName !== "TEXTAREA" && name === "street") value = value.replace(/\\n/g, ", ");
      if (field.tagName === "SELECT") {
        const option = chosenOption(field, value);
        if (!option) continue;
        field.value = option.value;
      } else {
        const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), "value")?.set;
        if (setter) setter.call(field, value); else field.value = value;
      }
      filled.push(field);
    }
    // The page hears of the changes only now.
    for (const field of filled) {
      field.dispatchEvent(new Event("input", { bubbles: true }));
      field.dispatchEvent(new Event("change", { bubbles: true }));
    }
    return filled.length;
    """

    /// What the user is asked before filling: each detail's name and value, in the card's order.
    static func details(_ kinds: [String], of card: AddressCard) -> [(name: String, value: String)] {
        let names = [("name", "Name"), ("given", "First name"), ("family", "Last name"), ("org", "Organisation"), ("email", "Email"),
                     ("tel", "Phone"), ("street", "Street"), ("line1", "Address line 1"), ("line2", "Address line 2"), ("city", "City"),
                     ("region", "State or region"), ("postcode", "Postcode"), ("country", "Country")]
        let values = card.fillValues
        return names.compactMap { kind, name in
            guard kinds.contains(kind), let value = values[kind], !value.isEmpty else { return nil }
            return (name, value.replacingOccurrences(of: "\n", with: ", "))
        }
    }

    static let fillWorld = WKContentWorld.world(name: "SakerAutofill")
}

extension BrowserTab {
    /// Edit › Fill Address: fills this page's form from a saved address, when the user chooses one.
    func fillAddress(_ card: AddressCard) {
        // The page on screen, not one it has only started to open.
        guard let url, ["http", "https"].contains(url.scheme?.lowercased() ?? "") else { return }
        Task { @MainActor in
            let plan = try? await webView.callAsyncJavaScript(AddressBook.planScript, arguments: ["values": card.fillValues],
                                                              in: nil, contentWorld: AddressBook.fillWorld)
            guard let kinds = plan as? [String] else {
                statusMessage = "Click a field in the address form, then choose Fill Address."
                return
            }
            guard !kinds.isEmpty else {
                statusMessage = "No visible address fields found in this form."
                return
            }
            let details = AddressBook.details(kinds, of: card)
            guard await confirmFilling(details, site: url.host() ?? "this page") else { return }
            // Only the details shown, whatever the page did meanwhile.
            let values = card.fillValues.filter { kinds.contains($0.key) }
            let result = try? await webView.callAsyncJavaScript(AddressBook.fillScript, arguments: ["values": values],
                                                                in: nil, contentWorld: AddressBook.fillWorld)
            let count = (result as? NSNumber)?.intValue ?? 0
            statusMessage = count > 0 ? "Filled \(count) field\(count == 1 ? "" : "s") from “\(card.label)”." : "The form changed, so nothing was filled."
        }
    }

    private func confirmFilling(_ details: [(name: String, value: String)], site: String) async -> Bool {
        let alert = NSAlert()
        alert.messageText = "Fill these details on \(site)?"
        alert.informativeText = details.map { "\($0.name): \($0.value)" }.joined(separator: "\n")
        alert.addButton(withTitle: "Fill")
        alert.addButton(withTitle: "Cancel")
        guard let window = webView.window else { return false }
        return await alert.beginSheetModal(for: window) == .alertFirstButtonReturn
    }
}
