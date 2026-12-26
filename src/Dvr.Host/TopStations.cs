using System.Text;
using System.Text.RegularExpressions;

namespace Dvr.Host;

// The big networks of Canada, the USA and the UK, most important first. The Plex channel list starts with the
// first hundred of each that the provider has. Names after "=" are other names for the same station.
internal static partial class TopStations
{
    internal const int PerCountry = 100;

    internal sealed record Entry(string Country, int Rank, string Name);
    internal sealed record Match(Entry Entry, int Fit);

    private const string Canada = """
        CBC Toronto=CBC=CBC Television|CTV Toronto=CTV|Global Toronto=Global=Global TV|Citytv Toronto=Citytv=City Toronto=City TV|CTV 2=CTV Two=CTV2
        |CBC News Network=CBC News=CBC NN|CTV News Channel=CTV News|CP24|Global News=BNN Global|BNN Bloomberg=BNN|TSN 1=TSN1=TSN|TSN 2=TSN2|TSN 3=TSN3
        |TSN 4=TSN4|TSN 5=TSN5|Sportsnet Ontario=SN Ontario=Sportsnet|Sportsnet One=SN One=SN1|Sportsnet 360=SN 360=SN360|Sportsnet East=SN East
        |Sportsnet West=SN West|Sportsnet Pacific=SN Pacific|Sportsnet World=SN World|TVO=TV Ontario=TVOntario|CHCH=CHCH Hamilton
        |OMNI 1=OMNI.1=OMNI Television=OMNI|OMNI 2=OMNI.2|Yes TV|CTV Comedy=CTV Comedy Channel=Comedy Network|CTV Drama=CTV Drama Channel
        |CTV Sci-Fi=CTV Sci Fi=CTV Sci-Fi Channel=Space|CTV Life=CTV Life Channel=Gusto|CTV Nature|CTV Speed=Discovery Velocity=Velocity
        |CTV Wild=CTV Wild Channel|Oxygen Canada=Oxygen True Crime|USA Network Canada=USA Network|Showcase|W Network=W|History=History Canada
        |History 2=H2 Canada=H2|HGTV Canada=HGTV|Food Network Canada=Food Network|Magnolia Network Canada=Magnolia Network|Flavour Network|Home Network
        |Discovery Canada=Discovery Channel=Discovery|Discovery Science=Science Channel|Animal Planet Canada=Animal Planet
        |Investigation Discovery Canada=Investigation Discovery=ID|National Geographic Canada=National Geographic=Nat Geo|Nat Geo Wild|Slice
        |Lifetime Canada=Lifetime|FX Canada=FX|FXX Canada=FXX|AMC Canada=AMC|A&E Canada=A&E|TLC Canada=TLC|Bravo Canada=Bravo|E! Canada=E!=E Entertainment
        |Much=MuchMusic|MTV Canada=MTV|CMT Canada=CMT|DTour|DejaView|Adult Swim Canada=Adult Swim|Cartoon Network Canada=Cartoon Network|Teletoon|YTV
        |Treehouse=Treehouse TV|Family=Family Channel|Family Jr=Family Junior|WildBrain TV=WildBrainTV|Disney Channel Canada=Disney Channel
        |Disney Junior Canada=Disney Junior|Disney XD Canada=Disney XD|Nickelodeon Canada=Nickelodeon|ABC Spark|Crave 1=Crave1=Crave|Crave 2=Crave2
        |Crave 3=Crave3|Crave 4=Crave4|HBO Canada=HBO|Starz 1=Starz Canada=Starz|Starz 2|Super Channel Fuse=Super Channel 1
        |Super Channel Heart & Home=Super Channel Heart and Home=Super Channel 2|Super Channel Vault=Super Channel 3|Super Channel Quest|Hollywood Suite 70s
        |Hollywood Suite 80s|Hollywood Suite 90s|Hollywood Suite 2000s|Cottage Life|T+E|Love Nature|Smithsonian Channel Canada=Smithsonian Channel
        |BBC Earth Canada=BBC Earth|BBC First Canada=BBC First|Makeful|OLN|Game TV=GameTV|Documentary Channel=Documentary|Vision TV=VisionTV|APTN|CPAC
        |The Weather Network=Weather Network|ICI Radio-Canada=ICI Tele=Radio Canada|TVA|Noovo|RDS|RDS 2=RDS2|TVA Sports|ICI RDI=RDI|LCN|DAZN 1=DAZN Canada
        |FIFA+=OneSoccer=One Soccer|Fight Network|WWE Network=Sportsnet Wrestling|NHL Network Canada=NHL Network|NBA TV Canada=NBA TV|Toon-A-Vision=Toonavision
        """;
    private const string Usa = """
        ABC New York=ABC=WABC|CBS New York=CBS=WCBS|NBC New York=NBC=WNBC|FOX New York=FOX=FOX 5 New York=WNYW|The CW=CW=CW New York=WPIX
        |PBS=PBS New York=WNET=PBS Thirteen|MyNetworkTV=My Network TV=MyTV|ION=ION Television|Telemundo|Univision=Univision New York|UniMas|CNN
        |CNN International|HLN|Fox News=Fox News Channel|Fox Business=Fox Business Network|MSNBC=MS NOW=MSNOW|CNBC|CNBC World
        |Bloomberg=Bloomberg TV=Bloomberg Television|Newsmax=Newsmax TV|NewsNation=News Nation=WGN America|C-SPAN=CSPAN|C-SPAN 2=CSPAN 2|ABC News Live=ABC News
        |CBS News=CBS News 24/7|NBC News Now=NBC News|The Weather Channel=Weather Channel|ESPN|ESPN 2=ESPN2|ESPNU|ESPNews=ESPN News|ESPN Deportes|SEC Network
        |ACC Network|Big Ten Network=BTN|FS1=Fox Sports 1|FS2=Fox Sports 2|CBS Sports Network=CBSSN|NBC Sports=NBCSN|Golf Channel=Golf|NFL Network
        |NFL RedZone=RedZone=NFL Red Zone|NBA TV|MLB Network|NHL Network|Tennis Channel|MSG=MSG Network|MSG Sportsnet=MSG Plus|YES Network=YES
        |SNY=SportsNet New York|TNT|TBS|truTV=Tru TV|USA Network=USA|FX|FXX|FXM=FX Movie Channel|AMC|A&E|Bravo|E!=E Entertainment|Syfy|Lifetime
        |Lifetime Movies=LMN=Lifetime Movie Network|Hallmark Channel=Hallmark|Hallmark Mystery=Hallmark Movies & Mysteries=Hallmark Movies and Mysteries
        |Hallmark Family=Hallmark Drama|Great American Family=GAC Family|INSP|Paramount Network=Paramount|Comedy Central|MTV|MTV 2=MTV2|VH1|BET|BET Her|CMT
        |Pop=Pop TV|TV Land|TV One|OWN=Oprah Winfrey Network|WE tv=WE|Oxygen=Oxygen True Crime|Discovery=Discovery Channel|TLC|HGTV|Food Network
        |Cooking Channel|Travel Channel|Animal Planet|Investigation Discovery=ID|Science Channel=Science|Motor Trend=MotorTrend|Magnolia Network
        |American Heroes Channel=AHC|Destination America|National Geographic=Nat Geo|Nat Geo Wild|History=History Channel|Military History|FYI|Vice TV=Vice
        |BBC America|IFC|SundanceTV=Sundance TV|TCM=Turner Classic Movies|Court TV|Law & Crime=Law and Crime|MeTV=Me TV|Antenna TV|Cozi TV=Cozi|Grit
        |Bounce TV=Bounce|Laff|Game Show Network=GSN|Disney Channel|Disney Junior|Disney XD|Freeform|Nickelodeon=Nick|Nick Jr|Nicktoons|TeenNick=Teen Nick
        |Cartoon Network|Boomerang|Adult Swim|HBO=HBO East|HBO 2=HBO2|HBO Signature|HBO Family|HBO Comedy|HBO Zone|Cinemax|MoreMax|ActionMax
        |Showtime=Paramount+ with Showtime|Showtime 2=SHO2|Starz|Starz Encore|Starz Edge|MGM+=Epix
        """;
    private const string Britain = """
        BBC One=BBC One London=BBC 1|BBC Two=BBC 2|ITV 1=ITV1=ITV=ITV London|Channel 4|Channel 5=5|BBC Three=BBC 3|BBC Four=BBC 4|BBC News=BBC News Channel
        |BBC Parliament|CBBC|CBeebies|BBC Alba|BBC Scotland|ITV 2=ITV2|ITV 3=ITV3|ITV 4=ITV4|ITVBe=ITV Be|ITV Quiz|CITV|STV|UTV|S4C|E4|E4 Extra|More4=More 4
        |Film4=Film 4|4seven=4 Seven|4Music|5USA=5 USA|5STAR=5 Star|5Action=5 Action|5Select=5 Select|Sky News|GB News|TalkTV=Talk TV
        |Sky One=Sky 1=Sky Showcase|Sky Max|Sky Atlantic|Sky Witness|Sky Comedy|Sky Crime|Sky Documentaries|Sky Nature|Sky Arts|Sky History=History
        |Sky History 2|Sky Mix=Pick|Challenge|Sky Sports Main Event|Sky Sports Premier League|Sky Sports Football|Sky Sports Cricket|Sky Sports Golf
        |Sky Sports F1|Sky Sports Tennis|Sky Sports Action|Sky Sports Arena|Sky Sports News|Sky Sports Mix|Sky Sports Racing|Sky Sports+=Sky Sports Plus
        |TNT Sports 1=BT Sport 1|TNT Sports 2=BT Sport 2|TNT Sports 3=BT Sport 3|TNT Sports 4=BT Sport 4=BT Sport ESPN|TNT Sports Ultimate=BT Sport Ultimate
        |Eurosport 1|Eurosport 2|Premier Sports 1|Premier Sports 2|Viaplay Sports 1|MUTV|LFC TV=LFCTV|Racing TV|DAZN 1=DAZN|Sky Cinema Premiere
        |Sky Cinema Select|Sky Cinema Hits|Sky Cinema Greats|Sky Cinema Family|Sky Cinema Action|Sky Cinema Comedy|Sky Cinema Thriller|Sky Cinema Drama
        |Sky Cinema Sci-Fi & Horror=Sky Cinema Sci-Fi Horror|Sky Cinema Animation|U&Dave=UandDave=Dave=U Dave|U&Alibi=Alibi|U&Gold=Gold=UKTV Gold|U&W=UKTV W
        |U&Drama=Drama|U&Yesterday=Yesterday|U&Eden=Eden|Quest|Quest Red|Really|Food Network|HGTV|DMAX|Discovery=Discovery Channel|Discovery Turbo
        |Discovery History|Discovery Science|Animal Planet|TLC|Investigation Discovery=ID|National Geographic=Nat Geo|Nat Geo Wild|Comedy Central
        |Comedy Central Extra|MTV|MTV Hits|Syfy|Crime + Investigation=Crime & Investigation=Crime and Investigation|Legend|Blaze
        |Talking Pictures TV=Talking Pictures|Great! TV=Great TV|Great! Movies=Great Movies|Together TV|PBS America|Al Jazeera English=Al Jazeera|Euronews
        |Cartoon Network|Boomerang|Cartoonito|Nickelodeon|Nick Jr|Nicktoons|Pop|Tiny Pop|Disney Channel|Disney Junior|RTE One=RTE 1|RTE Two=RTE 2
        |Virgin Media One|Virgin Media Two
        """;

    internal static int Count(string country) => Lists[country].Values.Select(m => m.Entry.Rank).Distinct().Count();

    private static Dictionary<string, Match> Load(string country, string list)
    {
        var names = new Dictionary<string, Match>(StringComparer.Ordinal);
        var rank = 0;
        foreach (var line in string.Concat(list.Split('\n').Select(l => l.Trim())).Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var known = line.Split('=');
            var entry = new Entry(country, ++rank, known[0]);
            for (var i = 0; i < known.Length; i++) names.TryAdd(Key(known[i]), new(entry, i));
        }
        return names;
    }

    // The network this station is, with 0 for the closest fit. Local stations ("ABC 7 New York") fit less well than an exact name.
    internal static Match? Find(string country, string name)
    {
        var list = Lists[country];
        var words = Split(name);
        if (words.Length == 0) return null;
        if (list.TryGetValue(string.Concat(words), out var exact)) return exact;
        // West-coast and other timeshifted copies carry the same shows hours later.
        if (words.Any(w => w is "WEST" or "PACIFIC" or "PLUS1" or "PLUS" or "MOUNTAIN")) return null;
        var plain = words.Where(w => w != "EAST").ToArray();
        if (plain.Length < words.Length && list.TryGetValue(string.Concat(plain), out exact)) return exact with { Fit = exact.Fit + 5 };
        // "NBC 4 New York" or "CBC Vancouver": only the networks with local stations.
        if (plain.Length > 1 && Local.Contains(plain[0]) && list.TryGetValue(plain[0], out var network))
            return network with { Fit = 20 + (HomeTowns.Any(t => string.Join(' ', plain).Contains(t, StringComparison.Ordinal)) ? 0 : 10) + Math.Min(plain.Length, 9) };
        return null;
    }

    private static readonly HashSet<string> Local = ["ABC", "CBS", "NBC", "FOX", "PBS", "CBC", "CTV", "GLOBAL", "CITY", "ITV", "ITV1", "BBC1", "CW"];
    // Words that make it a different channel altogether, not a local station.
    private static readonly HashSet<string> Other = ["NEWS", "SPORTS", "SPORT", "BUSINESS", "DEPORTES", "MOVIES", "KIDS", "LIFE", "DRAMA", "COMEDY", "SCI", "NATURE", "WILD", "SPEED", "SOUL", "RADIO", "QUIZ", "WEATHER", "GEM"];
    private static readonly string[] HomeTowns = ["TORONTO", "ONTARIO", "NEW YORK", "BUFFALO", "LONDON"];

    internal static string? Country(string name, string? group, string guideKey)
    {
        if (Prefix().Match(name) is { Success: true } own && Code(own.Groups[1].Value) is { } tagged) return tagged;
        if (KeyEnd().Match(guideKey) is { Success: true } key && Code(key.Groups[1].Value) is { } ending) return ending;
        foreach (var text in new[] { group, name })
            if (text is not null)
                foreach (System.Text.RegularExpressions.Match word in Tag().Matches(text.Normalize(NormalizationForm.FormKC)))
                    if (Code(word.Value) is { } found) return found;
        return null;
    }

    private static string? Code(string value) => value.ToUpperInvariant().Replace(".", "") switch
    {
        "CA" or "CAN" or "CANADA" or "CANADIAN" => "CA", "US" or "USA" or "UNITED STATES" or "AMERICA" or "AMERICAN" => "US",
        "UK" or "GB" or "GBR" or "UNITED KINGDOM" or "BRITAIN" or "BRITISH" or "ENGLAND" => "UK", _ => null
    };

    internal static string Key(string name) => string.Concat(Split(name));

    private static string[] Split(string name)
    {
        var text = name.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        text = Prefix().Replace(text, "");
        text = Brackets().Replace(text, " ").Replace("&", " AND ").Replace("+1", " PLUS1 ").Replace("+", " PLUS ").Replace("É", "E").Replace("'", "").Replace(".", " ");
        var words = Word().Matches(text).Select(m => m.Value switch { "ONE" => "1", "TWO" => "2", "THREE" => "3", "FOUR" => "4", "FIVE" => "5", var w => w })
            .Where(w => !Noise.Contains(w)).ToArray();
        var local = words.Length > 1 && Local.Contains(words[0]) && words.Skip(1).Any(Other.Contains);
        return local ? [string.Concat(words)] : words;
    }

    private static readonly HashSet<string> Noise = ["HD", "SD", "FHD", "UHD", "4K", "720P", "1080P", "1080I", "2160P", "3840P", "HEVC", "H264", "H265", "RAW", "60FPS", "50FPS", "VIP", "BACKUP", "TV", "THE", "CHANNEL", "NETWORK", "TELEVISION"];

    // Last, because reading the lists uses the words above.
    private static readonly Dictionary<string, Dictionary<string, Match>> Lists = new()
    { ["CA"] = Load("CA", Canada), ["US"] = Load("US", Usa), ["UK"] = Load("UK", Britain) };

    [GeneratedRegex(@"^\s*[\[\(|]?\s*(USA?|CAN?|CANADA|UK|GBR?)(?:\s+(?:EN|FR|ENGLISH|FRENCH))?\s*[:|\-\]\)•▎★]+\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Prefix();
    [GeneratedRegex(@"\.(us|ca|uk|gb)\d?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex KeyEnd();
    [GeneratedRegex(@"\b(?:UNITED STATES|UNITED KINGDOM|USA|US|U\.S\.|CANADIAN|CANADA|CAN|CA|UK|GBR|GB|BRITAIN|BRITISH|ENGLAND|AMERICAN)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Tag();
    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]", RegexOptions.CultureInvariant)] private static partial Regex Brackets();
    [GeneratedRegex(@"[\p{L}\p{Nd}!]+", RegexOptions.CultureInvariant)] private static partial Regex Word();
}
