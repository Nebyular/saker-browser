using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace SakerBrowser;

// Settings › Sync: setting up, the first sync's summary, and afterwards the status, devices and passphrase. One dialog whose content changes,
// because a dialog can't open another.
public sealed partial class MainWindow
{
    private async void ShowSyncSettings()
    {
        if(closing || profile is not {} owner)return;
        if(sync is not {} session || syncLive is not {} live){StatusText.Text="Sync isn't available in this profile yet. Try again in a moment.";return;}
        var body=Form();using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(syncLifetime.Token);
        var dialog=new ContentDialog{Title="Sync",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(260,Math.Min(640,RootGrid.ActualHeight-220)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},CloseButtonText="Close"};
        bool open=true,busy=false,applyAddons=false;Action? refresh=null;var problem=new InfoBar{IsOpen=false,IsClosable=false,Severity=InfoBarSeverity.Error};
        bool Current()=>open && !closing && ReferenceEquals(sync,session);

        // MARK: Building blocks

        TextBlock Head(string text){var head=Label(text);head.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;return head;}
        TextBlock Note(string text){var note=Label(text);note.Opacity=.8;note.FontSize=12;return note;}
        Button Do(string text,Func<Task> action){var button=new Button{Content=text};button.Click+=async(_,_)=>await action();return button;}
        StackPanel Row(params UIElement[] items){var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};foreach(var item in items)row.Children.Add(item);return row;}
        void Show(params UIElement[] items){refresh=null;problem.IsOpen=false;body.Children.Clear();foreach(var item in items)body.Children.Add(item);body.Children.Add(problem);}
        void Failed(Exception error)
        {
            if(error is OperationCanceledException || !Current())return;
            Log.Write("Sync settings: "+(error is SyncException known?known.LogText:error.GetType().Name));
            problem.Message=error is SyncException or SyncLateRemoval?error.Message:"That didn't work. Try again.";problem.IsOpen=true;problem.StartBringIntoView();
        }
        // Runs one thing at a time, with everything else in the dialog off meanwhile.
        async Task<bool> Run(string doing,Func<CancellationToken,Task> action)
        {
            if(busy || !Current())return false;busy=true;problem.IsOpen=false;
            var working=Row(new ProgressRing{IsActive=true,Width=20,Height=20},Label(doing));
            foreach(var child in body.Children)SetEnabled(child,false);body.Children.Add(working);
            try{await action(lifetime.Token);return Current();}
            catch(Exception error){Failed(error);return false;}
            finally{busy=false;body.Children.Remove(working);foreach(var child in body.Children)SetEnabled(child,true);}
        }
        static void SetEnabled(UIElement element,bool on)
        {
            // What a page had turned off itself stays off.
            if(element is Control control){if(!on){control.Tag??=control.IsEnabled?"on":"off";control.IsEnabled=false;}else if(control.Tag is "on" or "off"){control.IsEnabled=(string)control.Tag=="on";control.Tag=null;}}
            else if(element is Panel panel)foreach(var child in panel.Children)SetEnabled(child,on);
        }

        // MARK: Setting up

        void AskServer(string text="",string? notice=null)
        {
            var address=new TextBox{Header="Server address",PlaceholderText="https://nas.local:8443",Text=text,IsSpellCheckEnabled=false};
            async Task Check()
            {
                var invite=SyncInvite.Parse(address.Text);Uri url;
                try{url=invite?.Server??SyncServerAddress.Parse(address.Text);}catch(SyncException error){Failed(error);return;}
                await Run("Checking the server…",async token=>{
                    var (certificate,trusted,info)=await SyncClient.Inspect(url,token);if(!Current())return;
                    var (result,server)=SyncServerAddress.Decide(url,certificate,trusted,invite);
                    if(result==SyncServerAddress.Check.Refuse){problem.Message="This isn't the server the invite is for: its certificate doesn't match the invite. Someone may be intercepting the connection. Ask whoever invited you for a new invite.";problem.IsOpen=true;return;}
                    if(result==SyncServerAddress.Check.Ask){AskTrust(url,certificate,invite);return;}
                    await UseServer(server,info,invite,token);
                });
            }
            Show(Label("Keeps this profile's favourites, Reading List, history, saved addresses, name and settings the same on your PCs and Macs, through a Saker Sync Server you run yourself."),
                Label("Pinned tabs and tab groups are the same on every device, and each device can list the tabs open on the others. Extensions from addons.mozilla.org are installed on each device."),
                address,Do("Check",Check),Note("You can also paste an invite link here."));
            if(notice!=null){problem.Message=notice;problem.IsOpen=true;}
        }
        void AskTrust(Uri url,SyncCertificate certificate,SyncInvite? invite)
        {
            var fingerprint=Label(certificate.Grouped);fingerprint.FontFamily=new Microsoft.UI.Xaml.Media.FontFamily("Consolas");fingerprint.IsTextSelectionEnabled=true;
            Show(Label("Windows doesn't trust this server's certificate. It may be the server's own self-signed one. Check that this fingerprint matches the one on the server's admin page or invite before trusting it:"),
                fingerprint,Label(certificate.Subject==""?"":$"The certificate says it's for “{StoreReviewText(certificate.Subject)}”."),
                Row(Do("Trust this certificate",()=>Run("Checking the server…",token=>UseServer(new(url,certificate.Pin),null,invite,token))),Do("Cancel",()=>{AskServer(url.AbsoluteUri);return Task.CompletedTask;})));
        }
        async Task UseServer(SyncServerAddress server,SyncInfo? info,SyncInvite? invite,CancellationToken token)
        {
            if(info==null){using var client=new SyncClient(server);info=await client.Info(token);}
            if(Current())AskAccount(server,info,invite,invite==null);
        }

        // Shows how good a new passphrase is while it is typed.
        (PasswordBox First,PasswordBox Again,StackPanel Panel,Func<bool> Good) NewPassphrase(string name,Func<string[]> known)
        {
            var first=new PasswordBox{Header=name,MaxLength=1024};var again=new PasswordBox{Header="Confirm "+char.ToLowerInvariant(name[0])+name[1..],MaxLength=1024};var strength=Note("");var made=new StackPanel{Spacing=8};
            bool good=false;
            void Judge()
            {
                double bits=SyncPassphrase.Bits(first.Password,known());good=SyncPassphrase.LongEnough(first.Password) && bits>=SyncPassphrase.MinimumBits;
                strength.Text=first.Password==""?"":!SyncPassphrase.LongEnough(first.Password)?$"Too short: use at least {SyncCrypto.MinimumPassphraseLength} characters.":!good?"Too easy to guess. Add more words or characters.":bits>=SyncPassphrase.StrongBits?"Strong.":"Good.";
                if(good && again.Password!="" && again.Password!=first.Password)strength.Text="The two passphrases are not the same.";
            }
            first.PasswordChanged+=(_,_)=>Judge();again.PasswordChanged+=(_,_)=>Judge();
            var suggest=new Button{Content="Suggest a passphrase"};
            suggest.Click+=(_,_)=>{
                string text=SyncPassphrase.Suggest(known());made.Children.Clear();var shown=Label(text);shown.FontFamily=new Microsoft.UI.Xaml.Media.FontFamily("Consolas");shown.IsTextSelectionEnabled=true;
                var copy=new Button{Content="Copy"};
                // Not into Windows' clipboard history, and not to other PCs.
                copy.Click+=(_,_)=>{var data=new DataPackage();data.SetText(text);if(!Clipboard.SetContentWithOptions(data,new ClipboardContentOptions{IsAllowedInHistory=false,IsRoamable=false}))Failed(new InvalidOperationException());};
                made.Children.Add(Row(shown,copy));made.Children.Add(Note("Save it in your password manager now. Saker doesn't keep it, and it can't be recovered."));first.Password=again.Password=text;
            };
            var panel=new StackPanel{Spacing=8};foreach(var item in (UIElement[])[first,strength,again,suggest,made])panel.Children.Add(item);
            return (first,again,panel,()=>{Judge();if(!good || first.Password!=again.Password){problem.Message=good?"The two passphrases are not the same.":strength.Text==""?"Choose a passphrase.":strength.Text;problem.IsOpen=true;return false;}return true;});
        }

        void AskAccount(SyncServerAddress server,SyncInfo info,SyncInvite? invite,bool signIn)
        {
            bool closed=info.Registration=="closed";if(closed)signIn=true;
            var kind=new RadioButtons{Items={"Create an account with an invite","Sign in to my account"},SelectedIndex=signIn?1:0,IsEnabled=!closed};
            var username=new TextBox{Header="Username",MaxLength=64,IsSpellCheckEnabled=false};var where=Row(Label("Server: "+server.Url.AbsoluteUri),Note(server.Pin==null?"Certificate trusted by Windows":"Certificate pinned"));
            kind.SelectionChanged+=(_,_)=>{if(kind.SelectedIndex>=0 && !busy && kind.SelectedIndex==1!=signIn)AskAccount(server,info,invite,kind.SelectedIndex==1);};
            var again=Do("Use another server",()=>{AskServer(server.Url.AbsoluteUri);return Task.CompletedTask;});var names=SyncDeviceNames();
            if(signIn){
                var passphrase=new PasswordBox{Header="Passphrase",MaxLength=1024};
                Show(where,kind,username,passphrase,Row(Do("Sign in",async()=>{
                        string text=passphrase.Password;if(await Run("Signing in…",token=>session.SignIn(server,username.Text.Trim(),text,names.Device,names.Server,false,token))){passphrase.Password="";await ChooseSpace();}
                    }),again),
                    Note("Use the passphrase you chose when you created the account. It never leaves this PC."));
                if(closed)body.Children.Insert(1,Note("This server isn't accepting new accounts."));
                return;
            }
            var code=new TextBox{Header="Invite code",PlaceholderText="From the server's admin page",Text=invite?.Code??"",MaxLength=64,IsSpellCheckEnabled=false};
            var (first,confirm,panel,good)=NewPassphrase("Passphrase",()=>[username.Text,server.Url.Host,Environment.MachineName,syncCatalog!.CurrentEntry.Name]);
            Show(where,kind,username,code,panel,Row(Do("Create account",async()=>{
                    if(!good())return;string text=first.Password;
                    if(await Run("Creating the account…",token=>session.CreateAccount(server,username.Text.Trim(),code.Text.Trim(),text,names.Device,names.Server,token))){first.Password=confirm.Password="";await Summarise();}
                }),again),
                Note($"Choose a passphrase of at least {SyncCrypto.MinimumPassphraseLength} characters that's hard to guess, and keep it in your password manager. If you lose it, nobody can recover it, not even the server's owner. The synced data can't be read without it, so you'd have to start again from a device that still has your data."),
                Note("Anyone who gets a copy of the server's data can try passphrases on their own computers, so choose one that's hard to guess."));
        }

        async Task CancelSetup(){if(await Run("Cancelling…",async _=>{await live.Stop();await session.TurnOff();}))AskServer();}
        async Task ChooseSpace()
        {
            Show(Head("Choose what this profile syncs with"));IReadOnlyList<SyncSpaceSummary> spaces=[];
            if(!await Run("Reading the account's spaces…",async token=>spaces=await session.Spaces(token))){
                if(Current()){string message=problem.Message;Show(Head("Choose what this profile syncs with"),Row(Do("Try again",ChooseSpace),Do("Cancel setup",CancelSetup)));problem.Message=message;problem.IsOpen=message!="";}
                return;
            }
            Show(Head("Choose what this profile syncs with"));
            foreach(var space in spaces){
                var use=Do("Use this space",async()=>{if(await Run("Opening the space…",token=>session.LinkSpace(space.Id,token)))await Summarise();});use.IsEnabled=!space.LinkedElsewhere;
                var name=Label(space.Name);name.VerticalAlignment=VerticalAlignment.Center;
                body.Children.Insert(body.Children.Count-1,Row(use,name));if(space.LinkedElsewhere)body.Children.Insert(body.Children.Count-1,Note("Another profile on this PC uses this space."));
            }
            body.Children.Insert(body.Children.Count-1,Row(Do($"New space for “{syncCatalog!.CurrentEntry.Name}”",async()=>{if(await Run("Making a space…",session.LinkNewSpace))await Summarise();}),Do("Cancel setup",CancelSetup)));
            body.Children.Insert(body.Children.Count-1,Note("A space is one synced profile, such as Personal or Work. Each profile on this PC can use one space."));
        }

        // MARK: The first sync

        async Task Summarise()
        {
            Show(Head("First sync"));SyncFirstSyncPlan? plan=null;Exception? failure=null;
            await Run("Comparing this profile with the server…",async token=>{try{plan=await session.PrepareFirstSync(token);}catch(SyncException error){failure=error;throw;}});
            if(!Current())return;
            if(plan==null){
                string message=problem.Message;var again=Row(Do("Try again",Summarise),Do("Cancel setup",CancelSetup));
                Show(Head("First sync"),again);problem.Message=message;problem.IsOpen=message!="";
                if(failure is SyncException{Error:SyncError.JoinMustWait})body.Children.Insert(2,Confirmed("That device is gone…","Finish without the other device?","Do this only if no other device still syncs with this account. This PC then accepts everything on the server as it is, including anything a device you removed may have changed.","Finish on this PC",async()=>{if(await Run("Finishing…",session.FinishAsOnlyDevice))await Summarise();}));
                return;
            }
            var lines=new List<string>{SyncCounts(plan.Uploads) is {} up?$"Adds {up} from this PC to the server.":"Nothing new goes to the server.",SyncCounts(plan.Downloads) is {} down?$"Adds {down} from the server to this profile.":"Nothing new comes from the server."};
            if(plan.RemovedVisits>0)lines.Add($"Removes {Counted(plan.RemovedVisits,"history visit")} from this profile: history in that time was deleted or cleared on another device.");
            if(plan.RetentionDays is >0 and {} days)lines.Add($"This space keeps history for {Counted((int)days,"day")}"+(plan.PrunedVisits>0?$", so {Counted(plan.PrunedVisits,"older history visit")} will be removed from this profile.":"."));
            if(plan.ProfileName is {} renamed)lines.Add($"This profile will be named “{renamed}”, as on your other devices.");
            if(plan.Skipped>0)lines.Add($"{Counted(plan.Skipped,"item")} on the server couldn't be read and will be skipped.");
            Show([Head("First sync"),..lines.Select(Label)]);
            void Append(UIElement item)=>body.Children.Insert(body.Children.Count-1,item);
            var addons=plan.Extensions.Where(e=>e.Permissions!=null).Select(e=>StoreReviewText(e.Name)).ToArray();
            if(addons.Length!=0)Append(Label("Installs from addons.mozilla.org, with the permissions you allowed on your other device: "+string.Join(", ",addons)+". Ones you add there later are installed automatically too."));
            Append(Row(Do("Sync",async()=>{
                if(await Run("Syncing…",token=>session.CommitFirstSync(plan,token))){StartSync();ShowStatus();}
                else if(Current() && session.Status.NeedsFirstSync && problem.IsOpen)Append(Do("Check the summary again",Summarise));
                else if(Current() && !session.Status.NeedsFirstSync){StartSync();ShowStatus();}
            }),Do("Cancel",CancelSetup)));
            Append(Note("A favourite or page saved on both is kept once. If they differ, or a setting does, the server's version is used. History from both is kept. Nothing is sent until you click Sync."));
        }

        // A button that asks in place before it does something.
        StackPanel Confirmed(string button,string title,string text,string yes,Func<Task> action,(string Text,Func<Task> Action)? other=null)
        {
            var panel=new StackPanel{Spacing=8};var ask=new Button{Content=button};panel.Children.Add(ask);
            var question=new StackPanel{Spacing=8,Visibility=Visibility.Collapsed};question.Children.Add(Head(title));question.Children.Add(Label(text));
            var no=new Button{Content="Cancel"};question.Children.Add(other is {} second?Row(Do(yes,action),Do(second.Text,second.Action),no):Row(Do(yes,action),no));panel.Children.Add(question);
            void Ask(bool on){question.Visibility=on?Visibility.Visible:Visibility.Collapsed;ask.Visibility=on?Visibility.Collapsed:Visibility.Visible;}
            ask.Click+=(_,_)=>Ask(true);no.Click+=(_,_)=>Ask(false);return panel;
        }

        // MARK: While it is on

        void ShowStatus()
        {
            if(!Current())return;
            var status=session.Status;if(status.Link is not {} link){AskServer();return;}
            var late=live.Problem as SyncLateRemoval;var certificate=live.Problem is SyncException{Error:SyncError.CertificateChanged} changedError?changedError.Certificate:null;
            var state=Label("");var trouble=new InfoBar{IsOpen=false,IsClosable=false,Severity=InfoBarSeverity.Warning};var addons=new StackPanel{Spacing=4};
            Show();void Append(UIElement item)=>body.Children.Insert(body.Children.Count-1,item);
            if(status.KeysUnreadable){
                Append(Label("This PC can't read its sync keys, so sync has stopped. This happens when the profile was copied from another PC or Windows account, or when the file is damaged."));
                Append(Label("To continue, set up sync again. Your data stays on this PC. You'll see the same summary as the first time before it's merged with the server's. Afterwards, remove this PC's old entry from the devices listed here."));
                Append(Row(Do("Try again",async()=>{await Run("Reading the keys…",token=>session.DeletedSharedTabs(token));if(!session.Status.KeysUnreadable){StartSync();ShowStatus();}}),
                    Do("Set up sync again…",async()=>{StopSyncAddons();if(await Run("Clearing the old setup…",async _=>{await live.Stop();await session.TurnOff();}))AskServer();})));
                return;
            }
            if(!status.SignedIn){
                bool changed=live.Problem is SyncException{Error:SyncError.PassphraseChanged};var passphrase=new PasswordBox{Header="Passphrase",MaxLength=1024};var names=SyncDeviceNames();
                Append(Label("This PC was signed out, perhaps because the passphrase changed on another device or this PC was removed. Sign in again to keep syncing."));Append(passphrase);
                async Task SignIn(bool passphraseChanged)
                {
                    bool ask=false;string text=passphrase.Password;
                    bool done=await Run("Signing in…",async token=>{try{await session.SignIn(link.Server,link.Username,text,names.Device,names.Server,passphraseChanged,token);}catch(SyncException error) when(error.Error==SyncError.PassphraseChanged){ask=true;throw;}});
                    if(done){passphrase.Password="";await live.Stop();StartSync();ShowStatus();}
                    else if(ask && !changed && Current()){changed=true;body.Children.Insert(2,Note("If you didn't change it, don't sign in: the server may be dishonest."));body.Children.Insert(3,Do("I changed the passphrase: sign in",()=>SignIn(true)));}
                }
                Append(Do("Sign in",()=>SignIn(false)));
            }
            if(late!=null){
                Append(Label($"History was cleared on another device, or limited to fewer days, before this PC started syncing. Saker has only just found out. Doing the same here would remove {Counted(late.Visits,"history visit")} from this PC. Sync is paused until you choose."));
                async Task Answer(bool keep){if(await Run("Saving…",token=>session.Answer(late,keep,token))){live.SyncNow();ShowStatus();}}
                Append(Row(Do("Keep my history",()=>Answer(true)),Do("Remove",()=>Answer(false))));
            }
            if(certificate!=null){
                var fingerprint=Label(certificate.Grouped);fingerprint.FontFamily=new Microsoft.UI.Xaml.Media.FontFamily("Consolas");fingerprint.IsTextSelectionEnabled=true;
                Append(Label("The server now presents a different certificate. Saker won't connect until you confirm it. Check that its fingerprint matches the one on the server's admin page:"));Append(fingerprint);
                Append(Confirmed("Trust the new certificate…","Trust the server's new certificate?","Only if its fingerprint matches the one on the server's admin page. A certificate you didn't expect can mean someone is intercepting the connection.","Trust the new certificate",
                    async()=>{if(await Run("Saving…",async token=>{await session.TrustCertificate(certificate,token);await live.Stop();})){StartSync();ShowStatus();}}));
            }
            Append(Label("Server: "+link.Server.Url.AbsoluteUri+(link.Server.Pin==null?"":"\nCertificate: pinned")+"\nAccount: "+link.Username+"\nThis PC: "+link.DeviceName));
            Append(state);Append(trouble);
            if(status.NeedsFirstSync || link.Space==null)Append(Do(link.Space==null?"Choose a space":"Check the first sync",link.Space==null?ChooseSpace:Summarise));
            else if(status.SignedIn)Append(Do("Sync now",()=>{live.SyncNow();return Task.CompletedTask;}));
            var install=new ToggleSwitch{Header="Install extensions from my other devices",IsOn=link.InstallExtensions};bool setting=false;
            install.Toggled+=async(_,_)=>{if(setting)return;bool on=install.IsOn;if(!on)StopSyncAddons();if(!await Run("Saving…",token=>session.SetInstallExtensions(on,token)) && Current()){setting=true;install.IsOn=!on;setting=false;}else InstallSyncAddons();};
            Append(install);Append(Note("Extensions you add on another device are installed here from addons.mozilla.org with the permissions you allowed there. If one asks for more, it waits here for you to review. Extensions' own settings don't sync."));Append(addons);
            if(status.SignedIn){
                var devices=new StackPanel{Spacing=8};Append(Head("Devices"));Append(devices);var change=new StackPanel{Spacing=8};
                async Task ListDevices(string? remove=null,bool change=false)
                {
                    IReadOnlyList<SyncDevice> all=[];
                    if(!await Run(remove==null?"Reading the devices…":"Removing the device…",async token=>{if(remove!=null)await session.RemoveDevice(remove,token);all=await session.Devices(token);}))return;
                    devices.Children.Clear();
                    foreach(var device in all.OrderByDescending(d=>d.Current).ThenByDescending(d=>d.LastSeen)){
                        string name=StoreReviewText(device.Name);string platform=device.Platform switch{"windows"=>"Windows","macos"=>"Mac",_=>StoreReviewText(device.Platform)};
                        devices.Children.Add(Label(name+(device.Current?" (this PC)":"")+"\n"+platform+(device.LastSeen is {} seen?", last seen "+seen.ToLocalTime().ToString("g"):"")));
                        if(!device.Current)devices.Children.Add(Confirmed("Remove…",$"Remove “{name}”?","It is signed out and must sign in again with the passphrase to sync. If you no longer have the device, change the passphrase too. Otherwise, with the server's help, it could still read what you sync from now on.","Remove and change passphrase…",()=>{AskPassphrase(device);return Task.CompletedTask;},("Only remove",()=>ListDevices(device.Id))));
                    }
                    devices.Children.Add(Do("Refresh",()=>ListDevices()));if(remove!=null)live.SyncNow();
                }
                devices.Children.Add(Do("Show devices",()=>ListDevices()));
                var begin=new Button{Content="Change passphrase…"};change.Children.Add(begin);begin.Click+=(_,_)=>AskPassphrase(null);
                void AskPassphrase(SyncDevice? gone)
                {
                    change.Children.Clear();var current=new PasswordBox{Header="Current passphrase",MaxLength=1024};var (first,confirm,panel,good)=NewPassphrase("New passphrase",()=>[link.Username,link.Server.Url.Host,Environment.MachineName,syncCatalog!.CurrentEntry.Name]);
                    foreach(var item in (UIElement[])[Head(gone==null?"Change passphrase":$"Remove “{StoreReviewText(gone.Name)}” and change passphrase"),current,panel,Note((gone==null?"":"The device is removed once the current passphrase is checked. ")+"Other devices are signed out and sign in again with the new passphrase. A lost passphrase can't be recovered."),Row(Do(gone==null?"Change":"Remove and change",async()=>{
                        if(!good())return;string old=current.Password,next=first.Password;if(await Run("Changing the passphrase…",token=>session.ChangePassphrase(old,next,gone==null?[]:[gone.Id],token))){current.Password=first.Password=confirm.Password="";live.SyncNow();ShowStatus();}
                    }),Do("Cancel",()=>{ShowStatus();return Task.CompletedTask;}))])change.Children.Add(item);
                    current.Loaded+=(_,_)=>current.StartBringIntoView();
                }
                Append(change);
            }
            Append(Confirmed("Turn off sync for this profile…","Turn off sync for this profile?","Favourites, the Reading List, history, saved addresses and settings stay on this PC. Its open tabs disappear from your other devices. This PC is signed out, and its sync keys are deleted. Other devices and the server keep their copy.","Turn off sync",
                async()=>{StopSyncAddons();if(await Run("Turning off…",async _=>{await live.Stop();await session.TurnOff();}))AskServer();}));

            object Shape()=>(session.Status.KeysUnreadable,session.Status.Link?.Server,session.Status.SignedIn,session.Status.NeedsFirstSync,session.Status.Link?.Space,(live.Problem as SyncLateRemoval)?.Visits,(live.Problem as SyncException)?.Certificate?.Pin);
            var shape=Shape();string shownAddons="";
            void Update()
            {
                if(busy || !Current())return;
                // Something the user has to answer came or went. What is being typed stays until then.
                if(!Shape().Equals(shape)){ShowStatus();return;}
                var now=session.Status;
                state.Text=(live.Syncing?"Syncing…":"Last synced: "+(now.LastSync is {} last?last.ToLocalTime().ToString("g"):"Not yet"))
                    +(now.SignedIn && !now.NeedsFirstSync?"\nChanges from other devices: "+(live.Connected?"Arrive at once":"Checked every 5 minutes"):"")
                    +(now.Skipped>0?$"\n{Counted(now.Skipped,"item")} couldn't be read and {(now.Skipped==1?"was":"were")} skipped.":"")
                    +(now.TooLarge>0?$"\n{Counted(now.TooLarge,"item")} {(now.TooLarge==1?"is":"are")} larger than the server accepts and {(now.TooLarge==1?"isn't":"aren't")} synced. Shorten {(now.TooLarge==1?"it":"them")} to sync.":"")
                    +(now.OverLimit>0?$"\n{Counted(now.OverLimit,"item")} from other devices {(now.OverLimit==1?"isn't":"aren't")} shown here: this profile already has as many favourites, Reading List pages or addresses as sync can add. Nothing was deleted.":"");
                bool answered=live.Problem is null or SyncLateRemoval or SyncException{Error:SyncError.SignedOut or SyncError.CertificateChanged};
                trouble.Message=answered?"":live.Problem is SyncException known?known.Message:"Sync stopped because of a problem on this PC. It will try again.";trouble.IsOpen=!answered;
                _=UpdateAddons();
            }
            async Task UpdateAddons()
            {
                try{
                    var offers=await session.Offers(lifetime.Token);if(!Current())return;
                    var lines=offers.Where(o=>SyncText.ValidFirefoxId(o.Id)).Select(o=>(Offer:o,Why:syncAddons.IsWaiting(o.Id)?"Installed. It starts when you apply the change, which reloads your open pages, or the next time you open Saker.":!link.InstallExtensions?"On another device.":o.Permissions==null?"Update Saker on the device that has it.":syncAddons.Tried(o.Id)?.Reason??"Waiting to be installed.")).ToArray();
                    string all=string.Join('\n',lines.Select(l=>l.Offer.Id+l.Why));if(all==shownAddons)return;shownAddons=all;addons.Children.Clear();
                    foreach(var (offer,why) in lines){
                        addons.Children.Add(Label(StoreReviewText(offer.Name)+": "+why));
                        if(syncAddons.IsWaiting(offer.Id)){addons.Children.Add(Do("Apply changes",()=>{applyAddons=true;dialog.Hide();return Task.CompletedTask;}));continue;}
                        addons.Children.Add(Row(Do("Open its page",async()=>{
                            Uri? listing=null;if(!await Run("Finding it on addons.mozilla.org…",async token=>{try{listing=await Extensions.ExtensionStoreService.FindListingAsync(offer.Id,token);}catch(Exception error) when(error is HttpRequestException or InvalidDataException or System.Text.Json.JsonException){}})||listing==null){if(Current() && !problem.IsOpen){problem.Message="It could not be found on addons.mozilla.org.";problem.IsOpen=true;}return;}
                            dialog.Hide();AddTab(listing.AbsoluteUri);
                        }),Do("Don't show again",async()=>{session.Dismiss(offer);await Task.Yield();shownAddons="?";Update();live.LocalChanged();})));
                    }
                }catch(Exception error) when(error is SyncException or OperationCanceledException or InvalidOperationException){}
            }
            refresh=Update;Update();
        }

        ShowStatus();if(session.Status is {Link.Space:null,SignedIn:true})dialog.Opened+=async(_,_)=>await ChooseSpace();
        else if(session.Status is {NeedsFirstSync:true,SignedIn:true})dialog.Opened+=async(_,_)=>await Summarise();
        syncRefresh=()=>refresh?.Invoke();
        try{await ShowAppDialogAsync(dialog);}finally{open=false;syncRefresh=null;lifetime.Cancel();}
        if(applyAddons)ApplySyncAddons();
    }

    private static string Counted(int count,string noun)=>$"{count:N0} {noun}{(count==1?"":"s")}";
    private static string? SyncCounts(IReadOnlyDictionary<string,int> counts)
    {
        int Of(string name)=>counts.GetValueOrDefault(name);var parts=new List<string>();
        void Add(int count,string one,string many){if(count>0)parts.Add($"{count:N0} {(count==1?one:many)}");}
        Add(Of(SyncEngine.Favourites),"favourite","favourites");Add(Of(SyncEngine.ReadingList),"Reading List item","Reading List items");Add(Of(SyncEngine.History),"history visit","history visits");
        Add(Of(SyncEngine.Addresses),"saved address","saved addresses");Add(Of(SyncEngine.SharedTabs),"pinned or grouped tab","pinned or grouped tabs");Add(Of(SyncEngine.TabGroups),"tab group","tab groups");Add(Of(SyncEngine.Extensions),"extension","extensions");Add(Of(SyncEngine.Settings),"setting","settings");
        return parts.Count==0?null:parts.Count==1?parts[0]:string.Join(", ",parts.SkipLast(1))+" and "+parts[^1];
    }
}
