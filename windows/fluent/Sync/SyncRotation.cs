namespace SakerBrowser;

internal sealed record SyncResealed(IReadOnlyList<IReadOnlyList<SyncEnvelope>> Groups,int Unknown,int TooLarge);

// Changing a space's keys (spec section 3.5).
internal sealed partial class SyncEngine
{
    // From now on these keys. What is saved by record id moves to the new ids first, stamps unchanged (step 4).
    internal void Use(SyncSpaceKeys keys)
    {
        Keys=keys;string mark=SyncSpaceKeys.Mark(keys.ActiveId);
        if(State.IdMark==mark)return;
        readingIds.Clear();
        if(State.IdMark!=""){
            var moved=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var (name,record) in State.Records.ToArray())if(record.Key!=null){
                State.Records.Remove(name);var again=record.Moved(keys.Id(record.Collection,record.Key));
                string to=SyncState.Name(again.Collection,again.Id);State.Records[to]=again;moved[name]=to;
            }
            foreach(var (name,known) in State.Known.ToArray())if(known.Key!=null){
                State.Known.Remove(name);string collection=name[..name.IndexOf('/')];
                State.Known[SyncState.Name(collection,keys.Id(collection,known.Key))]=known;
            }
            foreach(var (old,to) in State.OldIds.ToArray())if(moved.TryGetValue(to,out var latest))State.OldIds[old]=latest;
            foreach(var (old,to) in moved)State.OldIds[old]=to;
        }
        State.IdMark=mark;
    }

    // Remembers a rotation as this device first saw it.
    internal void NoteRotation(SyncRotation rotation,long now)
    {
        string mark=Keys.DataKeyNext is {} next?SyncSpaceKeys.Mark(next):"";
        if(State.RotationMark==mark)return;
        State.RotationMark=mark;State.RotationSeen=now;
        // It may have missed much, so others go first.
        State.RotationLate=mark!=""&&State.LastSync<(rotation.Started??now)-86_400_000;
    }

    internal bool RotationForced=>Keys.DataKeyNext is {} next&&State.ForcedMark==SyncSpaceKeys.Mark(next);
    internal bool OwesFullResync=>State.Merged&&!Keys.Rotating&&State.ResyncMark!=SyncSpaceKeys.Mark(Keys.DataKey);

    // Whether this device may do steps 2 and 3 now.
    internal bool MayFinish(SyncRotation rotation,long now)
    {
        if(!Keys.Rotating)return false;
        if(RotationForced)return true;
        long started=rotation.Started??State.RotationSeen;
        if(!State.Merged||State.Joined>started)return false;
        long wait=rotation.Device==State.Clock.Device?0:State.RotationLate?SyncKeyBundle.TakeoverAfterAbsence:rotation.Device==null?0:SyncKeyBundle.Takeover;
        // A start in this clock's future counts from when it was first seen.
        return now-Math.Min(started,State.RotationSeen)>=wait;
    }

    private static byte[] Void(string stamp)=>SyncJson.Of(("v",SyncJson.Of(2)),("changed",Str(stamp)),("deleted",SyncJson.True),("void",SyncJson.True)).Canonical();

    // Step 2: every record this device knows, sealed with the next key and under its new id; a void record for every other one. Each group
    // goes in one batch. Nothing is sent over a record that was written since it was read.
    internal SyncResealed Reseal(IEnumerable<SyncEnvelope> records,int maxRecordBytes,long now)
    {
        var groups=new List<IReadOnlyList<SyncEnvelope>>();int unknown=0,tooLarge=0;string stamp=State.Clock.Tick(now);bool trust=RotationForced;
        foreach(var record in records){
            if(record.Space!=Space||Keys.Open(record)!=null)continue;
            string collection=record.Collection,id=record.Id;
            var empty=Keys.Seal(Space,collection,id,Void(stamp),true,record.Cursor);
            var bytes=Keys.OpenOlder(record);var payload=bytes==null?null:SyncJson.Parse(bytes);
            if(payload?.Fields==null||(payload["deleted"]?.Flag==true)!=record.Deleted||payload["void"]?.Flag==true){groups.Add([empty]);continue;}
            var hash=SyncCrypto.Digest(bytes);var key=payload["key"]?.Text;
            bool natural=payload["key"]!=null||Natural.Contains(collection),wasNamed=true;
            if(key!=null)wasNamed=SyncCrypto.RecordId(Keys.IdKey,collection,key)==id||!OpensWith(Keys.DataKey,record);
            else if(natural&&payload["v"]?.Int==1){
                // From version 1: the key is found from the payload, or among the names of the settings.
                bool Matches(string? name)=>name!=null&&SyncCrypto.RecordId(Keys.IdKey,collection,name)==id;
                key=collection==Settings?SyncSettings.Names.Append(SyncSettings.HistoryClear).FirstOrDefault(Matches):record.Deleted?null:NaturalKey(collection,payload) is {} from&&Matches(from)?from:null;
                if(key==null&&record.Deleted&&State.OldIds.TryGetValue(SyncState.Name(collection,id),out var moved))key=State.Records.GetValueOrDefault(moved)?.Key;
                if(key!=null)bytes=payload.With(("key",Str(key)),("v",SyncJson.Of(2))).Canonical();
                else wasNamed=record.Deleted;
            }else if(natural)wasNamed=false;
            string to=key==null?id:Keys.Id(collection,key);
            if(!wasNamed||!(trust||IsKnown(collection,id,to,hash,record.Deleted))){groups.Add([empty]);unknown++;continue;}
            if(bytes!.Length+16>maxRecordBytes){groups.Add([empty]);tooLarge++;continue;}
            groups.Add(to==id?[Keys.Seal(Space,collection,id,bytes,record.Deleted,record.Cursor)]:[Keys.Seal(Space,collection,to,bytes,record.Deleted,0),empty]);
        }
        return new(groups,unknown,tooLarge);
    }

    private static bool OpensWith(byte[] key,SyncEnvelope record)=>SyncCrypto.Open(record.Nonce,record.Ciphertext,key,SyncCrypto.RecordAad(record.Space,record.Collection,record.Id))!=null;

    private bool IsKnown(string collection,string id,string to,UInt128 hash,bool deleted)
    {
        if(collection==History){
            if(SyncText.Uuid(id) is not {} visit)return false;
            return deleted?State.History.Deleted.ContainsKey(visit)||State.History.Deletions.Contains(visit):State.History.Known.TryGetValue(visit,out var seen)&&seen.Hash==hash;
        }
        // Only the latest version counts: one this device has replaced and not sent yet is sent afterwards.
        string name=SyncState.Name(collection,to);
        return State.Known.TryGetValue(name,out var known)&&known.Hash==hash&&!(State.Records.TryGetValue(name,out var own)&&own.Dirty&&own.Payload!=null&&SyncCrypto.Digest(own.Payload)!=hash);
    }

    private static string? NaturalKey(string collection,SyncJson payload)=>collection switch{
        ReadingList=>payload["url"]?.Text is {} url?SyncCrypto.NormalisedUrl(url):null,
        Extensions=>payload["kind"]?.Text is {} kind&&payload["id"]?.Text is {} id?kind+":"+id:null,
        Profile=>Profile,
        Tabs=>SyncStamp.Parse(payload["changed"]?.Text)?.Device,
        _=>null,
    };
}
