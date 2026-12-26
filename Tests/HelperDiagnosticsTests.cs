using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace NetPilot.Tests;

public static class HelperDiagnosticsTests
{
    public static void Run(Action<string,bool,string> report)
    {
        void Check(string name, Func<bool> test)
        {
            try { bool ok=test(); report(name,ok,ok?"":"Unexpected recovery helper result."); }
            catch(Exception e) { report(name,false,e.Message); }
        }
        bool Reject(params string[] args)
        {
            try { DnsHelperRequest.Parse(args); return false; }
            catch(ArgumentException) { return true; }
        }
        var id=Guid.NewGuid();
        var adapter=Guid.NewGuid().ToString("D");
        const string sid="S-1-5-21-1-2-3-1000";
        Check("only the chosen DNS action and its correlation ID cross the UAC boundary",()=>
        {
            foreach(var command in new[]{"--restore-dns","--automatic-dns","--emergency-automatic-dns"})
            {
                var args=DnsHelperRequest.Arguments(command,adapter,sid,id);
                var request=DnsHelperRequest.Parse(args);
                if(request.Command!=command || request.Id!=id || request.Emergency!=(command=="--emergency-automatic-dns")) return false;
                if(command=="--restore-dns" ? request.AdapterId!=null || request.OwnerSid!=null
                    : request.AdapterId!=adapter || request.OwnerSid!=sid) return false;
            }
            return true;
        });
        Check("ordinary legacy recovery cannot become an emergency request",()=>
            DnsHelperRequest.Parse(["--restore-dns"]).Id is null &&
            DnsHelperRequest.Parse(["--automatic-dns","--adapter-id",adapter,"--owner-sid",sid]) is { Emergency:false, Id:null } &&
            Reject("--automatic-dns","--adapter-id",adapter,"--emergency-automatic-dns") &&
            Reject("--emergency-automatic-dns","--adapter-id",adapter) &&
            Reject("--emergency-automatic-dns","--adapter-id",adapter,"--owner-sid",sid,"--operation-id","secret") &&
            Reject("--restore-dns","--operation-id",Guid.Empty.ToString("D")) &&
            Reject("--restore-dns","--operation-id",id.ToString("D"),"--operation-id",id.ToString("D")) &&
            Reject("--restore-dns","--probe","--out","arbitrary") &&
            Reject("--automatic-dns","--adapter-id","profile name"));
        Check("cancelled UAC differs from a rejected privilege or a failed launched process",()=>
            HelperDiagnostics.LaunchError(new Win32Exception(1223,"secret"),id).Contains("отмен") &&
            HelperDiagnostics.LaunchError(new Win32Exception(5,"secret"),id).Contains("5") &&
            !HelperDiagnostics.LaunchError(new Win32Exception(5,"secret"),id).Contains("secret") &&
            HelperDiagnostics.ExitError(12345,id).Message.Contains("12345") &&
            HelperDiagnostics.ExitError(12345,id).Message.Contains(id.ToString("D")));
        Check("only the unowned loopback result offers the separate emergency confirmation",()=>
            HelperDiagnostics.ExitError(HelperDiagnostics.FailureCode(new UnownedLoopbackException("secret")),id) is UnownedLoopbackException &&
            HelperDiagnostics.ExitError(HelperDiagnostics.FailureCode(new InvalidOperationException("loopback")),id) is not UnownedLoopbackException);
        Check("a safety refusal differs from applying DHCP without receiving a lease",()=>
            HelperDiagnostics.FailureCode(new EmergencyDnsBlockedException("secret"))==51 &&
            HelperDiagnostics.FailureCode(new NoDnsLeaseException("secret"))==52 &&
            HelperDiagnostics.ExitError(52,id).Message.Contains("режим применён") &&
            !HelperDiagnostics.ExitError(51,id).Message.Contains("режим применён"));
        Check("a simulated elevated failure returns one ID and omits the SID, adapter GUID and private exception details",()=>
        {
            string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"pilot-uac-"+Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                using var output=DnsAudit.InDirectory(dir);
                Guid? operation=null;
                string? owner=null;
                try
                {
                    ServiceClient.RunDnsHelperAsync("--automatic-dns",adapter,info=>
                    {
                        if(info.Verb!="runas" || !info.UseShellExecute) throw new Exception("Invalid launch configuration.");
                        var request=DnsHelperRequest.Parse(info.ArgumentList.ToArray());
                        operation=request.Id; owner=request.OwnerSid;
                        using var child=DnsAudit.Begin("automatic",request.AdapterId,request.Id);
                        var failure=new UnownedLoopbackException("secret");
                        int code=HelperDiagnostics.FailureCode(failure);
                        DnsAudit.Record("helper.complete","failed",failure,exitCode:code);
                        return Task.FromResult(code);
                    }).GetAwaiter().GetResult();
                    return false;
                }
                catch(UnownedLoopbackException ex)
                {
                    if(operation is not Guid key || key==Guid.Empty || owner is null || !ex.Message.Contains(key.ToString("D"))) return false;
                    var entries=File.ReadAllLines(Path.Combine(dir,"dns-audit.jsonl"));
                    return entries.Length==3 && entries.All(line=>!line.Contains(adapter) && !line.Contains(owner) && !line.Contains("secret")
                        && JsonSerializer.Deserialize<DnsAudit.Entry>(line)?.OperationId==key);
                }
            }
            finally { Directory.Delete(dir,true); }
        });
        Check("a lost result after process launch never replays the DNS mutation",()=>
        {
            int calls=0;
            try
            {
                ServiceClient.RunDnsHelperAsync("--restore-dns",null,_=>{calls++;return Task.FromException<int>(new IOException("secret"));})
                    .GetAwaiter().GetResult();
                return false;
            }
            catch(IOException ex) { return calls==1 && ex.Message.Contains("получить результат") && !ex.Message.Contains("secret"); }
        });
        Check("helper preserves the failure category without displaying exception payloads",()=>
        {
            Exception[] errors=[new UnauthorizedAccessException("secret"),new Win32Exception(1726,"secret"),
                new InvalidDataException("secret"),new TimeoutException("secret"),new AggregateException(new IOException("secret"))];
            var codes=errors.Select(HelperDiagnostics.FailureCode).ToArray();
            return codes.Distinct().Count()==errors.Length && codes.All(code=>code!=0 &&
                !HelperDiagnostics.ExitError(code,id).Message.Contains("secret")) &&
                HelperDiagnostics.FailureCode(new Win32Exception(5))==codes[0];
        });
        Check("only expected service exit codes can count as success",()=>
            HelperDiagnostics.AcceptScExit("stop",1062,true) && HelperDiagnostics.AcceptScExit("start",1056,false) &&
            !HelperDiagnostics.AcceptScExit("stop",1062,false) && !HelperDiagnostics.AcceptScExit("config",5,false) &&
            !HelperDiagnostics.AcceptScExit("stop",1726,true) && !HelperDiagnostics.AcceptScExit("config",1060,true));
        Check("a second helper cannot race recovery and a closed handle permits recovery again",()=>
        {
            string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"pilot-lease-"+Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                using var user=WindowsIdentity.GetCurrent();
                var acl=new FileSecurity();
                acl.SetAccessRuleProtection(true,false);
                acl.AddAccessRule(new FileSystemAccessRule(user.User!,FileSystemRights.FullControl,AccessControlType.Allow));
                using(var first=ServiceInstaller.OpenHelperLease(dir,acl))
                {
                    // The running service verifies protected file metadata during its stop path.
                    _=new FileInfo(Path.Combine(dir,"helper.lock")).GetAccessControl(AccessControlSections.Owner|AccessControlSections.Access);
                    try { using var other=ServiceInstaller.OpenHelperLease(dir,acl); return false; }
                    catch(HelperBusyException) { }
                }
                using var again=ServiceInstaller.OpenHelperLease(dir,acl);
                return again.CanWrite;
            }
            finally { Directory.Delete(dir,true); }
        });
    }
}
