using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetPilot;

// Separate from the ownership journal: failure of a diagnostic write must never stop recovery.
internal static class DnsAudit
{
    private const string FileName="dns-audit.jsonl";
    private const int Limit=1024*1024;
    private static readonly object Gate=new();
    private static readonly AsyncLocal<Context?> Current=new();
    private static readonly AsyncLocal<string?> TestFolder=new();
    private static bool enabled;
    internal static void Enable()=>enabled=true;
    private sealed record Context(Guid Id,string Operation,string? Adapter,Stopwatch Timer);
    internal static Guid CurrentId=>Current.Value?.Id??Guid.Empty;
    private sealed class Scope(Action cleanup):IDisposable { public void Dispose()=>cleanup(); }
    internal static IDisposable InDirectory(string directory)
    {
        var old=TestFolder.Value;TestFolder.Value=directory;
        return new Scope(()=>TestFolder.Value=old);
    }
    internal static IDisposable Begin(string operation,string? adapterId=null,Guid? id=null)
    {
        var old=Current.Value;
        Current.Value=new Context(id is Guid key && key!=Guid.Empty?key:Guid.NewGuid(),operation,adapterId,Stopwatch.StartNew());
        return new Scope(()=>Current.Value=old);
    }
    internal static IDisposable? Join(string operation,string? adapterId=null)
        => Current.Value==null?Begin(operation,adapterId):null;

    internal sealed record FamilyState(bool Enabled,string Source,int Configured,int Effective,bool LocalConfigured,bool LocalEffective);
    internal sealed record Failure(string Type,int HResult,int? NativeCode,string Category);
    internal sealed record Entry(DateTimeOffset Utc,string Version,Guid OperationId,string Operation,long ElapsedMs,
        string Step,string Result,string? Reason,string? Adapter,bool? Up,string? Family,FamilyState? IPv4,FamilyState? IPv6,
        int? ExitCode,int? Attempt,Failure[] Errors);
    private static readonly JsonSerializerOptions Format=new(){DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull};
    private static string? Mask(string? id)=>Guid.TryParse(id,out var g)
        ?Convert.ToHexString(SHA256.HashData(g.ToByteArray()))[..12]:null;
    private static FamilyState Summary(DnsFamilySnapshot s)=>new(s.Enabled,s.Source.ToString(),s.Servers.Length,
        s.EffectiveServers.Length,s.Servers.Any(DnsState.IsLocal),s.EffectiveServers.Any(DnsState.IsLocal));
    private static IEnumerable<Failure> Causes(Exception? e)
    {
        if(e==null) yield break;
        var pending=new Queue<Exception>();pending.Enqueue(e);
        for(int i=0;i<16 && pending.Count!=0;i++)
        {
            var x=pending.Dequeue();
            yield return new Failure(x.GetType().Name,x.HResult,(x as Win32Exception)?.NativeErrorCode,x switch {
                UnownedLoopbackException=>"orphan-loopback", DnsCommandStillRunningException=>"writer-running",
                Win32Exception {NativeErrorCode:1722 or 1726 or 1727}=>"windows-rpc",
                Win32Exception {NativeErrorCode:1223}=>"uac-cancelled",
                UnauthorizedAccessException or Win32Exception {NativeErrorCode:5 or 740}=>"access-denied",
                InvalidDataException=>"invalid-state",TimeoutException or OperationCanceledException=>"timeout-or-cancelled",
                IOException=>"io",_=>"operation"});
            if(x is AggregateException a) foreach(var child in a.InnerExceptions.Take(16)) pending.Enqueue(child);
            else if(x.InnerException!=null) pending.Enqueue(x.InnerException);
        }
    }
    // Text fields are fixed operation codes only, never raw arguments, names, URLs or exception text.
    internal static void Record(string step,string result,Exception? error=null,string? adapterId=null,AdapterDnsSnapshot? state=null,
        DnsFamily? family=null,int? exitCode=null,string? reason=null,int? attempt=null)
    {
        if(!enabled && TestFolder.Value==null) return;
        try
        {
            var ctx=Current.Value;
            var row=new Entry(DateTimeOffset.UtcNow,AppVersion.Current,ctx?.Id??Guid.NewGuid(),ctx?.Operation??"runtime",
                ctx?.Timer.ElapsedMilliseconds??0,step,result,reason,Mask(state?.AdapterId??adapterId??ctx?.Adapter),state?.Up,
                family?.ToString(),state==null?null:Summary(state.IPv4),state==null?null:Summary(state.IPv6),
                exitCode,attempt,Causes(error).ToArray());
            string line=JsonSerializer.Serialize(row,Format)+Environment.NewLine;
            lock(Gate)
            {
                var dir=TestFolder.Value;
                bool elevated=false;
                if(dir==null)
                {
                    if(ServiceInstaller.IsAdministrator)
                    {
                        elevated=true;dir=AppPaths.ServiceData;
                        if(!Directory.Exists(dir)) { LastWriteError=nameof(DirectoryNotFoundException); return; }
                        ServiceInstaller.VerifyAuditPath(Path.Combine(dir,FileName));
                    }
                    else { dir=AppPaths.LocalData;Directory.CreateDirectory(dir); }
                }
                var path=Path.Combine(dir,FileName);
                if(File.Exists(path) && new FileInfo(path).Length>=Limit) File.Move(path,path+".previous",true);
                using var f=elevated&&!File.Exists(path)
                    ?new FileInfo(path).Create(FileMode.CreateNew,FileSystemRights.Write,FileShare.Read,4096,FileOptions.None,ServiceInstaller.ProtectedFileSecurity(true))
                    :new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read);
                f.Write(Encoding.UTF8.GetBytes(line));
                if(error!=null || result=="failed") f.Flush(true);
            }
        }
        catch(Exception ex) { LastWriteError=ex.GetType().Name; }
    }
    internal static string? LastWriteError {get;private set;}
    // Both the local and the service log may contain truncated or unrelated rows.
    // Re-serialize only the diagnostic schema, rejecting free-form string fields.
    private static bool ValidEntry(Entry row)
    {
        static bool Code(string? s)=>s is {Length:>0 and <=96} &&
            s.All(c=>c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.');
        return row.OperationId!=Guid.Empty && row.Utc!=default && System.Version.TryParse(row.Version,out _)
            && Code(row.Operation) && Code(row.Step) && Code(row.Result) && (row.Reason==null || Code(row.Reason))
            && (row.Adapter==null || row.Adapter.Length==12 && row.Adapter.All(Uri.IsHexDigit))
            && row.Family is null or "IPv4" or "IPv6"
            && (row.IPv4==null || row.IPv4.Source is "Dhcp" or "Static")
            && (row.IPv6==null || row.IPv6.Source is "Dhcp" or "Static")
            && row.Errors is {Length:<=16} && row.Errors.All(e=>e!=null && Code(e.Type) && Code(e.Category));
    }
    internal static string Export(params string[] directories)
    {
        var records=new List<Entry>();
        foreach(string dir in directories)
        foreach(string suffix in new[]{".previous",""})
        {
            var path=Path.Combine(dir,FileName+suffix);
            if(!File.Exists(path)) continue;
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 || new FileInfo(path).Length>Limit+65536) continue;
            using var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            using var reader=new StreamReader(source);
            while(reader.ReadLine() is { } line)
            {
                if(line.Length>16384) continue;
                try { if(JsonSerializer.Deserialize<Entry>(line,Format) is { } entry && ValidEntry(entry)) records.Add(entry); }
                catch(JsonException) { } // An interrupted final append cannot hide previous complete events.
            }
        }
        return string.Join(Environment.NewLine,records.OrderBy(x=>x.Utc).TakeLast(500).Select(x=>JsonSerializer.Serialize(x,Format)));
    }
}
