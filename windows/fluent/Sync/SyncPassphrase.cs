using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// About how hard a Saker Sync passphrase is to guess, in bits (log2 of the guesses). The passphrase alone protects the synced data from anyone
// who has a copy of the server's database. An attacker tries common passwords, words, names, phrases, repeats, sequences, keyboard rows and
// dates first, so the passphrase is split into those, and the cheapest split counts. Any other word counts as one from a large dictionary.
internal static class SyncPassphrase
{
    // At a million guesses a second, 60 bits take thousands of years.
    internal const double MinimumBits=60,StrongBits=80;
    private const int Analysed=64;
    private const double AnyWord=17.8;
    private static readonly string[] Rows=["1234567890","qwertyuiop","asdfghjkl","zxcvbnm","qwertzuiop","yxcvbnm","azertyuiop","qsdfghjklm","1qaz2wsx3edc4rfv5tgb6yhn","qazwsxedcrfvtgbyhnujm","1q2w3e4r5t6y7u8i9o0p"];
    private static readonly Lazy<Dictionary<string,double>> Words=new(()=>{
        var words=new Dictionary<string,double>(StringComparer.Ordinal);
        void Add(string word,double bits){if(word.Length>1&&(!words.TryGetValue(word,out double old)||bits<old))words[word]=bits;}
        foreach(string list in SyncWords.Lists){int rank=1;foreach(string word in list.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries))Add(Fold(word),Math.Log2(++rank));}
        foreach(string phrase in SyncWords.Phrases.Split('\n',StringSplitOptions.RemoveEmptyEntries))Add(string.Concat(Fold(phrase).Where(char.IsLetterOrDigit)),7);
        return words;
    });

    internal static bool LongEnough(string text)=>SyncCrypto.PassphraseLength(text)>=SyncCrypto.MinimumPassphraseLength;

    // Lower case without accents: Müller and muller are the same guess.
    private static string Fold(string text)=>string.Concat(text.Normalize(NormalizationForm.FormD).Where(c=>CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.NonSpacingMark)).ToLowerInvariant();
    private static string Reversed(string text){var all=text.ToCharArray();Array.Reverse(all);return new(all);}
    private static char Plain(char c)=>c switch{'0'=>'o','1'=>'i','3'=>'e','4' or '@'=>'a','5' or '$'=>'s','7'=>'t','8'=>'b','!'=>'i','|'=>'l',_=>c};

    // `known`: what someone guessing knows already, such as the username.
    internal static double Bits(string text,params string[] known)
    {
        text=text.Length>Analysed?text[..Analysed]:text;string folded=Fold(text);
        var near=known.SelectMany(k=>Fold(k).Split([.."-_.:/@ ()"],StringSplitOptions.RemoveEmptyEntries).Append(Fold(k))).Where(k=>k.Length>2).ToHashSet(StringComparer.Ordinal);
        // The same with its spaces and punctuation left out: "to be, or not to be" is one phrase.
        string joined=string.Concat(folded.Where(char.IsLetterOrDigit));
        double bits=Cheapest(folded,near,true);if(joined.Length<folded.Length)bits=Math.Min(bits,Cheapest(joined,near,false)+3);
        // Capitals: at the start they are the first thing tried.
        int capitals=text.Count(char.IsUpper);return bits+(capitals==0?0:char.IsUpper(text[0])&&capitals==1?1:Math.Min(2*capitals,10));
    }

    private static double Cheapest(string text,HashSet<string> known,bool words)
    {
        var cost=new double[text.Length+1];string plain=string.Concat(text.Select(Plain));
        for(int end=1;end<=text.Length;end++){
            char last=text[end-1];cost[end]=cost[end-1]+(char.IsAsciiDigit(last)?3.3:char.IsAsciiLetter(last)?4.7:5.5);
            for(int start=end-2;start>=0;start--)if(Part(text,plain,start,end,known,words) is {} bits)cost[end]=Math.Min(cost[end],cost[start]+bits+1);
        }
        return cost[text.Length];
    }

    private static double? Part(string text,string plain,int start,int end,HashSet<string> known,bool words)
    {
        string part=text[start..end];double best=double.MaxValue;int length=part.Length;
        void Try(double bits)=>best=Math.Min(best,bits);
        foreach(var (word,extra) in (ReadOnlySpan<(string,double)>)[(part,0),(plain[start..end],1),(Reversed(part),1)]){
            if(known.Contains(word))Try(1+extra);
            if(Words.Value.TryGetValue(word,out double rank))Try(rank+extra);
        }
        if(length>=3){
            if(part.All(c=>c==part[0]))Try(5+Math.Log2(length));
            int step=part[1]-part[0];if(step is 1 or -1&&Enumerable.Range(1,length-1).All(i=>part[i]-part[i-1]==step))Try(4+Math.Log2(length));
            if(Rows.Any(r=>r.Contains(part,StringComparison.Ordinal)||r.Contains(Reversed(part),StringComparison.Ordinal)))Try(5+Math.Log2(length));
            if(text.IndexOf(part,StringComparison.Ordinal) is var first&&first+length<=start||text[..start].Contains(Reversed(part),StringComparison.Ordinal))Try(3+Math.Log2(start+1));
            if(words&&length<=16&&part.All(char.IsAsciiLetter)&&(start==0||!char.IsLetter(text[start-1]))&&(end==text.Length||!char.IsLetter(text[end])))Try(AnyWord);
        }
        if(part.All(char.IsAsciiDigit)){
            if(length==4&&part[..2] is "19" or "20")Try(7);
            if(length is 6 or 8)Try(15);
        }
        return best==double.MaxValue?null:best;
    }

    // 100 bits from the system's generator, without letters and digits that look alike.
    // Another one is made if the estimate happens to see a pattern in it: Saker would refuse its own suggestion.
    internal static string Suggest(params string[] known)
    {
        string made;
        do made=Random();while(Bits(made,known)<MinimumBits);
        return made;
    }

    private static string Random()
    {
        const string alphabet="abcdefghijkmnpqrstuvwxyz23456789";
        return string.Join('-',Enumerable.Range(0,4).Select(_=>new string([..Enumerable.Range(0,5).Select(_=>alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)])])));
    }
}
