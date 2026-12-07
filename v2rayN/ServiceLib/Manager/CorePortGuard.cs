using System.Globalization;

namespace ServiceLib.Manager;

/// <summary>
///     W12-F3: кто слушает локальный TCP-порт (насколько это видно без root).
///     <see cref="ProcessId" /> = 0 означает «порт занят, но владелец не определён» — например,
///     /proc недоступен или процесс принадлежит другому пользователю.
/// </summary>
public readonly record struct PortOwner(int ProcessId, string? ProcessName, string? ExecutablePath);

/// <summary>
///     W12-F3: пред-проверка локальных портов перед стартом ядра.
///     <para>
///         Живой дефект 07.12.2026: старый клиент (Happ) держал <c>127.0.0.1:10808</c>, служба
///         <c>v2rayn-core.service</c> падала <c>bind: address already in use</c> и уходила в
///         рестарт-цикл до <c>start-limit-hit</c> — пользователь видел только «служба не запустилась».
///         Теперь порты, которые займёт конфиг, проверяются ДО <c>systemctl restart</c>: занятый
///         порт превращается в одно понятное сообщение вместо слепого bind-цикла.
///     </para>
///     <para>
///         Проверка только читает состояние (ничего не останавливает и не переназначает):
///         авто-резолвер конфликтов в объём W12-F3 не входит.
///     </para>
/// </summary>
public static class CorePortGuard
{
    private const string _tag = "CorePortGuard";

    /// <summary>
    ///     Порты, которые займёт основной конфиг службы: SOCKS/mixed-вход (и его LAN-варианты,
    ///     если включены) плюс Clash API. Остальные протоколы <see cref="EInboundProtocol" />
    ///     в клиентский конфиг не попадают.
    ///     <para>
    ///         <paramref name="context" /> не <c>null</c> и <see cref="CoreConfigContext.IsUsingLocalMixedPort" /> —
    ///         конфиг намеренно не создаёт mixed-inbound (TUN + узел <c>127.0.0.1:&lt;socks-порт&gt;</c>):
    ///         socks-порты в этом режиме слушает upstream-узел цепочки, а не служба. Проверять их как
    ///         «свои» — ложный отказ «порт занят» с неверным советом освободить порт.
    ///     </para>
    /// </summary>
    public static IReadOnlyList<int> ServiceProxyPorts(Config? config, CoreConfigContext? context = null)
    {
        var ports = new List<int>();
        if (context?.IsUsingLocalMixedPort != true)
        {
            ports.Add(AppManager.Instance.GetLocalPort(EInboundProtocol.socks));
            var inbound = config?.Inbound?.FirstOrDefault(t => t.Protocol == nameof(EInboundProtocol.socks));
            if (inbound?.SecondLocalPortEnabled == true)
            {
                ports.Add(AppManager.Instance.GetLocalPort(EInboundProtocol.socks2));
            }
            if (inbound is { AllowLANConn: true, NewPort4LAN: true })
            {
                ports.Add(AppManager.Instance.GetLocalPort(EInboundProtocol.socks3));
            }
        }

        var clashApiPort = ClashApiEndpoint.Port;
        if (clashApiPort > 0)
        {
            ports.Add(clashApiPort);
        }
        return ports;
    }

    /// <summary>
    ///     Первый занятый чужой порт из списка либо <c>null</c>, если все свободны (или заняты
    ///     собственным ядром службы). <paramref name="serviceActive" /> разрешает ложное
    ///     «занято», когда владельца не видно: активная служба сама держит свои порты.
    ///     <paramref name="ownExecutablePath" /> закрывает случай, когда MainPID успел смениться
    ///     между <c>systemctl show</c> и проверкой порта: путь ядра юнита всегда «свой».
    /// </summary>
    public static string? FindConflict(IEnumerable<int> ports, int ownProcessId = 0, bool serviceActive = false,
        string? ownExecutablePath = null)
    {
        foreach (var port in ports.Where(IsValidPort).Distinct())
        {
            var owner = FindListener(port);
            if (owner is null)
            {
                continue;
            }
            if (ownProcessId > 0 && owner.Value.ProcessId == ownProcessId)
            {
                continue;
            }
            if (ownExecutablePath.IsNotEmpty()
                && string.Equals(owner.Value.ExecutablePath, ownExecutablePath, StringComparison.Ordinal))
            {
                continue;
            }
            if (owner.Value.ProcessId <= 0 && serviceActive)
            {
                continue;
            }
            return BuildConflictMessage(port, owner);
        }
        return null;
    }

    /// <summary>
    ///     Владелец LISTEN-сокета на порту либо <c>null</c>, если порт свободен.
    ///     Linux читает /proc (точный PID), остальные ОС — только факт прослушивания.
    /// </summary>
    public static PortOwner? FindListener(int port)
    {
        if (!IsValidPort(port))
        {
            return null;
        }

        try
        {
            if (Utils.IsLinux())
            {
                return FindListenerLinux(port);
            }
            return IsListeningCrossPlatform(port) ? new PortOwner(0, null, null) : null;
        }
        catch (Exception ex)
        {
            // Диагностика портов не имеет права мешать запуску ядра.
            Logging.SaveLogDebug($"{_tag}: не удалось проверить порт {port}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Сформировать сообщение пользователю (порт в тексте обязателен).</summary>
    public static string BuildConflictMessage(int port, PortOwner? owner)
    {
        var suffix = owner is { ProcessId: > 0 } value
            ? string.Format(ResUI.LocalPortOwnerSuffix, value.ProcessId,
                value.ProcessName.IsNotEmpty() ? value.ProcessName : "?")
            : string.Empty;
        return string.Format(ResUI.LocalPortInUse, port, suffix);
    }

    /// <summary>
    ///     Разбор строк <c>/proc/net/tcp</c> (и <c>tcp6</c>): порт → inode для LISTEN-сокетов.
    ///     Выделено в чистую функцию, чтобы контракт разбора можно было проверить без сети.
    /// </summary>
    internal static Dictionary<int, long> ParseProcNetTcpListeners(IEnumerable<string> lines)
    {
        var listeners = new Dictionary<int, long>();
        foreach (var line in lines)
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode ...
            if (fields.Length < 10 || !fields[1].Contains(':'))
            {
                continue;
            }
            if (!string.Equals(fields[3], "0A", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var portPart = fields[1][(fields[1].LastIndexOf(':') + 1)..];
            if (!int.TryParse(portPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port))
            {
                continue;
            }
            if (!long.TryParse(fields[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var inode))
            {
                continue;
            }
            listeners[port] = inode;
        }
        return listeners;
    }

    private static PortOwner? FindListenerLinux(int port)
    {
        var inode = ReadListenerInode(port, "/proc/net/tcp") ?? ReadListenerInode(port, "/proc/net/tcp6");
        if (inode is null)
        {
            return null;
        }

        var owner = FindProcessBySocketInode(inode.Value);
        return owner ?? new PortOwner(0, null, null);
    }

    private static long? ReadListenerInode(int port, string procNetFile)
    {
        try
        {
            if (!File.Exists(procNetFile))
            {
                return null;
            }
            var listeners = ParseProcNetTcpListeners(File.ReadLines(procNetFile));
            return listeners.TryGetValue(port, out var inode) ? inode : null;
        }
        catch (Exception ex)
        {
            Logging.SaveLogDebug($"{_tag}: не удалось прочитать {procNetFile}: {ex.Message}");
            return null;
        }
    }

    private static PortOwner? FindProcessBySocketInode(long inode)
    {
        var marker = $"socket:[{inode}]";
        foreach (var processDir in Directory.EnumerateDirectories("/proc"))
        {
            var name = Path.GetFileName(processDir);
            if (!int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            string[] descriptors;
            try
            {
                descriptors = Directory.GetFiles(Path.Combine(processDir, "fd"));
            }
            catch
            {
                // Чужие/завершившиеся процессы: /proc/<pid>/fd закрыт — это нормально.
                continue;
            }

            foreach (var descriptor in descriptors)
            {
                try
                {
                    var target = File.ResolveLinkTarget(descriptor, false)?.Name;
                    if (!string.Equals(target, marker, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    return new PortOwner(pid, ReadProcessName(processDir), ReadExecutablePath(processDir));
                }
                catch
                {
                    // Симлинк исчез между GetFiles и чтением — продолжаем.
                }
            }
        }
        return null;
    }

    private static string? ReadProcessName(string processDir)
    {
        try
        {
            var comm = Path.Combine(processDir, "comm");
            return File.Exists(comm) ? File.ReadAllText(comm).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadExecutablePath(string processDir)
    {
        try
        {
            return File.ResolveLinkTarget(Path.Combine(processDir, "exe"), false)?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsListeningCrossPlatform(int port)
    {
        return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Any(endpoint => endpoint.Port == port);
    }

    private static bool IsValidPort(int port) => port is > 0 and <= IPEndPoint.MaxPort;
}
