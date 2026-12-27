using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.SyncTests;

// The spec's own vectors, and comparisons with the other implementations.
internal static class VectorTests
{
    private static JsonElement Data(string name)=>JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Data",name))).RootElement;
    private static readonly JsonElement V1=Data("test-vectors.json"),V2=Data("test-vectors-v2.json");
    private static string Text(this JsonElement e,string name)=>e.GetProperty(name).GetString()!;
    private static byte[] Hex(this JsonElement e,string name)=>Convert.FromHexString(e.Text(name));
    private static byte[] B64(this JsonElement e,string name)=>Convert.FromBase64String(e.Text(name));
    private static string Hex(byte[] data)=>Convert.ToHexStringLower(data);

    [Test] internal static void Argon2MatchesTheFirstVectors()
    {
        foreach(var v in V1.GetProperty("kdf").EnumerateArray()){
            byte[] passphrase=Encoding.UTF8.GetBytes(v.Text("passphrase").Normalize(NormalizationForm.FormC));
            Check.Equal(Hex(passphrase),v.Text("passphraseNfcUtf8Hex"),"NFC");
            var stretched=SyncArgon2.Id(passphrase,v.B64("saltBase64"),v.GetProperty("memoryKiB").GetInt32(),v.GetProperty("iterations").GetInt32(),32,default);
            Check.Equal(Hex(stretched),v.Text("stretchedHex"),v.Text("name"));
            Check.Equal(Hex(SyncCrypto.Hkdf(stretched,"saker-sync v1 master",32)),v.Text("masterKeyHex"),"HKDF");
        }
    }

    [Test] internal static void Argon2MatchesGo()
    {
        int count=0;
        foreach(var c in Data("argon2-go.json").EnumerateArray()){
            var hash=SyncArgon2.Id(c.Hex("Password"),c.Hex("Salt"),c.GetProperty("Memory").GetInt32(),c.GetProperty("Iterations").GetInt32(),c.GetProperty("Length").GetInt32(),default);
            Check.Equal(Hex(hash),c.Text("Hash"),$"case {count}");count++;
        }
        Check.That(count>=50,"at least 50 cases");
    }

    [Test] internal static void KeysFromAPassphrase()
    {
        foreach(var v in V2.GetProperty("keys").EnumerateArray()){
            Check.Equal(Hex(SyncCrypto.AccountSalt(v.Text("username"),v.B64("kdfSaltBase64"))),v.Text("saltHex"),"salt");
            using var keys=SyncCrypto.DeriveKeys(v.Text("username"),v.Text("passphrase"),v.B64("kdfSaltBase64"),v.GetProperty("memoryKiB").GetInt32(),v.GetProperty("iterations").GetInt32());
            Check.Equal(Hex(keys.MasterKey),v.Text("masterKeyHex"),v.Text("name")+" master");
            Check.Equal(Hex(keys.SigningKey.ToArray()),v.Text("signingKeyHex"),v.Text("name")+" signing");
            Check.Equal(Convert.ToBase64String(keys.PublicKey()),v.Text("publicKeyBase64"),v.Text("name")+" public");
        }
        foreach(var v in V2.GetProperty("signingKeyRange").EnumerateArray())Check.Equal(SyncCrypto.ValidSigningKey(v.Hex("candidateHex")),v.GetProperty("valid").GetBoolean(),v.Text("candidateHex"));
    }

    [Test] internal static async Task WeakParametersAreRefused()
    {
        var salt=new byte[16];
        Check.That(SyncCrypto.Acceptable(65536,3,salt)&&SyncCrypto.Acceptable(1048576,10,salt),"the range itself");
        foreach(var (memory,iterations,bytes) in ((int,int,int)[])[(65535,3,16),(1048577,3,16),(65536,2,16),(65536,11,16),(65536,3,15),(65536,3,17),(0,0,0),(int.MinValue,int.MinValue,16)])
            Check.That(!SyncCrypto.Acceptable(memory,iterations,new byte[bytes]),$"{memory}/{iterations}/{bytes}");
        await Check.Fails(SyncError.WeakParameters,()=>{SyncCrypto.DeriveKeys("a","long enough passphrase",salt,1024,1);return Task.CompletedTask;},"derive");
    }

    [Test] internal static void HostsAndProofs()
    {
        foreach(var v in V2.GetProperty("hosts").EnumerateArray())Check.Equal(SyncCrypto.ProofHost(SyncServerAddress.Parse(v.Text("address"))),v.Text("host"),v.Text("address"));
        foreach(var v in V2.GetProperty("proofs").EnumerateArray()){
            var message=SyncCrypto.ProofMessage(v.Text("purpose"),v.Text("username"),v.Text("host"),v.Hex("spkiSha256Hex"),v.B64("challengeBase64"),v.B64("detailBase64"));
            Check.Equal(Hex(message),v.Text("messageHex"),v.Text("purpose"));
            var publicKey=v.B64("publicKeyBase64");
            Check.That(SyncKeys.Verify(publicKey,message,v.B64("signatureBase64")),"the vector's signature");
            using var keys=new SyncKeys(new byte[32],v.Hex("signingKeyHex"));var mine=keys.Sign(message);
            Check.That(mine.Length==64&&SyncKeys.Verify(publicKey,message,mine),"our signature");
            message[^1]^=1;Check.That(!SyncKeys.Verify(publicKey,message,mine),"a changed message");
        }
    }

    [Test] internal static void SealedBoxes()
    {
        foreach(var v in V2.GetProperty("bundles").EnumerateArray().Append(V1.GetProperty("bundle"))){
            var aad=Encoding.UTF8.GetBytes(v.Text("aad"));byte[] key=v.Hex("masterKeyHex"),plaintext=Encoding.UTF8.GetBytes(v.Text("plaintext"));
            Check.Equal(Convert.ToBase64String(SyncCrypto.Seal(plaintext,key,aad,v.B64("nonceBase64")).Ciphertext),v.Text("ciphertextBase64"),"sealed bundle");
            Check.Same(SyncCrypto.Open(v.B64("nonceBase64"),v.B64("ciphertextBase64"),key,aad)!,plaintext,"opened bundle");
            if(v.Text("aad")=="saker-sync v2 bundle"){
                Check.Same(SyncCrypto.BundleAad,aad,"bundle AAD");
                Check.Equal(Encoding.UTF8.GetString(SyncKeyBundle.Read(plaintext).Plaintext),v.Text("plaintext"),"bundle written again");
            }
        }
        foreach(var v in V2.GetProperty("records").EnumerateArray().Append(V1.GetProperty("record")).Append(V1.GetProperty("tombstone"))){
            var aad=SyncCrypto.RecordAad(v.Text("space"),v.Text("collection"),v.Text("id"));Check.Equal(Encoding.UTF8.GetString(aad),v.Text("aad"),"record AAD");
            byte[] key=v.B64("dataKeyBase64"),plaintext=Encoding.UTF8.GetBytes(v.Text("plaintext"));
            Check.Equal(Convert.ToBase64String(SyncCrypto.Seal(plaintext,key,aad,v.B64("nonceBase64")).Ciphertext),v.Text("ciphertextBase64"),"sealed record");
            Check.Same(SyncCrypto.Open(v.B64("nonceBase64"),v.B64("ciphertextBase64"),key,aad)!,plaintext,"opened record");
            Check.That(SyncCrypto.Open(v.B64("nonceBase64"),v.B64("ciphertextBase64"),key,aad[1..])==null,"wrong AAD");
            // A record that names its key has the id that key gives.
            if(v.TryGetProperty("idKeyBase64",out _)&&SyncJson.Parse(plaintext)?["key"]?.Text is {} natural)Check.Equal(SyncCrypto.RecordId(v.B64("idKeyBase64"),v.Text("collection"),natural),v.Text("id"),"record id");
        }
    }

    [Test] internal static void RecordIds()
    {
        foreach(var v in V1.GetProperty("recordIds").EnumerateArray().Concat(V2.GetProperty("recordIds").EnumerateArray()))
            Check.Equal(SyncCrypto.RecordId(v.B64("idKeyBase64"),v.Text("collection"),v.Text("naturalKey")),v.Text("recordId"),v.Text("naturalKey"));
        foreach(var (plain,encoded) in (( string,string)[])[("",""),("f","my"),("fo","mzxq"),("foo","mzxw6"),("foob","mzxw6yq"),("fooba","mzxw6ytb"),("foobar","mzxw6ytboi")])
            Check.Equal(SyncCrypto.Base32(Encoding.ASCII.GetBytes(plain)),encoded,"base32 "+plain);
    }

    [Test] internal static void ClockVectors()
    {
        var hlc=V1.GetProperty("hlc");
        foreach(var v in hlc.GetProperty("format").EnumerateArray()){
            var stamp=new SyncStamp(v.GetProperty("millis").GetInt64(),v.GetProperty("counter").GetInt32(),v.Text("device"));
            Check.Equal(stamp.ToString(),v.Text("stamp"),"format");Check.Equal(SyncStamp.Parse(v.Text("stamp")),stamp,"parse");
        }
        foreach(var v in hlc.GetProperty("compare").EnumerateArray())Check.Equal(Math.Sign(SyncStamp.Compare(v.Text("a"),v.Text("b"))),v.GetProperty("result").GetInt32(),"compare");
        foreach(var v in hlc.GetProperty("tick").EnumerateArray()){
            var clock=new SyncClock(v.Text("device"),v.Text("last"));long now=v.GetProperty("nowMillis").GetInt64();
            if(v.TryGetProperty("received",out var received))clock.Receive(received.GetString()!,now);
            Check.Equal(clock.Tick(now),v.Text("next"),"tick");
        }
        foreach(string bad in (string[])["","1765595700000-0000-","1765595700000-000-dev","176559570000x-0000-dev"," 1765595700000-0000-d","-765595700000-0000-dev"])Check.That(SyncStamp.Parse(bad)==null,bad);
    }

    [Test] internal static void UrlNormalisation()
    {
        foreach(var v in V1.GetProperty("urlNormalisation").EnumerateArray())Check.Equal(SyncCrypto.NormalisedUrl(v.Text("input")),v.Text("normalised"),v.Text("input"));
    }

    [Test] internal static void AutomaticInstallPermissions()
    {
        foreach(var v in V2.GetProperty("extensionPermissions").EnumerateArray()){
            string[] List(string name)=>v.GetProperty(name).EnumerateArray().Select(p=>p.GetString()!).ToArray();
            Check.Equal(new SyncExtensionOffer("a@b.c","A",List("approved")).Covers(List("asked")),v.GetProperty("automatic").GetBoolean(),v.ToString());
        }
        Check.That(!new SyncExtensionOffer("a@b.c","A",null).Covers([]),"without permissions");
        // What a manifest asks for (spec 5.10, condition 6).
        var manifest=SyncJson.Parse(System.Text.Encoding.UTF8.GetBytes("""
            {"permissions":["tabs","storage",{"odd":1}],"optional_permissions":["history"],"host_permissions":["https://a.example/*"],"content_scripts":[{"matches":["<all_urls>"]},{"matches":["https://b.example/*"]}],
             "omnibox":{"keyword":"go"},"devtools_page":"d.html","chrome_url_overrides":{"newtab":"n.html"},"browser_specific_settings":{"gecko":{"data_collection_permissions":{"required":["none","locationInfo"],"optional":["healthInfo"]}}}}
            """))!;
        Check.Same(SyncExtensionOffer.Required(manifest),["<all_urls>","chrome_url_overrides","data:locationInfo","devtools_page","https://a.example/*","https://b.example/*","omnibox:go","storage","tabs","{\"odd\":1}"],"required");
        Check.Equal(SyncExtensionOffer.Required(SyncJson.Of()).Count,0,"nothing");
    }

    // What Saker for macOS (Swift's JSONDecoder and JSONEncoder) makes of the same bytes.
    [Test] internal static void CanonicalJsonMatchesTheMac()
    {
        int count=0;
        foreach(var pair in Data("swift-json.json").EnumerateArray()){
            string input=pair[0].GetString()!;string? mac=pair.GetArrayLength()>1?pair[1].GetString():null;var mine=SyncJson.Parse(Encoding.UTF8.GetBytes(input))?.ToString();
            // Swift takes a comma before the end of a list, which isn't JSON. Nobody writes one.
            if(input.Contains(",]")||input.Contains(",}")){Check.That(mine==null,input);continue;}
            Check.Equal(mine??"refused",mac??"refused",input);count++;
        }
        Check.That(count>30,$"only {count} cases");
    }

    [Test] internal static void PublicKeyInfoIsTheCertificatesOwn()
    {
        foreach(bool elliptic in (bool[])[true,false]){
            using var ec=ECDsa.Create(ECCurve.NamedCurves.nistP256);using var rsa=RSA.Create(2048);
            var request=elliptic?new CertificateRequest("CN=Test",ec,HashAlgorithmName.SHA256):new CertificateRequest("CN=Test",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(1));
            Check.Same(SyncCertificate.PublicKeyInfo(certificate.RawData),elliptic?ec.ExportSubjectPublicKeyInfo():rsa.ExportSubjectPublicKeyInfo(),"SPKI");
            Check.Equal(SyncCertificate.From(certificate).Subject,"Test","subject");
        }
    }

    [Test] internal static async Task ServerAddressesAndInvites()
    {
        foreach(var (text,result) in ((string,string)[])[("nas.local:8443","https://nas.local:8443/"),(" https://NAS.local ","https://nas.local/"),("https://[2001:DB8:0::1]:443/","https://[2001:db8::1]/"),("https://sync.example.com/sync","https://sync.example.com/sync/")])
            Check.Equal(SyncServerAddress.Parse(text).AbsoluteUri,result,text);
        await Check.Fails(SyncError.InsecureAddress,()=>{SyncServerAddress.Parse("http://nas.local");return Task.CompletedTask;},"http");
        foreach(string bad in (string[])["","https://","https://a@b.c/","https://nas.local/?x=1","https://nas.local/#x","https://[fe80::1%25en0]:8443/"])
            await Check.Fails(SyncError.InvalidAddress,()=>{SyncServerAddress.Parse(bad);return Task.CompletedTask;},bad);
        string pin=new('a',64);
        var invite=SyncInvite.Parse($"saker-sync://join?server=https%3A%2F%2Fnas.local%3A8443&invite=ABCD-EFGH&pin=sha256/{pin}")!;
        Check.Equal(invite,new(new("https://nas.local:8443/"),"ABCD-EFGH",pin),"invite");
        Check.That(SyncInvite.Parse("saker-sync://join?server=http%3A%2F%2Fnas.local&invite=A")==null&&SyncInvite.Parse("saker-sync://join?server=nas.local&invite=A&pin=sha256/12")==null&&SyncInvite.Parse("https://join?server=a&invite=b")==null,"bad invites");
        // An invite's pin is for its own server, and must match there even when Windows trusts the certificate.
        var certificate=new SyncCertificate(Convert.FromHexString(pin),"x",null);var other=certificate with{Spki=new byte[32]};
        Check.Equal(SyncServerAddress.Decide(invite.Server,certificate,false,invite).Result,SyncServerAddress.Check.Use,"match");
        Check.Equal(SyncServerAddress.Decide(invite.Server,other,true,invite).Result,SyncServerAddress.Check.Refuse,"mismatch");
        Check.Equal(SyncServerAddress.Decide(new("https://other/"),certificate,false,invite).Result,SyncServerAddress.Check.Ask,"another server");
        Check.Equal(SyncServerAddress.Decide(new("https://other/"),certificate,true,null),(SyncServerAddress.Check.Use,new SyncServerAddress(new("https://other/"))),"trusted");
    }

    [Test] internal static void ReceivedTextAndAddressesAreCleaned()
    {
        Check.Equal(SyncText.Clean("a\u202Eb\nc\u2028\u200Fd",10),"abcd","unsafe characters");
        Check.Equal(SyncText.Clean("می\u200Cخواهم 👩\u200D👩\u200D👧",100),"می\u200Cخواهم 👩\u200D👩\u200D👧","joiners stay");
        Check.Equal(SyncText.Prefix("👩\u200D👩\u200D👧👩\u200D👩\u200D👧",1),"👩\u200D👩\u200D👧","whole characters");
        Check.Equal(SyncText.Clean(" \u0000 ",10),null,"nothing left");
        Check.Equal(SyncText.ReceivedUrl("https://bücher.example/ü?q=é"),"https://xn--bcher-kva.example/%C3%BC?q=%C3%A9","look-alike hosts show their encoded form");
        Check.Equal(SyncText.ReceivedUrl("https://webkit.org/a%20b"),"https://webkit.org/a%20b","plain ones stay");
        foreach(string bad in (string[])["javascript:alert(1)","file:///etc/passwd","https://user:pass@a.b/","https://user@a.b/","ftp://a.b/","https://","data:text/html,x","https://a.b\\@c.d/","https:/a","about:blank"])
            Check.That(SyncText.ReceivedUrl(bad)==null,bad);
        Check.That(SyncText.ReceivedUrl("https://a.b/"+new string('x',8192))==null,"too long");
        Check.That(SyncText.ValidFirefoxId("{d634138d-c276-4fc8-924b-40a0ea21d284}")&&SyncText.ValidFirefoxId("a+b@c.d")&&!SyncText.ValidFirefoxId("a@b@c")&&!SyncText.ValidFirefoxId("{x}")&&!SyncText.ValidFirefoxId("é@b.c")&&!SyncText.ValidFirefoxId("a b@c"),"add-on ids");
        Check.Equal(SyncText.Date("2026-12-13T03:15:00Z")?.ToUnixTimeSeconds(),1797131700L,"date");
        Check.That(SyncText.Date("13/12/2026")==null&&SyncText.Date("2026-12-13T03:15:00")==null,"bad dates");
    }
}
