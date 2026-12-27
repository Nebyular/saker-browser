import Foundation
import Testing
@testable import Saker

struct PassphraseStrengthTests {
    private func strength(_ text: String) -> PassphraseStrength { PassphraseStrength(text, referenceYear: 2026) }

    private func patterns(_ text: String) -> Set<PassphraseStrength.Pattern> { Set(strength(text).matches.map(\.pattern)) }

    /// F8: digits and symbols outside ASCII.
    @Test func digitsOfOtherScriptsAreDigits() {
        for text in ["١٢٣٤٥٦٧٨٩٠١٢", "۱۲۳۴۵۶۷۸۹۰۱۲", "１２３４５６７８９０１２", "①②③④⑤⑥⑦⑧⑨①②③", "٢٥١٢٢٠٢٤٢٥١٢", "😀😃😄😁😆😅🤣😂🙂🙃😉😊"] {
            #expect(!PassphraseStrength(text, referenceYear: 2026).acceptable, "\(text): \(PassphraseStrength(text, referenceYear: 2026).bits)")
        }
    }

    @Test func reviewExamplesAreRefused() {
        for text in ["Password1234", "summer2025!!", "password1234", "Passw0rd1234", "iloveyou2025", "Summer2025!!"] {
            let result = strength(text)
            #expect(result.longEnough)
            #expect(!result.acceptable, "\(text): \(result.bits) bits")
            #expect(result.bits < 40, "\(text): \(result.bits) bits")
        }
    }

    @Test func commonPasswordsAreAlmostFree() {
        for text in ["password", "123456", "qwerty", "letmein", "trustno1", "iloveyou"] {
            #expect(strength(text).bits < 10, "\(text)")
            #expect(patterns(text).contains(.commonPassword) || patterns(text).contains(.keyboard) || patterns(text).contains(.sequence), "\(text)")
        }
    }

    @Test func capitalsAndLeetAddLittle() {
        let plain = strength("monkeymonkeys").bits
        for text in ["M0nk3yMonk3ys", "MONKEYMONKEYS", "m0nkeym0nkey$", "P@$$w0rd!", "Tr0ub4dor&3"] {
            let result = strength(text)
            #expect(!result.acceptable, "\(text): \(result.bits) bits")
        }
        #expect(strength("M0nk3yMonk3ys").bits < plain + 12)
        #expect(patterns("P@$$w0rd").contains(.commonPassword))
        #expect(strength("P@$$w0rd").bits < 10)
    }

    @Test func sequencesAndRepeats() {
        #expect(patterns("abcdefghijkl") == [.sequence])
        #expect(strength("abcdefghijkl").bits < 10)
        #expect(strength("987654321098").bits < 15)
        #expect(patterns("aaaaaaaaaaaaaaaa").contains(.repeated))
        #expect(strength("aaaaaaaaaaaaaaaa").bits < 15)
        #expect(strength("hellohellohello").bits < 20)
        #expect(!strength("xk2xk2xk2xk2xk2xk2").acceptable)
    }

    @Test func keyboardWalks() {
        for text in ["qwertyuiop", "asdfghjkl;'", "zxcvbnm,./", "1qaz2wsx3edc", "qazwsxedcrfv", "!QAZ@WSX#EDC"] {
            #expect(patterns(text).contains(.keyboard) || patterns(text).contains(.commonPassword), "\(text)")
            #expect(strength(text).bits < 35, "\(text): \(strength(text).bits)")
        }
    }

    @Test func yearsAndDates() {
        #expect(patterns("1987") == [.date])
        #expect(strength("2025").bits < 6)
        for text in ["25/12/2025", "2025-12-25", "25122025", "12.25.99"] {
            #expect(patterns(text) == [.date], "\(text): \(strength(text).matches)")
            #expect(strength(text).bits < 20, "\(text)")
        }
        #expect(!strength("anna25121990!").acceptable)
    }

    @Test func passphrasesOfCommonWordsNeedMoreWords() {
        // The famous example is in breach lists, and four common words are too few for offline guessing.
        #expect(!strength("correcthorsebatterystaple").acceptable)
        #expect(!strength("correct horse battery staple").acceptable)
        #expect(!strength("blue house dog summer").acceptable)
    }

    @Test func strongPassphrasesPass() {
        for text in ["gravel ottoman quench lilac fjord tundra", "xK9#mQ2$vL7pR4!w", "Wb7-qLz2-Pv9n-Tk4c-Hy6m"] {
            let result = strength(text)
            #expect(result.acceptable, "\(text): \(result.bits) bits \(result.matches)")
        }
    }

    @Test func generatedPassphrasesAreStrong() {
        var seen = Set<String>()
        for _ in 0..<200 {
            let text = PassphraseStrength.suggestion()
            seen.insert(text)
            #expect(text.count == 23)
            #expect(text.range(of: #"^[a-km-np-z2-9]{5}(-[a-km-np-z2-9]{5}){3}$"#, options: .regularExpression) != nil, "\(text)")
            let result = strength(text)
            // The estimate is what a guesser might manage, so now and then a random one falls short of "strong".
            #expect(result.acceptable, "\(text): \(result.bits) bits")
        }
        #expect(seen.count == 200)
        // 20 characters from 32: exactly 100 bits of real entropy.
        #expect(PassphraseStrength.suggestionBits == 20 * log2(32.0))
    }

    /// From the independent review: all scored 60 bits or more before.
    @Test func reviewFindingsAreRefused() {
        let weak = [
            "Sonnenschein2024", "Ichliebedich!", "Sommerurlaub2024", "Fenerbahce1907!",
            "Schalke04Schalke", "Geheim2024Geheim", "1907Fenerbahce1907", "Müller1985Müller",
            "the quick brown fox jumps over", "MyDogIsCalledRex",
            "motdepasse2024!", "TeQuieroMucho1", "forzajuve1897!", "ikhouvanjou123", "seniseviyorum34", "kochamcie2024!",
            "MinhaVida2024!", "SoleilEtAmour2024", "Barcelona1899!", "Galatasaray1905",
            "Keep Calm And Carry On", "maytheforcebewithyou", "running jumping dogs",
        ]
        for text in weak {
            let result = strength(text)
            #expect(!result.acceptable, "\(text): \(result.bits) bits \(result.matches)")
        }
    }

    /// From the scan of 0.1.2: all were accepted.
    @Test func scanFindingsAreRefused() {
        for text in ["йцукенгшщзхъ", "абвгдежзийклмн", "привет мир как дела", "she is my new girl", "i want to go home", "i-want-to-go-home",
                     "washingtonphiladelphia", "Chicago Philadelphia", "αβγδεζηθικλμνξ", "azertyuiopqs", "qwertzuiopasd"] {
            let result = strength(text)
            #expect(!result.acceptable, "\(text): \(result.bits) bits \(result.matches)")
        }
        // Enough words in another script still pass.
        #expect(strength("гравий кушетка сирень фьорд тундра ракушка").acceptable)
    }

    @Test func accentsFoldAndCountPerCharacter() {
        #expect(patterns("Müller") == patterns("Muller"))
        #expect(abs(strength("Müller1985Müller").bits - strength("Muller1985Muller").bits) < 2)
        // One accented letter doesn't widen the alphabet of every random character.
        #expect(strength("x9#mQ2$vL7pRé").bits - strength("x9#mQ2$vL7pR").bits < 9)
    }

    @Test func earlierPartsRepeatedCostLittle() {
        let once = strength("Geheim2024").bits
        #expect(strength("Geheim2024Geheim").bits < once + 10)
        #expect(strength("Geheim2024geheim").bits < once + 11)
        #expect(patterns("1907Fenerbahce1907").contains(.repeated))
    }

    @Test func shortWordsInflectionsAndPhrases() {
        #expect(patterns("MyDogIsCalledRex").allSatisfy { $0 == .word })
        #expect(patterns("walking") == [.word])
        #expect(patterns("the quick brown fox jumps over") == [.phrase])
        #expect(patterns("TheQuickBrownFox") == [.phrase])
    }

    @Test func sixRandomUncommonWordsPass() {
        for text in ["gravel ottoman quench lilac fjord tundra", "zither-mollusk-plinth-cobalt-saffron-vortex",
                     "BrambleQuasarTilde Nimbus Oxbow Ferret"] {
            let result = strength(text)
            #expect(result.strong, "\(text): \(result.bits) bits \(result.matches)")
        }
    }

    @Test func threshold() {
        #expect(PassphraseStrength.minimumBits == 60)
        #expect(PassphraseStrength.strongBits == 80)
        // Long enough but guessable, and random but short, are both refused.
        #expect(!strength("aaaaaaaaaaaaaaaaaaaaaaaa").acceptable)
        let short = strength("xK9#mQ2$vL7")
        #expect(!short.longEnough && !short.acceptable)
        // Twelve random characters from all four classes are enough; twelve random lower-case letters aren't.
        #expect(strength("x9#mQ2$vL7pR").acceptable)
        #expect(!strength("qzvmtrpkwbxj").acceptable)
        let good = strength("x9#mQ2$vL7pR")
        #expect(good.bits >= 60)
        #expect(strength("").bits == 0)
    }

    @Test func longInputStaysCheap() {
        _ = strength("loads the word lists")
        let start = Date()
        // Contrived worst cases, each at the analysed length: about 10 ms each when optimised, more in a debug build.
        for text in [String(repeating: "1|", count: 40), String(repeating: "1!|l", count: 20), String(repeating: "19071907", count: 10),
                     String(repeating: "4@3!1|0$5", count: 10), String(repeating: "a", count: 80), String(repeating: "Tr0ub4dor&3 correct horse ", count: 5)] {
            _ = strength(text)
        }
        #expect(Date().timeIntervalSince(start) < 2)
    }

    /// The system word list is readable from inside the App Sandbox (the tests run in the sandboxed app).
    @Test func systemWordsLoad() {
        #expect(PassphraseStrength.Words.systemWords.count > 100_000)
        #expect(patterns("ottomanottomanzz").contains(.word) || patterns("ottomanottomanzz").contains(.repeated))
    }

    @Test func samples() {
        for text in ["Password1234", "summer2025!!", "correct horse battery staple", "Tr0ub4dor&3", PassphraseStrength.suggestion()] {
            let result = strength(text)
            print("PASSPHRASE-SAMPLE \(text) => \(String(format: "%.1f", result.bits)) bits, \(result.matches.map { "\($0.pattern)" })")
        }
    }
}
