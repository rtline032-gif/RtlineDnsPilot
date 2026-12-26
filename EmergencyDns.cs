using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace NetPilot;

internal sealed class EmergencyDnsBlockedException(string message):InvalidOperationException(message);
internal sealed class NoDnsLeaseException(string message):InvalidOperationException(message);

public sealed partial class DnsSessionManager
{
    private static UnownedLoopbackException Unowned()=>new(
        "DNS указывает на loopback без журнала владения. Прежние DNS неизвестны. Проверьте локальный DNS или VPN. Если они выключены, нажмите «DNS автоматически (DHCP)» для отдельного аварийного сброса.");

    internal Action EmergencySafetyCheck { get; init; }=CheckEmergencyEnvironment;
    private static void CheckEmergencyEnvironment()
    {
        var properties=IPGlobalProperties.GetIPGlobalProperties();
        if(properties.GetActiveUdpListeners().Concat(properties.GetActiveTcpListeners()).Any(e=>e.Port==53 &&
            (IPAddress.IsLoopback(e.Address)||e.Address.Equals(IPAddress.Any)||e.Address.Equals(IPAddress.IPv6Any))))
            throw new EmergencyDnsBlockedException("Локальная служба использует порт DNS. Отключите её или проверьте настройки VPN.");
        if(AdGuardDnsProxy.IsActive()!=false)
            throw new EmergencyDnsBlockedException("Отключение DNS AdGuard VPN не подтверждено.");
        using var root=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64);
        foreach(string path in new[]{@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient",
            @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig",
            @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters",@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters"})
        {
            using var policy=root.OpenSubKey(path);
            if(policy==null) continue;
            if((path.EndsWith("DnsPolicyConfig",StringComparison.Ordinal) && policy.SubKeyCount!=0)
                || !string.IsNullOrWhiteSpace(policy.GetValue("NameServer")?.ToString()))
                throw new EmergencyDnsBlockedException("Обнаружена системная политика или общий DNS. Проверьте настройки с администратором сети.");
            using var rules=policy.OpenSubKey("DnsPolicyConfig");
            if(rules?.SubKeyCount>0) throw new EmergencyDnsBlockedException("Обнаружены правила DNS Windows. Аварийный сброс заблокирован.");
        }
    }

    // This operation is reachable only from the separately confirmed, stopped-service helper.
    // A v3 journal is intentionally unreadable to older writers. Its Original is evidence,
    // NEVER a rollback target. After interruption only an explicit same-GUID retry can write.
    internal async Task EmergencyAutomaticAsync(string adapterId)
    {
        using var op=DnsAudit.Join("emergency-automatic",adapterId);
        await gate.WaitAsync();
        try
        {
            if(!Guid.TryParse(adapterId,out var guid)||guid==Guid.Empty||managed)
                throw new InvalidOperationException("Для аварийного сброса требуется выбранный адаптер и остановленная служба.");
            string id=guid.ToString("D");
            DnsJournal journal;
            if(HasJournal)
            {
                journal=LoadJournal();
                if(journal.Operation!=DnsOperation.EmergencyAutomatic || Guid.Parse(journal.Original!.AdapterId)!=guid)
                    throw new InvalidOperationException("Обнаружен другой сеанс DNS. Сначала завершите его восстановление.");
                CheckPendingWriter(journal);
                if(journal.Finished) { await RetireFinishedAsync(journal); return; }
            }
            else
            {
                if(requiresJournal) throw new InvalidDataException("Потерян активный журнал. Новые записи заблокированы.");
                var before=await ReadValidatedAsync(id);
                DnsAudit.Record("emergency","before",state:before);
                EmergencySafetyCheck();
                ValidateEmergencyState(before,before);
                if(!new[]{before.IPv4,before.IPv6}.Any(f=>f.Enabled && f.Source==DnsSource.Static))
                    throw new EmergencyDnsBlockedException("Не обнаружен одиночный локальный DNS для аварийного сброса.");
                journal=new DnsJournal {Version=3,SessionId=Guid.NewGuid().ToString("D"),CreatedUtc=DateTimeOffset.UtcNow,
                    Operation=DnsOperation.EmergencyAutomatic,Original=JsonData.Clone(before),
                    IPv4Touched=before.IPv4.Enabled && before.IPv4.Source==DnsSource.Static,
                    IPv6Touched=before.IPv6.Enabled && before.IPv6.Source==DnsSource.Static};
                Save(journal);
                requiresJournal=true;
            }
            foreach(var family in new[]{DnsFamily.IPv4,DnsFamily.IPv6}.Where(f=>Touched(journal,f)))
            {
                var current=await ReadValidatedAsync(id);
                ValidateEmergencyState(current,journal.Original!);
                var actual=DnsState.Family(current,family);
                if(actual.Source==DnsSource.Static)
                {
                    EmergencySafetyCheck();
                    DnsAudit.Record("emergency.apply","before",state:current,family:family);
                    try { await backend.ApplyAsync(id,actual,Target(DnsOperation.Automatic,family)); }
                    catch(DnsCommandStillRunningException ex) { SavePendingWriter(journal,ex); throw; }
                    current=await ReadValidatedAsync(id);
                    ValidateEmergencyState(current,journal.Original!);
                }
                if(!DnsState.Verified(current,Target(DnsOperation.Automatic,family)))
                    throw new IOException("Windows не подтвердила автоматический DNS "+family+". Повторите аварийный сброс.");
                DnsAudit.Record("emergency.apply","verified",state:current,family:family);
                SetTouched(journal,family,false); Save(journal);
            }
            var final=await ReadValidatedAsync(id);
            ValidateEmergencyState(final,journal.Original!);
            var families=new[]{final.IPv4,final.IPv6}.Where(f=>f.Enabled).ToArray();
            if(families.Any(f=>!DnsState.Verified(final,Target(DnsOperation.Automatic,f.Family))))
                throw new InvalidOperationException("DNS изменился во время проверки. Параметры сохранены.");
            DnsAudit.Record("emergency","after",state:final);
            if(!families.Any(f=>f.EffectiveServers.Length>0))
                throw new NoDnsLeaseException("Автоматический режим включён, но сеть ещё не выдала DNS. Подключитесь к сети и повторите проверку.");
            EmergencySafetyCheck();
            journal.Finished=true; Save(journal); DeleteCompletedJournal();
        }
        catch(Exception ex) { DnsAudit.Record("emergency","failed",ex); throw; }
        finally { gate.Release(); }
    }

    private static void ValidateEmergencyState(AdapterDnsSnapshot current,AdapterDnsSnapshot original)
    {
        if(!current.Up) throw new EmergencyDnsBlockedException("Выбранный адаптер отключён. Подключите его и повторите проверку.");
        foreach(var f in new[]{current.IPv4,current.IPv6})
        {
            var old=DnsState.Family(original,f.Family);
            if(f.Enabled!=old.Enabled) throw new EmergencyDnsBlockedException("Состав включённых протоколов изменился.");
            if(!f.Enabled) continue;
            if(f.Source==DnsSource.Dhcp && DnsState.Verified(current,f)) continue;
            if(!DnsState.SameConfiguration(f,old) || !DnsState.Verified(current,DnsState.Loopback(f.Family)))
                throw new EmergencyDnsBlockedException("Другой или смешанный DNS "+f.Family+". Автоматическая замена небезопасна.");
        }
    }
}
