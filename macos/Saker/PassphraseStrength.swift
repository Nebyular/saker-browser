import CryptoKit
import Foundation

/// How hard a Saker Sync passphrase is to guess, in the manner of zxcvbn: the passphrase is split into the patterns an
/// attacker tries first (common passwords, words and names in English and the main European languages, with capitals,
/// accents, l33t swaps and simple endings; well-known phrases; repeats, including of an earlier part; sequences;
/// keyboard walks; years and dates) and the cheapest split decides the estimate, in bits (log2 of the guesses needed).
///
/// The passphrase is the only secret protecting synced data from anyone holding a copy of the server's database, who
/// can guess offline at the cost of one Argon2id (64 MiB, t=3) per guess. At a generous 10^6 guesses a second (a large
/// farm of GPUs or machines), 60 bits takes about 18,000 years on average; 40 bits takes about a week. So 60 bits is the
/// minimum, and 80 bits counts as strong.
struct PassphraseStrength: Sendable {
    static let minimumBits: Double = 60
    static let strongBits: Double = 80
    /// Characters past this add nothing to the estimate (it stays cheap to compute while typing).
    static let analysedLength = 64

    enum Pattern: Sendable, Equatable {
        case known, commonPassword, word, phrase, repeated, sequence, keyboard, date, separator, random
    }

    struct Match: Sendable, Equatable {
        var range: Range<Int>
        var pattern: Pattern
        var bits: Double
    }

    /// log2 of the guesses an attacker needs.
    let bits: Double
    let longEnough: Bool
    /// The cheapest split of the passphrase that the estimate is based on (without its separators when that is cheaper).
    let matches: [Match]

    /// `known`: what someone guessing already knows, such as the account's username, tried first.
    init(_ text: String, known: [String] = [], referenceYear: Int = Calendar(identifier: .gregorian).component(.year, from: .now)) {
        let text = text.precomposedStringWithCanonicalMapping
        longEnough = text.count >= SyncCrypto.minimumPassphraseLength
        // Digits of every script count as the digits they are: ١٢٣٤ is no harder than 1234.
        let characters = text.prefix(Self.analysedLength).map { character in
            character.isASCII ? character : character.wholeNumberValue.flatMap { (0...9).contains($0) ? Character(String($0)) : nil } ?? character
        }
        let analysis = Analysis(characters, referenceYear: referenceYear,
                                cache: Analysis.Cache(known: Self.knownWords(known)))
        (bits, matches) = analysis.estimate()
    }

    /// Long enough and hard enough to guess for Create Account and Change Passphrase.
    var acceptable: Bool { longEnough && bits >= Self.minimumBits }
    var strong: Bool { acceptable && bits >= Self.strongBits }

    /// What to avoid, judged by the guessable parts found; nil when there's nothing in particular.
    var advice: String? {
        let found = Set(matches.map(\.pattern))
        if found.contains(.known) { return "Avoid your username, the server's address and the names of your Mac and profile: they're guessed first." }
        if found.contains(.commonPassword) { return "It's a common password, or close to one." }
        if found.contains(.phrase) { return "Avoid well-known phrases and sayings." }
        if found.contains(.word) { return "Common words and names are guessed first, even with capitals or symbols swapped in. Use more of them, or random words." }
        if found.contains(.keyboard) { return "Avoid keyboard patterns like qwerty or asdf." }
        if found.contains(.sequence) { return "Avoid sequences like abc or 1234." }
        if found.contains(.repeated) { return "Avoid repeating characters, words or parts." }
        if found.contains(.date) { return "Avoid years and dates." }
        return nil
    }

    /// Each text whole, without its punctuation, and in parts (split at punctuation and between letters and digits), as
    /// folded characters.
    private static func knownWords(_ texts: [String]) -> [[Character]] {
        var words = Set<String>()
        for text in texts.map({ Words.fold($0.precomposedStringWithCanonicalMapping) }) {
            words.insert(text)
            words.insert(text.filter { $0.isLetter || $0.isNumber })
            for part in text.split(whereSeparator: { !$0.isLetter && !$0.isNumber }) {
                words.insert(String(part))
                words.formUnion(part.split(whereSeparator: \.isNumber).map(String.init))
                words.formUnion(part.split(whereSeparator: \.isLetter).map(String.init))
            }
        }
        // Forwards and backwards.
        return words.filter { $0.count >= 3 }.flatMap { [Array($0), Array($0.reversed())] }
    }

    /// A random passphrase of 100 bits: four groups of five characters from a 32-character alphabet without l, o, 0
    /// and 1, chosen with the system's cryptographic random generator. Never stored.
    static func suggestion() -> String {
        let alphabet = Array("abcdefghijkmnpqrstuvwxyz23456789")
        var random = SystemRandomNumberGenerator()
        return (0..<4).map { _ in
            String((0..<5).map { _ in alphabet[Int(random.next(upperBound: UInt(alphabet.count)))] })
        }.joined(separator: "-")
    }
    static let suggestionBits: Double = 100

    /// Loads the word lists off the main thread, so the first keystroke doesn't wait for them.
    static func prepare() {
        Task.detached(priority: .utility) { _ = Words.systemWords.count; _ = Words.isPrefix("a"); _ = Words.phrases.count }
    }

    /// The estimate for the passphrase last asked about, so a view can ask on every render without redoing it. Keyed
    /// by a digest, so the cache doesn't keep the passphrase itself.
    @MainActor static func cached(_ text: String, known: [String] = []) -> PassphraseStrength {
        let key = Data(SHA256.hash(data: Data(([text] + known).joined(separator: "\0").utf8)))
        if let last = lastEstimate, last.key == key { return last.strength }
        let strength = PassphraseStrength(text, known: known)
        lastEstimate = (key, strength)
        return strength
    }
    @MainActor private static var lastEstimate: (key: Data, strength: PassphraseStrength)?
}

// MARK: Word lists

extension PassphraseStrength {
    enum Words {
        struct List: Sendable {
            var ranks: [String: Int]
            var pattern: Pattern
            /// Bits for choosing this list over the others an attacker tries first.
            var listBits: Double
        }

        /// Lower case, without accents: Müller and muller are the same guess.
        static func fold(_ text: String) -> String {
            text.folding(options: [.diacriticInsensitive, .caseInsensitive], locale: nil)
        }

        private static func list(_ text: String, _ pattern: Pattern, _ listBits: Double) -> List {
            var ranks: [String: Int] = [:]
            for word in text.split(whereSeparator: \.isWhitespace) {
                let word = fold(String(word))
                if ranks[word] == nil { ranks[word] = ranks.count + 1 }
            }
            return List(ranks: ranks, pattern: pattern, listBits: listBits)
        }

        /// Each list is ranked on its own, roughly by how often people use its words, as zxcvbn's are. The rank is
        /// the number of guesses an attacker spends to reach a word.
        static let lists: [List] = [
            list(commonPasswords, .commonPassword, 0),
            list(english, .word, 0),
            list(names, .word, 1),
            list(places, .word, 1),
            list(german, .word, 1),
            list(french, .word, 1),
            list(spanish, .word, 1),
            list(italian, .word, 1),
            list(dutch, .word, 1),
            list(portuguese, .word, 1),
            list(turkish, .word, 1),
            list(polish, .word, 1),
        ]

        /// All the lists in one table: each word's cheapest rank.
        static let common: [String: (bits: Double, pattern: Pattern)] = {
            var common: [String: (bits: Double, pattern: Pattern)] = [:]
            for list in lists {
                for (word, rank) in list.ranks {
                    let bits = log2(Double(rank)) + list.listBits
                    if bits < common[word]?.bits ?? .infinity { common[word] = (bits, list.pattern) }
                }
            }
            return common
        }()
        private static let commonPrefixes: Set<String> = {
            var prefixes = Set<String>()
            for word in common.keys { for length in 1...word.count { prefixes.insert(String(word.prefix(length))) } }
            return prefixes
        }()

        /// The system word list (about 230,000 English words and names, in lower case), sorted, if the app can read it; empty if
        /// not.
        static let systemWords: [String] = {
            guard let text = try? String(contentsOfFile: "/usr/share/dict/words", encoding: .utf8) else { return [] }
            // Names of people and places are listed with a capital.
            return Set(text.split(separator: "\n")
                .filter { $0.utf8.count >= 3 && $0.utf8.allSatisfy { (0x41...0x5A).contains($0) || (0x61...0x7A).contains($0) } }
                .map { $0.lowercased() }).sorted()
        }()
        /// Every system word counts as ranked behind all the common ones.
        static let systemWordBits = log2(Double(common.count + max(systemWords.count, 1)))

        static let longestWord = 28

        /// The first system word not ordered before the text.
        private static func systemIndex(_ text: String) -> Int {
            var low = 0
            var high = systemWords.count
            while low < high {
                let middle = (low + high) / 2
                if systemWords[middle] < text { low = middle + 1 } else { high = middle }
            }
            return low
        }

        /// Whether some word in any list starts with the folded text.
        static func isPrefix(_ text: String) -> Bool {
            if commonPrefixes.contains(text) { return true }
            let index = systemIndex(text)
            return index < systemWords.count && systemWords[index].hasPrefix(text)
        }

        /// log2 of the guesses for a folded word, nil if it isn't in any list.
        static func bits(_ word: String) -> (bits: Double, pattern: Pattern)? {
            if let found = common[word] { return found }
            guard word.count >= 3 else { return nil }
            let index = systemIndex(word)
            return index < systemWords.count && systemWords[index] == word ? (systemWordBits, .word) : nil
        }

        /// Well-known phrases and sayings, as folded words.
        static let phrases: [[String]] = phraseText.split(separator: "\n").map { line in
            line.split(separator: " ").map { fold(String($0)) }
        }

        static let commonPasswords = """
        password 123456 12345678 qwerty 123456789 12345 1234 111111 1234567 dragon 123123 baseball abc123 football \
        monkey letmein 696969 shadow master 666666 qwertyuiop 123321 mustang 1234567890 michael 654321 superman \
        1qaz2wsx 7777777 121212 000000 qazwsx 123qwe killer trustno1 jordan jennifer zxcvbnm asdfgh hunter buster \
        soccer harley batman andrew tigger sunshine iloveyou 2000 charlie robert thomas hockey ranger daniel starwars \
        112233 george computer michelle jessica pepper 1111 zxcvbn 555555 11111111 131313 freedom 777777 pass maggie \
        159753 aaaaaa ginger princess joshua cheese amanda summer love ashley nicole chelsea biteme matthew access \
        yankees 987654321 dallas austin thunder taylor matrix welcome admin login passw0rd hello whatever secret \
        qwerty123 password1 password123 iloveyou1 princess1 sunshine1 dragon1 monkey1 football1 letmein1 welcome1 \
        admin123 root toor changeme default guest test test123 1q2w3e4r 1q2w3e4r5t zaq12wsx q1w2e3r4 qwe123 \
        asdfghjkl 123abc abcdef abcd1234 a1b2c3 passpass p@ssw0rd 1234qwer qwer1234 football123 baseball1 \
        correcthorsebatterystaple correcthorse iloveu loveyou lovely 88888888 99999999 147258369 987654 0987654321 \
        letmein123 welcome123 qwertyuiop123 asdf1234 1qazxsw2 xxxxxx 123654 superman1 batman1 michael1 jordan23 \
        passwort hallo123 ichliebedich schatz schatzi qwertz qwertzuiop asdfg 1q2w3e geheim passwort1 \
        azerty azertyuiop motdepasse soleil jetaime doudou loulou chouchou marseille \
        contraseña teamo tequiero mivida 123456a \
        amore tiamo forzajuve forzamilan forzainter juventus \
        wachtwoord ikhouvanjou \
        senha teadoro minhavida \
        sifre parola seniseviyorum fenerbahce galatasaray besiktas \
        haslo kocham kochamcie zaq1@wsx polska
        """

        static let english = """
        a i the to and of in is it my me you we he she be do go no so up us on or if at as an by am oh ok hi \
        this that his her our your yes not all can will one two new old big top day man boy dog cat sun red hot \
        love god jesus angel baby money happy family friend friends forever life world time night year people woman \
        girl child mother father mom dad brother sister home house school music rock metal guitar piano game games \
        player soccer basketball tennis golf hockey chocolate coffee pizza cookie candy sugar honey sweet beautiful \
        pretty cute sexy cool super power master hunter ninja pirate soldier warrior knight hero legend phoenix storm \
        rain snow ice fire water earth wind heaven hell king queen prince star moon sky ocean sea river lake mountain \
        forest tree flower rose lily daisy garden grass leaf stone sand beach island light dark black white blue green \
        yellow orange purple pink silver gold brown grey gray apple banana cherry lemon lime peach mango berry \
        strawberry puppy kitty tiger lion bear eagle wolf fox horse pony dolphin shark whale monkey turtle rabbit bunny \
        butterfly bird spider snake dragon unicorn magic secret private security secure safe lock key door open close \
        change good bad best better great little small spring summer autumn fall winter january february march april \
        may june july august september october november december monday tuesday wednesday thursday friday saturday \
        sunday three four five six seven eight nine ten eleven twelve hundred thousand million first last number phone \
        mobile email mail office work company business bank card credit account user admin system server network \
        internet computer laptop google facebook apple microsoft windows linux macbook iphone android samsung sync \
        saker browser passphrase word words book paper table chair bed room window car truck train plane ship boat \
        bike road street city country town call called name named live lives lived like likes go going went come \
        came run running walk see look make made take give get got want need know think say said tell eat drink \
        play played sleep dream dreams jump jumps quick brown lazy over under after before again here there where \
        when what who why how some many much more most very really just only also never always maybe sorry please \
        thank thanks hello goodbye welcome whatever nothing something everything anything party beer wine vodka \
        whisky smoke weed dance dancer singer sing song songs movie movies film wars trek matrix batman superman \
        spiderman pokemon mario zelda minecraft fortnite naruto potter hogwarts gandalf frodo hobbit jedi vader yoda \
        correct horse battery staple trust letme liverpool arsenal chelsea manchester united barcelona madrid \
        juventus yankees lakers cowboys steelers rangers celtic eagles tigers lions bears giants patriots packers \
        raiders dolphins bulls warriors london paris berlin rome tokyo sydney york newyork america england britain \
        france germany italy spain canada australia ireland scotland wales europe china japan india brazil mexico \
        russia
        """

        static let names = """
        rex max buddy bella lucy daisy molly bailey maggie charlie rocky lucky ginger luna milo coco oscar teddy \
        jack john james robert michael david william richard joseph thomas charles chris christopher daniel matthew \
        anthony mark paul steven andrew joshua kevin brian george edward peter harry henry oliver jacob noah liam \
        ethan lucas mason logan alexander alex sam samuel benjamin ben jake luke ryan adam nathan tyler jason justin \
        eric scott aaron kyle mary patricia jennifer linda elizabeth barbara susan jessica sarah karen nancy lisa \
        betty margaret sandra ashley emily emma olivia sophia sophie isabella mia charlotte amelia harper evelyn \
        abigail ella grace chloe hannah anna jasmine natalie samantha rachel rebecca laura amy julia kate katie helen \
        alice victoria diana smith johnson williams jones miller davis wilson anderson taylor moore jackson white \
        harris martin thompson clark lewis walker hall allen young king wright scott green baker adams nelson hill
        """

        /// Cities, countries and states, some written without their space, as in passwords.
        static let places = """
        london paris tokyo sydney melbourne brisbane perth adelaide hobart darwin canberra auckland wellington christchurch newyork chicago boston \
        houston dallas austin phoenix philadelphia washington seattle portland denver detroit atlanta miami orlando tampa nashville memphis \
        baltimore cleveland cincinnati pittsburgh milwaukee minneapolis indianapolis columbus charlotte sacramento oakland sandiego sanfrancisco \
        sanjose losangeles lasvegas neworleans kansascity stlouis saltlakecity honolulu anchorage brooklyn manhattan queens bronx hollywood \
        toronto montreal vancouver ottawa calgary edmonton winnipeg quebec halifax manchester liverpool birmingham glasgow edinburgh cardiff \
        belfast dublin leeds sheffield bristol nottingham newcastle southampton portsmouth plymouth leicester coventry oxford cambridge brighton \
        berlin hamburg munich munchen cologne koln frankfurt stuttgart dusseldorf dortmund leipzig dresden hannover nuremberg vienna wien salzburg \
        zurich geneva basel bern amsterdam rotterdam utrecht brussels antwerp marseille lyon toulouse nice bordeaux strasbourg madrid barcelona \
        valencia seville sevilla malaga bilbao lisbon lisboa porto rome roma milan milano naples napoli turin torino florence firenze venice venezia \
        bologna athens istanbul ankara izmir warsaw warszawa krakow gdansk prague praha budapest bucharest sofia belgrade zagreb copenhagen \
        stockholm oslo helsinki reykjavik moscow moskva petersburg kiev kyiv minsk riga vilnius tallinn cairo casablanca lagos nairobi capetown \
        johannesburg dubai abudhabi doha riyadh jerusalem telaviv beirut baghdad tehran karachi lahore islamabad delhi mumbai bangalore chennai \
        kolkata hyderabad dhaka kathmandu colombo bangkok hanoi saigon singapore jakarta bali manila kualalumpur hongkong shanghai beijing shenzhen \
        taipei seoul busan osaka kyoto nagoya sapporo mexico havana bogota lima santiago buenosaires montevideo caracas quito saopaulo riodejaneiro \
        brasilia america usa england scotland ireland wales britain unitedkingdom unitedstates australia newzealand canada germany deutschland \
        france spain espana italy italia portugal netherlands holland belgium switzerland austria poland polska sweden norway denmark finland \
        iceland greece turkey turkiye russia ukraine romania hungary croatia serbia egypt morocco nigeria kenya southafrica israel india pakistan \
        bangladesh thailand vietnam malaysia indonesia philippines china taiwan japan korea brazil brasil argentina chile colombia peru cuba \
        jamaica europe africa asia california texas florida nevada arizona colorado oregon alaska hawaii virginia carolina georgia alabama \
        tennessee kentucky louisiana mississippi missouri michigan minnesota wisconsin illinois indiana ohio pennsylvania newjersey maryland \
        delaware connecticut massachusetts vermont maine oklahoma arkansas kansas nebraska dakota montana wyoming utah idaho iowa queensland \
        victoria tasmania
        """

        static let german = """
        ich du er sie es wir ihr und oder nicht mein meine dein deine liebe lieben liebedich dich mich sonne \
        sonnenschein schein sommer urlaub sommerurlaub winter fruhling herbst geheim geheimnis passwort hallo \
        schatz schatzi mausi maus hase hasi engel blume katze hund pferd baum wasser feuer himmel stern mond herz \
        gluck freund freundin familie mutter vater bruder schwester kinder kind mama papa oma opa haus garten auto \
        arbeit schule willkommen danke bitte guten morgen tag nacht schon gut neu alt rot blau grun schwarz weiss \
        gold silber eins zwei drei vier funf sechs sieben acht neun zehn hundert tausend fussball fußball schalke \
        bayern borussia dortmund werder hamburg hsv koln berlin munchen deutschland osterreich schweiz wien zurich \
        muller schmidt schneider fischer weber meyer wagner becker schulz hoffmann koch richter klein wolf schroder \
        neumann zimmermann braun kruger hartmann lange werner schmitz krause meier lehmann stefan andreas jurgen \
        klaus wolfgang sabine petra susanne claudia andrea stefanie lena leon jonas felix maximilian marie lukas \
        ferien reise strand meer see berg wald blumen kuchen bier wein leben welt zeit jahr frau mann junge madchen \
        kaffee schokolade susse susser hallo123 tschuss servus moin
        """

        static let french = """
        je tu il elle nous vous le la les de du des et un une mon ma mes ton ta moi toi motdepasse bonjour salut \
        soleil amour jetaime aime cheri cherie chouchou bisous coucou doudou loulou princesse papillon chocolat \
        fleur fleurs etoile lune ciel mer coeur ange bebe chat chien cheval maison jardin famille maman papa frere \
        soeur ami amie amitie liberte egalite fraternite france paris marseille lyon olympique psg football azerty \
        nicolas pierre jean michel philippe alain sylvie isabelle nathalie catherine camille julien hugo louis lea \
        manon dupont martin bernard dubois durand lefebvre moreau laurent simon leroy roux bertrand vacances ete \
        hiver printemps automne rouge bleu vert noir blanc jaune deux trois quatre cinq six sept huit neuf dix \
        merci vie monde temps nuit jour beau belle petit petite grand
        """

        static let spanish = """
        yo tu el ella mi mis te amo amor teamo tequiero quiero corazon vida mivida princesa sol luna estrella cielo \
        mar flor familia mama papa hermano hermana amigo amiga casa perro gato caballo futbol barcelona barca madrid \
        realmadrid atletico sevilla betis valencia boca river america chivas mexico espana argentina colombia chile \
        peru jesus dios maria jose juan carlos luis antonio manuel francisco javier miguel pedro alejandro pablo \
        carmen ana lucia isabel sofia martina valentina garcia rodriguez gonzalez fernandez lopez martinez sanchez \
        perez gomez verano vacaciones invierno primavera otono rojo azul verde negro blanco uno dos tres cuatro \
        cinco seis siete ocho nueve diez gracias bonita bonito hermosa linda guapa secreto contrasena mundo playa
        """

        static let italian = """
        io tu lui lei mio mia ti amo ciao amore tiamo cuore sole luna stella cielo mare fiore famiglia mamma papa \
        fratello sorella amico amica casa cane gatto cavallo calcio juventus juve milan inter roma lazio napoli \
        forza italia principessa tesoro angelo bambino bambina giuseppe giovanni mario luigi marco alessandro paolo \
        giulia francesca chiara sara rossi russo ferrari esposito bianchi romano colombo ricci marino greco estate \
        vacanze inverno primavera autunno rosso blu verde nero bianco uno due tre quattro cinque sei sette otto nove \
        dieci grazie bella bello segreto vita mondo spiaggia
        """

        static let dutch = """
        ik jij je hij zij wij mijn jou van hou houvanjou wachtwoord hallo liefde schat schatje lieverd zon \
        zonneschijn maan ster hemel zee bloem familie mama papa broer zus vriend vriendin huis hond kat paard \
        voetbal ajax feyenoord psv amsterdam rotterdam nederland holland oranje jan kees henk johan pieter willem \
        sanne daan sem jansen bakker visser smit meijer boer mulder groot bos vos zomer vakantie winter lente herfst \
        rood blauw groen zwart wit geel een twee drie vier vijf zes zeven acht negen tien dank geheim leven
        """

        static let portuguese = """
        eu tu ele ela meu minha te amo senha ola amor teamo teadoro coracao vida minhavida princesa sol lua estrela \
        ceu mar flor familia mae pai irmao irma amigo amiga casa cachorro gato cavalo futebol flamengo corinthians \
        palmeiras santos gremio vasco benfica porto sporting brasil portugal jesus deus maria joao jose antonio \
        francisco carlos paulo pedro gabriel rafael ana juliana mariana beatriz silva oliveira souza pereira costa \
        rodrigues ferreira alves lima gomes saudade verao ferias inverno vermelho azul verde preto branco um dois \
        tres quatro cinco seis sete oito nove dez obrigado obrigada linda lindo segredo
        """

        static let turkish = """
        ben sen o biz siz seni beni sevgi ask seviyorum seniseviyorum canim askim hayat hayatim bebegim prenses \
        sifre parola merhaba selam gunes ay yildiz deniz cicek aile anne baba kardes abla abi arkadas ev kedi kopek \
        at futbol galatasaray fenerbahce besiktas trabzonspor cimbom turkiye istanbul ankara izmir mehmet mustafa \
        ahmet ali huseyin hasan ibrahim ismail osman yusuf murat emre fatma ayse emine hatice zeynep elif yilmaz \
        kaya demir sahin celik yildirim ozturk aydin yaz tatil kis bahar sonbahar kirmizi mavi yesil siyah beyaz \
        bir iki uc dort bes alti yedi sekiz dokuz on tesekkurler gizli
        """

        static let polish = """
        ja ty on ona my wy moj moja cie kocham kochamcie milosc kochanie skarb sloneczko slonce ksiezyc gwiazda \
        niebo morze kwiat rodzina mama tata brat siostra przyjaciel dom pies kot kon pilka legia lech wisla polska \
        warszawa krakow piotr krzysztof andrzej tomasz pawel michal marcin jakub adam anna maria katarzyna \
        malgorzata agnieszka barbara ewa magdalena nowak kowalski wisniewski wojcik kowalczyk kaminski lewandowski \
        zielinski lato wakacje zima wiosna jesien czerwony niebieski zielony czarny bialy jeden dwa trzy cztery \
        piec szesc siedem osiem dziewiec dziesiec dziekuje haslo tajne zycie swiat
        """

        static let phraseText = """
        the quick brown fox jumps over the lazy dog
        to be or not to be that is the question
        correct horse battery staple
        may the force be with you
        i think therefore i am
        all your base are belong to us
        hello world
        keep calm and carry on
        just do it
        i love you
        once upon a time
        the cake is a lie
        winter is coming
        you shall not pass
        one ring to rule them all
        houston we have a problem
        life is good
        god is good
        in god we trust
        home sweet home
        an apple a day keeps the doctor away
        better late than never
        practice makes perfect
        time is money
        knowledge is power
        no pain no gain
        never give up
        follow your dreams
        live laugh love
        live free or die
        carpe diem
        veni vidi vici
        cogito ergo sum
        alea iacta est
        e pluribus unum
        hakuna matata
        open sesame
        lorem ipsum dolor sit amet
        elementary my dear watson
        i am your father
        live long and prosper
        to infinity and beyond
        mischief managed
        i solemnly swear that i am up to no good
        the answer is forty two
        let me in
        trust no one
        nothing is impossible
        ich liebe dich
        je t aime
        te quiero mucho
        ti amo tanto
        ik hou van jou
        seni seviyorum
        kocham cie
        eu te amo
        """
    }
}

// MARK: Analysis

private struct Analysis {
    typealias Match = PassphraseStrength.Match
    typealias Words = PassphraseStrength.Words
    let chars: [Character]
    /// Lower case and without accents, for matching words.
    let folded: [Character]
    let referenceYear: Int
    /// Bits for each character as a random one: ASCII from the ASCII classes the passphrase uses, anything else from a
    /// wider set. prefix[i] is the sum for chars[0..<i].
    let randomPrefix: [Double]

    /// Estimates of repeated units, and what the guesser knows, shared with the analyses of the passphrase's parts.
    final class Cache {
        var repeats: [String: Double] = [:]
        let known: [[Character]]
        init(known: [[Character]] = []) { self.known = known }
    }
    let cache: Cache

    init(_ chars: [Character], referenceYear: Int, cache: Cache = Cache()) {
        self.chars = chars
        self.cache = cache
        folded = chars.map { character in
            let folded = Words.fold(String(character))
            return folded.count == 1 ? Character(folded) : character
        }
        self.referenceYear = referenceYear
        var pool = 0
        if chars.contains(where: { $0.isASCII && $0.isLowercase }) { pool += 26 }
        if chars.contains(where: { $0.isASCII && $0.isUppercase }) { pool += 26 }
        if chars.contains(where: { $0.isASCII && $0.isNumber }) { pool += 10 }
        if chars.contains(where: { $0.isASCII && !$0.isLetter && !$0.isNumber }) { pool += 33 }
        let ascii = log2(Double(max(pool, 10)))
        let other = log2(Double(pool + 100))
        var prefix = [0.0]
        for character in chars {
            prefix.append(prefix.last! + (character.isASCII ? ascii : Self.otherScriptBits(character) ?? other))
        }
        randomPrefix = prefix
    }

    /// Letters of other scripts. Saker has no word lists or keyboard layouts for them, so a run of them is taken for
    /// words or a keyboard row, not random letters: about what a common word costs an attacker for its length.
    private static func otherScriptBits(_ character: Character) -> Double? {
        guard let scalar = character.unicodeScalars.first else { return nil }
        // Symbols and emoji come from a few favourites and neighbours in a picker.
        guard character.isLetter else { return 4 }
        switch scalar.value {
        case ..<0x250, 0x1E00...0x1EFF: return nil  // Latin, with accents.
        case 0x3040...0x30FF, 0x3400...0x9FFF, 0xAC00...0xD7AF, 0xF900...0xFAFF, 0x20000...0x3FFFF: return 4  // Chinese, Japanese, Korean.
        default: return 2
        }
    }

    /// The cheapest of the passphrase as it stands and as two passphrases mixed together: p*a*s*s*w*o*r*d and
    /// a1b2c3d4e5f6 are no harder than their halves, plus how they were mixed.
    func estimate() -> (Double, [Match]) {
        var best = estimateJoined()
        let n = chars.count
        guard n >= 8 else { return best }
        func consider(_ first: [Character], _ second: [Character], _ mixing: Double) {
            guard first.count >= 3, second.count >= 3 else { return }
            let a = part(first).estimateAsTyped()
            guard a.0 + mixing < best.0 else { return }
            let b = part(second).estimateAsTyped()
            if a.0 + b.0 + mixing < best.0 { best = (a.0 + b.0 + mixing, a.1 + b.1) }
        }
        let even = chars.indices.filter { $0 % 2 == 0 }.map { chars[$0] }, odd = chars.indices.filter { $0 % 2 == 1 }.map { chars[$0] }
        consider(even, odd, 2)
        // Letters and digits among symbols, or letters among anything else, wherever they are.
        for kind in [{ $0.isLetter || $0.isNumber }, { $0.isLetter }] as [(Character) -> Bool] {
            let rest = chars.filter { !kind($0) }
            let places = (0..<rest.count).reduce(0.0) { $0 + log2(Double(n - $1) / Double($1 + 1)) }
            consider(chars.filter(kind), rest, places + 1)
        }
        return best
    }

    private func part(_ chars: [Character]) -> Analysis { Analysis(chars, referenceYear: referenceYear, cache: cache) }

    /// The same separator between words is one choice, not one for each gap: the passphrase without it, plus that choice.
    private func estimateJoined() -> (Double, [Match]) {
        let whole = estimateAsTyped()
        let separators = Set(chars.filter { " -_.,/+".contains($0) })
        guard separators.count == 1, let separator = separators.first else { return whole }
        let joined = chars.filter { $0 != separator }
        guard !joined.isEmpty else { return whole }
        let (bits, matches) = part(joined).estimateAsTyped()
        return bits + 4 < whole.0 ? (bits + 4, matches) : whole
    }

    private func estimateAsTyped() -> (Double, [Match]) {
        guard !chars.isEmpty else { return (0, []) }
        var found = dictionaryMatches() + phraseMatches() + sequenceMatches() + keyboardMatches() + dateMatches()
        found += separatorMatches() + repeatMatches() + earlierRepeatMatches() + knownMatches()
        return cheapest(found)
    }

    /// Covers with more pieces than this are left out: ordering 21 pieces alone costs log2(21!) ≈ 65 bits, more than
    /// the minimum, so they can't make an acceptable passphrase look unacceptable or the other way round.
    private static let maximumPieces = 20

    /// The cheapest way to cover the whole passphrase with matches and runs of random characters, counting the
    /// order of the pieces (log2 of l! for l pieces), as zxcvbn does.
    private func cheapest(_ found: [Match]) -> (Double, [Match]) {
        let n = chars.count
        // Only the cheapest match for each range matters.
        var byRange: [Int: Match] = [:]
        func add(_ match: Match) {
            let key = match.range.lowerBound * (n + 1) + match.range.upperBound
            if match.bits < byRange[key]?.bits ?? .infinity { byRange[key] = match }
        }
        // zxcvbn's floor: no pattern is cheaper than 10 guesses for one character or 50 for more.
        for match in found {
            var match = match
            match.bits = max(match.bits, match.range.count == 1 ? log2(10) : log2(50))
            add(match)
        }
        // Random runs only between other matches: two random runs side by side cost more than one.
        let starts = Set([0] + found.map(\.range.upperBound))
        let ends = Set([n] + found.map(\.range.lowerBound))
        for end in ends where end > 0 {
            for start in starts where start < end {
                add(Match(range: start..<end, pattern: .random, bits: randomPrefix[end] - randomPrefix[start]))
            }
        }
        var ending = Array(repeating: [Match](), count: n + 1)
        for match in byRange.values { ending[match.range.upperBound].append(match) }

        let limit = Self.maximumPieces
        // best[end][pieces]: the cheapest cover of chars[0..<end] in that many pieces.
        var best = Array(repeating: Array(repeating: Double.infinity, count: limit + 1), count: n + 1)
        var back = Array(repeating: Array(repeating: Match?.none, count: limit + 1), count: n + 1)
        best[0][0] = 0
        for end in 1...n {
            for match in ending[end] {
                let start = match.range.lowerBound
                for pieces in 0..<min(start + 1, limit) where best[start][pieces].isFinite {
                    let bits = best[start][pieces] + match.bits
                    if bits < best[end][pieces + 1] {
                        best[end][pieces + 1] = bits
                        back[end][pieces + 1] = match
                    }
                }
            }
        }
        var total = Double.infinity
        var count = 0
        var orderBits = 0.0
        for pieces in 1...limit {
            orderBits += log2(Double(pieces))
            if best[n][pieces] + orderBits < total {
                total = best[n][pieces] + orderBits
                count = pieces
            }
        }
        var chosen: [Match] = []
        var end = n
        while count > 0, let match = back[end][count] {
            chosen.append(match)
            end = match.range.lowerBound
            count -= 1
        }
        return (total, chosen.reversed())
    }

    // MARK: Words

    private static let leet: [Character: [Character]] = [
        "4": ["a"], "@": ["a"], "8": ["b"], "(": ["c"], "3": ["e"], "6": ["g"], "9": ["g"], "1": ["i", "l"],
        "!": ["i"], "|": ["i", "l"], "0": ["o"], "$": ["s"], "5": ["s"], "7": ["t"], "+": ["t"], "%": ["x"], "2": ["z"],
    ]

    /// Simple endings: walks, walked, walking, walker; makes, making; running.
    private static let endings: [(ending: String, replacement: [String])] = [
        ("s", [""]), ("es", [""]), ("ed", ["", "e"]), ("ing", ["", "e"]), ("er", ["", "e"]), ("ers", ["", "e"]),
        ("ly", [""]), ("ies", ["y"]), ("ied", ["y"]),
    ]

    private func wordBits(_ word: String) -> (bits: Double, pattern: PassphraseStrength.Pattern)? {
        var best = Words.bits(word)
        for (ending, replacements) in Self.endings where word.count > ending.count + 2 && word.hasSuffix(ending) {
            var stem = String(word.dropLast(ending.count))
            for replacement in replacements {
                if let found = Words.bits(stem + replacement), found.bits + 1 < best?.bits ?? .infinity {
                    best = (found.bits + 1, .word)
                }
            }
            // A doubled last consonant: running, stopped.
            if ending.count >= 2, stem.count >= 3, stem.last == stem.dropLast().last {
                stem.removeLast()
                if let found = Words.bits(stem), found.bits + 1 < best?.bits ?? .infinity { best = (found.bits + 1, .word) }
            }
        }
        return best
    }

    private func dictionaryMatches() -> [Match] {
        var matches: [Match] = []
        let n = folded.count
        for start in 0..<n {
            // Stop once no word starts with any reading of the token, allowing for an ending of up to 4 letters.
            var lastPrefix = start
            for end in (start + 1)...min(n, start + Words.longestWord) {
                let token = Array(folded[start..<end])
                let variants = leetVariants(token)
                if variants.contains(where: { Words.isPrefix(String($0.letters)) }) { lastPrefix = end }
                if end - lastPrefix > 4 { break }
                var cheapest: Match?
                for variant in variants {
                    guard let (rankBits, pattern) = wordBits(String(variant.letters)) else { continue }
                    let bits = rankBits + capitalBits(start..<end) + variant.bits
                    if bits < cheapest?.bits ?? .infinity { cheapest = Match(range: start..<end, pattern: pattern, bits: bits) }
                }
                if let cheapest { matches.append(cheapest) }
            }
        }
        // Words typed backwards, without swaps or endings: found as words in the reversed passphrase.
        let reversed = Array(folded.reversed())
        for start in 0..<n {
            for end in stride(from: start + 3, through: min(n, start + Words.longestWord), by: 1) {
                let token = reversed[start..<end]
                let text = String(token)
                guard Words.isPrefix(text) else { break }
                guard !token.elementsEqual(token.reversed()), let (rankBits, pattern) = Words.bits(text) else { continue }
                let range = (n - end)..<(n - start)
                matches.append(Match(range: range, pattern: pattern, bits: rankBits + capitalBits(range) + 1))
            }
        }
        return matches
    }

    /// The token as typed, and with every l33t character read back as a letter (both readings of an ambiguous one,
    /// such as 1 for i or l, up to 8 readings), each with the bits the swaps add.
    private func leetVariants(_ token: [Character]) -> [(letters: [Character], bits: Double)] {
        var swappedVariants: [[Character]] = [token]
        var swapped = false
        for (index, character) in token.enumerated() {
            guard let letters = Self.leet[character] else { continue }
            swapped = true
            swappedVariants = swappedVariants.flatMap { variant in
                letters.prefix(swappedVariants.count < 8 ? 2 : 1).map { letter in
                    var next = variant
                    next[index] = letter
                    return next
                }
            }
        }
        guard swapped else { return [(token, 0)] }
        return [(token, 0)] + swappedVariants.map { ($0, leetBits(token, $0)) }
    }

    /// zxcvbn: for each letter swapped, the ways to choose which of its occurrences were swapped.
    private func leetBits(_ token: [Character], _ letters: [Character]) -> Double {
        var bits = 0.0
        var done = Set<Character>()
        for (index, letter) in letters.enumerated() where token[index] != letter && !done.contains(token[index]) {
            done.insert(token[index])
            let swapped = token.filter { $0 == token[index] }.count
            let plain = token.filter { $0 == letter }.count
            bits += plain == 0 ? 1 : log2(combinations(swapped + plain, upTo: min(swapped, plain)))
        }
        return bits
    }

    // MARK: What the guesser knows

    /// The username and the like, with the usual capitals and swapped letters.
    private func knownMatches() -> [Match] {
        var matches: [Match] = []
        for word in cache.known where word.count <= folded.count {
            for start in 0...folded.count - word.count {
                let range = start..<start + word.count
                guard let swaps = leetVariants(Array(folded[range])).filter({ $0.letters == word }).map(\.bits).min() else { continue }
                matches.append(Match(range: range, pattern: .known, bits: 3 + swaps + capitalBits(range)))
            }
        }
        return matches
    }

    // MARK: Phrases

    /// Two or more consecutive words of a well-known phrase, run together or with one separator between them, in any
    /// capitals.
    private func phraseMatches() -> [Match] {
        let phrases = Words.phrases
        let choices = Double(phrases.reduce(0) { $0 + $1.count })
        var matches: [Match] = []
        let n = folded.count
        for start in 0..<n where folded[start].isLetter {
            for phrase in phrases {
                for first in phrase.indices where phrase[first].first == folded[start] {
                    var position = start
                    var words = 0
                    var separated = false
                    for word in phrase[first...] {
                        if words > 0, position < n, " -_.,".contains(folded[position]) {
                            position += 1
                            separated = true
                        }
                        let letters = Array(word)
                        guard position + letters.count <= n, Array(folded[position..<position + letters.count]) == letters
                        else { break }
                        position += letters.count
                        words += 1
                        if words >= 2 {
                            let range = start..<position
                            let capitals = chars[range].contains(where: \.isUppercase) ? 1.0 : 0
                            let bits = log2(choices) + log2(Double(words)) + capitals + (separated ? 2 : 0)
                            matches.append(Match(range: range, pattern: .phrase, bits: bits))
                        }
                    }
                }
            }
        }
        return matches
    }

    /// zxcvbn's capitalisation guesses: all lower 0 bits; first, last or all capitals 1 bit; otherwise the ways to
    /// choose which letters are capitals.
    private func capitalBits(_ range: Range<Int>) -> Double {
        let word = chars[range]
        let upper = word.filter(\.isUppercase).count
        let lowerCount = word.filter(\.isLowercase).count
        if upper == 0 { return 0 }
        if lowerCount == 0 { return 1 }
        if upper == 1 && (word.first!.isUppercase || word.last!.isUppercase) { return 1 }
        return log2(combinations(upper + lowerCount, upTo: min(upper, lowerCount)))
    }

    /// The sum of C(n, i) for i in 1...k.
    private func combinations(_ n: Int, upTo k: Int) -> Double {
        var total = 0.0
        var term = 1.0
        for i in 1...max(k, 1) {
            term = term * Double(n - i + 1) / Double(i)
            total += term
        }
        return max(total, 1)
    }

    // MARK: Repeats of an earlier part

    /// A part of three or more characters that repeats an earlier part (in any capitals) costs only the choice of
    /// which earlier part: Geheim2024Geheim is little harder than Geheim2024.
    private func earlierRepeatMatches() -> [Match] {
        let n = folded.count
        guard n >= 6 else { return [] }
        // common[i][j]: how many characters match from i and from j onwards.
        var common = Array(repeating: Array(repeating: 0, count: n + 1), count: n + 1)
        for i in stride(from: n - 1, through: 0, by: -1) {
            for j in stride(from: n - 1, to: i, by: -1) where folded[i] == folded[j] {
                common[i][j] = common[i + 1][j + 1] + 1
            }
        }
        var cheapest: [Int: Match] = [:]
        for later in 1..<n {
            for earlier in 0..<later {
                let longest = min(common[earlier][later], later - earlier)
                guard longest >= 3 else { continue }
                for length in 3...longest {
                    let range = later..<later + length
                    let exact = chars[earlier..<earlier + length] == chars[range]
                    let bits = log2(Double(later)) + log2(Double(length)) + (exact ? 0 : 1)
                    let key = later * (n + 1) + length
                    if bits < cheapest[key]?.bits ?? .infinity {
                        cheapest[key] = Match(range: range, pattern: .repeated, bits: bits)
                    }
                }
            }
        }
        return Array(cheapest.values)
    }

    // MARK: Repeats

    private func repeatMatches() -> [Match] {
        var matches: [Match] = []
        let n = chars.count
        for start in 0..<n {
            for unit in 1...max(1, (n - start) / 2) where start + 2 * unit <= n {
                let base = chars[start..<start + unit]
                var count = 1
                while start + (count + 1) * unit <= n && chars[start + count * unit..<start + (count + 1) * unit] == base {
                    count += 1
                }
                // Only the shortest unit: abab is ab twice, not also abab once.
                guard count >= 2, !(1..<unit).contains(where: { unit % $0 == 0 && isPeriodic(base, $0) }) else { continue }
                let key = String(base)
                let bits = cache.repeats[key] ?? part(Array(base)).estimateJoined().0
                cache.repeats[key] = bits
                for times in 2...count {
                    matches.append(Match(range: start..<start + times * unit, pattern: .repeated, bits: max(bits, 1) + log2(Double(times))))
                }
            }
        }
        return matches
    }

    private func isPeriodic(_ base: ArraySlice<Character>, _ period: Int) -> Bool {
        base.indices.allSatisfy { base[$0] == base[base.startIndex + ($0 - base.startIndex) % period] }
    }

    // MARK: Sequences

    /// Runs like abc, 1357 or zyx: characters of one kind with a steady step of 1 to 5.
    private func sequenceMatches() -> [Match] {
        var matches: [Match] = []
        let values = folded.map { $0.isASCII && ($0.isLetter || $0.isNumber) ? Int($0.asciiValue!) : nil }
        let n = values.count
        for start in 0..<n {
            guard values[start] != nil else { continue }
            var end = start + 1
            var step: Int?
            while end < n, let value = values[end], folded[end].isNumber == folded[start].isNumber {
                let delta = value - values[end - 1]!
                if delta == 0 || abs(delta) > 5 || (step != nil && delta != step) { break }
                step = delta
                end += 1
            }
            guard let step, end - start >= 3 else { continue }
            let character = folded[start]
            var baseBits = "az019".contains(character) ? 2.0 : (character.isNumber ? log2(10) : log2(26))
            if chars[start..<end].contains(where: \.isUppercase) { baseBits += 1 }
            if step < 0 { baseBits += 1 }
            baseBits += log2(Double(abs(step)))
            for stop in (start + 3)...end {
                matches.append(Match(range: start..<stop, pattern: .sequence, bits: baseBits + log2(Double(stop - start))))
            }
        }
        return matches
    }

    // MARK: Keyboard walks

    private struct Key { var row: Int; var x: Double }

    /// A US/UK QWERTY layout: each row's characters unshifted and shifted, and where the row starts.
    private static let keys: [Character: (key: Key, shifted: Bool)] = {
        let rows: [(String, String, Double)] = [
            ("`1234567890-=", "~!@#$%^&*()_+", 0),
            ("qwertyuiop[]\\", "QWERTYUIOP{}|", 1.5),
            ("asdfghjkl;'", "ASDFGHJKL:\"", 1.75),
            ("zxcvbnm,./", "ZXCVBNM<>?", 2.25),
        ]
        var keys: [Character: (key: Key, shifted: Bool)] = [:]
        for (row, (plain, shifted, x)) in rows.enumerated() {
            for (index, (a, b)) in zip(plain, shifted).enumerated() {
                keys[a] = (Key(row: row, x: x + Double(index)), false)
                keys[b] = (Key(row: row, x: x + Double(index)), true)
            }
        }
        return keys
    }()

    /// The direction from one key to a neighbour, or nil if they aren't neighbours.
    private static func direction(_ a: Key, _ b: Key) -> Int? {
        let rows = b.row - a.row
        let dx = b.x - a.x
        if rows == 0 { return abs(dx) == 1 ? (dx > 0 ? 1 : -1) : nil }
        guard abs(rows) == 1, abs(dx) <= 0.75 else { return nil }
        return rows * 10 + (dx > 0 ? 1 : -1)
    }

    /// The number of keys and their average number of neighbours.
    private static let keyboardShape: (keys: Double, degree: Double) = {
        let positions = Array(Set(keys.values.filter { !$0.shifted }.map { "\($0.key.row),\($0.key.x)" }))
            .map { text -> Key in
                let parts = text.split(separator: ",")
                return Key(row: Int(parts[0])!, x: Double(parts[1])!)
            }
        let links = positions.reduce(0) { sum, a in sum + positions.filter { direction(a, $0) != nil }.count }
        return (Double(positions.count), Double(links) / Double(positions.count))
    }()

    private func keyboardMatches() -> [Match] {
        var matches: [Match] = []
        let n = chars.count
        var start = 0
        while start < n {
            var end = start + 1
            var turns = 1
            var last: Int?
            while end < n, let a = Self.keys[chars[end - 1]], let b = Self.keys[chars[end]],
                  let direction = Self.direction(a.key, b.key) {
                if let last, last != direction { turns += 1 }
                last = direction
                end += 1
                if end - start >= 3 {
                    matches.append(Match(range: start..<end, pattern: .keyboard, bits: walkBits(start..<end, turns: turns)))
                }
            }
            start += 1
        }
        return matches
    }

    /// zxcvbn's spatial guesses: starting keys times the ways to make the turns, plus shifted keys.
    private func walkBits(_ range: Range<Int>, turns: Int) -> Double {
        let (keys, degree) = Self.keyboardShape
        let length = range.count
        var guesses = 0.0
        for i in 2...length {
            for j in 1...min(turns, i - 1) {
                guesses += binomial(i - 1, j - 1) * keys * pow(degree, Double(j))
            }
        }
        let shifted = chars[range].filter { Self.keys[$0]?.shifted == true }.count
        var bits = log2(guesses)
        if shifted > 0 {
            let plain = length - shifted
            bits += plain == 0 ? 1 : log2(combinations(length, upTo: min(shifted, plain)))
        }
        return bits
    }

    private func binomial(_ n: Int, _ k: Int) -> Double {
        guard k >= 0, k <= n else { return 0 }
        var result = 1.0
        for i in 0..<k { result = result * Double(n - i) / Double(i + 1) }
        return result
    }

    // MARK: Years and dates

    private func yearBits(_ year: Int) -> Double { log2(Double(max(abs(year - referenceYear), 20))) }

    private func dateMatches() -> [Match] {
        var matches: [Match] = []
        let n = chars.count
        for start in 0..<n where chars[start].isASCII && chars[start].isNumber {
            for end in stride(from: start + 4, through: min(n, start + 10), by: 1) {
                let token = chars[start..<end]
                guard token.last!.isASCII && token.last!.isNumber else { continue }
                if token.count == 4, let year = Int(String(token)), (1900...2099).contains(year) {
                    matches.append(Match(range: start..<end, pattern: .date, bits: yearBits(year)))
                }
                if let bits = dateBits(Array(token)) {
                    matches.append(Match(range: start..<end, pattern: .date, bits: bits))
                }
            }
        }
        return matches
    }

    /// A day, month and year, in any common order, with or without one kind of separator.
    private func dateBits(_ token: [Character]) -> Double? {
        let separators = Set(token.filter { !($0.isASCII && $0.isNumber) })
        var candidates: [[String]] = []
        if separators.isEmpty {
            guard (4...8).contains(token.count) else { return nil }
            let text = String(token)
            for i in 1..<token.count - 1 {
                for j in i + 1..<token.count {
                    let parts = [String(text.prefix(i)), String(text.dropFirst(i).prefix(j - i)), String(text.dropFirst(j))]
                    candidates.append(parts)
                }
            }
        } else {
            guard separators.count == 1, " -/._\\".contains(separators.first!) else { return nil }
            let parts = String(token).split(separator: separators.first!, omittingEmptySubsequences: false).map(String.init)
            guard parts.count == 3, parts.allSatisfy({ !$0.isEmpty }) else { return nil }
            candidates = [parts]
        }
        let separatorBits = separators.isEmpty ? 0.0 : 2.0
        var cheapest: Double?
        for parts in candidates {
            // Year first (y m d) or last (d m y, m d y).
            for (yearIndex, dayMonth) in [(0, [1, 2]), (2, [0, 1])] {
                let yearText = parts[yearIndex]
                guard yearText.count == 2 || yearText.count == 4, var year = Int(yearText) else { continue }
                guard dayMonth.allSatisfy({ (1...2).contains(parts[$0].count) }),
                      let a = Int(parts[dayMonth[0]]), let b = Int(parts[dayMonth[1]]) else { continue }
                if yearText.count == 2 { year += year > (referenceYear % 100) + 5 ? 1900 : 2000 }
                guard (1000...2050).contains(year) else { continue }
                let valid = ((1...31).contains(a) && (1...12).contains(b)) || ((1...12).contains(a) && (1...31).contains(b))
                guard valid else { continue }
                let bits = log2(365 * Double(max(abs(year - referenceYear), 20))) + separatorBits
                cheapest = min(cheapest ?? bits, bits)
            }
        }
        return cheapest
    }

    // MARK: Separators

    /// A space or punctuation mark between words is one of a handful of likely characters.
    private func separatorMatches() -> [Match] {
        chars.indices.filter { " -_.,/+".contains(chars[$0]) }
            .map { Match(range: $0..<$0 + 1, pattern: .separator, bits: 3) }
    }
}
