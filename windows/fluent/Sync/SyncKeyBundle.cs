using System.Security.Cryptography;

namespace SakerBrowser;

// The keys of one space. During a rotation (spec 3.5) records are sealed and named with the next ones.
internal sealed record SyncSpaceKeys(byte[] DataKey,byte[] IdKey,byte[]? DataKeyNext=null,byte[]? IdKeyNext=null)
{
    // Keys of rotations given up for a fresh one, newest last: only for step 2 of a rotation.
    internal IReadOnlyList<byte[]> DataKeysOld {get;init;}=[];
    internal bool Rotating=>DataKeyNext!=null;
    // The only key records are applied from (spec 3.3), and the one new ones are sealed with.
    internal byte[] ActiveData=>DataKeyNext??DataKey;
    internal byte[] ActiveId=>IdKeyNext??IdKey;
    internal string Id(string collection,string naturalKey)=>SyncCrypto.RecordId(ActiveId,collection,naturalKey);

    // Names a key in the state file without giving it away.
    internal static string Mark(byte[] key)=>Convert.ToHexStringLower(SyncCrypto.Hkdf(key,"saker-sync v2 key mark",16));

    internal byte[]? Open(SyncEnvelope record)=>record.Nonce==null?null:SyncCrypto.Open(record.Nonce,record.Ciphertext,ActiveData,SyncCrypto.RecordAad(record.Space,record.Collection,record.Id));
    // With a key from before the rotation: only for step 2, and for showing a space's name.
    internal byte[]? OpenOlder(SyncEnvelope record)
    {
        var aad=SyncCrypto.RecordAad(record.Space,record.Collection,record.Id);
        return Rotating?DataKeysOld.Reverse().Prepend(DataKey).Select(key=>SyncCrypto.Open(record.Nonce,record.Ciphertext,key,aad)).FirstOrDefault(p=>p!=null):null;
    }
    internal SyncEnvelope Seal(string space,string collection,string id,byte[] payload,bool deleted,long? ifCursor=null)
    {
        var box=SyncCrypto.Seal(payload,ActiveData,SyncCrypto.RecordAad(space,collection,id));
        return new(space,collection,id,box.Nonce,box.Ciphertext,deleted){IfCursor=ifCursor};
    }
}

internal sealed record SyncRotation(string? Device,long? Started);

// The account's key bundle (spec 3.2). Never changed once made; fields Saker doesn't know are kept when it is rewritten.
internal sealed class SyncKeyBundle
{
    // The most keys of given-up rotations a space keeps.
    internal const int MaxOldKeys=16;
    // An unfinished rotation of another device is taken over after this long; longer by a device that was away.
    internal const long Takeover=15*60*1000,TakeoverAfterAbsence=24*3600*1000L;
    private readonly SyncJson json;
    internal IReadOnlyDictionary<string,SyncSpaceKeys> Spaces {get;}
    internal long Revision=>json["revision"]?.Int??0;
    internal byte[] Plaintext=>json.Canonical();

    private SyncKeyBundle(SyncJson json)
    {
        this.json=json;
        var spaces=new Dictionary<string,SyncSpaceKeys>(StringComparer.Ordinal);
        // A space whose keys can't all be read can't be used safely: records may already be sealed with the one that can't.
        foreach(var (id,entry) in json["spaces"]!.Fields!)if(Keys(entry) is {} keys)spaces[id]=keys;
        Spaces=spaces;
    }

    internal static SyncKeyBundle Empty()=>new(SyncJson.Of(("v",SyncJson.Of(2)),("spaces",SyncJson.Of())));
    internal static SyncKeyBundle Read(byte[] plaintext)=>
        SyncJson.Parse(plaintext) is {} json&&json["v"]?.Int>=2&&json["spaces"]?.Fields!=null?new(json):throw new SyncException(SyncError.DamagedBundle);

    private static byte[]? Key(SyncJson? value)
    {
        if(value?.Text is not {} text)return null;
        try{return Convert.FromBase64String(text) is {Length:32} key?key:null;}catch(FormatException){return null;}
    }
    private static SyncSpaceKeys? Keys(SyncJson entry)
    {
        if(Key(entry["dataKey"]) is not {} data||Key(entry["idKey"]) is not {} id)return null;
        byte[]? dataNext=Key(entry["dataKeyNext"]),idNext=Key(entry["idKeyNext"]);
        // Never one without the other.
        if((entry["dataKeyNext"]!=null)!=(dataNext!=null)||(entry["idKeyNext"]!=null)!=(idNext!=null)||(dataNext!=null)!=(idNext!=null))return null;
        var old=new List<byte[]>();
        if(entry["dataKeysOld"] is {} list){
            if(list.Items is not {Count:<=MaxOldKeys} items)return null;
            foreach(var item in items)if(Key(item) is {} key)old.Add(key);else return null;
        }
        return new(data,id,dataNext,idNext){DataKeysOld=old};
    }

    private SyncKeyBundle Change(string space,SyncJson? entry)=>new(json.With(("spaces",json["spaces"]!.With((space,entry)))));
    private static SyncJson Random()=>SyncJson.Of(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    internal SyncKeyBundle AddSpace(out string id)
    {
        id=Guid.NewGuid().ToString("D");
        return Change(id,SyncJson.Of(("dataKey",Random()),("idKey",Random())));
    }
    internal SyncKeyBundle RemoveSpace(string id)=>Change(id,null);

    // MARK: Key rotation (spec 3.5)

    // Step 1: new keys for every space. A rotation still under way is given up, never reused: whoever it was meant to keep out may
    // have seen its keys. In spaces this device isn't linked to, it isn't named, so that others go on at once.
    internal SyncKeyBundle StartRotation(string device,string? linkedSpace,long now)
    {
        var bundle=this;
        foreach(var (id,keys) in Spaces){
            var entry=json["spaces"]![id]!.With(("dataKeyNext",Random()),("idKeyNext",Random()),
                ("rotation",id==linkedSpace?SyncJson.Of(("device",SyncJson.Of(device)),("started",SyncJson.Of(now))):SyncJson.Of(("started",SyncJson.Of(now)))));
            if(keys.DataKeyNext is {} pending)
                entry=entry.With(("dataKeysOld",SyncJson.Of(keys.DataKeysOld.Append(pending).TakeLast(MaxOldKeys).Select(Convert.ToBase64String))));
            bundle=bundle.Change(id,entry);
        }
        return bundle;
    }

    // Step 3, if the space's next key is still the one its records were sealed with. Otherwise null.
    internal SyncKeyBundle? FinishRotation(string space,byte[] sealedWith)
    {
        if(!Spaces.TryGetValue(space,out var keys)||keys.DataKeyNext==null||!keys.DataKeyNext.AsSpan().SequenceEqual(sealedWith))return null;
        var entry=json["spaces"]![space]!;
        return Change(space,entry.With(("dataKey",entry["dataKeyNext"]),("idKey",entry["idKeyNext"]),("dataKeyNext",null),("idKeyNext",null),("dataKeysOld",null),("rotation",null)));
    }

    internal SyncRotation Rotation(string space)=>new(json["spaces"]![space]?["rotation"]?["device"]?.Text,json["spaces"]![space]?["rotation"]?["started"]?.Int);

    // MARK: Wrapping

    internal SyncWrappedBundle Seal(byte[] masterKey,long revision,out SyncKeyBundle stored)
    {
        // The revision is inside too, so a server can't give an old bundle a new number.
        stored=new(json.With(("v",SyncJson.Of(Math.Max(2,json["v"]?.Int??2))),("revision",SyncJson.Of(revision))));
        var box=SyncCrypto.Seal(stored.Plaintext,masterKey,SyncCrypto.BundleAad);
        return new(box.Nonce,box.Ciphertext,revision);
    }

    // Null when the key doesn't open it.
    internal static SyncKeyBundle? Open(SyncWrappedBundle wrapped,byte[] masterKey)
    {
        if(SyncCrypto.Open(wrapped.Nonce,wrapped.Ciphertext,masterKey,SyncCrypto.BundleAad) is not {} plaintext)return null;
        var bundle=Read(plaintext);
        if(bundle.Revision!=wrapped.Revision)throw new SyncException(SyncError.BundleMismatch);
        // Revisions count up from 1; one no account reaches would overflow when the next is written.
        return bundle.Revision is >=1 and <1L<<53?bundle:throw new SyncException(SyncError.DamagedBundle);
    }
}

// What a signed-in profile keeps secret (spec 8): never the passphrase or anything that signs in.
internal sealed record SyncSecrets(string? Token,byte[] MasterKey,byte[] Bundle,byte[] LocalKey)
{
    // While a passphrase change is under way: the new master key, in case the server's answer is lost.
    internal byte[]? NextMasterKey {get;init;}

    internal byte[] Encode()
    {
        static SyncJson? Base64(byte[]? bytes)=>bytes==null?null:SyncJson.Of(Convert.ToBase64String(bytes));
        return SyncJson.Of().With(("token",Token==null?null:SyncJson.Of(Token)),("masterKey",Base64(MasterKey)),("bundle",Base64(Bundle)),("localKey",Base64(LocalKey)),("nextMasterKey",Base64(NextMasterKey))).Canonical();
    }
    internal static SyncSecrets Decode(byte[] data)
    {
        var json=SyncJson.Parse(data);byte[]? Bytes(string name)=>json?[name]?.Text is {} text?Convert.FromBase64String(text):null;
        try{
            return Bytes("masterKey") is {Length:32} master&&Bytes("bundle") is {} bundle&&Bytes("localKey") is {Length:32} local
                ?new(json!["token"]?.Text,master,bundle,local){NextMasterKey=Bytes("nextMasterKey")}:throw new SyncException(SyncError.SecretStore);
        }catch(FormatException error){throw new SyncException(SyncError.SecretStore,error);}
    }
}

// Where SyncSecrets are kept: DPAPI for the current user in the app, memory in tests. Used off the UI thread.
internal interface ISyncSecretStore
{
    SyncSecrets? Load();
    void Save(SyncSecrets secrets);
    void Delete();
}

internal sealed class MemorySyncSecretStore : ISyncSecretStore
{
    private byte[]? data;
    public SyncSecrets? Load()=>data==null?null:SyncSecrets.Decode(data);
    public void Save(SyncSecrets secrets)=>data=secrets.Encode();
    public void Delete()=>data=null;
}
