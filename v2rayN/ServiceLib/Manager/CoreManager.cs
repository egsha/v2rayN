namespace ServiceLib.Manager;

/// <summary>
/// Core process processing class
/// </summary>
public class CoreManager
{
    private static readonly Lazy<CoreManager> _instance = new(() => new());
    public static CoreManager Instance => _instance.Value;
    private Config _config;

    [SupportedOSPlatform("windows")]
    private WindowsJobService? _processJob;

    private ProcessService? _processService;
    private ProcessService? _processPreService;

    /// <summary>
    ///     True when the running core is owned by <c>v2rayn-core.service</c> instead of a child
    ///     process of this application (R1 privilege backend, D4). In that mode there is no
    ///     <see cref="ProcessService" /> handle: liveness comes from <c>systemctl is-active</c>.
    /// </summary>
    private bool _serviceManaged;

    private Func<bool, string, Task>? _updateFunc;
    private const string _tag = "CoreHandler";

    public async Task Init(Config config, Func<bool, string, Task> updateFunc)
    {
        _config = config;
        _updateFunc = updateFunc;

        //Copy the bin folder to the storage location (for init)
        // W12-F2: best-effort. Upstream ships the cores in <appdir>/bin and copies them into the
        // data directory on first start. Our install layout (install.sh) has no <appdir>/bin — the
        // archive keeps the core in <install>/bin — so a missing source must NOT abort Init: it
        // used to throw DirectoryNotFoundException inside the fire-and-forget Init chain, leaving
        // CertPemManager uninitialised (subscription updates then died with NullReferenceException).
        if (Environment.GetEnvironmentVariable(Global.LocalAppData) == "1")
        {
            SyncBinToDataDirectory();
        }

        if (Utils.IsNonWindows())
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo();
            foreach (var it in coreInfo)
            {
                if (it.CoreType == ECoreType.v2rayN)
                {
                    if (Utils.UpgradeAppExists(out var upgradeFileName))
                    {
                        await Utils.SetLinuxChmod(upgradeFileName);
                    }
                    continue;
                }

                foreach (var name in it.CoreExes)
                {
                    var exe = Utils.GetBinPath(Utils.GetExeName(name), it.CoreType.ToString());
                    if (File.Exists(exe))
                    {
                        await Utils.SetLinuxChmod(exe);
                    }
                }
            }
        }
    }

    /// <summary>
    ///     W12-F2: copies the application <c>bin</c> directory into the data directory (LocalAppData=1
    ///     mode), tolerating every layout we ship: the upstream one (<c>&lt;appdir&gt;/bin</c>) and ours
    ///     (<c>&lt;install&gt;/bin</c>, one level above the application directory). Never throws.
    /// </summary>
    private static void SyncBinToDataDirectory()
    {
        SyncBinToDataDirectory(AppBinSourceCandidates(), Utils.GetBinPath(""));
    }

    /// <summary>
    ///     W12-F2: tries every source candidate in order until one is copied; if none exists the
    ///     step is skipped with a log line (cores are already served from the data bin).
    /// </summary>
    internal static void SyncBinToDataDirectory(IReadOnlyList<string> sources, string toPath)
    {
        foreach (var fromPath in sources)
        {
            switch (CopyAppBin(fromPath, toPath))
            {
                case ECopyAppBinResult.Copied:
                    Logging.SaveLog($"{_tag}: bin скопирован в data-каталог ({fromPath} → {toPath})");
                    return;
                case ECopyAppBinResult.SamePath:
                    Logging.SaveLog($"{_tag}: bin уже в data-каталоге, копирование не нужно ({toPath})");
                    return;
            }
        }

        Logging.SaveLog($"{_tag}: app/bin отсутствует — пропускаю: ядра уже в data bin ({toPath})");
    }

    /// <summary>
    ///     W12-F2: source candidates for <see cref="SyncBinToDataDirectory" />, in order:
    ///     <c>&lt;appdir&gt;/bin</c> (upstream portable layout) and <c>&lt;appdir&gt;/../bin</c> (our
    ///     install layout, where install.sh keeps the core).
    /// </summary>
    internal static List<string> AppBinSourceCandidates()
    {
        var appBin = Utils.GetBaseDirectory("bin");
        var installBin = Path.GetFullPath(Path.Combine(Utils.GetBaseDirectory(), "..", "bin"));
        var candidates = new List<string> { appBin };
        if (!DataHome.IsSamePath(appBin, installBin))
        {
            candidates.Add(installBin);
        }
        return candidates;
    }

    /// <summary>
    ///     W12-F2: one tolerant copy step. The live defect (dist-31) was a
    ///     <see cref="DirectoryNotFoundException" /> thrown from here, which aborted the
    ///     fire-and-forget <c>Init()</c> chain and left <see cref="CertPemManager" /> uninitialised.
    /// </summary>
    internal static ECopyAppBinResult CopyAppBin(string fromPath, string toPath)
    {
        if (DataHome.IsSamePath(fromPath, toPath))
        {
            return ECopyAppBinResult.SamePath;
        }
        if (!Directory.Exists(fromPath))
        {
            return ECopyAppBinResult.SourceMissing;
        }
        try
        {
            FileUtils.CopyDirectory(fromPath, toPath, true, false);
            return ECopyAppBinResult.Copied;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"{_tag}: не удалось скопировать {fromPath} → {toPath}", ex);
            return ECopyAppBinResult.Failed;
        }
    }

    /// <param name="mainContext">Resolved main context (with pre-socks ports already merged if applicable).</param>
    /// <param name="preContext">Optional pre-socks context passed to <see cref="CoreStartPreService"/>.</param>
    public async Task LoadCore(CoreConfigContext? mainContext, CoreConfigContext? preContext)
    {
        if (mainContext == null)
        {
            await UpdateFunc(false, ResUI.CheckServerSettings);
            return;
        }

        var node = mainContext.Node;
        var fileName = Utils.GetBinConfigPath(Global.CoreConfigFileName);
        var result = await CoreConfigHandler.GenerateClientConfig(mainContext, fileName);
        if (result.Success != true)
        {
            await UpdateFunc(true, result.Msg);
            return;
        }

        await UpdateFunc(false, $"{node.GetSummary()}");
        await UpdateFunc(false, $"{Utils.GetRuntimeInfo()}");
        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await CoreStop();
        await Task.Delay(100);

        // W16 F1 (root cause 16a, docs/reports/16a-incident.md §3): direct-ядро поднимается на тех же
        // портах (SOCKS + Clash API), что и служба. Если TUN выключен, а служба всё ещё активна
        // (её поднял systemd, а не приложение), старый код стартовал второе ядро «поверх» и получал
        // bind-конфликт: сеть оставалась в мёртвом TUN, а пользователь видел «VPN не отключается».
        // Поэтому сначала гасим службу, и только потом поднимаем direct-ядро (или не поднимаем вовсе).
        await StopForeignServiceForDirectLaunchAsync(mainContext);

        if (Utils.IsWindows() && (mainContext?.IsTunEnabled == true || preContext?.IsTunEnabled == true))
        {
            await Task.Delay(100);
            await WindowsUtils.RemoveTunDevice();
        }

        if (!await CoreStart(mainContext))
        {
            return;
        }

        if (_serviceManaged)
        {
            // The unit owns the process: wait for its local inbound instead of a child handle.
            // Custom configs may not listen on the GUI inbound port at all, so for them only
            // the unit state is checked.
            var portReady = true;
            if (mainContext.Node.ConfigType != EConfigType.Custom)
            {
                var port = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
                portReady = await WaitForProxyPort(port);
            }
            var active = await CoreServiceController.Instance.IsActiveAsync();
            if (!portReady || !active)
            {
                await CoreServiceController.Instance.StopAsync();
                _serviceManaged = false;
                await UpdateFunc(true, string.Format(ResUI.TunServiceNotRunning, CoreServiceSpec.ServiceName));
                return;
            }
        }
        else
        {
            await WaitForTunProxyPort(preContext);
        }

        if (!await CoreStartPreService(preContext))
        {
            // Keep the ordinary proxy core available when only the optional TUN
            // protection core failed. The error is reported above and the caller
            // must not treat this as a successful TUN startup.
            return;
        }

        AppManager.Instance.RunningCoreType = preContext?.RunCoreType ?? mainContext.RunCoreType;

        if (_processService != null || _serviceManaged)
        {
            await UpdateFunc(true, $"{node.GetSummary()}");
        }
    }

    public async Task<ProcessService?> LoadCoreConfigSpeedtest(List<ServerTestItem> selecteds)
    {
        var coreType = selecteds.FirstOrDefault()?.CoreType == ECoreType.sing_box ? ECoreType.sing_box : ECoreType.Xray;
        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, configPath, selecteds, coreType);
        await UpdateFunc(false, result.Msg);
        if (result.Success != true)
        {
            return null;
        }

        await UpdateFunc(false, string.Format(ResUI.StartService, DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")));
        await UpdateFunc(false, configPath);

        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        return await RunProcess(coreInfo, fileName, true, false);
    }

    public async Task<ProcessService?> LoadCoreConfigSpeedtest(ServerTestItem testItem)
    {
        var node = await ConfigDbQuery.GetProfileItem(testItem.IndexId);
        if (node is null)
        {
            return null;
        }

        var fileName = string.Format(Global.CoreSpeedtestConfigFileName, Utils.GetGuid(false));
        var configPath = Utils.GetBinConfigPath(fileName);
        var (context, _) = await CoreConfigContextBuilder.Build(_config, node);
        var result = await CoreConfigHandler.GenerateClientSpeedtestConfig(_config, context, testItem, configPath);
        if (result.Success != true)
        {
            return null;
        }

        var coreType = context.RunCoreType;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);
        return await RunProcess(coreInfo, fileName, true, false);
    }

    public async Task CoreStop()
    {
        try
        {
            if (_serviceManaged)
            {
                await CoreServiceController.Instance.StopAsync();
                _serviceManaged = false;
            }

            if (_processService != null)
            {
                await _processService.StopAsync();
                _processService.Dispose();
                _processService = null;
            }

            if (_processPreService != null)
            {
                await _processPreService.StopAsync();
                _processPreService.Dispose();
                _processPreService = null;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
        }
    }

    /// <summary>
    ///     W16 F1: перед запуском <b>direct</b>-ядра (TUN выключен) гасит службу, если она активна.
    ///     Раньше этого не делалось: служба, поднятая systemd до приложения, оставалась жить и держала
    ///     порты ядра, а новое direct-ядро падало на bind — сеть оставалась в мёртвом TUN
    ///     (root cause 16a, docs/reports/16a-incident.md §3). Поведение выхода приложения не меняется:
    ///     если служба не «своя», закрытие приложения VPN по-прежнему не гасит.
    /// </summary>
    private async Task StopForeignServiceForDirectLaunchAsync(CoreConfigContext? context)
    {
        if (context is null)
        {
            return;
        }

        var controller = CoreServiceController.Instance;
        if (!ShouldStopServiceForDirectLaunch(
                isTunLaunch: context.IsTunEnabled,
                isLinux: Utils.IsLinux(),
                serviceInstalled: controller.IsInstalled(),
                serviceActive: await SafeServiceActiveAsync(controller)))
        {
            return;
        }

        Logging.SaveLog($"{_tag}: TUN выключен, но {CoreServiceSpec.ServiceName} активна — " +
                        "останавливаю службу перед запуском direct-ядра (W16 F1)");
        var result = await controller.StopAsync();
        if (!result.Success)
        {
            Logging.SaveLog($"{_tag}: не удалось остановить службу перед direct-запуском ({result.ExitCode}): {result.Output}");
        }

        // Ждём, пока система действительно отпустит порты: иначе direct-ядро получит тот же bind-конфликт.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!await SafeServiceActiveAsync(controller))
            {
                await UpdateFunc(false, $"служба {CoreServiceSpec.ServiceName} остановлена (TUN выключен, direct-режим)");
                return;
            }
            await Task.Delay(250);
        }

        Logging.SaveLog($"{_tag}: служба не подтвердила остановку за 15 с — direct-ядро может не занять порт");
    }

    /// <summary>
    ///     Чистое решение «нужно ли гасить службу перед direct-запуском» — вынесено отдельно, чтобы
    ///     юнит-тесты проверяли правило, а не systemd.
    /// </summary>
    internal static bool ShouldStopServiceForDirectLaunch(bool isTunLaunch, bool isLinux,
        bool serviceInstalled, bool serviceActive)
        => !isTunLaunch && isLinux && serviceInstalled && serviceActive;

    private static async Task<bool> SafeServiceActiveAsync(CoreServiceController controller)
    {
        try
        {
            return await controller.IsActiveAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLogDebug($"{_tag}: is-active не выполнен: {ex.Message}");
            return false;
        }
    }

    #region Private

    private async Task<bool> CoreStart(CoreConfigContext context)
    {
        var node = context.Node;
        var coreType = AppManager.Instance.GetCoreType(node, node.ConfigType);
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(coreType);

        if (Utils.IsNonWindows())
        {
            var decision = EvaluateLaunch(context.IsTunEnabled, isPreService: false, coreType);
            if (decision.IsRejected)
            {
                await UpdateFunc(true, GetTunBackendMessage(decision.Problem));
                return false;
            }
            if (decision.Mode == ECoreLaunchMode.Service)
            {
                // W12-F3: не запускаем bind-цикл вслепую. Если локальный порт уже занят чужим
                // процессом (например, старый VPN-клиент держит 10808), systemd-рестарты дают
                // start-limit-hit и невнятную ошибку. Один понятный отказ лучше пяти падений.
                // Контекст передаём, чтобы local-chain конфиг (TUN + узел 127.0.0.1:<socks-порт>)
                // не давал ложного «порт занят»: этот порт служба намеренно не биндит.
                var portConflict = await DetectServicePortConflictAsync(context);
                if (portConflict is not null)
                {
                    Logging.SaveLog($"{_tag}: {portConflict}");
                    await UpdateFunc(true, portConflict);
                    return false;
                }

                // The config has just been written; the unit reads the same fixed path.
                var result = await CoreServiceController.Instance.RestartAsync();
                if (!result.Success)
                {
                    await UpdateFunc(true, string.Format(ResUI.TunServiceStartFailed, CoreServiceSpec.ServiceName, result.Output));
                    return false;
                }
                _serviceManaged = true;
                _processService = null;
                return true;
            }
        }

        var displayLog = node.ConfigType != EConfigType.Custom || node.DisplayLog;
        var proc = await RunProcess(coreInfo, Global.CoreConfigFileName, displayLog, true);
        if (proc is null)
        {
            return false;
        }
        _processService = proc;
        return true;
    }

    private async Task<bool> CoreStartPreService(CoreConfigContext? preContext)
    {
        if (preContext is null)
        {
            return true;
        }

        if (_processService is not { HasExited: false })
        {
            await UpdateFunc(true, ResUI.FailedToRunCore);
            return false;
        }

        var preCoreType = preContext.Node?.CoreType ?? ECoreType.sing_box;

        if (Utils.IsNonWindows())
        {
            // The unit runs a single sing-box process; a TUN carried by a separate pre-socks
            // core (Xray + legacy protect) is out of its scope and must be refused explicitly.
            var decision = EvaluateLaunch(preContext.IsTunEnabled, isPreService: true, preCoreType);
            if (decision.IsRejected)
            {
                await UpdateFunc(true, GetTunBackendMessage(decision.Problem));
                return false;
            }
        }

        var fileName = Utils.GetBinConfigPath(Global.CorePreConfigFileName);
        var result = await CoreConfigHandler.GenerateClientConfig(preContext, fileName);
        if (!result.Success)
        {
            // Previously this result was ignored, so a missing/invalid
            // configPre.json made Linux TUN fail without any actionable error.
            await UpdateFunc(true, result.Msg ?? ResUI.FailedGenDefaultConfiguration);
            return false;
        }

        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(preCoreType);
        var proc = await RunProcess(coreInfo, Global.CorePreConfigFileName, true, true);
        if (proc is null)
        {
            return false;
        }

        _processPreService = proc;
        return true;
    }

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }

    /// <summary>
    ///     W12-F3: занят ли чужой процесс хотя бы один порт, который займёт служба (SOCKS/mixed
    ///     и Clash API). Собственный MainPID юнита (служба уже активна) конфликтом не считается.
    ///     Возвращает готовое сообщение пользователю либо <c>null</c>, если можно стартовать.
    /// </summary>
    private async Task<string?> DetectServicePortConflictAsync(CoreConfigContext context)
    {
        if (!Utils.IsLinux())
        {
            return null;
        }

        try
        {
            var controller = CoreServiceController.Instance;
            var state = await controller.GetStateAsync();
            var mainPid = await controller.GetMainPidAsync();
            return CorePortGuard.FindConflict(
                CorePortGuard.ServiceProxyPorts(_config, context),
                mainPid,
                state == ECoreServiceState.Active,
                CoreServiceSpec.CoreBinaryPath);
        }
        catch (Exception ex)
        {
            // Проверка портов — защитная: её сбой не должен сам по себе запрещать запуск ядра.
            Logging.SaveLogDebug($"{_tag}: пред-проверка портов не выполнена: {ex.Message}");
            return null;
        }
    }

    private static async Task WaitForTunProxyPort(CoreConfigContext? preContext)
    {
        if (preContext is null || !preContext.IsTunEnabled)
        {
            return;
        }

        await WaitForProxyPort(preContext.Node.Port);
    }

    /// <summary>
    ///     Waits until the local SOCKS inbound answers; returns false when the timeout expires.
    ///     Readiness is port-based, so it is independent of who owns the core process.
    /// </summary>
    private static async Task<bool> WaitForProxyPort(int port)
    {
        using var rootCts = new CancellationTokenSource(Global.LocalFetch);
        var rootToken = rootCts.Token;

        // SOCKS5 client greeting: VER=5, NMETHODS=1, METHOD=0x00 (no auth)
        ReadOnlyMemory<byte> greeting = new byte[] { 0x05, 0x01, 0x00 };
        var buf = new byte[2];

        while (!rootToken.IsCancellationRequested)
        {
            using var tcp = new TcpClient();
            using var attemptCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(rootToken, attemptCts.Token);
            var linkedToken = linkedCts.Token;
            try
            {
                await tcp.ConnectAsync(Global.Loopback, port, linkedToken);
                var stream = tcp.GetStream();

                await stream.WriteAsync(greeting, linkedToken);

                var read = await stream.ReadAsync(buf.AsMemory(0, 2), linkedToken);

                // Server selection: VER=5, METHOD=0x00 — proxy is fully ready
                if (read == 2 && buf[0] == 0x05)
                {
                    return true;
                }
            }
            catch (OperationCanceledException)
            {
                if (!rootToken.IsCancellationRequested)
                {
                    continue;
                }
                Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                return false;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // Connection refused, proxy not ready yet, wait 50ms before retrying
                try
                {
                    await Task.Delay(50, rootToken);
                }
                catch (OperationCanceledException)
                {
                    Logging.SaveLog($"WaitForProxyPort Timeout waiting for proxy port {port} to be ready.");
                    return false;
                }
            }
            catch
            {
                // Ignore other exceptions and continue
            }
        }
        return false;
    }

    #endregion Private

    #region Process

    /// <summary>
    ///     Pure launch-mode decision for one core launch (D4). Windows keeps its own admin
    ///     path, so this is only consulted on non-Windows hosts.
    /// </summary>
    private static TunLaunchDecision EvaluateLaunch(bool isTunLaunch, bool isPreService, ECoreType? coreType)
        => CoreServiceSpec.EvaluateTunLaunch(
            isTunLaunch,
            Utils.IsLinux(),
            isPreService,
            coreType,
            CoreServiceController.Instance.IsInstalled());

    /// <summary>User-facing explanation for a refused TUN launch (never a password prompt).</summary>
    private static string GetTunBackendMessage(ETunBackendProblem problem) => problem switch
    {
        ETunBackendProblem.ServiceNotInstalled => ResUI.TunServiceNotInstalled,
        ETunBackendProblem.UnsupportedCoreType => ResUI.TunServiceUnsupportedCore,
        ETunBackendProblem.PreServiceNotSupported => ResUI.TunServicePreServiceUnsupported,
        ETunBackendProblem.UnsupportedPlatform => ResUI.TunServiceUnsupportedPlatform,
        _ => ResUI.FailedToRunCore,
    };

    private async Task<ProcessService?> RunProcess(CoreInfo? coreInfo, string configPath, bool displayLog, bool notifyOnError)
    {
        var fileName = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var msg);
        if (fileName.IsNullOrEmpty())
        {
            await UpdateFunc(notifyOnError, msg);
            return null;
        }

        try
        {
            return await RunProcessNormal(fileName, coreInfo, configPath, displayLog);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(notifyOnError, ex.Message);
            return null;
        }
    }

    private async Task<ProcessService?> RunProcessNormal(string fileName, CoreInfo? coreInfo, string configPath, bool displayLog)
    {
        var environmentVars = new Dictionary<string, string>();
        foreach (var kv in coreInfo.Environment)
        {
            environmentVars[kv.Key] = string.Format(kv.Value, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath);
        }

        var procService = new ProcessService(
            fileName: fileName,
            arguments: string.Format(coreInfo.Arguments, coreInfo.AbsolutePath ? Utils.GetBinConfigPath(configPath).AppendQuotes() : configPath),
            workingDirectory: Utils.GetBinConfigPath(),
            displayLog: displayLog,
            redirectInput: false,
            environmentVars: environmentVars,
            updateFunc: _updateFunc
        );

        await procService.StartAsync();

        await Task.Delay(100);

        if (procService is null or { HasExited: true })
        {
            throw new Exception(ResUI.FailedToRunCore);
        }
        AddProcessJob(procService.Handle);

        return procService;
    }

    private void AddProcessJob(nint processHandle)
    {
        if (Utils.IsWindows())
        {
            _processJob ??= new();
            try
            {
                _processJob?.AddProcess(processHandle);
            }
            catch { }
        }
    }

    #endregion Process
}

/// <summary>
///     W12-F2: outcome of one tolerant <c>bin</c> copy attempt (<see cref="CoreManager.CopyAppBin" />).
/// </summary>
internal enum ECopyAppBinResult
{
    /// <summary>The source was copied into the data directory.</summary>
    Copied,

    /// <summary>The source directory does not exist — nothing to copy, and that is not an error.</summary>
    SourceMissing,

    /// <summary>Source and destination are the same directory (portable layout) — nothing to do.</summary>
    SamePath,

    /// <summary>The copy failed; the error is already logged.</summary>
    Failed,
}

