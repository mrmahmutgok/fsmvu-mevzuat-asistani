using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FsmvuMevzuatAsistani.Services;

public sealed class KvkkMaskContext
{
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string ReplyToAddress { get; set; } = "";
    public bool UseLegacyXxxxx { get; set; } = false;
    public List<string> ExtraSensitiveTerms { get; set; } = new();
}

public sealed class KvkkMaskResult
{
    public string MaskedText { get; set; } = "";
    public Dictionary<string, string> Vault { get; set; } = new();
    public int MaskedItemCount { get; set; }
    public List<string> CategoriesDetected { get; set; } = new();
}

public sealed class PlaceholderGuardResult
{
    public bool IsClean => UnresolvedTokens.Count == 0;
    public List<string> UnresolvedTokens { get; set; } = new();
    public string WarningMessage => IsClean
        ? ""
        : $"Metinde doldurulmamış gizlilik etiketi tespit edildi: {string.Join(", ", UnresolvedTokens)}. Lütfen gerçek değerleri doldurup tekrar deneyin.";
}

/// <summary>
/// Model-free (0 MB local AI/ONNX), deterministic, zero-disk RAM-only KVKK PII masking & unmasking engine.
/// Fixes newline-swallowing regex bugs ([ \t]+ only), enforces TCKN Mod-10/11 & TR IBAN Mod-97 checksums,
/// detects unlabeled lowercase Turkish names via email header cross-injection + Turkish name dictionary,
/// and protects institutional/academic terms ("Fatih Sultan Mehmet Vakıf Üniversitesi", "Bahar yarıyılı",
/// "2 Kasım 2026", "Fatih/İstanbul") from false positives.
/// </summary>
public sealed class KvkkMaskingService
{
    // Ephemeral in-memory vault (NEVER persisted to disk or written to log files)
    private readonly object _vaultLock = new();
    private readonly Dictionary<string, string> _sessionVault = new(StringComparer.Ordinal);

    // Horizontal whitespace ONLY — never \s+ across newlines!
    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled);

    private static readonly Regex PhoneRegex = new(
        @"(?<!\d)(?:(?:\+?90[ \t\-]?|0[ \t\-]?)(?:\(?(?:5\d{2}|2\d{2}|3\d{2}|4\d{2})\)?[ \t\-]?\d{3}[ \t\-]?\d{2}[ \t\-]?\d{2})|5\d{2}[ \t\-]?\d{3}[ \t\-]?\d{2}[ \t\-]?\d{2}|(?:\(?(?:2\d{2}|3\d{2}|4\d{2})\)?[ \t\-]\d{3}[ \t\-]\d{2}[ \t\-]\d{2})|\+[1-9]\d{1,2}[ \t\-]?\(?\d{2,4}\)?(?:[ \t\-]?\d{2,4}){2,3})(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex IbanRegex = new(
        @"\b[A-Z]{2}[0-9]{2}(?:[ \t\-]?[A-Z0-9]{4}){3,6}(?:[ \t\-]?[A-Z0-9]{1,4})?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ElevenDigitRegex = new(
        @"(?<!\d)([1-9](?:[ \t\-]?\d){10})(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex StudentNoRegex = new(
        @"(?<!\d)((?:1[0-9]|2[0-9])\d{7,8})(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex CardRegex = new(
        @"(?<!\d)(?:(?:\d{4}[ \t\-]){3}\d{4}|\d{16})(?!\d)",
        RegexOptions.Compiled);

    // Inline "Display Name <email@domain>" pattern (catches forwarded student names like "Gönderen: Örnek ÖĞRENCİ <ornek.ogrenci@stu.fsm.edu.tr>")
    private static readonly Regex NameBeforeAngleEmailRegex = new(
        @"(?m)(?:^|[ \t:,;])([A-ZÇĞİÖŞÜa-zçğıöşü]{2,22}(?:[ \t]+[A-ZÇĞİÖŞÜa-zçğıöşü]{2,24}(?:-[A-ZÇĞİÖŞÜa-zçğıöşü]{2,24})?){1,2})(?=[ \t]*<[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}>)",
        RegexOptions.Compiled);

    private static readonly Regex PassportRegex = new(
        @"(?i)\b(?:pasaport(?:[ \t]+no)?[ \t]*[:#]?[ \t]*)([A-Z]\d{7,8}|U\d{8})\b",
        RegexOptions.Compiled);

    private static readonly Regex BirthDateRegex = new(
        @"(?i)(doğum[ \t]+tarihi|d\.?t\.?)[ \t]*[:\-]?[ \t]*(\d{1,2}[./\-]\d{1,2}[./\-]\d{4})",
        RegexOptions.Compiled);

    private static readonly Regex AddressRegex = new(
        @"(?i)([^\n,;]{2,45}(?:Mah\.|Mahallesi|Cad\.|Caddesi|Sok\.|Sokağı|Bulv\.|Bulvarı)[^\n]{0,90}(?:No[ \t]*[:.]?[ \t]*\d+[^\n]{0,30})?)",
        RegexOptions.Compiled);

    private static readonly Regex HealthIcdRegex = new(
        @"(?i)(?:\b(?:ICD[\- ]?10[ \t]*[:\-]?[ \t]*)?([A-TV-Z]\d{2}(?:\.\d{1,2})?)\b(?=[ \t]*(?:tanı|rapor|kod|teşhis))|\b(?:HAST|RAPOR|HEK|ENGEL)[\-\/]\d{4}[\-\/]\d{2,8}\b|%\s*(?:[4-9]\d|100)[ \t]*(?:engel(?:li)?|rapor|işgücü[ \t]+kaybı))",
        RegexOptions.Compiled);

    private static readonly Regex BarcodeRegex = new(
        @"(?i)\b(?:barkod(?:[ \t]+no)?|belge[ \t]+doğrulama(?:[ \t]+kodu)?|e-devlet[ \t]+kodu)[ \t]*[:#\-]?[ \t]*([A-Z0-9\-]{8,24})\b",
        RegexOptions.Compiled);

    private static readonly Regex PasswordRegex = new(
        @"(?i)\b(?:şifre|parola|pin|tek[ \t]+kullanımlık[ \t]+kod|doğrulama[ \t]+kodu)[ \t]*[:=\-]?[ \t]*([^\s,;]{4,32})",
        RegexOptions.Compiled);

    // Explicitly anchored label name pattern: STRICTLY horizontal spaces [ \t]+ so '\n' is NEVER swallowed! Supports 2-3 words, '=' separator & email headers (From/Kimden/Gönderen/To/Kime).
    private static readonly Regex LabeledNameRegex = new(
        @"(?m)^([ \t]*(?:Ad[ıi]?[ \t]+Soyad[ıi]?|Öğrenci[ \t]+Ad[ıi]?|Ad[ıi]?m|İsmim|Gönderen|Kimden|From|Kime|To|Sayın)[ \t]*[:=\-]?[ \t]+)([A-ZÇĞİÖŞÜa-zçğıöşü]{2,22}(?:[ \t]+[A-ZÇĞİÖŞÜa-zçğıöşü]{2,24}(?:-[A-ZÇĞİÖŞÜa-zçğıöşü]{2,24})?){1,2})(?=[ \t]*(?:$|[,.;:!?\r\n\(\[<]|\d))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Inline natural Turkish intro anchor ("Merhaba ben Semanur yıldız 2340022025..." or 3-word "Adım Furkan Emir Mutlu") — strictly [ \t]+
    private static readonly Regex NaturalIntroNameRegex = new(
        @"(?i)\b(ben|adım|adim|ismim|öğrenciniz|ogrenciniz)[ \t]*[:=\-]?[ \t]+([A-ZÇĞİÖŞÜa-zçğıöşü]{2,22}(?:[ \t]+[A-ZÇĞİÖŞÜa-zçğıöşü]{2,22})?)[ \t]+([A-ZÇĞİÖŞÜa-zçğıöşü]{2,24}(?:-[A-ZÇĞİÖŞÜa-zçğıöşü]{2,24})?)(?=[ \t]*(?:$|[,.;:!?\r\n\(\[<]|\d|(?:çocuk|hukuk|psikoloji|mimarlık|mühendislik|bölüm|program|fakülte|ön|lisans|yüksek|doktora|hazırlık|sınıf|öğrenci|numaralı)))",
        RegexOptions.Compiled);

    // Adjacent student number anchor ("Semanur yıldız 2340022025" or "Mehmet Ali Yılmaz (2024123456)")
    private static readonly Regex AdjacentStudentIdNameRegex = new(
        @"\b([A-ZÇĞİÖŞÜa-zçğıöşü]{2,22}(?:[ \t]+[A-ZÇĞİÖŞÜa-zçğıöşü]{2,22})?)[ \t]+([A-ZÇĞİÖŞÜa-zçğıöşü]{2,24}(?:-[A-ZÇĞİÖŞÜa-zçğıöşü]{2,24})?)(?=[ \t]*[\(\-–:=]?[ \t]*(?:\[OGRENCI_NO(?:_\d+)?\]|\[TC_KIMLIK(?:_\d+)?\]|(?:1[0-9]|2[0-9])\d{7,8}))",
        RegexOptions.Compiled);

    // Petition / sign-off name line ("Ahmet YILMAZ\nT.C. Kimlik No:" or "Mehmet Ali KAYA-DEMİR") — strictly [ \t]+!
    private static readonly Regex StandaloneUpperSurnameLineRegex = new(
        @"(?m)^[ \t]*([A-ZÇĞİÖŞÜ][a-zçğıöşü]{1,20}(?:[ \t]+[A-ZÇĞİÖŞÜ][a-zçğıöşü]{1,20})?)[ \t]+([A-ZÇĞİÖŞÜ]{2,22}(?:-[A-ZÇĞİÖŞÜ]{2,22})?)[ \t]*$",
        RegexOptions.Compiled);

    private static readonly Regex OutboundPlaceholderRegex = new(
        @"\[(?:AD_SOYAD|TC_KIMLIK|KIMLIK_NO|YABANCI_KIMLIK|OGRENCI_NO|TELEFON|EPOSTA|IBAN|KART_NO|PASAPORT|DOGUM_TARIHI|ADRES|SAGLIK_VERISI|BARKOD|BELGE_NO|SIFRE|TARİH|TARIH|OZEL_VERI)(?:_\d+)?\]|\bXXXXX\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Institutional, academic, geographic & non-name tokens that MUST NEVER be masked as person names.
    // IMPORTANT: Common Turkish given names (mehmet, fatih, sultan, bahar, eylul, baris, berat, nisan, mayis, haziran, ekim, kasim)
    // are intentionally EXCLUDED here so real students ("Mehmet YILMAZ", "Fatih Demir", "Barış Kaya") ARE masked!
    // Institutional/calendar phrases ("Fatih Sultan Mehmet", "Bahar Yarıyılı", "2 Kasım 2026", "Fatih/İstanbul")
    // are protected by WhitelistPhrases + day-number prefix + AcademicSuffixVetoes below.
    private static readonly HashSet<string> WhitelistWords = new(StringComparer.Ordinal)
    {
        "vakif", "universitesi", "universite", "fsmvu",
        "guz", "yaz", "yariyili", "yariyilinda", "yariyil", "donemi", "doneminde", "donem",
        "ocak", "subat", "mart", "temmuz", "agustos", "aralik",
        "topkapi", "halic", "uskudar", "beyoglu", "atika", "valide", "kandilli", "gulhane", "istanbul", "ankara",
        "ogrenci", "isleri", "direktorlugu", "fakultesi", "enstitusu", "yuksekokulu", "bolumu", "programi",
        "yonetmeligi", "yonergesi", "esaslari", "kilavuzu", "takvimi", "karari", "kanunu", "tebligi",
        "sinav", "sinavi", "sinavlari", "butunleme", "mazeret", "final", "vize", "burs", "bursu", "burslari",
        "basari", "devlet", "okul", "okulu", "egitim", "ogretim", "lisans", "onlisans", "lisansustu", "doktora",
        "hazirlik", "diploma", "mezuniyet", "yatay", "dikey", "gecis", "kayit", "dondurma", "azami", "sure",
        "senato", "kurulu", "dekanligi", "rektorlugu", "baskanligi", "mudurlugu", "hukuk", "mimarlik", "muhendislik",
        "merhaba", "selam", "iyi", "gunler", "kolay", "gelsin", "tesekkur", "ederim", "saygilarimla", "bilgilerinize",
        "cocuk", "gelisimi", "turkce", "ingilizce", "arapca", "tarih", "psikoloji", "iktisat", "isletme",
        "kimlik", "numara", "numarasi", "telefon", "eposta", "adres", "iban", "belge", "rapor", "dilekce",
        "resmi", "gazete", "yok", "osym", "yks", "dgs", "kpss", "ales", "yds", "tumer", "uzem", "erasmus",
        "engelsiz"
    };

    // Multi-word protected phrases (folded Turkish)
    private static readonly string[] WhitelistPhrases =
    {
        "fatih sultan mehmet",
        "fatih sultan",
        "sultan mehmet",
        "mehmet vakif",
        "bahar yariyili",
        "bahar donemi",
        "bahar okulu",
        "guz yariyili",
        "guz donemi",
        "yaz okulu",
        "yaz ogretimi",
        "akademik basari",
        "fatih istanbul",
        "fatih yerleskesi",
        "fatih kampusu",
        "fatih ilcesi",
        "ogrenci isleri",
        "devlet vakif"
    };

    // Words immediately following a candidate name that veto person-name masking (academic/institutional/place/date context)
    private static readonly HashSet<string> AcademicSuffixVetoes = new(StringComparer.Ordinal)
    {
        "yariyili", "yariyilinda", "yariyil", "donemi", "doneminde", "donem",
        "universitesi", "fakultesi", "enstitusu", "bolumu", "yuksekokulu", "okulu",
        "yonetmeligi", "yonergesi", "takvimi", "sinavi", "sinavlari", "bursu",
        "istanbul", "ilcesi", "mahallesi", "kampusu", "yerleskesi", "vakif", "vakfi", "kanunu",
        "ayi", "ayinda", "gunu", "tarihinde", "2024", "2025", "2026", "2027", "2028"
    };

    // Compact built-in Turkish given-name dictionary (folded ASCII, 0 MB footprint)
    private static readonly HashSet<string> TurkishFirstNames = new(StringComparer.Ordinal)
    {
        "abdul", "abdullah", "abdurrahman", "adem", "adnan", "ahmet", "akif", "aleyna", "ali", "alican",
        "alper", "alperen", "altay", "anil", "arda", "arif", "arzu", "asli", "aslihan", "asuman",
        "atacan", "atakan", "aybike", "ayca", "aydan", "aydin", "aylin", "aynur", "ayse", "aysegul",
        "aysel", "aysen", "aysenur", "aysu", "aysun", "azra", "bahadir", "bahar", "banu", "barbaros", "baris", "basak",
        "batuhan", "bedirhan", "begum", "bekir", "belgin", "belinay", "bengisu", "berat", "berfin", "beril", "berk",
        "berkan", "berkay", "berke", "berna", "berrak", "berre", "beste", "betul", "beyza", "beyzanur",
        "bilal", "bilge", "birol", "bora", "bugra", "buket", "burak", "burcin", "burcu", "burhan",
        "buse", "busra", "cafer", "cagatay", "cagla", "caglar", "cagri", "can", "canan", "caner",
        "cansu", "celal", "celil", "cem", "cemal", "cemil", "cemre", "cengiz", "cenk", "ceren",
        "cevdet", "ceyda", "ceylan", "cihan", "cihat", "cilem", "coskun", "cumhur", "damla", "davut",
        "defne", "demet", "demir", "deniz", "derya", "devrim", "dicle", "didem", "dilara", "dilay",
        "dilek", "dogan", "dogukan", "doruk", "duygu", "ebrar", "ebru", "ece", "ecem", "ecrin",
        "eda", "edanur", "efe", "ege", "egemen", "ekrem", "ela", "elcin", "elif", "elifnur",
        "elmas", "emine", "emir", "emirhan", "emrah", "emre", "emrullah", "ender", "enes", "engin",
        "enis", "ensar", "eray", "ercan", "erdal", "erdem", "erdinc", "erdogan", "eren", "ergun",
        "erhan", "erkan", "erol", "ersin", "ertan", "ertugrul", "eslem", "esma", "esmanur", "esra",
        "eylul", "eyup", "eyyup", "ezgi", "fadime", "fahrettin", "fahri", "faruk", "fatih", "fatma", "fatmanur",
        "ferda", "ferdi", "ferhat", "feride", "ferit", "fethi", "fevzi", "feyza", "feyzanur", "firat",
        "fidan", "fikret", "filiz", "fuat", "fulya", "funda", "furkan", "gamze", "gaye", "gizem",
        "gokce", "gokhan", "goksel", "goksu", "goktug", "gonca", "gonul", "gozde", "gul", "gulay",
        "gulbahar", "gulcan", "gulcin", "gulen", "guler", "gulistan", "gulizar", "gulnaz", "gulnur", "gulsah",
        "gulsen", "gulsum", "gulten", "gunay", "gunes", "guney", "gurkan", "guven", "habibe", "hacer",
        "haci", "hadise", "hafize", "hakan", "hakki", "haldun", "hale", "halil", "halime", "halis",
        "halit", "haluk", "hamdi", "hamit", "hamza", "handan", "hande", "hanife", "harun", "hasan",
        "hasret", "hatice", "havva", "haydar", "hayri", "hayriye", "hayrunnisa", "hazal", "hazan", "helin",
        "hikmet", "hilal", "hilmi", "hira", "hiranur", "hulya", "humeyra", "hurrem", "husamettin", "huseyin",
        "husna", "husnu", "ibrahim", "idil", "idris", "ihsan", "ikra", "ilayda", "ilhan", "ilkan",
        "ilker", "ilknur", "ilyas", "imran", "inci", "ipek", "irem", "irfan", "isa", "ishak",
        "iskender", "islam", "ismail", "ismet", "izzet", "jale", "kaan", "kadir", "kadri", "kadriye",
        "kagan", "kamil", "kamile", "kaya", "kazim", "kemal", "kenan", "kerem", "kerim", "kerime",
        "kevser", "kivan", "kivanc", "koray", "korhan", "korkut", "kubra", "kudret", "kursat", "kutay",
        "lale", "latif", "latife", "leman", "levent", "leyla", "lokman", "lutfi", "lutfiye", "mahir",
        "mahmut", "makbule", "malik", "mansur", "medine", "mehmet", "mehtap", "melda", "melek", "melih", "meliha",
        "melike", "melis", "melisa", "meltem", "memduh", "menderes", "menekse", "meric", "merih", "mert",
        "mertcan", "merve", "meryem", "mesude", "mesut", "mete", "metehan", "metin", "mevlut", "mine",
        "mirac", "miray", "mithat", "muammer", "mucahit", "muge", "muhammed", "muhammet", "muharrem", "muhittin",
        "muhsin", "mukaddes", "mukerrem", "munir", "murat", "mursel", "musa", "mustafa", "mutlu", "muzaffer",
        "naci", "naciye", "nadir", "nadire", "nagehan", "nahit", "nail", "naime", "nalan", "namik",
        "naz", "nazan", "nazif", "nazife", "nazim", "nazli", "nazlican", "nazmi", "nazmiye", "nebahat",
        "nebi", "necat", "necati", "necdet", "necip", "necla", "necmettin", "necmi", "necmiye", "nedim",
        "nefis", "nefise", "nehir", "neriman", "nermin", "nesibe", "neslihan", "nesrin", "neval", "nevin",
        "nevzat", "neyzen", "nezahat", "nezih", "neziha", "nida", "nihal", "nihan", "nihat", "nil",
        "nilay", "nilgun", "nilufer", "nimet", "nisa", "nisanur", "niyazi", "nuh", "nuket", "nur",
        "nuran", "nuray", "nurcan", "nurdan", "nurettin", "nurgul", "nurhan", "nuri", "nuriye", "nursel",
        "nurseli", "nursena", "nurten", "ogulcan", "oguz", "oguzhan", "okan", "oktay", "olcay", "omer",
        "omur", "onal", "onder", "onur", "orhan", "orkun", "osman", "oya", "ozan", "ozcan",
        "ozden", "ozer", "ozge", "ozgur", "ozkan", "ozlem", "oznur", "pakize", "pelin", "pelinsu",
        "perihan", "pervin", "petek", "pinar", "polat", "poyraz", "rabia", "rafet", "ragip", "rahim",
        "rahime", "rahmi", "ramazan", "rana", "rasim", "rasit", "rauf", "ravza", "recep", "refik",
        "refika", "reha", "remzi", "remziye", "resat", "resit", "resul", "reyhan", "riza", "ridvan",
        "rukiye", "rumeysa", "ruveyda", "ruya", "saadet", "sabahattin", "sabiha", "sabri", "sabriye", "sadettin",
        "sadi", "sadik", "sadiye", "safa", "safiye", "sahin", "sait", "sakir", "salih", "saliha",
        "salim", "samet", "sami", "samiye", "sanem", "saniye", "sarp", "savas", "sebahattin", "sebnem",
        "secil", "seda", "sedanur", "sedat", "sedef", "sefa", "sefer", "seher", "selahattin", "selami",
        "selcan", "selcuk", "selda", "selen", "selim", "selin", "selinay", "selma", "selman", "selva",
        "selver", "selvi", "sema", "semanur", "semih", "semiha", "semra", "sena", "senanur", "senay",
        "senem", "sengul", "senol", "serap", "sercan", "serdal", "serdar", "seref", "seren", "serenay",
        "serhat", "serife", "serkan", "sermin", "serpil", "serra", "sertac", "servet", "sevcan", "sevda",
        "sevde", "sevgi", "sevil", "sevilay", "sevim", "sevinc", "sevval", "seyfettin", "seyfi", "seyfullah",
        "seyhan", "seyit", "seyma", "seymanur", "seyran", "seza", "sezai", "sezen", "sezer", "sezgin",
        "sibel", "sidika", "sila", "simay", "simge", "sinan", "sinem", "sirin", "sonay", "soner",
        "songul", "su", "suat", "suayip", "sude", "sudenaz", "sudenur", "suha", "sukran", "sukru",
        "sukruye", "sule", "suleyman", "sultan", "sumeyra", "sumeyye", "suna", "sunay", "suzan", "taha", "tahir",
        "tahsin", "talat", "talha", "tamer", "taner", "tanju", "tarik", "tarkan", "tayfun", "taylan",
        "tayyip", "tekin", "temel", "tevfik", "timucin", "timur", "tolga", "tolgahan", "toprak", "tuba",
        "tugba", "tugce", "tugra", "tugay", "tuna", "tunahan", "tunc", "tuncay", "turan", "turgay",
        "turgut", "turhan", "turkan", "turker", "ufuk", "ugur", "ugurcan", "ulku", "ulvi", "ulviye",
        "umit", "ummu", "ummugulsum", "ummuhan", "umran", "umut", "unal", "unsal", "unver", "utku",
        "uveys", "uygar", "uzay", "vahap", "vahide", "vahit", "vedat", "vefa", "vehbi", "veli",
        "veysel", "veysi", "vildan", "volkan", "yagiz", "yagmur", "yahya", "yakup", "yalcin", "yaman",
        "yaren", "yasar", "yasemin", "yasin", "yavuz", "yekta", "yelda", "yeliz", "yesim", "yeter",
        "yigit", "yigitcan", "yildirim", "yildiz", "yilmaz", "yonca", "yuksel", "yunus", "yusuf", "yusra",
        "zafer", "zahide", "zahit", "zehra", "zekeriya", "zeki", "zekiye", "zeliha", "zerrin", "zeycan",
        "zeynel", "zeynep", "zeynur", "zihni", "ziya", "zuhal", "zuhre", "zulal", "zuleyha", "zulfikar",
        "zulfiye", "zumra", "zumrut"
    };

    private static readonly HashSet<string> TurkishSurnames = new(StringComparer.Ordinal)
    {
        "yilmaz", "kaya", "demir", "celik", "sahin", "yildiz", "yildirim", "ozturk", "aydin", "ozdemir",
        "arslan", "dogan", "kilic", "aslan", "cetin", "kara", "koc", "kurt", "ozkan", "simsek",
        "polat", "ozcan", "korkmaz", "cakir", "erdogan", "yavuz", "can", "acar", "sen", "aksoy",
        "guler", "yalcin", "gunes", "bozkurt", "bulut", "keskin", "unal", "turan", "gul", "avci",
        "isik", "kaplan", "coskun", "sari", "karaca", "kose", "yuksel", "ates", "akbas", "akpinar",
        "aktas", "ak", "akbulut", "akca", "akcay", "akdag", "akdeniz", "akdogan", "akgul", "akgun",
        "akin", "akinci", "akkaya", "akkoc", "akkoyun", "akkus", "akman", "aksu", "akturk", "akyol",
        "akyuz", "al", "albayrak", "alici", "alkan", "altay", "altin", "altintas", "altun", "altuntas",
        "arikan", "arici", "ari", "armagan", "ata", "atabey", "atalay", "ataman", "atas", "atasoy",
        "atay", "atilla", "ay", "ayaz", "aydemir", "aydogan", "aygun", "ayhan", "aykut", "aytekin",
        "ayvaz", "babacan", "bagci", "bakir", "bal", "balci", "balkan", "barut", "bas", "basak",
        "basar", "basaran", "baskan", "batur", "bayar", "bayindir", "bayrak", "bayraktar", "bayram", "bektas",
        "belen", "berber", "bicer", "bilge", "bilgin", "bilgic", "bilici", "bingol", "birinci", "bolat",
        "boz", "bozdag", "bozdogan", "bozkaya", "bozoglu", "budak", "buyuk", "cabuk", "caglar", "cagri",
        "cakici", "cakmak", "calik", "calis", "caliskan", "cam", "cambaz", "canbaz", "candan", "caner",
        "canli", "canpolat", "capan", "capraz", "cavdar", "cavus", "cavusoglu", "cay", "cayir", "cekic",
        "celeb", "celebi", "celen", "celikel", "celikkol", "celikoglu", "cengiz", "ceran", "cetinkaya", "cetiner",
        "cevik", "ceyhan", "ceylan", "cicek", "ciftci", "cilingir", "cinar", "cinkaya", "cirak", "citak",
        "civan", "coban", "colak", "comert", "coruh", "daban", "dag", "dagdelen", "dagdeviren", "dagli",
        "dal", "dalkilic", "damar", "danisman", "davutoglu", "dede", "deger", "deli", "demiral", "demirbas",
        "demirci", "demircan", "demirel", "demirhan", "demirkol", "demiroglu", "demirtas", "deniz", "dereli", "derin",
        "dervisoglu", "devrim", "dikici", "dikmen", "dil", "dilber", "dilek", "dilmac", "dinc", "dincer",
        "dirik", "disli", "doganay", "doganci", "dogru", "dogruyol", "dokuz", "donmez", "doru", "duman",
        "dumlupinar", "durak", "dural", "duran", "durdu", "durgun", "durmaz", "durmus", "dursun", "duygu",
        "duzgun", "efe", "egilmez", "ekici", "ekin", "ekinci", "ekiz", "ekmekci", "eksi", "elci",
        "elmas", "emektar", "emin", "emir", "emre", "engin", "er", "eralp", "erarslan", "eray",
        "erbas", "ercan", "erdal", "erdem", "erdemir", "erden", "erdinc", "erdogdu", "eren", "ergin",
        "ergul", "ergun", "erhan", "erik", "erkan", "erkoc", "erman", "erol", "eroz", "ersoy",
        "ersoz", "ertan", "ertas", "ertekin", "ertem", "erturk", "erzurumlu", "es", "esen", "eski",
        "esmer", "evci", "evren", "eyuboglu", "fidan", "firat", "gedik", "genc", "gencer", "gencturk",
        "gezer", "girgin", "gok", "gokalp", "gokce", "gokcek", "gokcen", "gokdag", "gokdemir", "gokhan",
        "gokmen", "goksu", "goktas", "goktepe", "gokturk", "gonen", "gonul", "gormez", "goz", "gozubuyuk",
        "guclu", "gulbay", "gulcan", "guldal", "gulen", "gulerce", "gullu", "gulmez", "gulsoy", "gultekin",
        "gumus", "gun", "gunal", "gunay", "gunaydin", "gundogdu", "gunduz", "guner", "guneri", "guney",
        "gungor", "gur", "gurbuz", "gurcan", "gurel", "gurgen", "gurkan", "gurler", "gurocak", "gursoy",
        "guven", "guvenc", "guzel", "hacioglu", "halici", "hamzaoglu", "han", "hanci", "harmanci", "has",
        "hatipoglu", "hazar", "hekimoglu", "helvaci", "hizal", "hocaoglu", "hosgor", "ibis", "ibrahimoglu", "icli",
        "ilgaz", "ilhan", "ilik", "ilker", "imamoglu", "inan", "inanc", "ince", "inceoglu", "inci",
        "ipek", "irmak", "isiklar", "isikli", "islamoglu", "ismailoglu", "ispir", "kaba", "kabakci", "kacar",
        "kadioglu", "kadir", "kahraman", "kahveci", "kahya", "kalay", "kalayci", "kale", "kaleli", "kalkan",
        "kalmaz", "kamar", "kambur", "kamil", "kan", "kanat", "kanbur", "kandemir", "kanli", "kantar",
        "kapici", "kar", "karaagac", "karaaslan", "karabag", "karabas", "karabacak", "karabey", "karabulut", "karacan",
        "karadag", "karademir", "karadeniz", "karaduman", "karagoz", "karagul", "karahan", "karakaya", "karakoc", "karakurt",
        "karakus", "karaman", "karamustafa", "karan", "karaoglu", "karapinar", "karaslan", "karasu", "karatas", "karatepe",
        "karayel", "kargi", "karpuz", "karsli", "kartal", "kasap", "kasikci", "katirci", "kavak", "kavakli",
        "kaval", "kayabas", "kayacan", "kayahan", "kayali", "kaygusuz", "kayikci", "kayis", "kaymak", "kaymaz",
        "kaynar", "kazan", "kazanci", "keci", "keklik", "keles", "kemer", "kender", "kepenek", "kerimoglu",
        "keser", "kesici", "kesim", "keskinkilic", "keyif", "kibar", "kilicarslan", "kilicaslan", "kilinc", "kinali",
        "kiran", "kiraz", "kirbiyik", "kirik", "kiris", "kirli", "kirmizi", "kisa", "kisacik", "kizil",
        "kizilay", "kizilkaya", "kizilirmak", "kiziltas", "koca", "kocabas", "kocak", "kocakaya", "kocaman", "kocaoglu",
        "kocaturk", "kocer", "kocyigit", "kok", "koklu", "koksal", "kol", "kolcu",
        "kolukisa", "komur", "komurcu", "konak", "konuk", "koparan", "koprulu", "kor", "koral", "korkut",
        "koroglu", "koruk", "koseoglu", "kosar", "kosker", "koyuncu", "kozan", "kubat", "kucuk", "kucukay",
        "kula", "kulak", "kilicoglu", "kum", "kumru", "kunt", "kural", "kuran", "kurkcu", "kursun",
        "kurtaran", "kurtoglu", "kurtulus", "kuru", "kurucay", "kus", "kuscu", "kutlu", "kutluay", "kutsal",
        "kuzu", "kuzucu", "maden", "malkoc", "manav", "marangoz", "mavi", "mavioglu", "mayda",
        "memis", "menderes", "mengi", "menekse", "mercimek", "mercan", "meric", "mert", "mertoglu", "meseci",
        "mete", "metin", "mevlevi", "misirli", "mor", "moral", "mutlu", "mutluer", "nacar", "nacak",
        "nadir", "nalbant", "nalci", "nar", "narin", "nas", "nayir", "naz", "nazli", "nebati",
        "nebioglu", "nemli", "neseli", "niyazi", "nizam", "nur", "ocak", "odabas", "odabasi", "oduncu",
        "ogul", "ogun", "ogut", "oguz", "oguzhan", "ok", "okcu", "oksuz", "oktay", "okumus",
        "okur", "okutan", "olcay", "olgun", "olmez", "omeroglu", "omur", "on", "onal", "onan",
        "onar", "onay", "onbasi", "oncel", "oncu", "onder", "onel", "oner", "ongun", "onkol",
        "onur", "oral", "oran", "orhan", "orman", "oruc", "osmanoglu", "otlu", "oymak", "oz",
        "ozalp", "ozan", "ozata", "ozay", "ozaydin", "ozbag", "ozbek", "ozbey", "ozbilgin", "ozbudak",
        "ozcaglar", "ozcakir", "ozcelik", "ozcetin", "ozcinar", "ozdag", "ozdal", "ozdem", "ozden", "ozdil",
        "ozdilek", "ozdogan", "ozel", "ozen", "ozenc", "ozer", "ozeren", "ozgan", "ozgen", "ozgenc",
        "ozgul", "ozgun", "ozgur", "ozhan", "ozil", "ozisik", "ozkara", "ozkaya", "ozkilic", "ozkoc",
        "ozkok", "ozkul", "ozkurt", "ozler", "ozlu", "ozmen", "oznar", "ozoglu", "ozpinar", "ozpolat",
        "ozsari", "ozsen", "ozsoy", "ozsut", "oztas", "oztekin", "oztemel", "oztun", "oztunc", "ozturan",
        "ozulus", "ozyildiz", "ozyurek", "pala", "palabiyik", "pamuk", "parlak", "parlar", "pazar", "pek",
        "pekcan", "pekdemir", "peker", "pekgoz", "pekin", "peksen", "pektas", "pelen", "percin", "pehlivan",
        "pinar", "pinarbasi", "pir", "piri", "pirincci", "piskin", "polatci", "polatoglu", "poyraz", "pusat",
        "ramazanoglu", "recepoglu", "resuloglu", "saatci", "sabanci", "sacli", "sadak", "sadi", "sadik", "sadikoglu",
        "sag", "sagir", "saglam", "saglik", "sahan", "sahbaz", "sahiner", "sahinkaya", "sahinler", "sahinoglu",
        "saka", "sakar", "sakarya", "sakir", "sal", "salci", "salihoglu", "salim", "salman", "sam",
        "saman", "samanci", "samur", "san", "sancak", "sancaktar", "sancar", "sanli", "sanver", "sapmaz",
        "sarac", "saracoglu", "saral", "sariaydin", "sariboga", "sarica", "sarican", "saridag", "sarigol", "sarigul",
        "sarihan", "sarikaya", "sarikoc", "sarioglu", "saritas", "sariyer", "sarp", "sasmaz", "satici", "satilmis",
        "satir", "sav", "savas", "savasci", "savran", "say", "sayan", "sayar", "saydam", "saygi",
        "saygili", "saygin", "sayilgan", "sayin", "saylan", "sayman", "secen", "secer", "seckin", "sedef",
        "sefer", "seferoglu", "sek", "seker", "sekerci", "sekmen", "sel", "selamet", "selcuk", "selim",
        "selimoglu", "selvi", "semer", "semerci", "semiz", "senel", "sener", "sengul", "senol", "senoz",
        "sensoy", "senturk", "senyurt", "senyuz", "sepetci", "serbest", "serce", "serdar", "serdaroglu", "seref",
        "serin", "sert", "sertel", "sertkaya", "sertoglu", "server", "sesli", "sev", "sevdi", "seven",
        "sever", "sevim", "sevimli", "sevinc", "sevincli", "sevinir", "seyhan", "seyitoglu", "seyrek", "sezen",
        "sezer", "sezgin", "siddik", "sila", "silah", "simitci", "sinan", "sinanoglu", "sinir", "sipahi",
        "sir", "sira", "sirin", "sirma", "sivri", "siyah", "sofu", "sofuoglu", "soguk", "sogut",
        "solak", "solmaz", "somuncu", "son", "soner", "sonmez", "sonmezocak", "soran", "sorgun", "soy",
        "soyak", "soyal", "soycan", "soydan", "soydemir", "soyer", "soykan", "soylu", "soysal", "soytekin",
        "soyturk", "sozer", "sozeri", "sozlu", "sozmen", "su", "subasi", "suc", "suer", "sucu",
        "sulak", "suleymanoglu", "sulu", "sumbul", "sun", "suna", "sunal", "sunar", "sunay", "sungur",
        "sunnetci", "sur", "surucu", "surmeli", "susam", "sutcu", "suvari", "tabak", "taban", "tac",
        "tacir", "tag", "taha", "tahir", "tahiroglu", "takin", "takmaz", "talas", "talay", "talha",
        "tam", "tamer", "tan", "taner", "tani", "tanik", "tanir", "tanis", "tanman", "tanri",
        "tanrikulu", "tanriover", "tanriverdi", "tanyel", "tanyeri", "tapan", "tarakci", "tarhan", "tari", "tarik",
        "tarim", "tarlan", "tas", "tasan", "tasar", "tasbas", "tasbasi", "tasci", "tascilar", "tasdelen",
        "tasdemir", "tasgin", "tashan", "taskin", "taskiran", "tasli", "taspinar", "tastan", "tat", "tatar",
        "tatli", "tatlidil", "tatlisoz", "tatoglu", "tav", "tavan", "tavli", "tavsan", "tavukcu", "tay",
        "tayar", "tayfur", "taylan", "taymaz", "tayyar", "tazegul", "teber", "teke", "tekeli", "teker",
        "tekin", "tekinay", "tekindag", "tekiner", "tekinsoy", "tekir", "tekmen", "tekneci", "teksan", "teksoz",
        "tel", "telci", "temel", "temiz", "temizel", "temizer", "temizkan", "temur", "tengiz", "tepe",
        "tepecik", "tepegöz", "tepegoz", "tepekoy", "tepeli", "tercan", "terlik", "terzi", "terzioglu", "tesbihci",
        "tetik", "tevfik", "tezel", "tezer", "tezgelen", "tigli", "tilki", "timur", "timurcin", "tinaz",
        "tipi", "tirpan", "tiryaki", "titiz", "tok", "tokat", "tokatli", "tokay", "toker", "tokgoz",
        "toklu", "tokmak", "toksoz", "toktas", "tokur", "tolga", "tolon", "tomak", "toman", "tombak",
        "tombul", "tomruk", "tonbul", "top", "topac", "topal", "topalak", "topaloglu", "topbas", "topcu",
        "topcuoglu", "topkaya", "toplu", "topoglu", "toprak", "toprakci", "topsakal", "toptas", "topuz", "tor",
        "toraman", "torlak", "toros", "torun", "tosun", "tosunoglu", "toy", "toylar", "toz", "tozan",
        "tozlu", "tufan", "tufekci", "tug", "tugay", "tugcu", "tuglu", "tugrul", "tul", "tulay",
        "tulgar", "tulpar", "tulu", "tum", "tuman", "tumen", "tumer", "tuna", "tunali", "tunc",
        "tunca", "tuncal", "tuncay", "tuncdemir", "tuncel", "tuncer", "tuncok", "tuncsoy", "tunga", "tunik",
        "tur", "tural", "turanli", "turay", "turcan", "turfan", "turgay", "turgut", "turhan", "turk",
        "turkan", "turkay", "turkcan", "turkdogan", "turkel", "turkeli", "turker", "turkes", "turkkan", "turkmen",
        "turkmenoglu", "turkoglu", "turkoz", "turksoy", "turkyilmaz", "turna", "tursun", "turunc", "tut", "tutak",
        "tutar", "tuten", "tutkan", "tutku", "tutuncu", "tuz", "tuzcu", "tuzer", "tuzla", "tuzlu",
        "ucar", "ucak", "ucan", "ucel", "ucgul", "uckan", "uckun", "ucok", "ucuncu", "ufuk",
        "ugur", "ugurlu", "uguroglu", "uguz", "ulak", "ulan", "ulas", "ulay", "ulgen", "ulker",
        "ulku", "ulu", "uluagac", "ulubas", "ulubay", "uluc", "ulucay", "uludag", "uluer", "ulug",
        "uluhan", "ulukan", "ulukaya", "uluman", "ulupinar", "ulus", "ulusal", "ulusan", "ulusoy", "ulutas",
        "uluturk", "ulvi", "umar", "umay", "umit", "umman", "umut", "umutlu", "un", "unaldi",
        "unalan", "unalmis", "unan", "unat", "unay", "uncu", "under", "unel", "uner", "ungor",
        "unlu", "unluer", "unlukaya", "unluoglu", "unlusoy", "unluturk", "unsal", "unsalan", "unsoy", "unur",
        "unver", "unverdi", "unveren", "ural", "uran", "uras", "uraz", "urfa", "urfali", "urgan",
        "urkan", "urlu", "uruk", "urun", "usal", "usanmaz", "uslu", "usluer", "usman", "usta",
        "ustabas", "ustabasi", "ustaoglu", "ustun", "ustundag", "ustunel", "ustuner", "ustunkaya", "ustunsoy", "utku",
        "uyan", "uyanik", "uyar", "uygun", "uygur", "uykan", "uysal", "uz", "uzak", "uzay",
        "uzel", "uzen", "uzer", "uzman", "uzulmez", "uzum", "uzumcu", "uzun", "uzunal", "uzunboy",
        "uzunca", "uzuner", "uzunkaya", "uzunlar", "uzunoglu", "uzunoz", "uzuntas", "vahit", "vakit", "var",
        "varan", "vardar", "vargun", "varli", "varlik", "varol", "vatan", "vatansever", "veli", "velioglu",
        "verdi", "verim", "veysel", "vicdan", "vural", "vurgun", "vurun", "yaban", "yabanci", "yag",
        "yagbasan", "yagci", "yagcioglu", "yagiz", "yagli", "yagmur", "yahsi", "yahya", "yahyaoglu", "yaka",
        "yakar", "yakici", "yakin", "yakisik", "yakisir", "yakup", "yakupoglu", "yakut", "yal", "yala",
        "yalaz", "yalcin", "yalciner", "yalcinkaya", "yaldir", "yalin", "yaliniz", "yalman", "yalniz", "yamac",
        "yamak", "yaman", "yamaner", "yamanoglu", "yamuk", "yan", "yanar", "yanardag", "yanat", "yanik",
        "yanikoglu", "yanilmaz", "yanmaz", "yap", "yapar", "yapici", "yapicioglu", "yaprak", "yar", "yara",
        "yarali", "yarar", "yaray", "yarbas", "yardim", "yardimci", "yaren", "yargan", "yargi", "yarim",
        "yarimca", "yarimkaya", "yaris", "yarkin", "yarmaci", "yas", "yasa", "yasar", "yasaroglu", "yasayan",
        "yasdi", "yasemin", "yasin", "yasli", "yastik", "yat", "yatan", "yatkin", "yatmaz", "yavas",
        "yavasca", "yavasoglu", "yaver", "yavuz", "yavuzaslan", "yavuzcan", "yavuzer", "yavuzoglu", "yavuzturk", "yay",
        "yaya", "yayci", "yayik", "yayin", "yayla", "yaylaci", "yaylali", "yayli", "yaz", "yazan",
        "yazar", "yazgan", "yazici", "yazicioglu", "yazir", "yazkan", "yazli", "yazlik", "yazmaci", "yazman",
        "yegen", "yegenoglu", "yek", "yekta", "yel", "yelda", "yele", "yeler", "yelken", "yelkenci",
        "yelli", "yemek", "yemen", "yemenici", "yemez", "yemis", "yemisci", "yen", "yener", "yenerer",
        "yeneroglu", "yenge", "yengi", "yeni", "yeniay", "yenice", "yeniceri", "yenici", "yenidogan", "yenigul",
        "yenigun", "yenihan", "yenikoy", "yenilmez", "yenipinar", "yenisey", "yeniturk", "yer", "yerci", "yerel",
        "yergin", "yerli", "yerlikaya", "yesil", "yesilay", "yesilbas", "yesilcimen", "yesildag", "yesildal", "yesilgul",
        "yesilirmak", "yesilkaya", "yesilmen", "yesilnacar", "yesiloglu", "yesiloz", "yesilpinar", "yesiltas", "yesiltepe", "yesilyurt",
        "yeter", "yetgin", "yetik", "yetim", "yetimoglu", "yetis", "yetisen", "yetiser", "yetisgen", "yetisin",
        "yetiskin", "yetkin", "yetkiner", "yig", "yigin", "yigit", "yigitbas", "yigitbasi", "yigitcan", "yigiter",
        "yigitler", "yigitoglu", "yikilmaz", "yikici", "yil", "yilan", "yilanci", "yildiran", "yildirim", "yildirimcan",
        "yildirimoglu", "yildiz", "yildizeli", "yildizer", "yildizhan", "yildizli", "yildizoglu", "yilgin", "yilman", "yilmaz",
        "yilmazcan", "yilmazel", "yilmazer", "yilmazlar", "yilmazoglu", "yilmazturk", "yirmibes", "yok", "yokus", "yol",
        "yolac", "yolal", "yolas", "yolcu", "yolcular", "yolcuoglu", "yoldas", "yoldascan", "yoleri", "yolver",
        "yolvermez", "yon", "yonca", "yondem", "yoner", "yonet", "yonter", "yor", "yoruk", "yorukoglu",
        "yorulmaz", "yorur", "yozgat", "yozgatli", "yuce", "yucebas", "yucebilgic", "yucedag", "yuceer", "yucehan",
        "yucekaya", "yucel", "yuceler", "yucelen", "yuceloglu", "yuceoglu", "yucer", "yuceturk", "yudum", "yugruk",
        "yuk", "yukcu", "yuklen", "yuksel", "yukselen", "yukseler", "yukselir", "yukselmis", "yukseloglu", "yulaf",
        "yumak", "yumru", "yumruk", "yumuk", "yumurtaci", "yumusak", "yun", "yunak", "yuncul", "yunlu",
        "yunus", "yunusoglu", "yur", "yurdagul", "yurdakul", "yurdan", "yurdanur", "yurdas", "yurdatapan", "yurday",
        "yurek", "yurekli", "yuruk", "yurukoglu", "yurumez", "yurur", "yuruyen", "yurt", "yurtcu", "yurtdas",
        "yurtkulu", "yurtlu", "yurtman", "yurtoglu", "yurtsever", "yusuf", "yusufoglu", "yut", "yuva", "yuvali",
        "yuvarlak", "yuz", "yuzbasi", "yuzbasioglu", "yuzer", "yuzgec", "yuzgulec", "yuzuk", "zafer", "zagli",
        "zahir", "zahit", "zaman", "zambak", "zamur", "zar", "zarar", "zararsiz", "zarif", "zarifoglu",
        "zayim", "zehir", "zekeriya", "zeki", "zekiroglu", "zemin", "zengin", "zenginler", "zenginoglu", "zer",
        "zeren", "zeybek", "zeybekoglu", "zeynel", "zeyneloglu", "zeyrek", "zeytin", "zeytinci", "zeytinli", "zeytinoglu",
        "zirh", "zirhli", "zirve", "ziya", "ziyade", "ziyagil", "zobar", "zor", "zorba", "zorlu",
        "zorluoglu", "zortul", "zuhal", "zulfikar", "zulfukar", "zurnaci"
    };

    /// <summary>
    /// Masks PII in the supplied text for manual UI usage and stores original values ONLY in the ephemeral RAM session vault.
    /// </summary>
    public KvkkMaskResult MaskText(string input, KvkkMaskContext? ctx = null)
        => MaskTextInternal(input, ctx, writeToSessionVault: true);

    /// <summary>
    /// Isolated per-request PII masking: returns a self-contained request vault WITHOUT touching the global _sessionVault,
    /// eliminating cross-student contamination across concurrent chats and email drafts!
    /// </summary>
    public KvkkMaskResult MaskTextIsolated(string input, KvkkMaskContext? ctx = null)
        => MaskTextInternal(input, ctx, writeToSessionVault: false);

    /// <summary>
    /// Masks multiple related fields of a single student case (e.g. email subject + body + attachments + prior answer)
    /// inside ONE cumulative isolated vault so token indices ([AD_SOYAD_1], [OGRENCI_NO_1]) stay consistent and never collide.
    /// </summary>
    public (Dictionary<string, string> MaskedFields, Dictionary<string, string> Vault, int TotalMaskedCount) MaskBatchIsolated(
        Dictionary<string, string> fields,
        KvkkMaskContext? ctx = null)
    {
        ctx ??= new KvkkMaskContext();
        var sharedVault = new Dictionary<string, string>(StringComparer.Ordinal);
        var sharedReverse = new Dictionary<string, string>(StringComparer.Ordinal);
        var sharedCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        var maskedFields = new Dictionary<string, string>(StringComparer.Ordinal);
        int totalMasked = 0;

        foreach (var kv in fields)
        {
            if (string.IsNullOrEmpty(kv.Value))
            {
                maskedFields[kv.Key] = "";
                continue;
            }
            var res = MaskTextCore(kv.Value, ctx, sharedVault, sharedReverse, sharedCounters);
            maskedFields[kv.Key] = res.MaskedText;
            totalMasked += res.MaskedItemCount;
        }

        return (maskedFields, sharedVault, totalMasked);
    }

    /// <summary>
    /// Locally restores masked placeholders using ONLY the provided isolated request vault (+ optional overrides).
    /// </summary>
    public static string UnmaskWithVault(
        string maskedText,
        Dictionary<string, string>? requestVault,
        Dictionary<string, string>? overrides = null)
    {
        if (string.IsNullOrEmpty(maskedText)) return "";
        var combined = requestVault != null
            ? new Dictionary<string, string>(requestVault, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        if (overrides != null)
        {
            foreach (var kv in overrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    combined[kv.Key] = kv.Value.Trim();
            }
        }

        string output = maskedText;
        foreach (var kv in combined.OrderByDescending(k => k.Key.Length))
        {
            if (string.IsNullOrEmpty(kv.Value)) continue;
            output = output.Replace(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase);
            if (kv.Key.EndsWith("_1]", StringComparison.OrdinalIgnoreCase))
            {
                var genericKey = kv.Key[..^3] + "]";
                output = output.Replace(genericKey, kv.Value, StringComparison.OrdinalIgnoreCase);
            }
        }
        return output;
    }

    private KvkkMaskResult MaskTextInternal(string input, KvkkMaskContext? ctx, bool writeToSessionVault)
    {
        if (string.IsNullOrEmpty(input))
            return new KvkkMaskResult { MaskedText = input ?? "" };

        ctx ??= new KvkkMaskContext();
        var localVault = new Dictionary<string, string>(StringComparer.Ordinal);
        var reverseMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);

        var result = MaskTextCore(input, ctx, localVault, reverseMap, counters);

        if (writeToSessionVault)
        {
            lock (_vaultLock)
            {
                _sessionVault.Clear();
                foreach (var kv in localVault)
                    _sessionVault[kv.Key] = kv.Value;
            }
        }
        return result;
    }

    private static KvkkMaskResult MaskTextCore(
        string input,
        KvkkMaskContext ctx,
        Dictionary<string, string> localVault,
        Dictionary<string, string> reverseMap,
        Dictionary<string, int> counters)
    {
        var categories = new HashSet<string>(StringComparer.Ordinal);
        int maskedCount = 0;

        string Register(string category, string original)
        {
            var trimmed = original.Trim();
            if (string.IsNullOrEmpty(trimmed)) return original;

            categories.Add(category);
            maskedCount++;

            if (ctx.UseLegacyXxxxx)
            {
                localVault[$"[{category}_{maskedCount}]"] = trimmed;
                return "XXXXX";
            }

            if (reverseMap.TryGetValue(trimmed, out var existingToken))
                return existingToken;

            counters.TryGetValue(category, out int idx);
            idx++;
            counters[category] = idx;
            var token = $"[{category}_{idx}]";
            reverseMap[trimmed] = token;
            localVault[token] = trimmed;
            return token;
        }

        string text = input.Replace("\r\n", "\n");

        // 0. Extra sensitive user terms
        foreach (var extra in ctx.ExtraSensitiveTerms.Where(t => !string.IsNullOrWhiteSpace(t) && t.Trim().Length >= 2))
        {
            var term = extra.Trim();
            var rx = new Regex(Regex.Escape(term), RegexOptions.IgnoreCase);
            text = rx.Replace(text, m => Register("OZEL_VERI", m.Value));
        }

        // 1. Layer-1 Email Header Cross-Injection + Inline "Name <email>" extraction BEFORE email masking
        var headerCandidates = ExtractEmailHeaderNameCandidates(ctx);
        foreach (Match nm in NameBeforeAngleEmailRegex.Matches(text))
        {
            var inlineName = nm.Groups[1].Value.Trim();
            if (!IsWhitelistedPhrase(inlineName) && inlineName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2)
                headerCandidates.Add(inlineName);
        }
        foreach (var cand in headerCandidates.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(c => c.Length))
        {
            if (IsWhitelistedPhrase(cand)) continue;
            text = ReplaceDiacriticInsensitiveWordSequence(text, cand, matched => Register("AD_SOYAD", matched));
        }

        // 2. Emails (before generic word passes)
        text = EmailRegex.Replace(text, m =>
        {
            // Keep generic institutional public info emails intact
            var lower = m.Value.ToLowerInvariant();
            if (lower is "ogrenci@fsm.edu.tr" or "oidb@fsm.edu.tr" or "info@fsm.edu.tr" or "bilgi@fsm.edu.tr")
                return m.Value;
            return Register("EPOSTA", m.Value);
        });

        // 3. TR & International IBAN (Mod-97 checksum verified!)
        text = IbanRegex.Replace(text, m =>
            IsValidIban(m.Value) ? Register("IBAN", m.Value) : m.Value);

        // 4. Credit Card (Luhn verified — supports spaced, dashed, and contiguous 16-digit)
        text = CardRegex.Replace(text, m =>
            IsValidLuhn(m.Value) ? Register("KART_NO", m.Value) : m.Value);

        // 5. Phone numbers (exclude FSMVÜ public switchboard 0212 521 81 00)
        text = PhoneRegex.Replace(text, m =>
        {
            var digits = Regex.Replace(m.Value, @"\D", "");
            if (digits.EndsWith("2125218100") || digits.Length < 10) return m.Value;
            return Register("TELEFON", m.Value);
        });

        // 6. Passports, Barcodes, Passwords, Birth Dates, Health/ICD-10 (exact capture offset replace — never corrupts prefix!)
        static string ReplaceGroup(Match m, int groupIdx, string replacement)
        {
            var g = m.Groups[groupIdx];
            int rel = g.Index - m.Index;
            return m.Value[..rel] + replacement + m.Value[(rel + g.Length)..];
        }
        text = PassportRegex.Replace(text, m => ReplaceGroup(m, 1, Register("PASAPORT", m.Groups[1].Value)));
        text = BarcodeRegex.Replace(text, m => ReplaceGroup(m, 1, Register("BARKOD", m.Groups[1].Value)));
        text = PasswordRegex.Replace(text, m => ReplaceGroup(m, 1, Register("SIFRE", m.Groups[1].Value)));
        text = BirthDateRegex.Replace(text, m => $"{m.Groups[1].Value}: {Register("DOGUM_TARIHI", m.Groups[2].Value)}");
        text = HealthIcdRegex.Replace(text, m => Register("SAGLIK_VERISI", m.Value));

        // 7. 11-digit numbers (including spaced/dashed TCKN like "100 000 001 46") with strict Mod-10/11 & Yabancı Kimlik (98/99) check!
        text = ElevenDigitRegex.Replace(text, m =>
        {
            var rawVal = m.Groups[1].Value;
            var num = Regex.Replace(rawVal, @"[ \t\-]", "");
            if (num.Length != 11) return m.Value;
            if (IsValidTckn(num))
                return Register("TC_KIMLIK", rawVal);
            if (num.StartsWith("98") || num.StartsWith("99"))
                return Register("YABANCI_KIMLIK", rawVal);

            // Context check: student ID vs document/barcode number
            int start = Math.Max(0, m.Index - 35);
            int len = Math.Min(text.Length - start, m.Length + 70);
            var window = FoldTurkish(text.Substring(start, len));
            if (window.Contains("ogrenci") || window.Contains("numara") || window.Contains("mezun") || window.Contains("bolum") || window.Contains("fakulte"))
                return Register("OGRENCI_NO", rawVal);
            return Register("BELGE_NO", rawVal);
        });

        // 8. 9-10 digit FSMVÜ Student Numbers (e.g. 2340022025, 2024123456)
        text = StudentNoRegex.Replace(text, m =>
        {
            var num = m.Groups[1].Value;
            // Skip academic years or Senate decision dates if somehow concatenated
            return Register("OGRENCI_NO", num);
        });

        // 9. Street / Home addresses (avoid masking FSMVÜ campus names alone)
        text = AddressRegex.Replace(text, m =>
        {
            var folded = FoldTurkish(m.Value);
            if (folded.Contains("fatih sultan mehmet") || folded.Contains("yerleskesi") || folded.Contains("kampusu"))
                return m.Value;
            return Register("ADRES", m.Value);
        });

        // 10. Layer-2A: Explicitly labeled names ("Ad Soyad: Ahmet YILMAZ", "Sayın ...") — NEVER crosses '\n'!
        text = LabeledNameRegex.Replace(text, m =>
        {
            var prefix = m.Groups[1].Value;
            var candidate = m.Groups[2].Value.Trim();
            if (!IsSafeToMaskAsPersonName(candidate, text, m.Index + prefix.Length, candidate.Length, requireDictionary: false))
                return m.Value;
            return prefix + Register("AD_SOYAD", candidate);
        });

        // 11. Layer-2B: Natural Turkish intro ("Merhaba ben Semanur yıldız 2340022025...")
        text = NaturalIntroNameRegex.Replace(text, m =>
        {
            var anchor = m.Groups[1].Value;
            var first = m.Groups[2].Value;
            var last = m.Groups[3].Value;
            var candidate = $"{first} {last}";
            if (!IsSafeToMaskAsPersonName(candidate, text, m.Groups[2].Index, candidate.Length, requireDictionary: true))
                return m.Value;
            return $"{anchor} {Register("AD_SOYAD", candidate)}";
        });

        // 12. Layer-2C: Name immediately adjacent to [OGRENCI_NO_x] or [TC_KIMLIK_x]
        text = AdjacentStudentIdNameRegex.Replace(text, m =>
        {
            var candidate = $"{m.Groups[1].Value} {m.Groups[2].Value}";
            if (!IsSafeToMaskAsPersonName(candidate, text, m.Index, candidate.Length, requireDictionary: true))
                return m.Value;
            return Register("AD_SOYAD", candidate);
        });

        // 13. Layer-2D: Standalone petition/signature line ("Ahmet YILMAZ\nT.C. Kimlik No:") — strictly [ \t]+!
        text = StandaloneUpperSurnameLineRegex.Replace(text, m =>
        {
            var candidate = $"{m.Groups[1].Value} {m.Groups[2].Value}".Trim();
            if (!IsSafeToMaskAsPersonName(candidate, text, m.Index, m.Length, requireDictionary: false))
                return m.Value;
            return Register("AD_SOYAD", candidate);
        });

        // 14. Layer-3: Dictionary-validated FirstName (+ optional middle name) + Surname pairs (strictly gated against academic/place false positives)
        text = MaskDictionaryNamePairs(text, matched => Register("AD_SOYAD", matched));

        return new KvkkMaskResult
        {
            MaskedText = text,
            Vault = localVault,
            MaskedItemCount = maskedCount,
            CategoriesDetected = categories.OrderBy(c => c).ToList()
        };
    }

    /// <summary>
    /// Locally restores masked placeholders from the RAM-only vault (or explicit user overrides).
    /// </summary>
    public string UnmaskText(string maskedText, Dictionary<string, string>? overrides = null)
    {
        if (string.IsNullOrEmpty(maskedText)) return "";
        string output = maskedText;

        Dictionary<string, string> combined;
        lock (_vaultLock)
        {
            combined = new Dictionary<string, string>(_sessionVault, StringComparer.Ordinal);
        }

        if (overrides != null)
        {
            foreach (var kv in overrides)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                    combined[kv.Key] = kv.Value.Trim();
            }
        }

        // Replace longer placeholder tokens first (e.g., [AD_SOYAD_10] before [AD_SOYAD_1])
        foreach (var kv in combined.OrderByDescending(k => k.Key.Length))
        {
            if (string.IsNullOrEmpty(kv.Value)) continue;
            output = output.Replace(kv.Key, kv.Value, StringComparison.OrdinalIgnoreCase);

            // Also support generic unindexed fallback ([AD_SOYAD] -> [AD_SOYAD_1]) if LLM dropped the _1 suffix
            if (kv.Key.EndsWith("_1]", StringComparison.OrdinalIgnoreCase))
            {
                var genericKey = kv.Key[..^3] + "]";
                output = output.Replace(genericKey, kv.Value, StringComparison.OrdinalIgnoreCase);
            }
        }

        return output;
    }

    /// <summary>
    /// OutboundPlaceholderGuard: Blocks clipboard copy or Gmail Draft creation if any unresolved
    /// privacy token ([AD_SOYAD_1], [TC_KIMLIK], XXXXX, etc.) remains in the outgoing text.
    /// </summary>
    public PlaceholderGuardResult CheckOutboundGuard(string outgoingText)
    {
        var result = new PlaceholderGuardResult();
        if (string.IsNullOrEmpty(outgoingText)) return result;

        var matches = OutboundPlaceholderRegex.Matches(outgoingText);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in matches)
        {
            unique.Add(m.Value);
        }
        result.UnresolvedTokens = unique.OrderBy(x => x).ToList();
        return result;
    }

    public Dictionary<string, string> GetSessionVaultSnapshot()
    {
        lock (_vaultLock)
        {
            return new Dictionary<string, string>(_sessionVault, StringComparer.Ordinal);
        }
    }

    public void ClearSessionVault()
    {
        lock (_vaultLock)
        {
            _sessionVault.Clear();
        }
    }

    // =========================================================================
    // Algorithmic Validators (TCKN Mod-10/11, TR IBAN Mod-97, Luhn)
    // =========================================================================

    public static bool IsValidTckn(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length != 11) return false;
        if (raw[0] == '0') return false;
        int[] d = new int[11];
        for (int i = 0; i < 11; i++)
        {
            if (raw[i] < '0' || raw[i] > '9') return false;
            d[i] = raw[i] - '0';
        }

        int oddSum = d[0] + d[2] + d[4] + d[6] + d[8];
        int evenSum = d[1] + d[3] + d[5] + d[7];
        int d10 = ((oddSum * 7 - evenSum) % 10 + 10) % 10;
        if (d10 != d[9]) return false;

        int firstTenSum = 0;
        for (int i = 0; i < 10; i++) firstTenSum += d[i];
        return (firstTenSum % 10) == d[10];
    }

    public static bool IsValidTrIban(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = Regex.Replace(raw.ToUpperInvariant(), @"[\s\-]", "");
        if (clean.Length != 26 || !clean.StartsWith("TR", StringComparison.Ordinal)) return false;
        return IsValidIban(clean);
    }

    public static bool IsValidIban(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = Regex.Replace(raw.ToUpperInvariant(), @"[\s\-]", "");
        if (clean.Length < 15 || clean.Length > 34) return false;
        if (!char.IsLetter(clean[0]) || !char.IsLetter(clean[1]) || !char.IsDigit(clean[2]) || !char.IsDigit(clean[3]))
            return false;
        if (clean.StartsWith("TR", StringComparison.Ordinal) && clean.Length != 26)
            return false;

        var rearranged = clean[4..] + clean[..4];
        int rem = 0;
        foreach (char c in rearranged)
        {
            if (c >= '0' && c <= '9')
            {
                rem = (rem * 10 + (c - '0')) % 97;
            }
            else if (c >= 'A' && c <= 'Z')
            {
                int val = c - 'A' + 10;
                rem = (rem * 100 + val) % 97;
            }
            else
            {
                return false;
            }
        }
        return rem == 1;
    }

    private static bool IsValidLuhn(string raw)
    {
        var digits = Regex.Replace(raw, @"\D", "");
        if (digits.Length < 13 || digits.Length > 19) return false;
        int sum = 0;
        bool alt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int n = digits[i] - '0';
            if (alt)
            {
                n *= 2;
                if (n > 9) n -= 9;
            }
            sum += n;
            alt = !alt;
        }
        return sum % 10 == 0;
    }

    // =========================================================================
    // Name Detection & False-Positive Immunity Helpers
    // =========================================================================

    private static List<string> ExtractEmailHeaderNameCandidates(KvkkMaskContext ctx)
    {
        var list = new List<string>();
        void AddDisplay(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            // Strip Google Groups " via Ogrenci Isleri" suffix and quotes
            var cleaned = Regex.Replace(raw, @"\s+via\s+.*$", "", RegexOptions.IgnoreCase)
                .Trim(' ', '"', '\'', '<', '>');
            if (cleaned.Length >= 4 && !cleaned.Contains('@'))
            {
                var parts = cleaned.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts.Length <= 4)
                    list.Add(string.Join(" ", parts));
            }
        }

        void AddEmailLocalPart(string addr)
        {
            if (string.IsNullOrWhiteSpace(addr)) return;
            var at = addr.IndexOf('@');
            if (at <= 2) return;
            var local = addr[..at].Trim();
            if (local.Equals("ogrenci", StringComparison.OrdinalIgnoreCase) ||
                local.Equals("oidb", StringComparison.OrdinalIgnoreCase) ||
                local.Equals("noreply", StringComparison.OrdinalIgnoreCase))
                return;

            var parts = Regex.Split(local, @"[._\-]+")
                .Select(p => Regex.Replace(p, @"\d+$", ""))
                .Where(p => p.Length >= 2)
                .ToArray();
            if (parts.Length >= 2 && parts.Length <= 3)
            {
                list.Add(string.Join(" ", parts));
            }
        }

        AddDisplay(ctx.FromName);
        AddEmailLocalPart(ctx.FromAddress);
        AddEmailLocalPart(ctx.ReplyToAddress);
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string ReplaceDiacriticInsensitiveWordSequence(string text, string phrase, Func<string, string> replacer)
    {
        var words = phrase.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return text;

        var patternParts = words.Select(BuildTurkishInsensitiveWordRegex);
        var pattern = $@"(?<![A-Za-zÇĞİÖŞÜçğıöşü0-9_])({string.Join(@"[ \t]+", patternParts)})(?![A-Za-zÇĞİÖŞÜçğıöşü0-9_])";
        return Regex.Replace(text, pattern, m => replacer(m.Groups[1].Value), RegexOptions.IgnoreCase);
    }

    private static string BuildTurkishInsensitiveWordRegex(string word)
    {
        var folded = FoldTurkish(word);
        var sb = new StringBuilder();
        foreach (char c in folded)
        {
            sb.Append(c switch
            {
                'i' => "[iıİI]",
                's' => "[sşSŞ]",
                'g' => "[gğGĞ]",
                'u' => "[uüUÜ]",
                'o' => "[oöOÖ]",
                'c' => "[cçCÇ]",
                _ => Regex.Escape(c.ToString())
            });
        }
        return sb.ToString();
    }

    private static string MaskDictionaryNamePairs(string text, Func<string, string> replacer)
    {
        // Tokenize words with exact offsets so non-name leading words (e.g. "ve Mehmet Ali Yılmaz"
        // or "arkadaşım Barış Kaya-Öztürk") NEVER consume/skip the real name behind them!
        var wordRx = new Regex(@"(?<![A-Za-zÇĞİÖŞÜçğıöşü0-9_\/])([A-ZÇĞİÖŞÜa-zçğıöşü]{2,22}(?:-[A-ZÇĞİÖŞÜa-zçğıöşü]{2,22})?)(?![A-Za-zÇĞİÖŞÜçğıöşü0-9_\/])");
        var tokens = wordRx.Matches(text);
        if (tokens.Count < 2) return text;

        bool IsHorizontalSpaceBetween(Match a, Match b)
        {
            int gapStart = a.Index + a.Length;
            int gapLen = b.Index - gapStart;
            if (gapLen <= 0 || gapLen > 6) return false;
            for (int k = 0; k < gapLen; k++)
            {
                char ch = text[gapStart + k];
                if (ch != ' ' && ch != '\t') return false;
            }
            return true;
        }

        bool CheckContextAnchor(int startIdx, int spanLen)
        {
            int wStart = Math.Max(0, startIdx - 24);
            int wLen = Math.Min(text.Length - wStart, spanLen + 40);
            var ctxWin = FoldTurkish(text.Substring(wStart, wLen));
            return ctxWin.Contains("ben ") || ctxWin.Contains("adim") || ctxWin.Contains("ismim") ||
                   ctxWin.Contains("ogrenci") || ctxWin.Contains("mezun") || ctxWin.Contains("[ogrenci_no") ||
                   ctxWin.Contains("[tc_kimlik");
        }

        var sb = new StringBuilder(text.Length);
        int cursor = 0;
        int i = 0;

        while (i < tokens.Count)
        {
            int matchedCount = 0;
            int spanStart = tokens[i].Index;
            int spanEnd = spanStart + tokens[i].Length;

            // Try 3-word name first (First + Middle + Surname), then 2-word name (First + Surname)
            foreach (int tryLen in new[] { 3, 2 })
            {
                if (i + tryLen > tokens.Count) continue;

                bool spacingOk = true;
                for (int j = 0; j < tryLen - 1; j++)
                {
                    if (!IsHorizontalSpaceBetween(tokens[i + j], tokens[i + j + 1]))
                    {
                        spacingOk = false;
                        break;
                    }
                }
                if (!spacingOk) continue;

                var w1 = tokens[i].Value;
                var wLast = tokens[i + tryLen - 1].Value;
                var f1 = FoldTurkish(w1);
                var lastParts = FoldTurkish(wLast).Split('-', StringSplitOptions.RemoveEmptyEntries);

                bool firstOk = TurkishFirstNames.Contains(f1);
                bool midOk = tryLen == 2 || TurkishFirstNames.Contains(FoldTurkish(tokens[i + 1].Value));
                bool lastOk = lastParts.Length > 0 && lastParts.Any(p => TurkishSurnames.Contains(p));

                if (!firstOk || !midOk || !lastOk) continue;

                int candStart = tokens[i].Index;
                int candEnd = tokens[i + tryLen - 1].Index + tokens[i + tryLen - 1].Length;
                int candLen = candEnd - candStart;
                var candidate = text.Substring(candStart, candLen);

                // Avoid masking a 3-word phrase if the candidate is inside an institutional phrase (e.g., "Fatih Sultan Mehmet")
                bool hasCapital = char.IsUpper(w1[0]) || char.IsUpper(wLast[0]);
                if (!hasCapital && !CheckContextAnchor(candStart, candLen)) continue;

                if (!IsSafeToMaskAsPersonName(candidate, text, candStart, candLen, requireDictionary: true))
                    continue;

                matchedCount = tryLen;
                spanStart = candStart;
                spanEnd = candEnd;
                break;
            }

            if (matchedCount > 0)
            {
                sb.Append(text, cursor, spanStart - cursor);
                sb.Append(replacer(text.Substring(spanStart, spanEnd - spanStart)));
                cursor = spanEnd;
                i += matchedCount;
            }
            else
            {
                i++;
            }
        }

        sb.Append(text, cursor, text.Length - cursor);
        return sb.ToString();
    }

    private static bool IsSafeToMaskAsPersonName(string candidate, string fullText, int startIndex, int length, bool requireDictionary)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (candidate.Contains('\n') || candidate.Contains('\r')) return false;
        if (candidate.Contains('[') || candidate.Contains(']')) return false;

        var folded = FoldTurkish(candidate);
        if (IsWhitelistedPhrase(folded)) return false;

        var parts = folded.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 3) return false;

        // Veto if ANY token is in the strict academic/place/month whitelist
        foreach (var p in parts)
        {
            if (WhitelistWords.Contains(p)) return false;
        }

        // Veto if immediately preceded by a day number (e.g., "2 Kasım 2026")
        if (startIndex >= 2)
        {
            int preStart = Math.Max(0, startIndex - 8);
            var before = fullText.Substring(preStart, startIndex - preStart);
            if (Regex.IsMatch(before, @"\d{1,2}[ \t]+$"))
                return false;
        }

        // Veto if immediately followed by slash-city ("Fatih/İstanbul") or academic/institutional suffix
        int afterPos = Math.Min(fullText.Length, startIndex + length);
        if (afterPos < fullText.Length)
        {
            var tail = fullText.Substring(afterPos, Math.Min(40, fullText.Length - afterPos));
            if (tail.StartsWith("/", StringComparison.Ordinal)) return false;
            var nextWordMatch = Regex.Match(tail, @"^[ \t]+([A-ZÇĞİÖŞÜa-zçğıöşü0-9]+)");
            if (nextWordMatch.Success)
            {
                var nextWord = FoldTurkish(nextWordMatch.Groups[1].Value);
                if (AcademicSuffixVetoes.Contains(nextWord)) return false;
            }
        }

        if (requireDictionary)
        {
            var lastParts = parts[^1].Split('-', StringSplitOptions.RemoveEmptyEntries);
            bool firstOk = TurkishFirstNames.Contains(parts[0]);
            bool lastOk = lastParts.Any(p => TurkishSurnames.Contains(p));
            if (!firstOk && !lastOk) return false;
        }

        return true;
    }

    private static bool IsWhitelistedPhrase(string candidate)
    {
        var folded = FoldTurkish(candidate);
        foreach (var phrase in WhitelistPhrases)
        {
            if (folded.Contains(phrase, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static string FoldTurkish(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new StringBuilder(input.Length);
        foreach (char ch in input)
        {
            sb.Append(ch switch
            {
                'İ' or 'I' or 'ı' => 'i',
                'Ş' or 'ş' => 's',
                'Ğ' or 'ğ' => 'g',
                'Ü' or 'ü' => 'u',
                'Ö' or 'ö' => 'o',
                'Ç' or 'ç' => 'c',
                _ => char.ToLowerInvariant(ch)
            });
        }
        return sb.ToString();
    }
}
