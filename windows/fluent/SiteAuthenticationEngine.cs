using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal sealed class SiteAuthenticationRequest
{
    private IntPtr listener;
    private readonly int thread=Environment.CurrentManagedThreadId;
    private readonly Action<SiteAuthenticationRequest> completed;
    internal EngineTab Tab {get;}
    internal long Generation {get;}
    internal string Host {get;}
    internal string Realm {get;}
    internal int Port {get;}
    internal int PreviousFailures {get;}
    internal bool IsProxy {get;}
    internal bool Secure {get;}
    internal bool IsCompleted=>listener==IntPtr.Zero;
    internal Action? CancelPrompt;
    internal SiteAuthenticationRequest(EngineTab tab,IntPtr challenge,Action<SiteAuthenticationRequest> completed) {
        Tab=tab;Generation=tab.DocumentGeneration;this.completed=completed;
        var space=AuthWK.WKAuthenticationChallengeGetProtectionSpace(challenge);
        Host=WK.TakeString(AuthWK.WKProtectionSpaceCopyHost(space));Realm=WK.TakeString(AuthWK.WKProtectionSpaceCopyRealm(space));
        Port=AuthWK.WKProtectionSpaceGetPort(space);PreviousFailures=AuthWK.WKAuthenticationChallengeGetPreviousFailureCount(challenge);
        IsProxy=AuthWK.WKProtectionSpaceGetIsProxy(space);Secure=AuthWK.WKProtectionSpaceGetReceivesCredentialSecurely(space);
        listener=WK.WKRetain(AuthWK.WKAuthenticationChallengeGetDecisionListener(challenge));
    }
    internal void Complete(string? username=null,string? password=null) {
        if(Environment.CurrentManagedThreadId!=thread)throw new InvalidOperationException("Authentication completion must use its UI thread");
        if(IsCompleted)return;
        var owned=listener;listener=IntPtr.Zero;IntPtr user=IntPtr.Zero,secret=IntPtr.Zero,credential=IntPtr.Zero;
        try {
            if(username==null || password==null || Tab.Closed || Tab.DocumentGeneration!=Generation) {
                AuthWK.WKAuthenticationDecisionListenerCancel(owned);try{CancelPrompt?.Invoke();}catch{}return;
            }
            if(username.Contains('\0') || password.Contains('\0'))throw new ArgumentException("Credentials cannot contain null characters");
            user=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(username+"\0"));secret=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(password+"\0"));
            credential=AuthWK.WKCredentialCreate(user,secret,0); // PersistenceNone; no profile/password-manager write.
            if(credential==IntPtr.Zero)throw new InvalidOperationException("Could not create authentication credential");
            AuthWK.WKAuthenticationDecisionListenerUseCredential(owned,credential);
        }catch{AuthWK.WKAuthenticationDecisionListenerCancel(owned);throw;}
        finally{if(credential!=IntPtr.Zero)WK.WKRelease(credential);if(secret!=IntPtr.Zero)WK.WKRelease(secret);if(user!=IntPtr.Zero)WK.WKRelease(user);WK.WKRelease(owned);completed(this);}
    }
}

internal sealed partial class EngineTab {internal AuthWK.Challenge? AuthenticationCallback;}

internal sealed partial class WebKitHost
{
    private readonly HashSet<SiteAuthenticationRequest> authenticationRequests=[];
    internal Action<SiteAuthenticationRequest>? AuthenticationRequested;
    private void AttachAuthenticationClient(EngineTab tab,IntPtr[] pointers) {
        tab.AuthenticationCallback=(page,challenge,info)=> {
            SiteAuthenticationRequest? request=null;
            try {
                var listener=AuthWK.WKAuthenticationChallengeGetDecisionListener(challenge);
                var space=AuthWK.WKAuthenticationChallengeGetProtectionSpace(challenge);
                var scheme=AuthWK.WKProtectionSpaceGetAuthenticationScheme(space);
                // Only HTTP Basic/Digest. In particular never synthesize a TLS
                // trust credential or enable OS integrated credential forwarding. Nor for the
                // refused document of an unretired page (OF14).
                if(disposed || tab.Closed || tab.IsExtensionHost || page!=tab.Page || Unretired(tab) && tab.Committed=="" || scheme is not (2 or 3) || AuthWK.WKAuthenticationChallengeGetPreviousFailureCount(challenge)>=3) {AuthWK.WKAuthenticationDecisionListenerCancel(listener);return;}
                request=new SiteAuthenticationRequest(tab,challenge,value=>authenticationRequests.Remove(value));authenticationRequests.Add(request);
                if(AuthenticationRequested==null)request.Complete();else AuthenticationRequested(request);
            }catch(Exception error){Log.Write("HTTP authentication callback: "+error.GetType().Name);if(request!=null)request.Complete();else AuthWK.WKAuthenticationDecisionListenerCancel(AuthWK.WKAuthenticationChallengeGetDecisionListener(challenge));}
        };
        pointers[14]=Marshal.GetFunctionPointerForDelegate(tab.AuthenticationCallback);
    }
    internal void CancelAuthenticationRequests(EngineTab tab) {foreach(var request in authenticationRequests.Where(value=>value.Tab==tab).ToArray())request.Complete();}
}
