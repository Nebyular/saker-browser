namespace SakerBrowser;

internal enum SyncError
{
    InvalidAddress,InsecureAddress,UnsupportedServer,WeakParameters,WeakPassphrase,InvalidUsername,RegistrationClosed,
    UntrustedCertificate,CertificateChanged,
    // The certificate's key changed between the challenge and the proof (spec 7.3): sign-in starts again, once.
    CertificateSwitched,
    // 421: the proof names another server. There is no way round it.
    WrongAddress,
    // 409 challenge: it expired or was used. Tried again once.
    Challenge,
    Transport,BadResponse,TooMuchData,
    // 401: the token is no longer valid (signed out, removed, or the passphrase changed on another device).
    SignedOut,
    WrongSignIn,WrongPassphrase,PassphraseChanged,UsernameTaken,
    Server,BundleConflict,DamagedBundle,BundleRollback,BundleMismatch,
    // Records were encrypted with an older key bundle than the server's (spec 7.7): read it again and retry.
    StaleBundle,
    RotationUnfinished,
    // Joining a space whose keys are being changed: another device has to sync first (spec 3.5).
    JoinMustWait,
    // The keys changed after the first sync's summary was made: it has to be made again.
    PlanOutdated,
    NotSignedIn,SpaceGone,SpaceInUse,SecretStore,
}

internal sealed class SyncException : Exception
{
    internal SyncError Error {get;}
    internal SyncCertificate? Certificate {get;init;}
    internal SyncWrappedBundle? Bundle {get;init;}
    internal int Status {get;init;}
    // Letters and hyphens from the server's own list of codes, or "".
    internal string Code {get;init;}="";
    internal TimeSpan? RetryAfter {get;init;}
    // What the server or the system said, cleaned for showing. Never logged.
    internal string Detail {get;init;}="";
    internal SyncException(SyncError error,Exception? inner=null):base(null,inner)=>Error=error;

    // For the log: never anything the server wrote.
    internal string LogText=>Error==SyncError.Server?$"The server answered {Status}{(Code==""?"":" ("+Code+")")}":Error.ToString();

    public override string Message=>Error switch{
        SyncError.InvalidAddress=>"Enter the server's address, such as https://nas.local:8443.",
        SyncError.InsecureAddress=>"Saker Sync needs an https:// address.",
        SyncError.UnsupportedServer=>"Saker can't sync with this server until it's updated or its setup is finished.",
        SyncError.WeakParameters=>"The server asked for key parameters Saker doesn't accept.",
        SyncError.WeakPassphrase=>$"Use a passphrase of at least {SyncCrypto.MinimumPassphraseLength} characters.",
        SyncError.InvalidUsername=>"A username is 1 to 64 letters, digits and . _ @ + - characters, and starts with a letter or digit.",
        SyncError.RegistrationClosed=>"This server isn't accepting new accounts.",
        SyncError.UntrustedCertificate=>"Windows doesn't trust this server's certificate. Check its fingerprint before going on.",
        SyncError.CertificateChanged=>$"The server's certificate changed (now {Certificate?.Grouped}). Saker won't connect until you confirm the new one.",
        SyncError.CertificateSwitched=>"The server's certificate changed while signing in. Try again.",
        SyncError.WrongAddress=>"This connection doesn't lead directly to the server. A proxy, security software or someone else may be in between, so Saker didn't sign in.",
        SyncError.Challenge=>"Signing in took too long. Try again.",
        SyncError.Transport=>"Couldn't reach the server"+(Detail==""?".":": "+Detail),
        SyncError.BadResponse=>"The server sent a response Saker doesn't understand.",
        SyncError.TooMuchData=>"The server sent more data than Saker accepts in one sync.",
        SyncError.SignedOut=>"This PC was signed out of Saker Sync. Sign in again with your passphrase.",
        SyncError.WrongSignIn=>"The username or passphrase is wrong, or the account needs an update on a device that already uses it.",
        SyncError.WrongPassphrase=>"The passphrase is wrong.",
        SyncError.PassphraseChanged=>"The server says this account's passphrase was changed. Sign in only if you changed it.",
        SyncError.UsernameTaken=>"That username is taken.",
        SyncError.BundleConflict=>"Another device changed the account's keys at the same time. Try again.",
        SyncError.DamagedBundle=>"The account's keys could not be read.",
        SyncError.BundleRollback=>"The server sent older account keys than this PC already has. Saker won't use them; check the server.",
        SyncError.BundleMismatch=>"The server sent account keys that don't match their revision. Saker won't use them; check the server.",
        SyncError.StaleBundle=>"The account's keys changed while Saker was sending. It will try again.",
        SyncError.RotationUnfinished=>"Saker couldn't finish changing the account's keys. Until it does, a removed device's keys may still work. Saker will try again at the next sync.",
        SyncError.JoinMustWait=>"The account's keys are being changed. Another of your devices has to sync first. Try again after that.",
        SyncError.PlanOutdated=>"The account's keys changed meanwhile. Check the summary again.",
        SyncError.NotSignedIn=>"This profile isn't signed in to Saker Sync.",
        SyncError.SpaceGone=>"This profile's space was deleted from the account. Turn off sync, then set it up again.",
        SyncError.SpaceInUse=>"Another profile on this PC already uses that space.",
        SyncError.SecretStore=>"Saker's sync keys could not be read or saved on this PC.",
        _=>Status switch{
            429=>"The server is limiting requests. Saker will try again later.",
            507=>"The server is out of space, so it isn't accepting changes.",
            413=>"The server has no room for more of this account's data.",
            409=>"Another device changed the account at the same time. Saker will try again.",
            _=>(Status>=500?$"The server had a problem ({Status}).":$"The server refused the request ({Status}).")+(Detail==""?"":$" It said: “{Detail}”"),
        },
    };
}
