using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace SakerBrowser.Extensions;

// Only Firefox's installed native-host registry is an executable authority.
// An extension supplies a host *name*, never a command, path or arguments.
// Resolve/start/IO/disposal run on workers; no native host blocks WinUI or the
// synchronous injected-bundle request stack. No host output is logged.
internal sealed class ExtensionNativeMessagingTransport : IDisposable
{
    internal const int MaximumMessageBytes=1024*1024;
    internal static readonly TimeSpan SingleMessageDeadline=TimeSpan.FromSeconds(30);
    private const int MaximumManifestBytes=256*1024;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private readonly Process process;
    private readonly int processId;
    private int firstReceivedFrame;
    private readonly Stream input,output;
    private readonly SemaphoreSlim writes=new(1,1);
    private readonly Task stderrDrain;
    private int disposed;

    private ExtensionNativeMessagingTransport(Process owned,int ownedProcessId)
    {
        process=owned;processId=ownedProcessId;input=owned.StandardInput.BaseStream;output=owned.StandardOutput.BaseStream;
        // Drain, but never retain or publish native diagnostics: password
        // managers and other installed hosts may put private data on stderr.
        stderrDrain=DrainError(owned.StandardError);
    }

    private enum Observation { ProcessStarted, ProcessExited, FirstFrameReceived }
    private static void Observe(Observation observation,int ownedProcessId)
    {
        // Only fixed categories and this creation's cached PID enter logs.
        // Observations never change transport outcomes if logging is unavailable.
        try{
            var category=observation switch {
                Observation.ProcessStarted=>"process-start",
                Observation.ProcessExited=>"process-exit",
                Observation.FirstFrameReceived=>"first-valid-frame",
                _=>throw new ArgumentOutOfRangeException(nameof(observation))
            };
            Log.Write("Native messaging transport "+category+" pid="+ownedProcessId);
        }catch{}
    }

    internal static bool ValidApplication(string name)
    {
        if(name.Length is 0 or >128 || name[0]=='.' || name[^1]=='.')return false;
        var dot=false;
        foreach(var symbol in name){if(symbol=='.'){if(dot)return false;dot=true;}else{if(symbol is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '_')return false;dot=false;}}
        return true;
    }

    internal static async Task<ExtensionNativeMessagingTransport> StartAsync(string application,string sourceId,Func<CancellationToken,Task> authorize,CancellationToken token)
    {
        if(!OperatingSystem.IsWindows())throw Failure("Native messaging is only available on Windows in this build.");
        if(!ValidApplication(application) || sourceId.Length is 0 or >256 || sourceId.Any(char.IsControl))throw Failure("Invalid native application or extension identifier.");
        token.ThrowIfCancellationRequested();
        // Until the application is known to allow this extension, every failure
        // looks the same to it: it must not learn what is installed.
        var permitted=false;
        try{
            var manifestPath=FindManifest(application);
            using var manifest=OpenPlainFile(manifestPath,".json");
            if(manifest.Length is 0 or >MaximumManifestBytes)throw Failure("The registered native application manifest is invalid or too large.");
            var bytes=new byte[checked((int)manifest.Length)];manifest.ReadExactly(bytes);
            using var parsed=JsonDocument.Parse(StrictUtf8.GetString(bytes),new JsonDocumentOptions{MaxDepth=16});
            var root=parsed.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)throw Failure("The registered native application manifest is invalid.");
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in root.EnumerateObject())if(!names.Add(property.Name))throw Failure("The native application manifest contains duplicate properties.");
            if(Field(root,"name")!=application || Field(root,"type")!="stdio")throw Failure("The registered native application manifest has an unsupported name or connection type.");
            if(!root.TryGetProperty("allowed_extensions",out var allowed) || allowed.ValueKind!=JsonValueKind.Array || allowed.GetArrayLength() is 0 or >256)
                throw Failure("This native application has no valid Firefox extension allowlist.");
            var listed=false;
            foreach(var item in allowed.EnumerateArray()){
                if(item.ValueKind!=JsonValueKind.String || item.GetString() is not {Length:>0 and <=256} id || id.Any(char.IsControl))throw Failure("The native application extension allowlist is invalid.");
                if(id==sourceId)listed=true;
            }
            if(!listed)throw Failure("This native application does not allow this extension.");
            permitted=true;
            var executable=Field(root,"path");
            if(executable.Length==0)throw Failure("The native application manifest has no executable path.");
            if(!Path.IsPathFullyQualified(executable))executable=Path.GetFullPath(executable,Path.GetDirectoryName(manifestPath)!);
            // A batch/script association would introduce a command interpreter.
            // Only a registered executable is supported; nothing is installed or
            // registered on the extension's behalf.
            using var image=OpenPlainFile(executable,".exe");
            if(image.Length<64 || image.ReadByte()!='M' || image.ReadByte()!='Z')throw Failure("The registered native application is not a Windows executable.");
            await authorize(token).ConfigureAwait(false);token.ThrowIfCancellationRequested();
            var start=new ProcessStartInfo{
                FileName=executable,WorkingDirectory=Path.GetDirectoryName(executable)!,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
            };
            // Firefox's protocol arguments are the manifest location and
            // original Gecko add-on ID, not our private installed-package ID.
            start.ArgumentList.Add(manifestPath);start.ArgumentList.Add(sourceId);
            foreach(var key in start.Environment.Keys.Where(key=>key.StartsWith("WEBKIT_",StringComparison.OrdinalIgnoreCase)).ToArray())start.Environment.Remove(key);
            token.ThrowIfCancellationRequested();
            Process? owned=null;
            try{
                owned=Process.Start(start)??throw Failure("The registered native application could not be started.");
                // Cache the process handle while this is our exact creation.
                // Cleanup owns this object; it never kills by an unbound PID.
                _=owned.SafeHandle;var ownedProcessId=owned.Id;
                Observe(Observation.ProcessStarted,ownedProcessId);
                var connection=new ExtensionNativeMessagingTransport(owned,ownedProcessId);owned=null;
                if(token.IsCancellationRequested){connection.Dispose();token.ThrowIfCancellationRequested();}
                return connection;
            }
            // Only this exact bridge creation is owned. A vendor bridge may
            // launch a shared desktop application; its descendants are not
            // browser-owned processes and must survive bridge cleanup.
            finally{if(owned!=null){try{if(!owned.HasExited)owned.Kill(entireProcessTree:false);}catch{}owned.Dispose();}}
        }
        catch(NativeMessagingException error) when(!permitted){Log.Write("Native messaging refused: "+error.Message);throw NotAvailable();}
        catch(NativeMessagingException){throw;}
        catch(OperationCanceledException){throw;}
        catch(Exception error) when(!permitted){Log.Write("Native messaging refused: "+error.GetType().Name);throw NotAvailable();}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException or ArgumentException or System.ComponentModel.Win32Exception or System.Security.SecurityException){throw Failure("The registered native application could not be read or started.");}
    }

    private static NativeMessagingException NotAvailable()=>Failure("This native application is not installed or does not allow this extension.");
    private static string FindManifest(string application)
    {
        // Per-user registration wins. Within each hive, Firefox checks the
        // 32-bit view before the native 64-bit view on a 64-bit Windows host.
        var views=Environment.Is64BitOperatingSystem?new[]{RegistryView.Registry32,RegistryView.Registry64}:new[]{RegistryView.Registry32};
        foreach(var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})foreach(var view in views){
            try{
                using var root=RegistryKey.OpenBaseKey(hive,view);
                using var key=root.OpenSubKey(@"SOFTWARE\Mozilla\NativeMessagingHosts\"+application,writable:false);
                if(key==null)continue;
                if(key.GetValueKind("")!=RegistryValueKind.String || key.GetValue("",null,RegistryValueOptions.DoNotExpandEnvironmentNames) is not string path || !LocalAbsolute(path))
                    throw Failure("The registered native application manifest path is invalid.");
                return Path.GetFullPath(path);
            }
            catch(NativeMessagingException){throw;}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Security.SecurityException){throw Failure("The native application registration could not be read.");}
        }
        throw Failure("No native application of this name is registered for Firefox.");
    }

    private static bool LocalAbsolute(string path)
        =>path.Length is >3 and <=32760 && Path.IsPathFullyQualified(path) && char.IsAsciiLetter(path[0]) && path[1]==':' && path[2]=='\\'
            && path.IndexOf(':',2)<0 && !path.Any(char.IsControl) && !path.Contains('"');

    private static FileStream OpenPlainFile(string path,string extension)
    {
        if(!LocalAbsolute(path) || !Path.GetExtension(path).Equals(extension,StringComparison.OrdinalIgnoreCase) || new DriveInfo(Path.GetPathRoot(path)!).DriveType!=DriveType.Fixed)throw Failure("The registered native application uses an unsupported local path.");
        path=Path.GetFullPath(path);
        for(var current=path;current!=null;current=Path.GetDirectoryName(current)){
            if((File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)throw Failure("Native application paths containing links are unsupported.");
        }
        // Keep the exact manifest and executable deny-write/delete leases
        // through validation and process creation, rather than rereading a
        // mutable manifest between its allowlist check and launch.
        return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
    }

    private static string Field(JsonElement root,string name)
        =>root.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String && value.GetString() is {Length:<=32760} text && !text.Any(char.IsControl)?text:throw Failure("The native application manifest is invalid.");

    internal static byte[] Encode(JsonElement message)
    {
        if(message.ValueKind==JsonValueKind.Undefined)throw Failure("A native message must be JSON serializable.");
        var bytes=JsonSerializer.SerializeToUtf8Bytes(message);
        if(bytes.Length is 0 or >MaximumMessageBytes)throw Failure("Native messages are limited to 1 MiB in this build.");
        return bytes;
    }

    internal async Task WriteAsync(byte[] message,CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
        if(message.Length is 0 or >MaximumMessageBytes)throw Failure("Native messages are limited to 1 MiB in this build.");
        await writes.WaitAsync(token).ConfigureAwait(false);
        try{
            var prefix=new byte[4];BinaryPrimitives.WriteUInt32LittleEndian(prefix,(uint)message.Length);
            await input.WriteAsync(prefix,token).ConfigureAwait(false);await input.WriteAsync(message,token).ConfigureAwait(false);await input.FlushAsync(token).ConfigureAwait(false);
        }
        finally{writes.Release();}
    }

    internal async Task<JsonElement> ReadAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
        var prefix=new byte[4];
        try{await output.ReadExactlyAsync(prefix,token).ConfigureAwait(false);}catch(EndOfStreamException){throw Failure("The native application disconnected.");}
        var length=BinaryPrimitives.ReadUInt32LittleEndian(prefix);
        if(length is 0 or >MaximumMessageBytes)throw Failure("The native application sent a message exceeding the 1 MiB limit.");
        var payload=new byte[checked((int)length)];
        try{
            await output.ReadExactlyAsync(payload,token).ConfigureAwait(false);
            using var parsed=JsonDocument.Parse(StrictUtf8.GetString(payload),new JsonDocumentOptions{MaxDepth=64});var result=parsed.RootElement.Clone();
            // A record means actual complete framing, strict UTF-8 and valid JSON;
            // it neither reveals the payload nor establishes provider pairing.
            if(Interlocked.Exchange(ref firstReceivedFrame,1)==0)Observe(Observation.FirstFrameReceived,processId);
            return result;
        }
        catch(EndOfStreamException){throw Failure("The native application closed an incomplete message.");}
        catch(Exception error) when(error is JsonException or DecoderFallbackException){throw Failure("The native application sent invalid UTF-8 JSON.");}
    }

    private static async Task DrainError(StreamReader reader)
    {
        var buffer=new char[4096];try{while(await reader.ReadAsync(buffer).ConfigureAwait(false)!=0){}}catch(Exception error) when(error is IOException or ObjectDisposedException or InvalidOperationException){}
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        // Worker-only finalization. Closing stdin gives cooperative hosts a
        // chance to exit; this exact owned bridge is then terminated if live.
        // Descendants may be a shared vendor desktop application, so closing
        // our connection never grants ownership of that process tree.
        try{input.Dispose();}catch{}
        try{
            if(process.HasExited || process.WaitForExit(300))Observe(Observation.ProcessExited,processId);
            else process.Kill(entireProcessTree:false); // Forced termination is not a normal-exit observation.
        }catch{}
        try{output.Dispose();}catch{}try{process.StandardError.Dispose();}catch{}process.Dispose();
        _=stderrDrain; // Drain owns no retained diagnostic text.
    }

    internal static NativeMessagingException Failure(string message)=>new(message);
}

internal sealed class NativeMessagingException(string message) : Exception(message) { }
