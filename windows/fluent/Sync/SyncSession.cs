using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace SakerBrowser;

// A profile's link to an account and a space. Kept with the sync state; the token and keys are in the ISyncSecretStore.
internal sealed record SyncLink(SyncServerAddress Server,string Username,string DeviceId,string DeviceName)
{
    internal long BundleRevision {get;init;}
    // Null until the user picks a space for this profile.
    internal string? Space {get;init;}
    // A device was removed and the keys haven't been changed yet: the next sync does it (spec 3.5).
    internal bool RotationPending {get;init;}
    // "Install extensions from my other devices" (spec 5.10): this device's own choice.
    internal bool InstallExtensions {get;init;}=true;
    // The salt the passphrase was last hashed with (not a secret), and the one of a change whose answer hasn't come.
    internal byte[] Salt {get;init;}=[];
    internal byte[]? NextSalt {get;init;}

    internal SyncJson Encode()
    {
        static SyncJson? Base64(byte[]? data)=>data==null?null:SyncJson.Of(Convert.ToBase64String(data));
        return SyncJson.Of(("server",SyncJson.Of(Server.Url.AbsoluteUri)),("username",SyncJson.Of(Username)),("device",SyncJson.Of(DeviceId)),("deviceName",SyncJson.Of(DeviceName)),
            ("bundleRevision",SyncJson.Of(BundleRevision)),("rotationPending",SyncJson.Of(RotationPending)),("installExtensions",SyncJson.Of(InstallExtensions))).With(("pin",Server.Pin==null?null:SyncJson.Of(Server.Pin)),
            ("space",Space==null?null:SyncJson.Of(Space)),("salt",Base64(Salt)),("nextSalt",Base64(NextSalt)));
    }
    internal static SyncLink? Decode(SyncJson? json)
    {
        if(json?["server"]?.Text is not {} server||json["username"]?.Text is not {} username||json["device"]?.Text is not {} device||json["salt"]?.Text is not {} salt)return null;
        try{
            return new(new(SyncServerAddress.Parse(server),json["pin"]?.Text),username,device,json["deviceName"]?.Text??""){BundleRevision=json["bundleRevision"]?.Int??0,Space=json["space"]?.Text,
                InstallExtensions=json["installExtensions"]?.Flag??true,RotationPending=json["rotationPending"]?.Flag==true,Salt=Convert.FromBase64String(salt),NextSalt=json["nextSalt"]?.Text is {} next?Convert.FromBase64String(next):null};
        }catch(Exception error) when(error is SyncException or FormatException){return null;}
    }
}

// What a first sync will do (spec 6.3), shown before anything is sent. Counts are by collection.
internal sealed record SyncFirstSyncPlan(IReadOnlyList<SyncEnvelope> Records,long Cursor,string KeyMark,IReadOnlyDictionary<string,int> Uploads,IReadOnlyDictionary<string,int> Downloads,int Skipped)
{
    // Local visits that commands and deletions in the space remove, and ones older than the space keeps.
    internal int RemovedVisits {get;init;}
    internal int PrunedVisits {get;init;}
    // The space's history limit, when it differs from this profile's.
    internal long? RetentionDays {get;init;}
    // The space's name, when it isn't this profile's.
    internal string? ProfileName {get;init;}
    // Add-ons in the space that this device would install (those with permissions) or offer (spec 5.10). Empty when this device's own list
    // wasn't loaded yet: they are then only offered later.
    internal IReadOnlyList<SyncExtensionOffer> Extensions {get;init;}=[];
}

internal sealed record SyncSpaceSummary(string Id,string Name,string? Colour,bool LinkedElsewhere);
internal sealed record SyncReport(int Received,int Sent,int Skipped);

// What Settings › Sync shows, as of the last thing the session did.
internal sealed record SyncStatus
{
    internal SyncLink? Link {get;init;}
    internal bool SignedIn {get;init;}
    internal bool NeedsFirstSync {get;init;}
    // The space's keys are being changed. This device's own changes still sync.
    internal bool Rotating {get;init;}
    internal DateTimeOffset? LastSync {get;init;}
    internal int Skipped {get;init;}
    // Records waiting that are larger than the server takes, and ones kept but not shown because a list here is full.
    internal int TooLarge {get;init;}
    internal int OverLimit {get;init;}
    // The keys on this device can't be read, so nothing works until sync is set up again.
    internal bool KeysUnreadable {get;init;}
}

// One profile's sync with one account and space. Every operation runs off the calling thread, one after another: each may change the keys,
// and none may write back what another replaced. TurnOff stops the others first.
internal sealed class SyncSession : IDisposable
{
    private static readonly byte[] StateAad="saker-sync state"u8.ToArray();
    private readonly string? file;private readonly ISyncSecretStore store;private readonly ISyncLocalStore local;
    private readonly Func<string?,bool,SyncTransport> connect;private readonly Func<long> clock;
    private readonly SemaphoreSlim turn=new(1,1);private CancellationTokenSource lifetime=new();
    // What the user did to the history, or with a suggestion, since the last look, in order. Added from any thread. Also in a file until the
    // state that has it is saved: a visit that is missing here doesn't say that it was deleted.
    private sealed record Note(IReadOnlyCollection<Guid>? Deleted,long After=0,long Before=0,string? Dismissed=null);
    private readonly Lock noteGate=new();private readonly List<Note> notes=[];private int noteLines;private bool notesRead,noted;
    // Beside `file`: those notes, the records being applied, and a sign that the profile was restored (ProfileStore).
    private readonly string? noteFile,applyingFile,restoredFile;
    // Records from `applyingFile` that Capture still has to look at.
    private List<SyncRecord>? recovered;private bool unreadable;

    // Only touched while holding `turn`.
    private bool loaded;private SyncLink? link;private SyncSecrets? secrets;private SyncEngine? engine;private SyncClient? client;
    private SyncLimits limits=new();private bool asked;private int skipped,tooLarge,overLimit;private bool retriedFuture;private long lastMeasured,lastTicks;

    internal SyncStatus Status {get;private set;}=new();
    // Other profiles' spaces on this device, which this one may not use (spec 4).
    internal Func<IReadOnlySet<string>> SpacesLinkedElsewhere {get;set;}=()=>new HashSet<string>();

    internal SyncSession(string? file,ISyncSecretStore store,ISyncLocalStore local,Func<string?,bool,SyncTransport>? connect=null,Func<long>? clock=null)
    {
        this.file=file;noteFile=Path.ChangeExtension(file,".notes");applyingFile=Path.ChangeExtension(file,".applying");restoredFile=Path.ChangeExtension(file,".restored");this.store=store;this.local=local;this.clock=clock??SyncStamp.Now;
        this.connect=connect??((pin,oneKey)=>new SyncTlsTransport(pin,oneKey));
    }
    public void Dispose(){lifetime.Cancel();client?.Dispose();}

    // MARK: One at a time

    private async Task<T> Exclusive<T>(Func<CancellationToken,Task<T>> body,CancellationToken cancellation)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellation,lifetime.Token);var token=linked.Token;
        await turn.WaitAsync(token).ConfigureAwait(false);
        try{
            return await Task.Run(async ()=>{
                Load();
                try{return await body(token).ConfigureAwait(false);}
                catch(SyncException error) when(error.Error==SyncError.SignedOut&&secrets?.Token!=null){
                    // The keys and the link are kept for signing in again.
                    secrets=secrets with{Token=null};store.Save(secrets);client?.Dispose();client=null;throw;
                }
            },token).ConfigureAwait(false);
        }finally{Publish();turn.Release();}
    }
    private Task Exclusive(Func<CancellationToken,Task> body,CancellationToken cancellation)=>Exclusive(async token=>{await body(token).ConfigureAwait(false);return true;},cancellation);

    private void Publish()=>Status=new(){Link=link,SignedIn=secrets?.Token!=null,NeedsFirstSync=link?.Space!=null&&engine?.State.Merged!=true,Rotating=engine?.Keys.Rotating==true,
        LastSync=engine?.State.LastSync is >0 and {} last?DateTimeOffset.FromUnixTimeMilliseconds(last):null,Skipped=skipped,TooLarge=tooLarge,OverLimit=overLimit,KeysUnreadable=unreadable};

    // MARK: Saving

    // Reads what was saved, once. A file that can't be read is set aside, never overwritten.
    private void Load()
    {
        if(loaded)return;
        link=null;secrets=null;engine=null;recovered=null;unreadable=false;SyncState? state=null;ReadNotes();
        if(file!=null&&File.Exists(file)){
            var saved=SyncJson.Parse(File.ReadAllBytes(file));link=SyncLink.Decode(saved?["link"]);
            if(link==null)SetAside();
            else{
                try{secrets=store.Load();}catch(SyncException){unreadable=true;throw;}
                if(secrets!=null&&saved?["state"]?.Text is {} box){
                    try{
                        var data=Convert.FromBase64String(box);
                        state=SyncCrypto.Open(data[..12],data[12..],secrets.LocalKey,StateAad) is {} plain?SyncState.Decode(plain):null;
                    }catch(Exception error) when(error is FormatException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException){state=null;}
                    if(state==null)SetAside();
                }
            }
        }
        loaded=true;
        if(link==null||secrets==null)return;
        var bundle=SyncKeyBundle.Read(secrets.Bundle);
        // The keys are saved first, so they may be newer than the link.
        link=link with{BundleRevision=Math.Max(link.BundleRevision,bundle.Revision)};
        if(link.Space is {} space&&bundle.Spaces.TryGetValue(space,out var keys)){
            engine=new(space,keys,state??new(link.DeviceId),link.DeviceName,local.AcceptsSetting);engine.NoteRotation(bundle.Rotation(space),clock());
        }
        // The profile was lost or replaced by an older copy, and Saker stopped before that was dealt with.
        if(File.Exists(restoredFile)){engine?.Reset();ClearNotes();Save();File.Delete(restoredFile);}
        else if(engine?.State.Merged==true)recovered=ReadApplying();
    }

    private void SetAside()
    {
        SyncLog.Write("The saved sync state was unreadable and was set aside");
        File.Copy(file!,Path.ChangeExtension(file!,$".damaged-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.json"),true);
    }

    private void Save()
    {
        if(file==null)return;
        if(link==null){File.Delete(file);File.Delete(applyingFile!);File.Delete(restoredFile!);return;}
        SyncJson? state=null;
        if(engine!=null&&secrets!=null){var box=SyncCrypto.Seal(engine.State.Encode(),secrets.LocalKey,StateAad);state=SyncJson.Of(Convert.ToBase64String([..box.Nonce,..box.Ciphertext]));}
        string temporary=file+".new";
        using(var output=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None)){output.Write(SyncJson.Of(("version",SyncJson.Of(1)),("link",link.Encode())).With(("state",state)).Canonical());output.Flush(true);}
        File.Move(temporary,file,true);
        lock(noteGate)if(noted){noted=false;WriteNotes();}
        if(recovered==null)File.Delete(applyingFile!);
    }

    // MARK: Notes on disk

    private static SyncJson Encode(Note note)=>note.Deleted is {} ids?SyncJson.Of(("deleted",SyncJson.Of(ids.Select(id=>SyncJson.Of(id.ToString("D"))).ToArray())))
        :note.Dismissed is {} id?SyncJson.Of(("dismissed",SyncJson.Of(id))):SyncJson.Of(("after",SyncJson.Of(note.After)),("before",SyncJson.Of(note.Before)));
    private static Note? Decode(string line)
    {
        var json=SyncJson.Parse(System.Text.Encoding.UTF8.GetBytes(line));
        if(json?["deleted"]?.Items is {} ids)return new(ids.Select(id=>SyncText.Uuid(id.Text)).OfType<Guid>().ToArray());
        if(json?["dismissed"]?.Text is {} id)return new(null,0,0,id);
        return json?["after"]?.Int is {} after&&json["before"]?.Int is {} before?new(null,after,before):null;
    }
    private void Add(Note note)
    {
        lock(noteGate){
            notes.Add(note);if(noteFile==null)return;
            try{
                using var output=new FileStream(noteFile,FileMode.Append,FileAccess.Write,FileShare.None);
                // A line that was cut off ends here.
                output.Write([(byte)'\n',..Encode(note).Canonical()]);output.Flush(true);noteLines++;
            }catch(Exception error) when(error is IOException or UnauthorizedAccessException){SyncLog.Write("A note isn't on disk yet: "+error.GetType().Name);}
        }
    }
    // The ones from before, in front of those added since this started. Once.
    private void ReadNotes()
    {
        lock(noteGate){
            if(notesRead)return;
            if(noteFile!=null&&File.Exists(noteFile)){
                var lines=File.ReadAllLines(noteFile).Where(l=>l!="").ToArray();notes.InsertRange(0,lines.Take(lines.Length-noteLines).Select(Decode).OfType<Note>());
            }
            notesRead=true;
        }
    }
    // Only what isn't in the saved state yet. Notes that stay in the file by mistake do no harm: they say the same again.
    private void WriteNotes()
    {
        if(noteFile==null)return;
        try{
            if(notes.Count==0){File.Delete(noteFile);return;}
            using(var output=new FileStream(noteFile+".new",FileMode.Create,FileAccess.Write,FileShare.None)){foreach(var note in notes)output.Write([(byte)'\n',..Encode(note).Canonical()]);output.Flush(true);}
            File.Move(noteFile+".new",noteFile,true);
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException){SyncLog.Write("Old notes stay on disk: "+error.GetType().Name);}
    }
    private void ClearNotes(){lock(noteGate){notes.Clear();noted=false;notesRead=true;WriteNotes();}}

    // MARK: Records being applied

    // Written before the app applies them. If Saker stops before the state is saved, what the app has of them is told from the user's own
    // changes by this (SyncEngine.Recover).
    private void WriteApplying(IEnumerable<SyncRecord> records)
    {
        if(applyingFile==null)return;
        var box=SyncCrypto.Seal(SyncState.EncodeRecords([..recovered??[],..records]),secrets!.LocalKey,ApplyingAad());
        using(var output=new FileStream(applyingFile+".new",FileMode.Create,FileAccess.Write,FileShare.None)){output.Write([..box.Nonce,..box.Ciphertext]);output.Flush(true);}
        File.Move(applyingFile+".new",applyingFile,true);
    }
    private byte[] ApplyingAad()=>System.Text.Encoding.UTF8.GetBytes("saker-sync applying|"+engine!.Space);
    private List<SyncRecord>? ReadApplying()
    {
        if(applyingFile==null||!File.Exists(applyingFile))return null;
        try{
            var data=File.ReadAllBytes(applyingFile);
            // One of another account or space doesn't open.
            if(data.Length>12&&SyncCrypto.Open(data[..12],data[12..],secrets!.LocalKey,ApplyingAad()) is {} plain)return SyncState.DecodeRecords(plain);
        }catch(Exception error) when(error is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException){}
        return null;
    }

    // MARK: Keys

    private SyncClient Client()
    {
        if(link==null)throw new SyncException(SyncError.NotSignedIn);
        if(secrets?.Token is not {} token)throw new SyncException(SyncError.SignedOut);
        return client??=new(link.Server,token,connect(link.Server.Pin,false));
    }
    private SyncEngine Engine()=>engine??throw new SyncException(link?.Space==null||secrets==null?SyncError.NotSignedIn:SyncError.SpaceGone);

    // Keeps a bundle the server has stored, and uses its keys from now on. The keys are saved before anything that depends on them.
    private void Adopt(SyncKeyBundle bundle)
    {
        secrets=secrets! with{Bundle=bundle.Plaintext};store.Save(secrets);
        link=link! with{BundleRevision=bundle.Revision};
        if(link.Space is {} space){
            if(!bundle.Spaces.TryGetValue(space,out var keys)){engine=null;Save();throw new SyncException(SyncError.SpaceGone);}
            if(engine==null)engine=new(space,keys,new(link.DeviceId),link.DeviceName,local.AcceptsSetting);else engine.Use(keys);
            engine.NoteRotation(bundle.Rotation(space),clock());
        }
        Save();
    }

    // Opens a bundle from the server: with this account's key, its own revision inside, and no older than the newest seen (spec 3.2).
    private SyncKeyBundle OpenBundle(SyncWrappedBundle wrapped)
    {
        if(wrapped.Revision<link!.BundleRevision)throw new SyncException(SyncError.BundleRollback);
        if(SyncKeyBundle.Open(wrapped,secrets!.MasterKey) is {} bundle)return bundle;
        // A passphrase change made here went through, but its answer was lost.
        if(secrets.NextMasterKey is {} next&&SyncKeyBundle.Open(wrapped,next) is {} changed){
            secrets=secrets with{MasterKey=next,NextMasterKey=null};store.Save(secrets);
            link=link with{Salt=link.NextSalt??link.Salt,NextSalt=null};
            return changed;
        }
        throw new SyncException(SyncError.DamagedBundle);
    }

    private async Task<SyncKeyBundle> RefreshBundle(CancellationToken cancellation)
    {
        var bundle=OpenBundle(await Client().Bundle(cancellation).ConfigureAwait(false));
        Adopt(bundle);return bundle;
    }

    // Changes the bundle on the server, starting again from its newest version when another device was first. Null from `change` stops.
    private async Task<bool> ChangeBundle(Func<SyncKeyBundle,SyncKeyBundle?> change,CancellationToken cancellation)
    {
        for(int attempt=0;;attempt++){
            var current=OpenBundle(await Client().Bundle(cancellation).ConfigureAwait(false));
            if(change(current) is not {} next){Adopt(current);return false;}
            var wrapped=next.Seal(secrets!.MasterKey,current.Revision+1,out var stored);
            try{await Client().PutBundle(wrapped,cancellation).ConfigureAwait(false);}
            catch(SyncException error) when(error.Error==SyncError.BundleConflict&&attempt<4){continue;}
            Adopt(stored);return true;
        }
    }

    // MARK: Account

    // Runs something that needs a proof with a client that takes only one certificate key, and starts again once when the key changes.
    private async Task<T> Proven<T>(SyncServerAddress server,string? token,Func<SyncClient,Task<T>> body)
    {
        for(int attempt=0;;attempt++){
            using var prover=new SyncClient(server,token,connect(server.Pin,true));
            try{return await body(prover).ConfigureAwait(false);}
            catch(SyncException error) when(error.Error==SyncError.CertificateSwitched&&attempt==0){}
        }
    }

    // Sends a request with a proof. If its challenge expired or was used, once more with a new one.
    private static async Task<T> Prove<T>(SyncClient prover,SyncKeys keys,string purpose,string username,byte[] detail,byte[]? challenge,Func<SyncProof,Task<T>> send,CancellationToken cancellation)
    {
        for(int attempt=0;;attempt++){
            challenge??=(await prover.Prelogin(username,cancellation).ConfigureAwait(false)).Challenge;
            try{return await send(prover.Prove(keys,purpose,username,challenge,detail)).ConfigureAwait(false);}
            catch(SyncException error) when(error.Error==SyncError.Challenge&&attempt==0){challenge=null;}
        }
    }

    private static SyncKeys Derive(string username,string passphrase,SyncKdf kdf,CancellationToken cancellation)=>
        SyncCrypto.DeriveKeys(username,passphrase,kdf.Salt,kdf.Memory,kdf.Iterations,cancellation);
    private static SyncKdf NewKdf()=>new(RandomNumberGenerator.GetBytes(SyncCrypto.SaltBytes),SyncCrypto.DefaultMemoryKiB,SyncCrypto.DefaultIterations);

    // Creates an account with a first space for this profile, and signs this device in. The server is told `serverName` (it can read it);
    // `deviceName` is only in the encrypted tabs record.
    internal Task CreateAccount(SyncServerAddress server,string username,string? invite,string passphrase,string deviceName,string serverName,CancellationToken cancellation)=>Exclusive(async token=>{
        if(!SyncText.ValidUsername(username))throw new SyncException(SyncError.InvalidUsername);
        if(SyncCrypto.PassphraseLength(passphrase)<SyncCrypto.MinimumPassphraseLength)throw new SyncException(SyncError.WeakPassphrase);
        var kdf=NewKdf();var bundle=SyncKeyBundle.Empty().AddSpace(out string space);SyncKeys? keys=null;
        try{
            var signedIn=await Proven(server,null,async prover=>{
                var info=await prover.Info(token).ConfigureAwait(false);limits=info.Limits;asked=true;
                if(info.Registration=="closed")throw new SyncException(SyncError.RegistrationClosed);
                keys??=Derive(username,passphrase,kdf,token);
                var publicKey=keys.PublicKey();var wrapped=bundle.Seal(keys.MasterKey,1,out bundle);
                try{return await Prove(prover,keys,"create",username,publicKey,null,proof=>prover.CreateAccount(username,invite,publicKey,kdf,wrapped,proof,serverName,token),token).ConfigureAwait(false);}
                catch(SyncException error) when(error.Code=="conflict"){throw new SyncException(SyncError.UsernameTaken);}
            }).ConfigureAwait(false);
            Begin(new(server,username,signedIn.Device,deviceName){Space=space,Salt=kdf.Salt},new(signedIn.Token,[..keys!.MasterKey],bundle.Plaintext,RandomNumberGenerator.GetBytes(32)),null);
            Adopt(bundle);
        }finally{keys?.Dispose();}
    },cancellation);

    // Replaces the link. `state` is what stays of the sync state.
    private void Begin(SyncLink newLink,SyncSecrets newSecrets,SyncState? state)
    {
        client?.Dispose();client=null;engine=null;skipped=tooLarge=overLimit=0;
        // Without its keys a saved file can't be read, and without the file the keys belong to nothing: the keys go first.
        store.Save(newSecrets);secrets=newSecrets;link=newLink;unreadable=false;if(state==null){ClearNotes();recovered=null;if(restoredFile!=null)File.Delete(restoredFile);}
        if(state!=null&&newLink.Space is {} space&&SyncKeyBundle.Read(newSecrets.Bundle).Spaces.TryGetValue(space,out var keys)){
            state.Clock.Device=newLink.DeviceId;engine=new(space,keys,state,newLink.DeviceName,local.AcceptsSetting);
        }
    }

    // Signs this device in. Also after being signed out: the link, the space and the sync state are kept. A salt other than the last one is
    // refused before anything made from the passphrase is sent, unless the user says the passphrase was changed.
    internal Task SignIn(SyncServerAddress server,string username,string passphrase,string deviceName,string serverName,bool passphraseChanged,CancellationToken cancellation)=>Exclusive(async token=>{
        if(!SyncText.ValidUsername(username))throw new SyncException(SyncError.InvalidUsername);
        bool same=link!=null&&link.Server.Url==server.Url&&string.Equals(link.Username,username,StringComparison.OrdinalIgnoreCase);
        SyncKeys? keys=null;byte[] salt=[];
        try{
            var signedIn=await Proven(server,null,async prover=>{
                var info=await prover.Info(token).ConfigureAwait(false);limits=info.Limits;asked=true;
                var (kdf,challenge)=await prover.Prelogin(username,token).ConfigureAwait(false);
                if(!SyncCrypto.Acceptable(kdf.Memory,kdf.Iterations,kdf.Salt))throw new SyncException(SyncError.WeakParameters);
                if(same&&!passphraseChanged&&!kdf.Salt.AsSpan().SequenceEqual(link!.Salt)&&!(link.NextSalt is {} next&&kdf.Salt.AsSpan().SequenceEqual(next)))throw new SyncException(SyncError.PassphraseChanged);
                keys?.Dispose();keys=Derive(username,passphrase,kdf,token);salt=kdf.Salt;
                try{return await Prove(prover,keys,"session",username,[],challenge,proof=>prover.SignIn(username,proof,serverName,token),token).ConfigureAwait(false);}
                catch(SyncException error) when(error.Error==SyncError.SignedOut){throw new SyncException(SyncError.WrongSignIn);}
            }).ConfigureAwait(false);
            using var fresh=new SyncClient(server,signedIn.Token,connect(server.Pin,false));
            try{
                var wrapped=await fresh.Bundle(token).ConfigureAwait(false);
                if(same&&wrapped.Revision<link!.BundleRevision)throw new SyncException(SyncError.BundleRollback);
                var bundle=SyncKeyBundle.Open(wrapped,keys!.MasterKey)??throw new SyncException(SyncError.DamagedBundle);
                // What was closed or deleted here while signed out: the engine that remembers what was open is replaced.
                if(same&&engine is {State.Merged:true})await Capture(true,token).ConfigureAwait(false);
                Begin(new(server,username,signedIn.Device,deviceName){Space=same?link!.Space:null,RotationPending=same&&link!.RotationPending,InstallExtensions=!same||link!.InstallExtensions,Salt=salt},
                    new(signedIn.Token,[..keys.MasterKey],bundle.Plaintext,same&&secrets!=null?secrets.LocalKey:RandomNumberGenerator.GetBytes(32)),same?engine?.State:null);
                Adopt(bundle);
            }catch(SyncException error) when(error.Error!=SyncError.SpaceGone){
                // This device would otherwise stay in the account's list.
                try{await fresh.SignOut(token).ConfigureAwait(false);}catch(Exception failure) when(failure is SyncException or OperationCanceledException){}
                throw;
            }
        }finally{keys?.Dispose();}
    },cancellation);

    internal Task SetInstallExtensions(bool on,CancellationToken cancellation)=>Exclusive(_=>{
        if(link==null)throw new SyncException(SyncError.NotSignedIn);
        link=link with{InstallExtensions=on};Save();return Task.CompletedTask;
    },cancellation);

    // Takes a certificate the user confirmed after it changed: pins its key from now on.
    internal Task TrustCertificate(SyncCertificate certificate,CancellationToken cancellation)=>Exclusive(_=>{
        if(link==null)throw new SyncException(SyncError.NotSignedIn);
        link=link with{Server=link.Server with{Pin=certificate.Pin}};client?.Dispose();client=null;Save();return Task.CompletedTask;
    },cancellation);

    // Changes the passphrase, and with it starts changing every space's keys (spec 3.5); the next sync finishes that. Devices in `remove` go
    // first. The current passphrase is checked here before anything is sent.
    internal Task ChangePassphrase(string current,string next,IReadOnlyCollection<string> remove,CancellationToken cancellation)=>Exclusive(async token=>{
        _=Client();
        if(SyncCrypto.PassphraseLength(next)<SyncCrypto.MinimumPassphraseLength)throw new SyncException(SyncError.WeakPassphrase);
        await RefreshBundle(token).ConfigureAwait(false);
        string username=link!.Username;var kdf=NewKdf();SyncKeys? old=null,fresh=null;
        try{
            await Proven(link.Server,secrets!.Token,async prover=>{
                var (used,_)=await prover.Prelogin(username,token).ConfigureAwait(false);
                if(!SyncCrypto.Acceptable(used.Memory,used.Iterations,used.Salt))throw new SyncException(SyncError.WeakParameters);
                old?.Dispose();old=Derive(username,current,used,token);
                if(!CryptographicOperations.FixedTimeEquals(old.MasterKey,secrets!.MasterKey))throw new SyncException(SyncError.WrongPassphrase);
                foreach(string device in remove)await Remove(device,token).ConfigureAwait(false);
                fresh??=Derive(username,next,kdf,token);var publicKey=fresh.PublicKey();
                // Kept before it is sent: the server may take it and its answer get lost.
                secrets=secrets with{NextMasterKey=[..fresh.MasterKey]};store.Save(secrets);link=link! with{NextSalt=kdf.Salt};Save();
                for(int attempt=0;;attempt++){
                    var bundle=OpenBundle(await Client().Bundle(token).ConfigureAwait(false));
                    var wrapped=bundle.StartRotation(link.DeviceId,link.Space,clock()).Seal(fresh.MasterKey,bundle.Revision+1,out var stored);
                    try{await Prove(prover,old,"passphrase",username,publicKey,null,proof=>prover.ChangePassphrase(proof,publicKey,kdf,wrapped,token),token).ConfigureAwait(false);}
                    catch(SyncException error) when(error.Error==SyncError.BundleConflict&&attempt<4){continue;}
                    secrets=secrets with{MasterKey=[..fresh.MasterKey],NextMasterKey=null};
                    link=link with{Salt=kdf.Salt,NextSalt=null,RotationPending=false};Adopt(stored);return true;
                }
            }).ConfigureAwait(false);
        }finally{old?.Dispose();fresh?.Dispose();}
    },cancellation);

    internal Task<IReadOnlyList<SyncDevice>> Devices(CancellationToken cancellation)=>Exclusive(token=>Client().Devices(token),cancellation);

    private async Task Remove(string device,CancellationToken cancellation)
    {
        // Saved first: if the answer gets lost, the keys are changed all the same.
        var client=Client();bool pending=link!.RotationPending;link=link with{RotationPending=true};Save();
        // One that is gone already, removed by another device or in an attempt before this one, still needs the rest.
        try{await client.RemoveDevice(device,cancellation).ConfigureAwait(false);}
        catch(SyncException error) when(error.Status==404){}
        // The server refused: the device is still there.
        catch(SyncException error) when(error.Status is >=400 and <500){link=link with{RotationPending=pending};Save();throw;}
        // Its open tabs go too (spec 5.7).
        engine?.DeleteTabs(device,clock());Save();
    }

    // Removes a device from the account and starts changing the keys, so that it can't read what is written from now on. If that can't start
    // now, the next sync does it.
    internal Task RemoveDevice(string device,CancellationToken cancellation)=>Exclusive(async token=>{
        await Remove(device,token).ConfigureAwait(false);
        try{await StartRotation(token).ConfigureAwait(false);}catch(SyncException error) when(error.Error!=SyncError.SignedOut){throw new SyncException(SyncError.RotationUnfinished,error);}
    },cancellation);

    // Leaves the data here as it is, forgets the link, the token and the keys, and tells the server if it can be reached.
    internal async Task TurnOff()
    {
        lifetime.Cancel();
        await turn.WaitAsync().ConfigureAwait(false);
        try{
            await Task.Run(async ()=>{
                try{Load();}catch(SyncException){}
                SyncEnvelope? tabs=null;long revision=link?.BundleRevision??0;var old=client;
                if(link!=null&&secrets?.Token is {} token)old??=new(link.Server,token,connect(link.Server.Pin,false));
                if(engine is {State.Merged:true})tabs=engine.OwnTabsDeletion(clock());
                link=null;secrets=null;engine=null;client=null;loaded=true;recovered=null;unreadable=false;ClearNotes();
                // The file first: without it, keys left behind belong to nothing.
                Save();store.Delete();
                if(old==null)return;
                using var patience=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try{
                    if(tabs!=null)await old.Send([tabs],revision,patience.Token).ConfigureAwait(false);
                }catch(Exception error) when(error is SyncException or OperationCanceledException){}
                try{await old.SignOut(patience.Token).ConfigureAwait(false);}catch(Exception error) when(error is SyncException or OperationCanceledException){}
                old.Dispose();
            }).ConfigureAwait(false);
        }finally{lifetime.Dispose();lifetime=new();Publish();turn.Release();}
    }

    // MARK: Spaces

    // The account's spaces, named by their `profile` records.
    internal Task<IReadOnlyList<SyncSpaceSummary>> Spaces(CancellationToken cancellation)=>Exclusive<IReadOnlyList<SyncSpaceSummary>>(async token=>{
        var bundle=await RefreshBundle(token).ConfigureAwait(false);var elsewhere=SpacesLinkedElsewhere();var result=new List<SyncSpaceSummary>();
        foreach(var (id,keys) in bundle.Spaces){
            SyncJson? profile=null;long since=0;var limit=new SyncReadLimit();
            string[] ids=[SyncCrypto.RecordId(keys.IdKey,SyncEngine.Profile,SyncEngine.Profile),keys.Id(SyncEngine.Profile,SyncEngine.Profile)];
            while(true){
                var page=await Client().Records(since,id,token).ConfigureAwait(false);
                // With an older key too: only for showing the name (spec 3.5).
                foreach(var record in page.Records)if(record.Space==id&&record.Collection==SyncEngine.Profile&&!record.Deleted&&ids.Contains(record.Id)&&(keys.Open(record)??keys.OpenOlder(record)) is {} bytes)profile=SyncJson.Parse(bytes)??profile;
                if(profile!=null||!page.More)break;
                limit.Take(page,since);since=page.Cursor;
            }
            result.Add(new(id,SyncText.Clean(profile?["name"]?.Text,80)??"Unnamed space",profile?["colour"]?.Text is {} colour&&SyncText.ProfileColours.Contains(colour)?colour:null,elsewhere.Contains(id)));
        }
        return result.OrderBy(s=>s.Name,StringComparer.CurrentCultureIgnoreCase).ThenBy(s=>s.Id,StringComparer.Ordinal).ToArray();
    },cancellation);

    private void Link(string space){engine=null;link=link! with{Space=space};}

    // Adds a space to the account and links this profile to it.
    internal Task LinkNewSpace(CancellationToken cancellation)=>Exclusive(async token=>{
        string id="";await ChangeBundle(bundle=>bundle.AddSpace(out id),token).ConfigureAwait(false);
        Link(id);Adopt(SyncKeyBundle.Read(secrets!.Bundle));
    },cancellation);

    // Links this profile to a space already in the account.
    internal Task LinkSpace(string space,CancellationToken cancellation)=>Exclusive(async token=>{
        if(SpacesLinkedElsewhere().Contains(space))throw new SyncException(SyncError.SpaceInUse);
        var bundle=await RefreshBundle(token).ConfigureAwait(false);
        if(!bundle.Spaces.ContainsKey(space))throw new SyncException(SyncError.SpaceGone);
        Link(space);Adopt(bundle);
    },cancellation);

    // MARK: First sync

    // Every record of the space, read under one set of keys.
    private async Task<(List<SyncEnvelope> Records,long Cursor)> ReadAll(CancellationToken cancellation)
    {
        for(int attempt=0;;attempt++){
            var records=new List<SyncEnvelope>();long since=0;var limit=new SyncReadLimit();string mark=SyncSpaceKeys.Mark(Engine().Keys.ActiveData);
            while(true){
                var page=await Client().Records(since,Engine().Space,cancellation).ConfigureAwait(false);
                if(await NoteRevision(page.BundleRevision,cancellation).ConfigureAwait(false)&&SyncSpaceKeys.Mark(Engine().Keys.ActiveData)!=mark)break;
                limit.Take(page,since);records.AddRange(page.Records);
                if(!page.More)return (records,page.Cursor);
                since=page.Cursor;
            }
            if(attempt==3)throw new SyncException(SyncError.JoinMustWait);
        }
    }

    // Opened in chunks, so that applying a large history can be interrupted. Settings and commands to clear history come before visits, and
    // tab groups before their tabs.
    private static IEnumerable<IReadOnlyList<SyncOpened>> Chunks(IReadOnlyList<SyncEnvelope> records,string space,SyncSpaceKeys keys)=>
        records.OrderBy(r=>r.Collection switch{SyncEngine.TabGroups=>0,SyncEngine.History=>2,_=>1}).Chunk(2000).Select(chunk=>SyncEngine.Open(chunk,space,keys));

    // Downloads the whole space and works out what merging would do, without changing anything.
    internal Task<SyncFirstSyncPlan> PrepareFirstSync(CancellationToken cancellation)=>Exclusive(async token=>{
        await RefreshBundle(token).ConfigureAwait(false);
        if(Engine().Keys.Rotating)throw new SyncException(SyncError.JoinMustWait);
        var (records,cursor)=await ReadAll(token).ConfigureAwait(false);
        if(Engine().Keys.Rotating)throw new SyncException(SyncError.JoinMustWait);
        var keys=engine!.Keys;long now=clock();
        var trial=new SyncEngine(engine.Space,keys,new(link!.DeviceId),link.DeviceName,local.AcceptsSetting);
        var before=await local.Read(token).ConfigureAwait(false);var data=before;int bad=0,removed=0,pruned=0;
        foreach(var chunk in Chunks(records,engine.Space,keys)){
            token.ThrowIfCancellationRequested();
            var applied=trial.Apply(chunk,data,now);data=applied.Local;bad+=applied.Skipped;removed+=applied.RemovedVisits;pruned+=applied.PrunedVisits;
        }
        trial.Capture(data,now);trial.State.Unnamed.Clear();
        var downloads=new Dictionary<string,int>(StringComparer.Ordinal);
        void Count<T,TId>(string collection,IEnumerable<T>? was,IEnumerable<T>? now2,Func<T,TId> id){
            var had=(was??[]).Select(id).ToHashSet();int added=(now2??[]).Count(item=>!had.Contains(id(item)));if(added>0)downloads[collection]=added;
        }
        Count(SyncEngine.Favourites,before.Favourites,data.Favourites,f=>f.Id);Count(SyncEngine.ReadingList,before.ReadingList,data.ReadingList,r=>SyncCrypto.NormalisedUrl(r.Url)??r.Url);
        Count(SyncEngine.History,before.History,data.History,v=>v.Id);Count(SyncEngine.Addresses,before.Addresses,data.Addresses,a=>a.Id);
        Count(SyncEngine.SharedTabs,before.SharedTabs?.Tabs,data.SharedTabs?.Tabs,t=>t.Id);Count(SyncEngine.TabGroups,before.SharedTabs?.Groups,data.SharedTabs?.Groups,g=>g.Id);
        int settings=before.Settings.Count(s=>!data.Settings[s.Key].Equals(s.Value));if(settings>0)downloads[SyncEngine.Settings]=settings;
        // Favourites and tabs that became one the space already has aren't additions.
        void Less(string collection,int count){if(count>0&&downloads.TryGetValue(collection,out int all)){if(all>count)downloads[collection]=all-count;else downloads.Remove(collection);}}
        Less(SyncEngine.Favourites,before.Favourites.Count(f=>!data.Favourites.Any(d=>d.Id==f.Id)));
        Less(SyncEngine.SharedTabs,before.SharedTabs?.Tabs.Count(t=>!data.SharedTabs!.Tabs.Any(d=>d.Id==t.Id))??0);
        Less(SyncEngine.TabGroups,before.SharedTabs?.Groups.Count(g=>!data.SharedTabs!.Groups.Any(d=>d.Id==g.Id))??0);
        return new SyncFirstSyncPlan(records,cursor,SyncSpaceKeys.Mark(keys.ActiveData),trial.WaitingCounts(data,now),downloads,bad){RemovedVisits=removed,PrunedVisits=pruned,
            RetentionDays=SyncSettings.Days(data)!=SyncSettings.Days(before)?SyncSettings.Days(data):null,ProfileName=data.ProfileName!=before.ProfileName?data.ProfileName:null,Extensions=trial.Offers(data)};
    },cancellation);

    // Merges as planned, against the data as it is now, then syncs.
    internal Task<SyncReport> CommitFirstSync(SyncFirstSyncPlan plan,CancellationToken cancellation)=>Exclusive(async token=>{
        var target=Engine();
        if(target.Keys.Rotating||SyncSpaceKeys.Mark(target.Keys.ActiveData)!=plan.KeyMark)throw new SyncException(SyncError.PlanOutdated);
        target.Reset();ClearNotes();recovered=null;
        foreach(var chunk in Chunks(plan.Records,target.Space,target.Keys)){
            token.ThrowIfCancellationRequested();await Apply(chunk,await local.Read(token).ConfigureAwait(false),token).ConfigureAwait(false);
        }
        var data=await local.Read(token).ConfigureAwait(false);await local.Persist(token).ConfigureAwait(false);long now=clock();target.Capture(data,now);
        var state=target.State;state.Unnamed.ExceptWith(plan.Extensions.Where(e=>e.Permissions!=null).Select(e=>"firefox:"+e.Id));state.Cursor=plan.Cursor;state.Merged=true;state.Joined=now;state.LastFull=now;state.ResyncMark=plan.KeyMark;
        Save();
        return await Synchronise(true,token).ConfigureAwait(false);
    },cancellation);

    // The profile here was lost or replaced by an older copy: what is missing was not deleted by the user. Forgets what was synced, so that
    // this device merges with the space again, as on its first sync and after the same summary.
    internal Task StartAgain(CancellationToken cancellation)=>Exclusive(_=>{
        if(engine?.State.Merged!=true)return Task.CompletedTask;
        engine.Reset();ClearNotes();recovered=null;Save();return Task.CompletedTask;
    },cancellation);

    // The user confirmed that no other device is left to finish changing the space's keys: every record that opens then counts as known.
    internal Task FinishAsOnlyDevice(CancellationToken cancellation)=>Exclusive(async token=>{
        await RefreshBundle(token).ConfigureAwait(false);
        if(!Engine().Keys.Rotating)return;
        engine!.State.ForcedMark=SyncSpaceKeys.Mark(engine.Keys.DataKeyNext!);
        await FinishRotation(token).ConfigureAwait(false);
    },cancellation);

    // MARK: Sync

    internal void HistoryDeleted(IReadOnlyCollection<Guid> visits)=>Add(new([..visits]));
    internal void HistoryCleared(DateTimeOffset after,DateTimeOffset before)=>Add(new(null,after.ToUnixTimeMilliseconds(),before.ToUnixTimeMilliseconds()));
    // An add-on suggestion the user doesn't want.
    internal void Dismiss(SyncExtensionOffer offer)=>Add(new(null,0,0,offer.Id));

    // The user's answer about late history removals; the next sync goes on with it. Visits that are kept get new ids: another device may have
    // deleted the old ones, or still do so.
    internal Task Answer(SyncLateRemoval removal,bool keep,CancellationToken cancellation)=>Exclusive(async token=>{
        var target=Engine();
        if(keep){
            var before=await local.Read(token).ConfigureAwait(false);
            var renamed=before.History.Where(v=>removal.Ids.Contains(v.Id)).Select(v=>v with{Id=Guid.NewGuid()}).ToArray();
            await local.Apply(before,before with{History=SyncMerge.Merge(before.History.Where(v=>!removal.Ids.Contains(v.Id)).ToList(),renamed)},CancellationToken.None).ConfigureAwait(false);
            target.HistoryDeleted(removal.Ids);
        }
        foreach(string stamp in removal.Stamps)target.State.Answers[stamp]=keep;
        Save();
    },cancellation);

    internal Task<IReadOnlyList<SyncRemoteDevice>> OtherDevices(CancellationToken cancellation)=>Exclusive(_=>Task.FromResult(engine?.OtherDevices()??[]),cancellation);
    internal Task<IReadOnlyList<SyncExtensionOffer>> Offers(CancellationToken cancellation)=>Exclusive(async token=>{
        if(engine is not {State.Merged:true})return [];
        if(Drain())Save();
        return engine.Offers(await local.Read(token).ConfigureAwait(false));
    },cancellation);

    // Pinned and grouped tabs that were deleted, for windows restored from an old session file: such a tab must not come back as a shared one.
    internal Task<IReadOnlySet<Guid>> DeletedSharedTabs(CancellationToken cancellation)=>Exclusive(_=>Task.FromResult(engine?.DeletedShared()??new HashSet<Guid>()),cancellation);

    // Returns whether there was something.
    private bool Drain()
    {
        var target=Engine();Note[] taken;
        lock(noteGate){taken=[..notes];notes.Clear();noted|=taken.Length>0;}
        foreach(var note in taken){
            if(note.Deleted is {} ids)target.HistoryDeleted(ids);
            else if(note.Dismissed is {} id)target.Dismiss(id);
            else target.HistoryCleared(DateTimeOffset.FromUnixTimeMilliseconds(note.After),DateTimeOffset.FromUnixTimeMilliseconds(note.Before),clock());
        }
        return taken.Length>0;
    }

    // The data as it is now, with what the user changed stamped. History notes are taken after reading: a visit that is gone from what was
    // read is always accounted for.
    private async Task<SyncLocalData> Capture(bool tabs,CancellationToken cancellation)
    {
        var data=await local.Read(cancellation).ConfigureAwait(false);
        // The state must never know of an item that a crash could still take from the profile: it would look deleted.
        await local.Persist(cancellation).ConfigureAwait(false);
        bool changed=false;
        if(recovered is {} records){Engine().Recover(records,data);if(records.Count==0){recovered=null;changed=true;}}
        changed|=Drain();
        if(Engine().Capture(data,clock(),tabs)>0||changed)Save();
        return data;
    }

    // Stamps local changes without sending them, for when the app closes.
    internal Task Flush(CancellationToken cancellation)=>Exclusive(async token=>{if(engine is {State.Merged:true})await Capture(true,token).ConfigureAwait(false);},cancellation);

    // Applies a page of records to the data `before`.
    private async Task<SyncApplied> Apply(IReadOnlyList<SyncOpened> records,SyncLocalData before,CancellationToken cancellation)
    {
        var result=Engine().Apply(records,before,clock());
        if(!result.ChangedLocal)return result;
        try{
            if(engine!.State.Merged)WriteApplying(result.Replaced.Select(name=>engine.State.Records[name]));
            // Not stopped halfway: the state would no longer say what this device has.
            await local.Apply(before,result.Local,CancellationToken.None).ConfigureAwait(false);
            var actual=await local.Read(CancellationToken.None).ConfigureAwait(false);
            engine!.Settle(result.Accepted,before,result.Local,actual,clock());
            return result;
        }catch{
            // The state goes back to what was saved, so that nothing here is taken for a change the user made.
            loaded=false;throw;
        }
    }

    // One sync: local changes, then the server's, then what is waiting to be sent. This device's own open tabs only with `tabs`.
    internal Task<SyncReport> Sync(bool tabs,CancellationToken cancellation)=>Exclusive(token=>Synchronise(tabs,token),cancellation);

    private async Task<SyncReport> Synchronise(bool tabs,CancellationToken cancellation)
    {
        if(!Engine().State.Merged)throw new SyncException(SyncError.NotSignedIn);
        int received=0,sent=0;Exception? rotation=null;skipped=0;
        // First of all, also while signed out or without a connection: what the user closes or deletes meanwhile counts too.
        await Capture(tabs,cancellation).ConfigureAwait(false);
        if(!asked)await ReadLimits(cancellation).ConfigureAwait(false);
        if(link!.RotationPending)try{await StartRotation(cancellation).ConfigureAwait(false);}catch(SyncException error) when(error.Error!=SyncError.SignedOut){rotation=error;}
        for(int attempt=0;;attempt++){
            for(int round=0;round<6;round++){
                received+=await Read(tabs,cancellation).ConfigureAwait(false);
                if(rotation==null&&Engine().Keys.Rotating&&engine!.MayFinish(SyncKeyBundle.Read(secrets!.Bundle).Rotation(engine.Space),clock())){
                    // One that fails here doesn't hold up this device's changes: they are safe to send meanwhile. Its error is reported afterwards.
                    try{await FinishRotation(cancellation).ConfigureAwait(false);}catch(SyncException error) when(error.Error!=SyncError.SignedOut){rotation=error;}
                }
                if(!Engine().OwesFullResync)break;
            }
            try{sent+=await Upload(tabs,cancellation).ConfigureAwait(false);break;}
            // The keys changed while sending: read again, then send what is left.
            catch(SyncException error) when(error.Error==SyncError.StaleBundle&&attempt<3){await RefreshBundle(cancellation).ConfigureAwait(false);}
            // The server may have lowered its limits since they were read.
            catch(SyncException error) when(error.Status==413&&attempt==0){await ReadLimits(cancellation).ConfigureAwait(false);}
        }
        engine!.State.LastSync=clock();Save();
        if(rotation!=null){SyncLog.Write("Changing the keys will be tried again: "+((SyncException)rotation).LogText);throw new SyncException(SyncError.RotationUnfinished,rotation);}
        return new(received,sent,skipped);
    }

    private async Task ReadLimits(CancellationToken cancellation){limits=(await Client().Info(cancellation).ConfigureAwait(false)).Limits;asked=true;}

    // Takes a newer key bundle when the server has one. Returns whether it did.
    private async Task<bool> NoteRevision(long revision,CancellationToken cancellation)
    {
        if(revision<link!.BundleRevision)throw new SyncException(SyncError.BundleRollback);
        if(revision==link.BundleRevision)return false;
        await RefreshBundle(cancellation).ConfigureAwait(false);return true;
    }

    // Whether everything has to be read again (spec 6.1, 7.7).
    private bool NeedsFull(SyncState state,long now)
    {
        // How far the clock moved beyond the time that passed.
        long ticks=Environment.TickCount64,jump=lastMeasured==0?0:now-lastMeasured-(ticks-lastTicks);lastMeasured=now;lastTicks=ticks;
        if(engine!.OwesFullResync||state.LastSync>0&&now-state.LastSync>180L*86_400_000)return true;
        if(state.RefusedFuture==0)return false;
        if(retriedFuture&&jump<=3_600_000&&now-Math.Max(state.RefusedFuture,state.LastFull)<86_400_000)return false;
        return retriedFuture=true;
    }

    // The server's changes since the cursor, or all of them.
    private async Task<int> Read(bool tabs,CancellationToken cancellation)
    {
        int received=0;bool full=NeedsFull(Engine().State,clock());
        restart:
        long since=full?0:engine!.State.Cursor;var seen=new HashSet<string>(StringComparer.Ordinal);var limit=new SyncReadLimit();int bad=0,waiting=0;bool looked=false;
        long refused=engine!.State.RefusedFuture;if(full)engine.State.RefusedFuture=0;
        string mark=SyncSpaceKeys.Mark(engine!.Keys.ActiveData);
        while(true){
            var page=await Client().Records(since,engine.Space,cancellation).ConfigureAwait(false);
            if(await NoteRevision(page.BundleRevision,cancellation).ConfigureAwait(false)&&(SyncSpaceKeys.Mark(engine.Keys.ActiveData)!=mark||!full&&engine.OwesFullResync)){full=full||engine.OwesFullResync;goto restart;}
            // Deletions were purged, or the server was restored from a backup: everything.
            if(!full&&since>0&&since<page.Oldest){full=true;goto restart;}
            limit.Take(page,since);
            var opened=SyncEngine.Open(page.Records,engine.Space,engine.Keys);
            // Without records too, once: a window that opened since the last sync gets the shared tabs.
            if(opened.Count>0||!looked){
                looked=true;var before=await Capture(tabs,cancellation).ConfigureAwait(false);
                // The sync stops here, with this page unread, until the user has answered.
                if(engine.LateRemoval(opened,before,clock()) is {} late)throw late;
                var result=await Apply(opened,before,cancellation).ConfigureAwait(false);
                received+=result.Received;bad+=result.Skipped;waiting+=result.Waiting;seen.UnionWith(result.Seen);
            }
            since=page.Cursor;
            if(!full)engine.State.Cursor=since;
            // What was applied must not be told from the user's changes by an older state. Until everything is read, records refused before stay owed.
            if(opened.Count>0){long now=engine.State.RefusedFuture;if(full&&now==0)engine.State.RefusedFuture=refused;Save();engine.State.RefusedFuture=now;}
            if(!page.More)break;
        }
        skipped=bad;engine.State.Cursor=since;
        // While the keys are being changed, records are missing that only wait. The full resync is then owed once that is done.
        if(full&&!engine.Keys.Rotating&&waiting==0)engine.Reconcile(seen,clock());
        // With every record applied, the history limit is the space's.
        var data=await local.Read(cancellation).ConfigureAwait(false);Drain();
        engine.PruneHistory(data,clock());overLimit=engine.OverLimit(data);
        Save();return received;
    }

    // MARK: Sending

    // Sends sealed records in batches within the server's limits, never splitting a group.
    private async Task Send(IEnumerable<IReadOnlyList<SyncEnvelope>> groups,Action<IReadOnlyList<SyncEnvelope>> sent,CancellationToken cancellation)
    {
        long revision=link!.BundleRevision;var batch=new List<SyncEnvelope>();long bytes=0,saved=Environment.TickCount64;
        async Task Flush(){
            if(batch.Count==0)return;
            long cursor=await Client().Send(batch,revision,cancellation).ConfigureAwait(false);
            // Nothing else was written in between, so there is nothing of this to read back.
            if(engine!.State.Cursor+batch.Count==cursor)engine.State.Cursor=cursor;
            sent(batch);batch=[];bytes=0;
            if(Environment.TickCount64-saved>5000){Save();saved=Environment.TickCount64;}
        }
        foreach(var group in groups){
            long size=group.Sum(r=>(long)r.WireSize);
            if(batch.Count+group.Count>limits.BatchRecords||bytes+size>limits.BatchBytes*9L/10)await Flush().ConfigureAwait(false);
            batch.AddRange(group);bytes+=size;
        }
        await Flush().ConfigureAwait(false);
    }

    private async Task<int> Upload(bool tabs,CancellationToken cancellation)
    {
        int count=0;var current=Engine();
        // Deletions of visits first, so that they arrive before a command to clear history.
        async Task Deletions(){
            foreach(var ids in current.State.History.Deletions.ToArray().Chunk(1000)){
                await Send(current.SealVisitDeletions(ids,clock()).Select(e=>(IReadOnlyList<SyncEnvelope>)[e]),batch=>{current.VisitDeletionsSent(batch.Select(e=>Guid.ParseExact(e.Id,"D")),clock());count+=batch.Count;},cancellation).ConfigureAwait(false);
            }
        }
        var data=await Capture(tabs,cancellation).ConfigureAwait(false);
        await Deletions().ConfigureAwait(false);
        foreach(var visits in current.PendingVisits(data,clock()).Chunk(1000)){
            var sealedVisits=current.SealVisits(visits,clock()).Where(v=>v.Envelope.Ciphertext!.Length<=limits.RecordBytes).ToDictionary(v=>v.Envelope.Id);
            await Send(sealedVisits.Values.Select(v=>(IReadOnlyList<SyncEnvelope>)[v.Envelope]),batch=>{current.VisitsUploaded(batch.Select(e=>sealedVisits[e.Id]));count+=batch.Count;},cancellation).ConfigureAwait(false);
            Drain();
        }
        // Visits deleted here while they were on their way.
        data=await Capture(tabs,cancellation).ConfigureAwait(false);
        await Deletions().ConfigureAwait(false);
        tooLarge=current.TooLarge(limits.RecordBytes);
        var pending=current.Pending(limits.RecordBytes).ToDictionary(u=>u.Name);
        await Send(pending.Values.Select(u=>(IReadOnlyList<SyncEnvelope>)[u.Envelope]),batch=>{current.Uploaded(batch.Select(e=>pending[SyncState.Name(e.Collection,e.Id)]));count+=batch.Count;},cancellation).ConfigureAwait(false);
        return count;
    }

    // MARK: Changing the keys (spec 3.5)

    // Step 1: new keys for every space.
    private async Task StartRotation(CancellationToken cancellation)
    {
        await ChangeBundle(bundle=>bundle.StartRotation(link!.DeviceId,link.Space,clock()),cancellation).ConfigureAwait(false);
        link=link! with{RotationPending=false};Save();
    }

    // Steps 2 and 3. All of it is safe to repeat.
    private async Task FinishRotation(CancellationToken cancellation)
    {
        for(int attempt=0;attempt<4;attempt++){
            if(Engine().Keys.DataKeyNext is not {} next)return;
            bool Current()=>engine!.Keys.DataKeyNext is {} key&&key.AsSpan().SequenceEqual(next);
            long since=0;var limit=new SyncReadLimit();bool again=false;
            while(!again){
                var page=await Client().Records(since,engine!.Space,cancellation).ConfigureAwait(false);
                await NoteRevision(page.BundleRevision,cancellation).ConfigureAwait(false);
                if(!Current()){again=true;break;}
                limit.Take(page,since);
                var resealed=engine.Reseal(page.Records,limits.RecordBytes,clock());
                if(resealed.TooLarge>0)SyncLog.Write($"{resealed.TooLarge} records are larger than the server now takes");
                try{await Send(resealed.Groups,_=>{},cancellation).ConfigureAwait(false);}
                catch(SyncException error) when(error.Error==SyncError.StaleBundle){await RefreshBundle(cancellation).ConfigureAwait(false);again=true;break;}
                catch(SyncException error) when(error.Status==413&&attempt==0){await ReadLimits(cancellation).ConfigureAwait(false);again=true;break;}
                since=page.Cursor;if(!page.More)break;
            }
            if(again)continue;
            await ChangeBundle(bundle=>bundle.FinishRotation(engine!.Space,next),cancellation).ConfigureAwait(false);
            if(!Engine().Keys.Rotating)return;
        }
        throw new SyncException(SyncError.RotationUnfinished);
    }

    // MARK: Notifications

    // Listens for other devices' changes until the stream ends. Runs beside the other operations.
    internal async Task Listen(Action connected,Action changed,CancellationToken cancellation)
    {
        var (server,token)=await Exclusive(_=>Task.FromResult((Client().Server,secrets!.Token)),cancellation).ConfigureAwait(false);
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancellation,lifetime.Token);
        using var listener=new SyncClient(server,token,connect(server.Pin,false));
        await listener.Listen(connected,_=>changed(),linked.Token).ConfigureAwait(false);
    }
}
