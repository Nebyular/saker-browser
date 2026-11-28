using System.Globalization;

namespace SakerBrowser;

// HTML date is a proleptic Gregorian calendar date/UTC day. No local timezone
// conversion is permitted here: midnight in Sydney changes during DST.
internal readonly record struct HtmlInputDate(int Year,int Month,int Day)
{
    private static readonly int[] MonthOffsets=[0,31,59,90,120,151,181,212,243,273,304,334];
    internal long EpochDays=>365L*(Year-1)+(Year-1)/4-(Year-1)/100+(Year-1)/400+MonthOffsets[Month-1]+(Month>2 && Leap(Year)?1:0)+Day-1-719162;
    internal double Milliseconds=>EpochDays*86400000d;
    public override string ToString()=>Year.ToString("D4",CultureInfo.InvariantCulture)+"-"+Month.ToString("D2",CultureInfo.InvariantCulture)+"-"+Day.ToString("D2",CultureInfo.InvariantCulture);
    internal DateTimeOffset CalendarValue=>new(Year,Month,Day,12,0,0,TimeSpan.Zero);
    private static bool Leap(int year)=>year%4==0 && (year%100!=0 || year%400==0);
    internal static bool TryParse(string text,out HtmlInputDate date)
    {
        date=default;var first=text.IndexOf('-');
        if(first<4 || first>6 || text.Length!=first+6 || text[first+3]!='-' || text.Where((c,i)=>i!=first && i!=first+3).Any(c=>c<'0'||c>'9'))return false;
        if(!int.TryParse(text.AsSpan(0,first),NumberStyles.None,CultureInfo.InvariantCulture,out var year)
            || !int.TryParse(text.AsSpan(first+1,2),out var month) || !int.TryParse(text.AsSpan(first+4,2),out var day)
            || year<1 || year>275760 || month<1 || month>12 || day<1)return false;
        var days=month==2 ? (Leap(year)?29:28) : month is 4 or 6 or 9 or 11 ? 30 : 31;
        if(day>days)return false;
        date=new(year,month,day);return date.Milliseconds<=8640000000000000d;
    }
    internal static bool TryFromMilliseconds(double value,out HtmlInputDate date)
    {
        date=default;if(!double.IsFinite(value) || value<-62135596800000d || value>253402214400000d)return false;
        // This is UTC arithmetic for the engine bound, not a local instant.
        var utc=DateTimeOffset.UnixEpoch.AddMilliseconds(value);
        date=new(utc.Year,utc.Month,utc.Day);return true;
    }
    internal bool Allowed(double minimum,double maximum,double step,double stepBase)
    {
        var value=Milliseconds;
        if(double.IsFinite(minimum) && value<minimum || double.IsFinite(maximum) && value>maximum)return false;
        if(!double.IsFinite(step) || step<=0 || !double.IsFinite(stepBase))return true;
        var remainder=Math.Abs((value-stepBase)%step);
        // Match a step boundary despite floating-point arithmetic; tolerance is
        // far below one millisecond, never a fraction of a selectable day.
        return remainder<=0.0001 || Math.Abs(step-remainder)<=0.0001;
    }
}
