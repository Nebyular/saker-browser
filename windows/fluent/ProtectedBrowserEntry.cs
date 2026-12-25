using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed record BrowserTaskbarRelaunch(string Executable,IReadOnlyList<string> Arguments,string ProfileDirectory);

// The native wrapper owns full installation/admission/profile validation. This
// early entry point only authenticates that protected wrapper and delegates to
// it before a raw Explorer launch can open a different default profile.
internal static class ProtectedBrowserEntry
{
    private const string FolderPrefix="WebKit Browser Development x64 ";
    private const string OptIn="I_ACCEPT_UNPROVEN_CREATOR_V2";
    private static BrowserTaskbarRelaunch? current;
    private static NativeProfileSelection? currentSelection;
    internal static bool IsProtectedLaunch {get;private set;}

    internal static bool PrepareLaunch(IReadOnlyList<string> arguments)
    {
        var executable=Environment.ProcessPath??throw new InvalidDataException("Browser executable unavailable.");
        var root=Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var programFiles=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        bool sakerRoot=Path.GetFileName(root).Equals("Saker",StringComparison.OrdinalIgnoreCase);
        if(!Same(Path.GetDirectoryName(root)!,programFiles) || (!sakerRoot&&!Path.GetFileName(root).StartsWith(FolderPrefix,StringComparison.OrdinalIgnoreCase)))return false;
        IsProtectedLaunch=true;
        var suffix=sakerRoot?null:Path.GetFileName(root)[FolderPrefix.Length..].ToLowerInvariant();
        Need(sakerRoot||suffix is {Length:16}&&suffix.All(IsHex),"Protected installation name is invalid.");
        Need(string.Equals(Path.GetFileName(executable),SakerBrowserHostIdentity.Current.ExecutableFile,StringComparison.OrdinalIgnoreCase),"Protected browser entry is invalid.");
        Need(!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),"Open the browser without administrator privileges.");

        using var files=new ProtectedEntryFiles(root);
        using var receipt=ReadObject(files.Read("_development/install-receipt.json",4*1024*1024));
        var data=receipt.RootElement;
        files.ConfigureRuntimeAccessPolicy(data);
        var version=data.GetProperty("Version").GetInt32();
        Need(Text(data,"Kind")=="protected-per-machine-development-install" && version is 2 or 3 or 4,"Protected installation receipt is unsupported.");
        Need(data.GetProperty("DeveloperAdmissionOnly").GetBoolean() && !data.GetProperty("ProductionAdmissionCreated").GetBoolean(),"Protected development receipt is invalid.");
        var stage=Digest(Text(data,"ReviewedStageManifestSHA256"));
        var profileKey=Digest(Text(data,"ProfileManifestSHA256"));
        var identity=version>=3?Digest(Text(data,"InstallDirectoryIdentity")):stage;
        Need(version>=3 || !data.TryGetProperty("InstallDirectoryIdentity",out _),"Legacy protected identity is invalid.");
        if(version==3){
            _=Digest(Text(data,"PreviousStageManifestSHA256"));_=Digest(Text(data,"PreviousInstallReceiptSHA256"));
            var transaction=Text(data,"UpdateTransactionId");Need(transaction.Length==32 && transaction.All(IsHex),"Protected update transaction is invalid.");
        }
        if(version==4)VerifyMSIReceipt(data,identity,profileKey);
        Need((sakerRoot?version is 3 or 4:identity[..16]==suffix) && Same(Text(data,"TargetDirectory"),root),"Protected installation binding differs.");
        Need(files.Hash("_evidence/manifest.json")==stage,"Protected stage metadata differs.");
        var wrapper=Path.Combine(root,"_development","WebKitDevelopment.exe");
        Need(files.Hash("_development/WebKitDevelopment.exe")==Digest(Text(data,"LauncherSHA256")),"Protected launcher differs.");
        VerifyCopiedClosure(files,data,stage);
        var hostIdentity=SakerBrowserHostIdentity.FromReceipt(files.Read("_evidence/manifest.json",4*1024*1024),data,files.Read("_development/relocated-test-admission.json",4*1024*1024),root);
        Need(hostIdentity.ExecutableFile==SakerBrowserHostIdentity.Current.ExecutableFile && hostIdentity.AssemblyFile==Path.GetFileName(typeof(ProtectedBrowserEntry).Assembly.Location),"Installed host tuple differs from this managed entry.");
        if(data.GetProperty("CopiedFiles").EnumerateArray().Any(row=>Text(row,"Path")=="Saker.exe")){
            // The branded entry is a second exact native artifact, not a path
            // redirect. Authenticate it within the same held protected closure.
            Need(files.Hash("Saker.exe")==Digest(Text(data,"LauncherSHA256")),"Saker launcher differs.");
            wrapper=Path.Combine(root,"Saker.exe");
        }
        var parsed=ParseArguments(arguments.Skip(1));
        var profileRoot=Path.Combine(ProtectedEntryFiles.KnownLocalApplicationData(),"WebKitForWindows","Development",profileKey[..16]);
        var defaultProfile=Path.Combine(profileRoot,"Profile");
        var profile=parsed.ProfileId==null?defaultProfile:Path.Combine(profileRoot,"Profiles",parsed.ProfileId,"Profile");
        var admission=Path.Combine(root,"_development","relocated-test-admission.json");
        var admissionMatches=Environment.GetEnvironmentVariable("WEBKIT_NATIVE_CREATOR_TEST_OPT_IN")==OptIn
            && Environment.GetEnvironmentVariable("WEBKIT_NATIVE_CREATOR_TEST_ADMISSION") is {} configured && Same(configured,admission);
        // A wrapper child must agree with the wrapper's own native known-folder
        // derivation. Fail visibly on disagreement rather than redirect forever.
        if(admissionMatches && parsed.Profile!=null)Need(Same(parsed.Profile,profile),"Protected launcher profile context differs.");
        // A private window has no profile. It passed every check above and only
        // starts from a browser the launcher already admitted.
        if(parsed.Private){Need(admissionMatches && parsed.Profile==null && parsed.ProfileId==null && !parsed.Restore,"Private window must be opened from Saker.");return false;}
        var ready=parsed.Profile!=null && Same(parsed.Profile,profile) && admissionMatches;
        var launchMode=version>=3?"--launch-current":"--launch";
        var launchIdentity=version>=3?identity:stage;
        var launchArguments=new List<string>{launchMode,launchIdentity};
        if(parsed.ProfileId!=null){launchArguments.Add("--profile-id");launchArguments.Add(parsed.ProfileId);}
        var plan=new BrowserTaskbarRelaunch(wrapper,launchArguments.ToArray(),profile);
        if(ready){
            current=plan;
            currentSelection=new(parsed.ProfileId??NativeProfileSelection.DefaultId,defaultProfile,profileRoot,wrapper,root,launchIdentity,profileKey,Digest(Text(data,"LauncherSHA256")),launchMode);
            if(GitHubUpdateProfileGuard.RedirectIfNeeded(currentSelection))return true;
            return false;
        }

        // Delegate only bounded ordinary navigation/session intent. The wrapper
        // derives the default or fixed-ID owned profile; it never accepts a caller path
        // or admission environment. Held handles prevent wrapper replacement
        // between authentication and Process.Start.
        var start=new ProcessStartInfo(wrapper){UseShellExecute=false,WorkingDirectory=root,CreateNoWindow=true};
        foreach(var value in plan.Arguments)start.ArgumentList.Add(value);
        if(parsed.Url!=null){start.ArgumentList.Add("--open-url");start.ArgumentList.Add(parsed.Url);}
        if(parsed.Restore)start.ArgumentList.Add("--restore-session-on-restart");
        using var child=Process.Start(start)??throw new IOException("Protected launcher could not start.");
        Log.Write("Protected browser entry delegated to the canonical profile launcher.");
        return true;
    }

    // Declarative MSI owns this receipt and every protected payload member.
    // Its stable namespace is derived from this product's UpgradeCode, so MSI
    // upgrades do not invent transaction history or move an existing profile.
    private static void VerifyMSIReceipt(JsonElement data,string identity,string profileKey)
    {
        string[] fields=["Kind","Version","InstallerKind","MSIUpgradeCode","ProfilePolicy","ReviewedStageManifestSHA256",
            "ProfileManifestSHA256","InstallDirectoryIdentity","TargetDirectory","OriginalMetadataPreserved",
            "DeveloperAdmissionOnly","ProductionAdmissionCreated","EligibleBrowserVerified","PairingVerified",
            "ProviderExecuted","LauncherSHA256","CopiedFiles"];
        var expectedFields=new HashSet<string>(fields,StringComparer.Ordinal);
        if(RendererRuntimeAccess.ReadPolicy(data))expectedFields.Add(RendererRuntimeAccess.Field);
        Need(new HashSet<string>(data.EnumerateObject().Select(field=>field.Name),StringComparer.Ordinal).SetEquals(expectedFields),"MSI receipt fields are unsupported.");
        const string upgradeCode="{9C77B11C-D5A4-46B6-8ED2-DF9AD14EF189}";
        Need(Text(data,"InstallerKind")=="windows-installer" && Text(data,"MSIUpgradeCode")==upgradeCode
            && Text(data,"ProfilePolicy")=="stable-msi-user-namespace-v1"
            && data.GetProperty("OriginalMetadataPreserved").GetBoolean(),"MSI profile policy differs.");
        var expected=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("Saker.MSI.x64.v1:"+upgradeCode.ToLowerInvariant())));
        Need(identity==expected && profileKey==expected,"MSI installation or profile namespace differs.");
    }

    private static void VerifyCopiedClosure(ProtectedEntryFiles files,JsonElement receipt,string stage)
    {
        Need(!receipt.GetProperty("EligibleBrowserVerified").GetBoolean() && !receipt.GetProperty("PairingVerified").GetBoolean() && !receipt.GetProperty("ProviderExecuted").GetBoolean(),"Protected development claims are invalid.");
        var rows=receipt.GetProperty("CopiedFiles");Need(rows.ValueKind==JsonValueKind.Array && rows.GetArrayLength() is >0 and <=10000,"Protected copy closure is invalid.");
        var expected=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var row in rows.EnumerateArray()){
            Need(row.ValueKind==JsonValueKind.Object && row.EnumerateObject().Count()==3,"Protected copy row is invalid.");
            var path=Text(row,"Path");var length=row.GetProperty("Bytes").GetInt64();var hash=Digest(Text(row,"SHA256"));
            Need(!path.Equals("_development/install-receipt.json",StringComparison.OrdinalIgnoreCase) && expected.Add(path) && length is >=0 and <=268435456,"Protected copy path/length is invalid.");
            Need(files.Length(path)==length && files.Hash(path,268435456)==hash,"Protected copy bytes differ.");
            if(path.Equals("_evidence/manifest.json",StringComparison.OrdinalIgnoreCase))Need(hash==stage,"Protected manifest row differs.");
        }
        Need(new[]{SakerBrowserHostIdentity.Current.ExecutableFile,SakerBrowserHostIdentity.Current.AssemblyFile,"_evidence/manifest.json","_development/WebKitDevelopment.exe","_development/relocated-test-admission.json"}.All(expected.Contains),"Protected copy closure is incomplete.");
        expected.Add("_development/install-receipt.json");
        Need(expected.SetEquals(files.FilePaths()),"Protected installation has extra or missing files.");
    }

    internal static bool TryGetTaskbarRelaunch(string actualProfile,out BrowserTaskbarRelaunch? launch)
    {
        launch=current;
        if(launch!=null && Same(actualProfile,launch.ProfileDirectory))return true;
        launch=null;return false;
    }

    internal static bool TryGetProfileSelection(string actualProfile,out NativeProfileSelection? selection)
    {
        selection=currentSelection;
        if(selection!=null&&Same(actualProfile,selection.DirectoryFor(selection.CurrentId)))return true;
        selection=null;return false;
    }

    internal static string AppUserModelId(string actualProfile)
    {
        var canonical=Path.TrimEndingDirectorySeparator(Path.GetFullPath(actualProfile)).ToUpperInvariant();
        return "WebKitForWindows.Profile."+Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..32];
    }

    internal static Window FailureWindow()
    {
        var body=new StackPanel{Padding=new Thickness(24),Spacing=16,MaxWidth=640};
        body.Children.Add(new TextBlock{Text="The browser could not be opened",FontSize=24,TextWrapping=TextWrapping.Wrap});
        body.Children.Add(new TextBlock{Text="Open the browser from its installed shortcut. Your saved profile has been preserved.",TextWrapping=TextWrapping.Wrap});
        var result=new Window{Title=SakerBrand.Name,Content=body};
        var close=new Button{Content="Close"};close.Click+=(_,_)=>result.Close();body.Children.Add(close);
        return result;
    }

    private sealed record OriginalArguments(string? Profile,string? Url,bool Restore,string? ProfileId,bool Private);
    private static OriginalArguments ParseArguments(IEnumerable<string> values)
    {
        string? profile=null,url=null,profileId=null;bool restore=false,privateWindow=false;
        foreach(var value in values){
            if(value.StartsWith("--profile-directory=",StringComparison.Ordinal)){
                Need(profile==null,"Duplicate profile argument.");profile=value["--profile-directory=".Length..];
                Need(Path.IsPathFullyQualified(profile),"Absolute profile argument required.");
            }else if(value.StartsWith("--profile-id=",StringComparison.Ordinal)){
                Need(profileId==null,"Duplicate profile identity.");profileId=value["--profile-id=".Length..];
                Need(profileId.Length==32&&profileId.All(IsHex),"Canonical named profile identity required.");
            }else if(value==PrivateWindowSettings.Argument){
                Need(!privateWindow,"Duplicate private window argument.");privateWindow=true;
            }else if(value=="--restore-session-on-restart"){
                Need(!restore,"Duplicate restart argument.");restore=true;
            }else{
                Need(url==null && value.Length<=32768 && Uri.TryCreate(value,UriKind.Absolute,out var parsed)
                    && parsed.UserInfo.Length==0 && (parsed.Scheme is "http" or "https" or "file" || parsed.AbsoluteUri=="about:blank"),"Unsupported protected browser argument.");
                url=value;
            }
        }
        return new(profile,url,restore,profileId,privateWindow);
    }
    private static JsonDocument ReadObject(byte[] bytes)
    {
        var result=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=24});
        try{CheckDuplicates(result.RootElement);Need(result.RootElement.ValueKind==JsonValueKind.Object,"Protected receipt object required.");return result;}
        catch{result.Dispose();throw;}
    }
    private static void CheckDuplicates(JsonElement node)
    {
        if(node.ValueKind==JsonValueKind.Object){var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var field in node.EnumerateObject()){Need(names.Add(field.Name),"Duplicate protected receipt field.");CheckDuplicates(field.Value);}}
        else if(node.ValueKind==JsonValueKind.Array)foreach(var item in node.EnumerateArray())CheckDuplicates(item);
    }
    private static string Text(JsonElement node,string key)=>node.GetProperty(key).GetString()??throw new InvalidDataException("Protected receipt string required.");
    private static bool IsHex(char value)=>value is >= '0' and <= '9' or >= 'a' and <= 'f';
    private static string Digest(string value){Need(value.Length==64 && value.All(IsHex),"Protected digest is invalid.");return value;}
    private static bool Same(string left,string right)=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),StringComparison.OrdinalIgnoreCase);
    private static void Need(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
}
