namespace SakerBrowser.SyncTests;

// Only on Windows: the keys, kept with DPAPI.
internal static class WindowsTests
{
    [Test] internal static async Task SecretsAreKeptForThisUserOnly()
    {
        string folder=Directory.CreateTempSubdirectory("saker-sync-dpapi").FullName,file=Path.Combine(folder,"sync.keys");var store=new DpapiSyncSecretStore(file);
        Check.That(store.Load()==null,"nothing yet");byte[] key=[..Enumerable.Range(0,32).Select(i=>(byte)i)];
        store.Save(new("first",key,"bundle"u8.ToArray(),key));store.Save(new("a-token",key,"bundle"u8.ToArray(),key){NextMasterKey=key});
        var back=new DpapiSyncSecretStore(file).Load()!;Check.Equal(back.Token,"a-token","token");Check.That(back.MasterKey.SequenceEqual(key)&&back.LocalKey.SequenceEqual(key)&&back.NextMasterKey!.SequenceEqual(key)&&back.Bundle.SequenceEqual("bundle"u8.ToArray()),"keys");
        byte[] saved=File.ReadAllBytes(file);Check.That(saved.AsSpan().IndexOf("a-token"u8)<0&&saved.AsSpan().IndexOf("masterKey"u8)<0,"not readable in the file");
        saved[^1]^=1;File.WriteAllBytes(file,saved);await Check.Fails(SyncError.SecretStore,()=>{store.Load();return Task.CompletedTask;},"damaged");Check.That(File.Exists(file),"and left as it is");
        store.Delete();store.Delete();Check.That(store.Load()==null&&Directory.GetFiles(folder).Length==0,"deleted");Directory.Delete(folder,true);
    }
}
