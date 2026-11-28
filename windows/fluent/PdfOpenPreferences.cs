using System.Text.Json;

namespace SakerBrowser;

internal enum PdfOpenPreference { Ask,KeepDownloadedFile }

internal static class PdfOpenPreferences
{
    private const string FileName="pdf-open-preference.json";
    internal static Task<PdfOpenPreference> ReadAsync(string directory,CancellationToken cancellation)=>Task.Run(()=>{
        cancellation.ThrowIfCancellationRequested();var path=Path.Combine(directory,FileName);if(!File.Exists(path))return PdfOpenPreference.Ask;
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("PDF preference is linked.");
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);if(input.Length is <=0 or >4096)throw new InvalidDataException("Invalid PDF preference size.");
        var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);if(input.ReadByte()!=-1)throw new InvalidDataException("PDF preference changed.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=3});var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid PDF preference.");
        var names=new HashSet<string>(StringComparer.Ordinal);foreach(var field in root.EnumerateObject())if(!names.Add(field.Name))throw new InvalidDataException("Duplicate PDF preference.");
        if(!names.SetEquals(new[]{"version","behavior"}) || root.GetProperty("version").GetInt32()!=1)throw new InvalidDataException("This PDF preference requires a newer browser version.");
        return root.GetProperty("behavior").GetString() switch{"ask"=>PdfOpenPreference.Ask,"keep"=>PdfOpenPreference.KeepDownloadedFile,_=>throw new InvalidDataException("Invalid PDF preference choice.")};
    },cancellation);

    internal static Task SaveAsync(string directory,PdfOpenPreference preference,CancellationToken cancellation)=>Task.Run(()=>{
        if(preference is not (PdfOpenPreference.Ask or PdfOpenPreference.KeepDownloadedFile))throw new InvalidDataException("Invalid PDF choice.");
        var path=Path.Combine(directory,FileName);var temporary=Path.Combine(directory,".pdf-open-preference-"+Guid.NewGuid().ToString("N")+".tmp");
        if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("PDF preference is linked.");
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{version=1,behavior=preference==PdfOpenPreference.Ask?"ask":"keep"});
        try{cancellation.ThrowIfCancellationRequested();using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){output.Write(bytes);output.Flush(true);}cancellation.ThrowIfCancellationRequested();File.Move(temporary,path,true);}
        finally{try{if(File.Exists(temporary))File.Delete(temporary);}catch{}}
    },cancellation);
}

public sealed partial class MainWindow
{
    private PdfOpenPreference pdfOpenPreference=PdfOpenPreference.Ask;
    private ProfileStore? pdfOpenPreferenceOwner;
    // Root awaits this when publishing the real profile, before downloads can
    // complete. Native download callbacks only consult this cached enum.
    private async Task InitializePdfOpenPreferencesAsync(ProfileStore owner)
    {
        var preference=PdfOpenPreference.Ask;
        try{preference=await PdfOpenPreferences.ReadAsync(owner.DirectoryPath,CancellationToken.None);}
        catch(Exception error){Log.Write("PDF preference read: "+error.GetType().Name);}
        if(closing || !ReferenceEquals(profile,owner))return;
        pdfOpenPreference=preference;pdfOpenPreferenceOwner=owner;
    }
    private bool KeepCompletedPDF(BrowserDownload item)=>ReferenceEquals(profile,pdfOpenPreferenceOwner)
        && pdfOpenPreference==PdfOpenPreference.KeepDownloadedFile && Path.GetExtension(item.FilePath).Equals(".pdf",StringComparison.OrdinalIgnoreCase);
}
