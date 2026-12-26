using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NetPilot;

public sealed class MonitorEngine : IAsyncDisposable
{
    private const int FailuresBeforeSlowing = 3;
    private static readonly TimeSpan MinimumFailureDuration = TimeSpan.FromMinutes(2);
    private const int MinimumSlowIntervalSeconds = 10 * 60;
    private const int SlowIntervalMultiplier = 5;
    private readonly object _state = new();
    private readonly SemaphoreSlim _operations = new(1,1);
    private readonly string _directory;
    private readonly bool _serviceMode;
    private readonly DnsTransport _transport = new();
    private readonly ProfileProbe _probe;
    private readonly Func<ChannelProfile,string,TimeSpan,CancellationToken,Task<ProbeResult>> _check;
    private readonly string _chartPath;
    private ChartHistoryArchive _chart = new();
    private bool _chartWriteBlocked;
    private string? _chartWarning;
    private string? _chartWriteWarning;
    private readonly DnsSessionManager? _dns;
    private readonly RelayDiagnosticsStore _relayDiagnostics = new();
    private readonly Func<IMonitorDnsRelay> _relayFactory;
    private readonly Action _flushDnsCache;
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> _resolveSystemDns = Dns.GetHostAddressesAsync;
    private IMonitorDnsRelay? _relay;
    private bool _relayRecoveryPending;
    private readonly Func<bool?> _vpnActive=AdGuardDnsProxy.IsActive;
    private readonly Func<DateTimeOffset> _now=()=>DateTimeOffset.UtcNow;
    private bool _vpnStandby;
    private string? _firstAfterVpn;
    private AdapterDnsSnapshot? _resumeOriginal;
    private DateTimeOffset _retryAfter;
    private int _retrySeconds;
    private CancellationTokenSource? _cancel;
    private CancellationTokenSource? _roundCancel;
    private Task? _loop;
    private AppConfig _config;
    private List<ProfileStats> _stats = [];
    private List<LogEntry> _events = [];
    private string? _active;
    private string? _windowsDnsFailedProfile;
    private string? _error;
    private DateTimeOffset _switched = DateTimeOffset.MinValue;
    private bool _allUnavailable;
    private bool _monitoring;
    private bool _paused;
    private string _selectionReason="Ожидание первой проверки выбранных сервисов.";
    private int _allDownRounds;
    private int _probeRequested;

    public MonitorEngine(AppConfig config,string dataDirectory,bool serviceMode=false)
    {
        config.Validate(); _config=JsonData.Clone(config); _directory=dataDirectory; _serviceMode=serviceMode;
        _paused=config.MonitoringPaused;
        Directory.CreateDirectory(_directory);
        if (!serviceMode) _config.ManagementRequested=false;
        if (!_config.ManagementRequested) _config.ManagementDnsKey=null;
        _probe=new ProfileProbe(_transport);
        _check=_probe.CheckAsync;
        _relayFactory=()=>new DnsRelay(_transport,CurrentProfile,_relayDiagnostics);
        _flushDnsCache=DnsCache.Flush;
        _chartPath=Path.Combine(_directory,"chart-history.json");
        if(serviceMode) _dns=new DnsSessionManager(_directory);
        _stats=AtomicStore.Read<List<ProfileStats>>(Path.Combine(_directory,"statistics.json")) ?? [];
        _events=AtomicStore.Read<List<LogEntry>>(Path.Combine(_directory,"events.json")) ?? [];
        string? legacyKey=null;
        foreach(var s in _stats)
        {
            s.ConsecutiveFailures=0; s.ConsecutiveSuccesses=0;
            // Old releases stored one endpoint per configuration and removed its
            // samples when that endpoint changed. Preserve that known context.
            foreach(var sample in s.Samples.Where(s=>s.MonitoringKey.Length==0))
            {
                if(legacyKey is null)
                {
                    var legacy=JsonData.Clone(_config); legacy.MonitorChatGpt=true;legacy.MonitorGemini=false;legacy.MonitorTailscale=false;
                    legacy.AdditionalTargets=[];legacyKey=MonitoringTargets.Key(legacy);
                }
                sample.MonitoringKey=legacyKey;
            }
        }
        LoadChartHistory();
    }

    internal MonitorEngine(AppConfig config,string dataDirectory,bool serviceMode,
        Func<ChannelProfile,string,TimeSpan,CancellationToken,Task<ProbeResult>> check) : this(config,dataDirectory,serviceMode)
    { _check=check??throw new ArgumentNullException(nameof(check)); }

    internal MonitorEngine(AppConfig config,string dataDirectory,bool serviceMode,
        Func<ChannelProfile,string,TimeSpan,CancellationToken,Task<ProbeResult>> check,
        DnsSessionManager dns,Func<IMonitorDnsRelay> relayFactory,Action flushDnsCache,
        Func<string,CancellationToken,Task<IPAddress[]>> resolveSystemDns,
        Func<bool?>? vpnActive=null,Func<DateTimeOffset>? now=null)
        : this(config,dataDirectory,serviceMode,check)
    {
        if(!serviceMode) throw new ArgumentException("Подмена DNS-платформы предназначена только для режима службы.",nameof(serviceMode));
        _dns=dns??throw new ArgumentNullException(nameof(dns));
        _relayFactory=relayFactory??throw new ArgumentNullException(nameof(relayFactory));
        _flushDnsCache=flushDnsCache??throw new ArgumentNullException(nameof(flushDnsCache));
        _resolveSystemDns=resolveSystemDns??throw new ArgumentNullException(nameof(resolveSystemDns));
        _vpnActive=vpnActive??(()=>false);
        if(now!=null) _now=now;
    }

    private void LoadChartHistory()
    {
        if(File.Exists(_chartPath))
        {
            try
            {
                _chart=AtomicStore.Read<ChartHistoryArchive>(_chartPath)??throw new InvalidDataException("Пустой архив графиков.");
                _chart.NormalizeLoaded(DateTimeOffset.UtcNow);
            }
            catch(Exception ex)
            {
                _chart=new ChartHistoryArchive();_chartWriteBlocked=true;
                _chartWarning="Архив графиков не прочитан и оставлен без изменений. Новые измерения доступны только в этом сеансе. "+ex.Message;
            }
            return;
        }
        try { _chart.Seed(_config,_stats,DateTimeOffset.UtcNow); }
        catch(Exception ex) { _chartWarning="Не удалось перенести прежние измерения в графики. "+ex.Message; }
        SaveChartHistoryLocked();
    }

    private void SaveChartHistoryLocked()
    {
        if(_chartWriteBlocked) return;
        try { AtomicStore.Write(_chartPath,_chart);_chartWriteWarning=null; }
        catch(Exception ex) { _chartWriteWarning="Архив графиков не сохранён; новые измерения пока доступны в памяти. "+ex.Message; }
    }

    public HistoryReport GetHistory(HistoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);query.Validate();
        lock(_state)
        {
            var result=_chart.Query(_config,query,DateTimeOffset.UtcNow);
            var warning=string.Join("\r\n",new[] {result.Warning,_chartWarning,_chartWriteWarning}.Where(s=>!string.IsNullOrWhiteSpace(s)));
            result.Warning=warning.Length==0?null:warning;
            return result;
        }
    }

    public DnsShareOffer GetShareCandidates()
    {
        lock(_state) return DnsSharing.Select(_config,_stats,DateTimeOffset.UtcNow);
    }

    public ChannelDiagnosticsSnapshot GetProbeDiagnostics(string profileId)
    {
        lock(_state) return ChannelDiagnostics.Create(_config,_stats,profileId,DateTimeOffset.UtcNow,
            _serviceMode?"Служба RtlineDnsPilot":"Локальное наблюдение");
    }

    public RelayDiagnosticsSnapshot GetRelayDiagnostics()
    {
        lock(_state)
        {
            var snapshot=_relayDiagnostics.Snapshot();
            snapshot.ServiceVersion=AppVersion.Current; snapshot.ServiceMode=_serviceMode;
            snapshot.RelayRunning=_relay?.IsRunning==true; snapshot.SystemDnsManaged=_dns?.Managed==true;
            snapshot.RecoveryPending=_relayRecoveryPending || _dns is {HasJournal:true,Managed:false};
            snapshot.ActiveProfileId=_active;
            return snapshot;
        }
    }

    public async Task StartAsync()
    {
        if (_monitoring) return;
        lock(_state) foreach(var s in _stats) { s.ConsecutiveFailures=0; s.ConsecutiveSuccesses=0; }
        if (_dns?.HasJournal == true)
        {
            try { await _dns.RestoreAsync(); AddEvent("recovery","Восстановлены DNS после незавершённого сеанса."); }
            catch(Exception ex) { _error=ex.Message; AddEvent("error","Восстановление требует внимания: "+ex.Message); throw; }
        }
        _cancel=new CancellationTokenSource();
        lock(_state) _monitoring=true;
        var token=_cancel.Token;
        _loop=_serviceMode?Task.WhenAll(RunLoopAsync(token),WatchVpnAsync(token)):RunLoopAsync(token);
    }

    // AdGuard can use NetFilter without adding an adapter. Wake the existing
    // loop even in a long HTTPS round. All DNS work still holds _operations.
    private async Task WatchVpnAsync(CancellationToken token)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while(await timer.WaitForNextTickAsync(token))
            {
                bool waiting;
                lock(_state)
                {
                    if(!_config.ManagementRequested || _paused || _relayRecoveryPending) continue;
                    waiting=_vpnStandby;
                }
                if(_vpnActive() is not bool active || active==waiting) continue;
                Interlocked.Exchange(ref _probeRequested,1);
                CancelRound();
            }
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
    }

    private async Task<bool> WaitForVpnAsync()
    {
        if(!_serviceMode || !_config.ManagementRequested || _relayRecoveryPending) return false;
        lock(_state) if(_paused) return _vpnStandby;
        if(_vpnActive() is not bool active || active==_vpnStandby) return _vpnStandby;
        if(active)
        {
            if(_dns!.Managed)
            {
                if(await CheckRelaySafetyCoreAsync()) return true;
                await ReleaseManagedDnsAsync("Обнаружен локальный DNS AdGuard VPN",null,ReleaseReason.Vpn);
            }
            else if(!_dns.HasJournal)
            {
                _resumeOriginal??=await _dns.ReadValidatedAsync(_config.AdapterId);
                lock(_state) _vpnStandby=true;
                AddEvent("vpn","Обнаружен локальный DNS AdGuard VPN. Pilot ожидает отключения VPN.");
            }
            return true;
        }

        lock(_state)
        {
            _vpnStandby=false;
            _retryAfter=default;
            _allDownRounds=0;
            _allUnavailable=false;
            _firstAfterVpn=_active;
            _active=null;
            foreach(var stats in _stats) { stats.ConsecutiveFailures=0; stats.ConsecutiveSuccesses=0; }
            _selectionReason="После отключения VPN проверяем каналы заново.";
            AddEventLocked("vpn","DNS AdGuard VPN отключён. Проверяем каналы перед возвратом управления.");
        }
        return false;
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            bool paused;
            try
            {
                // Safety remains active even when ordinary probes and automatic selection are paused.
                await CheckRelaySafetyAsync(token);
                bool requested=Interlocked.Exchange(ref _probeRequested,0)!=0;
                lock(_state) paused=_paused;
                if(paused && !requested)
                {
                    await Task.Delay(250,token);
                    continue;
                }
                await ProbeNowCoreAsync(requested);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested) { break; }
            catch(OperationCanceledException) { } // An explicit pause/configure/disable interrupted this round.
            catch(Exception ex) { lock(_state) _error=ex.Message; AddEvent("error",ex.Message); DnsAudit.Record("monitor","failed",ex,_config.AdapterId); }
            int seconds; lock(_state) seconds=_config.IntervalSeconds;
            try
            {
                for(int i=0;i<seconds*2;i++)
                {
                    await CheckRelaySafetyAsync(token);
                    bool expired;lock(_state) expired=!_vpnStandby && _config.ManualProfileId is not null && _config.ManualUntil<=DateTimeOffset.UtcNow;
                    lock(_state) paused=_paused;
                    if(expired || Volatile.Read(ref _probeRequested)!=0 || paused) break;
                    await Task.Delay(500,token);
                }
            }
            catch(OperationCanceledException) { break; }
        }
    }

    public Task ProbeNowAsync()=>ProbeNowCoreAsync(requested:true);
    internal async Task ProbeNowCoreAsync(bool requested)
    {
        var token=_cancel?.Token ?? CancellationToken.None;
        await _operations.WaitAsync(token);
        try
        {
            await CheckRelaySafetyCoreAsync();
            using var round=CancellationTokenSource.CreateLinkedTokenSource(token);
            lock(_state)
            {
                _roundCancel=round;
                if((_paused&&!requested) || (!_relayRecoveryPending && _dns?.Managed==true && _relay is not {IsRunning:true})) round.Cancel();
            }
            try { await ProbeRoundAsync(round.Token, checkAll:requested); }
            finally {lock(_state) _roundCancel=null;}
        }
        finally {_operations.Release();}
    }

    private void OnRelayListenerFailed() => CancelRound();

    private async Task CheckRelaySafetyAsync(CancellationToken token)
    {
        if(!_serviceMode) return;
        await _operations.WaitAsync(token);
        try { await CheckRelaySafetyCoreAsync(); }
        finally { _operations.Release(); }
    }

    // Caller holds _operations. A failed attempt is latched until an explicit Restore/Disable,
    // including when DnsSessionManager has already moved from Managed to its retained journal.
    private async Task<bool> CheckRelaySafetyCoreAsync()
    {
        if(_dns?.Managed!=true || _relay is {IsRunning:true} || _relayRecoveryPending) return false;
        await ReleaseManagedDnsAsync("Локальный DNS-посредник остановился",_relay?.LastFailure,ReleaseReason.ListenerFailure);
        return true;
    }

    // Caller holds _operations through restoration and the decision about resuming.
    private enum ReleaseReason { ListenerFailure, ResolverFailure, Vpn }

    private async Task ReleaseManagedDnsAsync(string reason, string? detail, ReleaseReason release)
    {
        using var op=DnsAudit.Join("handoff",_config.AdapterId);
        DnsAudit.Record("handoff","start",reason:release.ToString());
        bool vpn=release==ReleaseReason.Vpn;
        var original=release!=ReleaseReason.ListenerFailure && _relay is {IsRunning:true} ? _dns?.ManagedOriginal : null;
        lock(_state) { _relayRecoveryPending=true; _config.ManagementRequested=false; }
        // Retire automatic activation before restoring ownership. A configuration-write failure
        // must not prevent the DNS safety attempt; retain an explicit warning for a manual retry.
        string? saveWarning=null;
        try { SaveConfig(); }
        catch(Exception ex)
        {
            saveWarning=" Выключение управления не сохранено. Перед перезапуском повторите «Отключить управление / восстановить DNS». "+ex.Message;
        }
        var cause=detail is null?"":" Причина: "+detail;
        try
        {
            await RestoreRelayAsync();
            lock(_state)
            {
                _error=reason+", исходный DNS восстановлен."+cause;
                // Only a completed restoration of a healthy listener can resume.
                // A failed journal or a dead listener always requires explicit recovery.
                if(original!=null && saveWarning==null)
                {
                    _resumeOriginal=original;
                    _config.ManagementRequested=true;
                    _vpnStandby=vpn;
                    if(vpn) _error=null;
                    else
                    {
                        DeferRetry();
                        _error+=" Автоповтор не раньше чем через "+_retrySeconds+" с.";
                    }
                }
            }
        }
        catch(Exception ex)
        {
            lock(_state) _error=reason+", восстановление DNS не завершено. Нажмите «Отключить управление / восстановить DNS» для повторной попытки. "
                +ex.Message+cause;
        }
        if(saveWarning is not null) { lock(_state) _error+=saveWarning; }
        if(_config.ManagementRequested)
        {
            try { SaveConfig(); }
            catch(Exception ex)
            {
                lock(_state) _error="Исходный DNS восстановлен. Не удалось сохранить автоматический возврат после перезапуска. "+ex.Message;
            }
        }
        if(_vpnStandby) AddEvent("vpn","Обнаружен локальный DNS AdGuard VPN. Исходный DNS восстановлен. Pilot ждёт отключения VPN.");
        else AddEvent("error",_error!);
        try { SaveMeasurements(); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        { lock(_state) _error+=" Не удалось сохранить журнал событий: "+ex.Message; }
    }

    private void DeferRetry()
    {
        _retrySeconds=_retrySeconds==0?30:Math.Min(_retrySeconds*2,300);
        _retryAfter=_now().AddSeconds(_retrySeconds);
    }

    private void CancelRound()
    {
        CancellationTokenSource? round;lock(_state) round=_roundCancel;
        try {round?.Cancel();}catch(ObjectDisposedException) { }
    }
    public async Task SetMonitoringAsync(bool enabled)
    {
        lock(_state) {_paused=!enabled;_config.MonitoringPaused=!enabled;}
        if(enabled)
        {
            Interlocked.Exchange(ref _probeRequested,1);
            await StartAsync();
        }
        else {Interlocked.Exchange(ref _probeRequested,0);CancelRound();}
        SaveConfig();
        AddEvent("monitor",enabled?"Проверки продолжены.":"Проверки приостановлены. Текущий DNS и работа посредника сохранены.");
    }
    public async Task RequestProbeAsync()
    {
        Interlocked.Exchange(ref _probeRequested,1);
        if(!_monitoring) await StartAsync();
    }

    private async Task ProbeRoundAsync(CancellationToken token, bool checkAll = true, bool enabling = false)
    {
        if(await WaitForVpnAsync()) return;
        AppConfig config;bool expired;
        ChannelProfile[] enabled, deferred;
        lock(_state)
        {
            var now=DateTimeOffset.UtcNow;
            expired=ExpireManualLocked(now);
            config=JsonData.Clone(_config);
            enabled=config.Profiles.Where(profile=>profile.Enabled).ToArray();
            // Try the previous route first after a VPN. A full pass over 32
            // channels can take minutes. If this fails, test all reserves now.
            bool fastResume=_firstAfterVpn!=null && enabled.Any(p=>p.Id==_firstAfterVpn);
            deferred=fastResume?enabled.Where(p=>p.Id!=_firstAfterVpn).ToArray()
                :checkAll?[]:DeferredProfilesLocked(config,enabled,now);
        }
        if(expired) SaveConfig();
        var due=deferred.Length==0?enabled:enabled.Except(deferred).ToArray();
        var results=await MonitoringTargets.CheckAsync(config,due,_check,token);
        // When the last working channel fails, measure the reserves before
        // deciding on a switch or declaring an outage.
        if(deferred.Length>0 && !results.Any(result=>result.Success))
            results.AddRange(await MonitoringTargets.CheckAsync(config,deferred,_check,token));
        token.ThrowIfCancellationRequested();
        // Initial enable has no saved management intent yet. If VPN appeared
        // during the probe, discard this round before recording it or writing DNS.
        if(enabling && await DeferEnableForVpnAsync()) return;
        if(await WaitForVpnAsync()) return;
        token.ThrowIfCancellationRequested();
        bool hasSuccess=results.Any(result=>result.Success);
        // A full round is direct evidence of an outage even if the earliest
        // failure aged past the selection window during the reserve probes.
        bool allUnavailable=!hasSuccess && results.Count==enabled.Length;
        lock(_state)
        {
            // Record the completed measurements before the selection window trims
            // older samples. Charts never feed the automatic selection decision.
            try { _chart.Record(config,results,DateTimeOffset.UtcNow); }
            catch(Exception ex) { _chartWarning="Не удалось добавить измерение в графики. "+ex.Message; }
            if(ExpireManualLocked(DateTimeOffset.UtcNow))
            {config.ManualProfileId=null;config.ManualUntil=null;SaveConfig();}
            foreach(var r in results)
            {
                var s=_stats.FirstOrDefault(x=>x.ProfileId==r.ProfileId);
                if(s==null) { s=new ProfileStats {ProfileId=r.ProfileId}; _stats.Add(s); }
                s.Add(r);
            }
            _stats.RemoveAll(s=>!config.Profiles.Any(p=>p.Id==s.ProfileId));
            var now=DateTimeOffset.UtcNow;
            var eligible=_firstAfterVpn==null?_stats:_stats.Where(stat=>results.Any(r=>r.ProfileId==stat.ProfileId)).ToList();
            _firstAfterVpn=null;
            var decision=Selection.Choose(config,eligible,_active,_switched,now,_windowsDnsFailedProfile);
            // One-off diagnostics on pause may measure a reserve but must not
            // redirect a live relay. A failed listener still gets its safety check.
            if(!_paused || _dns?.Managed!=true) ApplySelectionLocked(decision,now);
            if(allUnavailable && !_allUnavailable) AddEventLocked("outage","Все включённые каналы не прошли проверки выбранных сервисов.");
            if(hasSuccess && _allUnavailable) AddEventLocked("recovered","Доступность HTTPS восстановлена.");
            _allUnavailable=allUnavailable;
            _allDownRounds=!_paused && allUnavailable?_allDownRounds+1:0;
        }
        bool relayRecovered=await CheckRelaySafetyCoreAsync();
        if(_serviceMode && _config.ManagementRequested && !_relayRecoveryPending && !relayRecovered)
        {
            if(!_paused && _allDownRounds>=3 && _dns!.Managed && !MonitoringTargets.ManualIsActive(_config,DateTimeOffset.UtcNow))
            {
                // Keep the original configuration for the same guarded resume
                // used by VPN handoff. A new DHCP lease is allowed, a manual edit is not.
                var original=_dns.ManagedOriginal;
                using var op=DnsAudit.Join("fallback",_config.AdapterId);
                DnsAudit.Record("handoff","start",reason:"all-down");
                await RestoreRelayAsync();
                _resumeOriginal=original;
                AddEvent("fallback","Все каналы недоступны три раунда. Возвращён исходный DNS; продолжаем наблюдение.");
            }
            else if(!_allUnavailable && !_dns!.Managed && !_dns.HasJournal && CurrentHealthy()
                && !_paused && _now()>=_retryAfter && results.Any(r=>r.ProfileId==_active && r.Success))
            {
                try
                {
                    await ActivateRelayAsync(token,_resumeOriginal);
                    lock(_state) { _error=null; _resumeOriginal=null; _retryAfter=default; }
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested) { throw; }
                catch(Exception ex)
                {
                    lock(_state) { _error=ex.Message; DeferRetry(); }
                    AddEvent("error","Не удалось применить DNS: "+ex.Message);
                }
            }
            if(_dns!.Managed && CurrentHealthy()) await VerifySystemDnsAsync(config,token);
        }
        SaveMeasurements();
    }

    private void ApplySelectionLocked(SelectionDecision decision, DateTimeOffset now)
    {
        _selectionReason=decision.Reason;
        if(decision.ProfileId==_active) return;
        _active=decision.ProfileId;
        _switched=now;
        AddEventLocked("switch",decision.Reason+": "+(_config.Profiles.FirstOrDefault(p=>p.Id==_active)?.Name??"нет канала"));
        if(_dns?.Managed==true) _flushDnsCache();
    }

    private async Task VerifySystemDnsAsync(AppConfig config, CancellationToken token)
    {
        lock(_state)
            if(_paused || MonitoringTargets.ManualIsActive(config,DateTimeOffset.UtcNow)) return;

        // Direct profile probes use the upstream themselves. Check the configured
        // monitoring hosts through the Windows resolver used by normal clients.
        var hosts=MonitoringTargets.Selected(config).Select(target=>new Uri(target.Url).IdnHost)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var timeout=TimeSpan.FromSeconds(config.TimeoutSeconds);
        if(await SystemDnsErrorAsync(hosts,timeout,token) is null) { _retrySeconds=0; return; }

        token.ThrowIfCancellationRequested();
        _flushDnsCache();
        var error=await SystemDnsErrorAsync(hosts,timeout,token);
        if(error is null)
        {
            _retrySeconds=0;
            AddEvent("recovered","DNS Windows снова разрешает проверяемые имена при повторной проверке.");
            return;
        }

        bool switched;
        lock(_state)
        {
            token.ThrowIfCancellationRequested();
            if(_paused) return;
            var now=DateTimeOffset.UtcNow;
            var reserve=Selection.Choose(config,_stats,_active,_switched,now,null,systemDnsFailed:true);
            switched=reserve.ProfileId is not null && reserve.ProfileId!=_active;
            if(switched)
            {
                _windowsDnsFailedProfile=_active;
                ApplySelectionLocked(reserve with {Reason="Сбой DNS Windows. Пробуем подтверждённый резерв"},now);
            }
        }
        if(switched)
        {
            error=await SystemDnsErrorAsync(hosts,timeout,token);
            if(error is null)
            {
                _retrySeconds=0;
                AddEvent("recovered","DNS Windows снова разрешает проверяемые имена через резервный канал.");
                return;
            }
        }
        token.ThrowIfCancellationRequested();
        await ReleaseManagedDnsAsync("Windows не смогла разрешить проверяемое имя после повторной проверки",error,ReleaseReason.ResolverFailure);
    }

    private async Task<string?> SystemDnsErrorAsync(string[] hosts, TimeSpan timeout, CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        foreach(var host in hosts)
        {
            try
            {
                var addresses=await _resolveSystemDns(host,deadline.Token).WaitAsync(deadline.Token);
                token.ThrowIfCancellationRequested();
                if(addresses.Length==0) return "DNS Windows не вернул IP-адреса.";
            }
            catch(SocketException ex) when(ex.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain
                or SocketError.NoRecovery or SocketError.NoData or SocketError.TimedOut)
            {
                token.ThrowIfCancellationRequested();
                return "Код ошибки DNS Windows "+ex.NativeErrorCode+".";
            }
            catch(OperationCanceledException) when(!token.IsCancellationRequested && deadline.IsCancellationRequested)
            { return "Истекло время ожидания DNS Windows."; }
        }
        return null;
    }

    private ChannelProfile[] DeferredProfilesLocked(AppConfig config, ChannelProfile[] enabled, DateTimeOffset now)
    {
        var key=MonitoringTargets.Key(config);
        var statistics=_stats.Where(stats=>stats.Last?.MonitoringKey==key).ToArray();
        var freshness=TimeSpan.FromSeconds(MonitoringTargets.FreshnessSeconds(config));
        bool hasWorkingChannel=enabled.Any(profile=>statistics.Any(stats=>stats.ProfileId==profile.Id
            && stats.Last is { Success:true } last && last.At<=now && now-last.At<=freshness));
        if(!hasWorkingChannel) return [];

        var slowInterval=TimeSpan.FromSeconds(Math.Max(MinimumSlowIntervalSeconds,config.IntervalSeconds*SlowIntervalMultiplier));
        var deferred=new List<ChannelProfile>();
        foreach(var profile in enabled)
        {
            if(profile.Id==_active || profile.Id==config.ManualProfileId) continue;
            var stats=statistics.FirstOrDefault(stats=>stats.ProfileId==profile.Id);
            if(stats is not { ConsecutiveFailures:>=FailuresBeforeSlowing, Last:{ Success:false } last }
                || last.At>now || now-last.At>=slowInterval) continue;
            int firstFailure=Math.Max(0,stats.Samples.Count-stats.ConsecutiveFailures);
            if(last.At-stats.Samples[firstFailure].At>=MinimumFailureDuration) deferred.Add(profile);
        }
        return deferred.ToArray();
    }

    private bool CurrentHealthy()
    {
        lock(_state)
        {
            var s=MonitoringTargets.View(_stats.FirstOrDefault(x=>x.ProfileId==_active),_config);
            return s?.Last?.Success==true && DateTimeOffset.UtcNow-s.Last.At<=TimeSpan.FromSeconds(MonitoringTargets.FreshnessSeconds(_config));
        }
    }

    private ChannelProfile? CurrentProfile()
    { lock(_state) return _config.Profiles.FirstOrDefault(p=>p.Enabled&&p.Id==_active); }

    private async Task ActivateRelayAsync(CancellationToken token, AdapterDnsSnapshot? previous=null)
    {
        using var op=DnsAudit.Join("activate",_config.AdapterId);
        if(_dns==null || !CurrentHealthy()) throw new InvalidOperationException("Сначала нужен канал с успешной проверкой HTTPS.");
        if(_relayRecoveryPending) throw new InvalidOperationException("Сначала завершите восстановление DNS после остановки посредника.");
        if(!Guid.TryParse(_config.AdapterId,out _)) throw new InvalidOperationException("Выберите физический сетевой адаптер.");
        _relay=_relayFactory();
        _relay.ListenerFailed+=OnRelayListenerFailed;
        try
        {
            token.ThrowIfCancellationRequested();
            // Probes may be cancelled while Windows still points at us. Only explicit disposal
            // after successful DNS restoration is allowed to end the relay's lifetime.
            await _relay.StartAsync(53,System.Net.Sockets.Socket.OSSupportsIPv6,CancellationToken.None);
            token.ThrowIfCancellationRequested();
            await _dns.ResumeAsync(_config.AdapterId,previous,_config.ManagementDnsKey);
            lock(_state) _config.ManagementDnsKey=DnsState.ConfigurationKey(_dns.ManagedOriginal!);
            _flushDnsCache();
            AddEvent("managed","DNS выбранного адаптера направлен в локальный посредник.");
        }
        catch(Exception ex)
        {
            DnsAudit.Record("relay.activate","failed",ex);
            if(_dns.HasJournal) await _dns.RestoreAsync();
            await DisposeRelayAsync();
            throw;
        }
    }

    private async Task RestoreRelayAsync()
    {
        // The manager also detects a journal lost DURING a managed session; HasJournal
        // alone must never turn that case into a successful no-op restoration.
        if(_dns!=null) await _dns.RestoreWithTransientRetryAsync(attempt=>AddEvent("recovery-retry",$"Временный сбой Windows RPC при восстановлении DNS; повтор {attempt}/2."));
        await DisposeRelayAsync();
        if(_serviceMode) _flushDnsCache();
        lock(_state) { _relayRecoveryPending=false; _windowsDnsFailedProfile=null; }
    }

    private async Task DisposeRelayAsync()
    {
        if(_relay is null) return;
        _relay.ListenerFailed-=OnRelayListenerFailed;
        await _relay.DisposeAsync();
        _relay=null;
    }

    private async Task<bool> DeferEnableForVpnAsync()
    {
        if(!_vpnStandby && _vpnActive()!=true) return false;
        _resumeOriginal??=await _dns!.ReadValidatedAsync(_config.AdapterId);
        lock(_state)
        {
            _config.ManagementDnsKey??=DnsState.ConfigurationKey(_resumeOriginal);
            _config.ManagementRequested=true; _vpnStandby=true;
        }
        SaveConfig();
        return true;
    }

    public async Task SetManagementAsync(bool enabled)
    {
        if(!_serviceMode) throw new InvalidOperationException("Изменять системный DNS может только установленная служба.");
        CancelRound();
        await _operations.WaitAsync();
        try
        {
            if(enabled)
            {
                if(_relayRecoveryPending) throw new InvalidOperationException("Сначала завершите восстановление DNS после остановки посредника.");
                if(_dns!.Managed) return;
                if(_dns.HasJournal) throw new InvalidOperationException("Сначала восстановите незавершённый сеанс DNS.");
                if(await DeferEnableForVpnAsync()) return;
                if(!CurrentHealthy())
                {
                    bool requested=_config.ManagementRequested;
                    await ProbeRoundAsync(_cancel?.Token ?? CancellationToken.None, enabling:true);
                    if(_vpnStandby || _relayRecoveryPending || (requested && (!_config.ManagementRequested || _retryAfter>_now()))) return;
                }
                if(!_dns.Managed) await ActivateRelayAsync(_cancel?.Token ?? CancellationToken.None,_resumeOriginal);
                lock(_state) { _config.ManagementRequested=true; _error=null; _retryAfter=default; _retrySeconds=0; _resumeOriginal=null; }
            }
            else
            {
                // Persist user intent even when restoration needs a later retry.
                lock(_state)
                {
                    _config.ManagementRequested=false;
                    _config.ManagementDnsKey=null;
                    _vpnStandby=false;
                    _firstAfterVpn=null;
                    _resumeOriginal=null;
                    _retryAfter=default;
                    _retrySeconds=0;
                }
                // A failed preference write must not strand the adapter on the relay.
                // Save again below, propagating persistent failures to the caller.
                try { SaveConfig(); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                { DnsAudit.Record("config.disable","failed",ex); }
                bool owned=_dns!.Managed || _dns.HasJournal;
                await RestoreRelayAsync();
                if(!owned) await _dns.VerifyNoUnownedLoopbackAsync(_config.AdapterId);
                lock(_state) _error=null;
                if(owned) AddEvent("restored","Управление выключено; восстановление принадлежащего Pilot сеанса завершено.");
                else AddEvent("disabled","Управление выключено; журнала владения нет, исходные DNS не восстанавливались.");
            }
            SaveConfig(); SaveMeasurements();
        }
        catch(Exception ex)
        {
            lock(_state) _error=ex.Message;
            AddEvent("error",ex.Message);
            try { lock(_state) AtomicStore.Write(Path.Combine(_directory,"events.json"),_events); }
            catch(Exception persistenceError) { NativeServiceHost.TryLog("Unable to persist explicit DNS management failure: "+persistenceError.GetType().Name); }
            throw;
        }
        finally { _operations.Release(); }
    }

    public async Task ConfigureAsync(AppConfig config)
    {
        config.Validate();
        CancelRound();
        await _operations.WaitAsync();
        try
        {
            bool desired; string oldAdapter; AppConfig previous;
            lock(_state) { desired=_config.ManagementRequested; oldAdapter=_config.AdapterId; previous=_config; }
            if(_dns is not null && (_dns.Managed||_dns.HasJournal||_resumeOriginal!=null||_vpnStandby) && !string.Equals(config.AdapterId,oldAdapter,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Перед сменой адаптера отключите управление DNS.");
            static string Signature(ChannelProfile p)=>JsonData.Encode(new {p.Mode,p.Servers,p.DnsPort,p.DohUrl});
            var changed=config.Profiles.Where(p=>!previous.Profiles.Any(old=>old.Id==p.Id&&Signature(old)==Signature(p))).Select(p=>p.Id).ToHashSet();
            bool probeChanged=MonitoringTargets.Key(config)!=MonitoringTargets.Key(previous);
            bool manualChanged=config.ManualProfileId!=previous.ManualProfileId || config.ManualUntil!=previous.ManualUntil;
            bool activeChanged=probeChanged || changed.Contains(_active??"") || !config.Profiles.Any(p=>p.Id==_active&&p.Enabled);
            if(_dns?.Managed==true && activeChanged) await RestoreRelayAsync();
            lock(_state)
            {
                var incoming=JsonData.Clone(config); incoming.ManagementRequested=_serviceMode&&desired;
                incoming.ManagementDnsKey=previous.ManagementDnsKey;
                incoming.MonitoringPaused=_paused;
                _config=incoming;
                if(activeChanged || manualChanged || incoming.PinnedProfileId!=previous.PinnedProfileId)
                    _windowsDnsFailedProfile=null;
                // Measurements from another endpoint cannot justify applying a new one.
                _stats.RemoveAll(s=>changed.Contains(s.ProfileId));
                if(probeChanged)
                {
                    foreach(var s in _stats) {s.ConsecutiveFailures=0;s.ConsecutiveSuccesses=0;}
                    _allUnavailable=false;_allDownRounds=0;
                }
                if(activeChanged) _active=null;
                if(MonitoringTargets.ManualIsActive(incoming,DateTimeOffset.UtcNow))
                {
                    _active=incoming.ManualProfileId;
                    if(manualChanged)
                    {
                        _switched=DateTimeOffset.UtcNow;
                        _selectionReason=incoming.ManualUntil is null?"Канал зафиксирован вручную постоянно.":"Канал зафиксирован вручную до "+incoming.ManualUntil.Value.ToLocalTime().ToString("HH:mm:ss")+".";
                        AddEventLocked("manual","Ручная фиксация: "+incoming.Profiles.First(p=>p.Id==_active).Name
                            +(incoming.ManualUntil is null?" — постоянно":" — до "+incoming.ManualUntil.Value.ToLocalTime().ToString("dd.MM HH:mm:ss"))+". Автопереключение при отказе выключено.");
                    }
                }
                else if(manualChanged) {_selectionReason="Ручная фиксация снята; ожидается решение автовыбора.";AddEventLocked("auto","Ручная фиксация снята; включён автоматический выбор.");}
            }
            if(manualChanged && _dns?.Managed==true) _flushDnsCache();
            SaveConfig(); Interlocked.Exchange(ref _probeRequested,1);
        }
        finally { _operations.Release(); }
    }

    public async Task SetPreferredAsync(string? profileId)
    {
        AppConfig config; lock(_state) config=JsonData.Clone(_config);
        config.PinnedProfileId=profileId;config.ManualProfileId=null;config.ManualUntil=null;await ConfigureAsync(config);
    }

    private bool ExpireManualLocked(DateTimeOffset now)
    {
        if(_config.ManualProfileId is null || _config.ManualUntil is null || _config.ManualUntil>now) return false;
        _config.ManualProfileId=null;_config.ManualUntil=null;_config.PinnedProfileId=null;
        AddEventLocked("auto","Время ручной фиксации истекло; включён автоматический выбор.");
        return true;
    }

    public AppStatus GetStatus()
    {
        lock(_state)
        {
            var status=new AppStatus
            {
                ServiceVersion=_serviceMode?AppVersion.Current:"",ServiceConnected=_serviceMode,Monitoring=_monitoring&&!_paused,SystemDnsManaged=_dns?.Managed==true,
                VpnStandby=_vpnStandby,
                DnsRecoveryPending=_relayRecoveryPending || _dns is {HasJournal:true,Managed:false},
                AllUnavailable=_allUnavailable,ActiveProfileId=_active,Error=_error,Config=JsonData.Clone(_config),
                Statistics=StatusProjection.Statistics(_stats),Events=StatusProjection.Events(_events),SelectionReason=_paused?"Проверки и автоматический выбор приостановлены; текущий канал сохранён.":_selectionReason,
                State=_relayRecoveryPending || _dns is {HasJournal:true,Managed:false}?"Восстановление DNS не завершено":_dns?.Managed==true?"Системный DNS под управлением":_vpnStandby?"Ожидание отключения DNS AdGuard VPN":_config.ManagementRequested?"Ожидание канала; исходный DNS сохранён":_monitoring?"Наблюдение; DNS не изменён":"Наблюдение остановлено"
            };
            if(MonitoringTargets.ManualIsActive(_config,DateTimeOffset.UtcNow)
                && MonitoringTargets.View(_stats.FirstOrDefault(s=>s.ProfileId==_active),_config)?.Last is {Success:false})
                status.Error=string.Join("\r\n",new[] {_error,"Зафиксированный канал недоступен по выбранным проверкам. Автоматическое переключение выключено до снятия или истечения фиксации."}.Where(s=>!string.IsNullOrEmpty(s)));
            status.Adapters=AdapterCatalog.Read(); return status;
        }
    }

    private void AddEvent(string kind,string message) { lock(_state) AddEventLocked(kind,message); }
    private void AddEventLocked(string kind,string message)
    {
        if(_events.LastOrDefault() is LogEntry last && last.Kind==kind && last.Message==message && DateTimeOffset.UtcNow-last.At<TimeSpan.FromMinutes(2)) return;
        _events.Add(new LogEntry {Kind=kind,Message=message}); if(_events.Count>200) _events.RemoveRange(0,_events.Count-200);
    }
    private void SaveConfig() { lock(_state) AtomicStore.Write(Path.Combine(_directory,"config.json"),_config); }
    private void SaveMeasurements()
    { lock(_state) { AtomicStore.Write(Path.Combine(_directory,"statistics.json"),_stats); AtomicStore.Write(Path.Combine(_directory,"events.json"),_events); SaveChartHistoryLocked(); } }

    public async Task StopAsync()
    {
        using var op=DnsAudit.Join("stop",_config.AdapterId);
        _cancel?.Cancel();
        if(_loop!=null)
        {
            try { await _loop; } catch(OperationCanceledException) {}
            catch(Exception ex) { DnsAudit.Record("monitor.stop","failed",ex); }
        }
        await _operations.WaitAsync();
        try
        {
            await RestoreRelayAsync();
            // Each completed probe already saved statistics. Avoid a second large
            // rewrite in the SCM shutdown window after the final DNS readback.
            lock(_state)
            {
                _monitoring=false;
                AtomicStore.Write(Path.Combine(_directory,"events.json"),_events);
            }
        }
        finally { _operations.Release(); }
        _cancel?.Dispose(); _cancel=null; _loop=null;
    }
    public async ValueTask DisposeAsync() { await StopAsync(); _transport.Dispose(); _operations.Dispose(); }
}

internal static class AdGuardDnsProxy
{
    // NetFilter mode opens separate loopback TCP listeners for system DNS
    // and tunnel DNS. The service itself stays running while disconnected.
    // Unknown must never be treated as evidence of disconnection.
    internal static bool? IsActive()
    {
        if(!OperatingSystem.IsWindows()) return false;
        try
        {
            var processes=System.Diagnostics.Process.GetProcessesByName("AdGuardVpnSvc");
            try
            {
                foreach(var process in processes)
                {
                    if(process.SessionId!=0) continue;
                    if(HasProxyListeners(process.Id,NativeApplicationReconnectPlatform.ReadIPv4Listeners())
                        && !process.HasExited) return true;
                }
                return false;
            }
            finally { foreach(var process in processes) process.Dispose(); }
        }
        catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException or NotSupportedException)
        { return null; }
    }

    internal static bool HasProxyListeners(int pid,IEnumerable<ApplicationReconnectTcpConnection> rows) =>
        rows.Where(row=>row.ProcessId==pid && row.State==ApplicationReconnectTcpState.Listen
            && row.LocalAddress.Equals(IPAddress.Loopback)).Select(row=>row.LocalPort).Distinct().Take(2).Count()==2;
}

internal static class DnsCache
{
    [DllImport("dnsapi.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] private static extern bool DnsFlushResolverCache();
    public static void Flush()
    {
        if(!DnsFlushResolverCache())
            DnsAudit.Record("cache.flush","failed",new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }
}
