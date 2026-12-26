using System.ComponentModel;

namespace NetPilot;

// Only fixed commands, a selected GUID and the existing owner check can request
// a change. The optional operation ID is diagnostic only, never authorization.
internal sealed record DnsHelperRequest(string Command,string? AdapterId,string? OwnerSid,Guid? Id)
{
    internal bool Emergency => Command=="--emergency-automatic-dns";
    internal static string? Operation(string command) => command switch
    {
        "--restore-dns" => "restore",
        "--automatic-dns" => "automatic",
        "--emergency-automatic-dns" => "emergency-automatic",
        _ => null
    };

    internal static string[] Arguments(string command,string? adapterId,string? ownerSid,Guid id) =>
        command=="--restore-dns" ? [command,"--operation-id",id.ToString("D")] :
            [command,"--adapter-id",adapterId!,"--owner-sid",ownerSid!,"--operation-id",id.ToString("D")];

    internal static DnsHelperRequest Parse(string[] args)
    {
        static ArgumentException Invalid()=>new("Неверные параметры помощника DNS. Запустите действие из окна RtlineDnsPilot.");
        if(args.Length is not (1 or 3 or 5 or 7) || Operation(args[0]) is null) throw Invalid();
        Guid? id=null;
        string? adapter=null, owner=null;
        for(int i=1;i<args.Length;i+=2)
        {
            string value=args[i+1];
            switch(args[i])
            {
                case "--operation-id" when id is null && value.Length==36 && Guid.TryParseExact(value,"D",out var guid) && guid!=Guid.Empty:
                    id=guid; break;
                case "--adapter-id" when adapter is null && Guid.TryParse(value,out var key) && key!=Guid.Empty:
                    adapter=key.ToString("D"); break;
                case "--owner-sid" when owner is null && value.StartsWith("S-1-",StringComparison.Ordinal):
                    owner=value; break;
                default: throw Invalid();
            }
        }
        if(args[0]=="--restore-dns" ? adapter is not null || owner is not null : adapter is null) throw Invalid();
        if(args[0]=="--emergency-automatic-dns" && (owner is null || id is null)) throw Invalid();
        return new(args[0],adapter,owner,id);
    }
}

internal sealed class HelperBusyException(Exception inner) : IOException("Другая операция службы ещё выполняется. Дождитесь её завершения.",inner);

internal static class HelperDiagnostics
{
    // The child returns a category, not raw strings or a path controlled by its caller.
    internal static int FailureCode(Exception error)=> error switch
    {
        EmergencyDnsBlockedException => 51,
        NoDnsLeaseException => 52,
        UnownedLoopbackException => 41,
        HelperBusyException => 42,
        UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 or 740 } => 43,
        Win32Exception { NativeErrorCode: 1722 or 1726 or 1727 } => 44,
        InvalidDataException => 45,
        TimeoutException => 46,
        AggregateException => 47,
        InvalidOperationException => 48,
        _ => 49
    };

    internal static InvalidOperationException ExitError(int code,Guid id)
    {
        string message=code switch
        {
            41 => "На адаптере остался локальный DNS без действующего журнала. Если вы хотите получать DNS автоматически, нажмите «DNS автоматически (DHCP)» и выберите аварийное восстановление.",
            42 => "Другая операция службы ещё выполняется. Дождитесь её завершения.",
            43 => "Отказано в доступе. Проверьте владельца службы и права администратора Windows.",
            44 => "Системный вызов Windows RPC не выполнен. После подключения к сети повторите восстановление DNS.",
            45 => "Не удалось подтвердить сохранённые данные DNS или службы. Сохраните журнал для проверки.",
            46 => "Истёк срок ожидания ответа Windows. Состояние DNS нужно проверить.",
            47 => "Восстановление DNS не завершено. Проверьте подключение адаптера и повторите «Восстановить DNS».",
            48 => "Операция остановлена при проверке состояния службы или DNS. Проверьте выбранный адаптер и настройки Windows.",
            51 => "Аварийный сброс остановлен. Нельзя подтвердить, что менять DNS безопасно. Проверьте выбранный адаптер, локальные службы DNS и VPN.",
            52 => "Автоматический режим применён, но сеть пока не выдала DNS. Подключитесь к сети и повторите «DNS автоматически (DHCP)».",
            _ => "Помощник не подтвердил завершение операции. Состояние DNS нужно проверить."
        };
        string details=$"{message}\r\nКод помощника {code}. ID операции {id:D}.\r\nЖурнал помощника — %ProgramData%\\NetPilot\\dns-audit.jsonl";
        return code==41 ? new UnownedLoopbackException(details) : new InvalidOperationException(details);
    }

    internal static string LaunchError(Exception error,Guid id)
    {
        string message=error switch
        {
            Win32Exception { NativeErrorCode: 1223 } => "Запрос прав администратора отменён. Помощник DNS не запускался.",
            Win32Exception e => $"Windows не запустила помощник DNS (код {e.NativeErrorCode}).",
            _ => "Не удалось запустить помощник DNS."
        };
        return $"{message}\r\nID операции {id:D}. Журнал — %LocalAppData%\\NetPilot\\dns-audit.jsonl";
    }

    internal static bool AcceptScExit(string command,int code,bool allowAlreadyStopped) =>
        code==0 || (command=="stop" && allowAlreadyStopped && code is 1062 or 1060) || (command=="start" && code==1056);
}
