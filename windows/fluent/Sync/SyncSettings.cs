namespace SakerBrowser;

// The settings that sync (spec 5.8), with the checks that are the same on every platform. The app adds its own through
// ISyncLocalStore.AcceptsSetting.
internal static class SyncSettings
{
    internal const string Engines="search.customEngines",Provider="search.provider",HomePage="startup.homePage",Retention="privacy.historyRetentionDays",HistoryClear="history-clear",CustomPrefix="custom:";
    // In the order they are applied: a custom engine arrives before the choice of it.
    internal static readonly string[] Names=[Engines,Provider,HomePage,"startup.newTabs","startup.newWindows","privacy.httpsOnly","privacy.gpc","privacy.blockAutoplayWithSound",
        Retention,"appearance.showHomeButton","appearance.showFavouritesBar","appearance.showFullAddress"];
    private static readonly string[] Providers=["DuckDuckGo","Google","Bing","Brave"],Pages=["startPage","homePage","blankPage"];

    internal static bool Valid(string name,SyncJson value)=>name switch{
        Engines=>value.Items is {Count:<=100} items&&items.All(e=>e["name"]?.Text is {} label&&!SyncText.HasUnsafe(label)&&e["template"]?.Text!=null),
        Provider=>value.Kind==SyncJson.Type.Null||value.Text is {} text&&(Providers.Contains(text)||text.StartsWith(CustomPrefix,StringComparison.Ordinal)),
        HomePage=>value.Text!=null,
        "startup.newTabs" or "startup.newWindows"=>value.Text is {} page&&Pages.Contains(page),
        Retention=>value.Int is >=0 and <=3650,
        _=>Names.Contains(name)&&value.Flag!=null,
    };
    internal static long Days(SyncLocalData local)=>local.Settings.GetValueOrDefault(Retention)?.Int??0;
    internal static bool HasEngine(SyncJson? engines,string template)=>engines?.Items?.Any(e=>e["template"]?.Text==template)==true;
}
