using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// Any JSON value, never changed once made, and kept exactly enough to carry fields Saker doesn't know through a round trip
// (sync spec, section 9). Its bytes are the same as Saker for macOS writes for the same value.
internal sealed class SyncJson : IEquatable<SyncJson>
{
    internal enum Type {Null,Bool,Int,Double,String,Array,Object}
    internal const int MaxDepth=512;
    private static readonly UTF8Encoding Utf8=new(false);
    internal static readonly SyncJson Null=new(Type.Null,null),True=new(Type.Bool,true),False=new(Type.Bool,false);
    private readonly object? value;
    internal Type Kind {get;}
    private SyncJson(Type kind,object? value){Kind=kind;this.value=value;}

    internal static SyncJson Of(string text)=>new(Type.String,text);
    internal static SyncJson Of(bool flag)=>flag?True:False;
    internal static SyncJson Of(long number)=>new(Type.Int,number);
    internal static SyncJson Of(IEnumerable<SyncJson> items)=>new(Type.Array,items.ToArray());
    internal static SyncJson Of(IEnumerable<string> items)=>Of(items.Select(Of));
    internal static SyncJson Of(IReadOnlyDictionary<string,SyncJson> fields)=>new(Type.Object,new Dictionary<string,SyncJson>(fields,StringComparer.Ordinal));
    internal static SyncJson Of(params (string Name,SyncJson Value)[] fields)=>new(Type.Object,fields.ToDictionary(f=>f.Name,f=>f.Value,StringComparer.Ordinal));

    internal string? Text=>value as string;
    internal bool? Flag=>value as bool?;
    internal long? Int=>Kind switch{Type.Int=>(long)value!,Type.Double when (double)value! is var d&&d==Math.Round(d)&&Math.Abs(d)<9e15=>(long)d,_=>null};
    internal IReadOnlyList<SyncJson>? Items=>value as SyncJson[];
    internal IReadOnlyDictionary<string,SyncJson>? Fields=>value as Dictionary<string,SyncJson>;
    internal SyncJson? this[string name]=>value is Dictionary<string,SyncJson> fields&&fields.TryGetValue(name,out var found)?found:null;

    // This object with some fields changed; a null value removes one.
    internal SyncJson With(params (string Name,SyncJson? Value)[] changes)
    {
        var fields=value is Dictionary<string,SyncJson> old?new Dictionary<string,SyncJson>(old,StringComparer.Ordinal):new(StringComparer.Ordinal);
        foreach(var (name,change) in changes)if(change==null)fields.Remove(name);else fields[name]=change;
        return new(Type.Object,fields);
    }

    // Null when the bytes aren't one JSON value.
    internal static SyncJson? Parse(ReadOnlySpan<byte> bytes)
    {
        try{
            var reader=new Utf8JsonReader(bytes,new JsonReaderOptions{MaxDepth=MaxDepth});
            if(!reader.Read())return null;
            var result=Read(ref reader);
            return reader.Read()?null:result;
        }catch(Exception error) when(error is JsonException or InvalidOperationException or FormatException){return null;}
    }

    private static SyncJson Read(ref Utf8JsonReader reader)
    {
        switch(reader.TokenType){
            case JsonTokenType.Null:return Null;
            case JsonTokenType.True:return True;
            case JsonTokenType.False:return False;
            case JsonTokenType.String:return Of(reader.GetString()!);
            case JsonTokenType.Number:
                if(reader.TryGetInt64(out long whole))return Of(whole);
                double number=reader.GetDouble();
                if(!double.IsFinite(number))throw new FormatException();
                // 1.0 and 1e3 are whole numbers too, as Swift reads them.
                return number==Math.Truncate(number)&&number>=long.MinValue&&number<9223372036854775808.0?Of((long)number):new(Type.Double,number);
            case JsonTokenType.StartArray:
                var items=new List<SyncJson>();
                while(reader.Read()&&reader.TokenType!=JsonTokenType.EndArray)items.Add(Read(ref reader));
                return new(Type.Array,items.ToArray());
            case JsonTokenType.StartObject:
                var fields=new Dictionary<string,SyncJson>(StringComparer.Ordinal);
                while(reader.Read()&&reader.TokenType!=JsonTokenType.EndObject){
                    string name=reader.GetString()!;reader.Read();
                    fields.TryAdd(name,Read(ref reader));
                }
                return new(Type.Object,fields);
            default:throw new FormatException();
        }
    }

    // Compact JSON with sorted keys: the same value always gives the same bytes.
    internal byte[] Canonical()
    {
        var output=new StringBuilder();Write(output);
        return Utf8.GetBytes(output.ToString());
    }

    private void Write(StringBuilder output)
    {
        switch(Kind){
            case Type.Null:output.Append("null");break;
            case Type.Bool:output.Append((bool)value!?"true":"false");break;
            case Type.Int:output.Append(((long)value!).ToString(CultureInfo.InvariantCulture));break;
            case Type.Double:output.Append(Number((double)value!));break;
            case Type.String:Quote(output,(string)value!);break;
            case Type.Array:{
                output.Append('[');bool first=true;
                foreach(var item in (SyncJson[])value!){if(!first)output.Append(',');first=false;item.Write(output);}
                output.Append(']');break;
            }
            default:{
                output.Append('{');bool first=true;
                var fields=(Dictionary<string,SyncJson>)value!;var names=fields.Keys.ToArray();Array.Sort(names,CompareUtf8);
                foreach(string name in names){if(!first)output.Append(',');first=false;Quote(output,name);output.Append(':');fields[name].Write(output);}
                output.Append('}');break;
            }
        }
    }

    private static void Quote(StringBuilder output,string text)
    {
        output.Append('"');
        foreach(char c in text)switch(c){
            case '"':output.Append("\\\"");break;
            case '\\':output.Append("\\\\");break;
            case '\b':output.Append("\\b");break;
            case '\f':output.Append("\\f");break;
            case '\n':output.Append("\\n");break;
            case '\r':output.Append("\\r");break;
            case '\t':output.Append("\\t");break;
            case <' ':output.Append("\\u").Append(((int)c).ToString("x4",CultureInfo.InvariantCulture));break;
            default:output.Append(c);break;
        }
        output.Append('"');
    }

    // A fraction, or a number past 64 bits, as Swift writes it: 1.5, 1e-05, 1e+20.
    private static string Number(double number)
    {
        string text="",round=number.ToString("R",CultureInfo.InvariantCulture);
        // The shortest digits that read back as the same number.
        for(int digits=0;digits<17;digits++){text=number.ToString("E"+digits,CultureInfo.InvariantCulture);if(double.Parse(text,CultureInfo.InvariantCulture)==number)break;}
        int e=text.IndexOf('E');int exponent=int.Parse(text[(e+1)..],CultureInfo.InvariantCulture);
        if(exponent is >=-4 and <16)return round;
        string mantissa=text[..e];if(mantissa.Contains('.'))mantissa=mantissa.TrimEnd('0').TrimEnd('.');
        return mantissa+"e"+(exponent<0?"-":"+")+Math.Abs(exponent).ToString("00",CultureInfo.InvariantCulture);
    }

    // The order of the UTF-8 bytes. It differs from the order of .NET's characters only past U+FFFF.
    internal static int CompareUtf8(string a,string b)
    {
        int shared=Math.Min(a.Length,b.Length);
        for(int i=0;i<shared;i++){
            char x=a[i],y=b[i];
            if(x==y)continue;
            // A surrogate is half of a character past U+FFFF, which comes after every other one.
            if(char.IsSurrogate(x)!=char.IsSurrogate(y))return char.IsSurrogate(x)?1:-1;
            return x.CompareTo(y);
        }
        return a.Length.CompareTo(b.Length);
    }

    public bool Equals(SyncJson? other)=>other!=null&&(ReferenceEquals(this,other)||Kind==other.Kind&&Canonical().AsSpan().SequenceEqual(other.Canonical()));
    public override bool Equals(object? other)=>Equals(other as SyncJson);
    public override int GetHashCode()=>Kind is Type.Array or Type.Object?(int)Kind:value?.GetHashCode()??0;
    public override string ToString()=>Utf8.GetString(Canonical());
}
