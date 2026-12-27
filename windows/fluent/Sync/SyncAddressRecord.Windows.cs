using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// A saved contact's fields as Saker Sync carries them. A contact can hold much more, such as a second email or a photo: that stays on this
// PC, and an edit from another device changes only the fields it is about.
internal static class SyncAddressRecord
{
    internal static string Label(SyncAddress a)=>new[]{Join(a.GivenName,a.FamilyName),a.Organisation,a.Email,a.AddressLine1}.Select(v=>Clean(v)).FirstOrDefault(v=>v!="")is {} label?label[..Math.Min(label.Length,512)]:"Contact";
    private static string Clean(string value)=>new string([..value.Select(c=>char.IsControl(c)?' ':c)]).Trim();
    private static string Join(string given,string family)=>(given+" "+family).Trim();
    // A name that is only known whole: its last word is the family name.
    private static (string Given,string Family) Split(string name){name=name.Trim();int space=name.LastIndexOf(' ');return space<0?(name,""):(name[..space].TrimEnd(),name[(space+1)..]);}
    private static (string First,string Second) Lines(string street){street=street.Replace("\r\n","\n").Trim('\n');int end=street.IndexOf('\n');return end<0?(street,""):(street[..end],street[(end+1)..].Replace('\n',' '));}
    private static string Street(string first,string second)=>second==""?first:first+"\n"+second;

    internal static SyncAddress Read(Guid id,AddressRecordReadLease lease)
    {
        if(lease.SourceFormat=="Chromium161"){
            string Token(ChromiumAddressSemantic semantic){
                foreach(var p in lease.Properties)if(AddressChromiumSemantics.TryDescribe(lease.SourceFormat,p,out var field)&&field!.Semantic==semantic&&!field.IsNull)return Encoding.UTF8.GetString(p.BinaryValue);
                return "";
            }
            var name=(Given:Token(ChromiumAddressSemantic.GivenName),Family:Token(ChromiumAddressSemantic.FamilyName));if(name==("",""))name=Split(Token(ChromiumAddressSemantic.FullName));
            var lines=Lines(Token(ChromiumAddressSemantic.StreetAddress));
            return new(id,name.Given,name.Family,Token(ChromiumAddressSemantic.Company),Token(ChromiumAddressSemantic.Email),Token(ChromiumAddressSemantic.WholePhone),lines.First,lines.Second,
                Token(ChromiumAddressSemantic.City),Token(ChromiumAddressSemantic.Region),Token(ChromiumAddressSemantic.PostalCode),Token(ChromiumAddressSemantic.CountryCode));
        }
        string Part(AddressFieldKind kind,int component=0)=>First(lease,kind) is {} p&&p.TextComponentCount>component?string.Join(", ",Enumerable.Range(0,p.TextItemCount(component)).Select(n=>Encoding.UTF8.GetString(p.TextUtf8(component,n)))):"";
        string full=Part(AddressFieldKind.FormattedName),family=Part(AddressFieldKind.StructuredName),given=Part(AddressFieldKind.StructuredName,1);
        // The whole name is what the editor shows, so it decides when the two differ.
        if(full.Trim()!=""&&(given+family==""||!full.Contains(given,StringComparison.Ordinal)||!full.Contains(family,StringComparison.Ordinal)))(given,family)=Split(full);
        var street=Lines(Part(AddressFieldKind.PostalAddress,2));string extended=Part(AddressFieldKind.PostalAddress,1);
        return new(id,given,family,Part(AddressFieldKind.Organization),Part(AddressFieldKind.Email),Part(AddressFieldKind.Telephone),street.First,street.Second==""?extended:street.Second,
            Part(AddressFieldKind.PostalAddress,3),Part(AddressFieldKind.PostalAddress,4),Part(AddressFieldKind.PostalAddress,5),Part(AddressFieldKind.PostalAddress,6));
    }
    private static AddressPropertyView? First(AddressRecordReadLease lease,AddressFieldKind kind)=>lease.Properties.FirstOrDefault(p=>p.Kind==kind&&(p.ValueKind is AddressValueKind.Text or AddressValueKind.TextList or AddressValueKind.StructuredText));

    internal static AddressRecordInput Create(SyncAddress a)
    {
        var properties=new List<AddressPropertyInput>();
        try{
            foreach(var (name,_,parts) in Parts(a))properties.Add(Property(name,"",[],Escaped(parts.Select(p=>p.Value)),name is "FN" or "EMAIL" or "TEL" or "NOTE"?AddressValueKind.Text:AddressValueKind.StructuredText));
            // The editor shows a field for each property there is.
            properties.Add(Property("NOTE","",[],"",AddressValueKind.Text));
            return new("This-browser",properties);
        }finally{foreach(var property in properties)property.Dispose();}
    }

    // Each vCard property with its components, in their places.
    private static (string Name,AddressFieldKind Kind,(int Component,string Value)[] Parts)[] Parts(SyncAddress a)=>[
        ("FN",AddressFieldKind.FormattedName,[(0,Join(a.GivenName,a.FamilyName))]),("N",AddressFieldKind.StructuredName,[(0,a.FamilyName),(1,a.GivenName),(2,""),(3,""),(4,"")]),
        ("ADR",AddressFieldKind.PostalAddress,[(0,""),(1,""),(2,Street(a.AddressLine1,a.AddressLine2)),(3,a.City),(4,a.Region),(5,a.Postcode),(6,a.Country)]),
        ("EMAIL",AddressFieldKind.Email,[(0,a.Email)]),("TEL",AddressFieldKind.Telephone,[(0,a.Phone)]),("ORG",AddressFieldKind.Organization,[(0,a.Organisation)])];

    internal static AddressRecordInput Edit(AddressRecordReadLease source,SyncAddress old,SyncAddress next)
    {
        var properties=new List<AddressPropertyInput>();
        try{
            if(source.SourceFormat=="Chromium161"){
                foreach(var p in source.Properties){
                    string? value=AddressChromiumSemantics.TryDescribe(source.SourceFormat,p,out var field)?field!.Semantic switch{
                        ChromiumAddressSemantic.GivenName when old.GivenName!=next.GivenName=>next.GivenName,ChromiumAddressSemantic.FamilyName when old.FamilyName!=next.FamilyName=>next.FamilyName,
                        ChromiumAddressSemantic.FullName when (old.GivenName,old.FamilyName)!=(next.GivenName,next.FamilyName)=>Join(next.GivenName,next.FamilyName),
                        ChromiumAddressSemantic.Company when old.Organisation!=next.Organisation=>next.Organisation,ChromiumAddressSemantic.Email when old.Email!=next.Email=>next.Email,
                        ChromiumAddressSemantic.WholePhone when old.Phone!=next.Phone=>next.Phone,
                        ChromiumAddressSemantic.StreetAddress when (old.AddressLine1,old.AddressLine2)!=(next.AddressLine1,next.AddressLine2)=>Street(next.AddressLine1,next.AddressLine2),
                        ChromiumAddressSemantic.City when old.City!=next.City=>next.City,ChromiumAddressSemantic.Region when old.Region!=next.Region=>next.Region,
                        ChromiumAddressSemantic.PostalCode when old.Postcode!=next.Postcode=>next.Postcode,ChromiumAddressSemantic.CountryCode when old.Country!=next.Country=>next.Country,_=>null}:null;
                    properties.Add(value==null?Copy(p):AddressChromiumSemantics.CreateEditedProperty(source.SourceFormat,p,Encoding.UTF8.GetBytes(value)));
                }
                return new(source.SourceFormat,properties,source.SourceModifiedUtc);
            }
            var was=Parts(old);var wanted=Parts(next);var changed=new Dictionary<AddressPropertyView,string>(ReferenceEqualityComparer.Instance);var missing=new List<(string Name,string Value)>();
            for(int i=0;i<wanted.Length;i++){
                if(was[i].Parts.SequenceEqual(wanted[i].Parts))continue;
                if(First(source,wanted[i].Kind) is not {} p){missing.Add((wanted[i].Name,Escaped(wanted[i].Parts.Select(v=>v.Value))));continue;}
                // Components it has beyond these, and lists in one component, stay.
                var components=new List<string>();
                for(int c=0;c<Math.Max(p.TextComponentCount,wanted[i].Parts.Length);c++){
                    string current=c<p.TextComponentCount?string.Join(',',Enumerable.Range(0,p.TextItemCount(c)).Select(n=>Escape(Encoding.UTF8.GetString(p.TextUtf8(c,n))))):"";
                    bool edited=c<wanted[i].Parts.Length&&was[i].Parts[c]!=wanted[i].Parts[c];components.Add(edited?Escape(wanted[i].Parts[c].Value):current);
                }
                // The second line may have come from the "extended" component, and is in the street from now on.
                if(p.Kind==AddressFieldKind.PostalAddress&&was[i].Parts[2]!=wanted[i].Parts[2])components[1]="";
                changed[p]=string.Join(';',components);
            }
            foreach(var p in source.Properties)properties.Add(changed.TryGetValue(p,out var value)?Property(p.Name,p.Group,p.Parameters,value,p.ValueKind):Copy(p));
            foreach(var (name,value) in missing)properties.Add(Property(name,"",[],value,name is "FN" or "EMAIL" or "TEL"?AddressValueKind.Text:AddressValueKind.StructuredText));
            return new(source.SourceFormat,properties,source.SourceModifiedUtc);
        }finally{foreach(var property in properties)property.Dispose();}
    }

    private static string Escape(string value)=>value.Replace("\\","\\\\").Replace(";","\\;").Replace(",","\\,").Replace("\r\n","\\n").Replace("\n","\\n").Replace("\r","\\n");
    private static string Escaped(IEnumerable<string> components)=>string.Join(';',components.Select(Escape));
    private static AddressPropertyInput Copy(AddressPropertyView p)=>Property(p.Name,p.Group,p.Parameters,null,p.ValueKind,p);
    private static AddressPropertyInput Property(string name,string group,IReadOnlyList<AddressParameterView> parameters,string? value,AddressValueKind kind,AddressPropertyView? source=null)
    {
        var copies=new List<AddressParameterInput>();var raw=value==null?source!.RawValue.ToArray():Encoding.UTF8.GetBytes(value);
        try{foreach(var p in parameters)copies.Add(new(p.Name,p.RawUtf8));return new(group,name,copies,raw,kind);}
        finally{foreach(var copy in copies)copy.Dispose();CryptographicOperations.ZeroMemory(raw);}
    }
}
