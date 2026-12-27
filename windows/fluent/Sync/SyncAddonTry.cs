namespace SakerBrowser;

// When an add-on from another device was last tried here, and why that didn't work (spec 5.10). `Version`: the package that was refused, for
// asking for more than `Permissions`, what the user had allowed elsewhere then, or for needing what this version of Saker (`Saker`) lacks.
internal sealed record SyncAddonTry(DateTimeOffset When,string? Version,string Reason,IReadOnlyList<string>? Permissions=null,string? Saker=null)
{
    // Whether that package would be refused again.
    internal bool StillRefuses(SyncExtensionOffer offer,string saker)=>Version!=null&&(Saker!=null?Saker==saker:Permissions==null||offer.Permissions!=null&&offer.Permissions.SequenceEqual(Permissions));
    // Once a day, to look for a new version or because of a failed download. At once when the reason for refusing it is gone.
    internal static bool Due(SyncAddonTry? tried,SyncExtensionOffer offer,DateTimeOffset now,string saker)=>
        tried==null||tried.Version!=null&&!tried.StillRefuses(offer,saker)||tried.When>now||now-tried.When>TimeSpan.FromDays(1);
}
