// Read-only logical MSI snapshot. Stream values are hashed incrementally; the
// embedded CAB is never copied/extracted by the metadata-correction verifier.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed class SakerMsiTableSnapshot {
    public string[] Columns {get;set;}=Array.Empty<string>();
    public string[] Types {get;set;}=Array.Empty<string>();
    public string[] Rows {get;set;}=Array.Empty<string>();
}
public static class SakerMsiSnapshot {
    public static string Row(params string[] values){return JsonSerializer.Serialize(values);}
    [DllImport("msi.dll",CharSet=CharSet.Unicode)]static extern uint MsiOpenDatabaseW(string path,IntPtr mode,out uint database);
    [DllImport("msi.dll",CharSet=CharSet.Unicode)]static extern uint MsiDatabaseOpenViewW(uint database,string sql,out uint view);
    [DllImport("msi.dll")]static extern uint MsiViewExecute(uint view,uint record);
    [DllImport("msi.dll")]static extern uint MsiViewFetch(uint view,out uint record);
    [DllImport("msi.dll")]static extern uint MsiViewGetColumnInfo(uint view,int kind,out uint record);
    [DllImport("msi.dll")]static extern uint MsiRecordGetFieldCount(uint record);
    [DllImport("msi.dll")][return:MarshalAs(UnmanagedType.Bool)]static extern bool MsiRecordIsNull(uint record,uint field);
    [DllImport("msi.dll",CharSet=CharSet.Unicode)]static extern uint MsiRecordGetStringW(uint record,uint field,StringBuilder text,ref uint length);
    [DllImport("msi.dll")]static extern uint MsiRecordReadStream(uint record,uint field,byte[] buffer,ref uint bytes);
    [DllImport("msi.dll")]static extern uint MsiCloseHandle(uint handle);
    static void Need(uint code){if(code!=0)throw new IOException("Read-only MSI snapshot failed: "+code);}
    static string Text(uint record,uint field){uint length=0;uint code=MsiRecordGetStringW(record,field,null,ref length);if(code!=0&&code!=234)Need(code);var value=new StringBuilder(checked((int)length+1));length++;Need(MsiRecordGetStringW(record,field,value,ref length));return value.ToString();}
    static object Stream(uint record,uint field){
        using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256)){
            byte[] buffer=new byte[65536];long total=0;
            while(true){uint count=(uint)buffer.Length;Need(MsiRecordReadStream(record,field,buffer,ref count));if(count==0)break;total=checked(total+count);if(total>1073741824)throw new IOException("Bounded MSI stream required");hash.AppendData(buffer,0,(int)count);}
            return new {StreamBytes=total,StreamSHA256=Convert.ToHexStringLower(hash.GetHashAndReset())};
        }
    }
    static SakerMsiTableSnapshot Table(uint database,string name){
        if(name.Length==0||name.Contains('`'))throw new IOException("Canonical MSI table required");
        uint view=0,names=0,types=0,record=0;
        try{
            Need(MsiDatabaseOpenViewW(database,"SELECT * FROM `"+name+"`",out view));Need(MsiViewExecute(view,0));
            Need(MsiViewGetColumnInfo(view,0,out names));Need(MsiViewGetColumnInfo(view,1,out types));uint width=MsiRecordGetFieldCount(names);
            var result=new SakerMsiTableSnapshot{Columns=new string[width],Types=new string[width]};
            for(uint field=1;field<=width;field++){result.Columns[field-1]=Text(names,field);result.Types[field-1]=Text(types,field);}
            var rows=new List<string>();
            while(true){uint code=MsiViewFetch(view,out record);if(code==259)break;Need(code);
                try{var values=new object[width];for(uint field=1;field<=width;field++){
                    if(MsiRecordIsNull(record,field))values[field-1]=null;
                    else if(result.Types[field-1].StartsWith("v",StringComparison.OrdinalIgnoreCase))values[field-1]=Stream(record,field);
                    else values[field-1]=Text(record,field);
                }rows.Add(JsonSerializer.Serialize(values));}
                finally{MsiCloseHandle(record);record=0;}
            }
            rows.Sort(StringComparer.Ordinal);result.Rows=rows.ToArray();return result;
        }finally{if(record!=0)MsiCloseHandle(record);if(types!=0)MsiCloseHandle(types);if(names!=0)MsiCloseHandle(names);if(view!=0)MsiCloseHandle(view);}
    }
    public static string Read(string path){
        uint database=0;
        try{
            Need(MsiOpenDatabaseW(path,IntPtr.Zero,out database));
            var tables=Table(database,"_Tables");var names=new SortedSet<string>(StringComparer.Ordinal);
            foreach(string row in tables.Rows){var values=JsonSerializer.Deserialize<string[]>(row);names.Add(values[0]);}
            // Virtual stream/storage tables are not guaranteed to occur in
            // _Tables. Include them explicitly so every embedded blob is bound.
            names.Add("_Tables");names.Add("_Columns");names.Add("_Streams");names.Add("_Storages");
            var result=new SortedDictionary<string,SakerMsiTableSnapshot>(StringComparer.Ordinal);
            foreach(string name in names)result.Add(name,Table(database,name));
            return JsonSerializer.Serialize(result);
        }finally{if(database!=0)MsiCloseHandle(database);}
    }
}
