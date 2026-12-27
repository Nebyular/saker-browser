using System.Globalization;

namespace SakerBrowser;

// A hybrid logical clock stamp (sync spec, section 6.1): "<ms since 1970, 13 digits>-<counter, 4 digits>-<device id>", compared as text.
internal readonly record struct SyncStamp(long Millis,int Counter,string Device)
{
    // How far ahead of this device's clock a stamp may be. A later one would win every merge for good.
    internal const long Tolerance=86_400_000;
    internal static long Now()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal static int Compare(string a,string b)=>SyncJson.CompareUtf8(a,b);

    public override string ToString()=>string.Create(CultureInfo.InvariantCulture,$"{Millis:D13}-{Counter:D4}-{Device}");

    // Null unless the text has the stamp's exact shape.
    internal static SyncStamp? Parse(string? text)
    {
        if(text==null||text.Length<20||text[13]!='-'||text[18]!='-')return null;
        for(int i=0;i<18;i++)if(i!=13&&!char.IsAsciiDigit(text[i]))return null;
        if(new StringInfo(text[19..]).LengthInTextElements>64)return null;
        return new(long.Parse(text.AsSpan(0,13),CultureInfo.InvariantCulture),int.Parse(text.AsSpan(14,4),CultureInfo.InvariantCulture),text[19..]);
    }

    internal static bool TooFarAhead(string stamp,long now)=>Parse(stamp) is {} parsed&&parsed.Millis>now+Tolerance;
}

internal sealed class SyncClock(string device,string? last=null)
{
    internal string Device {get;set;}=device;
    // The last stamp made or seen.
    internal string? Last {get;private set;}=last;

    // A stamp for a local change at `now` (milliseconds since 1970).
    internal string Tick(long now)
    {
        SyncStamp next=new(now,0,Device);
        // A last stamp from the far future, kept from an earlier mistake, isn't carried on.
        if(SyncStamp.Parse(Last) is {} previous&&previous.Millis<=now+SyncStamp.Tolerance&&now<=previous.Millis)
            next=previous.Counter<9999?new(previous.Millis,previous.Counter+1,Device):new(previous.Millis+1,0,Device);
        return Last=next.ToString();
    }

    // Before applying a received record.
    internal void Receive(string stamp,long now)
    {
        if(SyncStamp.Parse(stamp)==null||SyncStamp.TooFarAhead(stamp,now))return;
        if(Last==null||SyncStamp.Compare(stamp,Last)>0)Last=stamp;
    }
}
