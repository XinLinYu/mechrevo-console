using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Mechrevo.Contracts;
using Mechrevo.Hardware.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "MechrevoConsoleService";
});
builder.Services.AddSingleton<HardwareOrchestrator>();
builder.Services.AddHostedService<HardwarePipeServerWorker>();

var host = builder.Build();
host.Run();

public sealed class HardwarePipeServerWorker : BackgroundService
{
    private readonly HardwareOrchestrator _orchestrator;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<HardwarePipeServerWorker> _logger;
    private readonly List<StreamWriter> _osdSubscribers = new();
    private readonly object _osdLock = new();
    private readonly object _shutdownHandoffLock = new();
    private readonly SystemPowerSuspendWatcher _suspendWatcher = new();
    private volatile string _startupAutoHandoffSummary = "";
    private volatile bool _handedOffToOemOnShutdown;

    public HardwarePipeServerWorker(
        HardwareOrchestrator orchestrator,
        IHostApplicationLifetime lifetime,
        ILogger<HardwarePipeServerWorker> logger)
    {
        _orchestrator = orchestrator;
        _lifetime = lifetime;
        _logger = logger;
        _orchestrator.OsdEventRaised += BroadcastOsdEvent;
        _suspendWatcher.SuspendStateChanged += suspending =>
        {
            if (!suspending)
            {
                _orchestrator.EnsureApExistIfActive();
            }
        };
    }

    private void BroadcastOsdEvent(HardwareOsdEvent evt)
    {
        string json = JsonSerializer.Serialize(evt);
        lock (_osdLock)
        {
            for (int i = _osdSubscribers.Count - 1; i >= 0; i--)
            {
                try { _osdSubscribers[i].WriteLine(json); }
                catch { _osdSubscribers.RemoveAt(i); }
            }
        }
    }

    private async Task RunOsdBroadcastServerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

                var server = NamedPipeServerStreamAcl.Create(
                    IpcConstants.OsdEventPipeName,
                    PipeDirection.Out,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    4096,
                    4096,
                    security);

                await server.WaitForConnectionAsync(ct);
                var writer = new StreamWriter(server, Encoding.UTF8) { AutoFlush = true };
                lock (_osdLock) _osdSubscribers.Add(writer);
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(500, ct); }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _ = RunOsdBroadcastServerAsync(stoppingToken);
        // ADR-0014 / ADR-0015: Perform zero-UAC silent OEM takeover on startup (only on compatible/unlocked hardware)
        // before applying optional startup mode or serving IPC, while keeping live mode untouched by default.
        try
        {
            var initial = _orchestrator.GetFullState();
            RuntimeDiagnosticLog.Write(
                "SERVICE",
                $"Startup compatTier={initial.Capabilities.CompatibilityTier} compatible={initial.Capabilities.IsHardwareCompatible} amd={initial.Capabilities.IsAmdPlatform} ec={initial.Capabilities.AcpiDriverReady} uefi={initial.Capabilities.UefiReady} mux={initial.General.CurrentMuxMode}/{initial.General.MuxStatus}");

            if (initial.Capabilities.IsHardwareCompatible)
            {
                bool serviceAutoStart = OemServiceHandoff.IsHardwareServiceAutoStart();
                var handoff = OemServiceHandoff.AcquireRuntimeTakeover(serviceAutoStart);
                if (handoff.AnyOemTouched)
                {
                    _startupAutoHandoffSummary = string.Join("、", handoff.Items);
                }

                if (initial.Takeover.ApplyStartupModeOnBoot)
                {
                    _orchestrator.SetOperatingMode(initial.Takeover.ConfiguredStartupMode, raiseOsd: false, persistState: false);
                    _logger.LogInformation("MechrevoConsoleService started. Startup mode applied: {Mode}", initial.Takeover.ConfiguredStartupMode);
                }
                else
                {
                    _logger.LogInformation("MechrevoConsoleService started. Preserved live hardware mode: {Mode}", initial.Performance.Mode);
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeDiagnosticLog.Write("SERVICE", $"Startup init warning: {ex.GetType().Name}: {ex.Message}");
            _logger.LogWarning(ex, "Startup mode restore encountered a non-fatal issue.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

                var server = NamedPipeServerStreamAcl.Create(
                    IpcConstants.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    4096,
                    4096,
                    security);

                await server.WaitForConnectionAsync(stoppingToken);
                _ = HandleClientAsync(server, stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Pipe server accept loop error");
                await Task.Delay(500, stoppingToken);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(line)) return;

                var req = JsonSerializer.Deserialize<IpcRequest>(line);
                if (req is null) return;

                var resp = Dispatch(req);
                await writer.WriteLineAsync(JsonSerializer.Serialize(resp));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "IPC client session ended");
            }
        }
    }

    private IpcResponse Dispatch(IpcRequest req)
    {
        try
        {
            switch (req.Command)
            {
                case IpcConstants.CmdGetFullState:
                    return Ok(req.RequestId, DecorateStartupHandoff(_orchestrator.GetFullState()));
                case IpcConstants.CmdGetTelemetry:
                    return Ok(req.RequestId, _orchestrator.GetTelemetryOnly());
                case IpcConstants.CmdSetOperatingMode:
                {
                    var mode = JsonSerializer.Deserialize<OperatingMode>(req.PayloadJson ?? "1");
                    var (ok, msg, st) = _orchestrator.SetOperatingMode(mode, raiseOsd: false);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdSetFanBoost:
                {
                    bool on = JsonSerializer.Deserialize<bool>(req.PayloadJson ?? "false");
                    var (ok, msg, st) = _orchestrator.SetFanBoost(on, raiseOsd: false);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdUpdatePerformance:
                {
                    var p = JsonSerializer.Deserialize<PerformanceSettings>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdatePerformanceDetailed(p);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdUpdateGeneral:
                {
                    var g = JsonSerializer.Deserialize<GeneralSettings>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdateGeneral(g);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdPatchGeneral:
                {
                    var patch = JsonSerializer.Deserialize<GeneralSettingsPatch>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.PatchGeneral(patch);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdSetMuxMode:
                {
                    var m = JsonSerializer.Deserialize<MuxDisplayMode>(req.PayloadJson ?? "4");
                    var res = _orchestrator.SetMuxModeDetailed(m);
                    return new IpcResponse
                    {
                        RequestId = req.RequestId,
                        Success = res.Success,
                        Error = res.Success ? null : res.Message,
                        PayloadJson = JsonSerializer.Serialize(res)
                    };
                }
                case IpcConstants.CmdTriggerDisplayOff:
                    _orchestrator.TriggerDisplayOff();
                    return Ok(req.RequestId, true);
                case IpcConstants.CmdUpdateLighting:
                {
                    var l = JsonSerializer.Deserialize<KeyboardLightingSettings>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdateLightingDetailed(l);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdSetKeyboardTempSleep:
                {
                    bool sleepOff = JsonSerializer.Deserialize<bool>(req.PayloadJson ?? "false");
                    _orchestrator.SetKeyboardTempSleep(sleepOff);
                    return Ok(req.RequestId, true);
                }
                case IpcConstants.CmdUpdateBattery:
                {
                    var b = JsonSerializer.Deserialize<BatterySettings>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdateBattery(b);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdUpdateDisplay:
                {
                    var d = JsonSerializer.Deserialize<DisplaySettings>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdateDisplayDetailed(d);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdApplyIccProfile:
                {
                    string file = JsonSerializer.Deserialize<string>(req.PayloadJson ?? "\"\"") ?? "";
                    var (ok, msg, st) = _orchestrator.ApplyIccProfileDetailed(file);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdResetDisplayColor:
                {
                    var (ok, msg, st) = _orchestrator.ResetDisplayColorDetailed();
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdSetStartupMode:
                {
                    string raw = (req.PayloadJson ?? "1").Trim();
                    bool applyOnBoot = true;
                    OperatingMode sm = OperatingMode.Balanced;
                    if (raw.StartsWith('{'))
                    {
                        var cfg = JsonSerializer.Deserialize<StartupModeConfig>(raw);
                        if (cfg is not null)
                        {
                            applyOnBoot = cfg.ApplyOnBoot;
                            sm = cfg.Mode;
                        }
                    }
                    if (!raw.StartsWith('{'))
                    {
                        sm = JsonSerializer.Deserialize<OperatingMode>(raw);
                    }
                    var (ok, msg, st) = _orchestrator.SetStartupModeDetailed(applyOnBoot, sm);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdUpdatePreferences:
                {
                    var pr = JsonSerializer.Deserialize<AppPreferences>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdatePreferencesDetailed(pr);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdPatchPreferences:
                {
                    var patch = JsonSerializer.Deserialize<AppPreferencesPatch>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.PatchPreferences(patch);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdUpdateAppBindings:
                {
                    var ab = JsonSerializer.Deserialize<AppBindingConfig>(req.PayloadJson!)!;
                    var (ok, msg, st) = _orchestrator.UpdateAppBindingsDetailed(ab);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(st) };
                }
                case IpcConstants.CmdSyncFromHardware:
                    return Ok(req.RequestId, DecorateStartupHandoff(_orchestrator.SyncFromHardware()));
                case IpcConstants.CmdSetExperimentalCompatibility:
                {
                    bool enable = JsonSerializer.Deserialize<bool>(req.PayloadJson ?? "false");
                    var (ok, msg, st) = _orchestrator.SetExperimentalCompatibility(enable);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : msg, PayloadJson = JsonSerializer.Serialize(DecorateStartupHandoff(st)) };
                }
                case IpcConstants.CmdGetDeepDiagnostics:
                    return Ok(req.RequestId, _orchestrator.CollectDeepDiagnostics(collectedByElevatedService: true));
                case IpcConstants.CmdSetAutoStartMode:
                {
                    var cur = _orchestrator.GetFullState();
                    if (!cur.Capabilities.IsHardwareCompatible)
                    {
                        return new IpcResponse { RequestId = req.RequestId, Success = false, Error = "当前电脑暂未适配，无法更改硬件服务自启配置" };
                    }
                    bool enable = JsonSerializer.Deserialize<bool>(req.PayloadJson ?? "false");
                    var (ok, detail) = OemServiceHandoff.SyncAutoStartServices(enable);
                    return new IpcResponse { RequestId = req.RequestId, Success = ok, Error = ok ? null : detail, PayloadJson = JsonSerializer.Serialize(detail) };
                }
                case IpcConstants.CmdAcquireOemTakeover:
                {
                    var cur = _orchestrator.GetFullState();
                    if (!cur.Capabilities.IsHardwareCompatible)
                    {
                        return new IpcResponse { RequestId = req.RequestId, Success = false, Error = "当前电脑暂未适配，无法执行原厂接管" };
                    }
                    bool autoStart = !string.IsNullOrWhiteSpace(req.PayloadJson)
                        ? JsonSerializer.Deserialize<bool>(req.PayloadJson)
                        : OemServiceHandoff.IsHardwareServiceAutoStart();
                    var handoff = OemServiceHandoff.AcquireRuntimeTakeover(autoStart);
                    string summary = string.Join("、", handoff.Items);
                    if (handoff.AnyOemTouched)
                        _startupAutoHandoffSummary = summary;
                    if (handoff.Success)
                    {
                        _handedOffToOemOnShutdown = false;
                        _orchestrator.ReleaseHandoffLockAfterVerifiedTakeover();
                    }
                    return new IpcResponse
                    {
                        RequestId = req.RequestId,
                        Success = handoff.Success,
                        Error = handoff.Warnings.Count > 0 ? string.Join("；", handoff.Warnings) : null,
                        PayloadJson = JsonSerializer.Serialize(summary)
                    };
                }
                case IpcConstants.CmdShutdownService:
                {
                    lock (_shutdownHandoffLock)
                    {
                        var exitReq = ParseCompleteExitRequest(req.PayloadJson);
                        string token = string.IsNullOrWhiteSpace(exitReq.OperationToken)
                            ? Guid.NewGuid().ToString("N")
                            : exitReq.OperationToken;
                        DateTime startedUtc = DateTime.UtcNow;

                        _logger.LogInformation(
                            "Received controlled CmdShutdownService (autoStart={AutoStart}, force={Force}, token={Token}).",
                            exitReq.AutoStartEnabled, exitReq.ForceExit, token);
                        RuntimeDiagnosticLog.Write(
                            "SERVICE",
                            $"CmdShutdownService received autoStart={exitReq.AutoStartEnabled} force={exitReq.ForceExit} token={token}");

                        OemServiceHandoff.WriteHandoffTransaction(new HandoffTransactionRecord(
                            token,
                            startedUtc,
                            DateTime.UtcNow,
                            Phase: "InProgress",
                            Readiness: OemHandoffReadiness.TimedOutUncertain,
                            Success: false,
                            ServiceStopping: false,
                            RollbackVerifiedClean: false,
                            ReadOnlyLocked: true,
                            Message: "正在锁定硬件写入并交接原厂后台服务"));

                        // Step 1: Lock ALL EC/UEFI writes FIRST (including resume ApExist assertion) and clear ApExist once.
                        _orchestrator.BeginOemExitHandoffLock();
                        _handedOffToOemOnShutdown = true;

                        bool compatible = _orchestrator.GetFullState().Capabilities.IsHardwareCompatible;
                        if (exitReq.ForceExit || !compatible)
                        {
                            var forcedResp = new CompleteExitHandoffResponse(
                                Success: true,
                                Readiness: OemHandoffReadiness.NotRequired,
                                ServiceStopping: true,
                                RollbackVerifiedClean: true,
                                ReadOnlyLocked: true,
                                Message: exitReq.ForceExit ? "已按强制退出请求停止本软件后台服务（未恢复原厂服务）" : "未适配机型无需交接原厂，已停止后台服务",
                                OperationToken: token);

                            OemServiceHandoff.WriteHandoffTransaction(new HandoffTransactionRecord(
                                token, startedUtc, DateTime.UtcNow, "Completed",
                                forcedResp.Readiness, forcedResp.Success, forcedResp.ServiceStopping,
                                forcedResp.RollbackVerifiedClean, forcedResp.ReadOnlyLocked, forcedResp.Message));

                            ScheduleCleanApplicationStop();
                            return new IpcResponse
                            {
                                RequestId = req.RequestId,
                                Success = true,
                                PayloadJson = JsonSerializer.Serialize(forcedResp)
                            };
                        }

                        // Step 2: Hand off to OEM services with read-back verification & read-only listener check.
                        var outcome = OemServiceHandoff.HandoffToOemOnCompleteExit(exitReq.AutoStartEnabled);
                        if (outcome.Success)
                        {
                            var okResp = new CompleteExitHandoffResponse(
                                Success: true,
                                Readiness: outcome.Readiness,
                                ServiceStopping: true,
                                RollbackVerifiedClean: true,
                                ReadOnlyLocked: true,
                                Message: outcome.Summary,
                                OperationToken: token);

                            OemServiceHandoff.WriteHandoffTransaction(new HandoffTransactionRecord(
                                token, startedUtc, DateTime.UtcNow, "Completed",
                                okResp.Readiness, okResp.Success, okResp.ServiceStopping,
                                okResp.RollbackVerifiedClean, okResp.ReadOnlyLocked, okResp.Message));

                            ScheduleCleanApplicationStop();
                            return new IpcResponse
                            {
                                RequestId = req.RequestId,
                                Success = true,
                                PayloadJson = JsonSerializer.Serialize(okResp)
                            };
                        }

                        // Step 3: Handoff FAILED -> do NOT stop MechrevoConsoleService; restore ApExist ONLY if rollback verified clean!
                        if (outcome.RollbackVerifiedClean)
                            _handedOffToOemOnShutdown = false;
                        _orchestrator.CompleteOemExitHandoffRollback(outcome.RollbackVerifiedClean);

                        var failResp = new CompleteExitHandoffResponse(
                            Success: false,
                            Readiness: outcome.Readiness,
                            ServiceStopping: false,
                            RollbackVerifiedClean: outcome.RollbackVerifiedClean,
                            ReadOnlyLocked: !outcome.RollbackVerifiedClean,
                            Message: outcome.Summary,
                            OperationToken: token);

                        OemServiceHandoff.WriteHandoffTransaction(new HandoffTransactionRecord(
                            token, startedUtc, DateTime.UtcNow, "Completed",
                            failResp.Readiness, failResp.Success, failResp.ServiceStopping,
                            failResp.RollbackVerifiedClean, failResp.ReadOnlyLocked, failResp.Message));

                        return new IpcResponse
                        {
                            RequestId = req.RequestId,
                            Success = false,
                            Error = failResp.Message,
                            PayloadJson = JsonSerializer.Serialize(failResp)
                        };
                    }
                }
                default:
                    return new IpcResponse { RequestId = req.RequestId, Success = false, Error = $"Unknown command: {req.Command}" };
            }
        }
        catch (Exception ex)
        {
            return new IpcResponse { RequestId = req.RequestId, Success = false, Error = ex.Message };
        }
    }

    private void ScheduleCleanApplicationStop()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(80);
            _lifetime.StopApplication();
        });
    }

    private static CompleteExitRequest ParseCompleteExitRequest(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            return new CompleteExitRequest(OemServiceHandoff.IsHardwareServiceAutoStart());

        string trimmed = payloadJson.Trim();
        if (trimmed.StartsWith('{'))
        {
            var parsed = JsonSerializer.Deserialize<CompleteExitRequest>(trimmed);
            if (parsed is not null) return parsed;
        }
        bool legacyAutoStart = JsonSerializer.Deserialize<bool>(trimmed);
        return new CompleteExitRequest(legacyAutoStart);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _suspendWatcher.Dispose();
        // NEVER clear ApExist a second time after handing control over to OEM (would wipe newly-started OEM ApExist!)
        if (!_handedOffToOemOnShutdown)
        {
            _orchestrator.ClearApExistForShutdown();
        }
        return base.StopAsync(cancellationToken);
    }

    private ConsoleFullState DecorateStartupHandoff(ConsoleFullState state)
    {
        string summary = _startupAutoHandoffSummary;
        if (string.IsNullOrEmpty(summary)) return state;
        return state with
        {
            Takeover = state.Takeover with
            {
                AutoHandoffOccurredOnStartup = true,
                LastAutoHandoffSummary = summary
            }
        };
    }

    private static IpcResponse Ok(string id, object payload) =>
        new() { RequestId = id, Success = true, PayloadJson = JsonSerializer.Serialize(payload) };
}
