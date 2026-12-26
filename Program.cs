namespace NetPilot;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if(args.FirstOrDefault() is not ("--probe" or "--ui-smoke" or "--journal-smoke" or "--settings-smoke" or "--channels-smoke")) DnsAudit.Enable();
        string? Value(string key) { int i=Array.IndexOf(args,key); return i>=0&&i+1<args.Length?args[i+1]:null; }
        if(args.Length>0 && DnsHelperRequest.Operation(args[0]) is string operation)
            return RunDnsHelper(args,operation);
        string? maintenance=args.FirstOrDefault() switch
        {
            "--install-service"=>"install-service",
            "--uninstall-service"=>"uninstall-service",
            "--rollback-service"=>"rollback-service",
            _=>null
        };
        using var maintenanceLog=maintenance is null?null:DnsAudit.Begin(maintenance);
        try
        {
            if(args.Contains(ApplicationReconnectLauncher.Command))
            {
                var request = ApplicationReconnectLauncher.Parse(args);
                if (!ServiceInstaller.IsAdministrator) throw new UnauthorizedAccessException("Для сброса соединений подтвердите запрос администратора Windows из окна RtlineDnsPilot.");
                var owner = NativeApplicationReconnectPlatform.ReadCaller(request.CallerId, request.CallerStartUtcTicks,
                    Path.Combine(AppContext.BaseDirectory, "RtlineDnsPilot.exe"));
                var result = ApplicationConnectionReset.Execute(request.Targets, owner, new NativeApplicationReconnectPlatform());
                ApplicationConfiguration.Initialize();
                MessageBox.Show(ApplicationReconnectLauncher.ResultMessage(result), "Переподключение приложений",
                    MessageBoxButtons.OK, result.Failed > 0 || result.SkippedIpv6 > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                return ApplicationReconnectLauncher.ResultCode(result);
            }
            if(args.Contains("--rollback-service"))
            {
                if(args.Length != 5 || args[0] != "--rollback-service" || args[1] != "--previous-version" || args[3] != "--owner-sid")
                    throw new ArgumentException("Неверные параметры помощника отката службы.");
                using var lease=ServiceInstaller.AcquireHelperLease();
                try { ServiceInstaller.RollbackAsync(args[4], args[2]).GetAwaiter().GetResult(); return 0; }
                catch(ServiceRollbackNotRequiredException) { return 10; }
            }
            if(args.Contains("--service")) return NativeServiceHost.Run();
            if(args.Contains("--install-service"))
            {
                string sid=Value("--owner-sid")??throw new ArgumentException("Не указан SID пользователя.");
                using var lease=ServiceInstaller.AcquireHelperLease(initialize:true);
                ServiceInstaller.InstallAsync(sid,forceRestart:args.Contains("--repair-service")).GetAwaiter().GetResult(); return 0;
            }
            if(args.Contains("--uninstall-service"))
            {
                using var lease=ServiceInstaller.AcquireHelperLease();
                ServiceInstaller.RestoreAsync(true).GetAwaiter().GetResult(); return 0;
            }
            if(args.Contains("--probe")) { RunProbeAsync(Value("--out")??throw new ArgumentException("Для --probe нужен --out path."),Value("--profiles")).GetAwaiter().GetResult(); return 0; }
            ApplicationConfiguration.Initialize();
            if(args.Contains("--ui-smoke") || args.Contains("--journal-smoke") || args.Contains("--settings-smoke") || args.Contains("--channels-smoke"))
            {
                using var smoke=new MainForm(Value("--data-dir")??Path.Combine(Path.GetTempPath(),"NetPilot-ui-smoke"));
                var path=Value("--ui-smoke")??Value("--journal-smoke")??Value("--settings-smoke")??Value("--channels-smoke")??throw new ArgumentException("Не указан путь PNG.");
                if(args.Contains("--journal-smoke")) smoke.RenderJournalSmoke(path);
                else if(args.Contains("--settings-smoke")) smoke.RenderSettingsSmoke(path);
                else if(args.Contains("--channels-smoke")) smoke.RenderChannelsSmoke(path);
                else smoke.RenderSmoke(path);
                return 0;
            }
            bool rollback = args.Contains("--complete-application-rollback");
            if(rollback || args.Contains("--complete-application-update"))
            {
                using var updater=new ApplicationUpdateProgressForm(
                    Value(rollback?"--complete-application-rollback":"--complete-application-update")
                        ??throw new ArgumentException("Не задано задание помощника программы."), rollback);
                Application.Run(updater);
                return updater.ExitCode;
            }
            var launcher=new ApplicationUpdateLauncher();
            string? warning=Value("--update-warning");
            var startupAck=Value("--update-startup-ack");
            string dataDirectory=Value("--data-dir")??AppPaths.LocalData;
            if(startupAck is null && !args.Contains("--skip-update-route"))
            {
                if(launcher.TryLaunchCurrent(args,out var routeWarning)) return 0;
                warning??=routeWarning;
                if(launcher.TryLaunchRollback(args,dataDirectory,out var rollbackWarning)) return 0;
                warning??=rollbackWarning;
            }
            using var mutex=new Mutex(true,@"Local\NetPilot.Ui."+System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value,out bool first);
            if(!first) { MessageBox.Show("RtlineDnsPilot уже открыт. Найдите значок в области уведомлений.","RtlineDnsPilot"); return 0; }
            using var form=new MainForm(dataDirectory);
            if(warning is not null) form.ShowUpdateWarning(warning);
            if(startupAck is not null) form.Shown+=(_,_)=>
            {
                try { launcher.AcknowledgeStartup(startupAck); }
                catch { form.Dispose(); } // The worker observes missing ack/exit and restores the previous launch pointer.
            };
            Application.Run(form); return 0;
        }
        catch(Exception ex)
        {
            if(maintenance is not null)
            {
                DnsAudit.Record("helper.complete","failed",ex,exitCode:1);
                MessageBox.Show(ex.Message+$"\r\nID операции {DnsAudit.CurrentId:D}.","RtlineDnsPilot: операция не завершена",MessageBoxButtons.OK,MessageBoxIcon.Error);
            }
            else if(args.Contains("--probe") || args.Contains("--ui-smoke") || args.Contains("--journal-smoke") || args.Contains("--settings-smoke") || args.Contains("--channels-smoke"))
            {
                var error=Value("--out")??Value("--ui-smoke")??Value("--journal-smoke")??Value("--settings-smoke")??Value("--channels-smoke"); if(error!=null) File.WriteAllText(error+".error.txt",ex.ToString());
            }
            else if(args.Contains("--service")) DnsAudit.Record("service.entry","failed",ex);
            else MessageBox.Show(ex.Message,"RtlineDnsPilot: операция не завершена",MessageBoxButtons.OK,MessageBoxIcon.Error);
            return 1;
        }
    }
    private static int RunDnsHelper(string[] args,string operation)
    {
        DnsHelperRequest request;
        try { request=DnsHelperRequest.Parse(args); }
        catch(ArgumentException ex)
        {
            using var invalid=DnsAudit.Begin(operation);
            DnsAudit.Record("helper.parse","failed",ex,exitCode:1);
            MessageBox.Show(ex.Message,"RtlineDnsPilot",MessageBoxButtons.OK,MessageBoxIcon.Error);
            return 1;
        }
        using var scope=DnsAudit.Begin(operation,request.AdapterId,request.Id);
        try
        {
            bool elevated=ServiceInstaller.IsAdministrator;
            if(!elevated)
            {
                if(request.Id is not null) throw new UnauthorizedAccessException("Windows не предоставила запрошенные права.");
                var launch=request.AdapterId is null?ServiceClient.RecoverAsync():ServiceClient.ResetAutomaticAsync(request.AdapterId);
                launch.GetAwaiter().GetResult();
                return 0;
            }
            using var lease=ServiceInstaller.AcquireHelperLease(initialize:request.AdapterId is not null);
            DnsAudit.Record("helper.start","ok");
            if(request.AdapterId is null) ServiceInstaller.RestoreAsync(false).GetAwaiter().GetResult();
            else
            {
                using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();
                var owner=request.OwnerSid??identity.User?.Value??throw new ArgumentException("Не определён пользователь Windows.");
                ServiceInstaller.ResetAutomaticDnsAsync(request.AdapterId,owner,request.Emergency).GetAwaiter().GetResult();
            }
            DnsAudit.Record("helper.complete","ok",exitCode:0);
            return 0;
        }
        catch(Exception ex)
        {
            int code=HelperDiagnostics.FailureCode(ex);
            DnsAudit.Record("helper.complete","failed",ex,exitCode:code);
            // The GUI presents the typed result once. Direct command-line users have no waiting GUI.
            if(request.Id is null) MessageBox.Show(ex.Message+$"\r\nID операции {DnsAudit.CurrentId:D}.","RtlineDnsPilot: операция не завершена",MessageBoxButtons.OK,MessageBoxIcon.Error);
            return code;
        }
    }
    private static async Task RunProbeAsync(string output,string? profilesFile)
    {
        using var transport=new DnsTransport(); var probe=new ProfileProbe(transport); var config=AppConfig.Defaults();
        if(profilesFile is not null) config.Profiles=UiBackend.ReadProfiles(profilesFile);
        config.Validate();
        using var parallel=new SemaphoreSlim(4);
        var results=await Task.WhenAll(config.Profiles.Where(p=>p.Enabled).Select(async p=>
        {
            await parallel.WaitAsync();
            try { return await probe.CheckAsync(p,config.ProbeUrl,TimeSpan.FromSeconds(config.TimeoutSeconds),CancellationToken.None); }
            finally { parallel.Release(); }
        }));
        AtomicStore.Write(output,new { At=DateTimeOffset.UtcNow, SystemDnsChanged=false, ProbeUrl=config.ProbeUrl,
            Scope="Прямая проверка DNS и публичного HTTPS; текущая маршрутизация/VPN сохраняется; сеанс Codex не проверяется.",Profiles=config.Profiles,Results=results });
    }
}
