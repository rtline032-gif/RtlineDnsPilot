using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Serialization;
#if LEGACY_WINDOWS
using JsonRequiredAttribute = NetPilot.LegacyJsonRequiredAttribute;
#endif
using Microsoft.Win32;

namespace NetPilot;

public enum DnsFamily { IPv4 = 4, IPv6 = 6 }
public enum DnsSource { Dhcp = 1, Static = 2 }

public sealed class DnsFamilySnapshot
{
    [JsonRequired] public DnsFamily Family { get; set; }
    [JsonRequired] public bool Enabled { get; set; }
    [JsonRequired] public DnsSource Source { get; set; }
    // NameServer (static override) only. DHCP observations must never be reapplied as static DNS.
    [JsonRequired] public string[] Servers { get; set; } = [];
    [JsonRequired] public string[] EffectiveServers { get; set; } = [];
}

public sealed class AdapterDnsSnapshot
{
    [JsonRequired] public string AdapterId { get; set; } = "";
    public string AdapterName { get; set; } = "";
    [JsonRequired] public bool Up { get; set; }
    [JsonRequired] public DnsFamilySnapshot IPv4 { get; set; } = new();
    [JsonRequired] public DnsFamilySnapshot IPv6 { get; set; } = new();
}

public interface IDnsBackend
{
    Task<AdapterDnsSnapshot> ReadAsync(string adapterId);
    // The backend must compare expected before each command, and verify the resulting state.
    Task ApplyAsync(string adapterId, DnsFamilySnapshot expected, DnsFamilySnapshot desired);
}

public interface IDnsRecoveryBackend : IDnsBackend
{
    Task ApplyRecoveryAsync(string adapterId, DnsFamilySnapshot expected, DnsFamilySnapshot desired);
}

internal sealed class DnsCommandStillRunningException(string message) : IOException(message)
{
    public required int ProcessId { get; init; }
    public required long StartUtcTicks { get; init; }
}

internal sealed class UnownedLoopbackException(string message) : InvalidOperationException(message);

public sealed partial class DnsSessionManager
{
    private readonly string journalPath;
    private readonly IDnsBackend backend;
    private readonly Action<string>? protectFile;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool requiresJournal;
    private volatile bool managed;

    public DnsSessionManager(string dataDirectory, IDnsBackend? backend = null, Action<string>? protectFile = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) throw new ArgumentException("Не задан каталог журнала DNS.", nameof(dataDirectory));
        journalPath = Path.Combine(Path.GetFullPath(dataDirectory), "dns-session.json");
        this.backend = backend ?? new WinDnsBackend();
        this.protectFile = protectFile;
    }
    public bool Managed => managed;
    internal AdapterDnsSnapshot? ManagedOriginal { get; private set; }
    public bool HasJournal => File.Exists(journalPath) || File.Exists(journalPath + ".bak");

    // The service calls this only after its relay is listening and an upstream is healthy.
    public Task EnableAsync(string adapterId) => ChangeAsync(adapterId, DnsOperation.Relay);

    // Explicit user action: discard manual DNS in favour of DHCP/RA DNS, without
    // changing IP assignment, routing or protocol bindings. This is not Restore.
    public Task ResetAutomaticAsync(string adapterId) => ChangeAsync(adapterId, DnsOperation.Automatic);

    internal Task ResumeAsync(string adapterId, AdapterDnsSnapshot? previous, string? expectedKey) =>
        ChangeAsync(adapterId, DnsOperation.Relay, previous, expectedKey);

    private async Task ChangeAsync(string adapterId, DnsOperation operation, AdapterDnsSnapshot? previous = null, string? expectedKey = null)
    {
        using var op=DnsAudit.Join(operation==DnsOperation.Relay?"enable":"automatic",adapterId);
        await gate.WaitAsync();
        try
        {
            if (!Guid.TryParse(adapterId, out var id)) throw new ArgumentException("Некорректный GUID адаптера.", nameof(adapterId));
            if (operation == DnsOperation.Automatic && !managed && HasJournal)
                await RestoreCoreAsync(automaticResetAdapterId: id.ToString("D"));
            if (managed || requiresJournal || HasJournal)
                throw new InvalidOperationException("Сначала восстановите исходный DNS: активен или не завершён предыдущий журнал.");
            var original = await ReadValidatedAsync(id.ToString("D"));
            DnsAudit.Record("snapshot","before",state:original);
            // Compare settings inside the same transaction that will journal them.
            // DHCP leases may change while Windows owns the adapter.
            if ((expectedKey!=null && (!original.Up || expectedKey!=DnsState.ConfigurationKey(original))) ||
                previous != null && (!original.Up || Guid.Parse(previous.AdapterId) != id
                || !DnsState.SameConfiguration(original.IPv4, previous.IPv4)
                || !DnsState.SameConfiguration(original.IPv6, previous.IPv6)))
            {
                DnsAudit.Record("resume","blocked",state:original,reason:original.Up?"external-change":"adapter-down");
                throw new InvalidOperationException("Адаптер недоступен или его DNS изменился во время ожидания. Новые настройки сохранены. Для смены DNS отключите управление и включите его снова.");
            }
            if (operation == DnsOperation.Relay && !original.IPv4.Enabled) throw new InvalidOperationException("Для локального посредника требуется включённый IPv4. Привязки протоколов не изменены.");
            if (!original.IPv4.Enabled && !original.IPv6.Enabled) throw new InvalidOperationException("На адаптере нет включённого IPv4 или IPv6. Привязки протоколов не изменены.");
            foreach (var family in new[] { original.IPv4, original.IPv6 }.Where(x => x.Enabled))
            {
                if (family.Servers.Concat(family.EffectiveServers).Any(DnsState.IsLocal))
                    throw Unowned();
                if (!DnsState.Verified(original, family))
                    throw new InvalidOperationException("Настроенные и действующие DNS различаются; безопасный исходный снимок не подтверждён.");
            }
            var journal = new DnsJournal
            {
                Version = 2, SessionId = Guid.NewGuid().ToString("D"), CreatedUtc = DateTimeOffset.UtcNow,
                Original = JsonData.Clone(original), Operation = operation
            };
            if (operation == DnsOperation.Automatic && new[] { original.IPv4, original.IPv6 }.Where(x => x.Enabled).All(x => x.Source == DnsSource.Dhcp)) return;
            try
            {
                Save(journal); // Durable original precedes every possible mutation.
                requiresJournal = true;
                foreach (var family in new[] { DnsFamily.IPv4, DnsFamily.IPv6 })
                {
                    var saved = DnsState.Family(original, family);
                    if (!saved.Enabled) continue;
                    var before = await ReadValidatedAsync(original.AdapterId);
                    if (!DnsState.SameConfiguration(DnsState.Family(before, family), saved))
                        throw new InvalidOperationException("DNS изменён другим приложением после снимка. Включение остановлено.");
                    var desired = Target(operation, family);
                    if (DnsState.SameConfiguration(DnsState.Family(before, family), desired)) continue;
                    SetTouched(journal, family, true);
                    Save(journal); // Write-ahead, including a command that throws after changing DNS.
                    DnsAudit.Record("apply","before",state:before,family:family);
                    await backend.ApplyAsync(original.AdapterId, DnsState.Family(before, family), desired);
                    var after = await ReadValidatedAsync(original.AdapterId);
                    DnsAudit.Record("apply","after",state:after,family:family);
                    if (!DnsState.Verified(after, desired)) throw new IOException("Windows не подтвердила применение DNS " + family + ".");
                }
                var final=await ReadValidatedAsync(original.AdapterId);
                foreach(var f in new[]{original.IPv4,original.IPv6}.Where(x=>x.Enabled))
                    if(!DnsState.Verified(final,Target(operation,f.Family)))
                        throw new IOException("Во время применения изменился DNS "+f.Family+". Проверьте конфигурацию адаптера.");
                DnsAudit.Record("apply","verified",state:final);
                if (operation == DnsOperation.Relay) { ManagedOriginal = original; managed = true; }
                else
                {
                    // Commit the explicit DHCP goal. A complete reset must not be
                    // reverted to former manual DNS by the next service startup.
                    journal.IPv4Touched = false; journal.IPv6Touched = false; journal.Finished = true;
                    Save(journal); DeleteCompletedJournal();
                }
            }
            catch (Exception activationError)
            {
                DnsAudit.Record("activation","failed",activationError);
                managed = false;
                if (activationError is DnsCommandStillRunningException running)
                {
                    SavePendingWriter(journal, running);
                    throw;
                }
                if (HasJournal || requiresJournal)
                {
                    try { await RestoreCoreAsync(); }
                    catch (Exception restorationError)
                    {
                        throw new AggregateException((operation == DnsOperation.Relay ? "Включение DNS" : "Сброс на автоматический DNS") + " не выполнен; откат не завершён. Журнал сохранён, новые изменения заблокированы.", activationError, restorationError);
                    }
                    throw new InvalidOperationException((operation == DnsOperation.Relay ? "Включение DNS" : "Сброс на автоматический DNS") + " не выполнен; откат изменений NetPilot завершён.", activationError);
                }
                throw;
            }
        }
        catch(Exception ex) { DnsAudit.Record("change","failed",ex); throw; }
        finally { gate.Release(); }
    }

    public async Task RestoreAsync()
    {
        await RestoreWithTransientRetryAsync();
    }

    // Retry an isolated, transient RPC failure only. Each retry reopens the durable
    // ownership journal and revalidates the adapter and still-touched families.
    // Conflicts, unowned DNS, a running writer, access errors and corrupt state never retry.
    internal async Task RestoreWithTransientRetryAsync(Action<int>? retrying = null)
    {
        using var operation=DnsAudit.Join("restore");
        await gate.WaitAsync();
        try
        {
            for (int attempt=0;;attempt++)
            {
                try { await RestoreCoreAsync(); return; }
                catch (Exception ex) when (attempt<2 && IsTransientRpcFailure(ex))
                {
                    DnsAudit.Record("restore","retry",ex,attempt:attempt+1,reason:"temporary-rpc");
                    try { retrying?.Invoke(attempt+1); } catch { /* diagnostic failure does not block restoration */ }
                    await Task.Delay(attempt==0 ? 250 : 1000);
                }
            }
        }
        catch(Exception ex) { DnsAudit.Record("restore","failed",ex); throw; }
        finally { gate.Release(); }
    }

    internal static bool IsTransientRpcFailure(Exception ex) => ex switch
    {
        AggregateException aggregate => aggregate.InnerExceptions.Count>0 && aggregate.InnerExceptions.All(IsTransientRpcFailure),
        Win32Exception native => native.NativeErrorCode is 1722 or 1726 or 1727,
        IOException wrapper when wrapper.GetType()==typeof(IOException) && wrapper.InnerException!=null => IsTransientRpcFailure(wrapper.InnerException),
        _ => false
    };
    // The elevated installer calls this only after the owned service has stopped.
    // Archive the original before releasing a confirmed DNS configuration.
    internal async Task RestoreForServiceUpdateAsync(bool preserveManualDns = false)
    {
        await gate.WaitAsync();
        try
        {
            if (managed) throw new InvalidOperationException("Обновление требует сначала остановить владельца DNS-посредника.");
            await RestoreCoreAsync(preserveAutomaticForUpdate: true, preserveManualDns: preserveManualDns);
        }
        finally { gate.Release(); }
    }

    private async Task RestoreCoreAsync(string? automaticResetAdapterId = null, bool preserveAutomaticForUpdate = false, bool preserveManualDns = false)
    {
        if (!HasJournal)
        {
            if (managed || requiresJournal) throw new InvalidDataException("Журнал активного DNS отсутствует. Исходная настройка неизвестна; изменения заблокированы.");
            return;
        }
        requiresJournal = true;
        var journal=LoadJournal();
        var original=journal.Original!;
        DnsAudit.Record("journal","loaded",adapterId:original.AdapterId,reason:journal.Operation.ToString());
        if (automaticResetAdapterId is not null && Guid.Parse(original.AdapterId) != Guid.Parse(automaticResetAdapterId))
            throw new InvalidOperationException("Незавершённый журнал относится к другому адаптеру. Его DNS и исходные настройки сохранены.");
        if(journal.Finished) { await RetireFinishedAsync(journal); return; }
        if(journal.Operation==DnsOperation.EmergencyAutomatic)
        {
            throw new UnownedLoopbackException("Не завершён аварийный сброс. Подключите сеть и повторите «DNS автоматически (DHCP)» для того же адаптера. Возврат на неизвестный локальный DNS запрещён.");
        }
        managed = false;
        CheckPendingWriter(journal);
        await RestoreOwnedAsync(journal,automaticResetAdapterId,preserveAutomaticForUpdate,preserveManualDns);
    }

    // A crash can leave a committed primary before its final deletion. It is
    // evidence of past work, never authority to write the adapter again.
    private async Task RetireFinishedAsync(DnsJournal journal)
    {
        var current=await ReadValidatedAsync(journal.Original!.AdapterId);
        bool orphan=HasLocalDns(current);
        DnsAudit.Record("journal.committed",orphan?"conflict":"read",state:current);
        if(orphan) ArchiveOriginal(journal);
        DeleteCompletedJournal();
        if(orphan) throw Unowned();
        if(journal.Operation==DnsOperation.EmergencyAutomatic)
        {
            var enabled=new[]{current.IPv4,current.IPv6}.Where(f=>f.Enabled).ToArray();
            if(enabled.Any(f=>f.Source!=DnsSource.Dhcp))
                throw new EmergencyDnsBlockedException("После завершения сброса DNS изменился. Текущая настройка сохранена.");
            if(!current.Up || !enabled.Any(f=>f.EffectiveServers.Length!=0))
                throw new NoDnsLeaseException("Сеть пока не выдала DNS. Проверьте подключение.");
        }
    }

    private DnsJournal LoadJournal()
    {
        // Never recover a stale backup over a missing or malformed primary journal.
        if (!File.Exists(journalPath)) throw new InvalidDataException("Основной журнал DNS отсутствует; резервная копия сохранена для ручной проверки.");
        if (new FileInfo(journalPath).Length > 128 * 1024) throw new InvalidDataException("Недопустимый размер журнала DNS; изменения заблокированы.");
        DnsJournal journal;
        try
        {
            journal = AtomicStore.Read<DnsJournal>(journalPath) ?? throw new InvalidDataException("Пустой журнал DNS.");
            ValidateJournal(journal);
        }
        catch (Exception e) when (e is not UnauthorizedAccessException)
        { throw new InvalidDataException("Журнал DNS повреждён или имеет неподдерживаемый формат. Он сохранён, сеть не изменена.", e); }
        return journal;
    }

    private void CheckPendingWriter(DnsJournal journal)
    {
        if (journal.PendingWriterPid is int pendingPid && journal.PendingWriterStartUtcTicks is long pendingStart)
        {
            try
            {
                using var writer = Process.GetProcessById(pendingPid);
                if (!writer.HasExited && writer.StartTime.ToUniversalTime().Ticks == pendingStart)
                    throw new DnsCommandStillRunningException("Предыдущая системная команда DNS ещё работает. Новые записи заблокированы до её завершения; журнал сохранён.")
                    { ProcessId = pendingPid, StartUtcTicks = pendingStart };
            }
            catch (ArgumentException) { } // The old PID no longer exists.
            journal.PendingWriterPid = null; journal.PendingWriterStartUtcTicks = null;
            Save(journal);
        }
    }

    private async Task RestoreOwnedAsync(DnsJournal journal,string? automaticResetAdapterId,bool preserveAutomaticForUpdate,bool preserveManualDns)
    {
        var original=journal.Original!;
        var failures = new List<Exception>();
        var targets = new List<DnsFamilySnapshot>(2);
        foreach (var family in new[] { DnsFamily.IPv6, DnsFamily.IPv4 }.Where(x => Touched(journal, x)))
        {
            try
            {
                var current = await ReadValidatedAsync(original.AdapterId);
                DnsAudit.Record("restore","before",state:current,family:family);
                var saved = DnsState.Family(original, family);
                var configured = DnsState.Family(current, family);
                bool restorationStarted = RestorationStarted(journal, family);
                var automatic = Target(DnsOperation.Automatic, family);
                DnsFamilySnapshot? retained = null;
                if ((automaticResetAdapterId is not null || preserveAutomaticForUpdate) && DnsState.Verified(current, automatic))
                    retained = automatic;
                else if (preserveManualDns && journal.Operation == DnsOperation.Relay && current.Up
                    && configured.Enabled && configured.Source == DnsSource.Static
                    && !MatchesRecoveryConfiguration(configured, saved, journal.Operation, restorationStarted)
                    && !configured.Servers.Any(x => IPAddress.IsLoopback(IPAddress.Parse(x)))
                    && DnsState.Verified(current, configured))
                    retained = JsonData.Clone(configured);

                if (retained is not null && preserveAutomaticForUpdate)
                {
                    ArchiveOriginal(journal);
                    current = await ReadValidatedAsync(original.AdapterId);
                    if ((retained.Source == DnsSource.Static && !current.Up) || !DnsState.Verified(current, retained))
                        throw new IOException("DNS " + family + " изменился во время сохранения исходного снимка. Активный журнал сохранён; обновление остановлено.");
                }
                if (retained is null)
                {
                    RequireRestorable(configured, saved, journal.Operation, restorationStarted);
                    if (!DnsState.Verified(current, saved))
                    {
                        // Record ownership of the ordered prefixes netsh can leave behind.
                        // A later recovery never treats an unrelated partial list as ours.
                        if (family == DnsFamily.IPv4) journal.IPv4RestorationStarted = true;
                        else journal.IPv6RestorationStarted = true;
                        journal.Version = 2;
                        Save(journal);
                        await RestoreFamilyAsync(journal, current, saved);
                    }
                }
                var confirmed=await ReadValidatedAsync(original.AdapterId);
                if(!DnsState.Verified(confirmed,retained??saved))
                    throw new IOException("DNS "+family+" изменился до завершения восстановления. Журнал сохранён.");
                DnsAudit.Record("restore","verified",state:confirmed,family:family,reason:retained==null?"original":"retain-external");
                targets.Add(retained??saved);
                SetTouched(journal, family, false);
                Save(journal);
            }
            catch (DnsCommandStillRunningException ex)
            { SavePendingWriter(journal, ex); throw; }
            catch (Exception ex)
            { DnsAudit.Record("restore.family","failed",ex,original.AdapterId,family:family); failures.Add(new IOException(family + ": " + ex.Message, ex)); }
        }
        if (failures.Count != 0)
            throw new AggregateException("DNS восстановлен не полностью. Для оставшихся семейств сохранены исходные настройки; «Восстановить DNS» повторит проверку и резервный способ Windows.", failures);
        // A later family write (or a concurrent network change) can invalidate a
        // previously verified family. Never re-acquire ownership of that setting.
        var final=await ReadValidatedAsync(original.AdapterId);
        bool orphan=HasLocalDns(final);
        bool changed=orphan || targets.Any(target=>!DnsState.Verified(final,target));
        DnsAudit.Record("restore.final",changed?"conflict":"verified",state:final,
            reason:orphan?"orphan-loopback":changed?"external-change":"confirmed");
        if(changed) ArchiveOriginal(journal);
        journal.Finished = true;
        Save(journal);
        DeleteCompletedJournal();
        if(orphan) throw Unowned();
        if(changed) throw new InvalidOperationException("DNS изменился после восстановления. Новая настройка сохранена, исходный снимок помещён в архив.");
    }

    private void ArchiveOriginal(DnsJournal journal)
    {
        string archivePath = Path.Combine(Path.GetDirectoryName(journalPath)!, "dns-session.resolved-" + Guid.Parse(journal.SessionId).ToString("N") + ".json");
        if (!File.Exists(archivePath))
        {
            AtomicStore.Write(archivePath, journal, protectFile);
            return;
        }
        if (new FileInfo(archivePath).Length > 128 * 1024) throw new InvalidDataException("Архив исходного DNS имеет недопустимый размер. Активный журнал сохранён.");
        var archived = AtomicStore.Read<DnsJournal>(archivePath) ?? throw new InvalidDataException("Архив исходного DNS пуст. Активный журнал сохранён.");
        ValidateJournal(archived);
        if (Guid.Parse(archived.SessionId) != Guid.Parse(journal.SessionId) || archived.Operation != journal.Operation
            || JsonData.Encode(archived.Original) != JsonData.Encode(journal.Original))
            throw new InvalidDataException("Архив исходного DNS не соответствует активному журналу. Оба файла сохранены.");
    }

    private async Task RestoreFamilyAsync(DnsJournal journal, AdapterDnsSnapshot current, DnsFamilySnapshot desired)
    {
        string id = journal.Original!.AdapterId;
        Exception primaryError = new IOException("Настроенные DNS уже совпадают с исходными, но действующие DNS не подтверждены.");
        if (!DnsState.SameConfiguration(DnsState.Family(current, desired.Family), desired))
        {
            try { await backend.ApplyAsync(id, DnsState.Family(current, desired.Family), JsonData.Clone(desired)); }
            catch (Exception ex) { primaryError = ex; }
        }
        if (primaryError is DnsCommandStillRunningException) throw primaryError;
        // A process timeout does not prove that Windows failed to commit the change.
        current = await ReadValidatedAsync(id);
        DnsAudit.Record("restore.primary","after",state:current,family:desired.Family);
        if (DnsState.Verified(current, desired)) return;
        var beforeFallback = DnsState.Family(current, desired.Family);
        RequireRestorable(beforeFallback, desired, journal.Operation, restorationStarted: true);
        if (backend is not IDnsRecoveryBackend recovery) throw primaryError;
        Exception? fallbackError = null;
        DnsAudit.Record("restore.fallback","before",primaryError,state:current,family:desired.Family);
        try { await recovery.ApplyRecoveryAsync(id, JsonData.Clone(beforeFallback), JsonData.Clone(desired)); }
        catch (Exception ex) { fallbackError = ex; }
        if (fallbackError is DnsCommandStillRunningException) throw fallbackError;
        current = await ReadValidatedAsync(id);
        if (DnsState.Verified(current, desired)) return;
        throw new AggregateException("Основной и резервный способы Windows не подтвердили восстановление DNS " + desired.Family + ". Журнал сохранён.",
            primaryError, fallbackError ?? new IOException("Резервная команда завершилась без подтверждённого изменения действующего DNS."));
    }

    internal async Task<AdapterDnsSnapshot> ReadValidatedAsync(string id)
    {
        var snapshot = await backend.ReadAsync(id);
        DnsState.Validate(snapshot);
        if (Guid.Parse(snapshot.AdapterId) != Guid.Parse(id)) throw new IOException("Получен снимок другого адаптера; DNS не изменён.");
        return snapshot;
    }
    // Read-only verification for explicit Restore/Disable when there is no owned snapshot.
    // A foreign resolver may legitimately use loopback. Never overwrite it or claim we restored it.
    internal async Task VerifyNoUnownedLoopbackAsync(string adapterId)
    {
        if (!Guid.TryParse(adapterId, out var id) || id==Guid.Empty) throw new InvalidOperationException("Не выбран адаптер для проверки DNS.");
        var current = await ReadValidatedAsync(id.ToString("D"));
        DnsAudit.Record("no-journal","read",state:current);
        if (HasLocalDns(current)) throw Unowned();
    }
    private static bool HasLocalDns(AdapterDnsSnapshot current) =>
        new[] { current.IPv4, current.IPv6 }.Where(f => f.Enabled)
            .SelectMany(f => f.Servers.Concat(f.EffectiveServers)).Any(DnsState.IsLocal);
    private static DnsFamilySnapshot Target(DnsOperation operation, DnsFamily family) => operation == DnsOperation.Relay
        ? DnsState.Loopback(family) : new() { Family = family, Enabled = true, Source = DnsSource.Dhcp, Servers = [], EffectiveServers = [] };
    private static bool MatchesRecoveryConfiguration(DnsFamilySnapshot current, DnsFamilySnapshot original, DnsOperation operation, bool restorationStarted) =>
        DnsState.SameConfiguration(current, original) || DnsState.SameConfiguration(current, Target(operation, original.Family))
        || (restorationStarted && DnsState.IsOrderedStaticPrefix(current, original));

    private static void RequireRestorable(DnsFamilySnapshot current, DnsFamilySnapshot original, DnsOperation operation, bool restorationStarted = false)
    {
        if (!MatchesRecoveryConfiguration(current, original, operation, restorationStarted))
            throw new InvalidOperationException("Настройки DNS " + original.Family + " отличаются от сохранённых. Текущая настройка не перезаписана; исходные DNS и журнал сохранены."
                + (current.Enabled && current.Source == DnsSource.Dhcp ? " Если нужно оставить автоматический DNS, нажмите «DNS автоматически (DHCP)»." : ""));
    }
    private void Save(DnsJournal journal)
    {
        AtomicStore.Write(journalPath, journal, protectFile);
        DnsAudit.Record("journal","saved",adapterId:journal.Original?.AdapterId,reason:journal.Finished?"finished":
            journal.PendingWriterPid!=null?"writer-pending":(journal.IPv4Touched,journal.IPv6Touched) switch {
                (true,true)=>"both",(true,false)=>"ipv4",(false,true)=>"ipv6",_=>"none"});
    }
    private void SavePendingWriter(DnsJournal journal, DnsCommandStillRunningException writer)
    {
        if(journal.Version<2) journal.Version = 2;
        journal.PendingWriterPid = writer.ProcessId;
        journal.PendingWriterStartUtcTicks = writer.StartUtcTicks;
        Save(journal);
    }
    private static bool Touched(DnsJournal journal, DnsFamily family) => family == DnsFamily.IPv4 ? journal.IPv4Touched : journal.IPv6Touched;
    private static bool RestorationStarted(DnsJournal journal, DnsFamily family) => family == DnsFamily.IPv4 ? journal.IPv4RestorationStarted : journal.IPv6RestorationStarted;
    private static void SetTouched(DnsJournal journal, DnsFamily family, bool value)
    { if (family == DnsFamily.IPv4) journal.IPv4Touched = value; else journal.IPv6Touched = value; }
    private static void ValidateJournal(DnsJournal journal)
    {
        if ((journal.Operation==DnsOperation.EmergencyAutomatic ? journal.Version!=3 : journal.Version is not (1 or 2)) || !Enum.IsDefined(typeof(DnsOperation), journal.Operation) || !Guid.TryParse(journal.SessionId, out _) || journal.CreatedUtc == default || journal.Original == null)
            throw new InvalidDataException("Не хватает обязательных полей журнала.");
        DnsState.Validate(journal.Original);
        if(journal.Operation!=DnsOperation.EmergencyAutomatic && HasLocalDns(journal.Original))
            throw new InvalidDataException("Исходный DNS в обычном журнале содержит локальный адрес. Восстановление заблокировано.");
        if(journal.Finished && journal.PendingWriterPid!=null)
            throw new InvalidDataException("Завершённый журнал содержит незавершённую команду.");
        if ((journal.PendingWriterPid is null) != (journal.PendingWriterStartUtcTicks is null)
            || journal.PendingWriterPid is <= 0 || journal.PendingWriterStartUtcTicks is <= 0
            || journal.PendingWriterStartUtcTicks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("Некорректная запись незавершённой системной команды DNS.");
        if ((journal.IPv4Touched && !journal.Original.IPv4.Enabled) || (journal.IPv6Touched && !journal.Original.IPv6.Enabled)
            || (journal.Finished && (journal.IPv4Touched || journal.IPv6Touched))) throw new InvalidDataException("Неверные флаги семей в журнале DNS.");
    }
    private void DeleteCompletedJournal()
    {
        // A finished primary remains until its stale backup has been removed.
        File.Delete(journalPath + ".bak");
        File.Delete(journalPath);
        DnsAudit.Record("journal","retired");
        requiresJournal = false;
        managed = false;
    }

    private enum DnsOperation { Relay, Automatic, EmergencyAutomatic }
    private sealed class DnsJournal
    {
        [JsonRequired] public int Version { get; set; }
        [JsonRequired] public string SessionId { get; set; } = "";
        [JsonRequired] public DateTimeOffset CreatedUtc { get; set; }
        [JsonRequired] public AdapterDnsSnapshot? Original { get; set; }
        [JsonRequired] public bool IPv4Touched { get; set; }
        [JsonRequired] public bool IPv6Touched { get; set; }
        [JsonRequired] public bool Finished { get; set; }
        // Optional in legacy journals. A prefix is owned only after a durable restore attempt.
        public bool IPv4RestorationStarted { get; set; }
        public bool IPv6RestorationStarted { get; set; }
        public int? PendingWriterPid { get; set; }
        public long? PendingWriterStartUtcTicks { get; set; }
        // Missing only in legacy v1 relay journals.
        public DnsOperation Operation { get; set; } = DnsOperation.Relay;
    }
}

internal static class DnsState
{
    internal static bool IsLocal(string value)
    {
        var address=IPAddress.Parse(value);
        return IPAddress.IsLoopback(address.IsIPv4MappedToIPv6?address.MapToIPv4():address);
    }
    public static DnsFamilySnapshot Family(AdapterDnsSnapshot snapshot, DnsFamily family) => family == DnsFamily.IPv4 ? snapshot.IPv4 : snapshot.IPv6;
    public static DnsFamilySnapshot Loopback(DnsFamily family)
    {
        string address = family == DnsFamily.IPv4 ? "127.0.0.1" : "::1";
        return new() { Family = family, Enabled = true, Source = DnsSource.Static, Servers = [address], EffectiveServers = [address] };
    }
    // Keep the comparison across service restarts without persisting DHCP leases or a
    // second copy of the user's DNS addresses. The actual journal is still required.
    internal static string ConfigurationKey(AdapterDnsSnapshot snapshot)
    {
        static string Settings(DnsFamilySnapshot s)=>s.Enabled+"|"+s.Source+"|"+
            string.Join(",",s.Servers.Select(address=>IPAddress.Parse(address).ToString()));
        string key=Guid.Parse(snapshot.AdapterId).ToString("N")+"|"+Settings(snapshot.IPv4)+"|"+Settings(snapshot.IPv6);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    }
    public static bool SameConfiguration(DnsFamilySnapshot a, DnsFamilySnapshot b) => a.Family == b.Family && a.Enabled == b.Enabled && a.Source == b.Source && EqualAddresses(a.Servers, b.Servers);
    public static bool IsOrderedStaticPrefix(DnsFamilySnapshot actual, DnsFamilySnapshot desired) => actual.Family == desired.Family && actual.Enabled == desired.Enabled
        && actual.Source == DnsSource.Static && desired.Source == DnsSource.Static && actual.Servers.Length > 0 && actual.Servers.Length < desired.Servers.Length
        && EqualAddresses(actual.Servers, desired.Servers.Take(actual.Servers.Length).ToArray());
    public static bool Verified(AdapterDnsSnapshot snapshot, DnsFamilySnapshot desired)
    {
        var actual = Family(snapshot, desired.Family);
        // DHCP owns its lease and observed addresses; restoring DHCP must not pin an obsolete lease.
        return SameConfiguration(actual, desired) && (desired.Source == DnsSource.Dhcp
            ? !actual.EffectiveServers.Any(IsLocal)
            : !snapshot.Up || EqualAddresses(actual.EffectiveServers, desired.Servers));
    }
    private static bool EqualAddresses(string[] a, string[] b) => a.Length == b.Length && a.Zip(b).All(x => IPAddress.Parse(x.First).Equals(IPAddress.Parse(x.Second)));
    public static void Validate(AdapterDnsSnapshot snapshot)
    {
        if (snapshot == null || !Guid.TryParse(snapshot.AdapterId, out _) || snapshot.IPv4 == null || snapshot.IPv6 == null
            || snapshot.IPv4.Family != DnsFamily.IPv4 || snapshot.IPv6.Family != DnsFamily.IPv6) throw new InvalidDataException("Некорректный снимок адаптера DNS.");
        Validate(snapshot.IPv4); Validate(snapshot.IPv6);
    }
    public static void Validate(DnsFamilySnapshot family)
    {
        if (family == null || !Enum.IsDefined(typeof(DnsFamily), family.Family) || !Enum.IsDefined(typeof(DnsSource), family.Source) || family.Servers == null || family.EffectiveServers == null
            || family.Servers.Length > 64 || family.EffectiveServers.Length > 64 || (family.Source == DnsSource.Dhcp && family.Servers.Length != 0)
            || (family.Source == DnsSource.Static && family.Servers.Length == 0)) throw new InvalidDataException("Некорректный источник или список DNS.");
        var expected = family.Family == DnsFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        foreach (var address in family.Servers.Concat(family.EffectiveServers))
            if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != expected) throw new InvalidDataException("Некорректный DNS в снимке: " + address);
        if (family.Servers.Select(x => IPAddress.Parse(x).ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != family.Servers.Length)
            throw new InvalidDataException("Повторяющиеся статические DNS нельзя гарантированно восстановить netsh.");
    }
}

public static class AdapterCatalog
{
    public static List<AdapterInfo> Read()
    {
        var result = new List<AdapterInfo>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (!WindowsAdapters.IsSafePhysical(nic)) continue;
                var properties = nic.GetIPProperties();
                result.Add(new AdapterInfo
                {
                    Id = Guid.Parse(nic.Id).ToString("D"), Name = nic.Name, Up = nic.OperationalStatus == OperationalStatus.Up,
                    HasGateway = properties.GatewayAddresses.Any(x => !x.Address.Equals(IPAddress.Any) && !x.Address.Equals(IPAddress.IPv6Any)),
                    Dns = properties.DnsAddresses.Select(x => x.ToString()).ToArray()
                });
            }
            catch (NetworkInformationException) { }
            catch (Win32Exception) { }
        }
        return result.OrderByDescending(x => x.Up).ThenByDescending(x => x.HasGateway).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}

public sealed class WinDnsBackend : IDnsRecoveryBackend
{
    public Task<AdapterDnsSnapshot> ReadAsync(string adapterId)
    {
        var nic = WindowsAdapters.Resolve(adapterId);
        var properties = nic.GetIPProperties();
        var effective = properties.DnsAddresses.ToArray();
        var snapshot = new AdapterDnsSnapshot
        {
            AdapterId = Guid.Parse(nic.Id).ToString("D"), AdapterName = nic.Name, Up = nic.OperationalStatus == OperationalStatus.Up,
            IPv4 = ReadFamily(nic, DnsFamily.IPv4, effective), IPv6 = ReadFamily(nic, DnsFamily.IPv6, effective)
        };
        DnsState.Validate(snapshot);
        return Task.FromResult(snapshot);
    }

    public async Task ApplyAsync(string adapterId, DnsFamilySnapshot expected, DnsFamilySnapshot desired)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Для изменения DNS нужна повышенная служба Windows. Текущий процесс не имеет прав администратора.");
        DnsState.Validate(expected); DnsState.Validate(desired);
        if (!expected.Enabled || !desired.Enabled || expected.Family != desired.Family) throw new InvalidOperationException("Изменение привязки протокола запрещено.");
        var previous = JsonData.Clone(expected);
        int count = desired.Source == DnsSource.Dhcp ? 1 : desired.Servers.Length;
        for (int i = 0; i < count; i++)
        {
            var before = await ReadAsync(adapterId);
            if (!DnsState.SameConfiguration(DnsState.Family(before, desired.Family), previous))
                throw new InvalidOperationException("Конфликт: DNS изменился перед командой netsh. Сторонняя настройка сохранена.");
            // Resolve by GUID for EVERY command; interface indexes are not persistent identities.
            var nic = WindowsAdapters.Resolve(adapterId);
            int index = WindowsAdapters.Index(nic, desired.Family);
            await RunNetshAsync(BuildArguments(desired, index)[i]);
            previous = JsonData.Clone(desired);
            if (desired.Source == DnsSource.Static)
            {
                previous.Servers = desired.Servers.Take(i + 1).ToArray();
                previous.EffectiveServers = previous.Servers.ToArray();
            }
            await VerifyAsync(adapterId, previous);
        }
    }

    public async Task ApplyRecoveryAsync(string adapterId, DnsFamilySnapshot expected, DnsFamilySnapshot desired)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Для восстановления DNS нужно разрешение администратора Windows.");
        DnsState.Validate(expected); DnsState.Validate(desired);
        if (!expected.Enabled || !desired.Enabled || expected.Family != desired.Family)
            throw new InvalidOperationException("Изменение привязки протокола запрещено.");
        var current = await ReadAsync(adapterId);
        if (!DnsState.SameConfiguration(DnsState.Family(current, desired.Family), expected))
            throw new InvalidOperationException("Конфликт перед резервным восстановлением: сторонняя настройка DNS сохранена.");
        if (RuntimeCompatibility.IsWindows7)
        {
            // Windows 7 has no NetAdapter/DnsClient CIM providers. Retry the
            // bounded native writer with fresh GUID/ownership checks per step.
            await ApplyAsync(adapterId, expected, desired);
            return;
        }
        var nic = WindowsAdapters.Resolve(adapterId);
        int index = WindowsAdapters.Index(nic, desired.Family);
        string moduleRoot = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules");
        string imports = "$ErrorActionPreference='Stop'; Import-Module '" + Path.Combine(moduleRoot, "NetAdapter", "NetAdapter.psd1")
            + "' -ErrorAction Stop; Import-Module '" + Path.Combine(moduleRoot, "DnsClient", "DnsClient.psd1") + "' -ErrorAction Stop;\n";
        string script = imports + BuildRecoveryScript(adapterId, index, expected, desired);
        await RunSystemCommandAsync(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script], "резервная команда Windows DNS", TimeSpan.FromSeconds(25));
        await VerifyAsync(adapterId, desired);
    }

    internal static string BuildRecoveryScript(string adapterId, int currentIndex, DnsFamilySnapshot expected, DnsFamilySnapshot desired)
    {
        if (!Guid.TryParse(adapterId, out var id) || currentIndex < 1) throw new ArgumentException("Некорректный адаптер резервного восстановления.");
        DnsState.Validate(expected); DnsState.Validate(desired);
        if (!expected.Enabled || !desired.Enabled || expected.Family != desired.Family) throw new ArgumentException("Нельзя менять привязку протокола.");
        string family = desired.Family == DnsFamily.IPv4 ? "IPv4" : "IPv6";
        string protocol = desired.Family == DnsFamily.IPv4 ? "Tcpip" : "Tcpip6";
        string original = string.Join(',', expected.Servers.Select(x => IPAddress.Parse(x).ToString()));
        string change = desired.Source == DnsSource.Dhcp ? "-ResetServerAddresses"
            : "-ServerAddresses @(" + string.Join(',', desired.Servers.Select(x => "'" + IPAddress.Parse(x) + "'")) + ") -Validate:$false";
        // Every interpolated value is a parsed GUID, integer, IP address or fixed enum.
        // A recycled index or an out-of-band DNS change fails before the only setter.
        return $$"""
            $ErrorActionPreference = 'Stop'
            $nic = @(Get-NetAdapter -IncludeHidden | Where-Object { [guid]$_.InterfaceGuid -eq [guid]'{{id:D}}' })
            if ($nic.Count -ne 1 -or [int]$nic[0].ifIndex -ne {{currentIndex}}) { throw 'Adapter GUID/index changed; DNS was not written.' }
            $p = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\{{protocol}}\Parameters\Interfaces\{{id:B}}'
            $configured = @((@($p.NameServer) -join ' ') -split '[,;\s]+' | Where-Object { $_ } | ForEach-Object { [System.Net.IPAddress]::Parse($_).ToString() })
            if (($configured -join ',') -cne '{{original}}') { throw 'DNS changed before fallback; the other setting was preserved.' }
            $dns = @(Get-DnsClientServerAddress -InterfaceIndex {{currentIndex}} -AddressFamily {{family}} -ErrorAction Stop)
            if ($dns.Count -ne 1) { throw 'The selected DNS family is unavailable; DNS was not written.' }
            Set-DnsClientServerAddress -InputObject $dns[0] {{change}} -Confirm:$false -ErrorAction Stop
            """;
    }

    internal static IReadOnlyList<string[]> BuildArguments(DnsFamilySnapshot desired, int currentIndex)
    {
        DnsState.Validate(desired);
        if (!desired.Enabled || currentIndex < 1) throw new ArgumentException("Для команды DNS нужен включённый протокол и текущий индекс адаптера.");
        string family = desired.Family == DnsFamily.IPv4 ? "ipv4" : "ipv6";
        string name = "name=" + currentIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (desired.Source == DnsSource.Dhcp) return [["interface", family, "set", "dnsservers", name, "source=dhcp"]];
        var plan = new List<string[]> { new[] { "interface", family, "set", "dnsservers", name, "source=static", "address=" + desired.Servers[0], "validate=no" } };
        for (int i = 1; i < desired.Servers.Length; i++)
            plan.Add(["interface", family, "add", "dnsservers", name, "address=" + desired.Servers[i], "index=" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "validate=no"]);
        return plan;
    }

    private static DnsFamilySnapshot ReadFamily(NetworkInterface nic, DnsFamily family, IPAddress[] effective)
    {
        bool enabled = nic.Supports(family == DnsFamily.IPv4 ? NetworkInterfaceComponent.IPv4 : NetworkInterfaceComponent.IPv6);
        var addressFamily = family == DnsFamily.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        // Do not infer DNS mode from IPv4Properties.IsDhcpEnabled: it describes address assignment.
        string service = family == DnsFamily.IPv4 ? "Tcpip" : "Tcpip6";
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service + @"\Parameters\Interfaces\" + Guid.Parse(nic.Id).ToString("B"), false);
        if (enabled && key == null) throw new IOException("Не удалось прочитать источник DNS " + family + " для исходного GUID.");
        var value = key?.GetValue("NameServer", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        string text = value switch { null => "", string v => v, string[] v => string.Join(' ', v), _ => throw new InvalidDataException("Неизвестный тип реестрового значения NameServer.") };
        var configured = text.Split([' ', '\t', '\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries).Select(x =>
        {
            if (!IPAddress.TryParse(x, out var ip) || ip.AddressFamily != addressFamily) throw new InvalidDataException("Не удалось однозначно прочитать NameServer: " + x);
            return ip.ToString();
        }).ToArray();
        return new DnsFamilySnapshot
        {
            Family = family, Enabled = enabled, Source = configured.Length == 0 ? DnsSource.Dhcp : DnsSource.Static,
            Servers = configured, EffectiveServers = effective.Where(x => x.AddressFamily == addressFamily).Select(x => x.ToString()).ToArray()
        };
    }

    private async Task VerifyAsync(string adapterId, DnsFamilySnapshot desired)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            var observed = await ReadAsync(adapterId);
            if (DnsState.Verified(observed, desired)) return;
            await Task.Delay(150);
        } while (timer.Elapsed < TimeSpan.FromSeconds(5));
        throw new IOException("netsh завершился, но источник и порядок DNS " + desired.Family + " не подтверждены. Журнал требуется для восстановления.");
    }

    private static Task RunNetshAsync(IReadOnlyList<string> arguments) => RunSystemCommandAsync(
        Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments, "netsh", TimeSpan.FromSeconds(12));

    private static async Task RunSystemCommandAsync(string executable, IReadOnlyList<string> arguments, string label, TimeSpan deadline)
    {
        var start = new ProcessStartInfo(executable)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Не удалось запустить " + label + ".");
        long startUtcTicks = process.StartTime.ToUniversalTime().Ticks;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(deadline);
        // Waiting for pipe readers together with exit would defeat timeout: a hung process
        // can leave both pipes open after WaitForExitAsync has been cancelled.
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, error).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
            using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await process.WaitForExitAsync(stopped.Token); }
            catch (OperationCanceledException) { throw new DnsCommandStillRunningException(label + " не остановилась. Параллельная команда DNS не запущена; журнал сохранён.")
                { ProcessId = process.Id, StartUtcTicks = startUtcTicks }; }
            throw new TimeoutException(label + " не завершилась за " + deadline.TotalSeconds + " с. Программа проверяет фактический DNS перед дальнейшим восстановлением.");
        }
        DnsAudit.Record("windows.writer",process.ExitCode==0?"ok":"failed",exitCode:process.ExitCode,reason:label=="netsh"?"netsh":"dns-client");
        if (process.ExitCode != 0)
        {
            throw new IOException(label + " вернула код " + process.ExitCode + ".");
        }
    }
}

internal static class WindowsAdapters
{
    private static readonly string[] Excluded = ["virtual", "vpn", "tailscale", "wireguard", "tunnel", "tap-", "tap ", "tun ", "hyper-v", "vmware", "virtualbox", "wan miniport", "loopback", "npcap", "docker", "zerotier", "hamachi", "bluetooth"];
    public static NetworkInterface Resolve(string adapterId)
    {
        if (!Guid.TryParse(adapterId, out var id)) throw new ArgumentException("Некорректный GUID адаптера.", nameof(adapterId));
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x => Guid.TryParse(x.Id, out var candidate) && candidate == id);
        if (nic == null) throw new IOException("Адаптер с исходным GUID отсутствует. Журнал сохранён до его возвращения.");
        if (!IsSafePhysical(nic)) throw new InvalidOperationException("Выбранный GUID не подтверждён как физический Ethernet/Wi-Fi адаптер. Изменение заблокировано.");
        return nic;
    }
    public static int Index(NetworkInterface nic, DnsFamily family) => family == DnsFamily.IPv4
        ? nic.GetIPProperties().GetIPv4Properties()?.Index ?? throw new IOException("Нет текущего IPv4 индекса исходного GUID.")
        : nic.GetIPProperties().GetIPv6Properties()?.Index ?? throw new IOException("Нет текущего IPv6 индекса исходного GUID.");
    public static bool IsSafePhysical(NetworkInterface nic)
    {
        if (!OperatingSystem.IsWindows() || !Guid.TryParse(nic.Id, out _) || nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)) return false;
        string label = nic.Name + " " + nic.Description;
        if (Excluded.Any(x => label.Contains(x, StringComparison.OrdinalIgnoreCase))) return false;
        int index = nic.Supports(NetworkInterfaceComponent.IPv4) ? Index(nic, DnsFamily.IPv4) : Index(nic, DnsFamily.IPv6);
        var row = new NativeIfRow
        {
            InterfaceIndex = checked((uint)index), Alias = "", Description = "",
            PhysicalAddress = new byte[32], PermanentPhysicalAddress = new byte[32]
        };
        uint error = GetIfEntry2(ref row);
        if (error != 0) throw new Win32Exception(checked((int)error));
        const byte Hardware = 1, Filter = 2, Connector = 4, Endpoint = 128;
        return (row.StatusFlags & (Hardware | Connector)) == (Hardware | Connector) && (row.StatusFlags & (Filter | Endpoint)) == 0 && row.InterfaceGuid == Guid.Parse(nic.Id);
    }

    // Complete native layout avoids relying on an undocumented offset into MIB_IF_ROW2.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeIfRow
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Alias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Description;
        public uint PhysicalAddressLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PhysicalAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PermanentPhysicalAddress;
        public uint Mtu, Type, TunnelType, MediaType, PhysicalMediumType, AccessType, DirectionType;
        public byte StatusFlags;
        public uint OperStatus, AdminStatus, MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed, ReceiveLinkSpeed;
        public ulong InOctets, InUcastPkts, InNUcastPkts, InDiscards, InErrors, InUnknownProtos, InUcastOctets, InMulticastOctets, InBroadcastOctets;
        public ulong OutOctets, OutUcastPkts, OutNUcastPkts, OutDiscards, OutErrors, OutUcastOctets, OutMulticastOctets, OutBroadcastOctets, OutQLen;
    }
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref NativeIfRow row);
}
