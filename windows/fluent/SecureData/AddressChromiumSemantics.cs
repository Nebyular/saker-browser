using System.Buffers.Text;
using System.Security.Cryptography;

namespace SakerBrowser;

internal enum ChromiumAddressSemantic
{
    HonorificPrefix,GivenName,MiddleName,FamilyName,FullName,FirstFamilyName,FamilyNameConjunction,SecondFamilyName,AlternativeFullName,AlternativeGivenName,AlternativeFamilyName,
    StreetAddress,StreetName,StreetLocation,HouseNumber,HouseNumberAndApartment,Subpremise,DependentLocality,City,Region,PostalCode,PostalCodePrefix,PostalCodeSuffix,PostalCodeAndCity,SortingCode,CountryCode,Apartment,ApartmentNumber,ApartmentType,Floor,Overflow,Landmark,OverflowAndLandmark,BetweenStreetsOrLandmark,BetweenStreets,FirstBetweenStreet,SecondBetweenStreet,AdministrativeLevel2,StreetLocationAndLocality,
    Email,WholePhone,Company
}
internal enum AddressCurrentVerification { Unverified }
internal sealed record ChromiumAddressField(int SourceType,ChromiumAddressSemantic Semantic,string Label,bool IsNull,bool OriginalWasNull,bool IsUserEdited,long? SourceVerificationStatus)
{
    // Imported source assertions/observations are provenance, never a current
    // permission or a promise that this browser independently verified a field.
    internal AddressCurrentVerification CurrentVerification=>AddressCurrentVerification.Unverified;
}

// One authoritative value per token: BinaryValue holds canonical UTF8, not a
// second FN/ADR shadow. Access remains owned by the existing gated read lease.
internal static class AddressChromiumSemantics
{
    private static readonly IReadOnlyDictionary<int,(ChromiumAddressSemantic Semantic,string Label)> Fields=new Dictionary<int,(ChromiumAddressSemantic,string)>{
        [110]=(ChromiumAddressSemantic.HonorificPrefix,"Name prefix"),[3]=(ChromiumAddressSemantic.GivenName,"Given name"),[4]=(ChromiumAddressSemantic.MiddleName,"Middle name"),[5]=(ChromiumAddressSemantic.FamilyName,"Family name"),[7]=(ChromiumAddressSemantic.FullName,"Full name"),
        [107]=(ChromiumAddressSemantic.FirstFamilyName,"First family name"),[108]=(ChromiumAddressSemantic.FamilyNameConjunction,"Family name conjunction"),[109]=(ChromiumAddressSemantic.SecondFamilyName,"Second family name"),[163]=(ChromiumAddressSemantic.AlternativeFullName,"Alternative full name"),[164]=(ChromiumAddressSemantic.AlternativeGivenName,"Alternative given name"),[165]=(ChromiumAddressSemantic.AlternativeFamilyName,"Alternative family name"),
        [77]=(ChromiumAddressSemantic.StreetAddress,"Street address"),[103]=(ChromiumAddressSemantic.StreetName,"Street name"),[142]=(ChromiumAddressSemantic.StreetLocation,"Street location"),[104]=(ChromiumAddressSemantic.HouseNumber,"House number"),[153]=(ChromiumAddressSemantic.HouseNumberAndApartment,"House number and apartment"),[105]=(ChromiumAddressSemantic.Subpremise,"Subpremise"),[81]=(ChromiumAddressSemantic.DependentLocality,"Dependent locality"),[33]=(ChromiumAddressSemantic.City,"City"),[34]=(ChromiumAddressSemantic.Region,"Region"),[35]=(ChromiumAddressSemantic.PostalCode,"Postal code"),[201]=(ChromiumAddressSemantic.PostalCodePrefix,"Postal code prefix"),[202]=(ChromiumAddressSemantic.PostalCodeSuffix,"Postal code suffix"),[207]=(ChromiumAddressSemantic.PostalCodeAndCity,"Postal code and city"),[79]=(ChromiumAddressSemantic.SortingCode,"Sorting code"),[36]=(ChromiumAddressSemantic.CountryCode,"Country code"),[156]=(ChromiumAddressSemantic.Apartment,"Apartment"),[32]=(ChromiumAddressSemantic.ApartmentNumber,"Apartment number"),[157]=(ChromiumAddressSemantic.ApartmentType,"Apartment type"),[116]=(ChromiumAddressSemantic.Floor,"Floor"),[135]=(ChromiumAddressSemantic.Overflow,"Additional address detail"),[136]=(ChromiumAddressSemantic.Landmark,"Landmark"),[140]=(ChromiumAddressSemantic.OverflowAndLandmark,"Additional detail and landmark"),[144]=(ChromiumAddressSemantic.BetweenStreetsOrLandmark,"Between streets or landmark"),[143]=(ChromiumAddressSemantic.BetweenStreets,"Between streets"),[151]=(ChromiumAddressSemantic.FirstBetweenStreet,"First between street"),[152]=(ChromiumAddressSemantic.SecondBetweenStreet,"Second between street"),[141]=(ChromiumAddressSemantic.AdministrativeLevel2,"Administrative area level2"),[145]=(ChromiumAddressSemantic.StreetLocationAndLocality,"Street location and locality"),
        [9]=(ChromiumAddressSemantic.Email,"Email"),[14]=(ChromiumAddressSemantic.WholePhone,"Phone"),[60]=(ChromiumAddressSemantic.Company,"Company")
    };
    internal static IReadOnlyCollection<int> StoredTypes {get;}=Array.AsReadOnly(Fields.Keys.Order().ToArray());
    internal static bool TryDescribe(string sourceFormat,AddressPropertyView property,out ChromiumAddressField? field)
    {
        field=null;if(sourceFormat!="Chromium161" || property.Name!="X-CHROMIUM-TOKEN" || property.ValueKind!=AddressValueKind.Binary)return false;
        var type=Number(Required(property,"X-TYPE"));if(type<0 || type>int.MaxValue || property.Group!="token"+type.ToString(System.Globalization.CultureInfo.InvariantCulture))throw Invalid();
        if(!Fields.TryGetValue((int)type,out var mapped))return false;
        var isNull=Boolean(Required(property,"X-IS-NULL"));var original=Optional(property,"X-SOURCE-IS-NULL");var edited=Optional(property,"X-USER-EDITED");var current=Optional(property,"X-CURRENT-VERIFICATION");
        if(current!=null && !current.RawUtf8.SequenceEqual("0"u8))throw Invalid();
        var statusNull=Boolean(Required(property,"X-STATUS-IS-NULL"));var status=Required(property,"X-VERIFICATION-STATUS");long? verification=statusNull?null:Number(status);if(statusNull && status.Length!=0)throw Invalid();
        var raw=property.BinaryValue;ValidateText(raw);if(isNull && raw.Length!=0)throw Invalid();
        field=new((int)type,mapped.Semantic,mapped.Label,isNull,original==null?isNull:Boolean(original.RawUtf8),edited!=null&&Boolean(edited.RawUtf8),verification);return true;
    }
    internal static ReadOnlySpan<byte> CanonicalUtf8(string sourceFormat,AddressPropertyView property)
    {if(!TryDescribe(sourceFormat,property,out _))throw new InvalidOperationException("This source property is not supported editable contact text");return property.BinaryValue;}

    // Copies one canonical property. Other source properties/observations must
    // be retained by the editor. Explicit empty edit becomes empty TEXT, never
    // SQL NULL. Original verification/NULL metadata remains historical evidence.
    internal static AddressPropertyInput CreateEditedProperty(string sourceFormat,AddressPropertyView property,ReadOnlySpan<byte> replacementUtf8)
    {
        if(!TryDescribe(sourceFormat,property,out var field))throw new InvalidOperationException("This source property is not supported editable contact text");ValidateText(replacementUtf8);
        var unchanged=!field!.IsNull && replacementUtf8.SequenceEqual(property.BinaryValue);var parameters=new List<AddressParameterInput>();byte[]? encoded=null;
        try{
            foreach(var parameter in property.Parameters){
                if(!unchanged && parameter.Name is "X-IS-NULL" or "X-USER-EDITED" or "X-CURRENT-VERIFICATION")continue;
                parameters.Add(new(parameter.Name,parameter.RawUtf8));
            }
            if(!unchanged){
                parameters.Add(new("X-IS-NULL","0"u8));parameters.Add(new("X-USER-EDITED","1"u8));parameters.Add(new("X-CURRENT-VERIFICATION","0"u8));
                if(Optional(property,"X-SOURCE-IS-NULL")==null)parameters.Add(new("X-SOURCE-IS-NULL",field.OriginalWasNull?"1"u8:"0"u8));
            }
            if(unchanged)return new(property.Group,property.Name,parameters,property.RawValue,property.ValueKind);
            encoded=new byte[System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(replacementUtf8.Length)];System.Buffers.Text.Base64.EncodeToUtf8(replacementUtf8,encoded,out _,out var written);
            return new(property.Group,property.Name,parameters,encoded.AsSpan(0,written),AddressValueKind.Binary);
        }finally{foreach(var parameter in parameters)parameter.Dispose();if(encoded!=null)CryptographicOperations.ZeroMemory(encoded);}
    }
    private static void ValidateText(ReadOnlySpan<byte> bytes){if(bytes.Length>32768)throw new ArgumentException("Contact source text exceeds its byte limit");AddressPayload.Utf8.GetCharCount(bytes);foreach(var b in bytes)if(b<32 && b is not (9 or 10 or 13) || b==127)throw new ArgumentException("Contact source text contains unsupported controls");}
    private static long Number(ReadOnlySpan<byte> bytes){if(!Utf8Parser.TryParse(bytes,out long value,out var read) || read!=bytes.Length)throw Invalid();return value;}
    private static bool Boolean(ReadOnlySpan<byte> bytes)=>bytes.SequenceEqual("0"u8)?false:bytes.SequenceEqual("1"u8)?true:throw Invalid();
    private static ReadOnlySpan<byte> Required(AddressPropertyView property,string name)=>(Optional(property,name)??throw Invalid()).RawUtf8;
    private static AddressParameterView? Optional(AddressPropertyView property,string name){AddressParameterView? result=null;foreach(var parameter in property.Parameters)if(parameter.Name==name){if(result!=null)throw Invalid();result=parameter;}return result;}
    private static InvalidDataException Invalid()=>new("Unsupported or inconsistent contact source token metadata");
}
