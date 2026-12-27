namespace SakerBrowser;

// The words and phrases an attacker tries first, the same as in Saker for macOS. Each list is ordered roughly by how often people use its words.
internal static class SyncWords
{
    internal static readonly string[] Lists=["""
        password 123456 12345678 qwerty 123456789 12345 1234 111111 1234567 dragon 123123 baseball abc123 football
        monkey letmein 696969 shadow master 666666 qwertyuiop 123321 mustang 1234567890 michael 654321 superman
        1qaz2wsx 7777777 121212 000000 qazwsx 123qwe killer trustno1 jordan jennifer zxcvbnm asdfgh hunter buster
        soccer harley batman andrew tigger sunshine iloveyou 2000 charlie robert thomas hockey ranger daniel starwars
        112233 george computer michelle jessica pepper 1111 zxcvbn 555555 11111111 131313 freedom 777777 pass maggie
        159753 aaaaaa ginger princess joshua cheese amanda summer love ashley nicole chelsea biteme matthew access
        yankees 987654321 dallas austin thunder taylor matrix welcome admin login passw0rd hello whatever secret
        qwerty123 password1 password123 iloveyou1 princess1 sunshine1 dragon1 monkey1 football1 letmein1 welcome1
        admin123 root toor changeme default guest test test123 1q2w3e4r 1q2w3e4r5t zaq12wsx q1w2e3r4 qwe123
        asdfghjkl 123abc abcdef abcd1234 a1b2c3 passpass p@ssw0rd 1234qwer qwer1234 football123 baseball1
        correcthorsebatterystaple correcthorse iloveu loveyou lovely 88888888 99999999 147258369 987654 0987654321
        letmein123 welcome123 qwertyuiop123 asdf1234 1qazxsw2 xxxxxx 123654 superman1 batman1 michael1 jordan23
        passwort hallo123 ichliebedich schatz schatzi qwertz qwertzuiop asdfg 1q2w3e geheim passwort1
        azerty azertyuiop motdepasse soleil jetaime doudou loulou chouchou marseille
        contraseña teamo tequiero mivida 123456a
        amore tiamo forzajuve forzamilan forzainter juventus
        wachtwoord ikhouvanjou
        senha teadoro minhavida
        sifre parola seniseviyorum fenerbahce galatasaray besiktas
        haslo kocham kochamcie zaq1@wsx polska
        ""","""
        a i the to and of in is it my me you we he she be do go no so up us on or if at as an by am oh ok hi
        this that his her our your yes not all can will one two new old big top day man boy dog cat sun red hot
        love god jesus angel baby money happy family friend friends forever life world time night year people woman
        girl child mother father mom dad brother sister home house school music rock metal guitar piano game games
        player soccer basketball tennis golf hockey chocolate coffee pizza cookie candy sugar honey sweet beautiful
        pretty cute sexy cool super power master hunter ninja pirate soldier warrior knight hero legend phoenix storm
        rain snow ice fire water earth wind heaven hell king queen prince star moon sky ocean sea river lake mountain
        forest tree flower rose lily daisy garden grass leaf stone sand beach island light dark black white blue green
        yellow orange purple pink silver gold brown grey gray apple banana cherry lemon lime peach mango berry
        strawberry puppy kitty tiger lion bear eagle wolf fox horse pony dolphin shark whale monkey turtle rabbit bunny
        butterfly bird spider snake dragon unicorn magic secret private security secure safe lock key door open close
        change good bad best better great little small spring summer autumn fall winter january february march april
        may june july august september october november december monday tuesday wednesday thursday friday saturday
        sunday three four five six seven eight nine ten eleven twelve hundred thousand million first last number phone
        mobile email mail office work company business bank card credit account user admin system server network
        internet computer laptop google facebook apple microsoft windows linux macbook iphone android samsung sync
        saker browser passphrase word words book paper table chair bed room window car truck train plane ship boat
        bike road street city country town call called name named live lives lived like likes go going went come
        came run running walk see look make made take give get got want need know think say said tell eat drink
        play played sleep dream dreams jump jumps quick brown lazy over under after before again here there where
        when what who why how some many much more most very really just only also never always maybe sorry please
        thank thanks hello goodbye welcome whatever nothing something everything anything party beer wine vodka
        whisky smoke weed dance dancer singer sing song songs movie movies film wars trek matrix batman superman
        spiderman pokemon mario zelda minecraft fortnite naruto potter hogwarts gandalf frodo hobbit jedi vader yoda
        correct horse battery staple trust letme liverpool arsenal chelsea manchester united barcelona madrid
        juventus yankees lakers cowboys steelers rangers celtic eagles tigers lions bears giants patriots packers
        raiders dolphins bulls warriors london paris berlin rome tokyo sydney york newyork america england britain
        france germany italy spain canada australia ireland scotland wales europe china japan india brazil mexico
        russia
        ""","""
        rex max buddy bella lucy daisy molly bailey maggie charlie rocky lucky ginger luna milo coco oscar teddy
        jack john james robert michael david william richard joseph thomas charles chris christopher daniel matthew
        anthony mark paul steven andrew joshua kevin brian george edward peter harry henry oliver jacob noah liam
        ethan lucas mason logan alexander alex sam samuel benjamin ben jake luke ryan adam nathan tyler jason justin
        eric scott aaron kyle mary patricia jennifer linda elizabeth barbara susan jessica sarah karen nancy lisa
        betty margaret sandra ashley emily emma olivia sophia sophie isabella mia charlotte amelia harper evelyn
        abigail ella grace chloe hannah anna jasmine natalie samantha rachel rebecca laura amy julia kate katie helen
        alice victoria diana smith johnson williams jones miller davis wilson anderson taylor moore jackson white
        harris martin thompson clark lewis walker hall allen young king wright scott green baker adams nelson hill
        ""","""
        london paris tokyo sydney melbourne brisbane perth adelaide hobart darwin canberra auckland wellington christchurch newyork chicago boston
        houston dallas austin phoenix philadelphia washington seattle portland denver detroit atlanta miami orlando tampa nashville memphis
        baltimore cleveland cincinnati pittsburgh milwaukee minneapolis indianapolis columbus charlotte sacramento oakland sandiego sanfrancisco
        sanjose losangeles lasvegas neworleans kansascity stlouis saltlakecity honolulu anchorage brooklyn manhattan queens bronx hollywood
        toronto montreal vancouver ottawa calgary edmonton winnipeg quebec halifax manchester liverpool birmingham glasgow edinburgh cardiff
        belfast dublin leeds sheffield bristol nottingham newcastle southampton portsmouth plymouth leicester coventry oxford cambridge brighton
        berlin hamburg munich munchen cologne koln frankfurt stuttgart dusseldorf dortmund leipzig dresden hannover nuremberg vienna wien salzburg
        zurich geneva basel bern amsterdam rotterdam utrecht brussels antwerp marseille lyon toulouse nice bordeaux strasbourg madrid barcelona
        valencia seville sevilla malaga bilbao lisbon lisboa porto rome roma milan milano naples napoli turin torino florence firenze venice venezia
        bologna athens istanbul ankara izmir warsaw warszawa krakow gdansk prague praha budapest bucharest sofia belgrade zagreb copenhagen
        stockholm oslo helsinki reykjavik moscow moskva petersburg kiev kyiv minsk riga vilnius tallinn cairo casablanca lagos nairobi capetown
        johannesburg dubai abudhabi doha riyadh jerusalem telaviv beirut baghdad tehran karachi lahore islamabad delhi mumbai bangalore chennai
        kolkata hyderabad dhaka kathmandu colombo bangkok hanoi saigon singapore jakarta bali manila kualalumpur hongkong shanghai beijing shenzhen
        taipei seoul busan osaka kyoto nagoya sapporo mexico havana bogota lima santiago buenosaires montevideo caracas quito saopaulo riodejaneiro
        brasilia america usa england scotland ireland wales britain unitedkingdom unitedstates australia newzealand canada germany deutschland
        france spain espana italy italia portugal netherlands holland belgium switzerland austria poland polska sweden norway denmark finland
        iceland greece turkey turkiye russia ukraine romania hungary croatia serbia egypt morocco nigeria kenya southafrica israel india pakistan
        bangladesh thailand vietnam malaysia indonesia philippines china taiwan japan korea brazil brasil argentina chile colombia peru cuba
        jamaica europe africa asia california texas florida nevada arizona colorado oregon alaska hawaii virginia carolina georgia alabama
        tennessee kentucky louisiana mississippi missouri michigan minnesota wisconsin illinois indiana ohio pennsylvania newjersey maryland
        delaware connecticut massachusetts vermont maine oklahoma arkansas kansas nebraska dakota montana wyoming utah idaho iowa queensland
        victoria tasmania
        ""","""
        ich du er sie es wir ihr und oder nicht mein meine dein deine liebe lieben liebedich dich mich sonne
        sonnenschein schein sommer urlaub sommerurlaub winter fruhling herbst geheim geheimnis passwort hallo
        schatz schatzi mausi maus hase hasi engel blume katze hund pferd baum wasser feuer himmel stern mond herz
        gluck freund freundin familie mutter vater bruder schwester kinder kind mama papa oma opa haus garten auto
        arbeit schule willkommen danke bitte guten morgen tag nacht schon gut neu alt rot blau grun schwarz weiss
        gold silber eins zwei drei vier funf sechs sieben acht neun zehn hundert tausend fussball fußball schalke
        bayern borussia dortmund werder hamburg hsv koln berlin munchen deutschland osterreich schweiz wien zurich
        muller schmidt schneider fischer weber meyer wagner becker schulz hoffmann koch richter klein wolf schroder
        neumann zimmermann braun kruger hartmann lange werner schmitz krause meier lehmann stefan andreas jurgen
        klaus wolfgang sabine petra susanne claudia andrea stefanie lena leon jonas felix maximilian marie lukas
        ferien reise strand meer see berg wald blumen kuchen bier wein leben welt zeit jahr frau mann junge madchen
        kaffee schokolade susse susser hallo123 tschuss servus moin
        ""","""
        je tu il elle nous vous le la les de du des et un une mon ma mes ton ta moi toi motdepasse bonjour salut
        soleil amour jetaime aime cheri cherie chouchou bisous coucou doudou loulou princesse papillon chocolat
        fleur fleurs etoile lune ciel mer coeur ange bebe chat chien cheval maison jardin famille maman papa frere
        soeur ami amie amitie liberte egalite fraternite france paris marseille lyon olympique psg football azerty
        nicolas pierre jean michel philippe alain sylvie isabelle nathalie catherine camille julien hugo louis lea
        manon dupont martin bernard dubois durand lefebvre moreau laurent simon leroy roux bertrand vacances ete
        hiver printemps automne rouge bleu vert noir blanc jaune deux trois quatre cinq six sept huit neuf dix
        merci vie monde temps nuit jour beau belle petit petite grand
        ""","""
        yo tu el ella mi mis te amo amor teamo tequiero quiero corazon vida mivida princesa sol luna estrella cielo
        mar flor familia mama papa hermano hermana amigo amiga casa perro gato caballo futbol barcelona barca madrid
        realmadrid atletico sevilla betis valencia boca river america chivas mexico espana argentina colombia chile
        peru jesus dios maria jose juan carlos luis antonio manuel francisco javier miguel pedro alejandro pablo
        carmen ana lucia isabel sofia martina valentina garcia rodriguez gonzalez fernandez lopez martinez sanchez
        perez gomez verano vacaciones invierno primavera otono rojo azul verde negro blanco uno dos tres cuatro
        cinco seis siete ocho nueve diez gracias bonita bonito hermosa linda guapa secreto contrasena mundo playa
        ""","""
        io tu lui lei mio mia ti amo ciao amore tiamo cuore sole luna stella cielo mare fiore famiglia mamma papa
        fratello sorella amico amica casa cane gatto cavallo calcio juventus juve milan inter roma lazio napoli
        forza italia principessa tesoro angelo bambino bambina giuseppe giovanni mario luigi marco alessandro paolo
        giulia francesca chiara sara rossi russo ferrari esposito bianchi romano colombo ricci marino greco estate
        vacanze inverno primavera autunno rosso blu verde nero bianco uno due tre quattro cinque sei sette otto nove
        dieci grazie bella bello segreto vita mondo spiaggia
        ""","""
        ik jij je hij zij wij mijn jou van hou houvanjou wachtwoord hallo liefde schat schatje lieverd zon
        zonneschijn maan ster hemel zee bloem familie mama papa broer zus vriend vriendin huis hond kat paard
        voetbal ajax feyenoord psv amsterdam rotterdam nederland holland oranje jan kees henk johan pieter willem
        sanne daan sem jansen bakker visser smit meijer boer mulder groot bos vos zomer vakantie winter lente herfst
        rood blauw groen zwart wit geel een twee drie vier vijf zes zeven acht negen tien dank geheim leven
        ""","""
        eu tu ele ela meu minha te amo senha ola amor teamo teadoro coracao vida minhavida princesa sol lua estrela
        ceu mar flor familia mae pai irmao irma amigo amiga casa cachorro gato cavalo futebol flamengo corinthians
        palmeiras santos gremio vasco benfica porto sporting brasil portugal jesus deus maria joao jose antonio
        francisco carlos paulo pedro gabriel rafael ana juliana mariana beatriz silva oliveira souza pereira costa
        rodrigues ferreira alves lima gomes saudade verao ferias inverno vermelho azul verde preto branco um dois
        tres quatro cinco seis sete oito nove dez obrigado obrigada linda lindo segredo
        ""","""
        ben sen o biz siz seni beni sevgi ask seviyorum seniseviyorum canim askim hayat hayatim bebegim prenses
        sifre parola merhaba selam gunes ay yildiz deniz cicek aile anne baba kardes abla abi arkadas ev kedi kopek
        at futbol galatasaray fenerbahce besiktas trabzonspor cimbom turkiye istanbul ankara izmir mehmet mustafa
        ahmet ali huseyin hasan ibrahim ismail osman yusuf murat emre fatma ayse emine hatice zeynep elif yilmaz
        kaya demir sahin celik yildirim ozturk aydin yaz tatil kis bahar sonbahar kirmizi mavi yesil siyah beyaz
        bir iki uc dort bes alti yedi sekiz dokuz on tesekkurler gizli
        ""","""
        ja ty on ona my wy moj moja cie kocham kochamcie milosc kochanie skarb sloneczko slonce ksiezyc gwiazda
        niebo morze kwiat rodzina mama tata brat siostra przyjaciel dom pies kot kon pilka legia lech wisla polska
        warszawa krakow piotr krzysztof andrzej tomasz pawel michal marcin jakub adam anna maria katarzyna
        malgorzata agnieszka barbara ewa magdalena nowak kowalski wisniewski wojcik kowalczyk kaminski lewandowski
        zielinski lato wakacje zima wiosna jesien czerwony niebieski zielony czarny bialy jeden dwa trzy cztery
        piec szesc siedem osiem dziewiec dziesiec dziekuje haslo tajne zycie swiat
        """];
    // One on each line.
    internal const string Phrases="""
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
        """;
}
