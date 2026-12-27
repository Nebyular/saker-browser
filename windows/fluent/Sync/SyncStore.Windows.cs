using System.Security.Cryptography;

namespace SakerBrowser;

// A profile's sync secrets in a file only this Windows user can read (DPAPI). Written whole, so a crash leaves the old ones or the new.
internal sealed class DpapiSyncSecretStore(string file) : ISyncSecretStore
{
    private static readonly byte[] Entropy=SHA256.HashData("Saker Sync secrets"u8);

    public SyncSecrets? Load()
    {
        byte[] plain=[];
        try{
            if(!File.Exists(file))return null;
            plain=WindowsDpapi.Unprotect(File.ReadAllBytes(file),Entropy);return SyncSecrets.Decode(plain);
        }catch(Exception error) when(error is VaultDataException or IOException or UnauthorizedAccessException){throw new SyncException(SyncError.SecretStore,error);}
        finally{CryptographicOperations.ZeroMemory(plain);}
    }
    public void Save(SyncSecrets secrets)
    {
        var plain=secrets.Encode();
        try{
            string temporary=file+".new";
            using(var output=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None)){output.Write(WindowsDpapi.Protect(plain,Entropy));output.Flush(true);}
            File.Move(temporary,file,true);
        }catch(Exception error) when(error is VaultDataException or IOException or UnauthorizedAccessException){throw new SyncException(SyncError.SecretStore,error);}
        finally{CryptographicOperations.ZeroMemory(plain);}
    }
    public void Delete()
    {
        try{File.Delete(file);File.Delete(file+".new");}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){throw new SyncException(SyncError.SecretStore,error);}
    }
}
